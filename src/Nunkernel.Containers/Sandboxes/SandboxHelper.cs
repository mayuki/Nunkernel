using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Nunkernel.Containers.Sandboxes;

namespace Nunkernel.Containers;

/// <summary>
/// The program to start as a container's helper process (<see cref="ContainerEngineOptions.SandboxHelper"/>): a
/// program that calls <see cref="ContainerSandboxHelper.RunAsync"/> with the arguments that follow these.
/// </summary>
/// <param name="FileName">The program.</param>
/// <param name="Arguments">Its first arguments (such as a hidden command's name); the helper's own come after them.</param>
public sealed record SandboxHelperCommand(string FileName, IReadOnlyList<string> Arguments)
{
    /// <summary>This program with the given first arguments (with <c>dotnet app.dll</c>, the app's assembly first).</summary>
    public static SandboxHelperCommand ForCurrentProcess(params string[] arguments)
    {
        string path = Environment.ProcessPath ?? throw new InvalidOperationException("this process's program is not known");
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && System.Reflection.Assembly.GetEntryAssembly()?.Location is { Length: > 0 } assembly)
            return new SandboxHelperCommand(path, [assembly, .. arguments]);
        return new SandboxHelperCommand(path, arguments);
    }
}

/// <summary>
/// A container's helper process: it runs the container's machine, so that the container outlives the process that
/// started it, and serves its control socket (start, attach, stop, kill, exec) to the engines of any process. It ends
/// when the container stops (and its restart policy does not start it again: the helper makes the restarts).
/// </summary>
public static class ContainerSandboxHelper
{
    /// <summary>
    /// Runs as the helper of a container: <c>--store DIR --id ID [--kernel PATH] [--no-precompile]</c>. Writes
    /// <c>ready</c> (or <c>error: ...</c>) as the first line of standard output, which the starting engine waits for,
    /// and nothing after it.
    /// </summary>
    /// <returns>The process's exit code.</returns>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        string? store = null, id = null, kernel = null;
        bool precompile = true;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--store" when i + 1 < args.Count: store = args[++i]; break;
                case "--id" when i + 1 < args.Count: id = args[++i]; break;
                case "--kernel" when i + 1 < args.Count: kernel = args[++i]; break;
                case "--no-precompile": precompile = false; break;
                default:
                    Console.Out.WriteLine($"error: unknown argument {args[i]}");
                    return 2;
            }
        }
        if (store is null || id is null)
        {
            Console.Out.WriteLine("error: --store DIR --id ID are needed");
            return 2;
        }
        return await new HelperServer(store, id, kernel, precompile).RunAsync(cancellationToken);
    }
}

internal sealed class HelperServer(string store, string id, string? kernel, bool precompile)
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly List<Attacher> _attachers = [];
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ContainerEngine _engine = null!;
    private volatile Action<KernelPrecompileProgress>? _progress;
    private int _startRequested;
    private bool _exited;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        // Ctrl+C in the terminal that started it, and its closing, are not for the helper; SIGTERM stops the container
        var signals = new List<PosixSignalRegistration>();
        foreach (var signal in (PosixSignal[])[PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT, PosixSignal.SIGTERM])
        {
            try
            {
                signals.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    if (context.Signal == PosixSignal.SIGTERM) _ = StopOnTermAsync();
                }));
            }
            catch (PlatformNotSupportedException) { }
        }

        string directory = Path.Combine(store, "containers", id);
        FileStream? helperLock = null;
        Socket? listener = null;
        string socketPath = HelperPaths.Socket(store, id);
        try
        {
            if (!File.Exists(Path.Combine(directory, "container.json")))
            {
                Console.Out.WriteLine($"error: no such container: {id}");
                return 1;
            }
            // One helper per container
            try { helperLock = new FileStream(Path.Combine(directory, "helper.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException)
            {
                Console.Out.WriteLine($"error: container {id[..12]} already has a helper process");
                return 1;
            }

            _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
            {
                StoreDirectory = store,
                KernelPath = kernel,
                Precompile = precompile,
                PrecompileProgress = p => _progress?.Invoke(p),
            }, cancellationToken);
            _engine.Containers.HelperSocketPath = socketPath;
            _engine.Containers.RestartOutput = Broadcast;

            Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
            if (File.Exists(socketPath)) File.Delete(socketPath);
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(64);
            _ = AcceptAsync(listener);

            Console.Out.WriteLine("ready");
            Console.Out.Flush();

            if (await Task.WhenAny(_started.Task, _done.Task, Task.Delay(StartTimeout, cancellationToken)) is var first
                && first != _started.Task && first != _done.Task)
                return 0;    // nobody asked for the start
            return await _done.Task.WaitAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try { Console.Out.WriteLine($"error: {e.Message}"); } catch (IOException) { }
            return 1;
        }
        finally
        {
            listener?.Dispose();
            try { File.Delete(socketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (_engine is not null) await _engine.DisposeAsync();
            helperLock?.Dispose();
            foreach (var registration in signals) registration.Dispose();
        }
    }

    private async Task StopOnTermAsync()
    {
        if (!_started.Task.IsCompleted)
        {
            _done.TrySetResult(0);
            return;
        }
        try { await _engine.Containers.StopAsync(id, timeout: null, CancellationToken.None); }
        catch (Exception) { }
    }

    private async Task AcceptAsync(Socket listener)
    {
        while (true)
        {
            Socket client;
            try { client = await listener.AcceptAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
            _ = HandleAsync(new NetworkStream(client, ownsSocket: true));
        }
    }

    private async Task HandleAsync(NetworkStream stream)
    {
        var gate = new SemaphoreSlim(1, 1);
        try
        {
            var request = await HelperFrames.ReadLineAsync(stream, HelperJson.Default.HelperRequest);
            if (request is null) return;
            try
            {
                switch (request.Op)
                {
                    case "start":
                        await StartAsync(stream, gate);
                        break;
                    case "attach":
                        await AttachAsync(stream, gate, request.Stdin);
                        break;
                    case "kill":
                        await _engine.Containers.KillAsync(id, request.Signal ?? "SIGKILL", CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    case "stop":
                        await _engine.Containers.StopAsync(id, request.TimeoutSeconds is { } t ? TimeSpan.FromSeconds(t) : null, CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    case "exec":
                        await ExecAsync(stream, gate, request);
                        break;
                    case "connect":
                        await ConnectAsync(stream, gate, request.Port);
                        break;
                    case "resize":
                        await _engine.Containers.ResizeAsync(id, new TerminalSize(request.Columns, request.Rows).Validate("terminal size"), CancellationToken.None);
                        await RespondAsync(stream, gate, HelperResponse.Success);
                        break;
                    default:
                        await RespondAsync(stream, gate, new HelperResponse { Kind = "container", Error = $"unknown request {request.Op}" });
                        break;
                }
            }
            catch (Exception e) when (e is not (IOException or ObjectDisposedException or SocketException))
            {
                await RespondAsync(stream, gate, HelperResponse.From(e));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or JsonException or InvalidDataException) { }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    private static Task RespondAsync(Stream stream, SemaphoreSlim gate, HelperResponse response)
        => HelperFrames.WriteLineAsync(stream, gate, response, HelperJson.Default.HelperResponse);

    private async Task StartAsync(Stream stream, SemaphoreSlim gate)
    {
        if (Interlocked.Exchange(ref _startRequested, 1) == 1)
        {
            await RespondAsync(stream, gate, new HelperResponse { Kind = "conflict", Error = $"container {id[..12]} is already started" });
            return;
        }
        // Precompile progress goes to the starting client
        _progress = p => RespondAsync(stream, gate, new HelperResponse { Progress = p.Stage, Loaded = p.Loaded, Total = p.Total }).GetAwaiter().GetResult();
        try
        {
            await _engine.Containers.StartHereAsync(id, Broadcast, CancellationToken.None);
        }
        catch (Exception e)
        {
            _progress = null;
            try { await RespondAsync(stream, gate, HelperResponse.From(e)); }
            catch (Exception) { }
            _done.TrySetResult(1);
            return;
        }
        _progress = null;
        _started.TrySetResult();
        _ = WatchAsync();
        await RespondAsync(stream, gate, HelperResponse.Success);
    }

    // At each end of the main process the attached clients get its exit status; the helper ends with the container,
    // once its restart policy does not start it again
    private async Task WatchAsync()
    {
        while (true)
        {
            ContainerExitStatus exit;
            try { exit = await _engine.Containers.WaitAsync(id, CancellationToken.None); }
            catch (Exception) { exit = new ContainerExitStatus(255); }
            byte[] status = JsonSerializer.SerializeToUtf8Bytes(new HelperExit { ExitCode = exit.ExitCode, Signal = exit.Signal }, HelperJson.Default.HelperExit);
            Task[] handlers;
            lock (_lock)
            {
                _exited = true;
                foreach (var attacher in _attachers)
                {
                    attacher.Output.Writer.TryWrite((HelperFrames.Exit, status));
                    attacher.Output.Writer.TryComplete();
                }
                handlers = [.. _attachers.Select(a => a.Writing)];
            }
            try { await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
            if (!await _engine.Containers.WaitForRestartAsync(id)) break;
            lock (_lock) _exited = false;    // clients attach to the new run
        }
        _done.TrySetResult(0);
    }

    private void Broadcast(ContainerStream stream, ReadOnlySpan<byte> data)
    {
        byte type = stream == ContainerStream.StandardError ? HelperFrames.Stderr : HelperFrames.Stdout;
        byte[] copy = data.ToArray();
        lock (_lock)
            foreach (var attacher in _attachers) attacher.Output.Writer.TryWrite((type, copy));
    }

    private sealed class Attacher
    {
        public Channel<(byte Type, byte[] Data)> Output { get; } = Channel.CreateUnbounded<(byte, byte[])>(new UnboundedChannelOptions { SingleReader = true });
        public Task Writing { get; set; } = Task.CompletedTask;
    }

    private async Task AttachAsync(Stream stream, SemaphoreSlim gate, bool stdin)
    {
        // The answer first, then the output from now on (a client that starts the container attaches before it)
        await RespondAsync(stream, gate, HelperResponse.Success);
        var attacher = new Attacher();
        attacher.Writing = Task.Run(async () =>
        {
            await foreach (var (type, data) in attacher.Output.Reader.ReadAllAsync())
                await HelperFrames.WriteAsync(stream, gate, type, data);
        });
        lock (_lock)
        {
            if (_exited) attacher.Output.Writer.TryComplete();
            else _attachers.Add(attacher);
        }

        // The client's frames: standard input for the main process, until it detaches
        var reading = Task.Run(async () =>
        {
            while (await HelperFrames.ReadAsync(stream) is var (type, data))
            {
                if (!stdin) continue;
                await _started.Task;
                var input = _engine.Containers.GetRunning(id)?.Main.StandardInput;
                if (input is null) continue;
                if (type == HelperFrames.Stdin) await input.WriteAsync(data);
                else if (type == HelperFrames.StdinClose) await input.DisposeAsync();
            }
        });
        try
        {
            await Task.WhenAny(attacher.Writing, reading);
        }
        finally
        {
            lock (_lock) _attachers.Remove(attacher);
            attacher.Output.Writer.TryComplete();
            try { await attacher.Writing; } catch (Exception) { }
        }
    }

    // A connection to the guest's port (another container's, on a network with it): the bytes both ways, then each
    // direction's end passed on as a half-close
    private async Task ConnectAsync(NetworkStream stream, SemaphoreSlim gate, int port)
    {
        if (port is < 1 or > 65535) throw new ContainerException($"invalid port {port}");
        var running = _engine.Containers.GetRunning(id) ?? throw new ContainerConflictException($"container {id[..12]} is not running");
        await using var guest = await running.Sandbox.Machine.ConnectGuestAsync(port, TimeSpan.FromSeconds(20));
        await RespondAsync(stream, gate, HelperResponse.Success);
        var toGuest = Task.Run(async () =>
        {
            byte[] buffer = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0) await guest.WriteAsync(buffer.AsMemory(0, n));
            guest.ShutdownSend();
        });
        var fromGuest = Task.Run(async () =>
        {
            byte[] buffer = new byte[64 * 1024];
            int n;
            while ((n = await guest.ReadAsync(buffer)) > 0) await stream.WriteAsync(buffer.AsMemory(0, n));
            stream.Socket.Shutdown(SocketShutdown.Send);
        });
        // Until both directions end, or one fails (which ends the other with the streams' disposal)
        var first = await Task.WhenAny(toGuest, fromGuest);
        if (first.IsFaulted) return;
        try { await (first == toGuest ? fromGuest : toGuest); }
        catch (Exception) { }
    }

    private async Task ExecAsync(Stream stream, SemaphoreSlim gate, HelperRequest request)
    {
        var process = await _engine.Containers.StartGuestExecAsync(id, request.Command ?? [], new ContainerExecOptions
        {
            Environment = request.Environment,
            WorkingDirectory = request.WorkingDirectory,
            User = request.User,
            Tty = request.Tty,
            ConsoleSize = request.Columns > 0 && request.Rows > 0 ? new TerminalSize(request.Columns, request.Rows) : null,
        }, CancellationToken.None);
        await using (process)
        {
            await RespondAsync(stream, gate, HelperResponse.Success);
            if (!request.Stdin) await process.StandardInput.DisposeAsync();
            var output = Task.WhenAll(PumpAsync(process.StandardOutput, HelperFrames.Stdout), PumpAsync(process.StandardError, HelperFrames.Stderr));
            // The client's frames: its input until it closes it, and a terminal's sizes
            if (request.Stdin || process.IsTerminal)
                _ = Task.Run(async () =>
                {
                    bool open = request.Stdin;
                    try
                    {
                        while (await HelperFrames.ReadAsync(stream) is var (type, data))
                        {
                            switch (type)
                            {
                                case HelperFrames.Stdin when open:
                                    await process.StandardInput.WriteAsync(data);
                                    break;
                                case HelperFrames.StdinClose when open && !process.IsTerminal:
                                    open = false;
                                    await process.StandardInput.DisposeAsync();
                                    break;
                                case HelperFrames.Resize when process.IsTerminal && HelperFrames.DecodeSize(data) is { } size:
                                    await process.ResizeAsync(size.Columns, size.Rows);
                                    break;
                            }
                        }
                    }
                    catch (Exception) { }
                    if (open) try { await process.StandardInput.DisposeAsync(); } catch (Exception) { }
                });

            HelperExit exit;
            try
            {
                var status = await process.Exited;
                exit = new HelperExit { ExitCode = status.ShellExitCode, Signal = status.Signal };
            }
            catch (GuestProcessException)
            {
                exit = new HelperExit { ExitCode = 255 };
            }
            try { await output.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            await HelperFrames.WriteAsync(stream, gate, HelperFrames.Exit, JsonSerializer.SerializeToUtf8Bytes(exit, HelperJson.Default.HelperExit));
        }

        async Task PumpAsync(Stream source, byte type)
        {
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
                await HelperFrames.WriteAsync(stream, gate, type, buffer.AsMemory(0, read));
        }
    }
}

/// <summary>The engine's side of the helper: starting it, and its requests.</summary>
internal static class HelperClient
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Starts a container's helper process and waits for its socket; returns the socket's path.</summary>
    public static async Task<string> LaunchAsync(SandboxHelperCommand helper, string store, string id, ContainerEngineOptions options, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(helper.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,        // on Windows, a console of its own: the starter's Ctrl+C is not its
            WorkingDirectory = store,
        };
        foreach (string argument in helper.Arguments) start.ArgumentList.Add(argument);
        foreach (string argument in (string[])["--store", store, "--id", id]) start.ArgumentList.Add(argument);
        if (options.KernelPath is { } kernel)
        {
            start.ArgumentList.Add("--kernel");
            start.ArgumentList.Add(Path.GetFullPath(kernel));
        }
        if (!options.Precompile) start.ArgumentList.Add("--no-precompile");

        using var process = Process.Start(start) ?? throw new ContainerException($"the sandbox helper {helper.FileName} did not start");
        process.StandardInput.Close();
        string? line;
        try
        {
            line = await process.StandardOutput.ReadLineAsync(cancellationToken).AsTask().WaitAsync(ReadyTimeout, cancellationToken);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            if (e is OperationCanceledException) throw;
            throw new ContainerException($"the sandbox helper of container {id[..12]} did not answer in {ReadyTimeout.TotalSeconds} s");
        }
        if (line == "ready")
        {
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            return HelperPaths.Socket(store, id);
        }
        string detail = line?.StartsWith("error: ", StringComparison.Ordinal) == true ? line["error: ".Length..] : line ?? "";
        if (line is null)
        {
            try { detail = (await process.StandardError.ReadToEndAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)).Trim(); }
            catch (TimeoutException) { }
        }
        throw new ContainerException($"the sandbox helper of container {id[..12]} failed{(detail.Length > 0 ? ": " + detail : "")}");
    }

    private static async Task<NetworkStream> ConnectAsync(string socket, CancellationToken cancellationToken)
    {
        try { return await HelperPaths.ConnectAsync(socket, cancellationToken); }
        catch (SocketException e)
        {
            throw new ContainerException($"cannot reach the container's sandbox helper ({socket}): {e.Message}", e);
        }
    }

    private static async Task<HelperResponse> SendAsync(Stream stream, SemaphoreSlim gate, HelperRequest request, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        await HelperFrames.WriteLineAsync(stream, gate, request, HelperJson.Default.HelperRequest, cancellationToken);
        while (true)
        {
            var response = await HelperFrames.ReadLineAsync(stream, HelperJson.Default.HelperResponse, cancellationToken)
                ?? throw new ContainerException("the container's sandbox helper ended without an answer");
            if (response.Progress is { } stage)
            {
                progress?.Invoke(new KernelPrecompileProgress(stage, response.Loaded, response.Total));
                continue;
            }
            return response.Ok ? response : throw response.ToException();
        }
    }

    /// <summary>A request with a plain answer (start, kill, stop).</summary>
    public static async Task RequestAsync(string socket, HelperRequest request, Action<KernelPrecompileProgress>? progress, CancellationToken cancellationToken)
    {
        await using var stream = await ConnectAsync(socket, cancellationToken);
        try { await SendAsync(stream, new SemaphoreSlim(1, 1), request, progress, cancellationToken); }
        catch (IOException e) { throw new ContainerException($"the container's sandbox helper went away: {e.Message}", e); }
    }

    /// <param name="terminal">The main process runs on a terminal: closing the input given does not close it.</param>
    public static async Task<ContainerAttachment> AttachAsync(string socket, bool stdin, ContainerOutputHandler? output, CancellationToken cancellationToken, bool terminal = false)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        var gate = new SemaphoreSlim(1, 1);
        try { await SendAsync(stream, gate, new HelperRequest { Op = "attach", Stdin = stdin }, null, cancellationToken); }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        var exited = Task.Run(async () =>
        {
            try
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                {
                    switch (type)
                    {
                        case HelperFrames.Stdout or HelperFrames.Stderr:
                            try { output?.Invoke(type == HelperFrames.Stderr ? ContainerStream.StandardError : ContainerStream.StandardOutput, data); }
                            catch (Exception) { }
                            break;
                        case HelperFrames.Exit:
                            var exit = JsonSerializer.Deserialize(data, HelperJson.Default.HelperExit)!;
                            return new ContainerExitStatus(exit.ExitCode, exit.Signal);
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or JsonException or InvalidDataException) { }
            return (ContainerExitStatus?)null;
        });
        return new ContainerAttachment(stdin ? new FrameWriteStream(stream, gate, closable: !terminal) : null, exited, () => stream.DisposeAsync());
    }

    /// <summary>Connects to a port of the container's guest through its helper.</summary>
    public static async Task<PeerConnection> ConnectPortAsync(string socket, int port, CancellationToken cancellationToken)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        try
        {
            await SendAsync(stream, new SemaphoreSlim(1, 1), new HelperRequest { Op = "connect", Port = port }, null, cancellationToken);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        return new PeerConnection(stream, () =>
        {
            try { stream.Socket.Shutdown(SocketShutdown.Send); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        });
    }

    public static async Task<ContainerProcess> ExecAsync(string socket, HelperRequest request, CancellationToken cancellationToken)
    {
        var stream = await ConnectAsync(socket, cancellationToken);
        var gate = new SemaphoreSlim(1, 1);
        try { await SendAsync(stream, gate, request, null, cancellationToken); }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        // No back-pressure: a reader of only one of the streams must not stall the other
        var stdout = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var stderr = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var exited = Task.Run(async () =>
        {
            try
            {
                while (await HelperFrames.ReadAsync(stream) is var (type, data))
                {
                    switch (type)
                    {
                        case HelperFrames.Stdout: await stdout.Writer.WriteAsync(data); break;
                        case HelperFrames.Stderr: await stderr.Writer.WriteAsync(data); break;
                        case HelperFrames.Exit:
                            var exit = JsonSerializer.Deserialize(data, HelperJson.Default.HelperExit)!;
                            return new ContainerExitStatus(exit.ExitCode, exit.Signal);
                    }
                }
                throw new ContainerException("the container's sandbox helper ended before the process did");
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                throw new ContainerException($"the container's sandbox helper went away: {e.Message}", e);
            }
            finally
            {
                await stdout.Writer.CompleteAsync();
                await stderr.Writer.CompleteAsync();
            }
        });
        return new ContainerProcess(new FrameWriteStream(stream, gate, closable: !request.Tty), stdout.Reader.AsStream(), stderr.Reader.AsStream(), exited, () => stream.DisposeAsync(),
            request.Tty ? (size, cancellationToken) => HelperFrames.WriteAsync(stream, gate, HelperFrames.Resize, HelperFrames.EncodeSize(size), cancellationToken) : null);
    }

    /// <summary>
    /// A stream whose writes go to the helper as standard input frames; disposing it closes that input (unless it is a
    /// terminal's, which has no end).
    /// </summary>
    private sealed class FrameWriteStream(Stream stream, SemaphoreSlim gate, bool closable = true) : Stream
    {
        private int _closed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed != 0, this);
            if (buffer.Length > 0) await HelperFrames.WriteAsync(stream, gate, HelperFrames.Stdin, buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask DisposeAsync()
        {
            if (!closable || Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { await HelperFrames.WriteAsync(stream, gate, HelperFrames.StdinClose, ReadOnlyMemory<byte>.Empty); }
            catch (Exception) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

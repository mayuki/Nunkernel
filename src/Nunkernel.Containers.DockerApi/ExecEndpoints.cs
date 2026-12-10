using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Nunkernel.Containers.DockerApi.Http;

namespace Nunkernel.Containers.DockerApi;

/// <summary><c>/containers/{id}/exec</c> and <c>/exec/...</c>: create, start (on the hijacked connection), inspect.</summary>
internal static class ExecEndpoints
{
    public static void Map(Router router)
    {
        router.Map("POST", "/containers/{id}/exec", CreateAsync);
        router.Map("POST", "/exec/{id}/start", StartAsync);
        router.Map("GET", "/exec/{id}/json", InspectAsync);
        router.Map("POST", "/exec/{id}/resize", ResizeAsync);
    }

    private static ExecInstance Get(ApiContext context)
        => context.State.Execs.TryGetValue(context.Route("id"), out var exec) ? exec : throw new DockerApiException(404, $"No such exec instance: {context.Route("id")}");

    private static async Task CreateAsync(ApiContext context)
    {
        if (context.State.Reapers.Find(context.Route("id")) is { } reaper)
            throw new DockerApiException(409, $"Container {reaper.Id} cannot run processes (the reaper is part of the server)");
        var body = await context.ReadJsonAsync();
        var container = context.Engine.Containers.Get(context.Route("id"));
        var info = container.Info;
        if (info.Status != ContainerStatus.Running) throw new DockerApiException(409, info.Status == ContainerStatus.Restarting ? $"Container {info.Id} is restarting, wait until the container is running" : $"Container {info.Id} is not running");
        var command = Json.Strings(body, "Cmd") ?? [];
        if (command.Count == 0) throw new DockerApiException(400, "No exec command specified");
        var env = new Dictionary<string, string>();
        foreach (string pair in Json.Strings(body, "Env") ?? [])
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) env[pair[..eq]] = pair[(eq + 1)..];
        }
        var exec = new ExecInstance
        {
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            ContainerId = info.Id,
            Command = command,
            Environment = env,
            WorkingDirectory = Json.Str(body, "WorkingDir") is { Length: > 0 } dir ? dir : null,
            User = Json.Str(body, "User") is { Length: > 0 } user ? user : null,
            AttachStdin = Json.Bool(body, "AttachStdin"),
            AttachStdout = Json.Bool(body, "AttachStdout"),
            AttachStderr = Json.Bool(body, "AttachStderr"),
            Tty = Json.Bool(body, "Tty"),
            ConsoleSize = DockerSpecs.ParseConsoleSize(Json.Array(body, "ConsoleSize")),
            DetachKeys = Json.Str(body, "DetachKeys") is { Length: > 0 } keys ? keys : null,
            Privileged = Json.Bool(body, "Privileged"),
        };
        DetachKeys.Parse(exec.DetachKeys);
        context.State.Execs[exec.Id] = exec;
        context.State.Events.Publish("container", $"exec_create: {string.Join(' ', command)}", info.Id, EventHub.ContainerAttributes(info));
        await context.JsonAsync(new JsonObject { ["Id"] = exec.Id }, 201);
    }

    private static async Task StartAsync(ApiContext context)
    {
        var exec = Get(context);
        var body = await context.ReadJsonAsync();
        bool detach = Json.Bool(body, "Detach");
        // The start's Tty is the create's (Docker takes either); its ConsoleSize, the size to start with
        bool tty = exec.Tty || Json.Bool(body, "Tty");
        var size = DockerSpecs.ParseConsoleSize(Json.Array(body, "ConsoleSize")) ?? exec.ConsoleSize;
        if (!exec.TryBegin()) throw new DockerApiException(409, $"Exec {exec.Id} has already run");
        var container = context.Engine.Containers.Get(exec.ContainerId);
        var info = container.Info;
        ContainerProcess process;
        try
        {
            if (info.Status != ContainerStatus.Running) throw new DockerApiException(409, info.Status == ContainerStatus.Restarting ? $"Container {info.Id} is restarting, wait until the container is running" : $"Container {info.Id} is not running");
            process = await container.StartExecAsync(exec.Command, new ContainerExecOptions
            {
                Environment = exec.Environment.Count > 0 ? exec.Environment : null,
                WorkingDirectory = exec.WorkingDirectory,
                User = exec.User,
                Tty = tty,
                ConsoleSize = size,
            }, CancellationToken.None);
        }
        catch (Exception e)
        {
            exec.End(126);
            exec.Started.TrySetException(e);
            throw;
        }
        exec.Started.TrySetResult(process);
        context.State.Events.Publish("container", $"exec_start: {string.Join(' ', exec.Command)}", info.Id, EventHub.ContainerAttributes(info));

        if (detach)
        {
            _ = Task.Run(async () =>
            {
                await using (process)
                {
                    await process.StandardInput.DisposeAsync();
                    var drain = Task.WhenAll(process.StandardOutput.CopyToAsync(Stream.Null), process.StandardError.CopyToAsync(Stream.Null));
                    var status = await process.Exited;
                    await drain.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
                    exec.End(status.ExitCode);
                    context.State.Events.Publish("container", "exec_die", info.Id, ExecAttributes(info, exec));
                }
            });
            await context.NoContentAsync(200);
            return;
        }

        var hijacked = await context.Response.HijackAsync(StreamFramer.ContentTypeFor(tty));
        var framer = new StreamFramer(hijacked, multiplexed: !tty);
        // With a terminal, the end of the client's input or the detach keys in it end the attachment, not the process,
        // whose output then goes nowhere until it ends
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (exec.AttachStdin) _ = PumpInputAsync(hijacked, process.StandardInput, tty ? DetachKeys.Parse(exec.DetachKeys) : null, detached);
        else await process.StandardInput.DisposeAsync();
        var finished = Task.Run(async () =>
        {
            await using (process)
            {
                // With a terminal, both outputs are one raw stream
                var stdout = CopyAsync(process.StandardOutput, exec.AttachStdout, StreamFramer.Stdout);
                var stderr = CopyAsync(process.StandardError, exec.AttachStderr, tty ? StreamFramer.Stdout : StreamFramer.Stderr);
                ContainerExitStatus status;
                try { status = await process.Exited; }
                catch (Exception e) when (e is ContainerException or GuestProcessException) { status = new ContainerExitStatus(255); }
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
                // The exit code is there before the client sees the end (it inspects next)
                exec.End(status.ExitCode);
                context.State.Events.Publish("container", "exec_die", info.Id, ExecAttributes(info, exec));
            }
        });
        await Task.WhenAny(finished, detached.Task);
        hijacked.CloseWrite();

        async Task CopyAsync(Stream source, bool attached, byte streamType)
        {
            byte[] buffer = new byte[16 * 1024];
            bool clientGone = false;
            try
            {
                int n;
                while ((n = await source.ReadAsync(buffer)) > 0)
                {
                    if (!attached || clientGone || detached.Task.IsCompleted) continue;
                    try { await framer.WriteAsync(streamType, buffer.AsMemory(0, n)); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { clientGone = true; }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }
    }

    // An exec's terminal (h and w), once it has started (Docker waits for that up to 5 s: the client resizes as it starts)
    private static async Task ResizeAsync(ApiContext context)
    {
        var exec = Get(context);
        long rows = context.QueryLong("h") ?? 0, columns = context.QueryLong("w") ?? 0;
        if (rows is < 0 or > 0xFFFF || columns is < 0 or > 0xFFFF) throw new FormatException($"invalid terminal size {columns}x{rows}");
        ContainerProcess process;
        try { process = await exec.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), context.Aborted); }
        catch (TimeoutException) { throw new DockerApiException(500, "timeout waiting for exec session ready"); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new DockerApiException(409, $"Exec {exec.Id} did not start: {e.Message}"); }
        if (rows > 0 && columns > 0 && process.IsTerminal && exec.Running)
        {
            try { await process.ResizeAsync((int)columns, (int)rows, context.Aborted); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or Nunkernel.Devices.VsockException or System.Net.Sockets.SocketException) { } // it ended meanwhile
        }
        await context.NoContentAsync(200);
    }

    private static Dictionary<string, string> ExecAttributes(ContainerInfo info, ExecInstance exec)
        => new(EventHub.ContainerAttributes(info)) { ["execID"] = exec.Id, ["exitCode"] = exec.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "" };

    // What the client sends goes to the process until the client closes its side (or the connection ends), which
    // closes the process's input; with a terminal (detach keys given), that or the keys end the attachment instead
    private static async Task PumpInputAsync(HijackedStream connection, Stream input, byte[]? detachKeys, TaskCompletionSource detached)
    {
        try
        {
            if (detachKeys is not null) await DetachKeys.CopyAsync(connection, input, detachKeys);
            else await connection.CopyToAsync(input);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
        finally
        {
            if (detachKeys is not null) detached.TrySetResult();
            else
            {
                try { await input.DisposeAsync(); }
                catch (Exception) { }
            }
        }
    }

    private static Task InspectAsync(ApiContext context)
    {
        var exec = Get(context);
        return context.JsonAsync(new JsonObject
        {
            ["CanRemove"] = false,
            ["ContainerID"] = exec.ContainerId,
            ["DetachKeys"] = exec.DetachKeys ?? "",
            ["ExitCode"] = exec.ExitCode,
            ["ID"] = exec.Id,
            ["OpenStderr"] = exec.AttachStderr,
            ["OpenStdin"] = exec.AttachStdin,
            ["OpenStdout"] = exec.AttachStdout,
            ["ProcessConfig"] = new JsonObject
            {
                ["arguments"] = DockerShapes.Strings(exec.Command.Skip(1)),
                ["entrypoint"] = exec.Command[0],
                ["privileged"] = exec.Privileged,
                ["tty"] = exec.Tty,
                ["user"] = exec.User ?? "",
            },
            ["Running"] = exec.Running,
            ["Pid"] = 0,
        });
    }
}

/// <summary>A process made by <c>POST /containers/{id}/exec</c>, run once by <c>POST /exec/{id}/start</c>.</summary>
internal sealed class ExecInstance
{
    private int _state; // 0 created, 1 running, 2 exited

    public required string Id { get; init; }
    public required string ContainerId { get; init; }
    public required IReadOnlyList<string> Command { get; init; }
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }
    public bool AttachStdin { get; init; }
    public bool AttachStdout { get; init; }
    public bool AttachStderr { get; init; }
    public bool Tty { get; init; }
    public TerminalSize? ConsoleSize { get; init; }
    public string? DetachKeys { get; init; }
    public bool Privileged { get; init; }

    /// <summary>The process, once it has started (for resizing its terminal).</summary>
    public TaskCompletionSource<ContainerProcess> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Running => Volatile.Read(ref _state) == 1;

    /// <summary>Null until it has exited, as Docker reports it.</summary>
    public int? ExitCode { get; private set; }

    public bool TryBegin() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    public void End(int exitCode)
    {
        ExitCode = exitCode;
        Volatile.Write(ref _state, 2);
    }
}

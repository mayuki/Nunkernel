using System.IO;
using System.Text;
using Nunkernel.Devices;
using Nunkernel.Networking;
using Nunkernel.Wayland.Link;

namespace Nunkernel.Desktop.Windows;

/// <summary>What the desktop boots.</summary>
internal sealed record SessionOptions
{
    public string Distro { get; init; } = "debian";
    public int MemoryMiB { get; init; } = 2048;
    /// <summary>The persistent data disk (installed packages survive restarts); created when missing.</summary>
    public string DataDisk { get; init; } = Path.Combine(DistroImages.DefaultCacheDirectory, "..", "desktop", "debian-data.img");
    public bool Precompile { get; init; } = true;
    /// <summary>
    /// The guest's CPUs (<see cref="LinuxMachineOptions.Cpus"/>): more than one run the SMP kernel, and apps that
    /// compute at the same time do so on as many of the host's processors.
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>
    /// GL apps render on this machine's GPU: the guest gets a virtio-gpu card with 3D, when the native renderer is
    /// there (virglrenderer; without it, or without this, there is no card and GL apps render in software).
    /// </summary>
    public bool Gl { get; init; } = true;
    /// <summary>
    /// The guest's code runs on the host's own engine instead of kwemu's JIT, as with the CLI's <c>--cpu-native</c>
    /// (<see cref="LinuxMachineOptions.EnableGuestCpu"/>, docs/guest-cpu-engine.md): AArch64 translated straight
    /// to x64 machine code, with an engine for every guest CPU. Experimental, and off unless asked for.
    /// </summary>
    public bool CpuNative { get; init; }
}

/// <summary>
/// The guest: a Linux machine booted with kwshm and <c>kw.wayland=1</c>, so its relay (wlandr) serves Wayland apps
/// and dials the host's compositor on vsock port 1023 when the first app connects. Where the guest has a virtio-gpu
/// render node, the relay names GL apps' buffers by GPU resource, which the compositor reads from the card's renderer.
/// </summary>
internal sealed class GuestSession(CompositorHost host) : IAsyncDisposable
{
    /// <summary>The vsock port the guest's relay dials (wland's convention).</summary>
    public const uint WaylandPort = 1023;

    private readonly CancellationTokenSource _cts = new();
    private LinuxMachine? _machine;
    private NetStack? _network;
    private VsockListener? _listener;

    /// <summary>Log lines (on any thread).</summary>
    public event Action<string>? Log;

    /// <summary>The kernel exited.</summary>
    public event Action<string>? Exited;

    public LinuxMachine? Machine => _machine;

    public async Task StartAsync(SessionOptions options, CancellationToken cancellationToken = default)
    {
        Log?.Invoke($"[host] fetching the {options.Distro} image");
        string distro = await DistroImages.FetchAsync(options.Distro, new DistroFetchOptions
        {
            Progress = p => Log?.Invoke($"[host] {p.Stage} {p.Name}{(p.Total is { } t && t > 0 ? $" {p.Loaded * 100 / t}%" : "")}"),
        }, cancellationToken).ConfigureAwait(false);

        string dataDisk = Path.GetFullPath(options.DataDisk);
        Directory.CreateDirectory(Path.GetDirectoryName(dataDisk)!);
        _network = new NetStack(new NetStackOptions { HostLoopback = true });
        var console = new ConsoleLines(line => Log?.Invoke($"[console] {line}"));
        _machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            MemoryMiB = options.MemoryMiB,
            Cpus = options.Cpus,
            DistroImage = distro,
            DataDiskPath = dataDisk,
            ExtraCommandLine = "kw.wayland=1",
            EnableShm = true,
            // 3D or no card at all: a card without it would only be a display nothing shows
            Gpu = options.Gl ? new VirtioGpuOptions { Virgl = VirglMode.Required } : null,
            EnableGuestCpu = options.CpuNative,
            Precompile = options.Precompile,
            PrecompilerOptions = new KernelPrecompilerOptions { Progress = p => Log?.Invoke($"[host] precompile: {p.Stage}") },
            Network = _network,
            ConsoleSize = (120, 40),
            ConsoleOutput = data => console.Write(data),
            ConsoleCaptureLimit = 0,
            Log = msg => Log?.Invoke($"[host] {msg}"),
        });
        _ = _machine.Completion.ContinueWith(t =>
        {
            string why = t.IsCompletedSuccessfully ? t.Result.ToString() : t.Exception?.GetBaseException().Message ?? "?";
            Exited?.Invoke(why);
        }, TaskScheduler.Default);

        // A kernel file without an SMP kernel has one CPU whatever was asked for
        Log?.Invoke($"[host] booting ({options.MemoryMiB} MiB, {_machine.Cpus} CPU{(_machine.Cpus == 1 ? "" : "s")}, data disk {dataDisk})");
        await _machine.StartAsync(cancellationToken).ConfigureAwait(false);
        Log?.Invoke($"[host] {_machine.Banner}");
        // (Where there is no engine, the kernel's host has said why, and kwemu runs the guest's code as ever)
        if (_machine.GuestCpuStatistics is not null) Log?.Invoke("[host] guest code runs as machine code of the host's own engine (--cpu-native)");

        var shm = _machine.Shm ?? throw new InvalidOperationException("the kernel has no kwshm device");
        var buffers = new KwshmBufferSource(shm);
        var gpu = _machine.Gpu is { Is3D: true } card ? new VirtioGpuSource(card) : null;
        Log?.Invoke(gpu is null ? "[host] GL apps render in software" : $"[host] GL apps render on {_machine.Gpu!.Renderer}");
        _listener = _machine.Vsock!.Listen(WaylandPort, connection =>
        {
            Log?.Invoke("[host] the Wayland relay connected");
            var link = new StreamLinkTransport(connection.AsStream());
            _ = host.ServeAsync(link, buffers, gpu, _cts.Token).ContinueWith(_ => Log?.Invoke("[host] the Wayland relay disconnected"), TaskScheduler.Default);
        });
    }

    /// <summary>
    /// Runs a shell command in the guest with the Wayland session's environment (wland sets XDG_RUNTIME_DIR,
    /// WAYLAND_DISPLAY and the toolkit hints), its output going to <paramref name="output"/> line by line.
    /// </summary>
    public async Task<int> RunAsync(string command, Action<string> output, bool wayland = true, string? user = null, CancellationToken cancellationToken = default)
    {
        var machine = _machine ?? throw new InvalidOperationException("the guest is not running");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        string[] args = wayland ? ["wland", "sh", "-lc", command] : ["sh", "-lc", command];
        await using var process = await machine.SpawnAsync(args[0], args[1..], new GuestProcessOptions { User = user }, linked.Token).ConfigureAwait(false);
        await process.StandardInput.DisposeAsync().ConfigureAwait(false);
        var stdout = PumpAsync(process.StandardOutput, output, linked.Token);
        var stderr = PumpAsync(process.StandardError, output, linked.Token);
        var status = await process.Exited.WaitAsync(linked.Token).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        return status.ShellExitCode;
    }

    private static async Task PumpAsync(Stream stream, Action<string> output, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line) output(line);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        // What the engine did, for the log (the CLI's -v says the same at its end)
        if (_machine?.GuestCpuStatistics is { } cpu)
        {
            var e = cpu.Engine;
            Log?.Invoke($"[host] cpu: {cpu.NativeInstructions:N0} instructions as machine code, {cpu.Interpreted:N0} interpreted in {cpu.InterpreterCalls:N0} calls; " +
                $"{e.Blocks:N0} blocks of {e.Instructions:N0} instructions translated in {e.TranslateTime.TotalMilliseconds:F0} ms, {(e.CodeBytes + e.StubBytes) / (1024 * 1024):N0} MiB of code; " +
                $"{e.NativeExits:N0} exits from machine code ({e.LinkExits:N0} to link, {e.IndirectMisses:N0} indirect, {e.TlbFills:N0} TLB fills, {e.HandBacks:N0} handed back); " +
                $"{e.Switches:N0} changes of the address space ({e.BroughtBack:N0} entries brought back in {e.SwitchTime.TotalMilliseconds:F0} ms)");
        }
        if (_machine is not null) await _machine.DisposeAsync().ConfigureAwait(false);
        _network?.Dispose();
        _cts.Dispose();
    }

    /// <summary>Splits console output into lines (escape sequences dropped).</summary>
    private sealed class ConsoleLines(Action<string> onLine)
    {
        private readonly StringBuilder _line = new();
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private readonly object _gate = new();

        public void Write(ReadOnlySpan<byte> data)
        {
            Span<char> chars = data.Length <= 2048 ? stackalloc char[data.Length + 4] : new char[data.Length + 4];
            lock (_gate)
            {
                int n = _decoder.GetChars(data, chars, flush: false);
                bool escape = false;
                foreach (char c in chars[..n])
                {
                    if (escape)
                    {
                        if (char.IsAsciiLetter(c)) escape = false;
                        continue;
                    }
                    switch (c)
                    {
                        case '\x1b': escape = true; break;
                        case '\n':
                            onLine(_line.ToString());
                            _line.Clear();
                            break;
                        case '\r': break;
                        default:
                            if (c >= ' ' || c == '\t') _line.Append(c);
                            break;
                    }
                }
            }
        }
    }
}

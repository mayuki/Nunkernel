using System.Text;
using Nunkernel.Devices;
using Nunkernel.Host;
using Nunkernel.Networking;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel;

/// <summary>Receives console output. Called on a kernel thread.</summary>
public delegate void ConsoleOutputHandler(ReadOnlySpan<byte> data);

/// <summary>The state of a <see cref="LinuxMachine"/>.</summary>
public enum LinuxMachineState
{
    /// <summary>Created but not started.</summary>
    Created,
    /// <summary>Precompiling or compiling the kernel and starting it.</summary>
    Starting,
    /// <summary>The kernel is running.</summary>
    Running,
    /// <summary>A stop was requested.</summary>
    Stopping,
    /// <summary>Ended by power off, halt or restart, or stopped by the host.</summary>
    Stopped,
    /// <summary>Ended by a panic, a trap, a host error or a failed start.</summary>
    Faulted,
}

public sealed record LinuxMachineOptions
{
    /// <summary>The kernel (unkernel.wasm or vmlinux32.wasm). When null, <see cref="LinuxMachine.FindKernel"/> looks for one.</summary>
    public string? KernelPath { get; init; }
    /// <summary>Guest memory in MiB.</summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>The kernel command line. When null, the bundled one is used.</summary>
    public string? CommandLine { get; init; }
    /// <summary>Parameters appended to the command line (the given one or the bundled one), such as <c>kw.wayland=1</c>.</summary>
    public string? ExtraCommandLine { get; init; }
    /// <summary>The initramfs. Null uses the bundled one; an empty array means none.</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>The console size.</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; } = (80, 24);
    /// <summary>Console output (raw bytes).</summary>
    public ConsoleOutputHandler? ConsoleOutput { get; init; }
    /// <summary>
    /// The maximum number of characters of console output kept for <see cref="LinuxMachine.ConsoleText"/> and
    /// <see cref="LinuxMachine.WaitForConsoleOutputAsync"/>. 0 disables the capture.
    /// </summary>
    public int ConsoleCaptureLimit { get; init; } = 1024 * 1024;
    /// <summary>Host errors (panics, traps, fatal errors). The exit reason is also in <see cref="LinuxMachine.ExitResult"/>.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Verbose host diagnostics.</summary>
    public Action<string>? Trace { get; init; }
    /// <summary>
    /// A distro image file (an erofs or ext4 file system labelled kwroot, see <see cref="DistroImages"/>), attached
    /// read-only as the first disk. The bundled base initramfs mounts it under an overlay root and runs its init;
    /// changes to the root go to the data disk when there is one, else to memory.
    /// </summary>
    public string? DistroImage { get; init; }
    /// <summary>Disks attached after the distro image. The caller keeps ownership and disposes them.</summary>
    public IReadOnlyList<IBlockDevice> Disks { get; init; } = [];
    /// <summary>
    /// The persistent data disk (an ext4 file system labelled kwdata, mounted at /data), attached last. A missing file
    /// is created from the kernel's bundled template.
    /// </summary>
    public string? DataDiskPath { get; init; }
    /// <summary>Offer the vsock device, which <see cref="LinuxMachine.ExecuteAsync"/> and <see cref="LinuxMachine.SpawnAsync"/> need.</summary>
    public bool EnableVsock { get; init; } = true;
    /// <summary>
    /// Offer kwshm (/dev/kwshm in the guest, <see cref="LinuxMachine.Shm"/> on the host): guest shmem files read and
    /// written in place. The guest's Wayland relay passes its apps' buffers to the host through it. Off by default.
    /// </summary>
    public bool EnableShm { get; init; }
    /// <summary>
    /// Offer a virtio-gpu device with this display (/dev/dri/card0 and renderD128 in the guest,
    /// <see cref="LinuxMachine.Gpu"/> on the host): KMS for the guest's programs on one scanout. The guest renders in
    /// software, or with <see cref="VirtioGpuOptions.Virgl"/>, where the host can, on the host's OpenGL. Null, the
    /// default, for none.
    /// </summary>
    public VirtioGpuOptions? Gpu { get; init; }
    /// <summary>
    /// Offer rlcdev: character devices of the guest (<c>/dev/NAME</c>) whose open, read, write, ioctl, poll and close
    /// <see cref="ManagedDevice"/>s answer (<see cref="LinuxMachine.ManagedDevices"/>; docs/managed-devices.md). The
    /// nodes of <see cref="ManagedDevicesOptions.Devices"/> are there before the guest's init runs. Null, the default,
    /// offers nothing. The kernel needs the rlcdev driver; a machine with managed devices cannot be in a snapshot yet.
    /// </summary>
    public ManagedDevicesOptions? ManagedDevices { get; init; }
    /// <summary>
    /// The guest's Ethernet device, e.g. <c>new NetStack(new NetStackOptions { HostLoopback = true })</c> (a user-mode
    /// NAT: the guest is 10.0.2.15 and reaches what this process can reach). Null for no network. The caller keeps
    /// ownership and disposes it.
    /// </summary>
    public INetworkDevice? Network { get; init; }
    /// <summary>Offer kwemu's JIT tier (hot guest code translated to Wasm, then compiled to CIL); false interprets only.</summary>
    public bool EnableJit { get; init; } = true;
    /// <summary>
    /// With the JIT: compiled blocks enter one another by tail calls instead of returning to kwemu's run loop for every
    /// transfer (upstream's chaining), which is what branchy guest code spends much of its time on. On by default.
    /// </summary>
    public bool EnableJitChaining { get; init; } = true;
    /// <summary>
    /// With the JIT: compiled guest code works on kwemu's register file directly instead of copying the guest's
    /// registers into locals when a module is entered and back when it is left, which is what kwemu emits and is
    /// slower here: see <see cref="KernelOptions.EnableJitRegisterHomes"/>. On by default.
    /// </summary>
    public bool EnableJitRegisterHomes { get; init; } = true;
    /// <summary>
    /// With the JIT: the guest's vector and crypto instructions (AdvSIMD, AES, SHA, PMULL) are compiled too, to
    /// <see cref="System.Runtime.Intrinsics.Vector128{T}"/> operations; false leaves them to kwemu's interpreter. On by default.
    /// </summary>
    public bool EnableJitSimd { get; init; } = true;
    /// <summary>
    /// Run the guest's code on the host's own engine instead of kwemu's JIT (experimental, off by default): AArch64
    /// translated straight to machine code, kwemu's interpreter for what has no translation. See
    /// <see cref="KernelOptions.EnableGuestCpu"/>; x64 with AVX2 only (Linux and Windows), ignored elsewhere. The kernel runs
    /// rewritten for it (<see cref="KernelCpuHooks"/>), so its saved assembly is not used.
    /// </summary>
    public bool EnableGuestCpu { get; init; }
    /// <summary>
    /// With the JIT (a spike, off by default): the guest's hot code is compiled straight to x64 machine code where the
    /// native compiler can, instead of to CIL: see <see cref="KernelOptions.EnableJitNative"/>.
    /// </summary>
    public bool EnableJitNative { get; init; }
    /// <summary>
    /// With the JIT (a spike, off by default): native code first, and the hot modules compiled to CIL in the
    /// background: see <see cref="KernelOptions.EnableJitTiered"/>.
    /// </summary>
    public bool EnableJitTiered { get; init; }
    /// <summary>
    /// The kernel's functions that are too large for CoreCLR's JIT to optimize are compiled in several methods,
    /// kwemu's interpreter among them: see <see cref="KernelOptions.SplitKernelFunctions"/>. On by default. False
    /// runs the kernel with every function whole (to compare): a saved assembly (<see cref="UseKernelAssembly"/>) is
    /// only used then if it was saved so. A precompiled kernel (<see cref="Precompile"/>) has whole functions
    /// either way: crossgen2 optimizes them whatever their size.
    /// </summary>
    public bool SplitKernelFunctions { get; init; } = true;
    /// <summary>
    /// The guest's CPUs (1 to <see cref="KernelHost.MaxCpus"/>). One, the default, runs the bundle's UP kernel. More
    /// run its SMP kernel, which the bundle carries as a patch: every CPU is an instance of that kernel on one
    /// shared memory with threads of its own, so the guest's programs run at the same time, on as many of the
    /// host's processors. A kernel file without the patch runs on one CPU (unless it is an SMP kernel itself).
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>
    /// The threads that compile the guest JIT's modules in the background (guest code runs interpreted until its
    /// module is compiled). 0, the default: the machine's processors less one for the kernel, four at most. The
    /// CPUs of an SMP kernel share them.
    /// </summary>
    public int JitCompilerThreads { get; init; }
    /// <summary>
    /// Wake a guest task's thread on the processor of the task that hands over to it (Linux; ignored elsewhere): see
    /// <see cref="KernelOptions.PlaceTasks"/>. On by default.
    /// </summary>
    public bool PlaceTasks { get; init; } = true;
    /// <summary>
    /// Run the kernel precompiled to native code (ReadyToRun, see <see cref="KernelPrecompiler"/>) instead of compiling
    /// it to CIL at start-up: guest code runs a few percent faster (a tenth right after the start), and the kernel starts without
    /// compiling. The image is cached; when it is missing, <see cref="LinuxMachine.StartAsync"/> builds it first (about
    /// ten seconds, and crossgen2 is downloaded the first time). If that fails, the kernel is compiled at start-up.
    /// Off by default, so that nothing is built or downloaded unasked.
    /// </summary>
    public bool Precompile { get; init; }
    /// <summary>
    /// Run the kernel's saved assembly (<see cref="KernelAssembly"/>: <c>unkernel.cil.dll</c> next to the kernel, as
    /// the repository's <c>kernel/</c> has; <c>unkernel.smp.cil.dll</c> for the SMP kernel of several
    /// <see cref="Cpus"/>, every one of which runs a copy of it) instead of compiling the kernel to CIL at start-up,
    /// when it is current. On by default.
    /// </summary>
    public bool UseKernelAssembly { get; init; } = true;
    /// <summary>Where precompiled kernels are kept, where crossgen2 comes from, progress.</summary>
    public KernelPrecompilerOptions? PrecompilerOptions { get; init; }
    /// <summary>
    /// Run the guest on a guarded memory: address space is reserved behind it (8 GiB, inaccessible), and the kernel and
    /// the guest JIT's code access memory without bounds checks, which makes guest code markedly faster. An access out
    /// of bounds (a bug in the kernel or in generated code) then stops the whole process with an access violation,
    /// where a checked access ends the machine with a trap (<see cref="ExitKind.Trap"/>). False checks every access;
    /// so does a process that cannot reserve the address space.
    /// </summary>
    public bool GuardedMemory { get; init; } = true;
    /// <summary>
    /// Resume this snapshot (<see cref="LinuxMachine.SnapshotAsync"/>) instead of booting. It needs the same kernel, the
    /// same disks unchanged (<see cref="DistroImage"/>, <see cref="Disks"/> and <see cref="DataDiskPath"/> as they were;
    /// <see cref="KernelSnapshot.DistroDisk"/> names the distro image) and the same devices (<see cref="EnableVsock"/>,
    /// <see cref="Network"/> with the same MAC, <see cref="EnableShm"/>; no <see cref="Gpu"/>), and runs on the
    /// snapshot's CPUs: <see cref="Cpus"/>, <see cref="MemoryMiB"/>, <see cref="CommandLine"/>,
    /// <see cref="ExtraCommandLine"/> and <see cref="Initrd"/> do not apply. <see cref="LinuxMachine.StartAsync"/> fails
    /// with a <see cref="SnapshotException"/> naming what does not match. Mounts survive, given their directories again
    /// (<see cref="RestoreMounts"/>); programs and port forwards of the old machine do not (their vsock connections are
    /// reset in the guest), nor do the guest's TCP connections.
    /// </summary>
    public KernelSnapshot? Restore { get; init; }
    /// <summary>
    /// With <see cref="Restore"/>: the host directory for each mount the snapshot has (<see cref="VsockSnapshot.Mounts"/>),
    /// by guest path and read-only as it was. Each continues where it was, with the guest's open files opened again by
    /// path, and is in <see cref="LinuxMachine.Mounts"/> once the machine started. A restore without one for each mount of
    /// the snapshot, or with one for a path the snapshot has nothing mounted at, is refused (<see cref="LinuxMachine.MountAsync"/>
    /// mounts more).
    /// </summary>
    public IReadOnlyList<HostMount> RestoreMounts { get; init; } = [];

    /// <summary>
    /// Host commands: methods of the host that the guest runs as programs (<see cref="HostCommand"/>), served from the
    /// start. Their names are in the guest's /run/kw/bin once its kwtty answers (<see cref="LinuxMachine.SpawnAsync"/>
    /// and <see cref="LinuxMachine.ExecuteAsync"/> wait for that: <see cref="HostCommandTable.Ready"/>), and their paths
    /// from the first process on where the initramfs can carry a link (in the base shell's root, or under a directory
    /// that the kw layer above a distro's root has, such as /usr/bin or /usr/local/bin), else from the first sync.
    /// With <see cref="Restore"/>, what the snapshot's guest had is replaced by these. Needs <see cref="EnableVsock"/>.
    /// <see cref="LinuxMachine.Commands"/> adds and removes commands while the machine runs.
    /// </summary>
    public IReadOnlyList<HostCommand> Commands { get; init; } = [];
}

/// <summary>Statistics of the running kernel.</summary>
/// <param name="TaskSwitches">Switches from one guest task to another.</param>
/// <param name="TaskThreads">Host threads started for tasks (a dead task's thread runs the next new task).</param>
/// <param name="Idles">Times the kernel had nothing to run and waited for an event.</param>
/// <param name="TasksStarted">Tasks started: the guest's processes and threads, and the kernel's own threads.</param>
public sealed record LinuxMachineStatistics(long TaskSwitches, int TaskThreads, long Idles, int TasksStarted = 0);

/// <summary>
/// A virtual machine that runs the unkernel Linux kernel (Wasm) compiled to CIL.
/// An instance can be started only once.
/// </summary>
public sealed class LinuxMachine : IAsyncDisposable
{
    private readonly LinuxMachineOptions _options;
    private readonly WasmModule _module;
    // The module is the SMP kernel that the kernel file carries as a patch, not the file's own kernel: its saved
    // assembly is the other one next to the file (KernelAssembly.GetSmpPath)
    private readonly bool _patched;
    private readonly KernelHost _host;
    private readonly TaskCompletionSource<ExitResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private LinuxMachineState _state = LinuxMachineState.Created;
    private Task? _starting;
    private bool _completed;

    // Captured console output (positions count characters from the start of the output)
    private readonly StringBuilder _console = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _consoleBase;
    private long _readPosition;
    private TaskCompletionSource _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly List<IBlockDevice> _ownedDisks = [];

    private LinuxMachine(string kernelPath, LinuxMachineOptions options)
    {
        _options = options;
        KernelPath = kernelPath;
        if (options.Commands.Count > 0 && !options.EnableVsock)
            throw new HostCommandException("ENODEV", "host commands need the vsock device (LinuxMachineOptions.EnableVsock)");
        if (options.Commands.GroupBy(c => c.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new ArgumentException($"two host commands are named {twice.Key}", nameof(options));
        // A restored machine runs on the snapshot's CPUs (each task is held on the CPU it ran on)
        int cpus = options.Restore?.Cpus ?? options.Cpus;
        var kernel = ParsedKernel.For(kernelPath, options);
        _patched = kernel.Patched;
        foreach (string message in kernel.Traces) options.Trace?.Invoke(message);
        foreach (string message in kernel.Logs) options.Log?.Invoke(message);
        var module = _module = kernel.Module;
        var disks = new List<IBlockDevice>();
        try
        {
            if (options.DistroImage is { } distro)
            {
                var image = new FileBlockDevice(distro, readOnly: true) { SnapshotKind = "distro" };
                _ownedDisks.Add(image);
                disks.Add(image);
            }
            disks.AddRange(options.Disks);
            if (options.DataDiskPath is { } data)
            {
                if (!File.Exists(data) && options.Restore is not null)
                    throw new SnapshotException($"snapshot: the data disk {data} does not exist");
                if (!File.Exists(data))
                {
                    var template = KernelHost.GetBundledDataDiskTemplate(module)
                        ?? throw new InvalidOperationException($"the data disk {data} does not exist and the kernel has no data disk template to create it from");
                    KwsparseImage.Parse(template).WriteImageFile(data);
                }
                var disk = new FileBlockDevice(data);
                _ownedDisks.Add(disk);
                disks.Add(disk);
            }
        }
        catch
        {
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }

        _host = new KernelHost(module, new KernelOptions
        {
            MemoryMiB = options.MemoryMiB,
            Cpus = cpus,
            CommandLine = options.CommandLine,
            ExtraCommandLine = options.ExtraCommandLine,
            Initrd = WithBootLinks(module, options),
            ConsoleSize = options.ConsoleSize,
            ConsoleOutput = OnConsoleOutput,
            Log = options.Log ?? (_ => { }),
            Trace = options.Trace,
            Disks = disks,
            EnableVsock = options.EnableVsock,
            EnableShm = options.EnableShm,
            Gpu = options.Gpu,
            ManagedDevices = options.ManagedDevices,
            Network = options.Network,
            EnableJit = options.EnableJit,
            EnableJitChaining = options.EnableJitChaining,
            EnableJitRegisterHomes = options.EnableJitRegisterHomes,
            EnableJitSimd = options.EnableJitSimd,
            EnableJitNative = options.EnableJitNative,
            EnableJitTiered = options.EnableJitTiered,
            EnableGuestCpu = options.EnableGuestCpu,
            SplitKernelFunctions = options.SplitKernelFunctions,
            JitCompilerThreads = options.JitCompilerThreads,
            PlaceTasks = options.PlaceTasks,
            GuardedMemory = options.GuardedMemory,
            Restore = options.Restore,
            RestoreMounts = options.RestoreMounts,
        });
        Commands = new HostCommandTable(this, _host.Vsock, options.Log);
        try
        {
            Commands.Initialize(options.Commands, options.Restore?.Devices.Vsock);
        }
        catch
        {
            _host.Dispose();
            foreach (var d in _ownedDisks) d.Dispose();
            throw;
        }
        _host.CommandSnapshots = Commands.Save;
    }

    /// <summary>
    /// The initramfs to boot: the given or bundled one, with the boot links of the commands' paths appended
    /// (<see cref="HostCommandTable.BuildBootLinks"/>). A restore unpacks none.
    /// </summary>
    private static byte[]? WithBootLinks(WasmModule module, LinuxMachineOptions options)
    {
        if (options.Restore is not null || !options.Commands.Any(c => c.Paths.Count > 0) || options.Initrd is { Length: 0 }) return options.Initrd;
        var bundled = KernelHost.GetBundledBoot(module);
        if ((options.Initrd ?? bundled.Initrd) is not { Length: > 0 } initrd) return options.Initrd;
        // The base shell's root is the initramfs; a distro's is an overlay with the initramfs's kw layer above it
        string cmdline = $"{options.CommandLine ?? bundled.CommandLine} {options.ExtraCommandLine}";
        bool baseRoot = options.DistroImage is null || cmdline.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("kw.root=base");
        if (HostCommandTable.BuildBootLinks(initrd, options.Commands, baseRoot, out var linked) is not { } links) return options.Initrd;
        options.Trace?.Invoke($"[host] host commands: links at boot for {string.Join(", ", linked)}");
        // The next archive starts on a 4-byte boundary (the kernel skips the zeros between archives)
        return [.. initrd, .. new byte[(4 - initrd.Length % 4) % 4], .. links];
    }

    /// <summary>Loads the kernel (<see cref="StartAsync"/> compiles and starts it).</summary>
    public static LinuxMachine Create(LinuxMachineOptions? options = null)
    {
        options ??= new LinuxMachineOptions();
        string path = options.KernelPath ?? FindKernel()
            ?? throw new FileNotFoundException("unkernel.wasm was not found: set LinuxMachineOptions.KernelPath or NUNKERNEL_KERNEL, or run from the repository (kernel/unkernel.wasm)");
        return new LinuxMachine(path, options);
    }

    /// <summary>
    /// Finds the default kernel: the NUNKERNEL_KERNEL environment variable, then kernel/unkernel.wasm (the
    /// repository's) or artifacts/unkernel.wasm in the current directory or the application directory or any of their
    /// parents.
    /// </summary>
    public static string? FindKernel()
    {
        if (Environment.GetEnvironmentVariable("NUNKERNEL_KERNEL") is { Length: > 0 } env && File.Exists(env)) return env;
        foreach (var baseDir in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(baseDir); dir is not null; dir = dir.Parent)
            {
                foreach (var folder in (ReadOnlySpan<string>)["kernel", "artifacts"])
                {
                    var candidate = Path.Combine(dir.FullName, folder, "unkernel.wasm");
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        return null;
    }

    public string KernelPath { get; }

    public LinuxMachineState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>Raised when the state changes (on any thread).</summary>
    public event EventHandler<LinuxMachineState>? StateChanged;

    /// <summary>Completes when the kernel exits.</summary>
    public Task<ExitResult> Completion => _completion.Task;

    public ExitResult? ExitResult => _completion.Task.IsCompleted ? _completion.Task.Result : null;

    /// <summary>The kernel banner (linux_banner). Available once started.</summary>
    public string? Banner => _host.Banner;

    /// <summary>Where the start-up time went. Available once started.</summary>
    public BootTimings? Timings => _host.Timings;

    public LinuxMachineStatistics Statistics => new(_host.TaskSwitches, _host.TaskThreads, _host.Idles, _host.TasksStarted);

    /// <summary>Counters of the guest JIT.</summary>
    public JitStatistics JitStatistics => _host.JitStatistics;

    /// <summary>
    /// What runs the guest's code, in a few words, for a log: "the guest CPU engine, x64 code" (or arm64), "kwemu's
    /// JIT, compiled to CIL" (or to machine code), or "kwemu's interpreter". What was asked for and could not be had
    /// is not it: the engine on a host without one leaves kwemu's JIT. Known once the machine has started.
    /// </summary>
    public string GuestCodeRunner => _host.GuestCodeRunner;

    /// <summary>Counters of the guest CPU engine, or null when kwemu runs the guest's code (<see cref="LinuxMachineOptions.EnableGuestCpu"/>).</summary>
    public GuestCpuStatistics? GuestCpuStatistics => _host.GuestCpuStatistics;

    /// <summary>The guest's CPUs: one unless the kernel is an SMP kernel (<see cref="LinuxMachineOptions.Cpus"/>).</summary>
    public int Cpus => _host.Cpus;

    /// <summary>The CPUs the kernel has brought up so far.</summary>
    public int CpusStarted => _host.CpusStarted;

    /// <summary>Whether the started machine runs on a guarded memory, without bounds checks (<see cref="LinuxMachineOptions.GuardedMemory"/>).</summary>
    public bool GuardedMemory => _host.GuardedMemory;

    /// <summary>
    /// Starts the kernel: compiled to CIL (or its saved assembly, <see cref="KernelAssembly"/>, when it is current), or precompiled (<see cref="LinuxMachineOptions.Precompile"/>, building the
    /// image first when it is not cached). Completes once the kernel is running (it does not wait for a shell). Only
    /// building the precompiled image can be cancelled.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_state != LinuxMachineState.Created) throw new InvalidOperationException($"the machine is {_state}");
            _starting = StartCoreAsync(cancellationToken);
            return _starting;
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        SetState(LinuxMachineState.Starting);
        Task<ExitResult> exited;
        try
        {
            // The kernel compiled to CIL ahead of time (the repository's kernel/unkernel.cil.dll), when it is current
            string assemblyPath = _patched ? KernelAssembly.GetSmpPath(KernelPath) : KernelAssembly.GetPath(KernelPath);
            var assemblyStatus = _options.UseKernelAssembly ? KernelAssembly.Check(_module, assemblyPath, _options.GuardedMemory) : KernelAssemblyStatus.Missing;
            string? saved = assemblyStatus == KernelAssemblyStatus.Current ? assemblyPath : null;
            // It runs as it was saved: with the kernel's huge functions split, normally (SplitKernelFunctions)
            string? precompiled = saved is not null && (_options.SplitKernelFunctions || !KernelAssembly.IsSplit(saved)) ? saved : null;
            if (assemblyStatus is KernelAssemblyStatus.Stale or KernelAssemblyStatus.Invalid)
                _options.Trace?.Invoke($"[host] {assemblyPath} is not of this kernel and compiler (eng/update-kernel saves it again); compiling the kernel");
            if (_options.Precompile)
            {
                try
                {
                    var precompilerOptions = (_options.PrecompilerOptions ?? new KernelPrecompilerOptions()) with
                    {
                        GuardedMemory = _options.GuardedMemory,
                        KernelAssemblyPath = _options.PrecompilerOptions?.KernelAssemblyPath ?? saved,
                    };
                    precompiled = await KernelPrecompiler.PrecompileAsync(_module, precompilerOptions, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Log?.Invoke($"[host] the kernel cannot be precompiled ({ex.Message}); {(precompiled is null ? "compiling it at start-up" : $"running {precompiled}")}");
                }
            }
            // Task.Run would unwrap and wait for the inner task (the kernel's exit); StartNew waits only for compile and start
            exited = await Task.Factory.StartNew(() => _host.StartAsync(precompiled), cancellationToken,
                TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Stop("start failed");
            Complete(new ExitResult(ExitResult.CodeFatal, ex.Message, ExitKind.Fatal, ex));
            throw;
        }

        if (_host.RestoredMounts.Count > 0)
        {
            var server = _host.FileServer;
            lock (_mountLock)
            {
                foreach (var export in _host.RestoredMounts)
                    _mounts.Add(new GuestMount(this, server, export, ((HostDirectoryFileSystem)export.FileSystem).Root, export.GuestPath!));
            }
        }
        lock (_lock)
        {
            if (_state == LinuxMachineState.Starting) _state = LinuxMachineState.Running;
        }
        Commands.OnStarted();
        StateChanged?.Invoke(this, LinuxMachineState.Running);
        if (_host.ManagedDevices is { } devices && _host.Vsock is { } vsock) _ = WatchManagedDevicesAsync(devices, vsock);
        _ = exited.ContinueWith(t => Complete(t.Result), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Saves the running machine (<see cref="KernelHost.SnapshotAsync"/>): the kernel parks every task and the host
    /// copies the guest's memory and seals the disks at the point where all the guest's state is in memory. Without
    /// <see cref="SnapshotOptions.Stop"/> or <see cref="SnapshotOptions.Commit"/> the machine runs on, and its next write
    /// to a disk makes the snapshot unrestorable with that disk; with either, it stops after the snapshot
    /// (<see cref="LinuxMachineState.Stopped"/>). <see cref="KernelSnapshot.SaveAsync"/> writes it to a file, and
    /// <see cref="LinuxMachineOptions.Restore"/> resumes it in a new machine.
    /// </summary>
    /// <exception cref="InvalidOperationException">The machine is not running, or a snapshot is in progress.</exception>
    /// <exception cref="NotSupportedException">The machine cannot be in a snapshot (a graphics card, managed devices, or a kernel without kw_resume).</exception>
    /// <exception cref="SnapshotException">The snapshot failed (a disk that cannot be in one, a task that did not park, I/O in flight); the machine runs on.</exception>
    public Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State != LinuxMachineState.Running) throw new InvalidOperationException($"snapshot: the machine is {State}");
        return _host.SnapshotAsync(options, cancellationToken);
    }

    /// <summary>Stops the kernel and waits for it to end (the guest does not shut down cleanly).</summary>
    public async Task<ExitResult> StopAsync()
    {
        Task? starting;
        lock (_lock)
        {
            switch (_state)
            {
                case LinuxMachineState.Created:
                    _state = LinuxMachineState.Stopped;
                    starting = null;
                    break;
                case LinuxMachineState.Stopped or LinuxMachineState.Faulted:
                    return _completion.Task.Result;
                default:
                    starting = _starting;
                    break;
            }
        }

        if (starting is null)
        {
            Complete(new ExitResult(ExitResult.CodePowerOff, "stopped before start", ExitKind.Stopped));
            return await _completion.Task.ConfigureAwait(false);
        }

        SetState(LinuxMachineState.Stopping);
        try
        {
            await starting.ConfigureAwait(false);
        }
        catch
        {
            // A failed start is already reflected in Completion
        }
        _host.Stop("stopped by the host");
        return await _completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the machine if it runs and takes it apart: once its threads have unwound, its memory is freed and its
    /// compiled kernel is kept for the next machine of the process (<see cref="KernelHost.TearDownAsync"/>), so a
    /// process that runs machine after machine does not grow, and the next machine starts without loading the kernel.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (!_completion.Task.IsCompleted) await StopAsync().ConfigureAwait(false);
        // Handlers of host commands see Aborted; they hold nothing of the machine but their context
        await Commands.DrainAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await _host.TearDownAsync().ConfigureAwait(false);
        _host.Dispose();
        // A request still running fails with EIO; the kernel is gone anyway
        foreach (var d in _ownedDisks) d.Dispose();
    }

    /// <summary>The machine has been taken apart by <see cref="DisposeAsync"/>: its memory is freed and its kernel kept for the next machine.</summary>
    public bool IsTornDown => _host.IsTornDown;

    /// <summary>
    /// The compiled kernels of this process: loaded, taken again by a machine from one that was disposed, and kept for
    /// the next machine (<see cref="KernelHost.ReuseStatistics"/>).
    /// </summary>
    public static KernelReuseStatistics KernelReuse => KernelHost.ReuseStatistics;

    /// <summary>
    /// A kernel file as machines run it, parsed once per process: the file's own kernel or the SMP kernel it carries
    /// (<see cref="LinuxMachineOptions.Cpus"/>, or a restored snapshot's CPUs), rewritten for the guest CPU engine or not. A machine's compiled kernel is
    /// bound to the module it was parsed into, and kept for the next machine of the same module, so machines share
    /// the module as well as the time and the memory its parse takes. A file that changes is parsed again.
    /// </summary>
    private sealed record ParsedKernel(WasmModule Module, bool Patched, string[] Traces, string[] Logs)
    {
        private const int Kept = 4;
        private static readonly Lock s_lock = new();
        private static readonly List<(string Key, ParsedKernel Kernel)> s_parsed = [];

        public static ParsedKernel For(string path, LinuxMachineOptions options)
        {
            var file = new FileInfo(path);
            // The kernel is rewritten for the guest CPU engine only where there is an engine: a rewritten kernel
            // without one has nothing behind its calls, and the guest's first instruction is then one that nothing
            // runs (KernelHost says why there is none).
            bool smp = (options.Restore?.Cpus ?? options.Cpus) > 1, cpu = options.EnableGuestCpu && GuestCpuHost.IsSupported;
            string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|smp={smp}|cpu={cpu}";
            lock (s_lock)
            {
                if (s_parsed.FindIndex(p => p.Key == key) is var found and >= 0) return s_parsed[found].Kernel;
                var kernel = Parse(path, smp, cpu);
                if (s_parsed.Count == Kept) s_parsed.RemoveAt(0);
                s_parsed.Add((key, kernel));
                return kernel;
            }
        }

        private static ParsedKernel Parse(string path, bool smp, bool cpu)
        {
            byte[] kernel = File.ReadAllBytes(path);
            bool patched = false;
            List<string> traces = [], logs = [];
            if (smp)
            {
                // The SMP kernel of the bundle: its kernel patched, with the bundle's initramfs, command line and data disk
                if (KernelPatch.SmpKernelFromBundle(kernel) is { } patchedKernel)
                {
                    kernel = patchedKernel;
                    patched = true;
                }
                else traces.Add($"[host] {path} carries no SMP kernel");
            }
            if (cpu)
            {
                // The host's engine for guest code is reached from functions of the kernel that are rewritten for it
                if (KernelCpuHooks.Rewrite(kernel, out string? reason) is { } rewritten) kernel = rewritten;
                else logs.Add($"[host] the guest CPU engine cannot be put into {path}: {reason}");
            }
            return new ParsedKernel(WasmModule.Parse(kernel), patched, [.. traces], [.. logs]);
        }
    }

    // ---- Guest programs ----

    /// <summary>The host's end of vsock (host CID 2, guest CID 3), or null when it is disabled.</summary>
    public VsockHost? Vsock => _host.Vsock;

    /// <summary>The host's end of kwshm, or null when it is disabled (<see cref="LinuxMachineOptions.EnableShm"/>).</summary>
    public ShmDevice? Shm => _host.Shm;

    /// <summary>The virtio-gpu device, or null when the guest is offered none (<see cref="LinuxMachineOptions.Gpu"/>).</summary>
    public VirtioGpu? Gpu => _host.Gpu;

    /// <summary>
    /// The guest's nodes served by this machine (<see cref="ManagedDeviceCollection.AddAsync(ManagedDeviceDefinition, CancellationToken)"/>
    /// adds one while it runs), or null without <see cref="LinuxMachineOptions.ManagedDevices"/>.
    /// </summary>
    public ManagedDeviceCollection? ManagedDevices => _host.ManagedDevices;

    /// <summary>
    /// Tells <see cref="ManagedDevices"/> when the guest's user space is up without its driver: the guest's kwtty
    /// server taking a connection means init has run, and built-in drivers bind during the initcalls before it, so a
    /// kernel whose rlcdev has not started by then has none. Nothing is tried once the driver has started.
    /// </summary>
    private async Task WatchManagedDevicesAsync(ManagedDeviceCollection devices, VsockHost vsock)
    {
        var ended = _completion.Task;
        try
        {
            if (await Task.WhenAny(vsock.Ready, devices.Ready, ended).ConfigureAwait(false) != vsock.Ready || !vsock.Ready.IsCompletedSuccessfully) return;
            while (!devices.Ready.IsCompleted && !ended.IsCompleted)
            {
                try
                {
                    var connection = await vsock.ConnectAsync(Kwtty.Port, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    connection.Close();
                    devices.UserSpaceStarted();
                    return;
                }
                catch (VsockException ex) when (ex.Code == "ECONNREFUSED")
                {
                    // Not listening yet: the guest boots
                    await Task.WhenAny(Task.Delay(100), devices.Ready, ended).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _options.Trace?.Invoke($"[host] managed devices: the guest's user space was not seen ({ex.Message})");
        }
    }

    private VsockHost RequireVsock()
        => _host.Vsock ?? throw new InvalidOperationException("guest programs need the vsock device (LinuxMachineOptions.EnableVsock)");

    /// <summary>The machine's host commands (<see cref="LinuxMachineOptions.Commands"/>): add and remove them while it runs.</summary>
    public HostCommandTable Commands { get; }

    /// <summary>
    /// Starts <paramref name="file"/> (looked up in PATH unless it contains '/') in the guest on pipes, through the
    /// guest's kwtty server. Waits for the server while the guest boots (<see cref="GuestProcessOptions.ConnectTimeout"/>),
    /// and for the host commands the machine started with (<see cref="HostCommandTable.Ready"/>).
    /// </summary>
    /// <exception cref="GuestProcessException">The program could not be started (EREMOTE carries the guest's message).</exception>
    /// <exception cref="HostCommandException">The host commands the machine started with could not be put into the guest (thrown to the calls that waited for them).</exception>
    public Task<GuestProcess> SpawnAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        string[] argv = [.. args ?? []];
        options ??= new GuestProcessOptions();
        if (Commands.Ready.IsCompleted) return GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken);
        return WaitThenSpawnAsync();

        async Task<GuestProcess> WaitThenSpawnAsync()
        {
            await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
            return await GuestProcess.StartAsync(vsock, file, argv, options, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="SpawnAsync"/> without waiting for the host commands (for the machine's own work in the guest).</summary>
    private Task<GuestProcess> SpawnCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions options, CancellationToken cancellationToken)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        return GuestProcess.StartAsync(RequireVsock(), file, [.. args ?? []], options, cancellationToken);
    }

    /// <summary>
    /// Connects to a TCP port on the guest's 127.0.0.1 (the guest's kwtty server makes the connection; it travels over
    /// vsock, so no network device is needed).
    /// </summary>
    /// <exception cref="GuestProcessException">ECONNREFUSED: nothing listens there; ETIMEDOUT: no kwtty server in time.</exception>
    public async Task<GuestSocket> ConnectGuestAsync(int port, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (State is not (LinuxMachineState.Starting or LinuxMachineState.Running)) throw new InvalidOperationException($"the machine is {State}");
        var vsock = RequireVsock();
        await Commands.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        VsockConnection connection;
        Kwtty.FrameReader reader;
        Kwtty.OpenedInfo opened;
        try
        {
            (connection, reader, opened) = await Kwtty.OpenSessionAsync(vsock, Kwtty.EncodeConnect(port), timeout ?? TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        }
        catch (GuestProcessException ex) when (ex.Code == "EREMOTE" && ex.Message.IndexOf(':') is > 0 and var colon && ex.Message[..colon].All(char.IsAsciiLetterUpper))
        {
            // "ECONNREFUSED: connect to 127.0.0.1:80: ..."
            throw new GuestProcessException(ex.Message[..colon], ex.Message, ex);
        }
        if ((opened.Features & Kwtty.FeatureConnect) == 0)
        {
            connection.Reset();
            throw new GuestProcessException("EREMOTE", "kwtty: the guest does not support CONNECT");
        }
        return new GuestSocket(connection, reader.TakeRest());
    }

    /// <summary>
    /// Listens on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise; 0 picks
    /// a free port) and forwards each connection to the guest's 127.0.0.1:<paramref name="guestPort"/>.
    /// </summary>
    public PortForward ForwardPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        RequireVsock();
        return new PortForward(this, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    /// <summary>
    /// Listens for UDP on <paramref name="hostPort"/> (on 127.0.0.1 unless <paramref name="bindAddress"/> says otherwise;
    /// 0 picks a free port) and forwards the datagrams to the guest's <paramref name="guestPort"/> on its network
    /// (10.0.2.15), from the gateway: it needs <see cref="LinuxMachineOptions.Network"/> to be a
    /// <see cref="Networking.NetStack"/> (see <see cref="Networking.UdpPortForward"/>).
    /// </summary>
    public Networking.UdpPortForward ForwardUdpPort(int hostPort, int guestPort, System.Net.IPAddress? bindAddress = null)
    {
        if (_options.Network is not Networking.NetStack stack)
            throw new InvalidOperationException("UDP is forwarded through the machine's NetStack, and it has none");
        return new Networking.UdpPortForward(stack, new System.Net.IPEndPoint(bindAddress ?? System.Net.IPAddress.Loopback, hostPort), guestPort, _options.Log);
    }

    private readonly Lock _mountLock = new();
    private readonly List<GuestMount> _mounts = [];

    /// <summary>The host directories mounted in the guest: by <see cref="MountAsync"/>, and those a restore continued (<see cref="LinuxMachineOptions.RestoreMounts"/>).</summary>
    public IReadOnlyList<GuestMount> Mounts
    {
        get { lock (_mountLock) return [.. _mounts]; }
    }

    internal void Unmounted(GuestMount mount)
    {
        lock (_mountLock) _mounts.Remove(mount);
    }

    /// <summary>
    /// Mounts the host directory <paramref name="hostDirectory"/> at <paramref name="guestPath"/> in the guest (9P2000.L
    /// over vsock, served by this host; the guest's <c>kwbox 9p</c> mounts it, creating the directory if needed).
    /// Symlinks in it are shown as symlinks and never followed on the host. Waits for the guest while it boots.
    /// </summary>
    /// <exception cref="GuestMountException">The guest could not mount it (its message says why).</exception>
    public async Task<GuestMount> MountAsync(string hostDirectory, string guestPath, bool readOnly = false, CancellationToken cancellationToken = default)
    {
        if (!guestPath.StartsWith('/') || guestPath.Contains('\0')) throw new ArgumentException($"bad guest path {guestPath}", nameof(guestPath));
        RequireVsock();
        var fileSystem = new HostDirectoryFileSystem(hostDirectory);
        var server = _host.FileServer;
        var export = server.Add(fileSystem, readOnly, guestPath);
        try
        {
            string[] args = readOnly ? ["9p", export.Name, guestPath, "ro"] : ["9p", export.Name, guestPath];
            var r = await ExecuteCoreAsync("/usr/bin/kwbox", args, new GuestProcessOptions { User = "root", Timeout = TimeSpan.FromSeconds(60) }, cancellationToken).ConfigureAwait(false);
            if (r.ExitCode != 0)
            {
                // kw9p's last line is "kw9p: what: text (errno N)"
                string text = (r.StandardError.Length > 0 ? r.StandardError : r.StandardOutput).Trim().Split('\n')[^1];
                throw new GuestMountException($"mount {guestPath}: {text}");
            }
        }
        catch (Exception ex) when (ex is not GuestMountException)
        {
            server.Remove(export);
            throw new GuestMountException($"mount {guestPath}: {ex.Message}", ex);
        }
        catch
        {
            server.Remove(export);
            throw;
        }
        var mount = new GuestMount(this, server, export, fileSystem.Root, guestPath);
        lock (_mountLock) _mounts.Add(mount);
        return mount;
    }

    /// <summary>Runs a guest program to completion and collects its output and exit status.</summary>
    /// <exception cref="TimeoutException">It ran longer than <see cref="GuestProcessOptions.Timeout"/> (it was killed).</exception>
    public Task<GuestExecResult> ExecuteAsync(string file, IEnumerable<string>? args = null, GuestProcessOptions? options = null, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(file, args, options, cancellationToken, waitForCommands: true);

    /// <summary><see cref="ExecuteAsync"/>; the machine's own work in the guest does not wait for the host commands.</summary>
    internal async Task<GuestExecResult> ExecuteCoreAsync(string file, IEnumerable<string>? args, GuestProcessOptions? options, CancellationToken cancellationToken, bool waitForCommands = false)
    {
        options ??= new GuestProcessOptions();
        await using var process = await (waitForCommands ? SpawnAsync(file, args, options, cancellationToken) : SpawnCoreAsync(file, args, options, cancellationToken)).ConfigureAwait(false);
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var copyOut = process.StandardOutput.CopyToAsync(stdout, cancellationToken);
        var copyErr = process.StandardError.CopyToAsync(stderr, cancellationToken);
        await using (process.StandardInput.ConfigureAwait(false))
        {
            if (!options.StandardInput.IsEmpty) await process.StandardInput.WriteAsync(options.StandardInput, cancellationToken).ConfigureAwait(false);
        }
        GuestExitStatus status;
        try
        {
            status = await process.Exited.WaitAsync(options.Timeout ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { await process.KillAsync("KILL", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
            throw new TimeoutException($"{file} did not finish within {options.Timeout!.Value.TotalSeconds:F0} s (killed)");
        }
        await Task.WhenAll(copyOut, copyErr).ConfigureAwait(false);
        return new GuestExecResult(status, stdout.ToArray(), stderr.ToArray());
    }

    // ---- Console ----

    /// <summary>Types into the console. Enter is "\r".</summary>
    public void SendConsoleInput(string text) => _host.SendInput(text);

    /// <summary>Types raw bytes into the console.</summary>
    public void SendConsoleInput(ReadOnlySpan<byte> data) => _host.SendInput(data);

    /// <summary>Tells the guest that the console was resized.</summary>
    public void ResizeConsole(int columns, int rows) => _host.SetConsoleSize(columns, rows);

    /// <summary>The captured console output (at most <see cref="LinuxMachineOptions.ConsoleCaptureLimit"/> characters).</summary>
    public string ConsoleText
    {
        get { lock (_lock) return _console.ToString(); }
    }

    /// <summary>
    /// Waits until <paramref name="text"/> appears in the console output after the read position.
    /// Returns the output from the read position to the end of the match and moves the read position past the match.
    /// </summary>
    /// <exception cref="TimeoutException">The text did not appear in time.</exception>
    /// <exception cref="InvalidOperationException">The machine exited before the text appeared.</exception>
    public async Task<string> WaitForConsoleOutputAsync(string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (_options.ConsoleCaptureLimit <= 0) throw new InvalidOperationException("console capture is disabled (ConsoleCaptureLimit = 0)");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(timeout);

        long scanFrom = -1;
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                long end = _consoleBase + _console.Length;
                long from = Math.Max(Math.Max(_readPosition, scanFrom), _consoleBase);
                int start = (int)(from - _consoleBase);
                int index = _console.ToString(start, _console.Length - start).IndexOf(text, StringComparison.Ordinal);
                if (index >= 0)
                {
                    int readStart = (int)(Math.Max(_readPosition, _consoleBase) - _consoleBase);
                    int matchEnd = start + index + text.Length;
                    _readPosition = _consoleBase + matchEnd;
                    return _console.ToString(readStart, matchEnd - readStart);
                }
                if (_completion.Task.IsCompleted)
                    throw new InvalidOperationException($"the machine exited ({_completion.Task.Result.Reason}) before \"{text}\" appeared on the console");
                scanFrom = Math.Max(_readPosition, end - text.Length + 1);
                changed = _consoleChanged.Task;
            }

            try
            {
                await changed.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"\"{text}\" did not appear on the console within {timeout.TotalSeconds:F0} s");
            }
        }
    }

    /// <summary>Moves the read position to the end of the output so far.</summary>
    public void SkipConsoleOutput()
    {
        lock (_lock) _readPosition = _consoleBase + _console.Length;
    }

    private void OnConsoleOutput(ReadOnlySpan<byte> data)
    {
        _options.ConsoleOutput?.Invoke(data);
        int limit = _options.ConsoleCaptureLimit;
        if (limit <= 0) return;

        TaskCompletionSource changed;
        lock (_lock)
        {
            int n = _decoder.GetCharCount(data, flush: false);
            Span<char> chars = n <= 512 ? stackalloc char[n] : new char[n];
            _decoder.GetChars(data, chars, flush: false);
            _console.Append(chars);
            if (_console.Length > limit)
            {
                int drop = _console.Length - limit;
                _console.Remove(0, drop);
                _consoleBase += drop;
            }
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    // ---- State ----

    private void Complete(ExitResult result)
    {
        var state = result.Kind is ExitKind.Halt or ExitKind.Stopped ? LinuxMachineState.Stopped : LinuxMachineState.Faulted;
        TaskCompletionSource changed;
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _state = state;
            changed = _consoleChanged;
            _consoleChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Commands.Shutdown();
        _completion.TrySetResult(result);
        changed.TrySetResult(); // wake console waiters so that they see the exit
        StateChanged?.Invoke(this, state);
    }

    private void SetState(LinuxMachineState state)
    {
        lock (_lock)
        {
            if (_state is LinuxMachineState.Stopped or LinuxMachineState.Faulted) return;
            _state = state;
        }
        StateChanged?.Invoke(this, state);
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Text;
using Nunkernel.Devices;
using Nunkernel.Networking;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>Kernel start-up options.</summary>
/// <summary>
/// How the kernel's CPU engine runs the guest's AArch64 code. The engine has an interpreter of every instruction,
/// and by default makes code for what runs often, of the best kind the process can have.
/// </summary>
public enum GuestCpuEngine
{
    /// <summary>The best the process can have: <see cref="Jit"/>, else <see cref="IL"/>, else <see cref="Interpreter"/>.</summary>
    Default,
    /// <summary>The interpreter alone: no code is made.</summary>
    Interpreter,
    /// <summary>The interpreter, and blocks of hot code as CIL, which the runtime's JIT compiles: for any 64-bit process whose runtime compiles dynamic methods.</summary>
    IL,
    /// <summary>
    /// Blocks as machine code that the engine writes itself, the first time code is reached, and the interpreter
    /// for what has no translation: x64 (with AVX2) and arm64, on Linux and Windows. The fastest.
    /// </summary>
    Jit,
}

public sealed record KernelOptions
{
    /// <summary>Guest memory in MiB: the size of the whole Wasm memory, from which the kernel sizes its RAM.</summary>
    public int MemoryMiB { get; init; } = 256;
    /// <summary>The kernel command line. When null, the bundled one is used.</summary>
    public string? CommandLine { get; init; }
    /// <summary>Parameters appended to the command line (the given one or the bundled one), or null.</summary>
    public string? ExtraCommandLine { get; init; }
    /// <summary>The initramfs (cpio). Null uses the bundled one; an empty array means none.</summary>
    public byte[]? Initrd { get; init; }
    /// <summary>The console size (columns, rows), or null when unknown.</summary>
    public (int Columns, int Rows)? ConsoleSize { get; init; }
    /// <summary>Console output. Called synchronously on a kernel thread.</summary>
    public Action<ReadOnlySpan<byte>>? ConsoleOutput { get; init; }
    /// <summary>Host errors (panics, traps, fatal errors). When null, they go to standard error.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Verbose host diagnostics.</summary>
    public Action<string>? Trace { get; init; }
    /// <summary>The stack size (reservation) of the CLR threads that run kernel tasks.</summary>
    public int TaskStackSize { get; init; } = 16 * 1024 * 1024;
    /// <summary>
    /// Wake a task's thread on the processor of the task that hands over to it (Linux; ignored elsewhere). The
    /// kernel runs one task at a time, each on a thread of its own, and a thread woken on another processor starts
    /// late and with cold caches: a guest that switches tasks often (pipes, fork and exec) runs up to twice as fast
    /// with it. Only the wake-up is placed: a running task may use every processor it could before. On by default.
    /// </summary>
    public bool PlaceTasks { get; init; } = true;
    /// <summary>
    /// The CPUs an SMP kernel is offered (at most <see cref="KernelHost.MaxCpus"/>): each is an instance of the kernel
    /// on one shared memory, with threads of its own, and guest programs run on them at the same time. A UP kernel
    /// has one CPU whatever this says. The SMP kernel is another build than the UP one (a bundle carries it as a
    /// patch: <see cref="KernelPatch.SmpKernelFromBundle"/>), with atomic instructions where the UP kernel has plain
    /// ones, so one CPU is best served by the UP kernel.
    /// </summary>
    public int Cpus { get; init; } = 1;
    /// <summary>CIL compiler options (when the kernel is compiled at start-up).</summary>
    public WasmCompilerOptions? CompilerOptions { get; init; }
    /// <summary>
    /// When the kernel is compiled at start-up: split its functions that are past the limits of CoreCLR's JIT, which
    /// run unoptimized whole: process creation and the device ioctls are among them (<see cref="FunctionSplitOptions"/>;
    /// the parts outside loops move out first). <see cref="CompilerOptions"/> with
    /// <see cref="WasmCompilerOptions.SplitFunctions"/> set goes before this. A saved or precompiled kernel runs as it
    /// was saved. On by default.
    /// </summary>
    public bool SplitKernelFunctions { get; init; } = true;
    /// <summary>kwblk disks: /dev/wda, /dev/wdb, ... in this order (at most 16).</summary>
    public IReadOnlyList<IBlockDevice> Disks { get; init; } = [];
    /// <summary>Offer the kwvsock device (host CID 2, guest CID 3): needed to run guest programs from the host.</summary>
    public bool EnableVsock { get; init; } = true;
    /// <summary>
    /// Offer kwshm (<see cref="ShmDevice"/>, /dev/kwshm in the guest): the host reads and writes guest shmem files in
    /// place. The guest's Wayland relay hands its apps' buffers to the host through it.
    /// </summary>
    public bool EnableShm { get; init; }
    /// <summary>
    /// Offer a virtio-gpu device over kwvirtio (<see cref="VirtioGpu"/>; /dev/dri/card0 and renderD128 in the guest),
    /// with this display and, when asked for and the host can, 3D; null for none, and the kernel then registers
    /// nothing of virtio.
    /// </summary>
    public VirtioGpuOptions? Gpu { get; init; }
    /// <summary>
    /// Offer rlcdev over kwvirtio (<see cref="ManagedDeviceCollection"/>; docs/managed-devices.md): character devices of
    /// the guest whose file operations <see cref="ManagedDevice"/>s answer. Null, the default, offers nothing. The
    /// kernel needs the rlcdev driver.
    /// </summary>
    public ManagedDevicesOptions? ManagedDevices { get; init; }
    /// <summary>The guest's Ethernet device (kwnet), e.g. a <see cref="NetStack"/>; null for no network.</summary>
    public INetworkDevice? Network { get; init; }
    /// <summary>
    /// What the kernel's CPU engine makes of the guest's code (docs/guest-cpu-engine.md; the kernel's side brings
    /// the engine: <see cref="KernelPart"/>). With an SMP kernel every CPU has an engine of its own.
    /// </summary>
    public GuestCpuEngine CpuEngine { get; init; }
    /// <summary>
    /// Give the guest a guarded memory (<see cref="LinearMemory.TryAllocateGuarded"/>): the kernel's code then
    /// accesses it without bounds checks, which is markedly faster. An access out of bounds (a bug in the
    /// kernel or in generated code) then stops the process with an access violation instead of a trap this host
    /// reports. False, or where the address space cannot be reserved: every access is checked.
    /// </summary>
    public bool GuardedMemory { get; init; } = true;
    /// <summary>
    /// Resume this snapshot (<see cref="KernelHost.SnapshotAsync"/>) instead of booting: the same kernel build, the same
    /// disks unchanged (<see cref="DiskSnapshots.Mismatch"/>), the same devices configured (vsock, network with the same
    /// MAC, shm; no graphics card, no managed devices) and the same number of CPUs. The memory size, command line and
    /// initramfs are the snapshot's: <see cref="MemoryMiB"/>, <see cref="CommandLine"/> and <see cref="Initrd"/> do not
    /// apply.
    /// </summary>
    public KernelSnapshot? Restore { get; init; }

    /// <summary>
    /// With <see cref="Restore"/>: the host directory for each mount the snapshot has (<see cref="VsockSnapshot.Mounts"/>),
    /// by guest path and read-only as it was. Each mount continues on it with its open files opened again by path
    /// (<see cref="KernelHost.RestoredMounts"/>); a restore without one for each mount of the snapshot, or with one for
    /// a path the snapshot has nothing mounted at, is refused.
    /// </summary>
    public IReadOnlyList<HostMount> RestoreMounts { get; init; } = [];
}

/// <summary>The time spent in each start-up phase.</summary>
/// <param name="Compile">Compiling the kernel to CIL, or loading the precompiled kernel.</param>
/// <param name="Precompiled">The kernel runs from a precompiled assembly.</param>
public sealed record BootTimings(TimeSpan Parse, TimeSpan Compile, TimeSpan Instantiate, bool Precompiled = false);

/// <summary>
/// One Linux kernel instance (the counterpart of Kernel in upstream js/core/kernel.ts).
/// Compiles the kernel Wasm to CIL and runs it with the WASI and unkernel imports.
/// </summary>
public sealed class KernelHost : IDisposable
{
    // Bits of wasm_host_irqs (asm/irq.h)
    public const int IrqConsole = 1;
    public const int IrqNet = 2;
    public const int IrqBlock = 3;
    public const int IrqSync = 4;
    /// <summary>Park every task and call wasm_snapshot_point (<see cref="SnapshotAsync"/>).</summary>
    public const int IrqSnapshot = 8;
    /// <summary>With <see cref="IrqSnapshot"/>: sync and drop the file caches before that snapshot.</summary>
    public const int IrqDropCaches = 11;

    /// <summary>The most CPUs the SMP kernel runs on (its NR_CPUS).</summary>
    public const int MaxCpus = 16;

    private const int EBUSY = 16, ENODEV = 19, ENOSYS = 38;

    private readonly KernelOptions _options;
    private readonly WasmModule _module;
    private readonly TaskCompletionSource<ExitResult> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _inputLock = new();
    private readonly Queue<byte[]> _input = new();
    private int _inputOffset;
    private int _inputQueued;
    private int _pendingIrqs;
    private readonly AutoResetEvent _wake = new(false);
    private WasiHost? _wasi;
    private TaskSwitcher? _tasks;
    private WasmInstance? _instance;
    private LinearMemory? _memory;
    private ulong _irqAddr;
    private ExitResult? _result;
    private int _consoleSize;
    private long _idles;
    private readonly BlockHost _block;
    private readonly VsockDevice _vsockDevice;
    private readonly NetDevice _net;
    private readonly ShmDevice _shm;
    private readonly VirtioHost _virtio;
    // The parts of the kernel that its side brings (KernelPart): CPU 0's instance's; every other CPU has its own
    // (SecondaryCpu)
    private readonly List<KernelPart> _parts = [];
    private readonly Dictionary<string, string> _partOptions = [];
    // An SMP kernel (it imports wasm_cpu_start, and its memory is shared): the CPUs it is offered, the other CPUs it
    // has started, and their copies of the compiled kernel
    private readonly bool _smp;
    private readonly List<SecondaryCpu> _secondaries = [];
    private readonly Lock _consoleLock = new();
    private Task<CompiledModule>[] _kernelCopies = [];
    // Snapshots: the one asked for, until the kernel's consistent point; one in progress (until it ends); whether this
    // kernel was started from a snapshot (its other CPUs then resume rather than start)
    private SnapshotWaiter? _snapshotWaiter;
    private int _snapshotting;
    private bool _restored;
    // The 9p server of host directories mounted in the guest (MountAsync), made on first use
    private readonly Lock _fileServerLock = new();
    private P9Server? _fileServer;
    private readonly List<P9Export> _restoredMounts = [];
    // CPU 0's compiled kernel, and the file it was loaded from (null when it was compiled here): at a tear-down the
    // file's assemblies go back for the next machine of the process
    private CompiledModule? _compiled;
    private string? _kernelAssemblyPath;
    private readonly KernelThreads _threads = new();
    private readonly Lock _teardownLock = new();
    private Task<bool>? _teardown;

    public KernelHost(WasmModule module, KernelOptions options)
    {
        _module = module;
        _options = options;
        _smp = module.Imports.Any(i => i.Module == "unkernel" && i.Name == "wasm_cpu_start");
        Cpus = _smp ? Math.Clamp(options.Cpus, 1, MaxCpus) : 1;
        if (options.ConsoleSize is { } cs) _consoleSize = (cs.Rows << 16) | (cs.Columns & 0xFFFF);
        _block = new BlockHost(options.Disks, () => Memory, RaiseIrq, Log);
        _vsockDevice = new VsockDevice(options.EnableVsock, () => Memory, RaiseIrq);
        _net = new NetDevice(options.Network, () => Memory, RaiseIrq);
        _shm = new ShmDevice(options.EnableShm, () => Memory, RaiseIrq);
        _virtio = new VirtioHost(() => Memory, RaiseIrq, Log);
        if (options.Gpu is { } gpu)
        {
            Gpu = VirtioGpu.TryCreate(gpu, () => Memory, Log);
            if (Gpu is not null) _virtio.Add(Gpu);
        }
        if (options.ManagedDevices is { } devices)
        {
            ManagedDevices = new ManagedDeviceCollection(devices, Log);
            _virtio.Add(ManagedDevices.Transport);
        }
        // What the kernel's side brings of the kernel (KernelPart; the repository's kernel has its CPU for guest code
        // so). Those of assemblies beside the application are found here, for the kernel's imports; the kernel's
        // own assembly may hold a part, and then that is the one (TakePartsOf). What the machine was asked for is
        // said to a part through the kernel, when the kernel is instantiated (StartParts)
        _partOptions["instances"] = Cpus.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (options.CpuEngine != GuestCpuEngine.Default)
            _partOptions["engine"] = options.CpuEngine switch { GuestCpuEngine.Interpreter => "interpreter", GuestCpuEngine.IL => "il", _ => "jit" };
        foreach (var (name, provider) in KernelPart.Beside)
        {
            if (!module.FunctionImports.Any(f => f.Module == name) || !KernelPart.IsSupported(provider)) continue;
            _parts.Add(new KernelPart(name, provider, inKernel: false));
        }
        if (module.FunctionImports.Any(f => f.Module == "unkernel" && f.Name.StartsWith("kw_host_jit_", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("this kernel has kwemu in it, upstream's emulator of the guest's CPU, with its JIT, which this host does not serve: "
                + "it runs kernels whose CPU is outside their file, a part that the kernel's side brings (the repository's kernel/unkernel.wasm, built by eng/build-kernel.sh)");
        }
        if (options.EnableVsock)
        {
            Vsock = new VsockHost(_vsockDevice.Deliver, Log);
            _vsockDevice.PacketFromGuest = Vsock.Receive;
            _vsockDevice.Ready = Vsock.DeviceReady;
        }
    }

    /// <summary>The CPUs the kernel is offered: one unless it is an SMP kernel (<see cref="KernelOptions.Cpus"/>).</summary>
    public int Cpus { get; }

    /// <summary>The CPUs the kernel has started (CPU 0 included).</summary>
    public int CpusStarted
    {
        get { lock (_secondaries) return 1 + _secondaries.Count; }
    }

    private SecondaryCpu[] Secondaries
    {
        get { lock (_secondaries) return [.. _secondaries]; }
    }

    /// <summary>What runs the guest's code, in a few words: the kernel's CPU engine and the instruction set of its code. Known once the kernel is loaded.</summary>
    public string GuestCodeRunner => _parts.Count > 0 ? string.Join("; ", _parts.Select(p => p.Description)) : "nothing (the kernel has no CPU for guest code)";

    /// <summary>Whether the kernel's CPU for guest code is the one in the kernel's own assembly, and not of an assembly beside it (once the kernel has started).</summary>
    public bool GuestCpuIsOfTheKernelsAssembly => _parts.Count > 0 && _parts.All(p => p.InTheKernelsAssembly);

    /// <summary>
    /// The parts that the kernel's own assembly holds: its code calls them there (CompiledModule.StaticImports), and
    /// each takes the place of the one an assembly beside the application brought for the same imports, which
    /// nothing has run yet.
    /// </summary>
    private void TakePartsOf(CompiledModule kernel)
    {
        foreach (var (name, provider) in kernel.StaticImports)
        {
            if (!KernelPart.IsSupported(provider)) throw new InvalidOperationException($"the kernel's part for its imports of \"{name}\" cannot run in this process: {KernelPart.Unsupported(provider)}");
            _parts.RemoveAll(p => p.Module == name);
            _parts.Add(new KernelPart(name, provider, inKernel: true));
        }
    }

    /// <summary>
    /// What the kernel's CPU engine counts, of all CPUs together, by the names its side gives them (kernel/cpu:
    /// "instructions", "blocks", ...); null for a module that has no CPU for guest code.
    /// </summary>
    public IReadOnlyDictionary<string, long>? GuestCpuCounters
    {
        get
        {
            if (_parts.Count == 0) return null;
            // (each instance of the kernel has its parts for itself: added up)
            var all = new Dictionary<string, long>();
            foreach (KernelPart part in _parts.Concat(Secondaries.SelectMany(s => s.Parts)))
                foreach (var (name, count) in part.Counters) all[name] = all.GetValueOrDefault(name) + count;
            return all;
        }
    }

    /// <summary>
    /// The parts for one more CPU's kernel: each of the kind that CPU 0's instance has (of the kernel's own
    /// assembly, which this CPU has loaded for itself, or of the assembly beside the application), opened with what
    /// CPU 0's shares.
    /// </summary>
    internal List<KernelPart> PartsFor(CompiledModule kernel)
    {
        List<KernelPart> own = [];
        foreach (KernelPart first in _parts)
        {
            bool inKernel = kernel.StaticImports.TryGetValue(first.Module, out Type? provider);
            if (!inKernel && !KernelPart.Beside.TryGetValue(first.Module, out provider)) continue;
            own.Add(new KernelPart(first.Module, provider!, inKernel));
        }
        return own;
    }

    /// <summary>The parts of an instance of the kernel that is there and has not run: each is told what the machine was asked for.</summary>
    internal void StartParts(IEnumerable<KernelPart> parts, WasmInstance instance, bool log)
    {
        foreach (KernelPart part in parts)
        {
            part.Start(instance, _partOptions);
            if (!log) continue;
            foreach (string note in part.Notes) Log($"[host] {note}");
        }
    }

    /// <summary>
    /// The types whose static methods are a kernel's imports of the parts that assemblies beside the application
    /// bring, by the imports' modules: what a kernel's assembly is saved with when those assemblies are put into it
    /// afterwards (WasmCompilerOptions.StaticImports, eng/update-kernel). Null: no such assembly.
    /// </summary>
    public static IReadOnlyDictionary<string, Type>? GuestCpuStaticImports => KernelPart.Beside.Count > 0 ? KernelPart.Beside : null;

    /// <summary>What the kernel's CPU engine did, as its side words it for a log.</summary>
    public IReadOnlyList<string>? GuestCpuReport
    {
        get
        {
            if (_parts.Count == 0) return null;
            List<string> lines = [.. _parts.SelectMany(p => p.Report())];
            // (each further CPU's parts report for themselves)
            int number = 0;
            foreach (SecondaryCpu secondary in Secondaries)
            {
                number++;
                lines.AddRange(secondary.Parts.SelectMany(p => p.Report()).Select(line => line.Replace("[host] cpu:", $"[host] cpu {number}:")));
            }
            return lines;
        }
    }

    /// <summary>The host's end of vsock, or null when the device is disabled.</summary>
    public VsockHost? Vsock { get; }

    /// <summary>The host's end of kwshm, or null when the device is disabled (<see cref="KernelOptions.EnableShm"/>).</summary>
    public ShmDevice? Shm => _shm.Enabled ? _shm : null;

    /// <summary>The virtio-gpu device, or null when the kernel is offered none (<see cref="KernelOptions.Gpu"/>).</summary>
    public VirtioGpu? Gpu { get; }

    /// <summary>The nodes of rlcdev, or null when the kernel is offered none (<see cref="KernelOptions.ManagedDevices"/>).</summary>
    public ManagedDeviceCollection? ManagedDevices { get; }

    /// <summary>The kernel has kwvirtio and asked for the host's virtio devices.</summary>
    internal bool VirtioProbed => _virtio.Probed;

    /// <summary>Loads a kernel Wasm (unkernel.wasm or vmlinux32.wasm).</summary>
    public static KernelHost Load(string path, KernelOptions options)
        => new(WasmModule.Parse(File.ReadAllBytes(path)), options);

    public LinearMemory Memory => _memory ?? throw new InvalidOperationException("the kernel has not been instantiated");
    /// <summary>Whether the started kernel runs on a guarded memory, without bounds checks (<see cref="KernelOptions.GuardedMemory"/>).</summary>
    public bool GuardedMemory => _memory?.IsGuarded ?? false;
    public Task<ExitResult> Exited => _exited.Task;
    public ExitResult? Result => Volatile.Read(ref _result);
    public BootTimings? Timings { get; private set; }
    public string? Banner { get; private set; }
    public long TaskSwitches => (_tasks?.Switches ?? 0) + Secondaries.Sum(cpu => cpu.Tasks?.Switches ?? 0);
    /// <summary>The threads started for tasks; a dead task's thread runs the next new task.</summary>
    public int TaskThreads => (_tasks?.ThreadsStarted ?? 0) + Secondaries.Sum(cpu => cpu.Tasks?.ThreadsStarted ?? 0);
    /// <summary>The tasks started (processes and threads of the guest, and the kernel's own threads; a task that moves to another CPU starts again there).</summary>
    public int TasksStarted => (_tasks?.TasksStarted ?? 0) + Secondaries.Sum(cpu => cpu.Tasks?.TasksStarted ?? 0);
    public long Idles => Interlocked.Read(ref _idles);

    public void Log(string message) => (_options.Log ?? (m => Console.Error.WriteLine(m)))(message);

    /// <summary>The 9p server of the host directories mounted in the guest (vsock port 564), started on first use.</summary>
    internal P9Server FileServer
    {
        get
        {
            var vsock = Vsock ?? throw new InvalidOperationException("host directories need the vsock device (EnableVsock)");
            lock (_fileServerLock) return _fileServer ??= new P9Server(vsock, m => _options.Log?.Invoke(m));
        }
    }

    /// <summary>The mounts a restore continued (<see cref="KernelOptions.RestoreMounts"/>), in the snapshot's order.</summary>
    internal IReadOnlyList<P9Export> RestoredMounts => _restoredMounts;

    /// <summary>The host commands the guest has, for a snapshot (<see cref="VsockSnapshot.Commands"/>; set by Nunkernel's LinuxMachine). Called on a kernel thread at the snapshot point.</summary>
    internal Func<IReadOnlyList<CommandSnapshot>>? CommandSnapshots { get; set; }

    internal void Trace(string message) => _options.Trace?.Invoke(message);

    /// <summary>The bundled initramfs and command line (custom sections written by bundle.mjs).</summary>
    public static (byte[]? Initrd, string? CommandLine) GetBundledBoot(WasmModule module)
    {
        var initrd = module.GetCustomSection("unkernel.initrd")?.Data.ToArray();
        var cmdline = module.GetCustomSectionString("unkernel.cmdline");
        return (initrd, cmdline);
    }

    /// <summary>The bundled data disk template (a gzipped kwsparse image), if the kernel has one.</summary>
    public static byte[]? GetBundledDataDiskTemplate(WasmModule module)
        => module.GetCustomSection("unkernel.datadisk")?.Data.ToArray();

    /// <summary>The kernel module.</summary>
    public WasmModule Module => _module;

    /// <summary>Compiles and instantiates the kernel and starts it. The task completes when the kernel exits.</summary>
    /// <param name="precompiledKernelPath">
    /// An assembly of this kernel saved by <see cref="WasmCompiler.Save"/>, normally precompiled to native code
    /// (ReadyToRun; see Nunkernel's KernelPrecompiler), to run instead of compiling the kernel to a dynamic assembly.
    /// When it cannot be loaded (another kernel, another build of Nunkernel), the kernel is compiled after all.
    /// The assembly goes into a load context of its own that is never unloaded (the runtime ignores precompiled code
    /// in collectible contexts): each instance started this way stays loaded until the process exits, though its code
    /// pages are mapped from the file and shared.
    /// </param>
    public Task<ExitResult> StartAsync(string? precompiledKernelPath = null)
    {
        var sw = Stopwatch.StartNew();
        var restore = _options.Restore;
        if (restore is not null) CheckRestore(restore);
        var bundled = GetBundledBoot(_module);
        byte[]? initrd = restore is not null ? null : _options.Initrd ?? bundled.Initrd;
        if (initrd is { Length: 0 }) initrd = null;
        string cmdline = _options.CommandLine ?? bundled.CommandLine ?? "";
        if (!string.IsNullOrWhiteSpace(_options.ExtraCommandLine)) cmdline = $"{cmdline} {_options.ExtraCommandLine}".Trim();

        if (!_smp && _options.Cpus > 1) Log($"[host] this kernel is not an SMP kernel: one CPU, not {_options.Cpus}");
        var memImport = _module.Imports.FirstOrDefault(i => i.Kind == ExternalKind.Memory)
            ?? throw new InvalidOperationException("vmlinux must import its memory");
        if (memImport.Memory!.Limits.Is64)
            throw new NotSupportedException("the memory64 kernel is not supported; use the lowered vmlinux32.wasm or the bundle");

        // The memory first: whether it is guarded decides how the kernel is compiled
        ulong pages = restore is not null ? (ulong)restore.Memory.Size / LinearMemory.PageSize : (ulong)_options.MemoryMiB * 1024 * 1024 / LinearMemory.PageSize;
        if (_options.GuardedMemory)
        {
            _memory = LinearMemory.TryAllocateGuarded(pages);
            if (_memory is null) Trace("[host] no address space for a guarded memory: memory accesses are bounds-checked");
        }
        _memory ??= LinearMemory.Allocate(pages);

        var parse = sw.Elapsed;
        CompiledModule? compiled = null;
        if (precompiledKernelPath is not null)
        {
            try
            {
                compiled = KernelLoadContext.Load(_module, precompiledKernelPath);
                if (compiled.StaticImports.FirstOrDefault(p => KernelPart.IsOlder(p.Key, p.Value)) is { Key: not null } older)
                {
                    // (its code calls the part that is in it, which is not the one somebody has built since)
                    KernelLoadContext.Return(compiled, precompiledKernelPath);
                    compiled = null;
                    Log($"[host] {precompiledKernelPath} holds the kernel's part for \"{older.Key}\" as of other sources than the assembly beside the application has it (eng/update-kernel puts the two together again); compiling the kernel instead");
                }
                else if (compiled.GuardedMemory && !_memory.IsGuarded)
                {
                    KernelLoadContext.Return(compiled, precompiledKernelPath); // never instantiated: as good as new for the next machine
                    compiled = null;
                    Log($"[host] the precompiled kernel {precompiledKernelPath} needs a guarded memory; compiling the kernel instead");
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException or UnauthorizedAccessException)
            {
                Log($"[host] the precompiled kernel {precompiledKernelPath} cannot be used ({ex.Message}); compiling the kernel instead");
            }
        }
        bool precompiled = compiled is not null;
        // The generated code keeps its state in static fields, so every CPU needs its own copy: another load of the
        // image, or another compile. The other CPUs' copies are made while CPU 0 boots
        Func<CompiledModule> another;
        if (compiled is not null)
        {
            _kernelAssemblyPath = precompiledKernelPath;
            another = () => KernelLoadContext.Load(_module, precompiledKernelPath!);
        }
        else
        {
            var compilerOptions = (_options.CompilerOptions ?? new WasmCompilerOptions()) with { GuardedMemory = _memory.IsGuarded };
            if (_options.SplitKernelFunctions) compilerOptions = compilerOptions with { SplitFunctions = compilerOptions.SplitFunctions ?? FunctionSplitOptions.OutsideLoops };
            another = () => WasmCompiler.Compile(_module, compilerOptions);
        }
        _kernelCopies = [.. Enumerable.Range(1, Cpus - 1).Select(_ => Task.Run(another))];
        _compiled = compiled ??= another();
        TakePartsOf(compiled);
        var compile = sw.Elapsed - parse;

        var args = string.IsNullOrEmpty(cmdline) ? new[] { "vmlinux" } : ["vmlinux", cmdline];
        var files = new Dictionary<string, byte[]>();
        if (initrd is not null) files["initrd"] = initrd;
        _wasi = new WasiHost(this, args, files);

        var imports = new WasmImports { Memory = _memory };
        _wasi.Register(imports);
        RegisterUnkernelImports(imports);
        StubMissingImports(imports);

        _instance = WasmInstance.Instantiate(compiled, imports);
        StartParts(_parts, _instance, log: true);
        _irqAddr = (ulong)Convert.ToInt64(_instance.GetGlobal("wasm_host_irqs"));
        DeliverPendingIrqs();
        if (_instance.HasExport("linux_banner"))
            Banner = _memory.ReadCString((ulong)Convert.ToInt64(_instance.GetGlobal("linux_banner")), 512).Trim();
        if (restore is not null) LoadSnapshot(restore);

        if (initrd is not null)
        {
            // The kernel copies the initrd to the top of memory; it will not boot unless 32 MiB remain below it.
            ulong start = (_memory.Size - (ulong)initrd.Length) / 4096 * 4096;
            ulong kernelEnd = (ulong)Convert.ToInt64(_instance.GetGlobal("_end"));
            if (start < kernelEnd + 32 * 1024 * 1024)
                throw new InvalidOperationException($"not enough memory for the {initrd.Length / 1048576.0:F1} MiB initrd");
        }

        var retFromFork = _instance.GetFunction<Action<long, long>>("ret_from_fork");
        _tasks = new TaskSwitcher(retFromFork, OnTrap, Fatal, _options.TaskStackSize, _options.PlaceTasks, threads: _threads);
        // A restored snapshot enters at kw_resume: CPU 0's idle task on a fresh stack
        string entry = restore is null ? "_start" : "kw_resume";
        var start0 = _instance.GetFunction<Action>(entry);
        Timings = new BootTimings(parse, compile, sw.Elapsed - parse - compile, precompiled);

        if (!_threads.TryEnter()) return _exited.Task; // stopped while it started
        var thread = new Thread(() =>
        {
            try
            {
                start0();
                Fatal($"{entry} returned");
            }
            catch (StackDroppedException)
            {
            }
            catch (Exception ex)
            {
                OnTrap(ex);
            }
            finally
            {
                _threads.Leave();
            }
        }, Math.Max(_options.TaskStackSize, 64 * 1024 * 1024))
        {
            IsBackground = true,
            Name = $"kernel {entry}",
        };
        HostProfile.Start();
        try
        {
            thread.Start();
        }
        catch
        {
            _threads.Leave();
            throw;
        }
        return _exited.Task;
    }

    // ---- Exit ----

    public void Exit(ExitResult result)
    {
        if (Interlocked.CompareExchange(ref _result, result, null) != null) return;
        if (Interlocked.Exchange(ref _snapshotWaiter, null) is { } waiter)
            FailSnapshot(waiter, new SnapshotException($"snapshot: the kernel ended before its consistent point ({result.Reason})"));
        _tasks?.Stop();
        foreach (var cpu in Secondaries) cpu.Stop();
        _threads.Close(); // (after the task switchers stop: they start no thread any more)
        WakeCpu0();
        _vsockDevice.Close();
        Vsock?.Shutdown();
        ManagedDevices?.Stop(result.Reason);
        _net.Close();
        _shm.Close();
        _wake.Set();
        HostProfile.Report();
        _exited.TrySetResult(result);
    }

    /// <summary>Stops the kernel (not a clean shutdown).</summary>
    public void Stop(string reason = "stopped") => Exit(new ExitResult(ExitResult.CodePowerOff, reason, ExitKind.Stopped));

    internal void Fatal(string message)
    {
        Log($"[host] fatal: {message}");
        Exit(new ExitResult(ExitResult.CodeFatal, message, ExitKind.Fatal));
    }

    internal void OnTrap(Exception ex)
    {
        if (ex is StackDroppedException) return;
        if (Result is not null) return; // ignore exceptions after the kernel stopped
        WasmTrapException.TryTranslate(ex, out var trap);
        Log($"[host] wasm trap: {(trap ?? ex).Message}");
        Log(ex.ToString());
        Exit(new ExitResult(ExitResult.CodeTrap, (trap ?? ex).Message, ExitKind.Trap, ex));
    }

    internal void ThrowIfExited()
    {
        if (Volatile.Read(ref _result) is not null) throw new StackDroppedException();
    }

    // ---- Console ----

    internal void ConsoleWrite(ReadOnlySpan<byte> data)
    {
        if (!_smp)
        {
            _options.ConsoleOutput?.Invoke(data);
            return;
        }
        // Every CPU writes here, in the order the kernel made the calls (it holds the console's lock meanwhile)
        lock (_consoleLock) _options.ConsoleOutput?.Invoke(data);
    }

    /// <summary>Sends console input. Callable from any thread.</summary>
    public void SendInput(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_inputLock)
        {
            _input.Enqueue(data.ToArray());
            _inputQueued += data.Length;
        }
        RaiseIrq(IrqConsole);
    }

    public void SendInput(string text) => SendInput(Encoding.UTF8.GetBytes(text));

    /// <summary>Notifies the guest that the console was resized.</summary>
    public void SetConsoleSize(int columns, int rows)
    {
        Volatile.Write(ref _consoleSize, (rows << 16) | (columns & 0xFFFF));
        RaiseIrq(IrqConsole);
    }

    internal int ConsoleInputQueued
    {
        get { lock (_inputLock) return _inputQueued; }
    }

    internal int ReadConsoleInput(Span<byte> dest)
    {
        lock (_inputLock)
        {
            int n = 0;
            while (n < dest.Length && _input.Count > 0)
            {
                var head = _input.Peek();
                int take = Math.Min(dest.Length - n, head.Length - _inputOffset);
                head.AsSpan(_inputOffset, take).CopyTo(dest[n..]);
                n += take;
                _inputOffset += take;
                if (_inputOffset >= head.Length)
                {
                    _input.Dequeue();
                    _inputOffset = 0;
                }
            }
            _inputQueued -= n;
            return n;
        }
    }

    // ---- IRQs and idling ----

    /// <summary>
    /// Raises a host IRQ bit and wakes the kernel. Callable from any thread.
    /// The UP kernel reads and writes wasm_host_irqs non-atomically, so the bits are written to guest memory
    /// only when a kernel thread calls into the host (<see cref="DeliverPendingIrqs"/>).
    /// </summary>
    /// <remarks>
    /// An SMP kernel's other CPUs set bits in that word too (their interrupts for CPU 0), atomically, and CPU 0 waits
    /// on it: there the bit is set at once, atomically, and the word's waiters are notified.
    /// </remarks>
    public void RaiseIrq(int bit) => RaiseIrqs(1 << bit);

    /// <summary>Raises several host IRQ bits at once: the kernel takes them together.</summary>
    private void RaiseIrqs(int bits)
    {
        if (_smp && Volatile.Read(ref _irqAddr) != 0 && _memory is { } memory)
        {
            memory.AtomicOr32(_irqAddr, (uint)bits);
            WakeCpu0();
            return;
        }
        Interlocked.Or(ref _pendingIrqs, bits);
        _wake.Set();
    }

    /// <summary>Writes pending IRQ bits to wasm_host_irqs. Call only on a kernel thread.</summary>
    internal bool DeliverPendingIrqs()
    {
        int bits = Interlocked.Exchange(ref _pendingIrqs, 0);
        if (bits == 0 || _memory is null) return false;
        if (_smp) _memory.AtomicOr32(_irqAddr, (uint)bits);
        else _memory.WriteU32(_irqAddr, _memory.ReadU32(_irqAddr) | (uint)bits);
        return true;
    }

    /// <summary>Ends CPU 0's wait, wherever it waits: in its idle, or in the kernel for another CPU (on its word of pending interrupts).</summary>
    private unsafe void WakeCpu0()
    {
        _wake.Set();
        if (_smp && Volatile.Read(ref _irqAddr) != 0 && _memory is { } memory) AtomicWaiters.Notify(memory.Pointer + _irqAddr, int.MaxValue);
    }

    /// <summary>A point the kernel passes regularly (reading the clock, yielding).</summary>
    internal void OnKernelCheckpoint()
    {
        ThrowIfExited();
        if (Volatile.Read(ref _pendingIrqs) != 0) DeliverPendingIrqs();
    }

    /// <summary>The poll_oneoff wait. Returns on a host event, a stop or the timeout.</summary>
    /// <remarks>
    /// CPU 0 of an SMP kernel idles until its word of pending interrupts is no longer 0 or is notified: another
    /// CPU's interrupt for it ends the wait as a host event does.
    /// </remarks>
    internal unsafe void Idle(long timeoutNs)
    {
        Interlocked.Increment(ref _idles);
        if (timeoutNs <= 0) return;
        if (_smp)
        {
            AtomicWaiters.Wait32((int*)(Memory.Pointer + _irqAddr), 0, timeoutNs == long.MaxValue ? -1 : timeoutNs);
            return;
        }
        int ms = timeoutNs >= (long)int.MaxValue * 1_000_000 ? Timeout.Infinite : (int)((timeoutNs + 999_999) / 1_000_000);
        long start = HostProfile.Now();
        _wake.WaitOne(ms);
        if (HostProfile.Enabled) HostProfile.Idle(start);
    }

    // ---- Snapshots ----

    /// <summary>A <see cref="SnapshotAsync"/> waiting for the kernel's consistent point.</summary>
    private sealed class SnapshotWaiter(SnapshotOptions options)
    {
        public SnapshotOptions Options { get; } = options;
        public TaskCompletionSource<KernelSnapshot> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Whether this kernel can resume a snapshot (it exports <c>kw_resume</c>), and so take one. Known once started.</summary>
    public bool SupportsSnapshots => _instance?.HasExport("kw_resume") ?? _module.Exports.Any(e => e.Name == "kw_resume");

    /// <summary>
    /// Saves the machine (upstream's Kernel.snapshot()): the kernel parks every task (arch/wasm/kernel/park.c) and, at
    /// the point where all its state is in memory, the host copies the memory, leaving out the pages the kernel
    /// reports free, and seals every disk (<see cref="ISnapshotBlockDevice.Seal"/>: its content becomes durable and the
    /// snapshot records its identity and write generation; disks are not copied). Without
    /// <see cref="SnapshotOptions.Stop"/> the guest keeps running, and its next write to a disk makes the snapshot
    /// unrestorable with that disk; with it the kernel never runs again after the copy. Fails
    /// (<see cref="SnapshotException"/>) if a task does not park within 2 s (the message names it), if block or shm
    /// requests are in flight at that point, or if a disk cannot be in a snapshot; the kernel then runs on.
    /// </summary>
    /// <exception cref="InvalidOperationException">The kernel is not running, or a snapshot is in progress.</exception>
    /// <exception cref="NotSupportedException">This kernel or machine cannot be in a snapshot (no <c>kw_resume</c>, a graphics card, or managed devices).</exception>
    /// <exception cref="SnapshotException">A disk cannot be in a snapshot.</exception>
    public Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new SnapshotOptions();
        if (_instance is null || Result is not null) throw new InvalidOperationException("snapshot: the kernel is not running");
        if (!SupportsSnapshots) throw new NotSupportedException("snapshot: this kernel cannot resume one (no kw_resume)");
        // virtio-gpu keeps resources and 3D contexts on the host, which a snapshot does not save
        if (Gpu is not null) throw new NotSupportedException("snapshot: a machine with a graphics card cannot be in a snapshot");
        // rlcdev's queues and the requests in flight are not in a snapshot yet (docs/managed-devices.md, Snapshots)
        if (ManagedDevices is not null) throw new NotSupportedException("snapshot: a machine with managed devices cannot be in a snapshot");
        for (int i = 0; i < _options.Disks.Count; i++)
        {
            string? why = _options.Disks[i] is ISnapshotBlockDevice ? null : "it does not support snapshots";
            try
            {
                (_options.Disks[i] as ISnapshotBlockDevice)?.GetSnapshotState();
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                why = ex.Message;
            }
            if (why is not null) throw new SnapshotException($"snapshot: disk wd{(char)('a' + i)}: {why}");
        }
        if (Interlocked.CompareExchange(ref _snapshotting, 1, 0) != 0) throw new InvalidOperationException("snapshot: one is in progress");
        var waiter = new SnapshotWaiter(options);
        Volatile.Write(ref _snapshotWaiter, waiter);
        if (cancellationToken.CanBeCanceled)
        {
            // Given up before the consistent point: the kernel's cycle runs on and its snapshot point finds no waiter
            var registration = cancellationToken.Register(() =>
            {
                if (Interlocked.CompareExchange(ref _snapshotWaiter, null, waiter) == waiter)
                    FailSnapshot(waiter, new OperationCanceledException(cancellationToken));
            });
            waiter.Done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }
        if (Result is not null && Interlocked.CompareExchange(ref _snapshotWaiter, null, waiter) == waiter)
            FailSnapshot(waiter, new SnapshotException("snapshot: the kernel is not running"));
        else
        {
            bool dropCaches = options.DropCaches ?? (options.Stop || options.Commit is not null);
            RaiseIrqs(1 << IrqSnapshot | (dropCaches ? 1 << IrqDropCaches : 0));
        }
        return waiter.Done.Task;
    }

    private void FinishSnapshot(SnapshotWaiter waiter, KernelSnapshot snapshot)
    {
        Volatile.Write(ref _snapshotting, 0);
        waiter.Done.TrySetResult(snapshot);
    }

    private void FailSnapshot(SnapshotWaiter waiter, Exception error)
    {
        Volatile.Write(ref _snapshotting, 0);
        if (error is OperationCanceledException oce) waiter.Done.TrySetCanceled(oce.CancellationToken);
        else waiter.Done.TrySetException(error);
    }

    /// <summary>
    /// unkernel.wasm_snapshot_point(result, blocker, free_map, free_bits): the end of a snapshot cycle. With result 0
    /// the kernel is at its consistent point (every task parked; on SMP every other CPU held), where the memory is
    /// copied during the call; otherwise result is the error and blocker names the task that did not park. Returns 0,
    /// or -EBUSY if the host cannot save the machine there; the kernel then resumes everything.
    /// </summary>
    private int SnapshotPoint(int result, long blocker, long freeMap, long freeBits)
    {
        var waiter = Interlocked.Exchange(ref _snapshotWaiter, null);
        if (waiter is null)
        {
            Trace("[host] wasm_snapshot_point without a snapshot asked for");
            return -EBUSY;
        }
        string who = blocker != 0 ? Memory.ReadCString((ulong)blocker, 64) : "";
        if (result != 0)
        {
            FailSnapshot(waiter, new SnapshotException($"snapshot: errno {-result}{(who is { Length: > 0 } and not "-" ? $", {who} did not park" : "")}"));
            return 0;
        }
        // A mount's connection survives the restore, so neither it nor the packets queued for the guest may hold data
        var fileServer = Volatile.Read(ref _fileServer);
        bool mounts = fileServer?.HasExports == true;
        string[] busy = [.. new[]
        {
            _block.Busy ? "block requests in flight" : null,
            _shm.SnapshotBlocker() is { } shm ? $"{shm} in flight" : null,
            mounts ? fileServer!.SnapshotBlocker() : null,
            mounts && _vsockDevice.HasQueued ? "vsock packets on the way to the guest" : null,
        }.OfType<string>()];
        if (busy.Length > 0)
        {
            FailSnapshot(waiter, new SnapshotException($"snapshot: {string.Join(", ", busy)}"));
            return -EBUSY;
        }
        long start = Stopwatch.GetTimestamp();
        // The disks' content at this point (no request in flight) becomes durable; their next writes start a new generation
        var disks = new List<DiskSnapshotState>(_options.Disks.Count);
        try
        {
            foreach (var disk in _options.Disks) disks.Add(((ISnapshotBlockDevice)disk).Seal());
        }
        catch (Exception ex)
        {
            FailSnapshot(waiter, new SnapshotException($"snapshot: disk wd{(char)('a' + disks.Count)}: {ex.Message}", ex));
            return -EBUSY;
        }
        ReadOnlySpan<byte> free = freeMap != 0 && freeBits > 0 ? Memory.GetSpan((ulong)freeMap, (int)((freeBits + 7) / 8)) : default;
        var snapshot = new KernelSnapshot
        {
            Fingerprint = Banner ?? "",
            Cpus = Cpus,
            Memory = SnapshotMemory.Copy(Memory, free, freeBits, out long freeBytes),
            FreeBytes = freeBytes,
            MonotonicNanoseconds = _wasi!.MonotonicNs(),
            ConsoleSize = Volatile.Read(ref _consoleSize),
            Input = PendingConsoleInput(),
            Disks = disks,
            Devices = new DeviceSnapshots
            {
                Vsock = _vsockDevice.SaveState() is { } vsock
                    ? vsock with { Mounts = mounts ? fileServer!.Save() : vsock.Mounts, Commands = CommandSnapshots?.Invoke() ?? [] }
                    : null,
                Network = _net.SaveState(),
                Shm = _shm.SaveState(),
            },
        };
        Trace($"[host] snapshot: {snapshot.Memory.StoredBytes / 1048576.0:F1} MiB of {snapshot.Memory.Size / 1048576} MiB kept ({freeBytes / 1048576.0:F1} MiB free left out), copied in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
        if (waiter.Options.Commit is { } commit) return HoldForCommit(waiter, snapshot, commit);
        if (waiter.Options.Stop)
        {
            // Nothing runs after the copy: this stack unwinds without running kernel code
            Exit(new ExitResult(ExitResult.CodePowerOff, "stopped after a snapshot", ExitKind.Stopped));
            FinishSnapshot(waiter, snapshot);
            throw new StackDroppedException();
        }
        FinishSnapshot(waiter, snapshot);
        return 0;
    }

    /// <summary>
    /// <see cref="SnapshotOptions.Commit"/> at the consistent point: the kernel waits here, on this kernel thread,
    /// until the snapshot is stored. Stored: the kernel stops here for good. Not stored (the commit failed or timed out):
    /// answer 0, and the kernel resumes every task as after a snapshot without stop; its clocks have moved on by the
    /// wait, as for a virtual machine its hypervisor paused. Host events meanwhile only queue or set IRQ bits.
    /// </summary>
    private int HoldForCommit(SnapshotWaiter waiter, KernelSnapshot snapshot, Func<KernelSnapshot, CancellationToken, Task> commit)
    {
        using var given = new CancellationTokenSource();
        var timeout = waiter.Options.CommitTimeout;
        Exception? error = null;
        bool timedOut = false;
        try
        {
            var task = Task.Run(() => commit(snapshot, given.Token));
            if (!task.Wait(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout))
            {
                timedOut = true;
                given.Cancel();
                error = new TimeoutException($"the commit did not finish within {timeout.TotalSeconds:F0} s");
            }
        }
        catch (AggregateException ex)
        {
            error = ex.InnerExceptions is [var one] ? one : ex;
        }
        if (error is null)
        {
            Exit(new ExitResult(ExitResult.CodePowerOff, "stopped after a snapshot", ExitKind.Stopped));
            FinishSnapshot(waiter, snapshot);
            throw new StackDroppedException();
        }
        string state = Result is { } r ? $"the kernel has ended ({r.Reason})" : "the kernel runs on";
        FailSnapshot(waiter, new SnapshotCommitException($"snapshot: not committed ({error.Message}); {state}", timedOut, error));
        ThrowIfExited();
        return 0;
    }

    private byte[] PendingConsoleInput()
    {
        lock (_inputLock)
        {
            var input = new byte[_inputQueued];
            int n = 0, offset = _inputOffset;
            foreach (var chunk in _input)
            {
                chunk.AsSpan(offset).CopyTo(input.AsSpan(n));
                n += chunk.Length - offset;
                offset = 0;
            }
            return input;
        }
    }

    /// <summary>What a restore needs before anything is allocated: the CPUs, disks and devices of the snapshot.</summary>
    private void CheckRestore(KernelSnapshot snapshot)
    {
        if (snapshot.Cpus != Cpus)
            throw new SnapshotException($"snapshot: the snapshot has {snapshot.Cpus} CPU{(snapshot.Cpus == 1 ? "" : "s")}, this machine has {Cpus}{(_smp ? "" : " (the kernel is not an SMP kernel)")}");
        if (DiskSnapshots.Mismatch(snapshot.Disks, _options.Disks) is { } disks) throw new SnapshotException($"snapshot: {disks}");
        var network = _options.Network;
        if (snapshot.Devices.Mismatch(_options.EnableVsock, network is not null, network is not null ? network.MacAddress : default, _options.EnableShm) is { } devices)
            throw new SnapshotException($"snapshot: {devices}");
        if (_options.Gpu is not null) throw new SnapshotException("snapshot: the snapshot has no graphics card, but this machine is given one");
        if (_options.ManagedDevices is not null) throw new SnapshotException("snapshot: the snapshot has no managed devices, but this machine is given some");
        if (!SupportsSnapshots) throw new SnapshotException("snapshot: this kernel cannot resume one (no kw_resume)");
        var saved = snapshot.Devices.Vsock?.Mounts ?? [];
        foreach (var m in saved)
        {
            var given = _options.RestoreMounts.FirstOrDefault(g => g.GuestPath == m.GuestPath)
                ?? throw new SnapshotException($"snapshot: the snapshot has {m.HostDirectory} mounted at {m.GuestPath}, which this machine is not given (RestoreMounts)");
            if (given.ReadOnly != m.ReadOnly) throw new SnapshotException($"snapshot: the mount at {m.GuestPath} is {(m.ReadOnly ? "" : "not ")}read-only in the snapshot");
            if (!Directory.Exists(given.HostDirectory)) throw new SnapshotException($"snapshot: the mount at {m.GuestPath}: {given.HostDirectory} is not a directory");
        }
        foreach (var g in _options.RestoreMounts)
        {
            if (!saved.Any(m => m.GuestPath == g.GuestPath)) throw new SnapshotException($"snapshot: nothing is mounted at {g.GuestPath} in the snapshot");
        }
    }

    /// <summary>
    /// Puts a snapshot into the fresh instance's memory (over the data that instantiation applied) and gives the host
    /// side what the old kernel told it; the kernel then enters at kw_resume, never at _start.
    /// </summary>
    private void LoadSnapshot(KernelSnapshot snapshot)
    {
        if (snapshot.Fingerprint != Banner)
            throw new SnapshotException($"snapshot: saved by another kernel build (\"{snapshot.Fingerprint}\", this one is \"{Banner}\")");
        long end = _instance!.HasExport("_end") ? Convert.ToInt64(_instance.GetGlobal("_end")) : (long)_memory!.Size;
        snapshot.Memory.RestoreInto(_memory!, end);
        // Requests raised before the snapshot are gone; a console of another size makes hvc_wasm read the new one
        int size = Volatile.Read(ref _consoleSize);
        bool resized = size != 0 && size != snapshot.ConsoleSize;
        if (size == 0) _consoleSize = snapshot.ConsoleSize;
        _memory!.WriteU32(_irqAddr, resized ? 1u << IrqConsole : 0);
        _wasi!.ContinueMonotonicFrom(snapshot.MonotonicNanoseconds);
        if (snapshot.Devices.Vsock is { } vsock)
        {
            _vsockDevice.RestoreState(vsock);
            // The mounts: the host ends of their connections, which the kernel keeps (it resets every other)
            foreach (var m in vsock.Mounts)
            {
                var given = _options.RestoreMounts.First(g => g.GuestPath == m.GuestPath);
                var fileSystem = new HostDirectoryFileSystem(given.HostDirectory);
                _restoredMounts.Add(FileServer.Restore(m, fileSystem, Vsock!.Adopt(m.Connection)));
            }
            _vsockDevice.KeepConnections(vsock.Mounts.Select(m => (m.Connection.RemotePort, m.Connection.LocalPort)));
        }
        if (snapshot.Devices.Network is { } network) _net.RestoreState(network);
        if (snapshot.Devices.Shm is { } shm) _shm.RestoreState(shm);
        if (snapshot.Input.Length > 0) SendInput(snapshot.Input);
        _restored = true;
    }

    // ---- unkernel imports ----

    private void RegisterUnkernelImports(WasmImports imports)
    {
        const string M = "unkernel";
        imports.AddFunction(M, "wasm_switch_to", new Func<long, long, int, int, long>((prev, next, isNew, prevDead) =>
        {
            ThrowIfExited();
            return _tasks!.SwitchTo(prev, next, isNew, prevDead);
        }));
        imports.AddFunction(M, "wasm_snapshot_point", new Func<int, long, long, long, int>(SnapshotPoint));
        imports.AddFunction(M, "wasm_dump_stacktrace", new Action<long, long>(DumpStackTrace));
        // An SMP kernel: the address of the word that says whether the data segments are initialised, the CPUs it
        // may bring up, and their start
        imports.AddFunction(M, "wasm_init_flag", new Func<long>(InitFlag));
        imports.AddFunction(M, "wasm_cpu_count", new Func<int>(() => Cpus));
        imports.AddFunction(M, "wasm_cpu_start", new Func<int, long, int>(StartCpu));
        imports.AddFunction(M, "wasm_stack_drop", new Action<long>(task => _tasks!.DropStack(task)));
        imports.AddFunction(M, "wasm_driver_console_size", new Func<int>(() => Volatile.Read(ref _consoleSize)));

        // The kernel's CPU for guest code: the kernel calls it by imports of its own (KernelPart)
        foreach (KernelPart part in _parts) part.AddImports(imports);

        // kwblk
        imports.AddFunction(M, "wasm_driver_block_info", new Func<int, long, int>(_block.Info));
        imports.AddFunction(M, "wasm_driver_block_submit", new Func<long, int>(_block.Submit));
        imports.AddFunction(M, "wasm_driver_block_reap", new Func<long>(_block.Reap));

        // kwvsock
        imports.AddFunction(M, "wasm_driver_vsock_init", new Func<int, int, int>(_vsockDevice.Init));
        imports.AddFunction(M, "wasm_driver_vsock_send", new Func<long, long, int, int>(_vsockDevice.Send));
        imports.AddFunction(M, "wasm_driver_vsock_rx_len", new Func<int>(_vsockDevice.RxLength));
        imports.AddFunction(M, "wasm_driver_vsock_recv", new Func<long, int, int>(_vsockDevice.Receive));
        imports.AddFunction(M, "wasm_driver_vsock_keep", new Func<int, int, int>(_vsockDevice.Keep));

        // kwnet
        imports.AddFunction(M, "wasm_driver_net_init", new Func<long, long>(_net.Init));
        imports.AddFunction(M, "wasm_driver_net_send", new Func<long, long, long>(_net.Send));
        imports.AddFunction(M, "wasm_driver_net_rx_len", new Func<long>(_net.RxLength));
        imports.AddFunction(M, "wasm_driver_net_recv", new Func<long, long, long>(_net.Receive));

        // kwshm
        imports.AddFunction(M, "wasm_driver_shm_init", new Func<int, int>(_shm.Init));
        imports.AddFunction(M, "wasm_driver_shm_request", new Func<long, int, int>(_shm.Request));
        imports.AddFunction(M, "wasm_driver_shm_attach", new Action<int, int, int, long, long, int>(_shm.Attach));
        imports.AddFunction(M, "wasm_driver_shm_detach", new Action<int>(_shm.Detach));
        imports.AddFunction(M, "wasm_driver_shm_reply", new Action<int, int>(_shm.Reply));

        // kwvirtio: with no device, init answers 0 and the kernel calls none of the others
        imports.AddFunction(M, "wasm_driver_virtio_init", new Func<int, int>(_virtio.Init));
        imports.AddFunction(M, "wasm_driver_virtio_features", new Func<int, long>(_virtio.Features));
        imports.AddFunction(M, "wasm_driver_virtio_set_features", new Func<int, long, int>(_virtio.SetFeatures));
        imports.AddFunction(M, "wasm_driver_virtio_config", new Action<int, int, long, int, int>(_virtio.Config));
        imports.AddFunction(M, "wasm_driver_virtio_status", new Action<int, int>(_virtio.Status));
        imports.AddFunction(M, "wasm_driver_virtio_queue_max", new Func<int, int, int>(_virtio.QueueMax));
        imports.AddFunction(M, "wasm_driver_virtio_queue_set", new Func<int, int, int, long, long, long, int>(_virtio.QueueSet));
        imports.AddFunction(M, "wasm_driver_virtio_notify", new Action<int, int>(_virtio.Notify));
        imports.AddFunction(M, "wasm_driver_virtio_interrupt", new Func<int, int>(_virtio.Interrupt));
    }

    internal void DumpStackTrace(long buf, long max)
    {
        var s = Encoding.UTF8.GetBytes(Environment.StackTrace);
        int n = (int)Math.Min(s.Length, Math.Max(0, max - 1));
        Memory.Write((ulong)buf, s.AsSpan(0, n));
        Memory.WriteU8((ulong)buf + (ulong)n, 0);
    }

    /// <summary>The address of __wasm_init_memory_flag (the kernel exports it), or 0.</summary>
    private long InitFlag()
        => _instance is { } instance && instance.HasExport("__wasm_init_memory_flag") ? Convert.ToInt64(instance.GetGlobal("__wasm_init_memory_flag")) : 0;

    /// <summary>
    /// unkernel.wasm_cpu_start(cpu, idle): starts a secondary CPU, which enters the kernel with its idle task once its
    /// copy of the kernel is compiled. The kernel waits for it to come online.
    /// </summary>
    private int StartCpu(int cpu, long idle)
    {
        if (!_smp || cpu < 1 || cpu >= Cpus || Result is not null) return -ENOSYS;
        if (!_threads.TryEnter()) return -ENOSYS; // the kernel has exited
        var secondary = new SecondaryCpu(this, _wasi!, _options, cpu, idle, _threads);
        lock (_secondaries) _secondaries.Add(secondary);
        // A restored kernel starts its CPUs only to resume them (__kw_resume)
        secondary.Start(_kernelCopies[cpu - 1], InitFlag(), resume: _restored);
        return 0;
    }

    /// <summary>
    /// Fills in imports the host does not implement. Device probes (wasm_driver_*_init) return -ENODEV so that
    /// the kernel does not register the device. Anything else traps when called (no stubs that silently return 0).
    /// </summary>
    private void StubMissingImports(WasmImports imports)
    {
        var stubbed = new List<string>();
        // (an import module of which the host serves nothing at all is no device's: a part of the kernel's side
        // answers it, and without the part the kernel cannot run)
        foreach (string module in _module.FunctionImports.Select(f => f.Module).Distinct())
        {
            if (_compiled!.StaticImports.ContainsKey(module) || _module.FunctionImports.Any(f => f.Module == module && imports.TryGetFunction(f.Module, f.Name, out _))) continue;
            throw new InvalidOperationException($"the kernel imports the functions of \"{module}\", which are no device's of the host's: a part of the kernel's side answers them, "
                + $"and none is in the kernel's assembly or beside the application ({KernelPart.BesidePattern})"
                + (KernelPart.Beside.TryGetValue(module, out Type? there) ? $": {KernelPart.Unsupported(there)}" : ""));
        }
        foreach (var imp in _module.FunctionImports)
        {
            if (imports.TryGetFunction(imp.Module, imp.Name, out _)) continue;
            var ft = _module.Types[imp.TypeIndex];
            bool isProbe = imp.Module == "unkernel" && imp.Name.StartsWith("wasm_driver_", StringComparison.Ordinal) && imp.Name.EndsWith("_init", StringComparison.Ordinal);
            imports.AddFunction(imp.Module, imp.Name, isProbe
                ? ImportStubs.Constant(ft, -ENODEV)
                : ImportStubs.Throwing(ft, $"{imp.Module}.{imp.Name}"));
            if (!isProbe) stubbed.Add($"{imp.Module}.{imp.Name}");
        }
        if (stubbed.Count > 0)
            Trace($"[host] imports without a device (trap if called): {stubbed.Count}");
    }

    /// <summary>How long <see cref="TearDownAsync"/> waits for the kernel's threads by default.</summary>
    public static readonly TimeSpan DefaultTearDownTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The kernel assemblies of this process: loaded, taken again from machines that were taken apart
    /// (<see cref="TearDownAsync"/>), and waiting for the next machine.
    /// </summary>
    public static KernelReuseStatistics ReuseStatistics => new(KernelLoadContext.Loads, KernelLoadContext.Reuses, KernelLoadContext.Pooled);

    /// <summary>The machine has been taken apart (<see cref="TearDownAsync"/>): its memory is freed.</summary>
    public bool IsTornDown => _teardown is { IsCompletedSuccessfully: true, Result: true };

    /// <summary>
    /// Takes the machine apart, stopping it first if it runs: waits until no thread runs the kernel's code (a task's
    /// thread unwinds at its next call into the host, which the clock makes every few milliseconds), no block request
    /// is in flight; then releases the kernel's instances (the static fields of
    /// their generated code, so that this host and all it reaches can be collected), hands a kernel loaded from an
    /// assembly back for the next machine of the process, and frees the guest CPU engine's code and the guest's
    /// memory. A process then keeps nothing of a machine that has ended, and the next machine skips loading the kernel.
    /// </summary>
    /// <remarks>
    /// The memory stays (as it did before there was a tear-down) when the machine has a graphics card or kwshm, whose
    /// host sides read it from the host's own threads, and when a thread does not unwind within the timeout.
    /// </remarks>
    /// <returns>Whether the machine was taken apart.</returns>
    public Task<bool> TearDownAsync(TimeSpan? timeout = null)
    {
        if (Result is null) Stop("torn down");
        lock (_teardownLock) return _teardown ??= TearDownCoreAsync(timeout ?? DefaultTearDownTimeout);
    }

    private async Task<bool> TearDownCoreAsync(TimeSpan timeout)
    {
        var waited = Stopwatch.StartNew();
        TimeSpan Left() => timeout - waited.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;
        bool Gave(string what)
        {
            Trace($"[host] tear-down: {what} after {waited.Elapsed.TotalSeconds:F1} s; the machine keeps its memory");
            return false;
        }

        // A thread unwinds at its next call into the host. A secondary CPU that idles waits in the kernel itself, on a
        // word of its own and with its timer's timeout, which may be none: it is woken where the host can find the word
        while (await Task.WhenAny(_threads.None, Task.Delay(TimeSpan.FromMilliseconds(100) < Left() ? TimeSpan.FromMilliseconds(100) : Left())).ConfigureAwait(false) != _threads.None)
        {
            if (Left() == TimeSpan.Zero) return Gave($"{_threads.Count} kernel threads still run");
            if (_smp) WakeWaitsInMemory();
        }
        while (_block.InFlight > 0)
        {
            if (Left() == TimeSpan.Zero) return Gave($"{_block.InFlight} block requests are still in flight");
            await Task.Delay(5).ConfigureAwait(false);
        }
        foreach (var copy in _kernelCopies)
            if (await Task.WhenAny(copy, Task.Delay(Left())).ConfigureAwait(false) != copy) return Gave("a copy of the kernel is still being loaded");

        // Nothing runs the kernel's code any more, on any CPU. The parts of the kernel's side let go while the
        // kernel is still there to say it to them
        foreach (KernelPart part in Secondaries.SelectMany(s => s.Parts).Concat(_parts)) part.Close();
        var kernels = new List<CompiledModule>();
        if (_compiled is not null) kernels.Add(_compiled);
        kernels.AddRange(_kernelCopies.Where(copy => copy.IsCompletedSuccessfully).Select(copy => copy.Result));
        foreach (var kernel in kernels.Distinct())
        {
            ReleaseState(kernel);
            if (_kernelAssemblyPath is { } path) KernelLoadContext.Return(kernel, path);
        }
        if (Gpu is null && !_shm.Enabled)
        {
            Volatile.Write(ref _irqAddr, 0); // a late interrupt from the host (console input) no longer writes the word
            _memory?.Dispose();
        }
        Trace($"[host] tear-down: done in {waited.Elapsed.TotalMilliseconds:F0} ms");
        return true;
    }

    /// <summary>
    /// Wakes this process's threads that wait in <c>memory.atomic.wait32</c> on a word of the guest's memory (Linux,
    /// where such a wait is a futex on the memory itself: a thread's <c>/proc/self/task/ID/syscall</c> names the
    /// address it waits on). An idle secondary CPU waits on a word of its own that the kernel does not export; after
    /// the wake it reads the clock, and unwinds there. Elsewhere such a CPU ends its wait when its timer is due.
    /// </summary>
    private unsafe void WakeWaitsInMemory()
    {
        if (!OperatingSystem.IsLinux() || !AtomicWaiters.UsesFutex || _memory is not { } memory) return;
        string futex = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "202",
            System.Runtime.InteropServices.Architecture.Arm64 => "98",
            _ => "",
        };
        if (futex.Length == 0) return;
        ulong start = (ulong)memory.Pointer, end = start + memory.Size;
        try
        {
            foreach (string task in Directory.EnumerateDirectories("/proc/self/task"))
            {
                string[] call;
                try
                {
                    call = File.ReadAllText(Path.Combine(task, "syscall")).Split(' ');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue; // the thread has ended, or the file cannot be read
                }
                if (call.Length < 2 || call[0] != futex || !call[1].StartsWith("0x", StringComparison.Ordinal)) continue;
                ulong address = Convert.ToUInt64(call[1][2..], 16);
                if (address >= start && address < end && address % 4 == 0)
                {
                    Trace($"[host] tear-down: waking a wait at 0x{address - start:x} in the guest's memory");
                    // The kernel waits again while the word is 0, so the word must say something: every bit, taken
                    // for interrupts, whose handling calls the host (the clock at least), where the thread unwinds
                    Interlocked.Or(ref *(int*)address, -1);
                    AtomicWaiters.Notify((void*)address, int.MaxValue);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No /proc: the wait ends when its timer is due
        }
    }

    /// <summary>
    /// Clears the static fields that a compiled module's generated code keeps its instance's state in (the memory's
    /// address and size, the imports, the table, the globals): what the imports reach can then be collected, and the
    /// module can be bound for another instance (<see cref="WasmCompiler.Load"/>; instantiation sets every one of
    /// them again). No thread may run the module's code.
    /// </summary>
    internal static unsafe void ReleaseState(CompiledModule compiled)
    {
        foreach (var type in (IEnumerable<Type>)[compiled.StateType, .. compiled.FunctionClasses])
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (field.IsLiteral || field.IsInitOnly) continue;
                object? empty = field.FieldType.IsPointer ? Pointer.Box(null, field.FieldType)
                    : field.FieldType.IsValueType ? Activator.CreateInstance(field.FieldType)
                    : null;
                field.SetValue(null, empty);
            }
    }

    public void Dispose()
    {
        if (Result is null) Stop("disposed");
        // Its renderer, if it has one, is for the next machine of the process
        Gpu?.Dispose();
        // Kernel threads may still be running, so the memory lives on unless the machine is taken apart (TearDownAsync)
    }
}

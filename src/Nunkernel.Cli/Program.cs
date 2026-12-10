using System.Diagnostics;
using System.Text;
using Nunkernel;
using Nunkernel.Devices;
using Nunkernel.Host;
using Nunkernel.Networking;

// Nunkernel CLI: runs the unkernel Linux kernel (Wasm) compiled to CIL (or precompiled to native code with
// --precompile), boots it and attaches the console.
var opts = CliOptions.Parse(args, out int usageExit);
if (opts is null) return usageExit;

string? kernelPath = opts.KernelPath ?? LinuxMachine.FindKernel();
if (kernelPath is null || !File.Exists(kernelPath))
{
    Console.Error.WriteLine("[host] kernel not found: pass --kernel PATH (unkernel.wasm or vmlinux32.wasm) or run from the repository (kernel/unkernel.wasm)");
    return 2;
}

// --save-assembly PATH: compile the kernel to CIL, save it (the repository's kernel/unkernel.cil.dll) and exit. With
// --cpus above 1: the SMP kernel that the kernel file carries (kernel/unkernel.smp.cil.dll)
if (opts.SaveAssembly is not null)
{
    var saveTime = Stopwatch.StartNew();
    byte[] bytes = File.ReadAllBytes(kernelPath);
    if (opts.Cpus > 1 && Nunkernel.Host.KernelPatch.SmpKernelFromBundle(bytes) is { } smp) bytes = smp;
    var kernel = Nunkernel.Runtime.Wasm.WasmModule.Parse(bytes);
    if (opts.Cpus > 1 && !kernel.Imports.Any(i => i.Module == "unkernel" && i.Name == "wasm_cpu_start"))
    {
        // Neither a bundle with the SMP kernel as a patch nor an SMP kernel itself
        Console.Error.WriteLine($"[host] {kernelPath} has no SMP kernel to save an assembly of");
        return 1;
    }
    await KernelAssembly.SaveAsync(kernel, opts.SaveAssembly, guardedMemory: !opts.CheckedMemory, splitFunctions: !opts.NoKernelSplit);
    Console.Error.WriteLine($"[host] saved {opts.SaveAssembly} ({new FileInfo(opts.SaveAssembly).Length / 1048576.0:F1} MiB, {saveTime.Elapsed.TotalSeconds:F1} s)");
    return 0;
}

// --restore FILE: resume a snapshot instead of booting
KernelSnapshot? restore = null;
if (opts.Restore is not null)
{
    try
    {
        restore = await KernelSnapshot.LoadAsync(opts.Restore);
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
    {
        Console.Error.WriteLine($"[host] cannot load the snapshot {opts.Restore}: {ex.Message}");
        return 2;
    }
    if (opts.CpusGiven && opts.Cpus != restore.Cpus)
    {
        Console.Error.WriteLine($"[host] --restore: the snapshot has {restore.Cpus} CPU(s), --cpus {opts.Cpus} given");
        return 2;
    }
}

var stdout = Console.OpenStandardOutput();
var stderr = Console.OpenStandardError();
var stdoutLock = new Lock();
if ((opts.Exec is not null || opts.Forwards.Count > 0 || opts.Mounts.Count > 0 || opts.Commands.Count > 0) && opts.NoVsock)
{
    Console.Error.WriteLine("[host] --exec, --forward, --mount and --command need vsock (drop --no-vsock)");
    return 2;
}

// --command NAME|PATH=PROGRAM: a host command that runs the host program PROGRAM with the guest's arguments, in the
// host directory of the guest's working directory (through --mount), else in the current directory
var commands = new List<HostCommand>();
foreach (var spec in opts.Commands)
{
    int eq = spec.IndexOf('=');
    try
    {
        if (eq <= 0 || eq == spec.Length - 1) throw new ArgumentException($"--command NAME|PATH=PROGRAM, not {spec}");
        commands.Add(HostCommand.FromProcess(spec[..eq], spec[(eq + 1)..], new HostProcessOptions { WorkingDirectory = Environment.CurrentDirectory }));
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine($"[host] {ex.Message}");
        return 2;
    }
}

// --mount HOSTDIR:GUESTPATH[:ro]: 9p over vsock. A restore continues the snapshot's mounts on the directories given
// for their paths; the others are mounted once the guest's kwtty server is up
var mountSpecs = new List<(string Spec, HostMount Mount)>();
foreach (var spec in opts.Mounts)
{
    bool ro = spec.EndsWith(":ro", StringComparison.Ordinal);
    string body = ro ? spec[..^3] : spec;
    int split = body.LastIndexOf(":/", StringComparison.Ordinal);
    if (split <= 0)
    {
        Console.Error.WriteLine($"[host] --mount HOSTDIR:GUESTPATH[:ro], not {spec}");
        return 2;
    }
    string hostDir = body[..split], guestPath = body[(split + 1)..];
    if (!Directory.Exists(hostDir))
    {
        Console.Error.WriteLine($"[host] --mount: no directory {hostDir}");
        return 2;
    }
    mountSpecs.Add((spec, new HostMount(hostDir, guestPath, ro)));
}
var savedMounts = restore?.Devices.Vsock?.Mounts ?? [];
var restoreMounts = mountSpecs.Where(m => savedMounts.Any(s => s.GuestPath == m.Mount.GuestPath)).ToList();
if (savedMounts.FirstOrDefault(s => !restoreMounts.Any(m => m.Mount.GuestPath == s.GuestPath)) is { } missing)
{
    Console.Error.WriteLine($"[host] --restore: the snapshot has {missing.HostDirectory} mounted at {missing.GuestPath}{(missing.ReadOnly ? " (read-only)" : "")}; give it again: --mount {missing.HostDirectory}:{missing.GuestPath}{(missing.ReadOnly ? ":ro" : "")}");
    return 2;
}

// --distro NAME|FILE|none: by default alpine, unless the boot is a custom one (--initrd, --append or --disk); a
// restore's default is the image the snapshot names (or none)
bool customBoot = opts.Initrd is not null || opts.Append is not null || opts.Disks.Count > 0;
string? distroArg = opts.Distro ?? (restore is not null ? restore.DistroDisk?.Name ?? "none" : customBoot ? null : "alpine");
string? distroPath = null;
if (distroArg is not null and not "none")
{
    if (File.Exists(distroArg)) distroPath = distroArg;
    else if (distroArg.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)))
    {
        try
        {
            distroPath = await DistroImages.FetchAsync(distroArg, new DistroFetchOptions { Progress = DownloadProgress() });
        }
        catch (Exception ex) when (opts.Distro is null && restore is null)
        {
            Console.Error.WriteLine($"[host] cannot get the default distro image (alpine): {ex.Message}; booting the base shell (--distro none)");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[host] --distro {distroArg}: {ex.Message}");
            return 2;
        }
    }
    else
    {
        Console.Error.WriteLine($"[host] --distro: no file {distroArg}");
        return 2;
    }
}

// --disk without a distro or initramfs boots root=/dev/wda without an initramfs
bool diskBoot = opts.Disks.Count > 0 && distroPath is null && opts.Initrd is null && restore is null;
byte[]? initrd = opts.Initrd switch
{
    null => diskBoot ? [] : null,
    "none" => [],
    var path => File.ReadAllBytes(path),
};
string? cmdline = opts.Append ?? (diskBoot ? "console=hvc0 root=/dev/wda rw" : null);

// Networking (a user-mode NAT over host sockets) is on by default, as upstream's CLI:
// the guest is 10.0.2.15, the gateway 10.0.2.2 is the host's 127.0.0.1, DNS is 10.0.2.3
using var network = opts.NoNet ? null : new NetStack(new NetStackOptions
{
    HostLoopback = true,
    Mtu = opts.NetMtu,
    Log = opts.Verbose ? msg => Console.Error.WriteLine(msg) : null,
});

var disks = new List<IBlockDevice>();
foreach (var spec in opts.Disks)
{
    bool ro = spec.EndsWith(":ro", StringComparison.Ordinal);
    string path = ro ? spec[..^3] : spec;
    try
    {
        IBlockDevice disk = new FileBlockDevice(path, readOnly: ro || opts.Snapshot);
        if (opts.Snapshot && !ro) disk = new MemoryBlockDevice(disk, ownsBase: true);
        disks.Add(disk);
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"[host] --disk {spec}: {ex.Message}");
        return 2;
    }
}

(int, int)? consoleSize = null;
try
{
    if (!Console.IsOutputRedirected) consoleSize = (Console.WindowWidth, Console.WindowHeight);
}
catch (IOException) { }

if (restore is not null)
    Console.Error.WriteLine($"[host] restoring {opts.Restore} ({restore.Memory.Size / 1048576} MiB{(restore.Cpus > 1 ? $", {restore.Cpus} CPUs" : "")})");
var sw = Stopwatch.StartNew();
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = kernelPath,
    MemoryMiB = opts.MemoryMiB,
    CommandLine = cmdline,
    Initrd = initrd,
    DistroImage = distroPath,
    Disks = disks,
    DataDiskPath = opts.DataDisk,
    ConsoleSize = consoleSize,
    ConsoleOutput = data =>
    {
        // With --exec stdout is the command's: the console goes to stderr with -v, else nowhere
        if (opts.Exec is not null && !opts.Verbose) return;
        var target = opts.Exec is not null ? stderr : stdout;
        lock (stdoutLock)
        {
            target.Write(data);
            target.Flush();
        }
    },
    EnableVsock = !opts.NoVsock,
    EnableShm = opts.Shm,
    Gpu = opts.Gl ? new VirtioGpuOptions { Virgl = VirglMode.Preferred } : opts.Gpu ? new VirtioGpuOptions() : null,
    EnableJit = !opts.NoJit,
    JitCompilerThreads = opts.JitThreads,
    Cpus = opts.Cpus,
    EnableJitRegisterHomes = !opts.JitLocalRegisters,
    EnableJitSimd = !opts.NoJitSimd,
    EnableJitNative = opts.JitNative,
    EnableJitTiered = opts.JitTiered,
    EnableGuestCpu = opts.CpuNative,
    SplitKernelFunctions = !opts.NoKernelSplit,
    Precompile = opts.Precompile,
    PrecompilerOptions = new KernelPrecompilerOptions { Progress = PrecompileProgress() },
    GuardedMemory = !opts.CheckedMemory,
    Network = network,
    Restore = restore,
    RestoreMounts = [.. restoreMounts.Select(m => m.Mount)],
    Commands = commands,
    ConsoleCaptureLimit = 0,
    Log = msg => Console.Error.WriteLine(msg),
    Trace = opts.Verbose ? msg => Console.Error.WriteLine(msg) : null,
});

try
{
    await machine.StartAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine(restore is not null ? $"[host] restore failed: {ex.Message}" : $"[host] boot failed: {ex.Message}");
    if (opts.Verbose) Console.Error.WriteLine(ex);
    return ExitResult.CodeFatal;
}

if (opts.Verbose && machine.Timings is { } t)
{
    Console.Error.WriteLine($"[host] {machine.Banner}");
    Console.Error.WriteLine($"[host] guest code: {machine.GuestCodeRunner}");
    Console.Error.WriteLine($"[host] parse {t.Parse.TotalMilliseconds:F0} ms, {(t.Precompiled ? "load the precompiled kernel" : "compile")} {t.Compile.TotalMilliseconds:F0} ms, instantiate {t.Instantiate.TotalMilliseconds:F0} ms");
}

var forwards = new List<IDisposable>();
foreach (var spec in opts.Forwards)
{
    bool udp = spec.EndsWith("/udp", StringComparison.OrdinalIgnoreCase);
    var parts = (udp || spec.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase) ? spec[..^4] : spec).Split(':');
    if (parts.Length != 2 || !int.TryParse(parts[0], out int hostPort) || !int.TryParse(parts[1], out int guestPort)
        || hostPort is < 1 or > 65535 || guestPort is < 1 or > 65535)
    {
        Console.Error.WriteLine($"[host] --forward HOSTPORT:GUESTPORT[/udp] (ports 1 to 65535), not {spec}");
        return 2;
    }
    if (udp && network is null)
    {
        Console.Error.WriteLine($"[host] --forward {spec}: UDP goes through the network (drop --no-net)");
        return 2;
    }
    try
    {
        if (udp)
        {
            forwards.Add(machine.ForwardUdpPort(hostPort, guestPort));
            Console.Error.WriteLine($"[host] forwarding UDP 127.0.0.1:{hostPort} to the guest's port {guestPort} (from 10.0.2.2)");
        }
        else
        {
            forwards.Add(machine.ForwardPort(hostPort, guestPort));
            Console.Error.WriteLine($"[host] forwarding 127.0.0.1:{hostPort} to the guest's 127.0.0.1:{guestPort}");
        }
    }
    catch (System.Net.Sockets.SocketException ex)
    {
        Console.Error.WriteLine($"[host] --forward {spec}: {ex.Message}");
        return 2;
    }
}

// The mounts that are not the snapshot's, once the guest's kwtty server is up
var mounts = new List<Task<GuestMount?>>();
foreach (var m in machine.Mounts)
{
    if (opts.Verbose || opts.Exec is null) Console.Error.WriteLine($"\r[host] mounted {m.HostPath} at {m.GuestPath}{(m.ReadOnly ? " (read-only)" : "")} (from the snapshot)");
}
foreach (var (spec, (hostDir, guestPath, ro)) in mountSpecs.Except(restoreMounts))
{
    mounts.Add(Task.Run(async () =>
    {
        try
        {
            var m = await machine.MountAsync(hostDir, guestPath, ro);
            if (opts.Verbose || opts.Exec is null) Console.Error.WriteLine($"\r[host] mounted {m.HostPath} at {guestPath}{(ro ? " (read-only)" : "")}");
            return m;
        }
        catch (Exception ex) when (ex is GuestMountException or GuestProcessException)
        {
            Console.Error.WriteLine($"\r[host] --mount {spec}: {ex.Message}");
            return (GuestMount?)null;
        }
    }));
}

using var cts = new CancellationTokenSource();
if (opts.Exec is not null)
{
    // --exec: run the command in the guest through kwtty, relay stdio, exit with its status
    await Task.WhenAll(mounts);
    int status = await ExecCommand.RunAsync(machine, opts.Exec, opts.User, opts.TimeoutSeconds, stdout, stderr);
    await machine.StopAsync();
    if (opts.Verbose) PrintStatistics(machine, sw);
    return status;
}
bool interactive = opts.Input is null && !Console.IsInputRedirected;
ConsoleMode? rawMode = null;
var script = new ScriptInput(machine);
if (opts.Input is not null)
{
    _ = Task.Run(() => script.RunAsync(opts.Input, cts.Token));
}
else if (interactive)
{
    rawMode = ConsoleMode.Enter();
    _ = Task.Factory.StartNew(() =>
    {
        try { InteractiveInput.Run(machine, cts.Token); }
        catch (Exception ex) { Console.Error.WriteLine($"[host] console input failed: {ex}"); }
    }, TaskCreationOptions.LongRunning);
}
else
{
    _ = Task.Run(() => PipeInput.RunAsync(machine, cts.Token));
}

var exited = machine.Completion;
Task finished = opts.TimeoutSeconds > 0
    ? await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(opts.TimeoutSeconds)))
    : await Task.WhenAny(exited);

cts.Cancel();
rawMode?.Dispose();
await script.Snapshots; // a {save=FILE} still being written

int code;
if (finished != exited)
{
    Console.Error.WriteLine($"\n[host] timeout after {opts.TimeoutSeconds} s");
    await machine.StopAsync();
    code = 124;
}
else
{
    var result = await exited;
    if (result.Kind != ExitKind.Halt || opts.Verbose)
        Console.Error.WriteLine($"\n[host] kernel exited: {result.Reason} (code {result.Code})");
    code = result.Kind == ExitKind.Stopped ? 0 : result.Code;
}

if (opts.Verbose) PrintStatistics(machine, sw);
foreach (var f in forwards) f.Dispose();
foreach (var d in disks) d.Dispose();
return code;

static void PrintStatistics(LinuxMachine machine, Stopwatch sw)
{
    var st = machine.Statistics;
    Console.Error.WriteLine($"[host] {sw.Elapsed.TotalSeconds:F2} s, {st.TaskSwitches} task switches, {st.TasksStarted} tasks on {st.TaskThreads} threads, {st.Idles} idles"
        + (machine.Cpus > 1 ? $", {machine.CpusStarted} of {machine.Cpus} CPUs" : ""));
    var j = machine.JitStatistics;
    // (a kernel whose kwemu never asked for the JIT it was offered ran on the interpreter alone)
    Console.Error.WriteLine($"[host] guest code: {machine.GuestCodeRunner}"
        + (j.Enabled && !j.Requested && machine.GuestCpuStatistics is null ? ", which the kernel never asked for: kwemu's interpreter ran it" : ""));
    if (j.Requested)
        Console.Error.WriteLine($"[host] jit: {j.Compiled} compiled ({j.Bytes / 1024} KiB of Wasm, {j.ILBytes / 1024} KiB of IL, {j.Split} split into {j.SplitRegions} regions, {j.Recompiled} recompiled, {j.Unoptimized} unoptimized, {j.Chained} chained, {j.Simd} with SIMD, {j.RegistersInMemory} registers in memory, {j.CompileMilliseconds:F0} ms in the background, max {j.MaxCompileMilliseconds:F1} ms), " +
            $"{j.Live} live (max {j.MaxLive}), {j.Freed} freed, {j.Discarded} discarded, {j.Unloaded} unloaded, {j.Failed} failed");
    if (j.NativeCompiled + j.NativeFallbacks > 0)
        Console.Error.WriteLine($"[host] jit: {j.NativeCompiled} compiled to machine code ({j.NativeCodeBytes / 1024} KiB, {j.NativeMilliseconds:F0} ms, max {j.MaxNativeMilliseconds:F2} ms), {j.NativeFallbacks} to CIL, {j.Promoted} promoted to CIL");
    if (machine.GuestCpuStatistics is { } c)
    {
        var e = c.Engine;
        long all = c.NativeInstructions + c.Interpreted;
        Console.Error.WriteLine($"[host] cpu: {c.NativeInstructions:N0} instructions as machine code, {c.Interpreted:N0} interpreted ({100.0 * c.Interpreted / Math.Max(1, all):F2}%) in {c.InterpreterCalls:N0} calls; {c.Runs:N0} runs, {e.NativeExits:N0} exits from machine code ({e.LinkExits:N0} to link, {e.IndirectMisses:N0} indirect, {e.TlbFills:N0} TLB fills, {e.Faults:N0} faults, {e.HandBacks:N0} handed back, {e.TwoPageAccesses:N0} accesses in two pages)");
        Console.Error.WriteLine($"[host] cpu: {e.Blocks:N0} blocks of {e.Instructions:N0} instructions translated in {e.TranslateTime.TotalMilliseconds:F0} ms, {e.CodeBytes / 1024:N0} KiB of code and {e.StubBytes / 1024:N0} KiB of stubs; {e.Invalidated:N0} blocks invalidated, {e.StoresIntoCode:N0} pages of code stored into, {e.PageRefills:N0} page slots filled ({e.PagesChecked:N0} pages checked block by block), {e.Flushes:N0} flushes of the mappings, {e.CacheFlushes} of the code; {e.Switches:N0} changes of the address space ({e.BroughtBack:N0} entries brought back in {e.SwitchTime.TotalMilliseconds:F0} ms){(e.Announced > 0 ? $"; {e.Announced:N0} pages checked for other CPUs' new code" : "")}");
        if (e.MapChanges != 0)
            Console.Error.WriteLine($"[host] cpu: {e.RegisterMaps} register maps, changed {e.MapChanges:N0} times for an address space");
        if (e.Veneers != 0)
            Console.Error.WriteLine($"[host] cpu: {e.Veneers:N0} veneers, for jumps to blocks that a branch does not reach");
        if (e.HostInstructions != 0)
            Console.Error.WriteLine($"[host] cpu: {e.HostInstructions:N0} host instructions in the blocks' own code, {(double)e.HostInstructions / Math.Max(1, c.NativeInstructions):F4} a guest instruction (NUNKERNEL_CPU_COUNT)");
        if (e.HostInstructionsOf is { } of)
            Console.Error.WriteLine("[host] cpu: of them, a guest instruction: " + string.Join(", ", of.Select((n, k) => $"{Nunkernel.GuestCpu.CpuEngineStatistics.KindNames[k]} {(double)n / Math.Max(1, c.NativeInstructions):F3}")));
        if (e.UnalignedLooks != 0)
            Console.Error.WriteLine($"[host] cpu: {e.UnalignedLooks:N0} accesses that were not at a multiple of their size, each six instructions that are not counted above");
        if (e.CodeFlushes != 0)
            Console.Error.WriteLine($"[host] cpu: the instruction cache told of new code {e.CodeFlushes:N0} times, in {e.CodeFlushTime.TotalMilliseconds:F0} ms");
        if (c.Untranslated.Count > 0)
            Console.Error.WriteLine("[host] cpu: untranslated instructions (word with its register fields cleared, times): " + string.Join(", ", c.Untranslated.Select(u => $"{u.Word:x8} {u.Count:N0}")));
    }
}

static Action<KernelPrecompileProgress> PrecompileProgress()
{
    long lastPercent = -1;
    var sw = new Stopwatch();
    return p =>
    {
        switch (p.Stage)
        {
            case "download" when p.Total is > 0:
                long percent = p.Loaded * 100 / p.Total.Value;
                if (percent == lastPercent) return;
                lastPercent = percent;
                Console.Error.Write($"\r[host] downloading crossgen2: {percent}% of {p.Total.Value / 1048576.0:F1} MiB");
                if (p.Loaded == p.Total) Console.Error.WriteLine();
                break;
            case "compile":
                sw.Start();
                Console.Error.WriteLine("[host] precompiling the kernel to native code (once per kernel and Nunkernel build)");
                break;
            case "done":
                Console.Error.WriteLine($"[host] precompiled in {sw.Elapsed.TotalSeconds:F1} s");
                break;
        }
    };
}

static Action<DistroFetchProgress> DownloadProgress()
{
    long lastPercent = -1;
    return p =>
    {
        if (p.Stage != "download" || p.Total is not > 0) return;
        long percent = p.Loaded * 100 / p.Total.Value;
        if (percent == lastPercent) return;
        lastPercent = percent;
        Console.Error.Write($"\r[host] downloading {p.Name}: {percent}% of {p.Total.Value / 1048576.0:F1} MiB");
        if (p.Loaded == p.Total) Console.Error.WriteLine();
    };
}

internal sealed record CliOptions
{
    public string? KernelPath { get; init; }
    public int MemoryMiB { get; init; } = 256;
    public string? Append { get; init; }
    public string? Initrd { get; init; }
    public string? Input { get; init; }
    public double TimeoutSeconds { get; init; }
    public bool Verbose { get; init; }
    public string? Distro { get; init; }
    public IReadOnlyList<string> Disks { get; init; } = [];
    public string? DataDisk { get; init; }
    public bool Snapshot { get; init; }
    public string? Exec { get; init; }
    public string? User { get; init; }
    public bool NoVsock { get; init; }
    public bool Shm { get; init; }
    public bool Gpu { get; init; }
    public bool Gl { get; init; }
    public bool NoNet { get; init; }
    public bool NoJit { get; init; }
    public int JitThreads { get; init; }
    public int Cpus { get; init; } = 1;
    public bool JitLocalRegisters { get; init; }
    public bool NoJitSimd { get; init; }
    public bool JitNative { get; init; }
    public bool JitTiered { get; init; }
    public bool CpuNative { get; init; }
    public bool NoKernelSplit { get; init; }
    public bool Precompile { get; init; }
    public bool CheckedMemory { get; init; }
    public int? NetMtu { get; init; }
    public IReadOnlyList<string> Forwards { get; init; } = [];
    public IReadOnlyList<string> Mounts { get; init; } = [];
    public IReadOnlyList<string> Commands { get; init; } = [];
    public string? SaveAssembly { get; init; }
    public string? Restore { get; init; }
    public bool CpusGiven { get; init; }

    public const string Usage = """
        usage: Nunkernel.Cli [options]
          --kernel PATH      unkernel.wasm (bundle) or vmlinux32.wasm (default: the repository's
                             kernel/unkernel.wasm)
          --mem MiB          guest memory (default 256)
          --append "ARGS"    kernel command line (default: the bundled one)
          --initrd FILE|none initramfs (default: the bundled one)
          --distro NAME|FILE|none
                             distro image: alpine (the default), debian, an image file, or none for the base shell;
                             a NAME is downloaded once from the upstream release and cached
          --disk FILE[:ro]   attach a disk image (/dev/wda, wdb, ... after the distro; repeatable)
          --snapshot         keep writes to --disk images in memory
          --data FILE        attach the persistent data disk (/data), created from the kernel's template if missing
          --exec "COMMAND"   run COMMAND with sh -c in the guest (over vsock), relay stdin, stdout and stderr,
                             and exit with its status; the console is shown on stderr with -v
          --user NAME        the guest user --exec runs as (default: the distro's, root in the base shell)
          --no-vsock         do not offer the vsock device
          --shm              offer kwshm (/dev/kwshm: guest shmem files the host reads in place)
          --gpu              offer a virtio-gpu device (/dev/dri/card0 and renderD128; the guest renders in software)
          --gl               that device with 3D: the guest's Mesa (its virtio_gpu driver) renders on the host's
                             OpenGL through virglrenderer (Windows; eng/fetch-virglrenderer gets the native library).
                             Without it, or without OpenGL, the device is as with --gpu
          --no-jit           interpret guest code only (by default kwemu's JIT tier compiles hot code)
          --cpus N           the guest's CPUs (default 1; at most 16). More than one run the bundle's SMP kernel, a
                             CPU on threads of its own each: guest programs run at the same time
          --jit-threads N    background threads compiling the guest JIT's code (default: the processors less one,
                             four at most)
          --jit-local-registers
                             compiled guest code copies the guest's registers into locals when it is entered and
                             back when it is left, as kwemu emits it (slower; by default it works on kwemu's
                             register file directly)
          --no-jit-simd      the guest's vector and crypto instructions (AdvSIMD, AES, SHA) run through kwemu's
                             interpreter, as without SIMD in the host (by default they are compiled too)
          --jit-native       compile the guest JIT's code straight to x64 machine code, on a thread of its own
                             (a spike; x64 Linux only; by default it is compiled to CIL in the background)
          --jit-tiered       the guest JIT's code runs as machine code first, and its hot modules are compiled to
                             CIL in the background (a spike; x64 Linux only)
          --cpu-native       run the guest's code on the host's own engine instead of kwemu's JIT: AArch64
                             translated straight to machine code, kwemu's interpreter for what has no translation
                             (experimental; x64 and arm64, Linux and Windows; with --cpus every CPU has an engine
                             of its own)
          --no-kernel-split  compile every function of the kernel in one method: the JIT then leaves the largest
                             unoptimized, kwemu's interpreter among them (by default they are split; a precompiled
                             kernel has them whole either way, crossgen2 optimizes them whatever their size)
          --precompile       run the kernel precompiled to native code by crossgen2 (faster guest code and boot;
                             the first run builds the image, about 10 s, and downloads crossgen2 once; the image
                             is cached per kernel)
          --checked-memory   check every guest memory access against the bounds (slower). By default 8 GiB of
                             address space is reserved behind the guest memory and accesses are unchecked: one out
                             of bounds (a kernel or JIT bug) then ends the process with an access violation
                             instead of the "trap" exit
          --no-net           no network (by default a user-mode NAT of TCP and UDP over host sockets:
                             the guest is 10.0.2.15, the gateway 10.0.2.2 is the host's 127.0.0.1, DNS 10.0.2.3)
          --net-mtu N        the MTU handed out by DHCP
          --forward HOSTPORT:GUESTPORT[/udp]
                             forward the host's 127.0.0.1:HOSTPORT to the guest's 127.0.0.1:GUESTPORT (over vsock;
                             repeatable); with /udp, UDP datagrams to the guest's GUESTPORT, from 10.0.2.2 (through
                             the network)
          --mount HOSTDIR:GUESTPATH[:ro]
                             mount a host directory in the guest (9p over vsock; repeatable)
          --command NAME|PATH=PROGRAM
                             a host command: the guest runs NAME (from /run/kw/bin, first on PATH) or PATH (made
                             in the guest) and the host runs PROGRAM with the guest's arguments, in the host directory
                             of the guest's working directory (a --mount; else the current directory), stdin, stdout
                             and stderr relayed, its exit code passed back (repeatable). The guest then runs PROGRAM
                             with arguments of its choosing
          --input "TEXT"     type TEXT into the console (\n = Enter, ^C = Ctrl-C, {N} = wait N seconds,
                             {save=FILE} = save a snapshot of the machine to FILE and run on, {suspend=FILE} = save
                             it and stop)
          --restore FILE     resume a snapshot instead of booting: the same kernel, --disk and --data images (unchanged
                             since), devices (--no-net, --no-vsock, --shm) and CPUs, and a --mount for each of its
                             mounts (the same guest path, :ro as it was); the distro image is the one the snapshot
                             names unless --distro is given; --mem, --initrd and --append do not apply
          --timeout SECONDS  stop after SECONDS (exit code 124)
          -v, --verbose      timings and statistics
          --save-assembly PATH
                             compile the kernel to CIL, save it as an assembly and exit (kernel/unkernel.cil.dll:
                             eng/update-kernel does it); with --checked-memory, for checked memory; with
                             --no-kernel-split, with every function whole; with --cpus above 1, the SMP kernel
                             (kernel/unkernel.smp.cil.dll)
        Interactive when stdin is a terminal; Ctrl-] quits.
        Snapshots: a writable --disk or --data image gets an IMAGE.kwsnap with its write generation when a snapshot
        first includes it; a restore refuses an image written after the snapshot, and the first write after a restore
        makes the snapshot unrestorable. Mounts survive a restore, with the files the guest has open; --exec and
        --forward sessions and the guest's TCP connections do not (the guest's ends are reset).
        Exit codes: 0 power off, 1 halt, 2 restart, 124 timeout, 253 panic, 254 trap, 255 fatal.
        """;

    public static CliOptions? Parse(string[] args, out int exitCode)
    {
        exitCode = 0;
        var o = new CliOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            try
            {
                o = args[i] switch
                {
                    "--kernel" => o with { KernelPath = Next() },
                    "--mem" => o with { MemoryMiB = int.Parse(Next()) },
                    "--append" => o with { Append = Next() },
                    "--initrd" => o with { Initrd = Next() },
                    "--input" => o with { Input = Next() },
                    "--timeout" => o with { TimeoutSeconds = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                    "-v" or "--verbose" => o with { Verbose = true },
                    "--distro" => o with { Distro = Next() },
                    "--disk" => o with { Disks = [.. o.Disks, Next()] },
                    "--data" => o with { DataDisk = Next() },
                    "--snapshot" => o with { Snapshot = true },
                    "--exec" => o with { Exec = Next() },
                    "--user" => o with { User = Next() },
                    "--no-vsock" => o with { NoVsock = true },
                    "--shm" => o with { Shm = true },
                    "--gpu" => o with { Gpu = true },
                    "--gl" => o with { Gl = true },
                    "--no-net" => o with { NoNet = true },
                    "--no-jit" => o with { NoJit = true },
                    "--jit-threads" => o with { JitThreads = int.Parse(Next()) },
                    "--cpus" => o with { Cpus = int.Parse(Next()), CpusGiven = true },
                    "--jit-local-registers" => o with { JitLocalRegisters = true },
                    "--no-jit-simd" => o with { NoJitSimd = true },
                    "--jit-native" => o with { JitNative = true },
                    "--jit-tiered" => o with { JitTiered = true },
                    "--cpu-native" => o with { CpuNative = true },
                    "--no-kernel-split" => o with { NoKernelSplit = true },
                    "--precompile" => o with { Precompile = true },
                    "--checked-memory" => o with { CheckedMemory = true },
                    "--net-mtu" => o with { NetMtu = int.Parse(Next()) },
                    "--forward" => o with { Forwards = [.. o.Forwards, Next()] },
                    "--mount" => o with { Mounts = [.. o.Mounts, Next()] },
                    "--command" => o with { Commands = [.. o.Commands, Next()] },
                    "--save-assembly" => o with { SaveAssembly = Next() },
                    "--restore" => o with { Restore = Next() },
                    "-h" or "--help" => throw new OperationCanceledException(),
                    var a => throw new ArgumentException($"unknown option {a}"),
                };
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine(Usage);
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(Usage);
                exitCode = 2;
                return null;
            }
        }
        return o;
    }
}

/// <summary>
/// The --input script: \n is Enter, ^C is Ctrl-C, {N} waits N seconds, {save=FILE} saves a snapshot of the machine to
/// FILE and lets it run on, {suspend=FILE} saves one and stops the machine (only once the file is written).
/// </summary>
internal sealed class ScriptInput(LinuxMachine machine)
{
    private Task _snapshots = Task.CompletedTask;

    /// <summary>Completes once the snapshots asked for so far are written.</summary>
    public Task Snapshots => _snapshots;

    public async Task RunAsync(string script, CancellationToken ct)
    {
        var text = new StringBuilder();
        for (int i = 0; i < script.Length && !ct.IsCancellationRequested; i++)
        {
            char c = script[i];
            if (c == '\\' && i + 1 < script.Length)
            {
                char e = script[++i];
                text.Append(e switch { 'n' => '\r', 'r' => '\r', 't' => '\t', 'e' => '\x1b', '\\' => '\\', _ => e });
            }
            else if (c == '^' && i + 1 < script.Length && char.IsAsciiLetterUpper(script[i + 1]))
            {
                text.Append((char)(script[++i] - '@'));
            }
            else if (c == '{' && script.IndexOf('}', i) is int end and > 0 && Token(script[(i + 1)..end]) is { } token)
            {
                Flush();
                await token().ConfigureAwait(false);
                i = end;
            }
            else
            {
                text.Append(c);
            }
        }
        Flush();

        void Flush()
        {
            if (text.Length == 0) return;
            machine.SendConsoleInput(text.ToString());
            text.Clear();
        }

        Func<Task>? Token(string token)
        {
            if (double.TryParse(token, System.Globalization.CultureInfo.InvariantCulture, out double seconds))
                return () => Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            if (token.StartsWith("save=", StringComparison.Ordinal) && token.Length > 5)
                return () => Save(token[5..], stop: false);
            if (token.StartsWith("suspend=", StringComparison.Ordinal) && token.Length > 8)
                return () => Save(token[8..], stop: true);
            return null;
        }
    }

    // Saves wait for one another; the script goes on meanwhile
    private Task Save(string file, bool stop)
    {
        _snapshots = _snapshots.ContinueWith(_ => SaveAsync(file, stop), TaskScheduler.Default).Unwrap();
        return Task.CompletedTask;
    }

    private async Task SaveAsync(string file, bool stop)
    {
        var sw = Stopwatch.StartNew();
        TimeSpan copied = TimeSpan.Zero, written = TimeSpan.Zero;
        try
        {
            KernelSnapshot snapshot;
            if (stop)
            {
                // The machine stops only once the file is written: a failed write leaves it running
                snapshot = await machine.SnapshotAsync(new SnapshotOptions
                {
                    Commit = async (s, token) =>
                    {
                        copied = sw.Elapsed;
                        await s.SaveAsync(file, token).ConfigureAwait(false);
                        written = sw.Elapsed - copied;
                    },
                }).ConfigureAwait(false);
            }
            else
            {
                snapshot = await machine.SnapshotAsync().ConfigureAwait(false);
                copied = sw.Elapsed;
                await snapshot.SaveAsync(file).ConfigureAwait(false);
                written = sw.Elapsed - copied;
            }
            Console.Error.WriteLine($"\r\n[host] snapshot: {file}, {new FileInfo(file).Length / 1048576.0:F1} MiB of {snapshot.Memory.Size / 1048576} MiB " +
                $"({snapshot.FreeBytes / 1048576.0:F0} MiB free left out, parked and copied in {copied.TotalMilliseconds:F0} ms, written in {written.TotalMilliseconds:F0} ms)" +
                (stop ? ", stopped" : ""));
        }
        catch (Exception ex) when (ex is SnapshotException or InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"\r\n[host] snapshot failed: {ex.Message}");
        }
    }
}

/// <summary>--exec: runs a command in the guest and relays its stdio.</summary>
internal static class ExecCommand
{
    public static async Task<int> RunAsync(LinuxMachine machine, string command, string? user, double timeoutSeconds, Stream stdout, Stream stderr)
    {
        using var cts = timeoutSeconds > 0 ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : new CancellationTokenSource();
        try
        {
            await using var process = await machine.SpawnAsync("sh", ["-c", command], new GuestProcessOptions { User = user }, cts.Token);
            var output = Task.WhenAll(
                CopyAsync(process.StandardOutput, stdout, cts.Token),
                CopyAsync(process.StandardError, stderr, cts.Token));
            // Host stdin: only when it is redirected (a terminal would wait for input the command may not want)
            if (Console.IsInputRedirected)
            {
                _ = Task.Run(async () =>
                {
                    await using var input = process.StandardInput;
                    try { await Console.OpenStandardInput().CopyToAsync(input, cts.Token); } catch (Exception) { }
                });
            }
            else await process.StandardInput.DisposeAsync();
            var status = await process.Exited.WaitAsync(cts.Token);
            await output;
            return status.ShellExitCode;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[host] --exec: timeout after {timeoutSeconds} s");
            return 124;
        }
        catch (GuestProcessException ex)
        {
            Console.Error.WriteLine($"[host] --exec: {ex.Message}");
            return ex.Code == "EREMOTE" ? 127 : 255;
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        int n;
        while ((n = await from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
            await to.FlushAsync(cancellationToken);
        }
    }
}

/// <summary>Forwards piped standard input to the console as is.</summary>
internal static class PipeInput
{
    public static async Task RunAsync(LinuxMachine machine, CancellationToken ct)
    {
        using var stdin = Console.OpenStandardInput();
        var buf = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            int n = await stdin.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            machine.SendConsoleInput(buf.AsSpan(0, n));
        }
    }
}

/// <summary>Translates terminal key presses to bytes and sends them (the guest tty echoes and edits lines).</summary>
internal static class InteractiveInput
{
    public static void Run(LinuxMachine machine, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!Console.KeyAvailable)
            {
                Thread.Sleep(5);
                continue;
            }
            var key = Console.ReadKey(intercept: true);
            var bytes = Translate(key);
            if (bytes is [0x1d])
            {
                Console.Error.WriteLine("\n[host] Ctrl-] pressed, exiting");
                _ = machine.StopAsync();
                return;
            }
            if (bytes.Length > 0) machine.SendConsoleInput(bytes);
        }
    }

    private static byte[] Translate(ConsoleKeyInfo key)
    {
        string? seq = key.Key switch
        {
            ConsoleKey.UpArrow => "\x1b[A",
            ConsoleKey.DownArrow => "\x1b[B",
            ConsoleKey.RightArrow => "\x1b[C",
            ConsoleKey.LeftArrow => "\x1b[D",
            ConsoleKey.Home => "\x1b[H",
            ConsoleKey.End => "\x1b[F",
            ConsoleKey.Delete => "\x1b[3~",
            ConsoleKey.PageUp => "\x1b[5~",
            ConsoleKey.PageDown => "\x1b[6~",
            ConsoleKey.Insert => "\x1b[2~",
            ConsoleKey.Backspace => "\x7f",
            ConsoleKey.Enter => "\r",
            ConsoleKey.Escape => "\x1b",
            ConsoleKey.Tab => "\t",
            _ => null,
        };
        if (seq is not null) return Encoding.UTF8.GetBytes(seq);
        if (key.KeyChar != '\0') return Encoding.UTF8.GetBytes(key.KeyChar.ToString());
        if (!key.Modifiers.HasFlag(ConsoleModifiers.Control)) return [];
        // Unix terminals report 0x00 and 0x1c-0x1f as Ctrl+2/4-7; Windows reports them as Ctrl+symbol keys.
        return key.Key switch
        {
            >= ConsoleKey.A and <= ConsoleKey.Z => [(byte)(key.Key - ConsoleKey.A + 1)],
            ConsoleKey.D2 or ConsoleKey.Spacebar => [0x00],
            ConsoleKey.D4 or ConsoleKey.Oem5 => [0x1c],
            ConsoleKey.D5 or ConsoleKey.Oem6 => [0x1d],
            ConsoleKey.D6 => [0x1e],
            ConsoleKey.D7 or ConsoleKey.OemMinus => [0x1f],
            ConsoleKey.Oem4 => [0x1b],
            _ => [],
        };
    }
}

/// <summary>Passes Ctrl-C to the guest while in interactive mode.</summary>
internal sealed class ConsoleMode : IDisposable
{
    private readonly bool _treatControlC;

    private ConsoleMode()
    {
        _treatControlC = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
    }

    public static ConsoleMode Enter() => new();

    public void Dispose() => Console.TreatControlCAsInput = _treatControlC;
}

using Nunkernel.Networking;

namespace Nunkernel.Test;

/// <summary>
/// The guest CPU engine (docs/guest-cpu-engine.md): the guest's code as the host's machine code instead of kwemu's
/// interpreter and JIT. Skipped where there is no engine (it makes x64 code and arm64 code, for Linux and Windows).
/// </summary>
public class GuestCpuTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // With NUNKERNEL_CPU_HOST=arm64 on another host the engine's code runs on an emulated CPU, at a hundredth of
    // the speed: the tests are the same, and are given the time
    // (the kernel side's own switch, read as it reads it: the tests have no reference to its assembly either)
    private static readonly int Slow = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_HOST") switch
    {
        "arm64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64,
        "x64" => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64,
        _ => false,
    } ? 10 : 1;

    private static TimeSpan Minutes(int minutes) => TimeSpan.FromMinutes(minutes * Slow);

    // What ran outside the blocks because the blocks do not hold it: instructions without a translation, hand-backs,
    // the ends of slices, and anything left to kwemu. (The first tier of the CIL back end, an interpreter for code
    // whose block is not made yet, is not among them: "instructionsInterpreted" has both.)
    private static long NotInBlocks(IReadOnlyDictionary<string, long> cpu) => cpu["instructionsNotInBlocks"] + cpu["instructionsByKwemu"];

    // Floating point, integer arithmetic, string processing and pipes (the workload of JitTests)
    private static readonly string Workload = BootedMachine.Script("""
        seq 1 20000 | awk '{ s += sqrt($1) * 1.5 / ($1 + 0.25); p = p * 1.0000001 + log($1) } END { printf "%.12f %.6e\n", s, p }'
        i=0; t=0; while [ $i -lt 3000 ]; do i=$((i+1)); t=$(( (t * 31 + i) % 1000003 )); done; echo $t
        seq 1 5000 | sed 's/\(.\)\(.\)/\2\1/' | sort | uniq -c | sort -rn | head -3 | md5sum
        """);

    private static async Task<(string Output, IReadOnlyDictionary<string, long>? Cpu)> RunAsync(bool engine)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { EnableJit = false, EnableGuestCpu = engine });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = Minutes(3) }, Token);
        Assert.Equal(0, r.ExitCode);
        return (r.StandardOutput, m.GuestCpuCounters);
    }

    [Fact]
    public async Task MachineCodeComputesWhatTheInterpreterComputes()
    {
        var translated = await RunAsync(engine: true);
        Assert.SkipWhen(translated.Cpu is null, "no guest CPU engine on this host");
        var cpu = translated.Cpu!;
        Assert.True(cpu["blocks"] > 0, "no block was translated");
        Assert.True(cpu["instructionsInBlocks"] > 100_000_000, $"only {cpu["instructionsInBlocks"]:N0} instructions ran as machine code");
        // What the engine has no translation for is rare in such programs: the interpreter's share stays small
        Assert.True(NotInBlocks(cpu) * 100 < cpu["instructionsInBlocks"], $"{NotInBlocks(cpu):N0} instructions ran outside the blocks, of {cpu["instructionsInBlocks"]:N0}");
        Assert.StartsWith("421.208834342082 1.782438e+05\n", translated.Output);

        // The interpreter: the engine's own, which is all there is in the repository's kernel (it makes no blocks
        // then); kwemu's in a kernel that has kwemu, which the engine then has no part in
        var interpreted = await RunAsync(engine: false);
        if (interpreted.Cpu is { } alone)
        {
            Assert.Equal(0, alone["blocks"]);
            Assert.Equal(0, alone["instructionsInBlocks"]);
            Assert.True(alone["instructionsInterpreted"] > 100_000_000, $"only {alone["instructionsInterpreted"]:N0} instructions were interpreted");
        }
        Assert.Equal(interpreted.Output, translated.Output);
    }

    // The same in four processes at once, and what they wrote together
    private static readonly string Together = BootedMachine.Script("""
        nproc
        for n in 1 2 3 4; do
          ( i=0; t=$n; while [ $i -lt 4000 ]; do i=$((i+1)); t=$(( (t * 31 + i) % 1000003 )); done; echo $n $t > /tmp/t$n ) &
        done
        wait
        cat /tmp/t1 /tmp/t2 /tmp/t3 /tmp/t4
        seq 1 40000 | awk '{ s += sqrt($1) } END { printf "%.6f\n", s }'
        """);

    [Fact]
    public async Task SeveralCpusRunMachineCodeAndComputeWhatOneComputes()
    {
        async Task<(string Output, IReadOnlyDictionary<string, long>? Cpu, int Cpus)> RunAsync(int cpus)
        {
            await using var m = BootedMachine.CreateOrSkip(o => o with { EnableJit = false, EnableGuestCpu = true, Cpus = cpus });
            await m.StartAsync(Token);
            var options = new GuestProcessOptions { Timeout = Minutes(3), ConnectTimeout = Minutes(3) };
            var r = await m.ExecuteAsync("sh", ["-c", Together], options, Token);
            Assert.Equal(0, r.ExitCode);
            return (r.StandardOutput, m.GuestCpuCounters, m.CpusStarted);
        }

        var two = await RunAsync(2);
        Assert.SkipWhen(two.Cpu is null, "no guest CPU engine on this host");
        Assert.SkipWhen(two.Cpus == 1, "the kernel file carries no SMP kernel");
        Assert.StartsWith("2\n", two.Output);
        var cpu = two.Cpu!;
        Assert.True(cpu["instructionsInBlocks"] > 100_000_000, $"only {cpu["instructionsInBlocks"]:N0} instructions ran as machine code");
        Assert.True(NotInBlocks(cpu) * 100 < cpu["instructionsInBlocks"], $"{NotInBlocks(cpu):N0} instructions ran outside the blocks, of {cpu["instructionsInBlocks"]:N0}");

        var one = await RunAsync(1);
        Assert.StartsWith("1\n", one.Output);
        Assert.Equal(one.Output[2..], two.Output[2..]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)] // every CPU with an engine of its own: the runtime's threads, its atomics and its code patches across CPUs
    public async Task CoreClrPassesTheRuntimeChecksOnTheEngine(int cpus)
    {
        string? kernel = LinuxMachine.FindKernel();
        string? apps = DebianDotNetMachine.FindGuestApps();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found");
        Assert.SkipWhen(apps is null, "the guest programs were not built (artifacts/guest)");
        string debian;
        try
        {
            debian = await DistroImages.FetchAsync("debian", cancellationToken: Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            Assert.Skip($"the Debian image is not available: {ex.Message}");
            return;
        }

        using var network = new NetStack(new NetStackOptions { HostLoopback = true });
        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = kernel!, DistroImage = debian, MemoryMiB = 1024, Network = network, EnableGuestCpu = true, Cpus = cpus,
        });
        await machine.StartAsync(Token);
        Assert.SkipWhen(machine.GuestCpuCounters is null, "no guest CPU engine on this host");
        Assert.SkipWhen(cpus > 1 && machine.Cpus == 1, "the kernel file carries no SMP kernel");
        await machine.MountAsync(apps!, DebianDotNetMachine.GuestApps, readOnly: true, Token);

        // A JIT in the guest: its code is made, run, patched and made again under the engine
        var r = await machine.ExecuteAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestApp/Nunkernel.GuestApp",
            options: new GuestProcessOptions { Timeout = Minutes(5), ConnectTimeout = Minutes(3) }, cancellationToken: Token);

        Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        foreach (string check in new[] { "runtime", "threads", "tasks", "gc", "pinvoke", "exceptions", "codegen", "simd", "crypto", "files", "process", "sockets" })
            Assert.Contains($"ok   {check} ", r.StandardOutput);
        Assert.EndsWith("0 failure(s)\n", r.StandardOutput);
        var cpu = machine.GuestCpuCounters!;
        Assert.True(NotInBlocks(cpu) * 20 < cpu["instructionsInBlocks"], $"{NotInBlocks(cpu):N0} instructions ran outside the blocks, of {cpu["instructionsInBlocks"]:N0}");
    }
}

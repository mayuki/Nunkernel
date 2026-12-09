using Nunkernel.Networking;

namespace Nunkernel.Test;

/// <summary>
/// The guest CPU engine (docs/guest-cpu-engine.md): the guest's code as the host's machine code instead of kwemu's
/// interpreter and JIT. Skipped where there is no engine (it makes x64 code for Linux).
/// </summary>
public class GuestCpuTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Floating point, integer arithmetic, string processing and pipes (the workload of JitTests)
    private static readonly string Workload = BootedMachine.Script("""
        seq 1 20000 | awk '{ s += sqrt($1) * 1.5 / ($1 + 0.25); p = p * 1.0000001 + log($1) } END { printf "%.12f %.6e\n", s, p }'
        i=0; t=0; while [ $i -lt 3000 ]; do i=$((i+1)); t=$(( (t * 31 + i) % 1000003 )); done; echo $t
        seq 1 5000 | sed 's/\(.\)\(.\)/\2\1/' | sort | uniq -c | sort -rn | head -3 | md5sum
        """);

    private static async Task<(string Output, Host.GuestCpuStatistics? Cpu)> RunAsync(bool engine)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { EnableJit = false, EnableGuestCpu = engine });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.Equal(0, r.ExitCode);
        return (r.StandardOutput, m.GuestCpuStatistics);
    }

    [Fact]
    public async Task MachineCodeComputesWhatTheInterpreterComputes()
    {
        var translated = await RunAsync(engine: true);
        Assert.SkipWhen(translated.Cpu is null, "no guest CPU engine on this host");
        var cpu = translated.Cpu!;
        Assert.True(cpu.Engine.Blocks > 0, "no block was translated");
        Assert.True(cpu.NativeInstructions > 100_000_000, $"only {cpu.NativeInstructions:N0} instructions ran as machine code");
        // What the engine has no translation for is rare in such programs: the interpreter's share stays small
        Assert.True(cpu.Interpreted * 100 < cpu.NativeInstructions, $"{cpu.Interpreted:N0} instructions were the interpreter's, of {cpu.NativeInstructions:N0}");
        Assert.StartsWith("421.208834342082 1.782438e+05\n", translated.Output);

        var interpreted = await RunAsync(engine: false);
        Assert.Null(interpreted.Cpu);
        Assert.Equal(interpreted.Output, translated.Output);
    }

    [Fact]
    public async Task CoreClrPassesTheRuntimeChecksOnTheEngine()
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
            KernelPath = kernel!, DistroImage = debian, MemoryMiB = 1024, Network = network, EnableGuestCpu = true,
        });
        await machine.StartAsync(Token);
        Assert.SkipWhen(machine.GuestCpuStatistics is null, "no guest CPU engine on this host");
        await machine.MountAsync(apps!, DebianDotNetMachine.GuestApps, readOnly: true, Token);

        // A JIT in the guest: its code is made, run, patched and made again under the engine
        var r = await machine.ExecuteAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestApp/Nunkernel.GuestApp",
            options: new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromMinutes(3) }, cancellationToken: Token);

        Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        foreach (string check in new[] { "runtime", "threads", "tasks", "gc", "pinvoke", "exceptions", "codegen", "simd", "crypto", "files", "process", "sockets" })
            Assert.Contains($"ok   {check} ", r.StandardOutput);
        Assert.EndsWith("0 failure(s)\n", r.StandardOutput);
        var cpu = machine.GuestCpuStatistics!;
        Assert.True(cpu.Interpreted * 20 < cpu.NativeInstructions, $"{cpu.Interpreted:N0} instructions were the interpreter's, of {cpu.NativeInstructions:N0}");
    }
}

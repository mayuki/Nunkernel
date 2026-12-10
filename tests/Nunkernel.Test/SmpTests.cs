using Nunkernel.Host;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Test;

/// <summary>
/// Several CPUs: the bundle's SMP kernel, an instance per CPU on one shared memory
/// (<see cref="LinuxMachineOptions.Cpus"/>).
/// </summary>
public class SmpTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string KernelOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        return kernel;
    }

    [Fact]
    public void TheBundleCarriesTheSmpKernelAsAPatch()
    {
        byte[] bundle = File.ReadAllBytes(KernelOrSkip());
        // Applying the patch checks the result against the hash the patch carries
        byte[]? smp = KernelPatch.SmpKernelFromBundle(bundle);
        Assert.SkipWhen(smp is null, "this kernel file carries no SMP kernel");

        var up = WasmModule.Parse(bundle);
        var module = WasmModule.Parse(smp);
        // An SMP kernel: it starts CPUs, and its memory is one that several threads may use
        Assert.Contains(module.Imports, i => i.Module == "unkernel" && i.Name == "wasm_cpu_start");
        Assert.True(module.Imports.Single(i => i.Memory is not null).Memory!.Limits.Shared);
        Assert.DoesNotContain(up.Imports, i => i.Module == "unkernel" && i.Name == "wasm_cpu_start");
        Assert.Contains(module.Exports, e => e.Name == "kw_secondary_entry");
        // It boots as the bundle does: the initramfs and the command line come with it
        Assert.Equal(KernelHost.GetBundledBoot(up).CommandLine, KernelHost.GetBundledBoot(module).CommandLine);
        Assert.Equal(KernelHost.GetBundledBoot(up).Initrd, KernelHost.GetBundledBoot(module).Initrd);

        // A UP kernel has one CPU whatever it is offered
        using var host = new KernelHost(up, new KernelOptions { Cpus = 4 });
        Assert.Equal(1, host.Cpus);
        using var smpHost = new KernelHost(module, new KernelOptions { Cpus = 64 });
        Assert.Equal(KernelHost.MaxCpus, smpHost.Cpus);
    }

    // Floating point, integer arithmetic and string processing, long enough for kwemu to compile its hot blocks
    private static readonly string Prepare = BootedMachine.Script("""
        cat > /tmp/w.awk <<'EOF'
        { s += sqrt($1) * 1.5 / ($1 + 0.25); p = p * 1.0000001 + log($1) } END { printf "%.12f %.6e\n", s, p }
        EOF
        echo 'seq 1 20000 | awk -f /tmp/w.awk' > /tmp/w.sh
        """);
    private const string WorkResult = "421.208834342082 1.782438e+05\n";

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task ProgramsRunOnEveryCpuAtTheSameTime(bool jit)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { Cpus = 2, EnableJit = jit });
        Assert.SkipWhen(KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(m.KernelPath)) is null, "this kernel file carries no SMP kernel");
        await m.StartAsync(Token);
        var options = new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(5) };

        var r = await m.ExecuteAsync("sh", ["-c", "nproc; cat /sys/devices/system/cpu/online"], options, Token);
        Assert.Equal("2\n0-1\n", r.StandardOutput);
        Assert.Equal(2, m.Cpus);
        Assert.Equal(2, m.CpusStarted);

        // Three at once: each computes what one CPU computes, and both CPUs have run user code for it
        r = await m.ExecuteAsync("sh", ["-c", Prepare + "\nsh /tmp/w.sh > /tmp/a & sh /tmp/w.sh > /tmp/b & sh /tmp/w.sh > /tmp/c & wait; cat /tmp/a /tmp/b /tmp/c"], options, Token);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.Equal(WorkResult + WorkResult + WorkResult, r.StandardOutput);
        r = await m.ExecuteAsync("sh", ["-c", "awk '/^cpu[0-9]+ / { if ($2 > 0) busy++ } END { print busy }' /proc/stat"], options, Token);
        Assert.Equal("2\n", r.StandardOutput);

        // Processes that come and go on both CPUs, pipes between them, and tasks that moved from one CPU to the other
        r = await m.ExecuteAsync("sh", ["-c", "i=0; while [ $i -lt 60 ]; do true & i=$((i+1)); done; wait; seq 1 5000 | sort -rn | head -1; grep -c . /proc/kwmove"], options, Token);
        Assert.True(r.ExitCode == 0, r.StandardError);
        Assert.StartsWith("5000\n", r.StandardOutput);

        // Code was made for the guest's code: blocks of the kernel's own CPU, or modules of kwemu's JIT in a kernel that has it
        if (m.GuestCpuCounters is { } cpu) Assert.Equal(jit, cpu["blocks"] > 0);
        else if (jit) Assert.True(m.JitStatistics.Compiled > 0, "no block was compiled");
        Assert.Equal(0, m.JitStatistics.Failed);
    }

    [Fact]
    public async Task OneCpuRunsTheUpKernel()
    {
        await using var m = BootedMachine.CreateOrSkip();
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", "nproc"], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.Equal("1\n", r.StandardOutput);
        Assert.Equal(1, m.Cpus);
        Assert.Equal(1, m.CpusStarted);
    }
}

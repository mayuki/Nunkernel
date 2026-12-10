using Nunkernel.Runtime.Execution;

namespace Nunkernel.Test;

/// <summary>
/// kwemu's JIT tier: hot guest code compiled to Wasm by kwemu, then to CIL by the host. For a kernel that has kwemu
/// in it (upstream's, or one built with eng/build-kernel.sh --kwemu: NUNKERNEL_KERNEL); with the repository's
/// kernel, whose CPU is the kernel's own engine, these are skipped (GuestCpuTests are its tests).
/// </summary>
public class JitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Floating point, integer arithmetic and string processing, long enough for kwemu to compile its hot blocks
    private static readonly string Workload = BootedMachine.Script("""
        seq 1 20000 | awk '{ s += sqrt($1) * 1.5 / ($1 + 0.25); p = p * 1.0000001 + log($1) } END { printf "%.12f %.6e\n", s, p }'
        i=0; t=0; while [ $i -lt 3000 ]; do i=$((i+1)); t=$(( (t * 31 + i) % 1000003 )); done; echo $t
        seq 1 5000 | sed 's/\(.\)\(.\)/\2\1/' | sort | uniq -c | sort -rn | head -3 | md5sum
        """);

    private static async Task<(string Output, Host.JitStatistics Jit)> RunAsync(bool jit, bool guardedMemory = true, bool chaining = true, int compilerThreads = 0,
        bool registerHomes = true, bool simd = true)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with
        {
            EnableJit = jit, GuardedMemory = guardedMemory, EnableJitChaining = chaining, JitCompilerThreads = compilerThreads,
            EnableJitRegisterHomes = registerHomes, EnableJitSimd = simd,
        });
        await m.StartAsync(Token);
        // (the repository's kernel has no kwemu in it: these are for a kernel that has, NUNKERNEL_KERNEL)
        Assert.SkipWhen(m.GuestCpuCounters is not null, "the kernel has no kwemu, and so no JIT of kwemu's: its CPU for guest code is the kernel's own (kernel/cpu)");
        Assert.Equal(guardedMemory && LinearMemory.IsGuardSupported, m.GuardedMemory);
        var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.Equal(0, r.ExitCode);
        return (r.StandardOutput, m.JitStatistics);
    }

    [Fact]
    public async Task CompiledCodeComputesWhatTheInterpreterComputes()
    {
        var interpreted = await RunAsync(jit: false);
        Assert.False(interpreted.Jit.Enabled);
        Assert.Equal(0, interpreted.Jit.Compiled);

        var compiled = await RunAsync(jit: true);
        Assert.True(compiled.Jit.Requested);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.Unoptimized); // every method within the JIT's limits, split or whole
        Assert.True(compiled.Jit.Chained > 0, "no module enters another one itself");
        Assert.True(compiled.Jit.RegistersInMemory > 0, "no module leaves a register in the register file");
        Assert.True(compiled.Jit.Simd > 0, "no module uses SIMD");
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.Equal(interpreted.Output, compiled.Output);
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }

    [Fact]
    public async Task CompiledCodeComputesTheSameWithoutChaining()
    {
        var compiled = await RunAsync(jit: true, chaining: false);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.Chained);
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }

    [Fact]
    public async Task CompiledCodeComputesTheSameWithEveryRegisterInALocal()
    {
        var compiled = await RunAsync(jit: true, registerHomes: false);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.RegistersInMemory);
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }

    [Fact]
    public async Task CompiledCodeComputesTheSameWithoutSimd()
    {
        // kwemu leaves the guest's vector instructions to the interpreter then
        var compiled = await RunAsync(jit: true, simd: false);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.Simd);
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }

    [Fact]
    public async Task CompiledCodeComputesTheSameOnOneCompilerThread()
    {
        var compiled = await RunAsync(jit: true, compilerThreads: 1);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }

    [Fact]
    public async Task CompiledCodeComputesTheSameWithBoundsChecks()
    {
        var compiled = await RunAsync(jit: true, guardedMemory: false);
        Assert.True(compiled.Jit.Compiled > 0, "no block was compiled");
        Assert.Equal(0, compiled.Jit.Failed);
        Assert.Equal(0, compiled.Jit.RegistersInMemory); // their addresses are kept for a guarded memory's accesses only
        Assert.StartsWith("421.208834342082 1.782438e+05\n", compiled.Output);
    }
}

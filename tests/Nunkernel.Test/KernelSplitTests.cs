using System.Reflection;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Test;

/// <summary>
/// The kernel's functions that are too large for CoreCLR's JIT to optimize whole, compiled in several methods
/// (<see cref="LinuxMachineOptions.SplitKernelFunctions"/>).
/// </summary>
public class KernelSplitTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The kernel's own code is what a split changes (process creation and ioctls among the functions split; in a
    // kernel with kwemu, kwemu's decoder too, which interprets with the guest JIT off)
    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m; echo $(( 123456789 * 987 % 1000003 ))";

    [Fact]
    public void EveryMethodOfTheKernelIsWithinTheJitsLimits()
    {
        string? path = LinuxMachine.FindKernel();
        Assert.SkipWhen(path is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        var kernel = WasmModule.Parse(File.ReadAllBytes(path));
        var compiled = WasmCompiler.Compile(kernel, new WasmCompilerOptions
        {
            AssemblyName = $"Nunkernel.Test.Kernel{Guid.NewGuid():N}",
            Collectible = true,
            GuardedMemory = true,
            SplitFunctions = FunctionSplitOptions.OutsideLoops,
        });
        Assert.True(compiled.SplitRegions > 0, "nothing was split");

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var methods = compiled.FunctionClasses.SelectMany(t => t.GetMethods(all)).Where(m => m.GetMethodBody() is not null).ToArray();
        // Past a limit the JIT compiles a method without optimizing it: none is, the region methods included
        var past = methods.Select(m => (m.Name, ILCost.Measure(m).Load)).Where(m => m.Load > 1).Select(m => $"{m.Name} ({m.Load:F2})");
        Assert.Empty(past);
        // Zstandard's block decoder is one of the functions that needed it (as kwemu's decoder is in a kernel that
        // has kwemu); its parts are optimized at their first call
        const string large = "ZSTD_decompressBlock_internal";
        var parts = methods.Where(m => m.Name == large || m.Name.StartsWith(large + "$region", StringComparison.Ordinal)).ToArray();
        Assert.True(parts.Length >= 2, $"{large} was not split");
        Assert.All(parts, m => Assert.True(m.MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveOptimization), m.Name));
    }

    private static async Task<string> RunAsync(bool split)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { SplitKernelFunctions = split, UseKernelAssembly = false, EnableJit = false });
        await m.StartAsync(Token);
        Assert.False(m.Timings!.Precompiled);
        var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.Equal(0, r.ExitCode);
        return r.StandardOutput;
    }

    [Fact]
    public async Task TheKernelComputesTheSameSplitAndWhole()
    {
        string whole = await RunAsync(split: false);
        string split = await RunAsync(split: true);
        Assert.Equal("9004500500\naarch64\n485190\n", split);
        Assert.Equal(whole, split);
    }
}

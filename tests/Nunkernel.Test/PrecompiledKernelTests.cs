using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Nunkernel.Host;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Test;

/// <summary>The kernel precompiled to native code (ReadyToRun) and the kernel compiled to CIL at start-up.</summary>
public class PrecompiledKernelTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Interpreted (no code is made for the guest's code): the kernel's own code takes the larger part of the time
    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m; echo $(( 123456789 * 987 % 1000003 ))";

    /// <summary>The precompiled image, built when it is not cached; skips when crossgen2 cannot be had here.</summary>
    private static async Task<string> PrecompileOrSkipAsync(WasmModule kernel, KernelPrecompilerOptions? options = null)
    {
        try
        {
            return await KernelPrecompiler.PrecompileAsync(kernel, options, Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or PlatformNotSupportedException or FileNotFoundException)
        {
            Assert.Skip($"the kernel cannot be precompiled here: {ex.Message}");
            throw;
        }
    }

    private static string KernelOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        return kernel;
    }

    private static async Task<(string Output, BootTimings Timings)> RunAsync(bool precompile)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { Precompile = precompile, UseKernelAssembly = false, CpuEngine = GuestCpuEngine.Interpreter });
        if (precompile) await PrecompileOrSkipAsync(WasmModule.Parse(File.ReadAllBytes(m.KernelPath)));
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
        Assert.Equal(0, r.ExitCode);
        return (r.StandardOutput, m.Timings!);
    }

    [Fact]
    public async Task PrecompiledKernelComputesWhatTheCompiledKernelComputes()
    {
        var compiled = await RunAsync(precompile: false);
        Assert.False(compiled.Timings.Precompiled);

        var precompiled = await RunAsync(precompile: true);
        Assert.True(precompiled.Timings.Precompiled);
        Assert.Equal("9004500500\naarch64\n485190\n", precompiled.Output);
        Assert.Equal(compiled.Output, precompiled.Output);
    }

    [Fact]
    public async Task ThePrecompiledKernelHasTheRuntimesHelpersInlined()
    {
        string image = await PrecompileOrSkipAsync(WasmModule.Parse(File.ReadAllBytes(KernelOrSkip())));
        var called = ReadyToRunImports.CalledMethods(image);
        string ops = typeof(WasmOps).FullName!;

        // The reader sees the calls into Nunkernel.Runtime: the helper that makes an indirect call's trap is one
        Assert.Contains((ops, nameof(WasmOps.IndirectCallTrap)), called);

        // The small helpers (select, bit counts, rotations, reinterpretations) are part of the kernel's code: a
        // call would go through an import cell and the runtime's stub for the method, every time
        var inlinable = typeof(WasmOps).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveInlining))
            .Select(m => m.Name).ToHashSet();
        Assert.Contains(nameof(WasmOps.SelectI64), inlinable);
        Assert.Empty(called.Where(c => c.Type == ops && inlinable.Contains(c.Method)).Select(c => c.Method).Order());
    }

    [Fact]
    public async Task APrecompiledKernelHasItsFunctionsWhole()
    {
        var kernel = WasmModule.Parse(File.ReadAllBytes(KernelOrSkip()));
        string crossgen2;
        try
        {
            crossgen2 = await KernelPrecompiler.GetCrossgen2Async(cancellationToken: Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or PlatformNotSupportedException or FileNotFoundException)
        {
            Assert.Skip($"the kernel cannot be precompiled here: {ex.Message}");
            throw;
        }
        string dir = Path.Combine(Path.GetTempPath(), $"nunkernel-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // The kernel's assembly as it is saved for the JIT: with the functions that are too large for it split
            string saved = Path.Combine(dir, "unkernel.cil.dll");
            await KernelAssembly.SaveAsync(kernel, saved, cancellationToken: Token);
            Assert.True(KernelAssembly.IsSplit(saved));

            // crossgen2 is not given that one: it optimizes whole functions whatever their size, and a split costs calls
            string image = await KernelPrecompiler.PrecompileAsync(kernel,
                new KernelPrecompilerOptions { CacheDirectory = dir, Crossgen2Path = crossgen2, KernelAssemblyPath = saved }, Token);
            Assert.False(KernelAssembly.IsSplit(image));
            using var pe = new PEReader(File.OpenRead(image));
            var md = pe.GetMetadataReader();
            var names = md.MethodDefinitions.Select(h => md.GetString(md.GetMethodDefinition(h).Name)).ToHashSet();
            Assert.Contains("ZSTD_decompressBlock_internal", names);
            Assert.DoesNotContain(names, n => n.Contains("$region", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ImagesAreCachedPerKernel()
    {
        var kernel = WasmModule.Parse(File.ReadAllBytes(KernelOrSkip()));
        string image = await PrecompileOrSkipAsync(kernel);

        Assert.Equal(image, KernelPrecompiler.GetImagePath(kernel));
        Assert.Equal(image, KernelPrecompiler.FindCached(kernel));
        Assert.Equal(image, await KernelPrecompiler.PrecompileAsync(kernel, cancellationToken: Token)); // cached: no rebuild
        string empty = Path.Combine(Path.GetTempPath(), $"nunkernel-test-{Guid.NewGuid():N}");
        Assert.Null(KernelPrecompiler.FindCached(kernel, new KernelPrecompilerOptions { CacheDirectory = empty }));
        Assert.StartsWith(Path.Combine(empty, "kernels"), KernelPrecompiler.GetImagePath(kernel, new KernelPrecompilerOptions { CacheDirectory = empty }));
        // An image that checks memory accesses is another one than an image for a guarded memory
        if (LinearMemory.IsGuardSupported)
            Assert.NotEqual(image, KernelPrecompiler.GetImagePath(kernel, new KernelPrecompilerOptions { GuardedMemory = false }));
    }

    [Fact]
    public async Task AnImageForAGuardedMemoryIsNotUsedOnACheckedOne()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        string kernel = KernelOrSkip();
        string image = await PrecompileOrSkipAsync(WasmModule.Parse(File.ReadAllBytes(kernel)));
        var log = new List<string>();
        using var host = KernelHost.Load(kernel, new KernelOptions
        {
            MemoryMiB = 128,
            EnableVsock = false,
            GuardedMemory = false,
            Log = m => { lock (log) log.Add(m); },
        });
        var exited = host.StartAsync(image);

        Assert.False(host.GuardedMemory);
        Assert.False(host.Timings!.Precompiled);
        lock (log) Assert.Contains(log, m => m.Contains("needs a guarded memory"));
        host.Stop();
        await exited.WaitAsync(BootedMachine.BootTimeout, Token);
    }

    [Fact]
    public async Task UnusableImageFallsBackToCompiling()
    {
        string kernel = KernelOrSkip();
        string bogus = Path.Combine(Path.GetTempPath(), $"nunkernel-test-{Guid.NewGuid():N}.dll");
        await File.WriteAllTextAsync(bogus, "not an assembly", Token);
        var log = new List<string>();
        var console = new StringBuilder();
        try
        {
            using var host = KernelHost.Load(kernel, new KernelOptions
            {
                MemoryMiB = 128,
                EnableVsock = false,
                Log = m => { lock (log) log.Add(m); },
                ConsoleOutput = data => { lock (console) console.Append(Encoding.UTF8.GetString(data)); },
            });
            var exited = host.StartAsync(bogus);

            Assert.False(host.Timings!.Precompiled);
            lock (log) Assert.Contains(log, m => m.Contains("cannot be used"));
            // and the compiled kernel boots
            var deadline = DateTime.UtcNow + BootedMachine.BootTimeout;
            while (!Booted() && DateTime.UtcNow < deadline && !exited.IsCompleted) await Task.Delay(100, Token);
            Assert.True(Booted(), "the kernel did not boot");
            host.Stop();
            await exited.WaitAsync(BootedMachine.BootTimeout, Token);
        }
        finally
        {
            File.Delete(bogus);
        }

        bool Booted()
        {
            lock (console) return console.ToString().Contains("Run /init as init process");
        }
    }
}

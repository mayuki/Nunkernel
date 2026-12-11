using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Nunkernel.Host;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Test;

/// <summary>The kernel compiled to CIL ahead of time (<see cref="KernelAssembly"/>) and the repository's kernel/.</summary>
public class KernelAssemblyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Workload = "seq 1 3000 | awk '{ s += $1 * $1 } END { print s }'; uname -m";

    private static string KernelOrSkip()
    {
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
        return kernel;
    }

    [Fact]
    public async Task ASavedAssemblyBootsInsteadOfCompiling()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        string dir = CreateDirectory();
        try
        {
            string kernelPath = Path.Combine(dir, "unkernel.wasm");
            File.Copy(KernelOrSkip(), kernelPath);
            var kernel = WasmModule.Parse(File.ReadAllBytes(kernelPath));
            string assembly = KernelAssembly.GetPath(kernelPath);
            Assert.Equal(KernelAssemblyStatus.Missing, KernelAssembly.Check(kernel, assembly));

            await KernelAssembly.SaveAsync(kernel, assembly, cancellationToken: Token);

            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(kernel, assembly));
            Assert.Equal(assembly, KernelAssembly.Find(kernel, kernelPath));
            Assert.Equal(KernelAssemblyStatus.OtherMemory, KernelAssembly.Check(kernel, assembly, guardedMemory: false));
            var other = WasmModule.Parse(new byte[] { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 });
            Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(other, assembly));

            // The JIT compiles this assembly's methods: the kernel's huge functions are split in it
            Assert.True(KernelAssembly.IsSplit(assembly));
            using (var pe = new PEReader(File.OpenRead(assembly)))
            {
                var md = pe.GetMetadataReader();
                // (a function of Linux that is too large as one method)
                Assert.Contains(md.MethodDefinitions, h => md.GetString(md.GetMethodDefinition(h).Name).StartsWith("ZSTD_decompressBlock_internal$region", StringComparison.Ordinal));
            }

            await using var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter });
            await m.StartAsync(Token);
            Assert.True(m.Timings!.Precompiled);
            var r = await m.ExecuteAsync("sh", ["-c", Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal("9004500500\naarch64\n", r.StandardOutput);

            // A kernel with its functions whole is not what the assembly holds: it is compiled
            await using (var whole = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter, SplitKernelFunctions = false }))
            {
                await whole.StartAsync(Token);
                Assert.False(whole.Timings!.Precompiled);
            }

            // Saved again with its functions whole, the assembly serves that too. On a copy of the two files: the
            // process has loaded the first assembly by now, and Windows does not replace the file of one
            string wholeKernelPath = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "whole")).FullName, "unkernel.wasm");
            string wholeAssembly = KernelAssembly.GetPath(wholeKernelPath);
            File.Copy(kernelPath, wholeKernelPath);
            File.Copy(assembly, wholeAssembly);
            await KernelAssembly.SaveAsync(kernel, wholeAssembly, splitFunctions: false, cancellationToken: Token);
            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(kernel, wholeAssembly));
            Assert.False(KernelAssembly.IsSplit(wholeAssembly));
            await using (var whole = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = wholeKernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter, SplitKernelFunctions = false }))
            {
                await whole.StartAsync(Token);
                Assert.True(whole.Timings!.Precompiled);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    private const string DirectoryPrefix = "nunkernel-test-assembly-";

    /// <summary>
    /// A directory for a kernel and the assembly saved next to it. Windows does not delete the file of an assembly
    /// that a process has loaded, and a kernel's load context lasts as long as the process: there a run leaves its
    /// assemblies behind, and a later run removes them.
    /// </summary>
    private static string CreateDirectory()
    {
        // Left an hour ago: not by a run that is still going on
        foreach (string left in Directory.GetDirectories(Path.GetTempPath(), DirectoryPrefix + "*"))
            if (Directory.GetCreationTimeUtc(left) < DateTime.UtcNow.AddHours(-1)) DeleteDirectory(left);
        return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), DirectoryPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    /// <summary>Removes the directory, or on Windows what of it the system lets go.</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task ASavedAssemblyOfTheSmpKernelBootsEveryCpu()
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        string dir = CreateDirectory();
        try
        {
            string kernelPath = Path.Combine(dir, "unkernel.wasm");
            File.Copy(KernelOrSkip(), kernelPath);
            byte[] bundle = File.ReadAllBytes(kernelPath);
            byte[]? patched = KernelPatch.SmpKernelFromBundle(bundle);
            Assert.SkipWhen(patched is null, "this kernel file carries no SMP kernel");
            var smp = WasmModule.Parse(patched);

            // The SMP kernel's assembly has a place of its own next to the kernel file, beside the UP kernel's
            string assembly = KernelAssembly.GetSmpPath(kernelPath);
            Assert.Equal(Path.Combine(dir, "unkernel.smp.cil.dll"), assembly);
            Assert.Equal(Path.Combine(dir, "unkernel.cil.dll"), KernelAssembly.GetPath(kernelPath));
            Assert.Equal(KernelAssemblyStatus.Missing, KernelAssembly.Check(smp, assembly));
            await KernelAssembly.SaveAsync(smp, assembly, cancellationToken: Token);
            Assert.Equal(KernelAssemblyStatus.Current, KernelAssembly.Check(smp, assembly));
            Assert.True(KernelAssembly.IsSplit(assembly));
            // It is that kernel's and no other's
            Assert.Equal(KernelAssemblyStatus.Stale, KernelAssembly.Check(WasmModule.Parse(bundle), assembly));

            // Several CPUs: every CPU's copy of the kernel is a load of the assembly, nothing is compiled
            await using (var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, Cpus = 2, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await m.StartAsync(Token);
                Assert.True(m.Timings!.Precompiled);
                var r = await m.ExecuteAsync("sh", ["-c", "nproc; " + Workload], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(3) }, Token);
                Assert.Equal(0, r.ExitCode);
                Assert.Equal("2\n9004500500\naarch64\n", r.StandardOutput);
                Assert.Equal(2, m.CpusStarted);
            }
            // Both CPUs loaded the one file. No copy of it is made, as one is of a precompiled image for each CPU
            // after the first: this is CIL, which the JIT compiles for every load, and it lies next to the kernel
            Assert.Equal(["unkernel.smp.cil.dll", "unkernel.wasm"], Directory.GetFiles(dir).Select(Path.GetFileName).Order());

            // One CPU runs the UP kernel, which has no assembly here: it is compiled, the SMP kernel's is not its
            await using (var up = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = kernelPath, MemoryMiB = 128, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await up.StartAsync(Token);
                Assert.False(up.Timings!.Precompiled);
                Assert.Equal(1, up.Cpus);
            }

            // And the UP kernel's assembly is not the SMP kernel's: with only that one, several CPUs compile. (In a
            // directory of its own: Windows does not delete the file of an assembly that the process has loaded)
            string upKernelPath = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "up")).FullName, "unkernel.wasm");
            File.Copy(kernelPath, upKernelPath);
            await KernelAssembly.SaveAsync(WasmModule.Parse(bundle), KernelAssembly.GetPath(upKernelPath), cancellationToken: Token);
            await using (var m = LinuxMachine.Create(new LinuxMachineOptions { KernelPath = upKernelPath, MemoryMiB = 128, Cpus = 2, CpuEngine = GuestCpuEngine.Interpreter }))
            {
                await m.StartAsync(Token);
                Assert.False(m.Timings!.Precompiled);
                Assert.Equal(2, m.Cpus);
            }
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void AFileThatIsNotAnAssemblyIsInvalid()
    {
        var kernel = WasmModule.Parse(File.ReadAllBytes(KernelOrSkip()));
        string bogus = Path.Combine(Path.GetTempPath(), $"nunkernel-test-{Guid.NewGuid():N}.cil.dll");
        File.WriteAllText(bogus, "not an assembly");
        try
        {
            Assert.Equal(KernelAssemblyStatus.Invalid, KernelAssembly.Check(kernel, bogus));
        }
        finally
        {
            File.Delete(bogus);
        }
    }

    private static string RepositoryKernelOrSkip()
    {
        string? kernelPath = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && kernelPath is null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "kernel", "unkernel.wasm");
            if (File.Exists(candidate)) kernelPath = candidate;
        }
        Assert.SkipWhen(kernelPath is null, "the repository's kernel/unkernel.wasm was not found");
        return kernelPath;
    }

    /// <summary>
    /// The repository's kernel/unkernel.cil.dll goes stale with any change to Nunkernel.Runtime: then the kernel is
    /// compiled at start-up, as without it, until eng/update-kernel saves it again. Reported as a skip, not a failure.
    /// </summary>
    [Fact]
    public void TheRepositorysKernelAssemblyIsCurrent()
    {
        string kernelPath = RepositoryKernelOrSkip();
        var status = KernelAssembly.Check(WasmModule.Parse(File.ReadAllBytes(kernelPath)), KernelAssembly.GetPath(kernelPath));
        Assert.SkipWhen(status == KernelAssemblyStatus.Stale,
            $"kernel/unkernel.cil.dll is stale (Nunkernel.Runtime changed, compiler source {WasmCompiler.CompilerSourceHash[..12]}): run eng/update-kernel to save it again");
        Assert.Equal(KernelAssemblyStatus.Current, status);
    }

    /// <summary>
    /// The kernel's CPU for guest code (kernel/cpu) is one with the kernel: the repository's saved assemblies hold
    /// its type, built from the sources this checkout has (eng/update-kernel puts it there), and a machine on the
    /// saved assembly runs guest code by that one.
    /// </summary>
    [Fact]
    public async Task TheRepositorysKernelAssembliesHoldTheKernelsCpu()
    {
        string kernelPath = RepositoryKernelOrSkip();
        string beside = Path.Combine(AppContext.BaseDirectory, "Nunkernel.Kernel.Cpu.dll");
        string? sources = KernelAssembly.CpuSources(beside);
        Assert.True(sources is not null, "the kernel's CPU as this checkout builds it is not beside the tests");
        foreach (string assembly in new[] { KernelAssembly.GetPath(kernelPath), KernelAssembly.GetSmpPath(kernelPath) })
        {
            if (!File.Exists(assembly)) continue;
            string? held = KernelAssembly.CpuSources(assembly);
            Assert.True(held is not null, $"{Path.GetFileName(assembly)} does not hold the kernel's CPU: run eng/update-kernel");
            Assert.SkipWhen(held != sources, $"{Path.GetFileName(assembly)} holds the kernel's CPU as of other sources (kernel/cpu changed): run eng/update-kernel to put the two together again");
        }
        var status = KernelAssembly.Check(WasmModule.Parse(File.ReadAllBytes(kernelPath)), KernelAssembly.GetPath(kernelPath));
        Assert.SkipWhen(status != KernelAssemblyStatus.Current, "kernel/unkernel.cil.dll is not current: run eng/update-kernel");

        await using var machine = BootedMachine.CreateOrSkip(o => o);
        await machine.StartAsync(TestContext.Current.CancellationToken);
        var result = await machine.ExecuteAsync("sh", ["-c", "echo $((6 * 7))"], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(2) }, TestContext.Current.CancellationToken);
        Assert.Equal("42", result.StandardOutput.Trim());
        Assert.True(machine.GuestCpuIsOfTheKernelsAssembly, $"guest code ran by {machine.GuestCodeRunner}, which is not the CPU in the kernel's assembly");
    }

    /// <summary>The same for kernel/unkernel.smp.cil.dll, the assembly of the SMP kernel that the kernel file carries.</summary>
    [Fact]
    public void TheRepositorysSmpKernelAssemblyIsCurrent()
    {
        string kernelPath = RepositoryKernelOrSkip();
        byte[]? smp = KernelPatch.SmpKernelFromBundle(File.ReadAllBytes(kernelPath));
        Assert.SkipWhen(smp is null, "the repository's kernel carries no SMP kernel");
        var status = KernelAssembly.Check(WasmModule.Parse(smp), KernelAssembly.GetSmpPath(kernelPath));
        Assert.SkipWhen(status == KernelAssemblyStatus.Missing, "kernel/unkernel.smp.cil.dll has not been saved: run eng/update-kernel");
        Assert.SkipWhen(status == KernelAssemblyStatus.Stale,
            $"kernel/unkernel.smp.cil.dll is stale (Nunkernel.Runtime changed, compiler source {WasmCompiler.CompilerSourceHash[..12]}): run eng/update-kernel to save it again");
        Assert.Equal(KernelAssemblyStatus.Current, status);
    }
}

using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel;

/// <summary>Whether a kernel assembly can stand in for compiling the kernel (<see cref="KernelAssembly.Check"/>).</summary>
public enum KernelAssemblyStatus
{
    /// <summary>It was saved from this kernel by this compiler, for the memory asked for.</summary>
    Current,
    /// <summary>There is no such file.</summary>
    Missing,
    /// <summary>The file is not an assembly saved by <see cref="WasmCompiler.Save"/>.</summary>
    Invalid,
    /// <summary>It was saved from another kernel, or by a compiler of another source: it needs to be saved again.</summary>
    Stale,
    /// <summary>It was saved for the other kind of memory (guarded or checked).</summary>
    OtherMemory,
}

/// <summary>
/// The kernel compiled to CIL and saved as an assembly, which spares the compilation at start-up (about two seconds).
/// The repository carries one next to its kernel (<c>kernel/unkernel.wasm</c> and <c>kernel/unkernel.cil.dll</c>,
/// rebuilt by <c>eng/update-kernel</c>); <see cref="LinuxMachine"/> runs it when it is current and compiles the kernel
/// otherwise. The SMP kernel that a kernel file carries as a patch (<see cref="LinuxMachineOptions.Cpus"/>) is
/// another module and has an assembly of its own beside it (<c>kernel/unkernel.smp.cil.dll</c>): every CPU runs a
/// copy of the kernel, so without it the kernel is compiled once per CPU at each start.
/// </summary>
/// <remarks>
/// <para>
/// The assembly is identified by <see cref="WasmCompiler.GetCompilationId"/>: the kernel and the source of
/// Nunkernel.Runtime, the compiler and the helpers the generated code calls. Any change to that source makes the
/// assembly stale until it is saved again; until then the kernel is compiled at start-up as without it.
/// </para>
/// <para>
/// It is the CIL only, portable across operating systems, architectures and runtime versions; the native code of
/// <see cref="KernelPrecompiler"/> is built from it on the machine that runs it. It is compiled for a guarded memory
/// (the default, <see cref="LinuxMachineOptions.GuardedMemory"/>); with checked memory the kernel is compiled.
/// </para>
/// <para>
/// The assembly is a translation of the kernel (Linux, the base initramfs): it is under the kernel's license,
/// GPL-2.0. See THIRD-PARTY.md.
/// </para>
/// </remarks>
public static class KernelAssembly
{
    /// <summary>The name of saved kernel assemblies.</summary>
    public const string AssemblyName = "Nunkernel.Kernel";

    /// <summary>Where the assembly of a kernel file is kept: next to it, <c>unkernel.wasm</c> → <c>unkernel.cil.dll</c>.</summary>
    public static string GetPath(string kernelPath) => Path.ChangeExtension(kernelPath, ".cil.dll");

    /// <summary>
    /// Where the assembly of the SMP kernel that a kernel file carries is kept: next to the file too,
    /// <c>unkernel.wasm</c> → <c>unkernel.smp.cil.dll</c>. (A kernel file that is an SMP kernel itself has its
    /// assembly at <see cref="GetPath"/>.)
    /// </summary>
    public static string GetSmpPath(string kernelPath) => Path.ChangeExtension(kernelPath, ".smp.cil.dll");

    /// <summary>Whether the assembly at <paramref name="assemblyPath"/> was saved from <paramref name="kernel"/> by this compiler for the memory asked for.</summary>
    /// <param name="guardedMemory">For a guarded memory; false for checked memory. A process that cannot have a guarded memory has checked memory whatever is asked.</param>
    public static KernelAssemblyStatus Check(WasmModule kernel, string assemblyPath, bool guardedMemory = true)
    {
        if (!File.Exists(assemblyPath)) return KernelAssemblyStatus.Missing;
        var info = WasmCompiler.ReadSavedAssemblyInfo(assemblyPath);
        if (info is null) return KernelAssemblyStatus.Invalid;
        if (info.CompilationId != WasmCompiler.GetCompilationId(kernel)) return KernelAssemblyStatus.Stale;
        return info.GuardedMemory == Guarded(guardedMemory) ? KernelAssemblyStatus.Current : KernelAssemblyStatus.OtherMemory;
    }

    /// <summary>
    /// Whether the saved assembly at <paramref name="assemblyPath"/> holds the kernel with its huge functions split
    /// (<see cref="SaveAsync"/>): what the JIT needs, and not what crossgen2 compiles best.
    /// </summary>
    public static bool IsSplit(string assemblyPath) => WasmCompiler.ReadSavedAssemblyInfo(assemblyPath)?.SplitFunctions ?? false;

    /// <summary>
    /// The kernel's CPU for guest code in a saved assembly, where the two are one file (eng/update-kernel puts the
    /// CPU's assembly, kernel/cpu, into the kernel's): the hash of the sources it was built from (the constant
    /// <c>Nunkernel.GuestCpu.KernelCpu.SourceHash</c>), read without loading the file. Null: the assembly holds none.
    /// </summary>
    public static string? CpuSources(string assemblyPath)
    {
        try
        {
            using var file = File.OpenRead(assemblyPath);
            using var pe = new System.Reflection.PortableExecutable.PEReader(file);
            if (!pe.HasMetadata) return null;
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            foreach (var handle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(handle);
                if (!md.StringComparer.Equals(type.Name, "KernelCpu") || !md.StringComparer.Equals(type.Namespace, "Nunkernel.GuestCpu")) continue;
                foreach (var fieldHandle in type.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if (!md.StringComparer.Equals(field.Name, "SourceHash") || field.GetDefaultValue().IsNil) continue;
                    var blob = md.GetBlobReader(md.GetConstant(field.GetDefaultValue()).Value);
                    return blob.ReadUTF16(blob.Length);
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The assembly next to <paramref name="kernelPath"/> (<see cref="GetPath"/>) when it is current, else null.</summary>
    public static string? Find(WasmModule kernel, string kernelPath, bool guardedMemory = true)
    {
        string path = GetPath(kernelPath);
        return Check(kernel, path, guardedMemory) == KernelAssemblyStatus.Current ? path : null;
    }

    /// <summary>
    /// Compiles <paramref name="kernel"/> to CIL and saves it at <paramref name="assemblyPath"/> (replacing the file
    /// only once it is complete).
    /// </summary>
    /// <param name="guardedMemory">For a guarded memory (the default), else with every memory access checked.</param>
    /// <param name="splitFunctions">
    /// The kernel's functions that are too large for CoreCLR's JIT to optimize are compiled in several methods, as in
    /// a kernel compiled at start-up (<see cref="KernelOptions.SplitKernelFunctions"/>): the JIT compiles this
    /// assembly's methods. False keeps every function whole, which is what <see cref="KernelPrecompiler"/> hands to
    /// crossgen2: that has no such limits, and whole functions are faster then.
    /// </param>
    /// <param name="cpuInAssembly">
    /// The kernel's code calls its CPU for guest code (the imports of "kw_emu") as methods of the kernel side's type
    /// with nothing in between. The saved assembly then is of use only once that type's assembly has been put into
    /// it (eng/update-kernel does both); until then it does not load, and the kernel is compiled instead.
    /// </param>
    public static async Task SaveAsync(WasmModule kernel, string assemblyPath, bool guardedMemory = true, bool splitFunctions = true,
        CancellationToken cancellationToken = default, bool cpuInAssembly = false)
    {
        var staticImports = cpuInAssembly
            ? Host.KernelHost.GuestCpuStaticImports ?? throw new InvalidOperationException("the kernel's CPU for guest code is not beside the application: there is nothing for the kernel's code to call")
            : null;
        string full = Path.GetFullPath(assemblyPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            await Task.Run(() =>
            {
                using var file = File.Create(temp);
                WasmCompiler.Save(kernel, file, new WasmCompilerOptions
                {
                    AssemblyName = AssemblyName,
                    GuardedMemory = guardedMemory,
                    SplitFunctions = splitFunctions ? FunctionSplitOptions.OutsideLoops : null,
                    StaticImports = staticImports,
                });
            }, cancellationToken).ConfigureAwait(false);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>An assembly for a guarded memory is of no use where the process cannot have one.</summary>
    internal static bool Guarded(bool guardedMemory) => guardedMemory && LinearMemory.IsGuardSupported;
}

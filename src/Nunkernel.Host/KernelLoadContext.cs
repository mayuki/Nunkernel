using System.Reflection;
using System.Runtime.Loader;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Host;

/// <summary>
/// The load context of a kernel assembly saved by <see cref="WasmCompiler.Save"/>. The generated code keeps its state in
/// static fields, so every instance needs its own copy of the assembly: one context per instance.
/// </summary>
/// <remarks>
/// The context is not collectible: the runtime ignores ReadyToRun code in collectible contexts and would JIT-compile
/// the whole kernel instead (with the huge functions unoptimized).
/// </remarks>
internal sealed class KernelLoadContext : AssemblyLoadContext
{
    private static readonly Assembly s_runtime = typeof(WasmCompiler).Assembly;
    private static int s_count;

    private KernelLoadContext() : base($"Nunkernel kernel {Interlocked.Increment(ref s_count)}", isCollectible: false)
    {
    }

    /// <exception cref="InvalidDataException">The assembly was not compiled from this kernel by this build of Nunkernel.</exception>
    public static CompiledModule Load(WasmModule module, string path)
        => WasmCompiler.Load(module, new KernelLoadContext().LoadFromAssemblyPath(Path.GetFullPath(path)));

    // The generated code calls Nunkernel.Runtime's helpers: bind it to the copy the host uses, whatever context that is in
    protected override Assembly? Load(AssemblyName assemblyName)
        => AssemblyName.ReferenceMatchesDefinition(assemblyName, s_runtime.GetName()) ? s_runtime : null;
}

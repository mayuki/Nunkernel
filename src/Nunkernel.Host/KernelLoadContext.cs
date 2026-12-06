using System.Reflection;
using System.Reflection.PortableExecutable;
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
/// <para>
/// It does the same to every load of an image but the first, whatever the context: an image's precompiled code
/// belongs to one module (the runtime's AcquireImage: "module already loaded in another assembly load context"), and
/// loads of one path share the image. So each load after the first is of a copy of the file, kept next to it.
/// </para>
/// <para>
/// That is for images with precompiled code. An assembly that is CIL only (the saved kernel assembly, as the
/// repository's <c>kernel/</c> has it) has none to lose: the JIT compiles every load of it, and every load is of the
/// file itself, so nothing is written next to it.
/// </para>
/// </remarks>
internal sealed class KernelLoadContext : AssemblyLoadContext
{
    private static readonly Assembly s_runtime = typeof(WasmCompiler).Assembly;
    private static readonly Dictionary<string, int> s_loads = new(StringComparer.OrdinalIgnoreCase);
    private static int s_count;

    private KernelLoadContext() : base($"Nunkernel kernel {Interlocked.Increment(ref s_count)}", isCollectible: false)
    {
    }

    /// <exception cref="InvalidDataException">The assembly was not compiled from this kernel by this build of Nunkernel.</exception>
    public static CompiledModule Load(WasmModule module, string path)
    {
        path = Path.GetFullPath(path);
        int load;
        lock (s_loads) s_loads[path] = load = s_loads.GetValueOrDefault(path) + 1;
        // Contexts are never unloaded, so a process that starts machine after machine keeps loading: past what one
        // machine's CPUs need, a load is of the image itself again (compiled by the JIT, as all were) and the cache
        // stays a few copies large
        string file = load == 1 || load > KernelHost.MaxCpus || !HasPrecompiledCode(path) ? path : CopyOf(path, load);
        return WasmCompiler.Load(module, new KernelLoadContext().LoadFromAssemblyPath(file));
    }

    /// <summary>Whether the assembly file is a ReadyToRun image: its CLI header then names a native header.</summary>
    private static bool HasPrecompiledCode(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            return pe.PEHeaders.CorHeader is { ManagedNativeHeaderDirectory.Size: > 0 };
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false; // the load itself says what is wrong with the file
        }
    }

    /// <summary>
    /// The file's copy for its <paramref name="load"/>th load in this process (kernel.2.dll for kernel.dll), made when
    /// there is none of the file as it is now. A copy, not a hard link: a link is the same file, which the system's
    /// loader may take for the image it already has (not tried).
    /// </summary>
    private static string CopyOf(string path, int load)
    {
        string copy = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}.{load}{Path.GetExtension(path)}");
        var source = new FileInfo(path);
        try
        {
            var existing = new FileInfo(copy);
            if (existing.Exists && existing.Length == source.Length && existing.LastWriteTimeUtc == source.LastWriteTimeUtc) return copy;
            string temp = $"{copy}.{Guid.NewGuid():N}.tmp";
            File.Copy(path, temp);
            File.SetLastWriteTimeUtc(temp, source.LastWriteTimeUtc);
            try
            {
                File.Move(temp, copy, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No copy (a directory that cannot be written, or a stale copy another process runs): the image itself,
            // whose code the runtime compiles again for this load
            return path;
        }
    }

    // The generated code calls Nunkernel.Runtime's helpers: bind it to the copy the host uses, whatever context that is in
    protected override Assembly? Load(AssemblyName assemblyName)
        => AssemblyName.ReferenceMatchesDefinition(assemblyName, s_runtime.GetName()) ? s_runtime : null;
}

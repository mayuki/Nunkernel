using System.Reflection;
using System.Runtime.Loader;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// A part of a kernel that is not in the kernel's module and not the host's either: the kernel's side brings it,
/// and it answers one of the kernel's import modules. The host knows nothing of what such a part does, and no
/// name of one: it finds a part by what the kernel's files say, shows what it reports, and, where the kernel's
/// code does not call the part itself, binds the kernel's imports to it and gives it each instance's memory. (The
/// repository's kernel has one, its CPU for guest code: kernel/cpu, docs/guest-cpu-engine.md.)
/// </summary>
/// <remarks>
/// <para>
/// Where a part is found. A kernel's saved assembly may hold it, and then says so itself: its imports of the
/// module are calls of a type's static methods (<see cref="CompiledModule.StaticImports"/>), and that type is
/// the part's. Else an assembly beside the application may bring it (<see cref="BesidePattern"/>), which names
/// the module and the type in its metadata (<see cref="ProviderMetadata"/>: "module=Namespace.Type").
/// </para>
/// <para>
/// What is asked of a part's type, by name, with types of the runtime's own alone: the static properties
/// <c>bool IsSupported</c> and <c>string Unsupported</c>, the constant <c>string SourceHash</c>, and
/// <c>static object Open(IReadOnlyDictionary&lt;string, string&gt; options, object? shared)</c>, called for each
/// instance of the kernel before it is instantiated. What that returns has <c>void Attach(nint memory, ulong
/// size)</c> (called for a part that is not in the kernel's assembly: one in it uses the memory of the kernel it is in), <c>IReadOnlyDictionary&lt;string, Delegate&gt; Imports</c>, <c>object? Shared</c> (for the machine's
/// further instances), <c>string Description</c>, <c>string[] Notes</c>, <c>IReadOnlyDictionary&lt;string, long&gt;
/// Counters</c>, <c>string[] Report()</c>, and is disposed with the machine.
/// </para>
/// </remarks>
internal sealed class KernelPart : IDisposable
{
    /// <summary>The assemblies beside the application that may bring parts of a kernel's side.</summary>
    public const string BesidePattern = "Nunkernel.Kernel.*.dll";

    /// <summary>The key of the assembly metadata by which such an assembly names its part: the import module, "=", the type.</summary>
    public const string ProviderMetadata = "Nunkernel.ImportProvider";

    private static readonly Lazy<IReadOnlyDictionary<string, Type>> s_beside = new(FindBeside);

    private static IReadOnlyDictionary<string, Type> FindBeside()
    {
        var found = new Dictionary<string, Type>(StringComparer.Ordinal);
        void Look(Assembly assembly)
        {
            foreach (var metadata in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (metadata.Key != ProviderMetadata || metadata.Value is not { } value) continue;
                int eq = value.IndexOf('=');
                if (eq > 0 && assembly.GetType(value[(eq + 1)..]) is { } type) found.TryAdd(value[..eq], type);
            }
        }
        // Already in the process (a program that brought it), or beside the application
        foreach (Assembly loaded in AssemblyLoadContext.Default.Assemblies)
            if (!loaded.IsDynamic) Look(loaded);
        foreach (string path in Directory.EnumerateFiles(AppContext.BaseDirectory, BesidePattern))
        {
            try
            {
                Look(AssemblyLoadContext.Default.LoadFromAssemblyPath(path));
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException)
            {
            }
        }
        return found;
    }

    /// <summary>The parts that assemblies beside the application bring, by the import module each answers.</summary>
    public static IReadOnlyDictionary<string, Type> Beside => s_beside.Value;

    private static T Static<T>(Type type, string property) => (T)type.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether this process can have a part.</summary>
    public static bool IsSupported(Type provider) => Static<bool>(provider, "IsSupported");

    /// <summary>Why not, for the log.</summary>
    public static string Unsupported(Type provider) => Static<string>(provider, "Unsupported");

    private static string? SourcesOf(Type provider) => provider.GetField("SourceHash", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;

    /// <summary>
    /// Whether a part that a kernel's assembly holds is of other sources than the one an assembly beside the
    /// application brings for the same module, which then is newer than the kernel's assembly was saved (somebody
    /// is at work on that part).
    /// </summary>
    public static bool IsOlder(string module, Type inKernel)
        => Beside.TryGetValue(module, out Type? beside) && SourcesOf(beside) != SourcesOf(inKernel);

    private readonly object _part;
    private readonly Action<nint, ulong> _attach;
    private readonly Func<IReadOnlyDictionary<string, long>> _counters;
    private readonly Func<string[]> _report;

    /// <param name="module">The import module it answers.</param>
    /// <param name="provider">Its type: of the kernel's own assembly, or of one beside the application.</param>
    /// <param name="options">What the machine was asked for, by names that a part knows or leaves alone.</param>
    /// <param name="shared">For an instance after a machine's first: the first's <see cref="Shared"/>.</param>
    /// <param name="inKernel">The type is of the kernel's own assembly, whose code calls it.</param>
    public KernelPart(string module, Type provider, IReadOnlyDictionary<string, string> options, object? shared, bool inKernel)
    {
        Module = module;
        InTheKernelsAssembly = inKernel;
        try
        {
            _part = provider.GetMethod("Open", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [options, shared])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException inner)
        {
            throw new ArgumentException(inner.Message, nameof(options), inner);
        }
        Type type = _part.GetType();
        _attach = type.GetMethod("Attach")!.CreateDelegate<Action<nint, ulong>>(_part);
        _counters = type.GetProperty("Counters")!.GetMethod!.CreateDelegate<Func<IReadOnlyDictionary<string, long>>>(_part);
        _report = type.GetMethod("Report")!.CreateDelegate<Func<string[]>>(_part);
        Notes = (string[])type.GetProperty("Notes")!.GetValue(_part)!;
        Description = (string)type.GetProperty("Description")!.GetValue(_part)! + (inKernel ? ", in the kernel's own assembly" : "");
    }

    /// <summary>The import module it answers.</summary>
    public string Module { get; }

    /// <summary>Whether it is the one in the kernel's own assembly, and not of an assembly beside the application.</summary>
    public bool InTheKernelsAssembly { get; }

    /// <summary>It in a few words, for the log.</summary>
    public string Description { get; }

    /// <summary>What the log should say of it when it starts.</summary>
    public string[] Notes { get; }

    /// <summary>What the machine's further instances are opened with; null: a machine of one.</summary>
    public object? Shared => _part.GetType().GetProperty("Shared")!.GetValue(_part);

    /// <summary>What it counts, by its own names.</summary>
    public IReadOnlyDictionary<string, long> Counters => _counters();

    /// <summary>What it did, as lines for the log.</summary>
    public string[] Report() => _report();

    /// <summary>Binds the kernel's imports of the module to the part's functions (a kernel whose code calls the part itself asks for none).</summary>
    public void AddImports(WasmImports imports)
    {
        var functions = (IReadOnlyDictionary<string, Delegate>)_part.GetType().GetProperty("Imports")!.GetValue(_part)!;
        foreach (var (name, function) in functions) imports.AddFunction(Module, name, function);
    }

    /// <summary>
    /// The instantiated kernel: its memory, for a part of an assembly beside the application. A part in the
    /// kernel's own assembly has the kernel's state there, and is told nothing.
    /// </summary>
    public unsafe void Attach(WasmInstance instance)
    {
        if (!InTheKernelsAssembly) _attach((nint)instance.Memory.Pointer, instance.Memory.Size);
    }

    public void Dispose() => ((IDisposable)_part).Dispose();
}

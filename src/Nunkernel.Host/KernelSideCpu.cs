using System.Reflection;
using System.Runtime.Loader;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// The kernel's CPU for guest code, which the kernel's side brings: the engine that runs the guest's AArch64 code
/// (docs/guest-cpu-engine.md). It is a part of the kernel, under the kernel's license, in an assembly of the
/// kernel's side (<see cref="AssemblyFile"/>, laid beside the application until it is one with the kernel's own
/// assembly), and the host has no reference to it and knows nothing of what it does. The host only hosts it: it
/// finds the kernel side's type by name, gives it each instance's memory, binds the kernel's imports of
/// <see cref="ImportModule"/> to the functions it gives for them, and shows what it reports of itself.
/// </summary>
/// <remarks>
/// What is asked of the kernel's side is the public members named here, of types of the runtime's own (see the
/// type itself, <c>Nunkernel.GuestCpu.KernelCpu</c> in kernel/cpu): looked up once, and called through delegates.
/// </remarks>
internal sealed class KernelSideCpu : IDisposable
{
    /// <summary>The kernel side's assembly for its CPU, and its type there.</summary>
    public const string AssemblyFile = "Nunkernel.Kernel.Cpu.dll", TypeName = "Nunkernel.GuestCpu.KernelCpu";

    /// <summary>
    /// The kernel side's type whose static methods are the imports of <see cref="ImportModule"/>, for a kernel's
    /// code to call with nothing in between where the two are one assembly (WasmCompilerOptions.StaticImports).
    /// </summary>
    public const string ImportsTypeName = "Nunkernel.GuestCpu.KwEmu";

    /// <summary>That type of the assembly beside the application, to save a kernel's assembly with: the two are put together afterwards (eng/update-kernel).</summary>
    public static Type? ImportsType => s_type.Value?.Assembly.GetType(ImportsTypeName);

    /// <summary>
    /// Whether a kernel whose code calls the CPU in its own assembly holds another CPU than the assembly beside
    /// the application, which then is newer than the kernel's assembly was saved (somebody is at work on kernel/cpu).
    /// </summary>
    public static bool IsOlder(Type importsInKernel)
        => s_type.Value is { } beside && importsInKernel.Assembly.GetType(TypeName) is { } held && SourcesOf(beside) != SourcesOf(held);

    private static readonly Lazy<Type?> s_type = new(Find);

    private static Type? Find()
    {
        // Already in the process (a kernel assembly that has it, a program that brought it), or beside the application
        foreach (Assembly loaded in AssemblyLoadContext.Default.Assemblies)
            if (!loaded.IsDynamic && loaded.GetType(TypeName) is { } there) return there;
        string path = Path.Combine(AppContext.BaseDirectory, AssemblyFile);
        if (!File.Exists(path)) return null;
        try
        {
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(path).GetType(TypeName);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            return null;
        }
    }

    private static T Static<T>(Type type, string property) => (T)type.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether the kernel's side has brought a CPU of its own in an assembly beside the kernel's (or the process has it already).</summary>
    public static bool IsThere => s_type.Value is not null;

    /// <summary>Whether this process can have it.</summary>
    public static bool IsSupported => IsThere && Static<bool>(s_type.Value!, "IsSupported");

    /// <summary>Why not, for the log.</summary>
    public static string Unsupported => IsThere ? Static<string>(s_type.Value!, "Unsupported") : $"the kernel's side has brought no CPU of its own (it is not in the kernel's assembly, and {AssemblyFile} is not beside the application)";

    /// <summary>The hash of the sources a kernel side's type was built from (its constant SourceHash), or null.</summary>
    private static string? SourcesOf(Type type) => type.GetField("SourceHash", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;

    /// <summary>
    /// The kernel side's type in a kernel's own assembly, where the two are one (eng/update-kernel puts the CPU's
    /// assembly into the kernel's saved one), and this process can have it; else null. Where the assembly beside
    /// the application is of other sources, that one is newer than the kernel's assembly was saved (somebody is
    /// at work on kernel/cpu) and runs instead: the note says so.
    /// </summary>
    public static Type? In(Assembly kernel, out string? note)
    {
        note = null;
        if (kernel.IsDynamic || kernel.GetType(TypeName) is not { } type) return null;
        if (!Static<bool>(type, "IsSupported")) return null;
        if (s_type.Value is { } beside && SourcesOf(beside) != SourcesOf(type))
        {
            note = $"the kernel's assembly holds its CPU as of other sources than {AssemblyFile} beside the application, which runs instead (eng/update-kernel puts the two together again)";
            return null;
        }
        return type;
    }

    /// <summary>
    /// The module of the imports by which the kernel calls its CPU, which is not in the kernel's file
    /// (kernel/cpu/kw_emu.c): each is bound to the function of its name in <see cref="Seat.Imports"/>.
    /// </summary>
    public const string ImportModule = "kw_emu";

    /// <summary>Whether a kernel's CPU for guest code is outside its module: it imports the functions of <see cref="ImportModule"/>.</summary>
    public static bool IsOutside(Nunkernel.Runtime.Wasm.WasmModule kernel) => kernel.Imports.Any(i => i.Module == ImportModule);

    private readonly object _cpu;
    private readonly Func<object> _newSeat;
    private readonly Func<IReadOnlyDictionary<string, long>> _counters;
    private readonly Func<string[]> _report;

    /// <param name="severalCpus">The kernel may start more CPUs than one.</param>
    /// <param name="engine">What it makes of the guest's code, by the kernel side's names ("interpreter", "il", "jit"); null: the best it can here.</param>
    /// <param name="home">The kernel side's type in the kernel's own assembly (<see cref="In"/>); null: the one of the assembly beside the application.</param>
    /// <param name="shared">For one more CPU of a machine: what the machine's first CPU shares (<see cref="Shared"/>).</param>
    public KernelSideCpu(bool severalCpus, string? engine = null, Type? home = null, object? shared = null)
    {
        Type type = home ?? s_type.Value!;
        OfTheKernelsAssembly = home is not null;
        try
        {
            _cpu = Activator.CreateInstance(type, [(object)severalCpus, engine, shared])!; // (its constructor's arguments, not Activator's own flag)
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException inner)
        {
            throw new ArgumentException(inner.Message, nameof(engine), inner);
        }
        _newSeat = type.GetMethod("NewSeat")!.CreateDelegate<Func<object>>(_cpu);
        _counters = type.GetProperty("Counters")!.GetMethod!.CreateDelegate<Func<IReadOnlyDictionary<string, long>>>(_cpu);
        _report = type.GetMethod("Report")!.CreateDelegate<Func<string[]>>(_cpu);
        Notes = (string[])type.GetProperty("Notes")!.GetValue(_cpu)!;
        Description = (string)type.GetProperty("Description")!.GetValue(_cpu)! + (home is not null ? ", in the kernel's own assembly" : "");
        Engine = (string)type.GetProperty("Engine")!.GetValue(_cpu)!;
    }

    /// <summary>
    /// What the CPUs of one machine share, for the CPUs after the first to be made with (each CPU's kernel is a
    /// load of the kernel's assembly, and its CPU for guest code is the one in that load); null: one CPU.
    /// </summary>
    public object? Shared => _cpu.GetType().GetProperty("Shared")!.GetValue(_cpu);

    /// <summary>Whether it is the one in the kernel's own assembly, and not of an assembly beside it.</summary>
    public bool OfTheKernelsAssembly { get; }

    /// <summary>It in a few words, for the log.</summary>
    public string Description { get; }

    /// <summary>Which engine it is, by the kernel side's name: "interpreter", "il" or "jit".</summary>
    public string Engine { get; }

    /// <summary>What the log should say of it when it starts.</summary>
    public string[] Notes { get; }

    /// <summary>What it counts, by its own names.</summary>
    public IReadOnlyDictionary<string, long> Counters => _counters();

    /// <summary>What it did, as lines for the log.</summary>
    public string[] Report() => _report();

    /// <summary>A place for one instance of the kernel (one CPU of an SMP kernel), made before the instance, for its imports.</summary>
    public Seat NewSeat() => new(_newSeat());

    public void Dispose() => ((IDisposable)_cpu).Dispose();

    /// <summary>One instance of the kernel at the kernel side's CPU.</summary>
    public sealed class Seat
    {
        private readonly object _seat;
        private readonly Action<nint, ulong> _attach;

        internal Seat(object seat)
        {
            _seat = seat;
            _attach = seat.GetType().GetMethod("Attach")!.CreateDelegate<Action<nint, ulong>>(seat);
        }

        /// <summary>The functions for the imports of <see cref="ImportModule"/>, by the imports' names.</summary>
        public IReadOnlyDictionary<string, Delegate> Imports
            => (IReadOnlyDictionary<string, Delegate>)_seat.GetType().GetProperty("Imports")!.GetValue(_seat)!;

        /// <summary>Binds the imports of <see cref="ImportModule"/> to the kernel side's functions.</summary>
        public void AddImports(WasmImports imports)
        {
            foreach (var (name, function) in Imports) imports.AddFunction(ImportModule, name, function);
        }

        /// <summary>The instantiated kernel: its memory.</summary>
        public unsafe void Attach(WasmInstance instance) => _attach((nint)instance.Memory.Pointer, instance.Memory.Size);
    }
}

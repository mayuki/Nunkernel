using System.Reflection;
using System.Runtime.Loader;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// The kernel's own CPU for guest code, which the kernel's side brings: the engine that stands where kwemu stands in
/// the kernel (docs/guest-cpu-engine.md). It is a part of the kernel, under the kernel's license, in an assembly of
/// the kernel's side (<see cref="AssemblyFile"/>, laid beside the application until it is one with the kernel's own
/// assembly), and the host has no reference to it and knows nothing of what it does. The host only hosts it: it
/// finds the kernel side's type by name, hands it the kernel's module before that is compiled, each instance's
/// memory, and the one import that its functions call, and it shows what it reports of itself.
/// </summary>
/// <remarks>
/// What is asked of the kernel's side is the public members named here, of types of the runtime's own (see the
/// type itself, <c>Nunkernel.GuestCpu.KernelCpu</c> in kernel/cpu): looked up once, and called through delegates.
/// </remarks>
internal sealed class KernelSideCpu : IDisposable
{
    /// <summary>The kernel side's assembly for its CPU, and its type there.</summary>
    public const string AssemblyFile = "Nunkernel.Kernel.Cpu.dll", TypeName = "Nunkernel.GuestCpu.KernelCpu";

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

    private static T Static<T>(string property) => (T)s_type.Value!.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>Whether the kernel's side has brought a CPU of its own at all.</summary>
    public static bool IsThere => s_type.Value is not null;

    /// <summary>Whether this process can have it.</summary>
    public static bool IsSupported => IsThere && Static<bool>("IsSupported");

    /// <summary>Why not, for the log.</summary>
    public static string Unsupported => IsThere ? Static<string>("Unsupported") : $"the kernel's side has brought no CPU of its own ({AssemblyFile} is not beside the application)";

    /// <summary>It in a few words, for the log.</summary>
    public static string Description => Static<string>("Description");

    /// <summary>
    /// The module of the imports by which a kernel calls its CPU where the CPU is not in the kernel's file (the
    /// repository's kernel, which is built without kwemu: kernel/cpu/kw_emu.c): each is bound to the function of
    /// its name in <see cref="Seat.Imports"/>. Such a kernel has no other CPU for guest code than its side's.
    /// </summary>
    public const string ImportModule = "kw_emu";

    /// <summary>Whether a kernel's CPU for guest code is outside its module: it imports the functions of <see cref="ImportModule"/>.</summary>
    public static bool IsOutside(Nunkernel.Runtime.Wasm.WasmModule kernel) => kernel.Imports.Any(i => i.Module == ImportModule);

    /// <summary>The import of the kernel that a prepared kernel's functions call: bound to <see cref="Seat.Hook"/>.</summary>
    public static string Import => (string)s_type.Value!.GetField("Import")!.GetRawConstantValue()!;

    /// <summary>
    /// The kernel's module as its side wants it compiled, with its CPU's functions coming to the kernel's side; null,
    /// and why, where the module is not one it knows.
    /// </summary>
    public static byte[]? Prepare(byte[] kernel, out string? reason)
    {
        object?[] arguments = [kernel, null];
        var prepared = (byte[]?)s_type.Value!.GetMethod("Prepare", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, arguments);
        reason = (string?)arguments[1];
        return prepared;
    }

    /// <summary>Whether a module is one that <see cref="Prepare"/> made, by its exports.</summary>
    public static bool IsPrepared(IEnumerable<string> exports)
        => (bool)s_type.Value!.GetMethod("IsPrepared", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [exports])!;

    private readonly object _cpu;
    private readonly Func<object> _newSeat;
    private readonly Func<IReadOnlyDictionary<string, long>> _counters;
    private readonly Func<string[]> _report;

    /// <param name="severalCpus">The kernel may start more CPUs than one.</param>
    /// <param name="interpret">It makes no code for the guest's code and interprets all of it.</param>
    public KernelSideCpu(bool severalCpus, bool interpret = false)
    {
        Type type = s_type.Value!;
        _cpu = Activator.CreateInstance(type, [(object)severalCpus, (object)interpret])!; // (its constructor's arguments, not Activator's own flag)
        _newSeat = type.GetMethod("NewSeat")!.CreateDelegate<Func<object>>(_cpu);
        _counters = type.GetProperty("Counters")!.GetMethod!.CreateDelegate<Func<IReadOnlyDictionary<string, long>>>(_cpu);
        _report = type.GetMethod("Report")!.CreateDelegate<Func<string[]>>(_cpu);
        Notes = (string[])type.GetProperty("Notes")!.GetValue(_cpu)!;
    }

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
        private readonly Action<nint, ulong, Func<long, long, int>?, Action<long>?> _attach;

        internal Seat(object seat)
        {
            _seat = seat;
            Type type = seat.GetType();
            _attach = type.GetMethod("Attach")!.CreateDelegate<Action<nint, ulong, Func<long, long, int>?, Action<long>?>>(seat);
            Hook = type.GetMethod("Hook")!.CreateDelegate<Func<long, long, int, int>>(seat);
        }

        /// <summary>What the kernel's import is bound to: (a, b, slot) of a call from one of the prepared kernel's functions.</summary>
        public Func<long, long, int, int> Hook { get; }

        /// <summary>The functions for the imports of <see cref="ImportModule"/>, by the imports' names.</summary>
        public IReadOnlyDictionary<string, Delegate> Imports
            => (IReadOnlyDictionary<string, Delegate>)_seat.GetType().GetProperty("Imports")!.GetValue(_seat)!;

        /// <summary>Binds the imports of <see cref="ImportModule"/> to the kernel side's functions.</summary>
        public void AddImports(WasmImports imports)
        {
            foreach (var (name, function) in Imports) imports.AddFunction(ImportModule, name, function);
        }

        /// <summary>The instantiated kernel: its memory, and the exports the kernel's side asks for by name where the kernel has them.</summary>
        public unsafe void Attach(WasmInstance instance)
        {
            Type type = _seat.GetType().DeclaringType!;
            string run = (string)type.GetField("RunExport")!.GetRawConstantValue()!, flush = (string)type.GetField("FlushExport")!.GetRawConstantValue()!;
            // (a kernel whose CPU is outside its file has no kwemu, and none of its exports)
            _attach((nint)instance.Memory.Pointer, instance.Memory.Size,
                instance.HasExport(run) ? instance.GetFunction<Func<long, long, int>>(run) : null,
                instance.HasExport(flush) ? instance.GetFunction<Action<long>>(flush) : null);
        }
    }
}

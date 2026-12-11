using System.Reflection;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>A module compiled to CIL. Generated types are looked up by name.</summary>
public sealed class CompiledModule
{
    private const BindingFlags StaticPublic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly Dictionary<string, MethodInfo> _methodsByName;
    private int _instantiated;

    internal CompiledModule(WasmModule module, Type stateType, Type[] functionClasses, int[] canonicalTypeIds,
        Type[] importDelegateTypes, FunctionNames names, WasmTypeRegistry typeRegistry)
    {
        TypeRegistry = typeRegistry;
        Module = module;
        StateType = stateType;
        FunctionClasses = functionClasses;
        CanonicalTypeIds = canonicalTypeIds;
        ImportDelegateTypes = importDelegateTypes;
        Names = names;
        _methodsByName = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (var m in stateType.GetMethods(StaticPublic)) _methodsByName.TryAdd(m.Name, m);
        foreach (var c in functionClasses)
            foreach (var m in c.GetMethods(StaticPublic))
                if (m.Name != WasmCompiler.FillMethodName) _methodsByName[m.Name] = m;
    }

    public WasmModule Module { get; }
    public Type StateType { get; }
    public IReadOnlyList<Type> FunctionClasses { get; }
    public int[] CanonicalTypeIds { get; }
    public Type[] ImportDelegateTypes { get; }
    public FunctionNames Names { get; }
    /// <summary>The canonical type IDs.</summary>
    public WasmTypeRegistry TypeRegistry { get; }
    public TimeSpan EmitTime { get; init; }
    public TimeSpan CreateTypeTime { get; init; }
    /// <summary>Blocks, loops and sequences of huge functions compiled into methods of their own (<see cref="WasmCompilerOptions.SplitFunctions"/>).</summary>
    public int SplitRegions { get; init; }
    /// <summary>
    /// The code does not check its memory accesses (<see cref="WasmCompilerOptions.GuardedMemory"/>): it runs only on a
    /// guarded memory.
    /// </summary>
    public bool GuardedMemory { get; init; }
    /// <summary>
    /// The import modules whose functions the code calls as static methods of a type, by the module's name
    /// (<see cref="WasmCompilerOptions.StaticImports"/>): nothing is bound for them when the module is instantiated.
    /// </summary>
    public IReadOnlyDictionary<string, Type> StaticImports { get; init; } = new Dictionary<string, Type>();

    /// <summary>The length of the module's function table (it does not grow), 0 without one.</summary>
    public int TableSize => Module.Tables.Count > 0 ? checked((int)Module.Tables[0].Limits.Min) : 0;

    public FieldInfo StateField(string name)
        => StateType.GetField(name, StaticPublic) ?? throw new MissingFieldException(StateType.FullName, name);

    public MethodInfo GetFunctionMethod(int funcIndex)
        => _methodsByName.TryGetValue(Names[funcIndex], out var m)
            ? m
            : throw new MissingMethodException(StateType.FullName, Names[funcIndex]);

    /// <summary>Generated code keeps its state in static fields, so each generated assembly backs exactly one instance.</summary>
    internal void MarkInstantiated()
    {
        if (Interlocked.Exchange(ref _instantiated, 1) != 0)
            throw new InvalidOperationException("this compiled module has already been instantiated; compile the module again for another instance");
    }
}

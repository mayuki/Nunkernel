using System.Reflection;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>CIL に変換済みのモジュール。生成された型を名前で参照する。</summary>
public sealed class CompiledModule
{
    private const BindingFlags StaticPublic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private readonly Dictionary<string, MethodInfo> _methodsByName;
    private int _instantiated;

    internal CompiledModule(WasmModule module, Type stateType, Type[] functionClasses, int[] canonicalTypeIds,
        Type[] importDelegateTypes, FunctionNames names)
    {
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
    public TimeSpan EmitTime { get; init; }
    public TimeSpan CreateTypeTime { get; init; }

    public FieldInfo StateField(string name)
        => StateType.GetField(name, StaticPublic) ?? throw new MissingFieldException(StateType.FullName, name);

    public MethodInfo GetFunctionMethod(int funcIndex)
        => _methodsByName.TryGetValue(Names[funcIndex], out var m)
            ? m
            : throw new MissingMethodException(StateType.FullName, Names[funcIndex]);

    /// <summary>静的状態を使うため、生成アセンブリー 1 つにつきインスタンスは 1 つだけ。</summary>
    internal void MarkInstantiated()
    {
        if (Interlocked.Exchange(ref _instantiated, 1) != 0)
            throw new InvalidOperationException("this compiled module has already been instantiated; compile the module again for another instance");
    }
}

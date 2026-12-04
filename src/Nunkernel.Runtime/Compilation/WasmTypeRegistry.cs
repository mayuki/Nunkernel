using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// Canonical function type IDs: structurally equal function types share an ID. A module and the modules linked to it
/// (<see cref="WasmCompiler.CompileLinked"/>) share one registry, so that call_indirect type checks agree across them.
/// </summary>
public sealed class WasmTypeRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<FuncType, int> _ids = [];

    public int GetId(FuncType type)
    {
        lock (_lock)
        {
            if (!_ids.TryGetValue(type, out int id))
            {
                id = _ids.Count;
                _ids[type] = id;
            }
            return id;
        }
    }

    public int Count
    {
        get { lock (_lock) return _ids.Count; }
    }
}

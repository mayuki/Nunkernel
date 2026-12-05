using System.Reflection;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Execution;

/// <summary>Imports the host provides when instantiating a module.</summary>
public sealed class WasmImports
{
    private readonly Dictionary<(string Module, string Name), Delegate> _functions = [];

    /// <summary>The memory to provide when the module imports one.</summary>
    public LinearMemory? Memory { get; set; }

    public WasmImports AddFunction(string module, string name, Delegate function)
    {
        _functions[(module, name)] = function;
        return this;
    }

    public bool TryGetFunction(string module, string name, out Delegate function)
        => _functions.TryGetValue((module, name), out function!);
}

/// <summary>An instance of a module that has been compiled to CIL.</summary>
public sealed unsafe class WasmInstance
{
    private readonly CompiledModule _compiled;
    private readonly FieldInfo[] _globals;

    private WasmInstance(CompiledModule compiled, LinearMemory memory, int tableSize)
    {
        _compiled = compiled;
        Memory = memory;
        TableSize = tableSize;
        _globals = new FieldInfo[compiled.Module.TotalGlobalCount];
        for (int i = 0; i < _globals.Length; i++) _globals[i] = compiled.StateField($"G{i}");
    }

    public WasmModule Module => _compiled.Module;

    /// <summary>The compiled module (modules linked to this instance are compiled against it).</summary>
    public CompiledModule Compiled => _compiled;

    /// <summary>The function table's entry points (call_indirect calls them with calli); entries may be replaced.</summary>
    public nint[] TableFunctions => (nint[])_compiled.StateField("TableFuncs").GetValue(null)!;

    /// <summary>The canonical type ID of each table entry (-1 for an empty one).</summary>
    public int[] TableTypeIds => (int[])_compiled.StateField("TableTypes").GetValue(null)!;
    public LinearMemory Memory { get; }
    public int TableSize { get; }

    public static WasmInstance Instantiate(CompiledModule compiled, WasmImports imports)
    {
        var module = compiled.Module;
        compiled.MarkInstantiated();

        // Memory
        LinearMemory memory;
        var memImport = module.Imports.FirstOrDefault(i => i.Kind == ExternalKind.Memory);
        if (memImport is not null)
        {
            memory = imports.Memory ?? throw new InvalidOperationException($"memory import {memImport.Module}.{memImport.Name} was not provided");
            var lim = memImport.Memory!.Limits;
            if (memory.Pages < lim.Min || (lim.Max is { } max && memory.Pages > max))
                throw new InvalidOperationException($"memory of {memory.Pages} pages does not match the import limits ({lim.Min}..{lim.Max})");
            if (compiled.GuardedMemory && !memory.IsGuarded)
                throw new InvalidOperationException("the module was compiled for a guarded memory (its accesses are not bounds-checked), but the memory provided is not guarded");
        }
        else
        {
            ulong pages = module.Memories.Count > 0 ? module.Memories[0].Limits.Min : 0;
            memory = !compiled.GuardedMemory
                ? LinearMemory.Allocate(pages)
                : LinearMemory.TryAllocateGuarded(pages)
                    ?? throw new PlatformNotSupportedException("the module was compiled for a guarded memory, but the address space for one cannot be reserved");
        }

        compiled.StateField("Mem").SetValue(null, Pointer.Box(memory.Pointer, typeof(byte*)));
        compiled.StateField("MemSize").SetValue(null, memory.Size);
        ulong Limit(ulong n) => memory.Size >= n ? memory.Size - n : 0;
        compiled.StateField("MemLimit1").SetValue(null, Limit(1));
        compiled.StateField("MemLimit2").SetValue(null, Limit(2));
        compiled.StateField("MemLimit4").SetValue(null, Limit(4));
        compiled.StateField("MemLimit8").SetValue(null, Limit(8));

        // Imported functions
        int fi = 0;
        var missing = new List<string>();
        foreach (var imp in module.FunctionImports)
        {
            var expected = compiled.ImportDelegateTypes[fi];
            if (!imports.TryGetFunction(imp.Module, imp.Name, out var d))
            {
                missing.Add($"{imp.Module}.{imp.Name} {module.Types[imp.TypeIndex]}");
                fi++;
                continue;
            }
            if (d.GetType() != expected)
            {
                try
                {
                    d = Delegate.CreateDelegate(expected, d.Target, d.Method);
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidOperationException(
                        $"import {imp.Module}.{imp.Name} has type {d.GetType()} but {module.Types[imp.TypeIndex]} ({expected}) is required", ex);
                }
            }
            compiled.StateField($"I{fi}").SetValue(null, d);
            fi++;
        }
        if (missing.Count > 0)
            throw new InvalidOperationException($"unresolved imports: {string.Join(", ", missing)}");

        var instance = new WasmInstance(compiled, memory, module.Tables.Count > 0 ? (int)module.Tables[0].Limits.Min : 0);

        // Globals
        for (int g = module.ImportedGlobalCount; g < module.TotalGlobalCount; g++)
        {
            var def = module.Globals[g - module.ImportedGlobalCount];
            instance._globals[g].SetValue(null, instance.EvaluateConst(def.Init, def.Type.Type));
        }

        // Function table
        var ptrs = new nint[module.TotalFunctionCount];
        compiled.StateType.GetMethod(WasmCompiler.FillMethodName)!.Invoke(null, [ptrs]);
        foreach (var c in compiled.FunctionClasses) c.GetMethod(WasmCompiler.FillMethodName)!.Invoke(null, [ptrs]);

        var tableFuncs = new nint[instance.TableSize];
        var tableTypes = new int[instance.TableSize];
        Array.Fill(tableTypes, -1);
        foreach (var seg in module.Elements.Where(e => e.Mode == SegmentMode.Active))
        {
            if (seg.TableIndex != 0) throw new NotSupportedException("multiple tables are not supported");
            long offset = Convert.ToInt64(instance.EvaluateConst(seg.Offset, ValType.I32));
            if (offset < 0 || offset + seg.Items.Length > tableFuncs.Length)
                throw new WasmTrapException("out of bounds table access (element segment)");
            for (int j = 0; j < seg.Items.Length; j++)
            {
                var item = seg.Items[j];
                if (item.Kind == ConstExprKind.RefNull) continue;
                if (item.Kind != ConstExprKind.RefFunc) throw new NotSupportedException($"element expression {item}");
                tableFuncs[offset + j] = ptrs[item.Index];
                tableTypes[offset + j] = compiled.CanonicalTypeIds[module.GetFunctionTypeIndex(item.Index)];
            }
        }
        compiled.StateField("TableFuncs").SetValue(null, tableFuncs);
        compiled.StateField("TableTypes").SetValue(null, tableTypes);

        // Data segments
        var passive = new byte[]?[module.Data.Count];
        for (int i = 0; i < module.Data.Count; i++)
        {
            var seg = module.Data[i];
            if (seg.Mode == SegmentMode.Passive)
            {
                passive[i] = seg.Data.ToArray();
                continue;
            }
            ulong offset = (ulong)(uint)Convert.ToInt32(instance.EvaluateConst(seg.Offset, ValType.I32));
            memory.Write(offset, seg.Data.Span);
        }
        compiled.StateField("PassiveData").SetValue(null, passive);

        // Start function
        if (module.StartFunction is { } start)
            compiled.GetFunctionMethod(start).CreateDelegate<Action>()();

        return instance;
    }

    private object EvaluateConst(ConstExpr e, ValType type) => e.Kind switch
    {
        ConstExprKind.I32Const => (int)e.Value,
        ConstExprKind.I64Const => e.Value,
        ConstExprKind.F32Const => BitConverter.Int32BitsToSingle((int)e.Value),
        ConstExprKind.F64Const => BitConverter.Int64BitsToDouble(e.Value),
        ConstExprKind.GlobalGet => _globals[e.Index].GetValue(null)!,
        _ => throw new NotSupportedException($"constant expression {e} for {type.ToShortName()}"),
    };

    private Export FindExport(string name, ExternalKind kind)
        => Module.Exports.FirstOrDefault(e => e.Name == name && e.Kind == kind)
            ?? throw new KeyNotFoundException($"export {name} ({kind}) not found");

    public bool HasExport(string name) => Module.Exports.Any(e => e.Name == name);

    /// <summary>Gets an exported function as a delegate.</summary>
    public TDelegate GetFunction<TDelegate>(string name) where TDelegate : Delegate
        => _compiled.GetFunctionMethod(FindExport(name, ExternalKind.Function).Index).CreateDelegate<TDelegate>();

    public object GetGlobal(string name) => _globals[FindExport(name, ExternalKind.Global).Index].GetValue(null)!;

    public object GetGlobal(int index) => _globals[index].GetValue(null)!;

    public void SetGlobal(int index, object value) => _globals[index].SetValue(null, value);
}

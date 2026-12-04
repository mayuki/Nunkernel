using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

public sealed record WasmCompilerOptions
{
    /// <summary>The name of the generated assembly.</summary>
    public string AssemblyName { get; init; } = "Nunkernel.Generated";
    /// <summary>The number of functions (methods) per generated class.</summary>
    public int FunctionsPerClass { get; init; } = 2048;
    /// <summary>Generates a collectible assembly (it can be unloaded, but static field access gets slower).</summary>
    public bool Collectible { get; init; }
    /// <summary>Progress callback (functions compiled, total).</summary>
    public Action<int, int>? Progress { get; init; }
}

/// <summary>
/// Compiles a Wasm module to CIL (a dynamic assembly).
///
/// The generated code:
/// - <c>Wasm.State</c>: static fields for the linear memory, globals, the function table and import delegates,
///   plus wrapper methods that call the imports.
/// - <c>Wasm.F{n}</c>: classes holding the Wasm functions as static methods (FunctionsPerClass each).
///   Each class's <c>__fill(nint[])</c> stores the function pointers (ldftn) at their function indices.
///
/// Because the state is static, one generated assembly backs exactly one instance.
/// </summary>
public static class WasmCompiler
{
    public const string StateTypeName = "Wasm.State";
    public const string FillMethodName = "__fill";

    public static CompiledModule Compile(WasmModule module, WasmCompilerOptions? options = null)
    {
        options ??= new WasmCompilerOptions();
        var sw = Stopwatch.StartNew();

        var asmName = new AssemblyName(options.AssemblyName);
        var ab = AssemblyBuilder.DefineDynamicAssembly(asmName,
            options.Collectible ? AssemblyBuilderAccess.RunAndCollect : AssemblyBuilderAccess.Run);
        var mb = ab.DefineDynamicModule(options.AssemblyName);

        // Canonical type IDs (structurally equal function types share an ID)
        var canon = new Dictionary<FuncType, int>();
        var typeIds = new int[module.Types.Count];
        for (int i = 0; i < module.Types.Count; i++)
        {
            if (!canon.TryGetValue(module.Types[i], out int id))
            {
                id = canon.Count;
                canon[module.Types[i]] = id;
            }
            typeIds[i] = id;
        }

        const TypeAttributes classAttrs = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            | TypeAttributes.Class | TypeAttributes.BeforeFieldInit;
        const FieldAttributes staticField = FieldAttributes.Public | FieldAttributes.Static;
        const MethodAttributes staticMethod = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;

        var state = mb.DefineType(StateTypeName, classAttrs);
        var memField = state.DefineField("Mem", typeof(byte*), staticField);
        var memSizeField = state.DefineField("MemSize", typeof(ulong), staticField);
        FieldBuilder[] limits =
        [
            state.DefineField("MemLimit1", typeof(ulong), staticField),
            state.DefineField("MemLimit2", typeof(ulong), staticField),
            state.DefineField("MemLimit4", typeof(ulong), staticField),
            state.DefineField("MemLimit8", typeof(ulong), staticField),
        ];
        var tableFuncs = state.DefineField("TableFuncs", typeof(nint[]), staticField);
        var tableTypes = state.DefineField("TableTypes", typeof(int[]), staticField);
        var passiveData = state.DefineField("PassiveData", typeof(byte[][]), staticField);

        var globals = new FieldBuilder[module.TotalGlobalCount];
        for (int g = 0; g < globals.Length; g++)
            globals[g] = state.DefineField($"G{g}", CompilationContext.ClrType(module.GetGlobalType(g).Type), staticField);

        // Imports: a field holding the delegate and a wrapper method that invokes it
        var functions = new MethodBuilder[module.TotalFunctionCount];
        var names = new FunctionNames(module);
        var importDelegateTypes = new Type[module.ImportedFunctionCount];
        int fi = 0;
        foreach (var imp in module.FunctionImports)
        {
            var ft = module.Types[imp.TypeIndex];
            var delType = CompilationContext.DelegateType(ft);
            importDelegateTypes[fi] = delType;
            var field = state.DefineField($"I{fi}", delType, staticField);
            var wrapper = state.DefineMethod(names[fi], staticMethod, CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
            var il = wrapper.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            for (int p = 0; p < ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
            il.Emit(OpCodes.Callvirt, delType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ret);
            functions[fi] = wrapper;
            fi++;
        }
        EmitFill(state, functions, 0, module.ImportedFunctionCount);

        // Function classes
        int defined = module.FunctionTypeIndices.Count;
        int perClass = Math.Max(1, options.FunctionsPerClass);
        var classes = new List<(TypeBuilder Type, int Start, int End)>();
        for (int start = 0; start < defined; start += perClass)
        {
            int end = Math.Min(defined, start + perClass);
            var tb = mb.DefineType($"Wasm.F{classes.Count}", classAttrs);
            for (int i = start; i < end; i++)
            {
                int index = module.ImportedFunctionCount + i;
                var ft = module.Types[module.FunctionTypeIndices[i]];
                functions[index] = tb.DefineMethod(names[index], staticMethod,
                    CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
            }
            classes.Add((tb, module.ImportedFunctionCount + start, module.ImportedFunctionCount + end));
        }

        var ctx = new CompilationContext
        {
            Module = module,
            StateType = state,
            MemField = memField,
            MemSizeField = memSizeField,
            MemLimitFields = limits,
            TableFuncsField = tableFuncs,
            TableTypesField = tableTypes,
            PassiveDataField = passiveData,
            GlobalFields = globals,
            Functions = functions,
            CanonicalTypeIds = typeIds,
        };

        for (int i = 0; i < defined; i++)
        {
            int index = module.ImportedFunctionCount + i;
            var ft = module.Types[module.FunctionTypeIndices[i]];
            new FunctionCompiler(ctx, functions[index], ft, module.Bodies[i], module.GetFunctionName(index)).Compile();
            if ((i & 1023) == 0) options.Progress?.Invoke(i, defined);
        }
        options.Progress?.Invoke(defined, defined);

        foreach (var (tb, start, end) in classes) EmitFill(tb, functions, start, end);

        var emitTime = sw.Elapsed;
        var stateType = state.CreateType();
        var classTypes = classes.Select(c => c.Type.CreateType()).ToArray();

        return new CompiledModule(module, stateType, classTypes, typeIds, importDelegateTypes, names)
        {
            EmitTime = emitTime,
            CreateTypeTime = sw.Elapsed - emitTime,
        };
    }

    private static void EmitFill(TypeBuilder type, MethodBuilder[] functions, int start, int end)
    {
        var fill = type.DefineMethod(FillMethodName, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            typeof(void), [typeof(nint[])]);
        var il = fill.GetILGenerator();
        for (int i = start; i < end; i++)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldftn, functions[i]);
            il.Emit(OpCodes.Stelem_I);
        }
        il.Emit(OpCodes.Ret);
    }
}

/// <summary>Assigns unique method names to function indices (based on the name section, avoiding duplicates).</summary>
public sealed class FunctionNames
{
    private readonly string[] _names;

    public FunctionNames(WasmModule module)
    {
        _names = new string[module.TotalFunctionCount];
        var used = new HashSet<string>(StringComparer.Ordinal) { WasmCompiler.FillMethodName };
        for (int i = 0; i < _names.Length; i++)
        {
            string baseName = module.FunctionNames.TryGetValue(i, out var n) && n.Length > 0 && !n.Contains('\0') ? n : $"func{i}";
            string name = baseName;
            if (!used.Add(name))
            {
                name = $"{baseName}#{i}";
                used.Add(name);
            }
            _names[i] = name;
        }
    }

    public string this[int index] => _names[index];
}

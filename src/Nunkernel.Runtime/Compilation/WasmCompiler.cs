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
        var registry = new WasmTypeRegistry();
        var typeIds = module.Types.Select(registry.GetId).ToArray();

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

        return new CompiledModule(module, stateType, classTypes, typeIds, importDelegateTypes, names, registry)
        {
            EmitTime = emitTime,
            CreateTypeTime = sw.Elapsed - emitTime,
        };
    }

    /// <summary>
    /// Compiles a small module that runs on another module's memory and table (kwemu's JIT modules: they import
    /// env.memory and env.table from the kernel). The generated code reads <paramref name="host"/>'s memory and table
    /// fields directly, uses its type IDs (call_indirect checks agree in both directions) and keeps only its globals of
    /// its own. It goes into a collectible assembly with every function marked for full optimization: once nothing
    /// references the result's <see cref="LinkedModule.KeepAlive"/> and no thread runs its code, it is unloaded.
    /// </summary>
    /// <exception cref="NotSupportedException">The module imports anything but a memory and a table, or has its own memory, table, segments or start function.</exception>
    public static LinkedModule CompileLinked(WasmModule module, CompiledModule host, string export, string? assemblyName = null, bool optimize = true)
    {
        foreach (var imp in module.Imports)
        {
            switch (imp.Kind)
            {
                case ExternalKind.Memory when !imp.Memory!.Limits.Is64:
                case ExternalKind.Table:
                    break;
                default:
                    throw new NotSupportedException($"a linked module cannot import {imp.Module}.{imp.Name} ({imp.Kind})");
            }
        }
        if (module.Memories.Count > 0 || module.Tables.Count > 0 || module.Elements.Count > 0 || module.Data.Count > 0 || module.StartFunction is not null)
            throw new NotSupportedException("a linked module has no memory, table, segments or start function of its own");
        var exp = module.Exports.FirstOrDefault(e => e.Name == export && e.Kind == ExternalKind.Function)
            ?? throw new NotSupportedException($"the module exports no function {export}");

        string name = assemblyName ?? $"Nunkernel.Linked.{Guid.NewGuid():N}";
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.RunAndCollect);
        var mb = ab.DefineDynamicModule(name);
        const TypeAttributes classAttrs = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            | TypeAttributes.Class | TypeAttributes.BeforeFieldInit;
        const FieldAttributes staticField = FieldAttributes.Public | FieldAttributes.Static;
        const MethodAttributes staticMethod = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;

        var state = mb.DefineType(StateTypeName, classAttrs);
        var globals = new FieldBuilder[module.TotalGlobalCount];
        for (int g = 0; g < globals.Length; g++)
            globals[g] = state.DefineField($"G{g}", CompilationContext.ClrType(module.GetGlobalType(g).Type), staticField);
        var passiveData = state.DefineField("PassiveData", typeof(byte[][]), staticField);

        var names = new FunctionNames(module);
        var functions = new MethodBuilder[module.TotalFunctionCount];
        var code = mb.DefineType("Wasm.F0", classAttrs);
        for (int i = 0; i < module.FunctionTypeIndices.Count; i++)
        {
            var ft = module.Types[module.FunctionTypeIndices[i]];
            var m = code.DefineMethod(names[i], staticMethod, CompilationContext.ReturnType(ft), CompilationContext.ParamTypes(ft));
            if (optimize) m.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
            functions[i] = m;
        }

        var typeIds = module.Types.Select(host.TypeRegistry.GetId).ToArray();
        var ctx = new CompilationContext
        {
            Module = module,
            MemField = host.StateField("Mem"),
            MemSizeField = host.StateField("MemSize"),
            MemLimitFields = [host.StateField("MemLimit1"), host.StateField("MemLimit2"), host.StateField("MemLimit4"), host.StateField("MemLimit8")],
            TableFuncsField = host.StateField("TableFuncs"),
            TableTypesField = host.StateField("TableTypes"),
            PassiveDataField = passiveData,
            GlobalFields = globals,
            Functions = functions,
            CanonicalTypeIds = typeIds,
        };
        int ilSize = 0;
        for (int i = 0; i < module.FunctionTypeIndices.Count; i++)
        {
            var ft = module.Types[module.FunctionTypeIndices[i]];
            new FunctionCompiler(ctx, functions[i], ft, module.Bodies[i], names[i]).Compile();
            ilSize += functions[i].GetILGenerator().ILOffset;
        }

        var stateType = state.CreateType();
        var codeType = code.CreateType();
        for (int g = 0; g < globals.Length; g++)
        {
            var def = module.Globals[g];
            object value = def.Init.Kind switch
            {
                // (object) per arm: the switch's common type would otherwise be double
                ConstExprKind.I32Const => (object)(int)def.Init.Value,
                ConstExprKind.I64Const => (object)def.Init.Value,
                ConstExprKind.F32Const => (object)BitConverter.Int32BitsToSingle((int)def.Init.Value),
                ConstExprKind.F64Const => (object)BitConverter.Int64BitsToDouble(def.Init.Value),
                _ => throw new NotSupportedException($"global initializer {def.Init}"),
            };
            stateType.GetField($"G{g}")!.SetValue(null, value);
        }
        var method = codeType.GetMethod(names[(int)exp.Index], BindingFlags.Public | BindingFlags.Static)!;
        return new LinkedModule(method, typeIds[module.GetFunctionTypeIndex((int)exp.Index)], module.GetFunctionType((int)exp.Index), [stateType, codeType])
        {
            ILSize = ilSize,
            FunctionCount = module.FunctionTypeIndices.Count,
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

/// <summary>
/// A module compiled by <see cref="WasmCompiler.CompileLinked"/>: the exported function, its canonical type ID in the
/// host's registry, and what keeps the collectible assembly loaded.
/// </summary>
public sealed class LinkedModule(MethodInfo function, int canonicalTypeId, FuncType type, object[] keepAlive)
{
    public MethodInfo Function { get; } = function;

    /// <summary>The function's entry point, for the host's function table (call_indirect uses calli).</summary>
    public nint EntryPoint { get; } = function.MethodHandle.GetFunctionPointer();

    public int CanonicalTypeId { get; } = canonicalTypeId;

    public FuncType Type { get; } = type;

    /// <summary>Hold this while the entry point is installed; drop it to let the code be unloaded.</summary>
    public object[] KeepAlive { get; } = keepAlive;

    /// <summary>The size of the generated IL, all functions together (bytes).</summary>
    public int ILSize { get; init; }

    public int FunctionCount { get; init; }

    /// <summary>Compiles the function now (it is compiled at its first call otherwise).</summary>
    public void Prepare() => System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(Function.MethodHandle);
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

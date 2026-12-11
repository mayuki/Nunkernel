using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using Nunkernel.Runtime.Execution;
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
    /// <summary>Split huge functions into several methods so that the JIT optimizes them (null: never).</summary>
    public FunctionSplitOptions? SplitFunctions { get; init; }
    /// <summary>
    /// Compile for a guarded memory (<see cref="Execution.LinearMemory.TryAllocateGuarded"/>): memory accesses are not
    /// bounds-checked, and one out of bounds stops the process instead of trapping. The module can only be
    /// instantiated on a guarded memory. False (the default): every access is checked and traps out of bounds.
    /// </summary>
    public bool GuardedMemory { get; init; }
    /// <summary>
    /// Import modules that are not bound when the module is instantiated but when it is compiled: by the module's
    /// name, a type whose public static methods are the module's functions, each of the import's name and of its
    /// signature (i32: int, i64: long, f32: float, f64: double). The compiled code calls them with nothing in
    /// between, where an import otherwise is a delegate that the instantiation fills in. For a module that is
    /// saved (<see cref="WasmCompiler.Save"/>) the type is meant to be put into the saved assembly afterwards:
    /// <see cref="WasmCompiler.Load"/> takes the assembly only when it holds the type.
    /// </summary>
    public IReadOnlyDictionary<string, Type>? StaticImports { get; init; }
}

/// <summary>
/// Compiles a Wasm module to CIL: a dynamic assembly (<see cref="Compile"/>), or an assembly file
/// (<see cref="Save"/>, loaded back with <see cref="Load"/>) that can be precompiled to native code.
///
/// The generated code:
/// - <c>Wasm.State</c>: static fields for the linear memory, globals, the function table and import delegates,
///   plus wrapper methods that call the imports.
/// - <c>Wasm.F{n}</c>: classes holding the Wasm functions as static methods (FunctionsPerClass each).
///   Each class's <c>__fill(nint[])</c> stores the function pointers (ldftn) at their function indices.
///
/// Because the state is static, one generated assembly backs exactly one instance.
/// </summary>
public static partial class WasmCompiler
{
    public const string StateTypeName = "Wasm.State";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that names the import modules bound when it was compiled, and their types (<see cref="WasmCompilerOptions.StaticImports"/>).</summary>
    public const string StaticImportsFieldName = "StaticImports";
    private static readonly IReadOnlyDictionary<string, Type> EmptyStaticImports = new Dictionary<string, Type>();
    public const string FillMethodName = "__fill";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that holds <see cref="GetCompilationId"/>.</summary>
    public const string CompilationIdFieldName = "__compilation";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that holds <see cref="WasmCompilerOptions.GuardedMemory"/>.</summary>
    public const string GuardedMemoryFieldName = "__guardedMemory";
    /// <summary>The literal field of <see cref="StateTypeName"/> in a saved assembly that tells whether functions of the module are split (<see cref="WasmCompilerOptions.SplitFunctions"/>).</summary>
    public const string SplitFunctionsFieldName = "__splitFunctions";
    /// <summary>The state class's field with the address of the function table's first entry.</summary>
    public const string TableFieldName = "Table";
    /// <summary>The state class's field with the <see cref="FunctionTable"/> itself.</summary>
    public const string TableOwnerFieldName = "Functions";

    public static CompiledModule Compile(WasmModule module, WasmCompilerOptions? options = null)
    {
        options ??= new WasmCompilerOptions();
        var sw = Stopwatch.StartNew();
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(options.AssemblyName),
            options.Collectible ? AssemblyBuilderAccess.RunAndCollect : AssemblyBuilderAccess.Run);
        var emitted = Emit(module, ab, options);

        var emitTime = sw.Elapsed;
        var stateType = emitted.State.CreateType();
        var classTypes = emitted.Classes.Select(c => c.CreateType()).ToArray();

        return new CompiledModule(module, stateType, classTypes, emitted.TypeIds, emitted.ImportDelegateTypes, emitted.Names, emitted.Registry)
        {
            StaticImports = options.StaticImports ?? EmptyStaticImports,
            EmitTime = emitTime,
            CreateTypeTime = sw.Elapsed - emitTime,
            SplitRegions = emitted.SplitRegions,
            GuardedMemory = options.GuardedMemory,
        };
    }

    /// <summary>
    /// Compiles a module to an assembly file instead of a dynamic assembly (<see cref="PersistedAssemblyBuilder"/>).
    /// Load the file with <see cref="Load"/>. Unlike a dynamic assembly, the file can be precompiled to native code
    /// ahead of time (ReadyToRun, by crossgen2): the runtime then neither JIT-compiles the functions nor falls back to
    /// unoptimized code for the huge ones. Those are best saved whole for that, and split
    /// (<see cref="WasmCompilerOptions.SplitFunctions"/>) in an assembly that the JIT is to compile; the assembly
    /// records which it is (<see cref="SavedAssemblyInfo.SplitFunctions"/>).
    /// </summary>
    /// <remarks>The assembly references this assembly (<c>Nunkernel.Runtime</c>) and the running runtime's System.Private.CoreLib.</remarks>
    public static void Save(WasmModule module, Stream output, WasmCompilerOptions? options = null)
    {
        options ??= new WasmCompilerOptions();
        var ab = new PersistedAssemblyBuilder(new AssemblyName(options.AssemblyName), typeof(object).Assembly);
        var emitted = Emit(module, ab, options);
        var id = emitted.State.DefineField(CompilationIdFieldName, typeof(string),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        id.SetConstant(GetCompilationId(module));
        var guarded = emitted.State.DefineField(GuardedMemoryFieldName, typeof(bool),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        guarded.SetConstant(options.GuardedMemory);
        var split = emitted.State.DefineField(SplitFunctionsFieldName, typeof(bool),
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
        split.SetConstant(emitted.SplitRegions > 0);
        if (options.StaticImports is { Count: > 0 } bound)
        {
            // (which modules, and by which types: "module=Namespace.Type;...")
            var statics = emitted.State.DefineField(StaticImportsFieldName, typeof(string),
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault);
            statics.SetConstant(string.Join(';', bound.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value.FullName}")));
        }
        emitted.State.CreateType();
        foreach (var c in emitted.Classes) c.CreateType();
        ab.Save(output);
    }

    /// <summary>Binds an assembly written by <see cref="Save"/> (and loaded by the caller) to the module it was compiled from.</summary>
    /// <exception cref="InvalidDataException">The assembly was not compiled from this module by this build of the compiler.</exception>
    public static CompiledModule Load(WasmModule module, Assembly assembly)
    {
        string name = assembly.GetName().Name ?? "the assembly";
        var stateType = assembly.GetType(StateTypeName) ?? throw new InvalidDataException($"{name} has no {StateTypeName}");
        if (stateType.GetField(CompilationIdFieldName)?.GetRawConstantValue() as string != GetCompilationId(module))
            throw new InvalidDataException($"{name} was not compiled from this module by this build of the compiler");
        var classes = new List<Type>();
        for (int n = 0; assembly.GetType($"Wasm.F{n}") is { } c; n++) classes.Add(c);

        // Imports bound when the module was compiled (WasmCompilerOptions.StaticImports): the types are to be in
        // this very assembly, where the code calls them
        var staticImports = new Dictionary<string, Type>(StringComparer.Ordinal);
        if (stateType.GetField(StaticImportsFieldName)?.GetRawConstantValue() is string { Length: > 0 } bound)
        {
            foreach (string pair in bound.Split(';'))
            {
                int eq = pair.IndexOf('=');
                staticImports[pair[..eq]] = assembly.GetType(pair[(eq + 1)..])
                    ?? throw new InvalidDataException($"{name} calls the imports of \"{pair[..eq]}\" as methods of {pair[(eq + 1)..]}, which is not in it");
            }
        }

        var registry = new WasmTypeRegistry();
        var typeIds = module.Types.Select(registry.GetId).ToArray();
        var importDelegateTypes = module.FunctionImports.Select(imp => CompilationContext.DelegateType(module.Types[imp.TypeIndex])).ToArray();
        var compiled = new CompiledModule(module, stateType, [.. classes], typeIds, importDelegateTypes, new FunctionNames(module), registry)
        {
            StaticImports = staticImports,
            GuardedMemory = stateType.GetField(GuardedMemoryFieldName)?.GetRawConstantValue() is true,
        };
        for (int i = 0; i < module.TotalFunctionCount; i++)
        {
            try { compiled.GetFunctionMethod(i); }
            catch (MissingMethodException) { throw new InvalidDataException($"{name} lacks function {i}"); }
        }
        return compiled;
    }

    /// <summary>
    /// Identifies what this compiler makes of a module: a SHA-256 of the module and of the compiler's source
    /// (<see cref="CompilerSourceHash"/>). <see cref="Save"/> stores it in the assembly and <see cref="Load"/> checks
    /// it; it also names caches of saved assemblies. It does not depend on the machine or the build, so an assembly
    /// saved by one build of the compiler loads in any other build of the same source.
    /// </summary>
    public static string GetCompilationId(WasmModule module)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(CompilerSourceHash));
        sha.AppendData(module.Bytes.Span);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>
    /// A SHA-256 of the source of this assembly (Nunkernel.Runtime: the compiler and the helpers the generated code
    /// calls), with line endings normalized, computed by the build. Without it (a build outside the project), the
    /// assembly's MVID, which identifies this very build.
    /// </summary>
    public static string CompilerSourceHash { get; } =
        typeof(WasmCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Nunkernel.CompilerSourceHash" && !string.IsNullOrEmpty(a.Value))?.Value
        ?? $"mvid:{typeof(WasmCompiler).Module.ModuleVersionId:N}";

    private sealed record Emitted(TypeBuilder State, TypeBuilder[] Classes, int[] TypeIds, Type[] ImportDelegateTypes, FunctionNames Names, WasmTypeRegistry Registry, int SplitRegions);

    private static Emitted Emit(WasmModule module, AssemblyBuilder ab, WasmCompilerOptions options)
    {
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
        // The function table: its first entry's address for the code, and the table itself, which the field keeps
        // from being collected while the code can run
        var table = state.DefineField(TableFieldName, typeof(nint), staticField);
        state.DefineField(TableOwnerFieldName, typeof(FunctionTable), staticField);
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
            if (options.StaticImports is { } statics && statics.TryGetValue(imp.Module, out Type? provider))
            {
                // Bound now: a call of the type's method of that name (the field stays, and stays empty)
                var target = provider.GetMethod(imp.Name, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, CompilationContext.ParamTypes(ft));
                if (target is null || target.ReturnType != CompilationContext.ReturnType(ft))
                    throw new InvalidOperationException($"{provider.FullName} has no public static method {imp.Name} of the import {imp.Module}.{imp.Name}'s signature {ft}");
                for (int p = 0; p < ft.Params.Length; p++) il.Emit(OpCodes.Ldarg, (short)p);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                functions[fi] = wrapper;
                fi++;
                continue;
            }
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
            TableField = table,
            TableSize = module.Tables.Count > 0 ? checked((int)module.Tables[0].Limits.Min) : 0,
            PassiveDataField = passiveData,
            GlobalFields = globals,
            Functions = functions,
            CanonicalTypeIds = typeIds,
            Split = options.SplitFunctions,
            GuardedMemory = options.GuardedMemory,
        };

        int regions = 0;
        for (int i = 0; i < defined; i++)
        {
            int index = module.ImportedFunctionCount + i;
            var ft = module.Types[module.FunctionTypeIndices[i]];
            var fc = new FunctionCompiler(ctx, functions[index], ft, module.Bodies[i], module.GetFunctionName(index));
            fc.Compile();
            regions += fc.SplitRegions;
            if ((i & 1023) == 0) options.Progress?.Invoke(i, defined);
        }
        options.Progress?.Invoke(defined, defined);

        foreach (var (tb, start, end) in classes) EmitFill(tb, functions, start, end);
        return new Emitted(state, [.. classes.Select(c => c.Type)], typeIds, importDelegateTypes, names, registry, regions);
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

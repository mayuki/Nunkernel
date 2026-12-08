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

        var registry = new WasmTypeRegistry();
        var typeIds = module.Types.Select(registry.GetId).ToArray();
        var importDelegateTypes = module.FunctionImports.Select(imp => CompilationContext.DelegateType(module.Types[imp.TypeIndex])).ToArray();
        var compiled = new CompiledModule(module, stateType, [.. classes], typeIds, importDelegateTypes, new FunctionNames(module), registry)
        {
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

    /// <summary>
    /// Compiles a small module that runs on another module's memory and table (kwemu's JIT modules: they import
    /// env.memory and env.table from the kernel). The generated code reads <paramref name="host"/>'s memory and table
    /// fields directly (without bounds checks when the host was compiled for a guarded memory), uses its type IDs
    /// (call_indirect checks agree in both directions) and keeps only its globals of its own. It goes into a
    /// collectible assembly with every function marked for full optimization: once nothing
    /// references the result's <see cref="LinkedModule.KeepAlive"/> and no thread runs its code, it is unloaded.
    /// With <paramref name="assembly"/> it goes into that one, beside the modules compiled into it before for the
    /// same host, and is unloaded with them (<see cref="LinkedAssembly"/>).
    /// </summary>
    /// <remarks>
    /// The JIT does not optimize methods past its size limits (<see cref="ILCost"/>), AggressiveOptimization or not, so
    /// huge functions are split into several methods (<paramref name="split"/>; default <see cref="FunctionSplitOptions.Default"/>).
    /// The planner works from an estimate of the IL. The IL that results is measured, and if a method is past a limit
    /// after all, the module is compiled again with a stricter plan (<see cref="LinkedModule.Attempts"/>).
    /// <para>
    /// <paramref name="registerHomes"/> is for modules that keep copies of memory in locals the way kwemu keeps the
    /// guest's registers: a local is loaded from an address that is a parameter plus a constant (its home), written
    /// back there before the function calls or leaves, and loaded again after a call. Such a local is compiled as
    /// that memory itself: nothing is loaded when the function starts or stored when it leaves, and each use is a
    /// load or a store (a local that one stretch of the code uses very often stays a local). The compiler checks, for
    /// every local it treats so, that the function's own code would have the local and its home agree wherever that
    /// matters (a call, a return, a use after a call). What it cannot check is the caller's part, and with this option
    /// the caller promises it: while the function runs, a home is read and written only by loads and stores of that
    /// form in the function, and by the functions it calls. The option changes nothing without a guarded memory or
    /// in a function that is split.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The module imports anything but a memory and a table, or has its own memory, table, segments or start function.</exception>
    /// <exception cref="ArgumentException"><paramref name="assembly"/> holds modules of another host.</exception>
    public static LinkedModule CompileLinked(WasmModule module, CompiledModule host, string export, string? assemblyName = null, bool optimize = true,
        FunctionSplitOptions? split = null, bool registerHomes = false, LinkedAssembly? assembly = null)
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

        const int maxAttempts = 3;
        var options = split ?? FunctionSplitOptions.Default;
        for (int attempt = 1; ; attempt++)
        {
            // An assembly of its own for each attempt, unless the caller shares one among modules
            var linked = CompileLinkedOnce(module, host, exp, assembly ?? new LinkedAssembly(assemblyName), optimize, options, registerHomes, attempt);
            if (linked.Measured.Load <= 1 || attempt == maxAttempts || double.IsPositiveInfinity(options.Threshold)) return linked;

            // The estimate was too low somewhere. Plan again as if the limits were that much lower: the function is
            // split now if it was not, and what stays, and each region, is smaller by the factor it was off (and a
            // margin)
            double factor = 0.9 / linked.Measured.Load;
            double whole = Math.Max(linked.Estimated.Load, double.Epsilon);
            options = options with
            {
                Threshold = Math.Min(options.Threshold, whole) * factor,
                Target = Math.Min(options.Target, whole) * factor,
                MaxRegion = linked.SplitRegions > 0 ? options.MaxRegion * factor : options.MaxRegion,
            };
        }
    }

    private static LinkedModule CompileLinkedOnce(WasmModule module, CompiledModule host, Export exp, LinkedAssembly assembly, bool optimize,
        FunctionSplitOptions split, bool registerHomes, int attempt)
    {
        const TypeAttributes classAttrs = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            | TypeAttributes.Class | TypeAttributes.BeforeFieldInit;
        const FieldAttributes staticField = FieldAttributes.Public | FieldAttributes.Static;
        const MethodAttributes staticMethod = MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig;

        var (state, code) = assembly.DefineTypes(host, classAttrs);
        var globals = new FieldBuilder[module.TotalGlobalCount];
        for (int g = 0; g < globals.Length; g++)
            globals[g] = state.DefineField($"G{g}", CompilationContext.ClrType(module.GetGlobalType(g).Type), staticField);
        var passiveData = state.DefineField("PassiveData", typeof(byte[][]), staticField);

        var names = new FunctionNames(module);
        var functions = new MethodBuilder[module.TotalFunctionCount];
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
            TableField = host.StateField(TableFieldName),
            TableSize = host.TableSize,
            PassiveDataField = passiveData,
            GlobalFields = globals,
            Functions = functions,
            CanonicalTypeIds = typeIds,
            Split = split,
            EstimateAll = true,
            GuardedMemory = host.GuardedMemory,
            HoistAddresses = true,
            RegisterHomes = registerHomes,
        };
        int ilSize = 0, regions = 0, tailCalls = 0, inMemory = 0;
        var estimated = default(ILCost);
        for (int i = 0; i < module.FunctionTypeIndices.Count; i++)
        {
            var ft = module.Types[module.FunctionTypeIndices[i]];
            var fc = new FunctionCompiler(ctx, functions[i], ft, module.Bodies[i], names[i]);
            fc.Compile();
            ilSize += functions[i].GetILGenerator().ILOffset + fc.SplitILSize;
            regions += fc.SplitRegions;
            tailCalls += fc.TailCalls;
            inMemory += fc.RegistersInMemory;
            if (fc.Estimated.Load > estimated.Load) estimated = fc.Estimated;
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

        // Every method of the module (the functions and the regions split off them), and the largest against the limits.
        // Last defined first, the order Prepare compiles them in: a region is defined after the method it is split off,
        // and the JIT compiles a call to a method that has code into a call to that code, but a call to one that has
        // none yet into a call to the runtime's stub for it (an indirect jump more at every call, for good).
        var methods = codeType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Array.Sort(methods, static (a, b) => b.MetadataToken.CompareTo(a.MetadataToken));
        var measured = default(ILCost);
        foreach (var m in methods)
        {
            var cost = ILCost.Measure(m);
            if (cost.Load > measured.Load) measured = cost;
        }
        var method = codeType.GetMethod(names[(int)exp.Index], BindingFlags.Public | BindingFlags.Static)!;
        return new LinkedModule(method, typeIds[module.GetFunctionTypeIndex((int)exp.Index)], module.GetFunctionType((int)exp.Index), [stateType, codeType], methods)
        {
            ILSize = ilSize,
            FunctionCount = module.FunctionTypeIndices.Count,
            SplitRegions = regions,
            TailCalls = tailCalls,
            RegistersInMemory = inMemory,
            Estimated = estimated,
            Measured = measured,
            Attempts = attempt,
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
/// A collectible assembly that <see cref="WasmCompiler.CompileLinked"/> compiles modules into, one after another and
/// from one thread at a time. The runtime gives every collectible assembly heaps, a block of code and memory mappings
/// of its own and unloads it as a whole: modules that share one share those, and their code is unloaded together,
/// once nothing references this object or the <see cref="LinkedModule.KeepAlive"/> of any of them and no thread runs
/// their code. Each module keeps globals of its own.
/// </summary>
/// <remarks>
/// All its modules are compiled against one host. A dynamic assembly resolves its references to another assembly by
/// that assembly's name, and the first one referenced under a name stands for every later one: the copies of a kernel
/// that several CPUs run are assemblies of one name, and a module for the second CPU, compiled beside one for the
/// first, would use the first CPU's memory, table and globals.
/// </remarks>
public sealed class LinkedAssembly
{
    private readonly ModuleBuilder _module;
    private CompiledModule? _host;

    public LinkedAssembly(string? name = null)
    {
        name ??= $"Nunkernel.Linked.{Guid.NewGuid():N}";
        _module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule(name);
    }

    /// <summary>The modules compiled into it so far (a module compiled again for the JIT's limits counts each time: <see cref="LinkedModule.Attempts"/>).</summary>
    public int Modules { get; private set; }

    /// <summary>The types of the next module: its globals and its code (the first module's as they are named in an assembly of its own).</summary>
    internal (TypeBuilder State, TypeBuilder Code) DefineTypes(CompiledModule host, TypeAttributes attributes)
    {
        if (!ReferenceEquals(_host ??= host, host)) throw new ArgumentException("The assembly holds modules of another host.", "assembly");
        int n = Modules++;
        return (_module.DefineType(n == 0 ? WasmCompiler.StateTypeName : $"{WasmCompiler.StateTypeName}{n}", attributes),
            _module.DefineType($"Wasm.F{n}", attributes));
    }
}

/// <summary>
/// A module compiled by <see cref="WasmCompiler.CompileLinked"/>: the exported function, its canonical type ID in the
/// host's registry, and what keeps the collectible assembly loaded.
/// </summary>
public sealed class LinkedModule(MethodInfo function, int canonicalTypeId, FuncType type, object[] keepAlive, MethodInfo[] methods)
{
    public MethodInfo Function { get; } = function;

    /// <summary>
    /// The function's entry point, for the host's function table (call_indirect uses calli). Read it after
    /// <see cref="Prepare"/>: for a method with code the runtime gives the code's own address, for one without it a
    /// stub that jumps to the code once there is some, and every entry through the stub pays a second indirect jump.
    /// Both stay valid while the assembly is loaded.
    /// </summary>
    public nint EntryPoint => Function.MethodHandle.GetFunctionPointer();

    public int CanonicalTypeId { get; } = canonicalTypeId;

    public FuncType Type { get; } = type;

    /// <summary>Hold this while the entry point is installed; drop it to let the code be unloaded.</summary>
    public object[] KeepAlive { get; } = keepAlive;

    /// <summary>The size of the generated IL, all functions together (bytes).</summary>
    public int ILSize { get; init; }

    public int FunctionCount { get; init; }

    /// <summary>Blocks and loops of huge functions compiled into methods of their own (<see cref="FunctionSplitOptions"/>).</summary>
    public int SplitRegions { get; init; }

    /// <summary>The tail calls in the code (return_call and return_call_indirect): how kwemu's modules enter one another.</summary>
    public int TailCalls { get; init; }

    /// <summary>The locals compiled as the memory they mirror (kwemu's guest registers; registerHomes of <see cref="WasmCompiler.CompileLinked"/>).</summary>
    public int RegistersInMemory { get; init; }

    /// <summary>The split planner's estimate of the largest function's IL, whole.</summary>
    public ILCost Estimated { get; init; }

    /// <summary>
    /// The IL of the module's largest method (a function, or a region split off one), measured: with a
    /// <see cref="ILCost.Load"/> above 1 the JIT compiles that method without optimizing it.
    /// </summary>
    public ILCost Measured { get; init; }

    /// <summary>How many times the module was compiled: more than once when a method came out past the JIT's limits and the split was planned again.</summary>
    public int Attempts { get; init; } = 1;

    /// <summary>The module's methods (its functions and the regions split off them), in the order <see cref="Prepare"/> compiles them.</summary>
    public IReadOnlyList<MethodInfo> Methods => methods;

    /// <summary>Compiles the code now, the regions split off the functions too (a method is compiled at its first call otherwise).</summary>
    public void Prepare()
    {
        foreach (var method in methods) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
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

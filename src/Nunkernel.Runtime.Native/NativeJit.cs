using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Native;

/// <summary>A module compiled to machine code (see <see cref="NativeJit.Compile"/>).</summary>
/// <param name="Entry">The entry point (the native ABI of <see cref="NativeRuntime"/>).</param>
/// <param name="Chain">The entry of a tail call from another native module (the parameters in the frame's header).</param>
/// <param name="CodeSize">Bytes of machine code.</param>
/// <param name="Calls">Its call_indirect instructions (each a return to the trampoline and a resume).</param>
/// <param name="TailCalls">Its return_call_indirect instructions.</param>
/// <param name="LocalsInRegisters">Locals that live in machine registers.</param>
/// <param name="Simd">It uses SIMD instructions.</param>
public sealed record NativeModule(nint Entry, nint Chain, int CodeSize, int Calls, int TailCalls, int LocalsInRegisters, bool Simd)
{
    /// <summary>The machine code, kept for <see cref="NativeJit"/>'s map (diagnostics) only.</summary>
    internal byte[]? Code { get; init; }

    /// <summary>Statistics: locals that stay in kwemu's register file.</summary>
    public int RegistersInMemory { get; init; }

    /// <summary>The code's entry counter (see <see cref="NativeJit.Compile"/>), or 0.</summary>
    public nint Counter { get; init; }

    /// <summary>How many times the code has been entered so far (chained entries included).</summary>
    public unsafe long Entries => Counter == 0 ? 0 : Volatile.Read(ref *(long*)Counter);
}

/// <summary>
/// kwemu's JIT modules compiled straight to x64 machine code, for one kernel instance (its memory and function
/// table), shared by the hosts of its CPUs.
/// </summary>
/// <remarks>
/// A module is compiled by <see cref="X64Compiler"/> in one pass, in well under a millisecond, so it can be compiled
/// on the kernel's thread inside kw_host_jit_compile. Its code is entered from a trampoline of the slot (managed code
/// that calls it without a GC transition, see <see cref="NativeRuntime"/>), which goes into the kernel's function
/// table in place of the slot's stub: compiled kernel code and other modules call it like any function.
/// <para>
/// Per table entry the JIT keeps a record of 16 bytes: the native entry point and chained entry of the code installed
/// there, or zeros. A native module's tail call reads the target's record and jumps straight to its chained entry, in
/// the same frame; a slot without native code (a stub, a module compiled to CIL) is called by the trampoline.
/// </para>
/// <para>
/// Machine code is never freed (a parked kernel task may return into it): this is a spike. The trampolines are made
/// once per slot and stay.
/// </para>
/// </remarks>
public sealed unsafe class NativeJit
{
    private static readonly ConditionalWeakTable<FunctionTable, NativeJit> s_jits = new();
    private static readonly MethodInfo s_run = typeof(NativeRuntime).GetMethod(nameof(NativeRuntime.Run))!;
    private static readonly Lock s_emitLock = new();
    private static ModuleBuilder? s_module;
    private static int s_types;

    /// <summary>
    /// Whether this process can run native modules: x64 Linux (the System V calling convention), with the instruction
    /// sets the compiler emits (SSE4.1, SSSE3, POPCNT, LZCNT, TZCNT).
    /// </summary>
    public static bool IsSupported { get; } = RuntimeInformation.ProcessArchitecture == Architecture.X64 && OperatingSystem.IsLinux()
        && Sse41.IsSupported && Ssse3.IsSupported && Popcnt.IsSupported && Lzcnt.IsSupported && Bmi1.IsSupported;

    private readonly WasmInstance _instance;
    private readonly long* _records;
    private readonly nint[] _trampolines;
    private readonly NativeTarget _target;

    private NativeJit(WasmInstance instance)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("native modules need x64 Linux with SSE4.1, SSSE3, POPCNT, LZCNT and BMI1");
        if (!instance.Compiled.GuardedMemory || !instance.Memory.IsGuarded) throw new NotSupportedException("native modules need a guarded memory");
        _instance = instance;
        var table = instance.Table;
        _records = (long*)NativeMemory.AllocZeroed((nuint)table.Length * 16); // never freed, like the code that reads it
        _trampolines = new nint[table.Length];
        _target = new NativeTarget
        {
            MemoryBase = (nint)instance.Memory.Pointer,
            MemoryPages = (long)instance.Memory.Pages,
            Table = table.Address,
            TableLength = table.Length,
            Records = (nint)_records,
            TypeId = instance.Compiled.TypeRegistry.GetId,
        };
    }

    /// <summary>The native JIT of a kernel instance (one for all its CPUs' hosts: they share its table).</summary>
    public static NativeJit For(WasmInstance instance) => s_jits.GetValue(instance.Table, _ => new NativeJit(instance));

    /// <summary>Compiler options (to compare).</summary>
    internal X64CompilerOptions Options { get; set; } = X64CompilerOptions.Parse(Environment.GetEnvironmentVariable("NUNKERNEL_JIT_NATIVE_OPTS"));

    /// <summary>
    /// Compiles a module of kwemu's (imports env.memory and env.table, exports f(x, cpu, irqp, jl)). Throws
    /// <see cref="NotSupportedException"/> for a module the native compiler does not handle; the caller compiles it to
    /// CIL instead.
    /// </summary>
    /// <param name="countEntries">The code counts its entries (<see cref="NativeModule.Entries"/>), for a host that promotes the hot ones.</param>
    public NativeModule Compile(WasmModule module, bool countEntries = false)
    {
        if (module.ImportedFunctionCount != 0 || module.Globals.Count != 0 || module.ImportedGlobalCount != 0
            || module.Data.Count != 0 || module.Elements.Count != 0 || module.StartFunction is not null || module.Bodies.Count != 1
            || module.ImportedMemoryCount != 1 || module.ImportedTableCount != 1 || module.Memories.Count != 0 || module.Tables.Count != 0)
            throw new NotSupportedException("the native compiler takes only kwemu's modules: one function, the kernel's memory and table");
        var f = module.Exports.FirstOrDefault(e => e.Name == "f" && e.Kind == ExternalKind.Function)
            ?? throw new NotSupportedException("the module exports no function f");
        nint counter = countEntries ? AllocateCounter() : 0;
        var compiler = new X64Compiler(module, f.Index, _target, counter != 0 ? Options with { EntryCounter = counter } : Options);
        byte[] code = compiler.Compile();
        nint entry = ExecutableMemory.Allocate(code);
        return new NativeModule(entry, entry + compiler.ChainOffset, code.Length, compiler.Calls, compiler.TailCalls,
            compiler.LocalsInRegisters, compiler.UsesSimd)
        { Code = s_mapDirectory is not null ? code : null, RegistersInMemory = compiler.RegistersInMemory, Counter = counter };
    }

    // Entry counters: cells of 8 bytes in blocks that are never freed, like the code that increments them (and apart
    // from it: a store into a line of code that runs would cost a pipeline flush)
    private static readonly Lock s_counterLock = new();
    private static long* s_nextCounter, s_endCounter;

    private static nint AllocateCounter()
    {
        lock (s_counterLock)
        {
            if (s_nextCounter == s_endCounter)
            {
                const int Cells = 8192;
                s_nextCounter = (long*)NativeMemory.AllocZeroed(Cells * sizeof(long));
                s_endCounter = s_nextCounter + Cells;
            }
            return (nint)s_nextCounter++;
        }
    }

    /// <summary>
    /// Installs a module in a slot: its record, then the slot's trampoline in the table (a pointer-sized store, so a
    /// thread that enters the slot meanwhile sees the old function or the new one). The slot's type must be f's.
    /// </summary>
    public void Install(int slot, NativeModule module)
    {
        if (_instance.Compiled.TypeRegistry.GetId(new FuncType([ValType.I64, ValType.I64, ValType.I64, ValType.I64], [ValType.I64])) != _instance.Table.TypeId(slot))
            throw new InvalidOperationException($"slot {slot} has another type than (i64, i64, i64, i64) -> i64");
        nint trampoline = Trampoline(slot);
        if (s_mapDirectory is not null && module.Code is { } code) Map(slot, module, code);
        Volatile.Write(ref _records[2 * slot], module.Entry);
        Volatile.Write(ref _records[2 * slot + 1], module.Chain);
        Volatile.Write(ref _instance.Table[slot], trampoline);
    }

    /// <summary>Forgets the slot's native code; the caller has put another function into the table entry first.</summary>
    public void Uninstall(int slot)
    {
        Volatile.Write(ref _records[2 * slot + 1], 0);
        Volatile.Write(ref _records[2 * slot], 0);
    }

    /// <summary>The slot's native code, if any (its entry point).</summary>
    public nint Installed(int slot) => (nint)_records[2 * slot];

    // Diagnostics (NUNKERNEL_JIT_NATIVE_MAP=directory): a perf map of the native code (/tmp/perf-native-PID.map, in
    // the format of the runtime's /tmp/perf-PID.map) and its bytes, a file per module named after its address
    private static readonly string? s_mapDirectory = Environment.GetEnvironmentVariable("NUNKERNEL_JIT_NATIVE_MAP") is { Length: > 0 } d
        ? Directory.CreateDirectory(d).FullName : null;
    private static int s_mapped;

    private static void Map(int slot, NativeModule module, byte[] code)
    {
        lock (s_emitLock)
        {
            int n = ++s_mapped;
            File.AppendAllText($"/tmp/perf-native-{Environment.ProcessId}.map", $"{module.Entry:x} {code.Length:x} native:{n}:slot{slot}\n");
            File.WriteAllBytes(Path.Combine(s_mapDirectory!, $"{n}.bin"), code);
        }
    }

    /// <summary>Bytes of machine code of all instances so far.</summary>
    public static long CodeBytes => ExecutableMemory.Used;

    /// <summary>
    /// The slot's trampoline: <c>long Enter(long, long, long, long)</c>, which enters the native code its record
    /// names with a frame buffer of its own (see <see cref="NativeRuntime.Run"/>). Compiled with full optimization at
    /// once (no tiering: the native call must be inlined into it).
    /// </summary>
    private nint Trampoline(int slot)
    {
        if (_trampolines[slot] is not 0 and var existing) return existing;
        lock (s_emitLock)
        {
            if (_trampolines[slot] != 0) return _trampolines[slot];
            s_module ??= AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Nunkernel.NativeTrampolines"), AssemblyBuilderAccess.Run)
                .DefineDynamicModule("Nunkernel.NativeTrampolines");
            var type = s_module.DefineType($"Slot{++s_types}", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            var method = type.DefineMethod("Enter", MethodAttributes.Public | MethodAttributes.Static, typeof(long), [typeof(long), typeof(long), typeof(long), typeof(long)]);
            method.InitLocals = false;
            method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
            var il = method.GetILGenerator();
            var frame = il.DeclareLocal(typeof(NativeRuntime.FrameBuffer));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloca, frame);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Ldc_I8, (long)(_records + 2 * slot));
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Ldind_I);
            il.Emit(OpCodes.Call, s_run);
            il.Emit(OpCodes.Ret);
            var enter = type.CreateType().GetMethod("Enter")!;
            RuntimeHelpers.PrepareMethod(enter.MethodHandle);
            return _trampolines[slot] = enter.MethodHandle.GetFunctionPointer();
        }
    }
}

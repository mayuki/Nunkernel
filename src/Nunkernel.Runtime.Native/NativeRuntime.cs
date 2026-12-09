using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Runtime.Native;

/// <summary>
/// How managed code enters native code and what native code asks of it in return.
/// </summary>
/// <remarks>
/// A native function is entered from a managed trampoline (one per table slot, see <see cref="NativeJit"/>) through
/// an unmanaged call without a GC transition (<c>SuppressGCTransition</c>): the thread stays in cooperative mode, so
/// entering costs a call and nothing more. In exchange native code never calls managed code. Where the Wasm calls a
/// function of the kernel (call_indirect), the native code saves its state into the frame and returns to the
/// trampoline with <see cref="StatusCall"/>; the trampoline makes the call as managed code (exceptions, GC and task
/// switches work as everywhere else) and resumes the native code through <see cref="ResumeStub"/>. No native frame
/// is ever on the stack while managed code runs.
/// <para>
/// The native code's frame (its locals, what it spills and the header below) is a buffer in the trampoline's own
/// frame (<see cref="FrameBuffer"/>), so that it outlives the returns for calls. Native modules that enter one
/// another by tail calls (chaining) share it.
/// </para>
/// </remarks>
public static unsafe class NativeRuntime
{
    // The frame's header, at the frame's address (rbp in native code)
    internal const int FrameTarget = 0;      // the function to call (StatusCall, StatusTailCall)
    internal const int FrameResume = 8;      // where to resume after a call
    internal const int FrameInfo = 16;       // the trap (StatusTrap)
    internal const int FrameMemBase = 24;    // the memory's base, for the resume stub
    internal const int FrameCallArgs = 32;   // 4 arguments of a call
    internal const int FrameParams = 64;     // 4 parameters: their homes, and the arguments of a tail call
    internal const int FrameLocals = 96;     // the locals and spill slots of the code

    /// <summary>The size of a native frame: a module whose frame would be larger is not compiled.</summary>
    public const int FrameSize = 3072;

    internal const int StatusReturn = 0, StatusCall = 1, StatusTailCall = 2, StatusTrap = 3;

    internal const int TrapUnreachable = 1, TrapIndirectCall = 2, TrapDivideByZero = 3, TrapOverflow = 4, TrapConversion = 5;

    /// <summary>The native code's frame, a local of the trampoline (its address is passed to the native code).</summary>
    [InlineArray(FrameSize / 8)]
    public struct FrameBuffer
    {
        private long _element;
    }

    /// <summary>What a native function returns: rax and rdx.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public long Value;
        public long Status;
    }

    private static readonly Lazy<nint> s_resumeStub = new(BuildResumeStub);

    /// <summary>
    /// Diagnostics (NUNKERNEL_JIT_NATIVE_COUNT set): counters that native code and the trampolines increment: entries
    /// from managed code, chained entries, calls, tail calls into managed code, and resumes.
    /// </summary>
    public static readonly bool Counting = Environment.GetEnvironmentVariable("NUNKERNEL_JIT_NATIVE_COUNT") is not null;
    internal static readonly long* Counters = (long*)NativeMemory.AllocZeroed(8 * sizeof(long));
    internal static nint CounterAddress(int counter) => (nint)(Counters + counter);
    internal const int CountEntries = 0, CountChained = 1, CountCalls = 2, CountManagedTailCalls = 3;

    /// <summary>The counters (see <see cref="Counting"/>).</summary>
    public static (long Entries, long Chained, long Calls, long ManagedTailCalls) Counts
        => (Counters[CountEntries], Counters[CountChained], Counters[CountCalls], Counters[CountManagedTailCalls]);

    /// <summary>
    /// The stub that resumes native code after a call: (frame, result) like an entry, the callee-saved registers
    /// pushed as an entry pushes them, then a jump to the frame's resume address with the result in rax.
    /// </summary>
    internal static nint ResumeStub => s_resumeStub.Value;

    /// <summary>Enters native code (the body of every trampoline).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Run(long a0, long a1, long a2, long a3, byte* frame, nint entry)
    {
        var r = ((delegate* unmanaged[SuppressGCTransition]<long, long, long, long, byte*, Result>)entry)(a0, a1, a2, a3, frame);
        return r.Status == StatusReturn ? r.Value : Continue(r, frame);
    }

    /// <summary>What the native code asked for: calls (resuming it afterwards), a tail call into managed code, or a trap.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Continue(Result r, byte* frame)
    {
        long* f = (long*)frame;
        while (true)
        {
            switch (r.Status)
            {
                case StatusReturn:
                    return r.Value;
                case StatusCall:
                    {
                        if (Counting) Counters[CountCalls]++;
                        long value = ((delegate*<long, long, long, long, long>)f[FrameTarget / 8])(
                            f[FrameCallArgs / 8], f[FrameCallArgs / 8 + 1], f[FrameCallArgs / 8 + 2], f[FrameCallArgs / 8 + 3]);
                        r = ((delegate* unmanaged[SuppressGCTransition]<byte*, long, Result>)ResumeStub)(frame, value);
                        break;
                    }
                case StatusTailCall:
                    if (Counting) Counters[CountManagedTailCalls]++;
                    // Into a slot without native code (a stub, or a module compiled to CIL): a call, which keeps this
                    // frame until it returns (kwemu's chains are bounded by its budget)
                    return ((delegate*<long, long, long, long, long>)f[FrameTarget / 8])(
                        f[FrameParams / 8], f[FrameParams / 8 + 1], f[FrameParams / 8 + 2], f[FrameParams / 8 + 3]);
                case StatusTrap:
                    throw Trap((int)f[FrameInfo / 8]);
                default:
                    throw new InvalidOperationException($"native code returned status {r.Status}");
            }
        }
    }

    private static WasmTrapException Trap(int info) => new((info & 0xFF) switch
    {
        TrapUnreachable => "unreachable executed",
        TrapIndirectCall => $"indirect call to table index {info >> 8}: undefined element, or a function of another type",
        TrapDivideByZero => "integer divide by zero",
        TrapOverflow => "integer overflow",
        TrapConversion => "invalid conversion to integer",
        _ => $"trap {info}",
    });

    private static nint BuildResumeStub()
    {
        var a = new X64Assembler(64);
        EmitPushes(a);
        a.Mov(Reg.Rbp, Reg.Rdi);
        a.Mov(Reg.Rax, Reg.Rsi);
        a.Load(Reg.R15, new Mem(Reg.Rbp, FrameMemBase), 8);
        a.JmpMem(new Mem(Reg.Rbp, FrameResume));
        return ExecutableMemory.Allocate(a.Code);
    }

    /// <summary>The callee-saved registers native code uses, pushed at every entry (and popped at every exit, in reverse).</summary>
    internal static ReadOnlySpan<Reg> SavedRegisters => [Reg.Rbp, Reg.Rbx, Reg.R12, Reg.R13, Reg.R14, Reg.R15];

    internal static void EmitPushes(X64Assembler a)
    {
        foreach (var r in SavedRegisters) a.Push(r);
    }

    internal static void EmitPopsAndReturn(X64Assembler a)
    {
        var saved = SavedRegisters;
        for (int i = saved.Length - 1; i >= 0; i--) a.Pop(saved[i]);
        a.Ret();
    }
}

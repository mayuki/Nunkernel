// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu;

/// <summary>
/// An arm64 CPU for the arm64 back end's code where the process's own CPU is another: Unicorn (libunicorn.so.2,
/// which must be on the library path), given the process's memory at its own addresses, so that the code, the
/// engine's state, the register file and the guest's pages are for it where they are for the engine. It is for
/// testing the back end without an arm64 machine (<see cref="CpuEngineOptions.HostArchitecture"/>): every
/// instruction of generated code is then emulated, at a hundredth of the speed.
/// </summary>
internal sealed unsafe partial class Arm64Emulated : IDisposable
{
    private const string Unicorn = "libunicorn.so.2";
    private const int X0 = 199, X30 = 2, Sp = 4, Pc = 260;
    private const int StackBytes = 1 << 18;
    // Guest memory is given in pieces of this size around each page that the engine comes to know: the emulator
    // takes a while for every piece, and a guest's pages lie together
    private const long ChunkBytes = 2 << 20;

    private readonly nint _uc;
    private readonly byte* _stack;
    private readonly List<(ulong Start, ulong End)> _mapped = [];
    private ulong _lastChunk = ulong.MaxValue;

    /// <summary>The lowest address of the emulated CPU's stack that guest calls may push to.</summary>
    public nuint StackFloor => (nuint)_stack + (1 << 14);

    /// <summary>Whether there is a Unicorn to load.</summary>
    public static bool IsAvailable { get; } = OperatingSystem.IsLinux() && NativeLibrary.TryLoad(Unicorn, typeof(Arm64Emulated).Assembly, null, out _);

    public Arm64Emulated()
    {
        Check(uc_open(2, 0, out _uc), "uc_open");
        Check(uc_ctl(_uc, 7 | 1 << 26 | 1 << 30, 3), "the CPU model"); // the model with every extension
        // The stack of the code that enters generated code, with a page above it where that code returns to
        _stack = (byte*)NativeMemory.AlignedAlloc(StackBytes + 4096, 4096);
        Map(_stack, StackBytes + 4096);
        Interlocked.Increment(ref s_live);
    }

    /// <summary>Gives the emulated CPU this memory of the process, at its own address; what it has already is left as it is.</summary>
    public void Map(byte* address, nuint size)
    {
        ulong start = (ulong)address & ~0xFFFUL, end = ((ulong)address + size + 0xFFF) & ~0xFFFUL;
        // The parts of [start, end) that are not mapped yet
        for (int i = 0; i < _mapped.Count && start < end; i++)
        {
            var (s, e) = _mapped[i];
            if (e <= start) continue;
            if (s >= end) break;
            if (s > start) Add(start, s);
            start = Math.Max(start, e);
        }
        if (start < end) Add(start, end);

        void Add(ulong from, ulong to)
        {
            Check(uc_mem_map_ptr(_uc, from, to - from, 7, (void*)from), $"uc_mem_map_ptr of {from:x} to {to:x}");
            int at = 0;
            while (at < _mapped.Count && _mapped[at].Start < from) at++;
            _mapped.Insert(at, (from, to));
        }
    }

    /// <summary>A page of the guest's memory that generated code may come to access.</summary>
    public void Touch(byte* page)
    {
        ulong chunk = (ulong)page & ~(ulong)(ChunkBytes - 1);
        if (chunk == _lastChunk) return;
        _lastChunk = chunk;
        Map((byte*)chunk, (nuint)ChunkBytes);
    }

    // One emulated CPU runs at a time. The emulator makes an atomic instruction of several steps of the host's, as
    // it may for the one CPU it emulates: between the engines of several guest CPUs, each with an emulator of its
    // own on the same memory, such an instruction is atomic only if no other emulator runs meanwhile. They take
    // turns in the order they ask, each for so many instructions: a guest CPU may stay in generated code for as
    // long as another does not do its part. (The emulator counts instructions only where it is asked to, which
    // slows it: so only while there is more than one.)
    private const int TurnInstructions = 20000;
    private static readonly object s_gate = new();
    private static long s_asked, s_served;
    private static int s_live;

    private static void Enter()
    {
        lock (s_gate)
        {
            long mine = s_asked++;
            while (s_served != mine) Monitor.Wait(s_gate);
        }
    }

    private static void Leave()
    {
        lock (s_gate)
        {
            s_served++;
            Monitor.PulseAll(s_gate);
        }
    }

    /// <summary>Runs the function at entry with four arguments, as the arm64 calling convention has them, and gives its result.</summary>
    public int Call(byte* entry, byte* x0, byte* x1, byte* x2, byte* x3)
    {
        Enter();
        try
        {
            return CallAlone(entry, x0, x1, x2, x3);
        }
        finally
        {
            Leave();
        }
    }

    private int CallAlone(byte* entry, byte* x0, byte* x1, byte* x2, byte* x3)
    {
        ulong back = (ulong)_stack + StackBytes, top = back - 64;
        ulong* arguments = stackalloc ulong[4] { (ulong)x0, (ulong)x1, (ulong)x2, (ulong)x3 };
        for (int i = 0; i < 4; i++) Check(uc_reg_write(_uc, X0 + i, &arguments[i]), "uc_reg_write");
        Check(uc_reg_write(_uc, X30, &back), "uc_reg_write");
        Check(uc_reg_write(_uc, Sp, &top), "uc_reg_write");
        // An emulated CPU has no caller that would miss a register. So what the calling convention has a function
        // keep is given values that are looked for afterwards: X19 to X29, D8 to D15, FPCR (set to round upwards,
        // so that generated code must put the guest's in its place, and this one back), and X18, which is the
        // platform's on Windows and macOS and must never be written.
        ulong value = 0;
        for (int i = 0; i < KeptCount; i++)
        {
            value = Kept(i);
            Check(uc_reg_write(_uc, KeptId(i), &value), "uc_reg_write");
        }
        ulong pc = (ulong)entry;
        int error;
        while (true)
        {
            error = uc_emu_start(_uc, pc, back, 0, Volatile.Read(ref s_live) > 1 ? (nuint)TurnInstructions : 0);
            if (error != 0) break;
            Check(uc_reg_read(_uc, Pc, &pc), "uc_reg_read");
            if (pc == back) break;
            // The turn is over: on from here after the others'
            Leave();
            Enter();
        }
        if (error != 0)
        {
            uc_reg_read(_uc, Pc, &pc);
            uint word = 0;
            uc_mem_read(_uc, pc, &word, 4);
            // (the engine's own registers say most of what went wrong: X16, X17, X24 and X30)
            ulong s0, s1, s2, s3;
            uc_reg_read(_uc, X0 + 16, &s0); uc_reg_read(_uc, X0 + 17, &s1); uc_reg_read(_uc, X0 + 24, &s2); uc_reg_read(_uc, X30, &s3);
            throw new InvalidOperationException($"the emulated arm64 CPU stopped with Unicorn's error {error} at {pc:x} ({word:x8}); x16 {s0:x}, x17 {s1:x}, x24 {s2:x}, x30 {s3:x}; " +
                $"mapped: {string.Join(", ", _mapped.Select(m => $"{m.Start:x}-{m.End:x}"))}");
        }
        for (int i = 0; i < KeptCount; i++)
        {
            value = 0; // (FPCR is read as four bytes)
            Check(uc_reg_read(_uc, KeptId(i), &value), "uc_reg_read");
            if (value != Kept(i))
                throw new InvalidOperationException($"generated code came back with {KeptName(i)} changed ({value:x} for {Kept(i):x}), which the arm64 calling convention has it keep");
        }
        Check(uc_reg_read(_uc, Sp, &value), "uc_reg_read");
        if (value != top) throw new InvalidOperationException($"generated code came back with SP at {value:x}, not {top:x}");
        ulong result;
        Check(uc_reg_read(_uc, X0, &result), "uc_reg_read");
        return (int)result;
    }

    // X18, X19 to X28, X29, D8 to D15, FPCR
    private const int KeptCount = 21, D0 = 40, FpcrId = 291;
    private static int KeptId(int i) => i < 11 ? X0 + 18 + i : i == 11 ? 1 : i < 20 ? D0 + 8 + (i - 12) : FpcrId;
    private static string KeptName(int i) => i < 11 ? $"X{18 + i}" : i == 11 ? "X29" : i < 20 ? $"D{8 + (i - 12)}" : "FPCR";
    private static ulong Kept(int i) => i == 20 ? 0x00400000UL : 0x1818181818181800UL + (ulong)i * 0x0101010101010101UL;

    /// <summary>Instructions in [from, to) are new or changed: what the emulator made of them before is dropped.</summary>
    public void CodeWritten(byte* from, byte* to) => Check(uc_ctl(_uc, 9 | 2 << 26 | 1 << 30, (ulong)from, (ulong)to), "uc_ctl");

    public void Dispose()
    {
        Interlocked.Decrement(ref s_live);
        uc_close(_uc);
        NativeMemory.AlignedFree(_stack);
    }

    private static void Check(int error, string what)
    {
        if (error != 0) throw new InvalidOperationException($"Unicorn: {what} failed with error {error}");
    }

    [LibraryImport(Unicorn)] private static partial int uc_open(int arch, int mode, out nint uc);
    [LibraryImport(Unicorn)] private static partial int uc_close(nint uc);
    [LibraryImport(Unicorn)] private static partial int uc_ctl(nint uc, int control, int value);
    [LibraryImport(Unicorn)] private static partial int uc_ctl(nint uc, int control, ulong begin, ulong end);
    [LibraryImport(Unicorn)] private static partial int uc_mem_map_ptr(nint uc, ulong address, ulong size, uint perms, void* memory);
    [LibraryImport(Unicorn)] private static partial int uc_mem_read(nint uc, ulong address, void* bytes, ulong size);
    [LibraryImport(Unicorn)] private static partial int uc_reg_read(nint uc, int id, void* value);
    [LibraryImport(Unicorn)] private static partial int uc_reg_write(nint uc, int id, void* value);
    [LibraryImport(Unicorn)] private static partial int uc_emu_start(nint uc, ulong begin, ulong until, ulong timeout, nuint count);
}

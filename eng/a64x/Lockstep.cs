using System.Runtime.InteropServices;
using Nunkernel.GuestCpu;

namespace A64x;

/// <summary>Unicorn beside the translator: after every block both must have the same registers.</summary>
internal sealed unsafe partial class Lockstep
{
    private const int X0 = 199, X29 = 1, X30 = 2, Sp = 4, Pc = 260, Nzcv = 3;
    private readonly CpuEngine _e;
    private readonly ulong* _x;
    private readonly byte* _mem;
    private readonly nint _uc;
    private ulong _pc;
    private long _blocks, _insns;
    private readonly (ulong Start, ulong End)[] _ranges;

    public Lockstep(CpuEngine e, ulong* x, byte* mem, ulong lo, ulong hi, ulong stackLo, ulong stackHi, ulong sp, ulong entry)
    {
        _e = e; _x = x; _mem = mem;
        Check(uc_open(2, 0, out _uc));
        _ranges = [(lo, hi), (stackLo, stackHi)];
        foreach (var (start, end) in _ranges)
        {
            Check(uc_mem_map(_uc, start, end - start, 7));
            Check(uc_mem_write(_uc, start, mem + start, end - start));
        }
        Check(uc_reg_write(_uc, Sp, &sp));
        ulong zero = 0;
        Check(uc_reg_write(_uc, Nzcv, &zero));
        _pc = entry;
    }

    private static int RegId(int g) => g < 29 ? X0 + g : g == 29 ? X29 : g == 30 ? X30 : Sp;

    public void Step(long count, bool syscall)
    {
        if (count > 0)
        {
            Check(uc_emu_start(_uc, _pc, ulong.MaxValue, 0, (nuint)count));
            ulong pc; Check(uc_reg_read(_uc, Pc, &pc)); _pc = pc;
        }
        _blocks++; _insns += count;
        if (syscall) return;
        Compare();
    }

    public void AfterSyscall(ulong timespec)
    {
        // The engine has run the SVC and its effects; give Unicorn the same.
        ulong x0 = _x[0];
        Check(uc_reg_write(_uc, X0, &x0));
        if (timespec != 0) Check(uc_mem_write(_uc, timespec, _mem + timespec, 16));
        _pc += 4; _insns++;
        Compare();
        foreach (var (start, end) in _ranges)
        {
            byte[] theirs = new byte[end - start];
            fixed (byte* t = theirs) Check(uc_mem_read(_uc, start, t, end - start));
            var ours = new ReadOnlySpan<byte>(_mem + start, theirs.Length);
            int at = ours.CommonPrefixLength(theirs);
            if (at != theirs.Length) throw new InvalidOperationException($"memory differs at {start + (ulong)at:x} after {_insns:N0} instructions");
        }
    }

    private void Compare()
    {
        string? diff = null;
        for (int g = 0; g < 32; g++)
        {
            ulong v; Check(uc_reg_read(_uc, RegId(g), &v));
            if (v != _x[g]) diff += $"  {(g == 31 ? "sp" : "x" + g)}: {_x[g]:x16}, Unicorn {v:x16}\n";
        }
        ulong nzcv; Check(uc_reg_read(_uc, Nzcv, &nzcv));
        uint ours = CpuEngine.NzcvFromFlags(_e.Flags) >> 28;
        if ((uint)(nzcv >> 28) != ours) diff += $"  nzcv: {ours:x}, Unicorn {nzcv >> 28:x}\n";
        if (_pc != _x[32]) diff += $"  pc: {_x[32]:x}, Unicorn {_pc:x}\n";
        if (diff != null) throw new InvalidOperationException($"after block {_blocks:N0} ({_insns:N0} instructions), now at {_x[32]:x}:\n{diff}");
    }

    private static void Check(int err) { if (err != 0) throw new InvalidOperationException($"Unicorn error {err}"); }

    [LibraryImport("libunicorn.so.2")] private static partial int uc_open(int arch, int mode, out nint uc);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_map(nint uc, ulong address, ulong size, uint perms);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_write(nint uc, ulong address, byte* bytes, ulong size);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_read(nint uc, ulong address, byte* bytes, ulong size);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_reg_write(nint uc, int regid, void* value);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_reg_read(nint uc, int regid, void* value);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_emu_start(nint uc, ulong begin, ulong until, ulong timeout, nuint count);
}

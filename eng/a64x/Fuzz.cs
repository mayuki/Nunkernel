using System.Runtime.InteropServices;
using Nunkernel.GuestCpu;

namespace A64x;

/// <summary>
/// Instructions one at a time (and in short runs) against Unicorn: random registers and memory, the same in both, and
/// after the instructions that the engine ran as machine code everything must be the same again. What the engine
/// leaves to the interpreter is not run at all; the count of those says how much of a set of words is covered.
/// </summary>
internal sealed unsafe partial class Fuzz : IGuestPages, IDisposable
{
    private const ulong CodeBase = 0x10000, CodeSize = 0x40000, DataBase = 0x100000, DataSize = 0x20000, MemSize = 0x200000;
    private const int RegsSize = 800, OffNzcv = 264, OffFpcr = 268, OffFpsr = 272, OffTpidr = 280, OffV = 288;
    private const uint Udf = 0, Clrex = 0xD503305F;

    private readonly byte* _mem = (byte*)NativeMemory.AlignedAlloc((nuint)MemSize, 4096);
    private readonly byte* _ours = (byte*)NativeMemory.AlignedAlloc(RegsSize, 16), _theirs = (byte*)NativeMemory.AlignedAlloc(RegsSize, 16), _start = (byte*)NativeMemory.AlignedAlloc(RegsSize, 16);
    private readonly byte* _theirData = (byte*)NativeMemory.Alloc((nuint)DataSize);
    private readonly int* _ids = (int*)NativeMemory.Alloc(72 * sizeof(int));
    private readonly void** _vals = (void**)NativeMemory.Alloc((nuint)(72 * sizeof(void*)));
    private readonly int _regCount;
    private readonly Random _rng;
    private readonly bool _lazyFlags, _fpsr, _fixedOffset;
    private readonly bool _single = Environment.GetEnvironmentVariable("FUZZ_SINGLE") is not null;
    private readonly string? _show = Environment.GetEnvironmentVariable("FUZZ_SHOW");
    private readonly bool _simd = Environment.GetEnvironmentVariable("FUZZ_SIMD") is not null;
    private readonly int[] _mapped;
    private readonly uint[]? _words;
    private readonly Dictionary<uint, (long Count, string First)> _mismatches = [];
    private readonly Dictionary<uint, long> _notNative = [];
    private long _tests, _native, _skipped, _handedBack, _bad, _instructions;

    public Fuzz(int seed, uint[]? words, bool lazyFlags, bool fpsr, bool fixedOffset, int[] mapped)
    {
        _rng = new Random(seed); _words = words; _lazyFlags = lazyFlags; _fpsr = fpsr; _fixedOffset = fixedOffset; _mapped = mapped;
        int n = 0;
        for (int i = 0; i < 31; i++) Add(i < 29 ? 199 + i : i == 29 ? 1 : 2, 8 * i);
        Add(4, 248); Add(3, OffNzcv); Add(291, OffFpcr); Add(292, OffFpsr); Add(262, OffTpidr);
        for (int i = 0; i < 32; i++) Add(228 + i, OffV + 16 * i);
        Add(260, 256); // pc: read only
        _regCount = n;

        void Add(int id, int at) { _ids[n] = id; _vals[n] = _theirs + at; n++; }
    }

    public byte* ResolveExec(ulong vpage) => vpage << 12 is >= CodeBase and < CodeBase + CodeSize ? _mem + (vpage << 12) : null;

    public byte* ResolveData(ulong vpage, bool write)
    {
        ulong a = vpage << 12;
        if (a is >= DataBase and < DataBase + DataSize) return _mem + a;
        return !write && a is >= CodeBase and < CodeBase + CodeSize ? _mem + a : null;
    }

    // ---- what to run ----

    private static readonly ulong[] s_special =
    [
        0, 1, 2, ulong.MaxValue, 0x80000000, 0x7FFFFFFF, 0xFFFFFFFF, 1UL << 63, (1UL << 63) - 1, 0x100000000, 0xFFFF, 0x8000, 63, 64, 31, 32,
    ];

    private static readonly ulong[] s_double =
    [
        0, 1UL << 63, 0x3FF0000000000000, 0xBFF0000000000000, 0x7FF0000000000000, 0xFFF0000000000000, 0x7FF8000000000000, 0xFFF8000000000000,
        0x7FF0000000000001, 0xFFF4000000000000, 1, 0x000FFFFFFFFFFFFF, 0x0010000000000000, 0x7FEFFFFFFFFFFFFF, 0x4000000000000000,
        0x3FE0000000000000, 0x4059000000000000, 0xC059000000000000, 0x41DFFFFFFFC00000, 0x41E0000000000000, 0x43E0000000000000,
        0xC3E0000000000000, 0x43F0000000000000, 0x3FF8000000000000, 0x4004000000000000, 0xC1E0000000000000, 0x3CA0000000000000,
    ];

    private static readonly uint[] s_single =
    [
        0, 0x80000000, 0x3F800000, 0xBF800000, 0x7F800000, 0xFF800000, 0x7FC00000, 0xFFC00000, 0x7F800001, 0xFFA00000, 1, 0x007FFFFF,
        0x00800000, 0x7F7FFFFF, 0x40000000, 0x3F000000, 0x42C80000, 0xC2C80000, 0x4F000000, 0xCF000000, 0x5F000000, 0xDF000000, 0x4F800000,
        0x3FC00000, 0x40200000,
    ];

    private ulong Pointer()
    {
        ulong p = DataBase + 0x4000 + (ulong)_rng.NextInt64((long)DataSize - 0x8000);
        return _rng.Next(10) switch { < 6 => p & ~15UL, < 8 => p & ~7UL, _ => p };
    }

    private void RandomRegisters()
    {
        ulong* x = (ulong*)_ours;
        new Span<byte>(_ours, RegsSize).Clear();
        int style = _rng.Next(4); // some tests with all registers pointers, some with none
        for (int i = 0; i < 31; i++)
        {
            int k = _rng.Next(100);
            if (style == 0) k = k < 70 ? 0 : k;
            x[i] = k switch
            {
                < 40 => Pointer(),
                < 55 => (ulong)_rng.Next(256),
                < 62 => (ulong)_rng.Next(-64, 64),
                < 72 => s_special[_rng.Next(s_special.Length)],
                < 80 => (uint)_rng.NextInt64(),
                _ => (ulong)_rng.NextInt64(long.MinValue, long.MaxValue),
            };
        }
        x[31] = Pointer() & ~15UL;
        *(uint*)(_ours + OffNzcv) = (uint)_rng.Next(16) << 28;
        *(ulong*)(_ours + OffTpidr) = (ulong)_rng.NextInt64();
        int vstyle = _rng.Next(4);
        for (int i = 0; i < 32; i++)
        {
            ulong* v = (ulong*)(_ours + OffV + 16 * i);
            for (int h = 0; h < 2; h++)
            {
                int k = vstyle == 3 ? _rng.Next(2) : _rng.Next(5);
                v[h] = k switch
                {
                    0 => s_double[_rng.Next(s_double.Length)],
                    1 => s_single[_rng.Next(s_single.Length)] | (ulong)s_single[_rng.Next(s_single.Length)] << 32,
                    2 => BitConverter.DoubleToUInt64Bits((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-40, 70))),
                    3 => BitConverter.SingleToUInt32Bits((float)((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-20, 40))))
                        | (ulong)BitConverter.SingleToUInt32Bits((float)((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-20, 40)))) << 32,
                    _ => (ulong)_rng.NextInt64(long.MinValue, long.MaxValue),
                };
            }
        }
    }

    private uint RandomWord(CpuEngine e)
    {
        for (int tries = 0; ; tries++)
        {
            uint w;
            if (_words is not null)
            {
                w = _words[_rng.Next(_words.Length)];
                // The same instruction with other registers, now and then
                int m = _rng.Next(8);
                if ((m & 4) != 0)
                {
                    if ((m & 1) != 0) w ^= (uint)_rng.Next(32);
                    if ((m & 2) != 0) w ^= (uint)_rng.Next(32) << 5;
                    if (m == 7) w ^= (uint)_rng.Next(32) << 16;
                }
            }
            else
            {
                w = (uint)_rng.NextInt64();
                if (_simd) w |= 0x0E000000; // FP and SIMD only
            }
            // Hints other than NOP are instructions to Unicorn's CPU (pointer authentication)
            if ((w & 0xFFFFF01F) == 0xD503201F && w != 0xD503201F) continue;
            if (Unpredictable(w)) continue;
            if (e.CanTranslate(w) || (_words is not null && tries > 4)) return w;
        }
    }

    /// <summary>What the architecture leaves open (and Unicorn and kwemu may settle differently), and what Unicorn gets wrong.</summary>
    private static bool Unpredictable(uint w)
    {
        if ((w & 0xFFFFFFE0) == 0xD53B0020) return true; // CTR_EL0 is each CPU's own
        if (((w >> 25) & 5) != 4) return false;
        uint cls = (w >> 28) & 3, rn = (w >> 5) & 31, rt = w & 31, rt2 = (w >> 10) & 31;
        bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
        if (cls == 2)
        {
            bool writeBack = ((w >> 23) & 1) != 0;
            if (!vec && writeBack && rn != 31 && (rt == rn || rt2 == rn)) return true;
            return load && rt == rt2;
        }
        if (cls == 3 && ((w >> 24) & 1) == 0 && ((w >> 21) & 1) == 0 && ((w >> 10) & 1) != 0) return !vec && rn != 31 && rt == rn;
        // LDSMAX and LDSMIN of less than 64 bits: Unicorn 2.1 compares the register without its sign
        if (cls == 3 && !vec && (w & 0x3F20EC00) == 0x38204000 && w >> 30 != 3) return true;
        if (cls == 0 && !vec && (w & 0x3F000000) == 0x08000000)
        {
            // Exclusive stores with the status in the base or the data register, CAS likewise
            uint rs = (w >> 16) & 31;
            if (((w >> 23) & 1) == 0 && !load && (rs == rn || rs == rt) && rs != 31) return true;
        }
        return false;
    }

    private static bool Stores(uint w) => ((w >> 25) & 5) == 4 || (w & 0xFFFFFFE0) == 0xD50B7420;
    private static bool LoadExclusive(uint w) => (w & 0x3FE07C00) == 0x08407C00;

    private int MakeTest(CpuEngine e, uint* at, int room)
    {
        int n = _single || _rng.Next(10) < 7 ? 1 : _rng.Next(2, 5);
        if (!_single && _rng.Next(40) == 0 && room > 8)
        {
            // An exclusive pair: load, change, store (sometimes to another place or at another size)
            uint size = (uint)_rng.Next(4), rn = (uint)_rng.Next(32), rt = (uint)_rng.Next(31), rs = (uint)_rng.Next(31), rn2 = _rng.Next(8) == 0 ? (uint)_rng.Next(32) : rn;
            uint size2 = size; // (another size passes in Unicorn and fails in kwemu, whose monitor knows its bytes)
            at[0] = size << 30 | 0x085F7C00 | (uint)_rng.Next(2) << 15 | rn << 5 | rt;
            at[1] = 0x91000400 | rt << 5 | rt;
            at[2] = size2 << 30 | 0x08007C00 | rs << 16 | (uint)_rng.Next(2) << 15 | rn2 << 5 | rt;
            at[3] = Udf;
            return 3;
        }
        n = Math.Min(n, room - 2);
        for (int i = 0; i < n; i++) at[i] = RandomWord(e);
        at[n] = Udf;
        return n;
    }

    // ---- running ----

    public int Run(long count)
    {
        new Span<byte>(_mem, (int)MemSize).Clear();
        _rng.NextBytes(new Span<byte>(_mem + DataBase, (int)DataSize));
        var tests = new List<(ulong Pc, int Count)>();
        while (_tests < count)
        {
            using var e = new CpuEngine(new CpuEngineOptions
            {
                NoChain = true, AlwaysSaveFlags = !_lazyFlags, Mapped = _mapped, // (the software TLB: an access outside the data hands back)
            }, this);
            // A round: the code region filled with tests
            tests.Clear();
            uint* code = (uint*)(_mem + CodeBase);
            int slots = (int)(CodeSize / 4) - 16, used = 0;
            code[slots] = Clrex; code[slots + 1] = Udf;
            while (used < slots - 8 && _tests + tests.Count < count)
            {
                int n = MakeTest(e, code + used, slots - used);
                tests.Add((CodeBase + (ulong)used * 4, n));
                used += n + 1;
            }
            Check(uc_open(2, 0, out nint uc));
            Check(uc_ctl(uc, 7 | 1 << 26 | 1 << 30, 3)); // the CPU model with everything
            Check(uc_mem_map(uc, CodeBase, CodeSize, 5));
            Check(uc_mem_write(uc, CodeBase, _mem + CodeBase, CodeSize));
            Check(uc_mem_map(uc, DataBase, DataSize, 3));
            Check(uc_mem_write(uc, DataBase, _mem + DataBase, DataSize));
            foreach (var (pc, n) in tests) One(e, uc, pc, n);
            Check(uc_close(uc));
        }
        Report();
        return _bad == 0 ? 0 : 1;
    }

    private void One(CpuEngine e, nint uc, ulong pc0, int n)
    {
        _tests++;
        uint* code = (uint*)(_mem + pc0);
        ulong* x = (ulong*)_ours;
        RandomRegisters();
        x[32] = pc0;
        Buffer.MemoryCopy(_ours, _start, RegsSize, RegsSize);
        e.Flags = CpuEngine.FlagsFromNzcv(*(uint*)(_ours + OffNzcv));
        e.Monitor = null;
        if (e.Translate(pc0) != TranslateResult.Native)
        {
            _skipped++;
            NotNative(code[0]);
            return;
        }
        const long Start = 1000;
        long budget = Start;
        CpuExit exit = e.Run(_ours, ref budget);
        int ran = (int)(Start - budget);
        if (exit == CpuExit.HandBack) { _handedBack++; if (ran < n) NotNative(code[ran] | 0); }
        else if (exit != CpuExit.Block) throw new InvalidOperationException($"the engine came back with {exit} at {x[32]:x}");
        if (ran == 0) { if (exit != CpuExit.HandBack) _skipped++; return; }
        _native++;
        _instructions += ran;

        Buffer.MemoryCopy(_start, _theirs, RegsSize, RegsSize);
        Check(uc_reg_write_batch(uc, _ids, _vals, _regCount - 1));
        int err = uc_emu_start(uc, pc0, ulong.MaxValue, 0, (nuint)ran);
        Check(uc_reg_read_batch(uc, _ids, _vals, _regCount));
        *(uint*)(_ours + OffNzcv) = CpuEngine.NzcvFromFlags(e.Flags);
        // A branch to where there is no instruction: Unicorn has made the branch and then finds nothing to run
        if (err is 8 or 14 or 21 && ran <= n && *(ulong*)(_theirs + 256) == x[32] && x[32] != pc0 + (ulong)ran * 4) err = 0;
        string? diff = err != 0 ? $"  Unicorn stopped with error {err} at {*(ulong*)(_theirs + 256):x}\n" : null;
        if (err == 0)
        {
            ulong* t = (ulong*)_theirs;
            for (int g = 0; g < 32; g++)
                if (x[g] != t[g]) diff += $"  {(g == 31 ? "sp" : "x" + g)}: {x[g]:x16}, Unicorn {t[g]:x16} (was {((ulong*)_start)[g]:x16})\n";
            if (x[32] != t[32]) diff += $"  pc: {x[32]:x}, Unicorn {t[32]:x}\n";
            bool flagsKnown = !_lazyFlags || x[32] == pc0 + (ulong)n * 4; // (stored only where something may read them)
            if (flagsKnown && *(uint*)(_ours + OffNzcv) != *(uint*)(_theirs + OffNzcv))
                diff += $"  nzcv: {*(uint*)(_ours + OffNzcv) >> 28:x}, Unicorn {*(uint*)(_theirs + OffNzcv) >> 28:x} (was {*(uint*)(_start + OffNzcv) >> 28:x})\n";
            if (*(ulong*)(_ours + OffTpidr) != *(ulong*)(_theirs + OffTpidr)) diff += "  tpidr_el0\n";
            if (_fpsr && *(uint*)(_ours + OffFpsr) != *(uint*)(_theirs + OffFpsr))
            {
                // An instruction that handed itself back may have raised exceptions on its way; they must be ones
                // that the instruction raises when the interpreter (here: Unicorn) runs it
                uint mine = *(uint*)(_ours + OffFpsr), reference = *(uint*)(_theirs + OffFpsr);
                bool fine = false;
                if (exit == CpuExit.HandBack && ran < n && (reference & ~mine) == 0)
                {
                    uc_emu_start(uc, x[32], ulong.MaxValue, 0, 1);
                    uint after;
                    Check(uc_reg_read(uc, 292, &after));
                    fine = (mine & ~after) == 0;
                    Check(uc_mem_write(uc, DataBase, _mem + DataBase, DataSize));
                }
                if (!fine) diff += $"  fpsr: {mine:x}, Unicorn {reference:x}\n";
            }
            for (int v = 0; v < 32; v++)
            {
                ulong* a = (ulong*)(_ours + OffV + 16 * v), b = (ulong*)(_theirs + OffV + 16 * v), s = (ulong*)(_start + OffV + 16 * v);
                if (a[0] != b[0] || a[1] != b[1]) diff += $"  v{v}: {a[1]:x16}:{a[0]:x16}, Unicorn {b[1]:x16}:{b[0]:x16} (was {s[1]:x16}:{s[0]:x16})\n";
            }
        }
        bool stores = false;
        for (int i = 0; i < ran && i < n; i++) stores |= Stores(code[i]);
        if (stores || err != 0)
        {
            Check(uc_mem_read(uc, DataBase, _theirData, DataSize));
            var ours = new ReadOnlySpan<byte>(_mem + DataBase, (int)DataSize);
            int at = ours.CommonPrefixLength(new ReadOnlySpan<byte>(_theirData, (int)DataSize));
            if (at != (int)DataSize)
            {
                diff += $"  memory at {DataBase + (ulong)at:x}: {*(ulong*)(_mem + DataBase + (ulong)(at & ~7)):x16}, Unicorn {*(ulong*)(_theirData + (at & ~7)):x16}\n";
                Check(uc_mem_write(uc, DataBase, _mem + DataBase, DataSize));
            }
        }
        // Unicorn's monitor is closed like the engine's before the next test
        bool exclusive = false;
        for (int i = 0; i < ran && i < n; i++) exclusive |= LoadExclusive(code[i]);
        if (exclusive) Check(uc_emu_start(uc, CodeBase + CodeSize - 64, ulong.MaxValue, 0, 1));
        if (diff is null) return;

        _bad++;
        string words = string.Join(" ", Enumerable.Range(0, n).Select(i => $"{code[i]:x8}"));
        uint key = code[Math.Min(ran, n) - 1] & ~0x1F03FFu;
        string report = $"{words} (ran {ran}):\n{diff}  registers: " + string.Join(" ", Enumerable.Range(0, 32).Select(g => $"{((ulong*)_start)[g]:x}"));
        if (_show is not null && words.Contains(_show)) Console.Error.WriteLine(report + "\n  v: " + string.Join(" ", Enumerable.Range(0, 32).Select(v => $"{((ulong*)(_start + OffV))[2 * v + 1]:x}:{((ulong*)(_start + OffV))[2 * v]:x}")));
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_mismatches, key, out bool seen);
        entry = seen ? (entry.Count + 1, entry.First) : (1, report);
    }

    private void NotNative(uint w)
    {
        ref long c = ref CollectionsMarshal.GetValueRefOrAddDefault(_notNative, w & ~0x1F03FFu, out _);
        c++;
    }

    private void Report()
    {
        Console.Error.WriteLine($"[fuzz] {_tests:N0} tests: {_native:N0} ran as machine code ({_instructions:N0} instructions), {_skipped:N0} not translated, " +
            $"{_handedBack:N0} handed back; {_bad:N0} differ from Unicorn");
        bool brief = Environment.GetEnvironmentVariable("FUZZ_BRIEF") is not null;
        foreach (var (key, (n, first)) in _mismatches.OrderByDescending(p => p.Value.Count).Take(brief ? 2000 : 40))
            Console.Error.WriteLine(brief ? $"{key:x8} {n} {first.Replace("\n", " |")[..Math.Min(first.Length, 150)]}" : $"[fuzz] {n:N0} like {key:x8}, the first: {first}");
        if (_mismatches.Count > 40 && !brief) Console.Error.WriteLine($"[fuzz] and {_mismatches.Count - 40} more kinds");
        if (_words is not null && _notNative.Count > 0)
            Console.Error.WriteLine("[fuzz] not machine code: " + string.Join(", ", _notNative.OrderByDescending(p => p.Value).Take(30).Select(p => $"{p.Key:x8} {p.Value:N0}")));
    }

    public void Dispose()
    {
        NativeMemory.AlignedFree(_mem); NativeMemory.AlignedFree(_ours); NativeMemory.AlignedFree(_theirs); NativeMemory.AlignedFree(_start);
        NativeMemory.Free(_theirData); NativeMemory.Free(_ids); NativeMemory.Free(_vals);
    }

    private static void Check(int err) { if (err != 0) throw new InvalidOperationException($"Unicorn error {err}"); }

    [LibraryImport("libunicorn.so.2")] private static partial int uc_open(int arch, int mode, out nint uc);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_close(nint uc);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_ctl(nint uc, int control, int value);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_map(nint uc, ulong address, ulong size, uint perms);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_write(nint uc, ulong address, byte* bytes, ulong size);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_mem_read(nint uc, ulong address, byte* bytes, ulong size);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_reg_read(nint uc, int id, void* value);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_reg_write_batch(nint uc, int* ids, void** values, int count);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_reg_read_batch(nint uc, int* ids, void** values, int count);
    [LibraryImport("libunicorn.so.2")] private static partial int uc_emu_start(nint uc, ulong begin, ulong until, ulong timeout, nuint count);
}

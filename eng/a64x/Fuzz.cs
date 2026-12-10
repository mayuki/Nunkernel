using System.Runtime.InteropServices;
using Nunkernel.GuestCpu;
using Nunkernel.GuestCpu.Test;

namespace A64x;

/// <summary>
/// The tests of <see cref="FuzzCases"/> against Unicorn: after the instructions that the engine ran as machine code
/// everything must be the same in both. What the engine leaves to the interpreter is not run at all; the count of
/// those says how much of a set of words is covered.
/// </summary>
internal sealed unsafe partial class Fuzz : IDisposable
{
    private const ulong DataBase = FuzzCases.DataBase, DataSize = FuzzCases.DataSize;
    private const int OffNzcv = FuzzCases.OffNzcv, OffFpsr = FuzzCases.OffFpsr, OffTpidr = FuzzCases.OffTpidr, OffV = FuzzCases.OffV;

    private readonly FuzzCases _cases;
    private readonly byte* _theirs = (byte*)NativeMemory.AlignedAlloc(FuzzCases.RegsSize, 16);
    private readonly byte* _theirData = (byte*)NativeMemory.Alloc((nuint)DataSize);
    private readonly int* _ids = (int*)NativeMemory.Alloc(72 * sizeof(int));
    private readonly void** _vals = (void**)NativeMemory.Alloc((nuint)(72 * sizeof(void*)));
    private readonly int _regCount;
    private readonly bool _lazyFlags, _fpsr;
    private readonly bool _words;
    private readonly int[]? _mapped;
    private readonly string? _show = Environment.GetEnvironmentVariable("FUZZ_SHOW");
    private readonly bool _trace = Environment.GetEnvironmentVariable("FUZZ_TRACE") is not null;
    // (FUZZ_ALONE=1: the engine runs the tests and nothing is compared: whether it gets through them at all)
    private readonly bool _alone = Environment.GetEnvironmentVariable("FUZZ_ALONE") is not null;
    private readonly Dictionary<uint, (long Count, string First)> _mismatches = [];
    private readonly Dictionary<uint, long> _notNative = [], _ranThere = [], _notOwn = [];
    private long _tests, _native, _skipped, _handedBack, _bad, _instructions, _illegal;

    private readonly bool _shared;
    // (FUZZ_OWN=1: the tests' instructions by the engine's own interpreter, for blocks made as CIL)
    private readonly bool _own = Environment.GetEnvironmentVariable("FUZZ_OWN") == "1";

    public Fuzz(int seed, uint[]? words, bool lazyFlags, bool fpsr, int[]? mapped, bool shared = false, Architecture? host = null)
    {
        _shared = shared;
        _cases = new FuzzCases(seed, words, single: Environment.GetEnvironmentVariable("FUZZ_SINGLE") is not null,
            vectorsOnly: Environment.GetEnvironmentVariable("FUZZ_SIMD") is not null, host: host)
        {
            // (FUZZ_ANY=1 with FUZZ_OWN=1: every word, for the interpreter; FUZZ_FPCR=1: FPCR's modes at random)
            AnyWord = Environment.GetEnvironmentVariable("FUZZ_ANY") == "1",
            RandomFpcr = Environment.GetEnvironmentVariable("FUZZ_FPCR") == "1",
        };
        _words = words is not null; _lazyFlags = lazyFlags; _fpsr = fpsr; _mapped = mapped;
        // Unicorn's registers, each read and written at its place in an image of struct kw_regs
        int n = 0;
        for (int i = 0; i < 31; i++) Add(i < 29 ? 199 + i : i == 29 ? 1 : 2, 8 * i);
        Add(4, 248); Add(3, OffNzcv); Add(291, FuzzCases.OffFpcr); Add(292, OffFpsr); Add(262, OffTpidr);
        for (int i = 0; i < 32; i++) Add(228 + i, OffV + 16 * i);
        Add(260, FuzzCases.OffPc); // read only
        _regCount = n;

        void Add(int id, int at) { _ids[n] = id; _vals[n] = _theirs + at; n++; }
    }

    public int Run(long count)
    {
        while (_tests < count)
        {
            using CpuEngine e = _cases.NewEngine(_lazyFlags, _mapped, _shared);
            var tests = _cases.NewRound(e, count - _tests);
            Check(uc_open(2, 0, out nint uc));
            Check(uc_ctl(uc, 7 | 1 << 26 | 1 << 30, 3)); // the CPU model with everything
            Check(uc_mem_map(uc, FuzzCases.CodeBase, FuzzCases.CodeSize, 5));
            Check(uc_mem_write(uc, FuzzCases.CodeBase, _cases.Memory + FuzzCases.CodeBase, FuzzCases.CodeSize));
            Check(uc_mem_map(uc, DataBase, DataSize, 3));
            Check(uc_mem_write(uc, DataBase, _cases.Memory + DataBase, DataSize));
            foreach (var (pc, n) in tests) One(e, uc, pc, n);
            Check(uc_close(uc));
        }
        Report();
        return _bad == 0 ? 0 : 1;
    }

    private void One(CpuEngine e, nint uc, ulong pc0, int n)
    {
        _tests++;
        byte* ours = _cases.Regs, start = _cases.Start, data = _cases.Memory + DataBase;
        uint* code = (uint*)(_cases.Memory + pc0);
        ulong* x = (ulong*)ours;
        // (FUZZ_TRACE=1: each test's words before it runs, for a test that takes the process down)
        if (_trace) Console.Error.WriteLine($"[fuzz] {_tests}: " + string.Join(" ", Enumerable.Range(0, n).Select(i => $"{code[i]:x8}")));
        if (_cases.Run(e, pc0, _own ? n : 0) is not var (exit, ran))
        {
            _skipped++;
            NotNative(code[0]);
            return;
        }
        if (exit == CpuExit.HandBack) { _handedBack++; if (ran < n) NotNative(code[ran]); }
        if (_own && exit == CpuExit.HandBack && ran < n && _cases.OwnWay == CpuExit.Unsupported)
        {
            ref long times = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_notOwn, code[ran], out _);
            times++;
        }
        // The interpreter says the word is no instruction (or one EL0 may not run): Unicorn must not run it either.
        // (Its CPU has extensions that the guest's has not: their instructions are listed, and looked at by hand.)
        bool refused = _own && exit == CpuExit.HandBack && ran < n && _cases.OwnWay is CpuExit.Illegal or CpuExit.Breakpoint;
        if (ran == 0)
        {
            if (refused)
            {
                Buffer.MemoryCopy(start, _theirs, FuzzCases.RegsSize, FuzzCases.RegsSize);
                Check(uc_reg_write_batch(uc, _ids, _vals, _regCount - 1));
                Refused(uc, pc0, code[0], data);
            }
            if (exit != CpuExit.HandBack) _skipped++;
            return;
        }
        _native++;
        _instructions += ran;
        if (_alone) return;

        Buffer.MemoryCopy(start, _theirs, FuzzCases.RegsSize, FuzzCases.RegsSize);
        Check(uc_reg_write_batch(uc, _ids, _vals, _regCount - 1));
        int err = uc_emu_start(uc, pc0, ulong.MaxValue, 0, (nuint)ran);
        Check(uc_reg_read_batch(uc, _ids, _vals, _regCount));
        // A branch to where there is no instruction: Unicorn has made the branch and then finds nothing to run
        if (err is 8 or 14 or 21 && ran <= n && *(ulong*)(_theirs + FuzzCases.OffPc) == x[32] && x[32] != pc0 + (ulong)ran * 4) err = 0;
        // A store-exclusive through a base of all ones: Unicorn's closed monitor is that address, and it makes the access
        if (err == 6)
            for (int i = 0; i < n; i++)
                if ((code[i] & 0x3FE00000) == 0x08000000 && ((ulong*)start)[(code[i] >> 5) & 31] == ulong.MaxValue) { Check(uc_mem_write(uc, DataBase, data, DataSize)); return; }
        string? diff = err != 0 ? $"  Unicorn stopped with error {err} at {*(ulong*)(_theirs + FuzzCases.OffPc):x}\n" : null;
        if (err == 0)
        {
            ulong* t = (ulong*)_theirs;
            for (int g = 0; g < 32; g++)
                if (x[g] != t[g]) diff += $"  {(g == 31 ? "sp" : "x" + g)}: {x[g]:x16}, Unicorn {t[g]:x16} (was {((ulong*)start)[g]:x16})\n";
            if (x[32] != t[32]) diff += $"  pc: {x[32]:x}, Unicorn {t[32]:x}\n";
            bool flagsKnown = !_lazyFlags || x[32] == pc0 + (ulong)n * 4; // (stored only where something may read them)
            if (flagsKnown && *(uint*)(ours + OffNzcv) != *(uint*)(_theirs + OffNzcv))
                diff += $"  nzcv: {*(uint*)(ours + OffNzcv) >> 28:x}, Unicorn {*(uint*)(_theirs + OffNzcv) >> 28:x} (was {*(uint*)(start + OffNzcv) >> 28:x})\n";
            if (*(ulong*)(ours + OffTpidr) != *(ulong*)(_theirs + OffTpidr)) diff += "  tpidr_el0\n";
            if (_fpsr && *(uint*)(ours + OffFpsr) != *(uint*)(_theirs + OffFpsr))
            {
                // An instruction that handed itself back may have raised exceptions on its way; they must be ones
                // that the instruction raises when the interpreter (here: Unicorn) runs it
                uint mine = *(uint*)(ours + OffFpsr), reference = *(uint*)(_theirs + OffFpsr);
                bool fine = false;
                if (exit == CpuExit.HandBack && ran < n && (reference & ~mine) == 0)
                {
                    uc_emu_start(uc, x[32], ulong.MaxValue, 0, 1);
                    uint after;
                    Check(uc_reg_read(uc, 292, &after));
                    fine = (mine & ~after) == 0;
                    Check(uc_mem_write(uc, DataBase, data, DataSize));
                }
                if (!fine) diff += $"  fpsr: {mine:x}, Unicorn {reference:x}\n";
            }
            for (int v = 0; v < 32; v++)
            {
                ulong* a = (ulong*)(ours + OffV + 16 * v), b = (ulong*)(_theirs + OffV + 16 * v), s = (ulong*)(start + OffV + 16 * v);
                if (a[0] != b[0] || a[1] != b[1]) diff += $"  v{v}: {a[1]:x16}:{a[0]:x16}, Unicorn {b[1]:x16}:{b[0]:x16} (was {s[1]:x16}:{s[0]:x16})\n";
            }
        }
        bool stores = false, exclusive = false;
        for (int i = 0; i < ran && i < n; i++) { stores |= FuzzCases.Stores(code[i]); exclusive |= FuzzCases.LoadExclusive(code[i]); }
        if (stores || err != 0)
        {
            Check(uc_mem_read(uc, DataBase, _theirData, DataSize));
            int at = new ReadOnlySpan<byte>(data, (int)DataSize).CommonPrefixLength(new ReadOnlySpan<byte>(_theirData, (int)DataSize));
            if (at != (int)DataSize)
            {
                diff += $"  memory at {DataBase + (ulong)at:x}: {*(ulong*)(data + (at & ~7)):x16}, Unicorn {*(ulong*)(_theirData + (at & ~7)):x16}\n";
                Check(uc_mem_write(uc, DataBase, data, DataSize));
            }
        }
        // (Unicorn is where the engine stopped, if they agreed so far: the next word is the one refused)
        if (refused && err == 0) Refused(uc, x[32], code[ran], data);
        // Unicorn's monitor is closed like the engine's before the next test
        if (exclusive) Check(uc_emu_start(uc, FuzzCases.ClrexAt, ulong.MaxValue, 0, 1));
        if (diff is null) return;

        _bad++;
        string words = string.Join(" ", Enumerable.Range(0, n).Select(i => $"{code[i]:x8}"));
        uint key = code[Math.Min(ran, n) - 1] & ~0x1F03FFu;
        string report = $"{words} (ran {ran}):\n{diff}  registers: " + string.Join(" ", Enumerable.Range(0, 32).Select(g => $"{((ulong*)start)[g]:x}"));
        if (_show is not null && words.Contains(_show))
            Console.Error.WriteLine(report + "\n  v: " + string.Join(" ", Enumerable.Range(0, 32).Select(v => $"{((ulong*)(start + OffV))[2 * v + 1]:x}:{((ulong*)(start + OffV))[2 * v]:x}")));
        ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_mismatches, key, out bool seen);
        entry = seen ? (entry.Count + 1, entry.First) : (1, report);
    }

    private void NotNative(uint w)
    {
        ref long c = ref CollectionsMarshal.GetValueRefOrAddDefault(_notNative, w & ~0x1F03FFu, out _);
        c++;
    }

    /// <summary>Has Unicorn run the one instruction at pc, which the interpreter has for none: it should stop there too.</summary>
    private void Refused(nint uc, ulong pc, uint word, byte* data)
    {
        int stopped = uc_emu_start(uc, pc, ulong.MaxValue, 0, 1);
        ulong their = 0;
        Check(uc_reg_read(uc, 260, &their)); // (the pc)
        if (stopped == 0 && their != pc)
        {
            ref long times = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_ranThere, word, out _);
            times++;
        }
        Check(uc_mem_write(uc, DataBase, data, DataSize));
        _illegal++;
    }

    private void Report()
    {
        Console.Error.WriteLine($"[fuzz] {_tests:N0} tests: {_native:N0} ran as machine code ({_instructions:N0} instructions), {_skipped:N0} not translated, " +
            $"{_handedBack:N0} handed back; {_bad:N0} differ from Unicorn");
        bool brief = Environment.GetEnvironmentVariable("FUZZ_BRIEF") is not null;
        foreach (var (key, (n, first)) in _mismatches.OrderByDescending(p => p.Value.Count).Take(brief ? 2000 : 40))
            Console.Error.WriteLine(brief ? $"{key:x8} {n} {first.Replace("\n", " |")[..Math.Min(first.Length, 150)]}" : $"[fuzz] {n:N0} like {key:x8}, the first: {first}");
        if (_mismatches.Count > 40 && !brief) Console.Error.WriteLine($"[fuzz] and {_mismatches.Count - 40} more kinds");
        if (_own)
        {
            int most = int.TryParse(Environment.GetEnvironmentVariable("FUZZ_TOP"), out int m) ? m : 30;
            Console.Error.WriteLine($"[fuzz] the interpreter: {_notOwn.Values.Sum():N0} tests left at an instruction that is not its own, {_illegal:N0} at one it has for no instruction, {_ranThere.Values.Sum():N0} of which Unicorn ran");
            if (_notOwn.Count > 0) Console.Error.WriteLine("[fuzz] not its own: " + string.Join(", ", _notOwn.OrderByDescending(p => p.Value).Take(most).Select(p => $"{p.Key:x8} {p.Value:N0}")));
            if (_ranThere.Count > 0) Console.Error.WriteLine("[fuzz] no instruction, but Unicorn's: " + string.Join(", ", _ranThere.OrderByDescending(p => p.Value).Take(most).Select(p => $"{p.Key:x8} {p.Value:N0}")));
        }
        if (_words && _notNative.Count > 0)
            Console.Error.WriteLine("[fuzz] not machine code: " + string.Join(", ", _notNative.OrderByDescending(p => p.Value).Take(int.TryParse(Environment.GetEnvironmentVariable("FUZZ_TOP"), out int top) ? top : 30).Select(p => $"{p.Key:x8} {p.Value:N0}")));
    }

    /// <summary>
    /// The golden file of tests/Nunkernel.GuestCpu.Test: the digests of the same tests run by the engine alone, to
    /// write once Unicorn has agreed with every one of them.
    /// </summary>
    public static void Record(string path, int seed, long count, bool vectorsOnly, Architecture host)
    {
        const int Chunk = 1024;
        // (FUZZ_OWN=1: of the engine's interpreter, with FUZZ_ANY=1 on any word and with FUZZ_FPCR=1 in every mode of FPCR)
        bool own = Environment.GetEnvironmentVariable("FUZZ_OWN") == "1", any = Environment.GetEnvironmentVariable("FUZZ_ANY") == "1", fpcr = Environment.GetEnvironmentVariable("FUZZ_FPCR") == "1";
        using var cases = new FuzzCases(seed, vectorsOnly: vectorsOnly, host: host) { AnyWord = any, RandomFpcr = fpcr };
        var digests = cases.Digests(count, Chunk, lazyFlags: false, own: own);
        // (what the digests depend on beside the tests: the back end, and on x64 whether the host has FMA; blocks
        // made as CIL are the same on every host)
        bool il = cases.Backend == CpuBackend.Il;
        string made = host == Architecture.Arm64 && !il ? "arm64=1" : $"fma={(System.Runtime.Intrinsics.X86.Fma.IsSupported ? 1 : 0)}";
        File.WriteAllLines(path, [$"seed={seed} tests={count} chunk={Chunk} vectors={(vectorsOnly ? 1 : 0)} {made}{(il ? " il=1" : "")}{(own ? " own=1" : "")}{(any ? " any=1" : "")}{(fpcr ? " fpcr=1" : "")}", .. digests]);
        Console.Error.WriteLine($"[fuzz] {digests.Count} digests in {path}");
    }

    public void Dispose()
    {
        _cases.Dispose();
        NativeMemory.AlignedFree(_theirs);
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

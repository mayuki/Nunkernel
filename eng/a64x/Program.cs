using System.Diagnostics;
using System.Runtime.InteropServices;
using A64x;
using Nunkernel.GuestCpu;

// a64x: the guest CPU engine (src/Nunkernel.GuestCpu) on its own, to time it and to check it against another
// emulator (docs/guest-cpu-engine.md). It runs a static, freestanding AArch64 ELF whose only system calls are write,
// clock_gettime and exit (bench/kb.c, bench/gen-cold.py), in a flat memory. Linux x64 only.
//   a64x [options] program [arguments]
//     --fixed-offset      guest memory at a fixed offset from the guest's addresses (default: the software TLB that
//                         the kernel's guests get, here filled with the identity)
//     --max-block N       instructions per block at most (default 64)
//     --map LIST|auto     guest registers kept in host registers, the most wanted first (default
//                         31,0,1,8,9,19,20,2,10; 31 is SP; nine are used, eight with --fixed-offset); auto takes
//                         those that the program's code names most often
//     --abi-flags         assume NZCV is dead across calls and returns
//     --always-save       store NZCV after every instruction that sets it
//     --no-call-ret       guest calls and returns as jumps through the jump cache, not as host calls and returns
//     --lockstep          run Unicorn beside it (libunicorn.so.2 on the library path) and compare all registers after
//                         every block, and the memory at every system call
//     --repeat N          run the program N times in one process (the translations stay)
//     --fuzz N            no program: N tests of one to four instructions against Unicorn, with random registers and
//                         memory; --seed N, --words FILE (instruction words in hex, one a line, to draw from instead
//                         of random ones), --lazy-flags (NZCV stored only where needed), --fpsr (compare FPSR too),
//                         --record FILE (when nothing differs: the run's digests, a golden file of the unit tests)
//     --il                blocks made as CIL that the runtime's JIT compiles (CpuBackend.Il), not as x64 code;
//                         NUNKERNEL_CPU_BACKEND=il says the same, also to --fuzz
//     --translate-all FILE [ROUNDS]
//                         translate every instruction of an ELF's executable segments and report the time
//     --host arm64|x64    the instruction set of the code the engine makes (default: the process's own). Arm64 on
//                         an x64 machine runs that code on an emulated CPU, Unicorn again, to test the arm64 back
//                         end where there is no arm64 machine: every option above applies, at a fraction of the speed
unsafe
{
    bool il = Environment.GetEnvironmentVariable("NUNKERNEL_CPU_BACKEND") == "il";
    bool fixedOffset = false, lockstep = false, alwaysSave = false, abiFlags = false, callRet = true, lazyFlags = false, fpsr = false, shared = false;
    long fuzz = 0;
    int seed = 1;
    uint[]? words = null;
    string? record = null;
    int maxBlock = 64, repeat = 1, ai = 0;
    int[]? mapped = null;
    bool autoMap = false;
    Architecture host = CpuEngine.DefaultHost;
    for (; ai < args.Length && args[ai].StartsWith("--"); ai++)
    {
        switch (args[ai])
        {
            case "--fixed-offset": fixedOffset = true; break;
            case "--il": il = true; break;
            case "--max-block": maxBlock = int.Parse(args[++ai]); break;
            case "--abi-flags": abiFlags = true; break;
            case "--always-save": alwaysSave = true; break;
            case "--no-call-ret": callRet = false; break;
            case "--lockstep": lockstep = true; alwaysSave = true; break;
            case "--repeat": repeat = int.Parse(args[++ai]); break;
            case "--fuzz": fuzz = long.Parse(args[++ai]); break;
            case "--seed": seed = int.Parse(args[++ai]); break;
            case "--words": words = [.. File.ReadLines(args[++ai]).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 0).Select(p => Convert.ToUInt32(p[0], 16))]; break;
            case "--lazy-flags": lazyFlags = true; break;
            case "--fpsr": fpsr = true; break;
            case "--shared": shared = true; break;
            case "--record": record = args[++ai]; break;
            case "--translate-all": return TranslateAll(args[++ai], fixedOffset, args.Length > ai + 1 ? int.Parse(args[ai + 1]) : 3, il);
            case "--map":
                autoMap = args[++ai] == "auto";
                mapped = autoMap ? null : [.. args[ai].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
                break;
            case "--host": host = args[++ai] == "arm64" ? Architecture.Arm64 : Architecture.X64; break;
            default: Console.Error.WriteLine($"unknown option {args[ai]}"); return 2;
        }
    }
    if (fuzz > 0)
    {
        using var f = new Fuzz(seed, words, lazyFlags, fpsr, mapped, shared, host);
        int differ = f.Run(fuzz);
        if (record is not null)
        {
            if (differ != 0 || words is not null || lazyFlags) { Console.Error.WriteLine("[fuzz] not recorded: a golden file is of random words with NZCV always stored, all of which Unicorn agreed with"); return 1; }
            Fuzz.Record(record, seed, fuzz, Environment.GetEnvironmentVariable("FUZZ_SIMD") is not null, host);
        }
        return differ;
    }
    if (ai >= args.Length) { Console.Error.WriteLine("usage: a64x [options] program [arguments]"); return 2; }
    byte[] elf = File.ReadAllBytes(args[ai]);
    string[] guestArgs = args[ai..];

    const ulong MemSize = 256UL << 20, StackTop = 0x0FF0_0000, StackSize = 1 << 20;
    var memory = new FlatMemory(MemSize);
    var e = new CpuEngine(new CpuEngineOptions
    {
        FixedOffset = fixedOffset, FixedOffsetBase = (nint)memory.Base, NoChain = lockstep, AlwaysSaveFlags = alwaysSave, AbiFlags = abiFlags,
        CallRet = callRet, SvcExits = true, MaxBlock = maxBlock, HostArchitecture = host,
        Mapped = autoMap ? AutoMap(elf) : mapped ?? (host == Architecture.X64 ? [31, 0, 1, 8, 9, 19, 20, 2, 10] : null),
        Backend = il ? CpuBackend.Il : CpuBackend.Native,
    }, memory);
    e.Emulated?.Map(memory.Base, (nuint)MemSize);
    ulong* x = (ulong*)NativeMemory.AlignedAlloc(800, 16); // struct kw_regs
    var stdout = Console.OpenStandardOutput();
    var wall = Stopwatch.StartNew();
    long totalInsns = 0;
    int status = 0;

    for (int round = 0; round < repeat; round++)
    {
        new Span<byte>(x, 800).Clear();
        e.Flags = CpuEngine.FlagsFromNzcv(0);
        var (entry, lo, hi) = Load(elf, memory.Base);
        ulong sp = SetupStack(memory.Base, StackTop, guestArgs);
        x[31] = sp;
        x[32] = entry;
        Lockstep? ls = lockstep ? new Lockstep(e, x, memory.Base, lo, hi, StackTop - StackSize, StackTop + 0x10000, sp, entry) : null;
        const long Start = 1L << 60;
        long budget = Start, seen = 0;
        bool running = true;
        while (running)
        {
            CpuExit exit = e.Run((byte*)x, ref budget);
            long done = Start - budget;
            switch (exit)
            {
                case CpuExit.Block:
                    ls!.Step(done - seen, syscall: false);
                    break;
                case CpuExit.NoBlock:
                    if (e.Translate(x[32]) != TranslateResult.Native)
                        throw new NotSupportedException($"instruction {e.ExitWord:x8} at {x[32]:x} is not translated");
                    break;
                case CpuExit.Syscall:
                    ls?.Step(done - seen - 1, syscall: true);
                    long nr = (long)x[8];
                    ulong x0 = x[0], x1 = x[1], x2 = x[2];
                    switch (nr)
                    {
                        case 64:
                            stdout.Write(new ReadOnlySpan<byte>(memory.Base + x1, (int)x2));
                            x[0] = x2;
                            break;
                        case 113:
                            long ns = ls != null ? done : Stopwatch.GetTimestamp() * (1_000_000_000L / Stopwatch.Frequency);
                            *(long*)(memory.Base + x1) = ns / 1_000_000_000;
                            *(long*)(memory.Base + x1 + 8) = ns % 1_000_000_000;
                            x[0] = 0;
                            break;
                        case 93 or 94:
                            status = (int)x0;
                            running = false;
                            break;
                        default: throw new NotSupportedException($"system call {nr}");
                    }
                    ls?.AfterSyscall(nr == 113 ? x1 : 0);
                    break;
                case CpuExit.Unsupported:
                    throw new NotSupportedException($"instruction {e.ExitWord:x8} at {x[32]:x} is not translated");
                case CpuExit.HandBack:
                    throw new NotSupportedException($"the instruction at {x[32]:x} was handed back ({*(uint*)(memory.Base + x[32]):x8})");
                default:
                    throw new InvalidOperationException($"the engine came back with {exit} at {x[32]:x}");
            }
            seen = done;
        }
        totalInsns += Start - budget;
        stdout.Flush();
    }

    wall.Stop();
    var st = e.Statistics;
    Console.Error.WriteLine($"[a64x] {totalInsns:N0} guest instructions in {wall.Elapsed.TotalMilliseconds:F0} ms " +
        $"({totalInsns / wall.Elapsed.TotalSeconds / 1e6:F0} MIPS, {wall.Elapsed.TotalMilliseconds * 1e6 / totalInsns:F2} ns each)");
    if (Environment.GetEnvironmentVariable("A64X_DUMP") is { Length: > 0 } dump)
    {
        // The generated code as it is, and how many instructions the assembler says it wrote where blocks are:
        // a disassembler's count of the same bytes must agree (eng/a64x/README.md)
        e.DumpCode(dump);
        Console.Error.WriteLine($"[a64x] {(host == Architecture.Arm64 ? e.A64.Written : e.A.Written):N0} instructions written{(host == Architecture.Arm64 ? "" : " where the blocks' own code is")}");
    }
    if (st.HostInstructions != 0)
        Console.Error.WriteLine($"[a64x] {st.HostInstructions:N0} host instructions in the blocks' own code: {(double)st.HostInstructions / totalInsns:F4} a guest instruction");
    if (st.HostInstructionsOf is { } of)
        Console.Error.WriteLine("[a64x] of them, a guest instruction: " + string.Join(", ", of.Select((n, k) => $"{CpuEngineStatistics.KindNames[k]} {(double)n / totalInsns:F3}")));
    if (st.UnalignedLooks != 0)
        Console.Error.WriteLine($"[a64x] {st.UnalignedLooks:N0} accesses that were not at a multiple of their size, each six instructions that are not counted above");
    Console.Error.WriteLine($"[a64x] translated {st.Blocks:N0} blocks, {st.Instructions:N0} instructions, {st.CodeBytes:N0} bytes of {(host == Architecture.Arm64 ? "arm64" : "x64")} code " +
        $"({(double)st.CodeBytes / Math.Max(1, st.Instructions):F1} per instruction) and {st.StubBytes:N0} of stubs in {st.TranslateTime.TotalMilliseconds:F2} ms " +
        $"({st.TranslateTime.TotalMilliseconds * 1e6 / Math.Max(1, st.Instructions):F0} ns per instruction); {st.NativeExits:N0} exits from generated code, {st.TlbFills:N0} TLB fills" +
        (st.Veneers + st.CacheFlushes != 0 ? $"; {st.Veneers:N0} veneers, the cache emptied {st.CacheFlushes:N0} times" : ""));
    if (il)
        Console.Error.WriteLine($"[a64x] CIL: {st.IlBytes:N0} bytes ({(double)st.IlBytes / Math.Max(1, st.Instructions):F1} per instruction), " +
            $"the JIT's part of the time {st.JitTime.TotalMilliseconds:F2} ms ({st.JitTime.TotalMilliseconds * 1e6 / Math.Max(1, st.Instructions):F0} ns per instruction); " +
            $"{st.LinkExits:N0} link exits, {st.IndirectMisses:N0} jump cache misses; by reason {string.Join(",", e.ExitsByReason)}");
    return status;
}

// Translates every instruction of a file's executable segments, block after block, to time the translator itself
// and to see how much of real code the translated subset covers.
static unsafe int TranslateAll(string path, bool fixedOffset, int rounds, bool il)
{
    byte[] elf = File.ReadAllBytes(path);
    var segments = new List<(ulong Start, ulong End)>();
    fixed (byte* f = elf)
    {
        ulong phoff = *(ulong*)(f + 32);
        int phentsize = *(ushort*)(f + 54), phnum = *(ushort*)(f + 56);
        for (int i = 0; i < phnum; i++)
        {
            byte* ph = f + phoff + (ulong)(i * phentsize);
            if (*(uint*)ph == 1 && (*(uint*)(ph + 4) & 1) != 0) segments.Add((*(ulong*)(ph + 16), *(ulong*)(ph + 16) + *(ulong*)(ph + 32)));
        }
    }
    for (int round = 0; round < rounds; round++)
    {
        var memory = new FlatMemory(1UL << 30);
        var e = new CpuEngine(new CpuEngineOptions { FixedOffset = fixedOffset, FixedOffsetBase = (nint)memory.Base, SvcExits = true, CodeCacheBytes = 1 << 30, Backend = il ? CpuBackend.Il : CpuBackend.Native }, memory);
        Load(elf, memory.Base);
        long blocks = 0, insns = 0, unknown = 0;
        var sw = Stopwatch.StartNew();
        foreach (var (start, end) in segments)
        {
            for (ulong pc = (start + 3) & ~3UL; pc + 4 <= end;)
            {
                long before = e.Statistics.Instructions;
                if (e.Translate(pc) != TranslateResult.Native) { unknown += e.ExitCount; pc += (ulong)e.ExitCount * 4; continue; }
                long n = e.Statistics.Instructions - before;
                blocks++; insns += n;
                pc += (ulong)Math.Max(n, 1) * 4;
            }
        }
        sw.Stop();
        var st = e.Statistics;
        Console.WriteLine($"round {round}: {insns:N0} instructions in {blocks:N0} blocks translated in {sw.Elapsed.TotalMilliseconds:F0} ms " +
            $"({sw.Elapsed.TotalMilliseconds * 1e6 / insns:F0} ns each, {insns * 4 / 1048576.0 / sw.Elapsed.TotalSeconds:F1} MiB of guest code a second), " +
            $"{st.CodeBytes:N0} bytes of x64 ({(double)st.CodeBytes / insns:F1} per instruction) and {st.StubBytes:N0} of stubs; {unknown:N0} words not translated ({100.0 * unknown / (insns + unknown):F1}%)");
        e.Dispose();
        memory.Dispose();
    }
    return 0;
}

static unsafe (ulong Entry, ulong Lo, ulong Hi) Load(byte[] elf, byte* mem)
{
    fixed (byte* f = elf)
    {
        if (*(uint*)f != 0x464C457F || *(ushort*)(f + 18) != 183) throw new InvalidDataException("not an AArch64 ELF");
        ulong entry = *(ulong*)(f + 24), phoff = *(ulong*)(f + 32), lo = ulong.MaxValue, hi = 0;
        int phentsize = *(ushort*)(f + 54), phnum = *(ushort*)(f + 56);
        for (int i = 0; i < phnum; i++)
        {
            byte* ph = f + phoff + (ulong)(i * phentsize);
            if (*(uint*)ph != 1) continue;
            ulong offset = *(ulong*)(ph + 8), vaddr = *(ulong*)(ph + 16), filesz = *(ulong*)(ph + 32), memsz = *(ulong*)(ph + 40);
            new Span<byte>(mem + vaddr, (int)memsz).Clear();
            new ReadOnlySpan<byte>(f + offset, (int)filesz).CopyTo(new Span<byte>(mem + vaddr, (int)filesz));
            lo = Math.Min(lo, vaddr & ~0xFFFUL);
            hi = Math.Max(hi, (vaddr + memsz + 0xFFF) & ~0xFFFUL);
        }
        return (entry, lo, hi);
    }
}

static unsafe ulong SetupStack(byte* mem, ulong top, string[] argv)
{
    ulong p = top - 4096;
    var addrs = new ulong[argv.Length];
    for (int i = 0; i < argv.Length; i++)
    {
        byte[] s = System.Text.Encoding.UTF8.GetBytes(argv[i]);
        addrs[i] = p;
        s.CopyTo(new Span<byte>(mem + p, s.Length));
        mem[p + (ulong)s.Length] = 0;
        p += (ulong)s.Length + 1;
    }
    ulong sp = (top - 8192) & ~15UL;
    ulong* q = (ulong*)(mem + sp);
    *q++ = (ulong)argv.Length;
    foreach (ulong a in addrs) *q++ = a;
    *q++ = 0; *q++ = 0; *q++ = 0; *q++ = 0;
    return sp;
}

// The registers that the program's code names most often.
static unsafe int[] AutoMap(byte[] elf)
{
    var count = new long[32];
    fixed (byte* f = elf)
    {
        ulong phoff = *(ulong*)(f + 32);
        int phentsize = *(ushort*)(f + 54), phnum = *(ushort*)(f + 56);
        for (int i = 0; i < phnum; i++)
        {
            byte* ph = f + phoff + (ulong)(i * phentsize);
            if (*(uint*)ph != 1 || (*(uint*)(ph + 4) & 1) == 0) continue;
            ulong offset = *(ulong*)(ph + 8), filesz = *(ulong*)(ph + 32);
            for (ulong o = 0; o + 4 <= filesz; o += 4)
            {
                uint w = *(uint*)(f + offset + o), op0 = (w >> 25) & 0xF;
                int rd = (int)w & 31, rn = (int)(w >> 5) & 31, rm = (int)(w >> 16) & 31;
                if (op0 is 8 or 9) { count[rd]++; if (((w >> 23) & 7) is 2 or 4 or 6) count[rn]++; }
                else if (op0 is 4 or 6 or 12 or 14) { count[rd]++; count[rn]++; if (((w >> 28) & 3) == 2) count[(int)(w >> 10) & 31]++; }
                else if (op0 is 5 or 13) { count[rd]++; count[rn]++; count[rm]++; }
            }
        }
    }
    int[] top = [.. Enumerable.Range(0, 32).OrderByDescending(r => count[r]).Take(9)];
    Console.Error.WriteLine($"[a64x] registers in host registers: {string.Join(",", top)}");
    return top;
}

/// <summary>Guest memory as one block: every page is where its address says, readable, writable and executable.</summary>
internal sealed unsafe partial class FlatMemory(ulong size) : IGuestPages, IDisposable
{
    public readonly byte* Base = (byte*)Map(size);
    public readonly ulong Size = size;

    public byte* ResolveExec(ulong vpage) => vpage << 12 < Size ? Base + (vpage << 12) : null;
    public byte* ResolveData(ulong vpage, bool write) => vpage << 12 < Size ? Base + (vpage << 12) : null;
    public void Dispose() => munmap((nint)Base, (nuint)Size);

    private static nint Map(ulong size)
    {
        nint p = mmap(0, (nuint)size, 3, 0x4022, -1, 0); // read and write; private, anonymous, no reserve
        return p != -1 ? p : throw new OutOfMemoryException();
    }

    [LibraryImport("libc")] private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);
    [LibraryImport("libc")] private static partial int munmap(nint addr, nuint length);
}

using System.Diagnostics;
using A64x;

// a64x: a prototype that translates AArch64 user code straight to x64 machine code, to measure what such a translator
// costs per instruction and how fast its code runs (docs/guest-cpu-engine.md). It runs a static, freestanding AArch64
// ELF whose only system calls are write, clock_gettime and exit (bench/kb.c, bench/gen-cold.py). Linux x64 only.
//   a64x [options] program [arguments]
//     --soft-tlb          every guest access through an inline software TLB (default: guest address + base)
//     --max-block N       instructions per block at most (default 64)
//     --map LIST|auto     guest registers kept in host registers, the most wanted first (default
//                         31,0,1,8,9,19,20,2,10,21; 31 is SP; nine are used, ten with --soft-tlb); auto takes the
//                         ten that the program's code names most often
//     --abi-flags         assume NZCV is dead across calls and returns
//     --always-save       store NZCV after every instruction that sets it
//     --no-call-ret       guest calls and returns as jumps through the jump cache, not as host calls and returns
//     --lockstep          run Unicorn beside it (libunicorn.so.2 on the library path) and compare all registers after
//                         every block, and the memory at every system call
//     --repeat N          run the program N times in one process (the translations stay)
//     --translate-all FILE [ROUNDS]
//                         translate every instruction of an ELF's executable segments and report the time
unsafe
{
    var opt = new Options();
    bool lockstep = false;
    int repeat = 1, ai = 0;
    for (; ai < args.Length && args[ai].StartsWith("--"); ai++)
    {
        switch (args[ai])
        {
            case "--soft-tlb": opt.SoftTlb = true; break;
            case "--max-block": opt.MaxBlock = int.Parse(args[++ai]); break;
            case "--abi-flags": opt.AbiFlags = true; break;
            case "--always-save": opt.AlwaysSaveFlags = true; break;
            case "--no-call-ret": opt.CallRet = false; break;
            case "--lockstep": lockstep = true; opt.NoChain = true; opt.AlwaysSaveFlags = true; break;
            case "--repeat": repeat = int.Parse(args[++ai]); break;
            case "--translate-all": return TranslateAll(args[++ai], opt, args.Length > ai + 1 ? int.Parse(args[ai + 1]) : 3);
            case "--map": opt.Mapped = args[++ai] == "auto" ? null : [.. args[ai].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)]; break;
            default: Console.Error.WriteLine($"unknown option {args[ai]}"); return 2;
        }
    }
    if (ai >= args.Length) { Console.Error.WriteLine("usage: a64x [options] program [arguments]"); return 2; }
    byte[] elf = File.ReadAllBytes(args[ai]);
    string[] guestArgs = args[ai..];

    const ulong MemSize = 256UL << 20, StackTop = 0x0FF0_0000, StackSize = 1 << 20;
    opt.Mapped ??= AutoMap(elf);
    var e = new Engine(opt, MemSize);
    var stdout = Console.OpenStandardOutput();
    var wall = Stopwatch.StartNew();
    long totalInsns = 0;
    int status = 0;

    for (int round = 0; round < repeat; round++)
    {
        new Span<byte>(e.State, 264).Clear();
        e.Flags = Engine.FlagsImage(0);
        var (entry, lo, hi) = Load(elf, e.Mem);
        ulong sp = SetupStack(e.Mem, StackTop, guestArgs);
        e.X[31] = sp;
        e.Pc = entry;
        e.FillTlb(lo, hi);
        e.FillTlb(StackTop - StackSize, StackTop + 0x10000);
        Lockstep? ls = lockstep ? new Lockstep(e, elf, lo, hi, StackTop - StackSize, StackTop + 0x10000, sp, entry) : null;
        const long Start = 1L << 60;
        e.Budget = Start;
        long seen = 0;
        bool running = true;
        while (running)
        {
            int reason = e.Run();
            long done = Start - e.Budget;
            switch (reason)
            {
                case Engine.ExitLink or Engine.ExitIndirect:
                    ls!.Step(done - seen, syscall: false);
                    break;
                case Engine.ExitSyscall:
                    ls?.Step(done - seen - 1, syscall: true);
                    long nr = (long)e.X[8];
                    ulong x0 = e.X[0], x1 = e.X[1], x2 = e.X[2];
                    switch (nr)
                    {
                        case 64:
                            stdout.Write(new ReadOnlySpan<byte>(e.Mem + x1, (int)x2));
                            e.X[0] = x2;
                            break;
                        case 113:
                            long ns = ls != null ? done : Stopwatch.GetTimestamp() * (1_000_000_000L / Stopwatch.Frequency);
                            *(long*)(e.Mem + x1) = ns / 1_000_000_000;
                            *(long*)(e.Mem + x1 + 8) = ns % 1_000_000_000;
                            e.X[0] = 0;
                            break;
                        case 93 or 94:
                            status = (int)x0;
                            running = false;
                            break;
                        default: throw new NotSupportedException($"system call {nr}");
                    }
                    ls?.AfterSyscall(nr == 113 ? x1 : 0);
                    break;
                case Engine.ExitUnsupported:
                    throw new NotSupportedException($"instruction {e.ReadInsn(e.Pc):x8} at {e.Pc:x} is not translated");
                default:
                    throw new InvalidOperationException($"left generated code for reason {reason} at {e.Pc:x}");
            }
            seen = done;
        }
        totalInsns += Start - e.Budget;
        stdout.Flush();
    }

    wall.Stop();
    double translateMs = e.TranslateTicks * 1000.0 / Stopwatch.Frequency;
    Console.Error.WriteLine($"[a64x] {totalInsns:N0} guest instructions in {wall.Elapsed.TotalMilliseconds:F0} ms " +
        $"({totalInsns / wall.Elapsed.TotalSeconds / 1e6:F0} MIPS, {wall.Elapsed.TotalMilliseconds * 1e6 / totalInsns:F2} ns each)");
    Console.Error.WriteLine($"[a64x] translated {e.TranslatedBlocks:N0} blocks, {e.TranslatedInsns:N0} instructions, {e.CodeBytes:N0} bytes of x64 " +
        $"({(double)e.CodeBytes / Math.Max(1, e.TranslatedInsns):F1} per instruction) and {e.ColdBytes:N0} of stubs in {translateMs:F2} ms " +
        $"({translateMs * 1e6 / Math.Max(1, e.TranslatedInsns):F0} ns per instruction); {e.Exits:N0} exits from generated code");
    return status;
}

// Translates every instruction of a file's executable segments, block after block, to time the translator itself
// and to see how much of real code the translated subset covers.
static unsafe int TranslateAll(string path, Options opt, int rounds)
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
        var e = new Engine(opt, 1UL << 30);
        Load(elf, e.Mem);
        long blocks = 0, insns = 0, unknown = 0;
        var sw = Stopwatch.StartNew();
        foreach (var (start, end) in segments)
        {
            for (ulong pc = (start + 3) & ~3UL; pc + 4 <= end;)
            {
                long before = e.TranslatedInsns;
                e.GetBlock(pc);
                long n = e.TranslatedInsns - before;
                blocks++; insns += n;
                if (n == 0) { unknown++; pc += 4; } else pc += (ulong)n * 4;
            }
        }
        sw.Stop();
        Console.WriteLine($"round {round}: {insns:N0} instructions in {blocks:N0} blocks translated in {sw.Elapsed.TotalMilliseconds:F0} ms " +
            $"({sw.Elapsed.TotalMilliseconds * 1e6 / insns:F0} ns each, {insns * 4 / 1048576.0 / sw.Elapsed.TotalSeconds:F1} MiB of guest code a second), " +
            $"{e.CodeBytes:N0} bytes of x64 ({(double)e.CodeBytes / insns:F1} per instruction) and {e.ColdBytes:N0} of stubs; {unknown:N0} words not translated ({100.0 * unknown / (insns + unknown):F1}%)");
        e.Dispose();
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

// The ten registers that the program's code names most often.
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
    int[] top = [.. Enumerable.Range(0, 32).OrderByDescending(r => count[r]).Take(10)];
    Console.Error.WriteLine($"[a64x] registers in host registers: {string.Join(",", top)}");
    return top;
}

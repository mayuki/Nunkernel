using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// A study of what a cache of translated guest code keyed by the code's contents could take, turned on with
/// NUNKERNEL_KWCACHE=1 on a kernel whose kwemu carries the study's counters (not upstream's: kwemu then calls
/// kw_host_jit_compile with a slot at or above <see cref="EventBase"/> at each decode and each compile, and keeps
/// per block the instructions it ran outside compiled code). Each decoded block is classified by whether its
/// instruction bytes were decoded or compiled before, under the same address space and pc, on the same physical
/// page, or anywhere; the instructions the interpreter then runs in it are counted under that class. With
/// NUNKERNEL_KWCACHE_LOAD / NUNKERNEL_KWCACHE_SAVE the contents of one boot are compared with the previous one.
/// A line "[m] label ..." on the guest's console closes a phase. Raw cells go to stderr as "[kwcache] ..." lines.
/// </summary>
internal static class KwCacheProfile
{
    public const uint EventBase = 0xCAC0_0000, EventDecode = 0xCAC0_0001, EventCompile = 0xCAC0_0002;

    public static readonly bool Enabled = Environment.GetEnvironmentVariable("NUNKERNEL_KWCACHE") == "1";

    // What a cell counts: decodes, the instructions decoded, and instructions run outside compiled code while the
    // block counted down (split by how the block ended), in a block never to be compiled, because the module had not
    // arrived, and after a hand-back. "Cached" is the part of Countdown and Stub whose contents had been compiled by
    // the time they ran, by this block instance earlier (its module was released since) or by another one; it is an
    // upper bound where another instance compiled the contents while this one counted (the class C of a cell, taken
    // at the decode, is the lower bound).
    private enum M { Decodes, DecodedInsns, Countdown, CountdownToNever, Never, Stub, Tail, CountdownCached, StubCached, Count }

    // Seen (S) and compiled (C) classes: 0 no, 1 under the same address space and pc, 2 at the same physical
    // address, 3 the same bytes elsewhere. B: 0 not in the previous boot, 1 decoded there, 2 compiled there.
    private const int Cells = (int)M.Count * 4 * 4 * 3;
    private static int Cell(M m, int s, int c, int b) => (((int)m * 4 + s) * 4 + c) * 3 + b;

    private struct Content
    {
        public long Cold;         // countdown instructions over all instances
        public uint CompiledBy;   // the instance that compiled it first (0: none)
        public byte Flags;        // 1 an instance ended as never-to-be-compiled
        public ushort Ninsn;      // its length in instructions
    }

    private struct Instance
    {
        public ulong Key, Phys, Va;
        public uint Id;
        public byte S, C, B;
        public bool Live, Compiled, HitAtCompile;
    }

    private static readonly Dictionary<ulong, Content> s_content = new(1 << 20);
    private static readonly Dictionary<ulong, byte> s_phys = new(1 << 20), s_prev = [];
    // Under one address space and pc: flags as s_phys (1 decoded, 2 compiled), and its countdown instructions
    private static readonly Dictionary<ulong, (byte Flags, long Cold)> s_va = new(1 << 20);
    private static readonly HashSet<ulong> s_bytes = new(1 << 20);
    private static Instance[] s_inst = [];
    private static readonly long[] s_total = new long[Cells], s_mark = new long[Cells];
    // Compile events: modules (all members' contents compiled before / some / none), members by C and B
    private static readonly long[] s_modules = new long[3], s_modulesMark = new long[3];
    private static readonly long[] s_members = new long[5 * 3], s_membersMark = new long[5 * 3];
    private static long s_otherOffset, s_otherOffsetMark;
    private static uint s_nextId;
    private static int s_phase;
    private static ulong s_acc, s_blocks, s_jitInsns, s_steps, s_jitInsnsMark, s_stepsMark;
    private static uint s_nblocks, s_blockSize, s_jxOff;
    private static readonly StringBuilder s_line = new();
    private static readonly CultureInfo s_ic = CultureInfo.InvariantCulture;

    static KwCacheProfile()
    {
        if (Enabled && Environment.GetEnvironmentVariable("NUNKERNEL_KWCACHE_LOAD") is { Length: > 0 } path && File.Exists(path))
        {
            ReadOnlySpan<byte> data = File.ReadAllBytes(path);
            s_prev.EnsureCapacity(data.Length / 9);
            for (; data.Length >= 9; data = data[9..]) s_prev[BinaryPrimitives.ReadUInt64LittleEndian(data)] = data[8];
            Console.Error.WriteLine(string.Create(s_ic, $"[kwcache] loaded {s_prev.Count:N0} contents of the previous boot"));
        }
    }

    private static ulong Mix(ulong h, ulong v)
    {
        h = (h ^ v) * 0x9E3779B97F4A7C15UL;
        h ^= h >> 29;
        h *= 0xBF58476D1CE4E5B9UL;
        return h ^ (h >> 32);
    }

    /// <summary>kw_host_jit_compile with a slot of the study: never a module.</summary>
    public static void Event(LinearMemory memory, long ptr, long length, uint kind)
    {
        if (!Enabled) return;
        if (kind == EventDecode) Decode(memory, (ulong)ptr);
        else if (kind == EventCompile) Compile(memory, (ulong)ptr, (int)length);
    }

    private static void Decode(LinearMemory memory, ulong p)
    {
        // tier.zig CxRec
        var rec = memory.GetSpan(p, 112);
        uint blk = BinaryPrimitives.ReadUInt32LittleEndian(rec), ninsn = BinaryPrimitives.ReadUInt32LittleEndian(rec[4..]);
        ulong pc = BinaryPrimitives.ReadUInt64LittleEndian(rec[8..]), host = BinaryPrimitives.ReadUInt64LittleEndian(rec[16..]);
        ulong pgd = BinaryPrimitives.ReadUInt64LittleEndian(rec[24..]);
        s_acc = BinaryPrimitives.ReadUInt64LittleEndian(rec[32..]);
        s_nblocks = BinaryPrimitives.ReadUInt32LittleEndian(rec[40..]);
        uint prevSt = BinaryPrimitives.ReadUInt32LittleEndian(rec[44..]);
        s_blocks = BinaryPrimitives.ReadUInt64LittleEndian(rec[48..]);
        s_blockSize = BinaryPrimitives.ReadUInt32LittleEndian(rec[56..]);
        s_jxOff = BinaryPrimitives.ReadUInt32LittleEndian(rec[60..]);
        var a = MemoryMarshal.Cast<byte, ulong>(rec.Slice(64, 32));
        s_jitInsns = BinaryPrimitives.ReadUInt64LittleEndian(rec[96..]);
        s_steps = BinaryPrimitives.ReadUInt64LittleEndian(rec[104..]);
        if (s_inst.Length < s_nblocks) Array.Resize(ref s_inst, (int)s_nblocks);

        ref var inst = ref s_inst[blk];
        if (inst.Live) Flush(ref inst, a[0], a[1], a[2], a[3], prevSt == 0);

        ulong bytes = ninsn;
        foreach (uint w in MemoryMarshal.Cast<byte, uint>(memory.GetSpan(host, (int)ninsn * 4))) bytes = Mix(bytes, w);
        // The key includes the offset in the page: what a cache of translated pages would be keyed by
        ulong key = Mix(bytes, pc & 0xfff), phys = Mix(bytes, host), va = Mix(Mix(bytes, pgd), pc);
        ref var content = ref CollectionsMarshal.GetValueRefOrAddDefault(s_content, key, out bool seen);
        ref byte physFlags = ref CollectionsMarshal.GetValueRefOrAddDefault(s_phys, phys, out bool seenPhys);
        ref byte vaFlags = ref CollectionsMarshal.GetValueRefOrAddDefault(s_va, va, out bool seenVa).Flags;
        if (!s_bytes.Add(bytes) && !seen) s_otherOffset++;
        content.Ninsn = (ushort)ninsn;
        inst = new Instance
        {
            Key = key, Phys = phys, Va = va, Id = ++s_nextId, Live = true,
            S = (byte)(seenVa ? 1 : seenPhys ? 2 : seen ? 3 : 0),
            C = (byte)((vaFlags & 2) != 0 ? 1 : (physFlags & 2) != 0 ? 2 : content.CompiledBy != 0 ? 3 : 0),
            B = (byte)(s_prev.TryGetValue(key, out byte prev) ? ((prev & 2) != 0 ? 2 : 1) : 0),
        };
        physFlags |= 1;
        vaFlags |= 1;
        s_total[Cell(M.Decodes, inst.S, inst.C, inst.B)]++;
        s_total[Cell(M.DecodedInsns, inst.S, inst.C, inst.B)] += ninsn;
    }

    private static void Flush(ref Instance inst, ulong countdown, ulong never, ulong stub, ulong tail, bool endedNever)
    {
        ref var content = ref CollectionsMarshal.GetValueRefOrNullRef(s_content, inst.Key);
        if (endedNever) content.Flags |= 1;
        else
        {
            content.Cold += (long)countdown;
            CollectionsMarshal.GetValueRefOrNullRef(s_va, inst.Va).Cold += (long)countdown;
        }
        s_total[Cell(endedNever ? M.CountdownToNever : M.Countdown, inst.S, inst.C, inst.B)] += (long)countdown;
        s_total[Cell(M.Never, inst.S, inst.C, inst.B)] += (long)never;
        s_total[Cell(M.Stub, inst.S, inst.C, inst.B)] += (long)stub;
        s_total[Cell(M.Tail, inst.S, inst.C, inst.B)] += (long)tail;
        if (!endedNever && content.CompiledBy != 0 && (content.CompiledBy != inst.Id || inst.Compiled))
            s_total[Cell(M.CountdownCached, inst.S, inst.C, inst.B)] += (long)countdown;
        if (inst.HitAtCompile) s_total[Cell(M.StubCached, inst.S, inst.C, inst.B)] += (long)stub;
    }

    private static void Compile(LinearMemory memory, ulong p, int count)
    {
        int hits = 0;
        foreach (uint blk in MemoryMarshal.Cast<byte, uint>(memory.GetSpan(p, count * 4)))
        {
            if (blk >= s_inst.Length || !s_inst[blk].Live) continue;
            ref var inst = ref s_inst[blk];
            ref var content = ref CollectionsMarshal.GetValueRefOrNullRef(s_content, inst.Key);
            ref byte physFlags = ref CollectionsMarshal.GetValueRefOrNullRef(s_phys, inst.Phys);
            ref byte vaFlags = ref CollectionsMarshal.GetValueRefOrNullRef(s_va, inst.Va).Flags;
            // What it ran before this compile is counted before the compile changes its class
            var a = MemoryMarshal.Cast<byte, ulong>(memory.GetSpan(s_acc + blk * 32UL, 32));
            Flush(ref inst, a[0], a[1], a[2], a[3], false);
            a.Clear();
            // 4: compiled again by this very instance (its module was released, or grew)
            int c = inst.Compiled ? 4 : (vaFlags & 2) != 0 ? 1 : (physFlags & 2) != 0 ? 2 : content.CompiledBy != 0 ? 3 : 0;
            s_members[c * 3 + inst.B]++;
            if (c != 0) hits++;
            inst.HitAtCompile = c != 0;
            inst.Compiled = true;
            if (content.CompiledBy == 0) content.CompiledBy = inst.Id;
            physFlags |= 2;
            vaFlags |= 2;
        }
        s_modules[hits == count ? 0 : hits > 0 ? 1 : 2]++;
    }

    /// <summary>Collects what the live blocks have run so far (their counters are cleared in the guest's memory).</summary>
    private static void Collect(LinearMemory memory)
    {
        if (s_acc == 0) return;
        var acc = MemoryMarshal.Cast<byte, ulong>(memory.GetSpan(s_acc, (int)s_nblocks * 32));
        for (int i = 0; i < s_inst.Length; i++)
        {
            if (!s_inst[i].Live) continue;
            var a = acc.Slice(i * 4, 4);
            if ((a[0] | a[1] | a[2] | a[3]) == 0) continue;
            bool never = memory.ReadU32(s_blocks + (ulong)i * s_blockSize + s_jxOff) == 0;
            Flush(ref s_inst[i], a[0], a[1], a[2], a[3], never);
            a.Clear();
        }
    }

    /// <summary>Console output of the guest: a line starting with "[m] " ends a phase named by the rest of it.</summary>
    public static void ConsoleOutput(ReadOnlySpan<byte> data, LinearMemory? memory)
    {
        if (!Enabled || memory is null) return;
        foreach (byte ch in data)
        {
            if (ch != '\n')
            {
                if (s_line.Length < 200 && ch != '\r') s_line.Append((char)ch);
                continue;
            }
            string line = s_line.ToString();
            s_line.Clear();
            // (a prompt without a newline may precede it on the line)
            int at = line.IndexOf("[m] ", StringComparison.Ordinal);
            if (at < 0) continue;
            line = line[at..];
            int rc = line.IndexOf(" rc=", StringComparison.Ordinal);
            Phase(memory, $"{++s_phase}:{(rc > 0 ? line[4..rc] : line[4..]).Trim().Replace(' ', '_')}");
        }
    }

    private static void Phase(LinearMemory memory, string label)
    {
        Collect(memory);
        var w = Console.Error;
        w.WriteLine(string.Create(s_ic, $"[kwcache] phase {label} compiled_insns {s_jitInsns - s_jitInsnsMark} single_steps {s_steps - s_stepsMark} other_offset {s_otherOffset - s_otherOffsetMark} modules {s_modules[0] - s_modulesMark[0]} {s_modules[1] - s_modulesMark[1]} {s_modules[2] - s_modulesMark[2]}"));
        for (int m = 0; m < (int)M.Count; m++)
            for (int s = 0; s < 4; s++)
                for (int c = 0; c < 4; c++)
                    for (int b = 0; b < 3; b++)
                    {
                        int i = Cell((M)m, s, c, b);
                        if (s_total[i] != s_mark[i]) w.WriteLine(string.Create(s_ic, $"[kwcache] cell {label} {(M)m} {s} {c} {b} {s_total[i] - s_mark[i]}"));
                    }
        for (int i = 0; i < s_members.Length; i++)
            if (s_members[i] != s_membersMark[i]) w.WriteLine(string.Create(s_ic, $"[kwcache] cell {label} Members 0 {i / 3} {i % 3} {s_members[i] - s_membersMark[i]}"));
        s_total.CopyTo(s_mark, 0);
        s_members.CopyTo(s_membersMark, 0);
        s_modules.CopyTo(s_modulesMark, 0);
        (s_jitInsnsMark, s_stepsMark, s_otherOffsetMark) = (s_jitInsns, s_steps, s_otherOffset);
    }

    /// <summary>At the kernel's exit: the last phase, what sharing the countdown by contents would leave, the contents for the next boot.</summary>
    public static void Report(LinearMemory memory)
    {
        if (!Enabled || s_acc == 0) return;
        Phase(memory, $"{++s_phase}:(rest)");
        var w = Console.Error;
        w.WriteLine(string.Create(s_ic, $"[kwcache] contents {s_content.Count:N0} (by bytes alone {s_bytes.Count:N0}), at a physical address {s_phys.Count:N0}, under an address space and pc {s_va.Count:N0}; instances {s_nextId:N0}"));
        // Were the countdown kept per contents instead of per block instance: what is left to interpret after T
        // instructions of each contents (T = 0: everything decoded before is compiled, as a cache kept across boots)
        long[] thresholds = [0, 1 << 10, 1 << 12, 1 << 14, 1 << 15, 1 << 16, 1 << 17, 1 << 18];
        long[] beyond = new long[thresholds.Length], beyondPrev = new long[thresholds.Length];
        long[] hot = new long[thresholds.Length], hotInsns = new long[thresholds.Length];
        long cold = 0, coldPrev = 0, coldPrevCompiled = 0, contents = 0, never = 0;
        long allInsns = 0, compiledContents = 0, compiledInsns = 0, inPrev = 0, inPrevInsns = 0;
        foreach (var (key, c) in s_content)
        {
            allInsns += c.Ninsn;
            if (c.CompiledBy != 0) (compiledContents, compiledInsns) = (compiledContents + 1, compiledInsns + c.Ninsn);
            if (s_prev.ContainsKey(key)) (inPrev, inPrevInsns) = (inPrev + 1, inPrevInsns + c.Ninsn);
            if ((c.Flags & 1) != 0) never++;
            if (c.Cold == 0) continue;
            contents++;
            cold += c.Cold;
            bool prev = s_prev.TryGetValue(key, out byte flags);
            if (prev) coldPrev += c.Cold;
            if (prev && (flags & 2) != 0) coldPrevCompiled += c.Cold;
            for (int i = 0; i < thresholds.Length; i++)
            {
                long over = Math.Max(0, c.Cold - thresholds[i]);
                beyond[i] += over;
                if (prev) beyondPrev[i] += over;
                if (over > 0) (hot[i], hotInsns[i]) = (hot[i] + 1, hotInsns[i] + c.Ninsn);
            }
        }
        w.WriteLine(string.Create(s_ic, $"[kwcache] countdown instructions by contents: {cold:N0} in {contents:N0} contents ({never:N0} contents ended never-to-be-compiled); in contents of the previous boot {coldPrev:N0}, compiled there {coldPrevCompiled:N0}"));
        for (int i = 0; i < thresholds.Length; i++)
            w.WriteLine(string.Create(s_ic, $"[kwcache] shared countdown T={thresholds[i]}: beyond T {beyond[i]:N0} ({beyond[i] * 100.0 / Math.Max(cold, 1):F1}%), of contents of the previous boot {beyondPrev[i]:N0}; contents beyond T {hot[i]:N0} with {hotInsns[i]:N0} instructions of code"));
        // The same per address space and pc: what never forgetting a block's countdown or code within a process would take
        long[] beyondVa = new long[thresholds.Length];
        foreach (var (_, v) in s_va)
            for (int i = 0; i < thresholds.Length; i++) beyondVa[i] += Math.Max(0, v.Cold - thresholds[i]);
        for (int i = 0; i < thresholds.Length; i++)
            w.WriteLine(string.Create(s_ic, $"[kwcache] countdown kept per address space and pc T={thresholds[i]}: beyond T {beyondVa[i]:N0} ({beyondVa[i] * 100.0 / Math.Max(cold, 1):F1}%)"));
        w.WriteLine(string.Create(s_ic, $"[kwcache] code: {s_content.Count:N0} contents hold {allInsns:N0} instructions; compiled {compiledContents:N0} contents with {compiledInsns:N0} instructions; in the previous boot {inPrev:N0} contents with {inPrevInsns:N0} instructions"));
        if (Environment.GetEnvironmentVariable("NUNKERNEL_KWCACHE_SAVE") is { Length: > 0 } path)
        {
            using var file = new BinaryWriter(File.Create(path));
            foreach (var (key, c) in s_content)
            {
                file.Write(key);
                file.Write((byte)(1 | (c.CompiledBy != 0 ? 2 : 0)));
            }
            w.WriteLine(string.Create(s_ic, $"[kwcache] saved {s_content.Count:N0} contents to {path}"));
        }
    }
}

// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Text;

namespace Nunkernel.GuestCpu;

/// <summary>
/// Puts the engine behind the kernel's guest CPU without building the kernel again: the functions of kwemu's contract
/// with the kernel (upstream include/kw_emu.h) that run guest code and flush its TLBs are functions of the kernel's
/// Wasm, found by name, and their bodies are rewritten to call this side (<see cref="KernelCpu"/>) first.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>kwemu's run loop (<c>.La64.tier.run</c>, or <c>kw_run</c> where the build keeps it) becomes a call of
/// <see cref="KernelCpu"/>, and its body is kept as one more function, exported as <see cref="RunExport"/>: the engine
/// runs the guest's code, and kwemu's loop is called only where the engine is told to leave it a part
/// (NUNKERNEL_CPU_KWEMU=1).</item>
/// <item><c>kw_set_pgd</c>, <c>kw_flush_tlb_all</c> (or the <c>Cpu.flushAll</c> it is inlined to) and
/// <c>kw_flush_tlb_range</c> call <see cref="KernelCpu"/>, with their CPU, and go on as before. The flush of
/// everything is also exported (<see cref="FlushExport"/>): it is called where kwemu must forget what it decoded.</item>
/// </list>
/// The calls go through an import the kernel has already, <c>kw_host_jit_compile</c>, with a slot number that kwemu
/// never uses: its JIT is off when the engine runs guest code, so the import is free, and nothing else in the module
/// moves (a new import would renumber every function). The host binds that import to
/// <see cref="KernelCpu.Seat.Hook"/> and does nothing else with it: until the kernel is built with this assembly in
/// it, an import is the one way from the kernel's code to its own CPU.
/// </remarks>
public static class KernelCpuHooks
{
    /// <summary>
    /// The module of the imports that are the contract's functions in a kernel that has no kwemu in it
    /// (kernel/cpu/kw_emu.c). Such a kernel calls <see cref="KernelCpu"/> by them and has nothing to rewrite.
    /// </summary>
    public const string ImportModule = "kw_emu";

    /// <summary>The export of kwemu's own run loop in a rewritten kernel: (cpu, regs) -> event.</summary>
    public const string RunExport = "nunkernel_kw_run";

    /// <summary>The export of kwemu's flush of a CPU's TLBs in a rewritten kernel: (cpu). It calls the host like any flush.</summary>
    public const string FlushExport = "nunkernel_kw_flush";

    /// <summary>Slot numbers of <c>kw_host_jit_compile</c> that are calls from the rewritten functions.</summary>
    /// <remarks>
    /// <see cref="SlotRun"/>: (cpu, regs), the result is the event. <see cref="SlotFlushAll"/>: (cpu).
    /// <see cref="SlotFlushFrom"/> and then <see cref="SlotFlushTo"/>: (cpu, start) and (cpu, end) of a range.
    /// <see cref="SlotSetPgd"/>: (cpu) where the kernel's kw_set_pgd has the CPU as its first parameter (the kernel
    /// for several CPUs; the one for a single CPU knows its CPU and passes the page table's root there, which the
    /// host takes for no CPU): another address space is about to be the CPU's, and the flush of everything that
    /// follows, if it does, is that change's own.
    /// </remarks>
    public const int SlotRun = -0x4E4B0001, SlotFlushAll = -0x4E4B0002, SlotFlushFrom = -0x4E4B0003, SlotFlushTo = -0x4E4B0004,
        SlotSetPgd = -0x4E4B0005;

    private static readonly string[] s_run = [".La64.tier.run", "kw_run"];
    private static readonly string[] s_flushAll = ["kw_set_pgd", "kw_flush_tlb_all", ".Lemu.kwemu.Cpu.flushAll"];
    private const string FlushRange = "kw_flush_tlb_range";
    private const byte I32 = 0x7F, I64 = 0x7E;

    /// <summary>
    /// The kernel with its guest CPU's functions rewritten, or null (and why) when it does not have them as this
    /// expects. A kernel whose CPU is outside its module (<see cref="ImportModule"/>) is returned as it is.
    /// </summary>
    public static byte[]? Rewrite(ReadOnlySpan<byte> wasm, out string? reason)
    {
        try
        {
            return RewriteCore(wasm, out reason);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException or OverflowException)
        {
            reason = $"the module cannot be read ({ex.Message})";
            return null;
        }
    }

    private static byte[]? RewriteCore(ReadOnlySpan<byte> wasm, out string? reason)
    {
        reason = null;
        if (wasm.Length < 8 || wasm[0] != 0 || wasm[1] != (byte)'a' || wasm[2] != (byte)'s' || wasm[3] != (byte)'m')
            throw new InvalidDataException("not a wasm module");

        // The sections, and of those that matter what they hold.
        var sections = new List<(byte Id, int Start, int End)>();
        var types = new List<(byte[] Params, byte[] Results)>();
        var funcTypes = new List<int>();
        var bodies = new List<(int Start, int End)>();
        var names = new Dictionary<string, int>();
        int importedFunctions = 0, compileImport = -1;
        bool own = false; // (the kernel's CPU is outside its module already: it imports the contract's functions)
        for (int i = 8; i < wasm.Length;)
        {
            byte id = wasm[i++];
            int size = (int)ReadU32(wasm, ref i), start = i, end = i + size;
            sections.Add((id, start, end));
            int p = start;
            switch (id)
            {
                case 1:
                    for (uint n = ReadU32(wasm, ref p); n > 0; n--)
                    {
                        if (wasm[p++] != 0x60) throw new InvalidDataException("a type that is not a function type");
                        byte[] ps = wasm.Slice(p + 1, wasm[p]).ToArray(); p += 1 + ps.Length; // fewer than 128 parameters
                        byte[] rs = wasm.Slice(p + 1, wasm[p]).ToArray(); p += 1 + rs.Length;
                        types.Add((ps, rs));
                    }
                    break;
                case 2:
                    for (uint n = ReadU32(wasm, ref p); n > 0; n--)
                    {
                        string module = ReadName(wasm, ref p), name = ReadName(wasm, ref p);
                        switch (wasm[p++])
                        {
                            case 0:
                                ReadU32(wasm, ref p);
                                if (module == "unkernel" && name == "kw_host_jit_compile") compileImport = importedFunctions;
                                own |= module == ImportModule;
                                importedFunctions++;
                                break;
                            case 1: p++; SkipLimits(wasm, ref p); break;
                            case 2: SkipLimits(wasm, ref p); break;
                            case 3: p += 2; break;
                            default: throw new InvalidDataException("an import of an unknown kind");
                        }
                    }
                    break;
                case 3:
                    for (uint n = ReadU32(wasm, ref p); n > 0; n--) funcTypes.Add((int)ReadU32(wasm, ref p));
                    break;
                case 10:
                    for (uint n = ReadU32(wasm, ref p); n > 0; n--)
                    {
                        int length = (int)ReadU32(wasm, ref p);
                        bodies.Add((p, p + length));
                        p += length;
                    }
                    break;
                case 0:
                    if (ReadName(wasm, ref p) != "name") break;
                    while (p < end)
                    {
                        byte sub = wasm[p++];
                        int subEnd = (int)ReadU32(wasm, ref p) + p;
                        if (sub == 1)
                            for (uint n = ReadU32(wasm, ref p); n > 0; n--)
                            {
                                int index = (int)ReadU32(wasm, ref p);
                                names[ReadName(wasm, ref p)] = index;
                            }
                        p = subEnd;
                    }
                    break;
            }
            i = end;
        }
        if (own) return wasm.ToArray();
        if (compileImport < 0) { reason = "it does not import kw_host_jit_compile"; return null; }
        if (bodies.Count != funcTypes.Count) throw new InvalidDataException("function and code sections differ");

        int Defined(string name) => names.TryGetValue(name, out int index) && index >= importedFunctions ? index - importedFunctions : -1;
        bool Is(int defined, params byte[] ps) => types[funcTypes[defined]].Params.AsSpan().SequenceEqual(ps);

        int run = s_run.Select(Defined).FirstOrDefault(d => d >= 0, -1);
        if (run < 0) { reason = "it has no function named .La64.tier.run or kw_run"; return null; }
        if (!Is(run, I64, I64) || !types[funcTypes[run]].Results.AsSpan().SequenceEqual([I32]))
        {
            reason = "its run loop is not (cpu, regs) -> event";
            return null;
        }
        int[] flushAll = [.. s_flushAll.Select(Defined).Where(d => d >= 0)];
        int flushRange = Defined(FlushRange), setPgd = Defined("kw_set_pgd");
        // Without the flushes the host would run code of mappings that are gone.
        if (flushRange < 0 || !names.ContainsKey("kw_set_pgd") || flushAll.Length < 2)
        {
            reason = "it does not have kw_set_pgd, kw_flush_tlb_all (or Cpu.flushAll) and kw_flush_tlb_range as functions";
            return null;
        }
        // The flush for the host to call: of one CPU, and of nothing but its TLBs
        int flushExport = new[] { "kw_flush_tlb_all", ".Lemu.kwemu.Cpu.flushAll" }.Select(Defined)
            .FirstOrDefault(d => d >= 0 && Is(d, I64) && types[funcTypes[d]].Results.Length == 0, -1);
        if (flushExport < 0) { reason = "its flush of a CPU's TLBs is not (cpu)"; return null; }

        // Call the host: kw_host_jit_compile(a, b, slot, 0), its result dropped unless it is the function's own.
        byte[] Call(int slot, bool drop, params int[] locals)
        {
            var code = new List<byte>();
            for (int k = 0; k < 2; k++)
            {
                if (k < locals.Length) { code.Add(0x20); WriteU32(code, (uint)locals[k]); }
                else { code.Add(0x42); code.Add(0); }
            }
            code.Add(0x41); WriteS32(code, slot);
            code.Add(0x41); code.Add(0);
            code.Add(0x10); WriteU32(code, (uint)compileImport);
            if (drop) code.Add(0x1A);
            return [.. code];
        }

        var output = new List<byte>(wasm.Length + 32768);
        output.AddRange(wasm[..8]);
        foreach (var (id, start, end) in sections)
        {
            var payload = new List<byte>();
            int p = start;
            switch (id)
            {
                case 3:
                    WriteU32(payload, ReadU32(wasm, ref p) + 1);
                    payload.AddRange(wasm[p..end]);
                    WriteU32(payload, (uint)funcTypes[run]);
                    break;
                case 7:
                    WriteU32(payload, ReadU32(wasm, ref p) + 2);
                    payload.AddRange(wasm[p..end]);
                    WriteName(payload, RunExport);
                    payload.Add(0);
                    WriteU32(payload, (uint)(importedFunctions + funcTypes.Count));
                    WriteName(payload, FlushExport);
                    payload.Add(0);
                    WriteU32(payload, (uint)(importedFunctions + flushExport));
                    break;
                case 10:
                    WriteU32(payload, (uint)bodies.Count + 1);
                    for (int f = 0; f < bodies.Count; f++)
                    {
                        var (bodyStart, bodyEnd) = bodies[f];
                        var body = new List<byte>();
                        if (f == run)
                        {
                            body.Add(0); // no locals
                            body.AddRange(Call(SlotRun, drop: false, 0, 1));
                            body.Add(0x0B);
                        }
                        else if (f == flushRange || flushAll.Contains(f))
                        {
                            // Behind the declarations of its locals, before its own code
                            int q = bodyStart;
                            for (uint n = ReadU32(wasm, ref q); n > 0; n--) { ReadU32(wasm, ref q); q++; }
                            body.AddRange(wasm[bodyStart..q]);
                            if (f == flushRange && Is(f, I64, I64, I64))
                            {
                                body.AddRange(Call(SlotFlushFrom, drop: true, 0, 1));
                                body.AddRange(Call(SlotFlushTo, drop: true, 0, 2));
                            }
                            else body.AddRange(Call(f == setPgd ? SlotSetPgd : SlotFlushAll, drop: true, 0));
                            body.AddRange(wasm[q..bodyEnd]);
                        }
                        else body.AddRange(wasm[bodyStart..bodyEnd]);
                        WriteU32(payload, (uint)body.Count);
                        payload.AddRange(body);
                    }
                    WriteU32(payload, (uint)(bodies[run].End - bodies[run].Start));
                    payload.AddRange(wasm[bodies[run].Start..bodies[run].End]);
                    break;
                default:
                    payload.AddRange(wasm[start..end]);
                    break;
            }
            output.Add(id);
            WriteU32(output, (uint)payload.Count);
            output.AddRange(payload);
        }
        return [.. output];
    }

    private static uint ReadU32(ReadOnlySpan<byte> b, ref int i)
    {
        uint value = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte c = b[i++];
            value |= (uint)(c & 0x7F) << shift;
            if (c < 0x80) return value;
        }
    }

    private static string ReadName(ReadOnlySpan<byte> b, ref int i)
    {
        int length = (int)ReadU32(b, ref i);
        string s = Encoding.UTF8.GetString(b.Slice(i, length));
        i += length;
        return s;
    }

    private static void SkipLimits(ReadOnlySpan<byte> b, ref int i)
    {
        byte flags = b[i++];
        ReadU32(b, ref i);
        if ((flags & 1) != 0) ReadU32(b, ref i);
    }

    private static void WriteU32(List<byte> o, uint value)
    {
        for (; value >= 0x80; value >>= 7) o.Add((byte)(value | 0x80));
        o.Add((byte)value);
    }

    private static void WriteS32(List<byte> o, int value)
    {
        while (true)
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if ((value == 0 && (b & 0x40) == 0) || (value == -1 && (b & 0x40) != 0)) { o.Add(b); return; }
            o.Add((byte)(b | 0x80));
        }
    }

    private static void WriteName(List<byte> o, string name)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        WriteU32(o, (uint)utf8.Length);
        o.AddRange(utf8);
    }
}

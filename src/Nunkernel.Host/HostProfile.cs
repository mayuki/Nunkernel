using System.Diagnostics;
using System.Globalization;
using System.Text;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// Diagnostic counters for finding where a guest's time goes, turned on with the environment variable
/// NUNKERNEL_PROFILE (1: a summary when the kernel exits; N &gt; 1: also a line every N ms). They tell waiting from
/// running: the kernel's thread is either idle in poll_oneoff (the guest waits for the host: 9p replies, block
/// requests, timers) or running guest code (the kernel, kwemu's interpreter, the guest JIT's modules). The 9p server,
/// kwblk and the guest JIT's queue report what they spent on their side. Off, every hook is a test of a static
/// read-only field.
/// </summary>
internal static class HostProfile
{
    public static readonly bool Enabled;

    /// <summary>
    /// <c>NUNKERNEL_KWSTATS=1</c> with a kernel whose kwemu was built with <c>-Dkwemu-stats</c>: prints its block-cache
    /// counters at exit, read as upstream's host does (js/core/jit.ts, kwemuStats): kw_debug_stats copies them into
    /// an emit buffer, which is free outside a compile. <paramref name="buffers"/>: each CPU's emit buffer (0: that
    /// CPU compiled nothing), which is how its struct kw_cpu is found; the first one takes every CPU's copy.
    /// </summary>
    public static void KwemuStats(WasmInstance instance, LinearMemory memory, long[] buffers)
    {
        if (Environment.GetEnvironmentVariable("NUNKERNEL_KWSTATS") != "1") return;
        long scratch = buffers.FirstOrDefault(b => b != 0);
        if (scratch == 0 || !instance.HasExport("kw_debug_stats") || !instance.HasExport("kw_debug_cpu_of_jit_buf"))
        {
            Console.Error.WriteLine("[kwstats] no counters (not a -Dkwemu-stats kernel, or nothing was compiled)");
            return;
        }
        var cpuOf = instance.GetFunction<Func<long, long>>("kw_debug_cpu_of_jit_buf");
        var copy = instance.GetFunction<Action<long, long>>("kw_debug_stats");
        for (int n = 0; n < buffers.Length; n++)
        {
            if (buffers[n] == 0) continue;
            long cpu = cpuOf(buffers[n]);
            copy(cpu, scratch);
            KwemuStats(memory, cpu, scratch, buffers.Length > 1 ? $"[kwstats cpu{n}]" : "[kwstats]");
        }
    }

    private static void KwemuStats(LinearMemory memory, long cpu, long buffer, string tag)
    {
        ulong W(int i) => memory.ReadU64((ulong)buffer + (ulong)(8 * i));
        const int Ar = 11 + 150; // tier.zig Ar, in the tail of op_hist
        ulong icount = memory.ReadU64((ulong)cpu + 32), jitInsns = W(11 + 192), decoded = W(2), blockInsns = W(5);
        var ic = CultureInfo.InvariantCulture;
        Console.Error.WriteLine(string.Create(ic,
            $"{tag} instructions {icount:N0}: compiled {jitInsns:N0} ({jitInsns * 100.0 / Math.Max(icount, 1):F1}%), interpreted blocks {W(4):N0} with {blockInsns:N0} instructions"));
        Console.Error.WriteLine(string.Create(ic,
            $"{tag} decodes {decoded:N0} (one per {icount / Math.Max(decoded, 1):N0} instructions), op slots {W(Ar + 11):N0}; nursery resets {W(Ar + 0):N0}, tenured resets {W(Ar + 5):N0}"));
        Console.Error.WriteLine(string.Create(ic,
            $"{tag} decodes by what the table held: discarded by a reset {W(Ar + 6):N0}, changed {W(Ar + 7):N0}, other host {W(Ar + 8):N0}, another block {W(Ar + 9):N0}, empty {W(Ar + 10):N0}"));
        Console.Error.WriteLine(string.Create(ic,
            $"{tag} slow lookups {W(0):N0}, revalidated {W(1):N0}, single steps {W(6):N0}, walks r/w/x {W(7):N0}/{W(8):N0}/{W(9):N0}, hand-backs {W(11 + 193):N0}; compiled blocks {W(Ar + 13):N0}, tenured evicted {W(Ar + 14):N0} ({W(Ar + 15):N0} compiled)"));
        // Raw arrays, named offline: hand-backs per op kind (ops.H), why instructions ran outside compiled code and
        // the JIT core's counters (tier.zig Ax, 0..18), entries and exits of compiled code (jitcore.zig Jx).
        const int Hb = 11 + 192 + 2, Ax = Hb + 192, Jx = Ax + 40;
        // 0..89: hand-backs per op kind; 100..: kwemu.zig Gx (code stores, marks, victims, other CPUs); 160..: jitcore.zig Cx.
        Console.Error.WriteLine($"{tag} hb " + string.Join(' ', Enumerable.Range(0, 192).Where(i => W(Hb + i) != 0)
            .Select(i => string.Create(ic, $"{i}={W(Hb + i)}"))));
        Console.Error.WriteLine($"{tag} ax " + string.Join(' ', Enumerable.Range(0, 29).Select(i => string.Create(ic, $"{i}={W(Ax + i)}"))));
        Console.Error.WriteLine($"{tag} jx " + string.Join(' ', Enumerable.Range(0, 64).Where(i => W(Jx + i) != 0).Select(i => string.Create(ic, $"{i}={W(Jx + i)}"))));
        // hb[170..176]: counters added to kwemu for this investigation (not upstream's): calls that ended in a slot's stub;
        // calls into a slot kwemu had freed, or whose member list does not name the entered block
        ulong stub = W(Hb + 170), all = W(11 + 193);
        if (stub + W(Hb + 173) + W(Hb + 174) > 0)
            Console.Error.WriteLine(string.Create(ic,
                $"{tag} calls into compiled code {W(Jx + 0):N0}; hand-backs {all:N0}: {stub:N0} ({stub * 100.0 / Math.Max(all, 1):F1}%) from a stub, the code not in its slot yet ({W(Hb + 172):N0} of them reached by chaining; their blocks hold {W(Hb + 171):N0} instructions), {W(Hb + 173):N0} real ones at op 0, {W(Hb + 174):N0} at a later op"));
        Console.Error.WriteLine(string.Create(ic,
            $"{tag} calls into a slot kwemu had freed {W(Hb + 175):N0}, into a slot whose member list does not name the block {W(Hb + 176):N0}; kwemu's compiles {W(Ax + 10):N0}, frees {W(Ax + 15):N0}"));
    }
    private static readonly int s_interval;

    private static long s_idleCount, s_idleTicks;
    private static readonly long[] s_p9Count = new long[256], s_p9Ticks = new long[256], s_p9Bytes = new long[256];
    private static long s_p9WriteTicks;
    private static long s_blockSubmits, s_blockBytes, s_blockAsync, s_blockTicks;
    private static long s_jitQueued, s_jitPending, s_jitWaitTicks, s_jitWaitMax, s_jitCompiled, s_jitTicks;

    private static long s_start, s_last;
    private static long s_lastIdle, s_lastIdleCount, s_lastP9, s_lastP9Ticks, s_lastJit, s_lastBlock;
    private static Timer? s_timer;

    static HostProfile()
    {
        string? v = Environment.GetEnvironmentVariable("NUNKERNEL_PROFILE");
        if (string.IsNullOrEmpty(v) || v == "0") return;
        Enabled = true;
        s_interval = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 1 ? n : 0;
    }

    /// <summary>A timestamp, or 0 when profiling is off.</summary>
    public static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public static void Start()
    {
        if (!Enabled) return;
        s_start = s_last = Stopwatch.GetTimestamp();
        if (s_interval > 0) s_timer = new Timer(_ => Tick(), null, s_interval, s_interval);
    }

    /// <summary>The kernel waited in poll_oneoff since <paramref name="start"/>.</summary>
    public static void Idle(long start)
    {
        Interlocked.Add(ref s_idleTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref s_idleCount);
    }

    /// <summary>A 9p request of <paramref name="type"/> was served from <paramref name="start"/> to <paramref name="end"/>.</summary>
    public static void P9Served(byte type, long start, long end, int replyBytes)
    {
        Interlocked.Increment(ref s_p9Count[type]);
        Interlocked.Add(ref s_p9Ticks[type], end - start);
        Interlocked.Add(ref s_p9Bytes[type], replyBytes);
    }

    /// <summary>A 9p reply was handed to vsock (which may wait for the guest's credit) from <paramref name="start"/>.</summary>
    public static void P9Written(long start) => Interlocked.Add(ref s_p9WriteTicks, Stopwatch.GetTimestamp() - start);

    public static void BlockSubmitted(long bytes, long start, bool async)
    {
        Interlocked.Increment(ref s_blockSubmits);
        Interlocked.Add(ref s_blockBytes, bytes);
        Interlocked.Add(ref s_blockTicks, Stopwatch.GetTimestamp() - start);
        if (async) Interlocked.Increment(ref s_blockAsync);
    }

    public static void JitQueued()
    {
        Interlocked.Increment(ref s_jitQueued);
        Interlocked.Increment(ref s_jitPending);
    }

    /// <summary>A compiler thread took a module queued at <paramref name="queued"/>.</summary>
    public static void JitDequeued(long queued)
    {
        long wait = Stopwatch.GetTimestamp() - queued;
        Interlocked.Add(ref s_jitWaitTicks, wait);
        Interlocked.Decrement(ref s_jitPending);
        long max;
        while (wait > (max = Interlocked.Read(ref s_jitWaitMax)) && Interlocked.CompareExchange(ref s_jitWaitMax, wait, max) != max)
        {
        }
    }

    public static void JitCompiled(long ticks)
    {
        Interlocked.Increment(ref s_jitCompiled);
        Interlocked.Add(ref s_jitTicks, ticks);
    }

    // From kw_host_jit_compile to the code in its slot: while that lasts, calls into the slot end in its stub
    private static readonly long[] s_jitWindow = new long[7];
    private static readonly int[] s_jitWindowMs = [5, 10, 20, 50, 100, 500];
    private static long s_jitWindowTicks, s_jitInstalled;

    /// <summary>The code of a module queued at <paramref name="queued"/> is in its slot.</summary>
    public static void JitInstalled(long queued)
    {
        long ticks = Stopwatch.GetTimestamp() - queued;
        Interlocked.Add(ref s_jitWindowTicks, ticks);
        Interlocked.Increment(ref s_jitInstalled);
        double ms = Ms(ticks);
        int bucket = 0;
        while (bucket < s_jitWindowMs.Length && ms >= s_jitWindowMs[bucket]) bucket++;
        Interlocked.Increment(ref s_jitWindow[bucket]);
    }

    // Why kwemu gives slots back: the kernel's call stack at each kw_host_jit_free (the kernel is CIL, so its functions
    // are frames of their own), how long the slot had held a module and how many slots were taken at the time.
    private static readonly bool s_stacks = Environment.GetEnvironmentVariable("NUNKERNEL_PROFILE_STACKS") == "1";
    private static readonly long[] s_slotSince = new long[1 << 16];
    private static readonly Dictionary<string, FreeSite> s_freeSites = [];
    private static readonly Lock s_freeLock = new();
    private static readonly long[] s_lifetimeBuckets = new long[6]; // < 10 ms, 100 ms, 1 s, 10 s, 100 s, more
    private static long s_jitTaken, s_jitReplaced, s_jitLiveMax, s_jitFreeLiveSum, s_jitFrees;
    private static string? s_lastFreeSite;
    private static long s_lastFreeAt;

    private sealed class FreeSite
    {
        public long Frees, Bursts, LiveSum, LifetimeTicks, ComeBack, ComeBackBytes, ThenCompiled;
    }

    // kwemu's decoded-block ring (its fields at NUNKERNEL_PROFILE_KWCPU + 144: base, head, tail, mask; the address of
    // kwemu's Cpu is specific to a kernel build): how much was decoded into it, against its size
    private static readonly ulong s_kwCpu = ulong.TryParse(Environment.GetEnvironmentVariable("NUNKERNEL_PROFILE_KWCPU"), out ulong a) ? a : 0;
    private static Nunkernel.Runtime.Execution.LinearMemory? s_memory;
    private static ulong s_ringLast, s_ringTotal, s_ringResets, s_lowLast, s_lowFlushes;

    // An experiment: NUNKERNEL_KW_RING=BASE:SIZE moves kwemu's ring of decoded ops to entries BASE..BASE+SIZE-1 of its
    // entry table (Cpu + 1967880, 16 bytes an entry, 458,752 entries up to Cpu + 9307912; kwemu's own: 327680:131072).
    // Applied in kw_host_jit_caps, which kw_cpu_setup calls right after resetCache, while the ring is empty.
    private const ulong RingTable = 1967880, RingEntries = 458_752;
    private static bool s_tuned;

    public static void TuneKwemu(Nunkernel.Runtime.Execution.LinearMemory memory)
    {
        string? spec = Environment.GetEnvironmentVariable("NUNKERNEL_KW_RING");
        if (s_kwCpu == 0 || string.IsNullOrEmpty(spec) || s_tuned) return;
        s_tuned = true;
        var parts = spec.Split(':');
        ulong newBase = ulong.Parse(parts[0], CultureInfo.InvariantCulture), size = ulong.Parse(parts[1], CultureInfo.InvariantCulture);
        if (!ulong.IsPow2(size) || newBase + size > RingEntries) throw new ArgumentException($"bad ring {spec}");
        var f = memory.GetSpan(s_kwCpu + 144, 32);
        ulong ringBase = BitConverter.ToUInt64(f), head = BitConverter.ToUInt64(f[8..]), tail = BitConverter.ToUInt64(f[16..]), mask = BitConverter.ToUInt64(f[24..]);
        if (head != ringBase || tail != ringBase)
        {
            Console.Error.WriteLine($"[kwring] not empty (base {ringBase}, head {head}, tail {tail}); left as it is");
            return;
        }
        BitConverter.TryWriteBytes(f, newBase);
        BitConverter.TryWriteBytes(f[8..], newBase);
        BitConverter.TryWriteBytes(f[16..], newBase);
        BitConverter.TryWriteBytes(f[24..], size - 1);
        Console.Error.WriteLine($"[kwring] ring moved from {ringBase}+{mask + 1} to {newBase}+{size}");
    }

    /// <summary>How many of the entry table's entries in [from, to) are not all zero (to see which kwemu uses).</summary>
    private static long NonZeroEntries(ulong from, ulong to)
    {
        long n = 0;
        var table = s_memory!.GetSpan(s_kwCpu + RingTable + from * 16, checked((int)((to - from) * 16)));
        for (int i = 0; i < table.Length; i += 16)
            if (table.Slice(i, 16).IndexOfAnyExcept((byte)0) >= 0) n++;
        return n;
    }

    /// <summary>Follows kwemu's decoded-block ring (when NUNKERNEL_PROFILE_KWCPU gives the address of its Cpu).</summary>
    public static void KwemuRing(Nunkernel.Runtime.Execution.LinearMemory memory)
    {
        if (s_kwCpu == 0) return;
        s_memory ??= memory;
        var f = memory.GetSpan(s_kwCpu + 144, 32);
        ulong ringBase = BitConverter.ToUInt64(f), head = BitConverter.ToUInt64(f[8..]);
        lock (s_freeLock)
        {
            if (s_ringLast == 0) s_ringLast = head;
            if (head >= s_ringLast) s_ringTotal += head - s_ringLast;
            else
            {
                s_ringResets++;
                s_ringTotal += head - ringBase;
            }
            s_ringLast = head;
            // Cpu + 136: where the next block decoded for the interpreter goes, below the ring; back to 0 when that area is flushed
            ulong low = BitConverter.ToUInt64(memory.GetSpan(s_kwCpu + 136, 8));
            if (low < s_lowLast) s_lowFlushes++;
            s_lowLast = low;
        }
    }

    // Modules compiled again: the SHA-256 of each module's bytes, and for one given back, where it was given back
    private static readonly UInt128[] s_slotHash = new UInt128[1 << 16];
    private static readonly Dictionary<UInt128, string?> s_modules = [];
    private static long s_jitRepeats, s_jitRepeatBytes, s_jitBytes, s_jitRepeatLive;

    /// <summary>kwemu asked for <paramref name="module"/> in <paramref name="slot"/> (<paramref name="replaced"/>: it still held one).</summary>
    public static void JitTaken(int slot, bool replaced, int live, byte[] module)
    {
        Interlocked.Increment(ref s_jitTaken);
        if (replaced) Interlocked.Increment(ref s_jitReplaced);
        Span<byte> sha = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(module, sha);
        var hash = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(sha);
        lock (s_freeLock)
        {
            // A free that this compile follows within a millisecond (a region torn down to be built again)
            if (s_lastFreeSite is not null && Ms(Stopwatch.GetTimestamp() - s_lastFreeAt) < 1 && s_freeSites.TryGetValue(s_lastFreeSite, out var last))
                last.ThenCompiled++;
            s_lastFreeSite = null;
            s_jitBytes += module.Length;
            if (s_modules.TryGetValue(hash, out string? freedBy))
            {
                s_jitRepeats++;
                s_jitRepeatBytes += module.Length;
                if (freedBy is not null && s_freeSites.TryGetValue(freedBy, out var site))
                {
                    site.ComeBack++;
                    site.ComeBackBytes += module.Length;
                }
                else if (freedBy is null) s_jitRepeatLive++;
            }
            s_modules[hash] = null;
            if ((uint)slot < (uint)s_slotHash.Length) s_slotHash[slot] = hash;
        }
        if ((uint)slot < (uint)s_slotSince.Length) s_slotSince[slot] = Stopwatch.GetTimestamp();
        long max;
        while (live > (max = Interlocked.Read(ref s_jitLiveMax)) && Interlocked.CompareExchange(ref s_jitLiveMax, live, max) != max)
        {
        }
    }

    /// <summary>kwemu gave <paramref name="slot"/> back; <paramref name="live"/> slots remain taken.</summary>
    public static void JitFreed(int slot, int live)
    {
        long now = Stopwatch.GetTimestamp();
        long lifetime = (uint)slot < (uint)s_slotSince.Length && s_slotSince[slot] != 0 ? now - s_slotSince[slot] : 0;
        string site = s_stacks ? FreeSiteOf(new StackTrace(1, false)) : "(NUNKERNEL_PROFILE_STACKS=1 for the call stack)";
        double ms = Ms(lifetime);
        int bucket = ms < 10 ? 0 : ms < 100 ? 1 : ms < 1000 ? 2 : ms < 10_000 ? 3 : ms < 100_000 ? 4 : 5;
        lock (s_freeLock)
        {
            if (!s_freeSites.TryGetValue(site, out var s)) s_freeSites[site] = s = new FreeSite();
            s.Frees++;
            s.LiveSum += live;
            s.LifetimeTicks += lifetime;
            // Frees from the same place less than a millisecond apart are one burst (one flush giving back many slots)
            if (site != s_lastFreeSite || Ms(now - s_lastFreeAt) > 1) s.Bursts++;
            s_lastFreeSite = site;
            s_lastFreeAt = now;
            s_lifetimeBuckets[bucket]++;
            s_jitFrees++;
            s_jitFreeLiveSum += live;
            if ((uint)slot < (uint)s_slotHash.Length) s_modules[s_slotHash[slot]] = site;
        }
    }

    /// <summary>The innermost kernel functions on the stack (the kernel's methods live in types named Wasm.F*).</summary>
    private static string FreeSiteOf(StackTrace trace)
    {
        var names = new List<string>(8);
        foreach (var frame in trace.GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType?.FullName?.StartsWith("Wasm.F", StringComparison.Ordinal) != true) continue;
            names.Add(method.Name);
            if (names.Count == 8) break;
        }
        return names.Count == 0 ? "(no kernel frames)" : string.Join(" < ", names);
    }

    private static (long Count, long Ticks) P9Totals()
    {
        long count = 0, ticks = 0;
        for (int i = 0; i < 256; i++)
        {
            count += Interlocked.Read(ref s_p9Count[i]);
            ticks += Interlocked.Read(ref s_p9Ticks[i]);
        }
        return (count, ticks);
    }

    private static void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        long idle = Interlocked.Read(ref s_idleTicks), idleCount = Interlocked.Read(ref s_idleCount);
        var (p9, p9Ticks) = P9Totals();
        long jit = Interlocked.Read(ref s_jitCompiled), block = Interlocked.Read(ref s_blockSubmits);
        double span = Ms(now - s_last);
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[profile] {Ms(now - s_start) / 1000,6:F1} s: idle {Ms(idle - s_lastIdle) * 100 / span,5:F1}% ({idleCount - s_lastIdleCount} waits), 9p {p9 - s_lastP9} requests ({Ms(p9Ticks - s_lastP9Ticks):F0} ms), kwblk {block - s_lastBlock}, jit {jit - s_lastJit} compiled, {Interlocked.Read(ref s_jitPending)} queued"));
        s_last = now;
        s_lastIdle = idle;
        s_lastIdleCount = idleCount;
        s_lastP9 = p9;
        s_lastP9Ticks = p9Ticks;
        s_lastJit = jit;
        s_lastBlock = block;
    }

    private static string P9Name(int type) => type switch
    {
        8 => "statfs", 12 => "lopen", 14 => "lcreate", 16 => "symlink", 20 => "rename", 22 => "readlink", 24 => "getattr",
        26 => "setattr", 30 => "xattrwalk", 40 => "readdir", 50 => "fsync", 52 => "lock", 54 => "getlock", 70 => "link",
        72 => "mkdir", 74 => "renameat", 76 => "unlinkat", 100 => "version", 104 => "attach", 108 => "flush", 110 => "walk",
        116 => "read", 118 => "write", 120 => "clunk", 122 => "remove",
        _ => type.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Writes the summary to standard error (once, when the kernel exits).</summary>
    public static void Report()
    {
        if (!Enabled) return;
        s_timer?.Dispose();
        var ic = CultureInfo.InvariantCulture;
        double wall = Ms(Stopwatch.GetTimestamp() - s_start), idle = Ms(s_idleTicks);
        var sb = new StringBuilder();
        sb.AppendLine(string.Create(ic, $"[profile] {wall / 1000:F2} s: the kernel idle {idle / 1000:F2} s ({idle * 100 / wall:F1}%, {s_idleCount} waits in poll_oneoff), running {(wall - idle) / 1000:F2} s"));
        // What the runtime did beside the kernel's thread: a collection stops every managed thread, the kernel's too
        using (var process = Process.GetCurrentProcess())
            sb.AppendLine(string.Create(ic, $"[profile] GC paused {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms in {GC.CollectionCount(0)} collections ({GC.CollectionCount(1)} of generation 1, {GC.CollectionCount(2)} of generation 2), {GC.GetTotalAllocatedBytes() >> 20} MiB allocated; the process used {process.TotalProcessorTime.TotalSeconds:F0} s of CPU ({process.UserProcessorTime.TotalSeconds:F0} s user), peak working set {process.PeakWorkingSet64 >> 20} MiB"));
        var (p9, p9Ticks) = P9Totals();
        if (p9 > 0)
        {
            sb.AppendLine(string.Create(ic, $"[profile] 9p: {p9} requests served in {Ms(p9Ticks):F0} ms ({Ms(p9Ticks) * 1000 / p9:F1} us each), replies written in {Ms(s_p9WriteTicks):F0} ms"));
            for (int i = 0; i < 256; i++)
                if (s_p9Count[i] > 0)
                    sb.AppendLine(string.Create(ic, $"[profile]   {P9Name(i),-9} {s_p9Count[i],8} x {Ms(s_p9Ticks[i]) * 1000 / s_p9Count[i],7:F1} us = {Ms(s_p9Ticks[i]),7:F0} ms, {s_p9Bytes[i] / 1024,7} KiB of replies"));
        }
        if (s_blockSubmits > 0)
            sb.AppendLine(string.Create(ic, $"[profile] kwblk: {s_blockSubmits} requests, {s_blockBytes / 1024} KiB, {s_blockAsync} completed later, {Ms(s_blockTicks):F0} ms in submit"));
        if (s_jitQueued > 0)
            sb.AppendLine(string.Create(ic, $"[profile] jit: {s_jitQueued} modules queued, {Ms(s_jitWaitTicks) / s_jitQueued:F1} ms in the queue on average (max {Ms(s_jitWaitMax):F0} ms), {s_jitCompiled} compiled in {Ms(s_jitTicks):F0} ms ({(s_jitCompiled > 0 ? Ms(s_jitTicks) / s_jitCompiled : 0):F1} ms each)"));
            if (s_jitInstalled > 0)
                sb.AppendLine(string.Create(ic, $"[profile]   from the request to the code in its slot: {Ms(s_jitWindowTicks) / s_jitInstalled:F1} ms on average, {Ms(s_jitWindowTicks) / 1000:F1} s in all; under 5/10/20/50/100/500 ms and over: {string.Join(' ', s_jitWindow)}"));
        if (s_jitTaken > 0)
        {
            sb.AppendLine(string.Create(ic, $"[profile] jit slots: {s_jitTaken} taken ({s_jitReplaced} while still holding a module), at most {s_jitLiveMax} taken at once; {s_jitFrees} given back, {(s_jitFrees > 0 ? (double)s_jitFreeLiveSum / s_jitFrees : 0):F0} taken at the time on average"));
            var b = s_lifetimeBuckets;
            sb.AppendLine(string.Create(ic, $"[profile]   held for < 10 ms {b[0]}, < 100 ms {b[1]}, < 1 s {b[2]}, < 10 s {b[3]}, < 100 s {b[4]}, longer {b[5]}"));
            if (s_memory is not null)
            {
                KwemuRing(s_memory);
                var f = s_memory.GetSpan(s_kwCpu + 144, 32);
                ulong size = BitConverter.ToUInt64(f[24..]) + 1;
                sb.AppendLine(string.Create(ic, $"[profile]   kwemu's decoded-block ring: {size} units; {s_ringTotal} decoded into it since the first compile ({s_ringTotal / (double)size:F1} times its size), {s_ringResets} resets; the interpreter's area below it flushed {s_lowFlushes} times (seen at compiles)"));
                ulong ringBase = BitConverter.ToUInt64(f);
                sb.AppendLine(string.Create(ic, $"[profile]   entry table in use: {NonZeroEntries(0, ringBase)} of the {ringBase} below the ring, {NonZeroEntries(ringBase, ringBase + size)} of its {size}, {NonZeroEntries(ringBase + size, RingEntries)} of the {RingEntries - ringBase - size} above"));
            }
            sb.AppendLine(string.Create(ic, $"[profile]   {s_modules.Count} distinct modules; {s_jitRepeats} of the {s_jitTaken} compiles ({s_jitRepeats * 100.0 / s_jitTaken:F1}%, {s_jitRepeatBytes * 100.0 / Math.Max(1, s_jitBytes):F1}% of the bytes) repeat a module compiled before ({s_jitRepeatLive} while it was still in another slot)"));
            foreach (var (site, s) in s_freeSites.OrderByDescending(e => e.Value.Frees))
                sb.AppendLine(string.Create(ic, $"[profile]   {s.Frees,6} in {s.Bursts,5} bursts, held {Ms(s.LifetimeTicks) / s.Frees,7:F0} ms on average, {(double)s.LiveSum / s.Frees,4:F0} taken, {s.ComeBack,5} compiled again later, {s.ThenCompiled,5} bursts followed by a compile within 1 ms: {site}"));
        }
        Console.Error.Write(sb.ToString());
    }
}

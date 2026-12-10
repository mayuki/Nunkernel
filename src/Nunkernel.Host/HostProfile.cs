using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Nunkernel.Host;

/// <summary>
/// Diagnostic counters for finding where a guest's time goes, turned on with the environment variable
/// NUNKERNEL_PROFILE (1: a summary when the kernel exits; N &gt; 1: also a line every N ms). They tell waiting from
/// running: the kernel's thread is either idle in poll_oneoff (the guest waits for the host: 9p replies, block
/// requests, timers) or running (the kernel, and the guest's code on the kernel's CPU). The 9p server and kwblk
/// report what they spent on their side. Off, every hook is a test of a static
/// read-only field.
/// </summary>
internal static class HostProfile
{
    public static readonly bool Enabled;
    private static readonly int s_interval;

    private static long s_idleCount, s_idleTicks;
    private static readonly long[] s_p9Count = new long[256], s_p9Ticks = new long[256], s_p9Bytes = new long[256];
    private static long s_p9WriteTicks;
    private static long s_blockSubmits, s_blockBytes, s_blockAsync, s_blockTicks;

    private static long s_start, s_last;
    private static long s_lastIdle, s_lastIdleCount, s_lastP9, s_lastP9Ticks, s_lastBlock;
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
        long block = Interlocked.Read(ref s_blockSubmits);
        double span = Ms(now - s_last);
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[profile] {Ms(now - s_start) / 1000,6:F1} s: idle {Ms(idle - s_lastIdle) * 100 / span,5:F1}% ({idleCount - s_lastIdleCount} waits), 9p {p9 - s_lastP9} requests ({Ms(p9Ticks - s_lastP9Ticks):F0} ms), kwblk {block - s_lastBlock}"));
        s_last = now;
        s_lastIdle = idle;
        s_lastIdleCount = idleCount;
        s_lastP9 = p9;
        s_lastP9Ticks = p9Ticks;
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
        Console.Error.Write(sb.ToString());
    }
}

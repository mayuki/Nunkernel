using System.Security.Cryptography;
using System.Text;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host;

/// <summary>
/// The WASI preview 1 subset the kernel uses (upstream js/core/wasi.ts; kernel side arch/wasm/kernel/wasi.c).
///
///   clock_time_get, random_get     clocks, boot-time entropy
///   fd_write(1|2), fd_read(0)      console output, panic text, console input
///   poll_oneoff                    idling (stdin + clock), polling with a zero timeout
///   sched_yield                    periodic yields while user code runs
///   proc_exit                      exit (0 power off, 1 halt, 2 restart, 253 panic)
///   args_sizes_get, args_get       the command line ["vmlinux", cmdline]
///   fd_prestat_*, path_open,       a read-only "/" holding the initramfs as "initrd"
///   fd_filestat_get, fd_read, fd_close
///
/// The ABI is wasm32: pointers and sizes are u32, timestamps and rights are u64.
/// </summary>
internal sealed class WasiHost
{
    public const int ErrnoSuccess = 0;
    public const int ErrnoAgain = 6;
    public const int ErrnoBadf = 8;
    public const int ErrnoInval = 28;
    public const int ErrnoNoent = 44;
    public const int ErrnoNotdir = 54;
    public const int ErrnoRofs = 69;

    private const int ClockRealtime = 0;
    private const int ClockThreadCputime = 3;
    private const byte EventTypeClock = 0;
    private const byte EventTypeFdRead = 1;
    private const byte EventTypeFdWrite = 2;
    private const ushort SubclockAbstime = 1;
    private const byte FiletypeCharacterDevice = 2;
    private const byte FiletypeDirectory = 3;
    private const byte FiletypeRegularFile = 4;
    private const ushort OflagsCreat = 1;
    private const ushort OflagsDirectory = 2;
    private const ushort OflagsTrunc = 8;

    private abstract record Fd;
    private sealed record StdinFd : Fd;
    private sealed record StdoutFd : Fd;
    private sealed record StderrFd : Fd;
    private sealed record DirFd(byte[] Name, Dictionary<string, byte[]> Files) : Fd;
    private sealed record FileFd(byte[] Data) : Fd
    {
        public int Position { get; set; }
    }

    private readonly KernelHost _k;
    private readonly byte[][] _args;
    private readonly Dictionary<int, Fd> _fds;
    private readonly long _monoStart = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _monoOffset;
    private readonly StringBuilder _stderr = new();

    public WasiHost(KernelHost kernel, IReadOnlyList<string> args, IReadOnlyDictionary<string, byte[]> files)
    {
        _k = kernel;
        _args = [.. args.Select(a => Encoding.UTF8.GetBytes(a + "\0"))];
        _fds = new Dictionary<int, Fd>
        {
            [0] = new StdinFd(),
            [1] = new StdoutFd(),
            [2] = new StderrFd(),
            [3] = new DirFd(Encoding.UTF8.GetBytes("/"), new Dictionary<string, byte[]>(files)),
        };
    }

    private LinearMemory Mem => _k.Memory;

    /// <summary>The last 4 KiB written to stderr (the panic text).</summary>
    public string StderrText
    {
        get { lock (_stderr) return _stderr.ToString(); }
    }

    public long MonotonicNs()
        => TicksToNanoseconds(System.Diagnostics.Stopwatch.GetTimestamp() - _monoStart, System.Diagnostics.Stopwatch.Frequency) + _monoOffset;

    /// <summary>
    /// A restored snapshot: the guest's monotonic clock (CLOCK_MONOTONIC and CLOCK_BOOTTIME) goes on from the value it
    /// had at the snapshot. Only before the kernel runs.
    /// </summary>
    public void ContinueMonotonicFrom(long nanoseconds) => _monoOffset += nanoseconds - MonotonicNs();

    /// <summary>
    /// Stopwatch ticks as nanoseconds, in 64-bit arithmetic (whole seconds and the rest apart, so nothing overflows)
    /// rather than a 128-bit multiplication and division: the kernel reads this clock at every scheduler decision and
    /// at the end of every slice of guest code. The frequency is a constant to the JIT; where a tick is a nanosecond
    /// nothing is left to compute.
    /// </summary>
    internal static long TicksToNanoseconds(long ticks, long frequency)
    {
        const long second = 1_000_000_000;
        if (frequency == second) return ticks;
        (long seconds, long rest) = Math.DivRem(ticks, frequency);
        // rest < frequency: the product fits below 9.2e9 ticks per second
        return seconds * second + (frequency <= long.MaxValue / second ? rest * second / frequency : (long)((Int128)rest * second / frequency));
    }

    private long ClockNs(int id)
        => id == ClockRealtime ? (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100 : MonotonicNs();

    private IEnumerable<(uint Ptr, uint Len)> Iovecs(uint iovs, uint n)
    {
        for (uint i = 0; i < n; i++)
            yield return (Mem.ReadU32(iovs + 8 * i), Mem.ReadU32(iovs + 8 * i + 4));
    }

    public void Register(WasmImports imports)
    {
        const string M = "wasi_snapshot_preview1";
        imports.AddFunction(M, "args_sizes_get", new Func<int, int, int>(ArgsSizesGet));
        imports.AddFunction(M, "args_get", new Func<int, int, int>(ArgsGet));
        imports.AddFunction(M, "clock_time_get", new Func<int, long, int, int>(ClockTimeGet));
        imports.AddFunction(M, "random_get", new Func<int, int, int>(RandomGet));
        imports.AddFunction(M, "fd_write", new Func<int, int, int, int, int>(FdWrite));
        imports.AddFunction(M, "fd_read", new Func<int, int, int, int, int>(FdRead));
        imports.AddFunction(M, "fd_close", new Func<int, int>(FdClose));
        imports.AddFunction(M, "fd_filestat_get", new Func<int, int, int>(FdFilestatGet));
        imports.AddFunction(M, "fd_prestat_get", new Func<int, int, int>(FdPrestatGet));
        imports.AddFunction(M, "fd_prestat_dir_name", new Func<int, int, int, int>(FdPrestatDirName));
        imports.AddFunction(M, "path_open", new Func<int, int, int, int, int, long, long, int, int, int>(PathOpen));
        imports.AddFunction(M, "poll_oneoff", new Func<int, int, int, int, int>(PollOneoff));
        imports.AddFunction(M, "sched_yield", new Func<int>(SchedYield));
        imports.AddFunction(M, "proc_exit", new Action<int>(ProcExit));
    }

    /// <summary>
    /// What a secondary CPU of an SMP kernel calls: the clocks (CPU 0's), randomness, console output and panic text,
    /// its yields and the exit. Everything else is CPU 0's.
    /// </summary>
    public void RegisterSecondary(WasmImports imports)
    {
        const string M = "wasi_snapshot_preview1";
        imports.AddFunction(M, "clock_time_get", new Func<int, long, int, int>(ClockTimeGet));
        imports.AddFunction(M, "random_get", new Func<int, int, int>(RandomGet));
        imports.AddFunction(M, "fd_write", new Func<int, int, int, int, int>(FdWrite));
        imports.AddFunction(M, "sched_yield", new Func<int>(SchedYield));
        imports.AddFunction(M, "proc_exit", new Action<int>(ProcExit));
    }

    private int ArgsSizesGet(int argc, int size)
    {
        Mem.WriteU32((uint)argc, (uint)_args.Length);
        Mem.WriteU32((uint)size, (uint)_args.Sum(a => a.Length));
        return ErrnoSuccess;
    }

    private int ArgsGet(int argv, int buf)
    {
        uint p = (uint)buf;
        for (int i = 0; i < _args.Length; i++)
        {
            Mem.WriteU32((uint)argv + 4 * (uint)i, p);
            Mem.Write(p, _args[i]);
            p += (uint)_args[i].Length;
        }
        return ErrnoSuccess;
    }

    // Hot: the kernel's clocksource (there is no vDSO, so every guest clock_gettime ends up here).
    // It is always called at the end of a slice, so host IRQs are delivered here.
    private int ClockTimeGet(int id, long precision, int time)
    {
        if (id == ClockRealtime)
        {
            Mem.WriteU64((uint)time, (ulong)ClockNs(ClockRealtime));
            return ErrnoSuccess;
        }
        if (id > ClockThreadCputime) return ErrnoInval;
        _k.OnKernelCheckpoint();
        Mem.WriteU64((uint)time, (ulong)MonotonicNs());
        return ErrnoSuccess;
    }

    private int RandomGet(int buf, int len)
    {
        RandomNumberGenerator.Fill(Mem.GetSpan((uint)buf, len));
        return ErrnoSuccess;
    }

    private int FdWrite(int fd, int iovs, int n, int nwritten)
    {
        if (!_fds.TryGetValue(fd, out var f) || f is not (StdoutFd or StderrFd)) return ErrnoBadf;
        uint total = 0;
        foreach (var (p, len) in Iovecs((uint)iovs, (uint)n))
        {
            if (len == 0) continue;
            var span = Mem.GetSpan(p, (int)len);
            if (f is StdoutFd)
            {
                _k.ConsoleWrite(span);
            }
            else
            {
                lock (_stderr)
                {
                    _stderr.Append(Encoding.UTF8.GetString(span));
                    if (_stderr.Length > 4096) _stderr.Remove(0, _stderr.Length - 4096);
                }
            }
            total += len;
        }
        Mem.WriteU32((uint)nwritten, total);
        return ErrnoSuccess;
    }

    private int FdRead(int fd, int iovs, int n, int nread)
    {
        if (!_fds.TryGetValue(fd, out var f)) return ErrnoBadf;
        uint total = 0;
        switch (f)
        {
            case StdinFd:
                foreach (var (p, len) in Iovecs((uint)iovs, (uint)n))
                {
                    int got = _k.ReadConsoleInput(Mem.GetSpan(p, (int)len));
                    total += (uint)got;
                    if (got < len) break;
                }
                if (total == 0 && n != 0) return ErrnoAgain;
                break;
            case FileFd file:
                foreach (var (p, len) in Iovecs((uint)iovs, (uint)n))
                {
                    int take = (int)Math.Min(len, (uint)(file.Data.Length - file.Position));
                    Mem.Write(p, file.Data.AsSpan(file.Position, take));
                    file.Position += take;
                    total += (uint)take;
                    if (take < len) break;
                }
                break;
            default:
                return ErrnoBadf;
        }
        Mem.WriteU32((uint)nread, total);
        return ErrnoSuccess;
    }

    private int FdClose(int fd)
    {
        if (!_fds.TryGetValue(fd, out var f) || f is not FileFd) return ErrnoBadf;
        _fds.Remove(fd);
        return ErrnoSuccess;
    }

    private int FdFilestatGet(int fd, int buf)
    {
        if (!_fds.TryGetValue(fd, out var f)) return ErrnoBadf;
        uint b = (uint)buf;
        Mem.GetSpan(b, 64).Clear();
        Mem.WriteU8(b + 16, f switch
        {
            FileFd => FiletypeRegularFile,
            DirFd => FiletypeDirectory,
            _ => FiletypeCharacterDevice,
        });
        Mem.WriteU64(b + 24, 1);
        if (f is FileFd file) Mem.WriteU64(b + 32, (ulong)file.Data.Length);
        return ErrnoSuccess;
    }

    private int FdPrestatGet(int fd, int buf)
    {
        if (!_fds.TryGetValue(fd, out var f) || f is not DirFd dir) return ErrnoBadf;
        Mem.WriteU32((uint)buf, 0); // tag 0: directory
        Mem.WriteU32((uint)buf + 4, (uint)dir.Name.Length);
        return ErrnoSuccess;
    }

    private int FdPrestatDirName(int fd, int path, int len)
    {
        if (!_fds.TryGetValue(fd, out var f) || f is not DirFd dir) return ErrnoBadf;
        Mem.Write((uint)path, dir.Name.AsSpan(0, Math.Min(len, dir.Name.Length)));
        return ErrnoSuccess;
    }

    private int PathOpen(int dirfd, int dirflags, int path, int pathLen, int oflags, long rightsBase, long rightsInheriting, int fdflags, int opened)
    {
        if (!_fds.TryGetValue(dirfd, out var d)) return ErrnoBadf;
        if (d is not DirFd dir) return ErrnoNotdir;
        if ((oflags & (OflagsCreat | OflagsTrunc)) != 0) return ErrnoRofs;
        string name = Encoding.UTF8.GetString(Mem.GetSpan((uint)path, pathLen));
        while (name.StartsWith("./", StringComparison.Ordinal) || name.StartsWith('/'))
            name = name.StartsWith('/') ? name[1..] : name[2..];
        if (!dir.Files.TryGetValue(name, out var data)) return ErrnoNoent;
        if ((oflags & OflagsDirectory) != 0) return ErrnoNotdir;
        int fd = 4;
        while (_fds.ContainsKey(fd)) fd++;
        _fds[fd] = new FileFd(data);
        Mem.WriteU32((uint)opened, (uint)fd);
        return ErrnoSuccess;
    }

    private readonly record struct Subscription(ulong UserData, byte Tag, int Clock, long Deadline, int Fd);

    private List<Subscription> ReadSubscriptions(uint inp, uint n)
    {
        var subs = new List<Subscription>((int)n);
        for (uint i = 0; i < n; i++)
        {
            uint b = inp + 48 * i;
            ulong userdata = Mem.ReadU64(b);
            byte tag = Mem.ReadU8(b + 8);
            if (tag == EventTypeClock)
            {
                int clock = (int)Mem.ReadU32(b + 16);
                long timeout = (long)Mem.ReadU64(b + 24);
                bool abs = (Mem.ReadU16(b + 40) & SubclockAbstime) != 0;
                long deadline = abs ? timeout : SaturatingAdd(ClockNs(clock), timeout);
                subs.Add(new Subscription(userdata, tag, clock, deadline, -1));
            }
            else
            {
                subs.Add(new Subscription(userdata, tag, 0, 0, (int)Mem.ReadU32(b + 16)));
            }
        }
        return subs;
    }

    private static long SaturatingAdd(long a, long b)
    {
        long r = unchecked(a + b);
        return b > 0 && r < a ? long.MaxValue : r;
    }

    private readonly record struct PollEvent(ulong UserData, byte Type, ushort Error, ulong NBytes);

    private List<PollEvent> Ready(List<Subscription> subs)
    {
        var events = new List<PollEvent>();
        foreach (var s in subs)
        {
            if (s.Tag == EventTypeClock)
            {
                if (ClockNs(s.Clock) >= s.Deadline) events.Add(new PollEvent(s.UserData, s.Tag, 0, 0));
                continue;
            }
            if (!_fds.TryGetValue(s.Fd, out var f) || f is DirFd)
            {
                events.Add(new PollEvent(s.UserData, s.Tag, ErrnoBadf, 0));
            }
            else if (s.Tag == EventTypeFdRead)
            {
                if (f is StdinFd)
                {
                    int q = _k.ConsoleInputQueued;
                    if (q == 0) continue;
                    events.Add(new PollEvent(s.UserData, s.Tag, 0, (ulong)q));
                }
                else if (f is FileFd file)
                {
                    events.Add(new PollEvent(s.UserData, s.Tag, 0, (ulong)(file.Data.Length - file.Position)));
                }
                else
                {
                    events.Add(new PollEvent(s.UserData, s.Tag, ErrnoBadf, 0));
                }
            }
            else if (s.Tag != EventTypeFdWrite || f is StdinFd)
            {
                events.Add(new PollEvent(s.UserData, s.Tag, ErrnoBadf, 0));
            }
            else
            {
                events.Add(new PollEvent(s.UserData, s.Tag, 0, 0));
            }
        }
        return events;
    }

    private void WriteEvents(uint outp, uint nevents, List<PollEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            uint b = outp + 32 * (uint)i;
            var ev = events[i];
            Mem.GetSpan(b, 32).Clear();
            Mem.WriteU64(b, ev.UserData);
            Mem.WriteU16(b + 8, ev.Error);
            Mem.WriteU8(b + 10, ev.Type);
            Mem.WriteU64(b + 16, ev.NBytes);
        }
        Mem.WriteU32(nevents, (uint)events.Count);
    }

    // Nothing is ready: park the kernel thread until a host event or the timeout.
    private int PollOneoff(int inp, int outp, int nsubs, int nevents)
    {
        _k.ThrowIfExited();
        if (nsubs == 0) return ErrnoInval;
        var subs = ReadSubscriptions((uint)inp, (uint)nsubs);
        var now = Ready(subs);
        if (now.Count > 0)
        {
            WriteEvents((uint)outp, (uint)nevents, now);
            return ErrnoSuccess;
        }
        // Do not wait if a host event arrived (returning no events is fine)
        if (_k.DeliverPendingIrqs())
        {
            WriteEvents((uint)outp, (uint)nevents, Ready(subs));
            return ErrnoSuccess;
        }

        long waitNs = long.MaxValue;
        foreach (var s in subs)
            if (s.Tag == EventTypeClock)
                waitNs = Math.Min(waitNs, s.Deadline - ClockNs(s.Clock));
        _k.Idle(waitNs);
        _k.ThrowIfExited();
        _k.DeliverPendingIrqs();
        WriteEvents((uint)outp, (uint)nevents, Ready(subs));
        return ErrnoSuccess;
    }

    private int SchedYield()
    {
        _k.ThrowIfExited();
        _k.OnKernelCheckpoint();
        return ErrnoSuccess;
    }

    private void ProcExit(int code)
    {
        if (code == ExitResult.CodePanic)
        {
            string msg = StderrText.Trim();
            _k.Log($"[host] kernel panic: {msg}");
            _k.Exit(new ExitResult(code, $"panic: {msg}", ExitKind.Panic));
        }
        else
        {
            _k.Exit(new ExitResult(code, code switch { 0 => "power off", 2 => "restart", _ => "halt" }, ExitKind.Halt));
        }
        throw new StackDroppedException();
    }
}

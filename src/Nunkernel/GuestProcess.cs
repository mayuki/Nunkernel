using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Nunkernel.Devices;

namespace Nunkernel;

/// <summary>Options for running a guest program (<see cref="LinuxMachine.SpawnAsync"/>, <see cref="LinuxMachine.ExecuteAsync"/>).</summary>
public sealed record GuestProcessOptions
{
    /// <summary>Environment variables added to the program's environment.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    /// <summary>The working directory.</summary>
    public string? WorkingDirectory { get; init; }
    /// <summary>The user to run as (a name or a uid); null for the guest's default user ("user" on the distro images, else root).</summary>
    public string? User { get; init; }
    /// <summary>How long to wait for the guest's kwtty server (it starts late in the boot).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary><see cref="LinuxMachine.ExecuteAsync"/>: bytes written to the program's stdin before it is closed.</summary>
    public ReadOnlyMemory<byte> StandardInput { get; init; }
    /// <summary><see cref="LinuxMachine.ExecuteAsync"/>: how long the program may run before it is killed (SIGKILL).</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>
    /// Run the program on a pseudo-terminal of this size instead of pipes: what it writes to stdout and stderr both comes
    /// on <see cref="GuestProcess.StandardOutput"/>, its input goes through the terminal (Ctrl-C is SIGINT for its
    /// foreground process group), and <see cref="GuestProcess.ResizeAsync"/> changes the size.
    /// </summary>
    public GuestTerminal? Terminal { get; init; }
}

/// <summary>A pseudo-terminal for a guest program (<see cref="GuestProcessOptions.Terminal"/>).</summary>
/// <param name="Columns">Its width in characters.</param>
/// <param name="Rows">Its height in lines.</param>
/// <param name="Term">The program's TERM; null for the guest's default (<c>xterm-256color</c>).</param>
public sealed record GuestTerminal(int Columns = 80, int Rows = 24, string? Term = null);

/// <summary>How a guest program ended: its exit code, or the signal that killed it.</summary>
public sealed record GuestExitStatus(int? ExitCode, string? Signal, bool CoreDumped)
{
    /// <summary>The exit code a shell would report ($?: 128 + the signal number for a signal).</summary>
    public int ShellExitCode => ExitCode ?? 128 + Array.IndexOf(Kwtty.SignalNames, Signal);
}

/// <summary>The result of <see cref="LinuxMachine.ExecuteAsync"/>.</summary>
public sealed record GuestExecResult(GuestExitStatus Status, byte[] StandardOutputBytes, byte[] StandardErrorBytes)
{
    public int? ExitCode => Status.ExitCode;
    public string StandardOutput => Encoding.UTF8.GetString(StandardOutputBytes);
    public string StandardError => Encoding.UTF8.GetString(StandardErrorBytes);
}

/// <summary>A guest program failed to start, or the session broke.</summary>
public sealed class GuestProcessException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>ETIMEDOUT, EREMOTE (the guest's error), EPROTO, ECONNRESET or ECONNABORTED.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// A program running in the guest on pipes or on a pseudo-terminal (<see cref="GuestProcessOptions.Terminal"/>),
/// started through the guest's kwtty server (upstream js/core/tty.ts). <see cref="StandardInput"/> is written to the
/// program's stdin (disposing it closes stdin; on a terminal, which has no end of input, it does nothing and the
/// stream stays writable: a program that reads lines takes Ctrl-D, 0x04, for the end); <see cref="StandardOutput"/> and
/// <see cref="StandardError"/> must both be read, as with an OS process.
/// </summary>
public sealed class GuestProcess : IAsyncDisposable
{
    private readonly VsockConnection _connection;
    private readonly Channel<byte[]> _stdout = Channel.CreateBounded<byte[]>(256);
    private readonly Channel<byte[]> _stderr = Channel.CreateBounded<byte[]>(256);
    private readonly TaskCompletionSource<GuestExitStatus> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private GuestProcess(VsockConnection connection, Kwtty.FrameReader reader, int pid, bool terminal)
    {
        _connection = connection;
        Pid = pid;
        IsTerminal = terminal;
        StandardInput = new InputStream(this);
        StandardOutput = new ChannelStream(_stdout.Reader);
        StandardError = new ChannelStream(_stderr.Reader);
        _ = PumpAsync(reader);
    }

    /// <summary>The guest process id.</summary>
    public int Pid { get; }

    /// <summary>Whether it runs on a pseudo-terminal (its stderr then comes on <see cref="StandardOutput"/>).</summary>
    public bool IsTerminal { get; }

    public Stream StandardInput { get; }

    public Stream StandardOutput { get; }

    public Stream StandardError { get; }

    /// <summary>Completes when the program ends.</summary>
    public Task<GuestExitStatus> Exited => _exited.Task;

    internal static async Task<GuestProcess> StartAsync(VsockHost vsock, string file, IReadOnlyList<string> args, GuestProcessOptions options, CancellationToken cancellationToken)
    {
        var open = Kwtty.EncodeOpen(file, args, options);
        var (connection, reader, opened) = await Kwtty.OpenSessionAsync(vsock, open, options.ConnectTimeout, cancellationToken).ConfigureAwait(false);
        if (options.Terminal is null && (opened.Features & Kwtty.FeaturePipes) == 0)
        {
            connection.Reset();
            throw new GuestProcessException("EREMOTE", "kwtty: the guest does not support pipes");
        }
        return new GuestProcess(connection, reader, (int)opened.Pid, options.Terminal is not null);
    }

    private async Task PumpAsync(Kwtty.FrameReader reader)
    {
        try
        {
            while (await reader.ReadFrameAsync().ConfigureAwait(false) is { } f)
            {
                switch (f.Type)
                {
                    case Kwtty.Data:
                        if (f.Payload.Length > 0) await _stdout.Writer.WriteAsync(f.Payload).ConfigureAwait(false);
                        break;
                    case Kwtty.Stderr:
                        if (f.Payload.Length > 0) await _stderr.Writer.WriteAsync(f.Payload).ConfigureAwait(false);
                        break;
                    case Kwtty.Exit when f.Payload.Length >= 2:
                        bool signal = f.Payload[0] == 1;
                        int code = f.Payload[1];
                        bool core = f.Payload.Length > 2 && f.Payload[2] != 0;
                        _exited.TrySetResult(signal ? new GuestExitStatus(null, Kwtty.SignalName(code), core) : new GuestExitStatus(code, null, false));
                        break;
                    case Kwtty.Error:
                        _exited.TrySetException(new GuestProcessException("EREMOTE", Encoding.UTF8.GetString(f.Payload)));
                        break;
                    default:
                        if ((f.Flags & Kwtty.FlagCritical) != 0)
                            throw new GuestProcessException("EPROTO", $"kwtty: unknown critical frame type {f.Type}");
                        break;
                }
            }
            _exited.TrySetException(new GuestProcessException("ECONNRESET", "kwtty: the session ended without an exit status"));
        }
        catch (Exception ex)
        {
            _exited.TrySetException(ex is GuestProcessException ? ex : new GuestProcessException("ECONNRESET", $"kwtty: {ex.Message}", ex));
        }
        finally
        {
            _stdout.Writer.TryComplete();
            _stderr.Writer.TryComplete();
            _connection.Close();
        }
    }

    private async Task SendAsync(byte[] frame, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _connection.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Changes the size of the program's terminal (the program gets SIGWINCH).</summary>
    /// <exception cref="InvalidOperationException">It runs on pipes.</exception>
    public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        if (!IsTerminal) throw new InvalidOperationException("the program runs on pipes, not a terminal");
        return SendAsync(Kwtty.EncodeFrame(Kwtty.Resize, Kwtty.EncodeSize(columns, rows)), cancellationToken);
    }

    /// <summary>Sends a signal ("TERM", "SIGKILL", ...) to the program.</summary>
    public Task KillAsync(string signal = "TERM", CancellationToken cancellationToken = default)
    {
        string name = signal.StartsWith("SIG", StringComparison.Ordinal) ? signal[3..] : signal;
        if (Array.IndexOf(Kwtty.SignalNames, name) <= 0) throw new ArgumentException($"unknown signal {signal}", nameof(signal));
        return SendAsync(Kwtty.EncodeFrame(Kwtty.Signal, Encoding.ASCII.GetBytes(name), Kwtty.FlagCritical), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_exited.Task.IsCompleted) _connection.Reset();
        try { await _exited.Task.ConfigureAwait(false); } catch { }
    }

    private sealed class InputStream(GuestProcess process) : Stream
    {
        private bool _closed;

        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            for (int i = 0; i < buffer.Length; i += Kwtty.MaxWrite)
            {
                var chunk = buffer.Slice(i, Math.Min(Kwtty.MaxWrite, buffer.Length - i));
                await process.SendAsync(Kwtty.EncodeFrame(Kwtty.Data, chunk.Span), cancellationToken).ConfigureAwait(false);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (!_closed && !process.IsTerminal)
            {
                _closed = true;
                try { await process.SendAsync(Kwtty.EncodeFrame(Kwtty.Eof)).ConfigureAwait(false); }
                catch (VsockException) { } // the program is gone
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed && !process.IsTerminal)
            {
                _closed = true;
                try { process.SendAsync(Kwtty.EncodeFrame(Kwtty.Eof)).GetAwaiter().GetResult(); }
                catch (VsockException) { }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>A read-only stream over chunks from a channel.</summary>
    private sealed class ChannelStream(ChannelReader<byte[]> reader) : Stream
    {
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            while (_current is null || _offset == _current.Length)
            {
                if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                if (reader.TryRead(out _current)) _offset = 0;
            }
            int n = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
/// A TCP connection to a port on the guest's loopback, made by the guest's kwtty server (CONNECT) and carried over vsock
/// (<see cref="LinuxMachine.ConnectGuestAsync"/>). <see cref="ShutdownSend"/> is a half-close: the guest passes it on as
/// shutdown(SHUT_WR); disposing closes both directions.
/// </summary>
public sealed class GuestSocket : Stream
{
    private readonly VsockConnection _connection;
    private byte[] _pending;
    private int _pendingOffset;

    internal GuestSocket(VsockConnection connection, byte[] pending)
    {
        _connection = connection;
        _pending = pending;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_pendingOffset < _pending.Length)
        {
            int n = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
            _pending.AsSpan(_pendingOffset, n).CopyTo(buffer.Span);
            _pendingOffset += n;
            if (_pendingOffset == _pending.Length) _pending = [];
            return ValueTask.FromResult(n);
        }
        return _connection.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => new(_connection.WriteAsync(buffer, cancellationToken));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _connection.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
        => _connection.WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

    /// <summary>Half-close: no more data from the host; the guest's side reads EOF.</summary>
    public void ShutdownSend() => _connection.ShutdownSend();

    /// <summary>Completes once the connection is gone.</summary>
    public Task<VsockCloseReason> Closed => _connection.Closed;

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _connection.Close();
        base.Dispose(disposing);
    }
}

/// <summary>
/// The kwtty wire format (guest/src/kwtty.c, upstream js/core/tty.ts): frames of u8 type, u8 flags (bit 0 CRITICAL),
/// u16 length and the payload, little-endian. The host sends OPEN first (u16 max_version, u16 rows, cols, xpixel,
/// ypixel, then TLV options u8 tag (bit 7 critical), u16 length, value); the guest answers OPENED (u16 version,
/// u32 features, u32 pid, u32 pts), then DATA (stdout), STDERR, EXIT (u8 how, u8 code, u8 core) or ERROR.
/// </summary>
internal static class Kwtty
{
    public const uint Port = 1022;
    public const int Version = 1;
    public const int MaxWrite = 4096;
    public const int FlagCritical = 1;
    public const int OptCritical = 0x80;
    // Frame types (DATA is 2 both ways)
    public const int Open = 1, Data = 2, Resize = 3, Signal = 6, Eof = 7;
    public const int Opened = 1, Exit = 4, Error = 5, Stderr = 8;
    // OPEN options
    public const int OptTerm = 1, OptEnv = 2, OptArg = 3, OptCwd = 4, OptPipes = 5, OptConnect = 6, OptUser = 7;
    public const uint FeaturePipes = 1, FeatureConnect = 2, FeatureUser = 4;

    // kwcmd, the guest's side of host commands (kwbox; upstream js/core/commands.ts), on the same framing: the guest
    // connects to the host's CommandPort and sends ARG (argv, argv[0] the file name it was run by), ENV ("K=V") and
    // START; the host answers DATA (stdout), STDERR, STDIN (asks for one read: the guest answers DATA or EOF), then
    // EXIT, or ERROR.
    public const uint CommandPort = 1020;
    public const int Start = 1, Stdin = 9, Arg = 10, Env = 11;
    /// <summary>START: u16 version, u16 ttys (bit 0 stdin, 1 stdout, 2 stderr), u16 rows, u16 cols, u32 pid, u32 uid, u32 gid, then the working directory.</summary>
    public const int StartSize = 20;
    /// <summary>The most a host command's DATA or STDERR frame carries (upstream's MAX_WRITE), and the most the guest answers a STDIN with.</summary>
    public const int MaxCommandWrite = 16384;

    /// <summary>Linux signal names by number (index 0 unused).</summary>
    public static readonly string[] SignalNames =
    [
        "", "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV", "USR2", "PIPE", "ALRM", "TERM",
        "STKFLT", "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ", "VTALRM", "PROF", "WINCH", "IO", "PWR", "SYS",
    ];

    public static string SignalName(int number)
        => number > 0 && number < SignalNames.Length ? SignalNames[number] : number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public readonly record struct Frame(int Type, int Flags, byte[] Payload);

    public readonly record struct OpenedInfo(int Version, uint Features, uint Pid, uint Pts);

    public static byte[] EncodeFrame(int type, ReadOnlySpan<byte> payload = default, int flags = 0)
    {
        if (payload.Length > 0xFFFF) throw new ArgumentException("a kwtty frame payload is at most 65535 bytes");
        var f = new byte[4 + payload.Length];
        f[0] = (byte)type;
        f[1] = (byte)flags;
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(f.AsSpan(4));
        return f;
    }

    /// <summary>A terminal's size as OPEN and RESIZE carry it: u16 rows, cols, xpixel, ypixel.</summary>
    public static byte[] EncodeSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        var b = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)Math.Min(rows, 0xFFFF));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)Math.Min(columns, 0xFFFF));
        return b;
    }

    /// <summary>OPEN's payload for a program on pipes, or on a terminal (<see cref="GuestProcessOptions.Terminal"/>).</summary>
    public static byte[] EncodeOpen(string file, IReadOnlyList<string> args, GuestProcessOptions options)
    {
        if (string.IsNullOrEmpty(file)) throw new ArgumentException("the program name is empty", nameof(file));
        var b = new List<byte>();
        Span<byte> head = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(head, Version);
        b.AddRange(head);
        // rows, cols, xpixel, ypixel: zero for no terminal
        b.AddRange(options.Terminal is { } t ? EncodeSize(t.Columns, t.Rows) : new byte[8]);

        void Opt(int tag, ReadOnlySpan<byte> value)
        {
            if (value.Length > 0xFFFF) throw new ArgumentException("a kwtty option is at most 65535 bytes");
            b.Add((byte)tag);
            b.Add((byte)value.Length);
            b.Add((byte)(value.Length >> 8));
            b.AddRange(value);
        }

        foreach (var (k, v) in options.Environment ?? new Dictionary<string, string>())
        {
            if (k.Length == 0 || k.Contains('=') || k.Contains('\0') || v.Contains('\0'))
                throw new ArgumentException($"environment variable {k}: a name must be non-empty without '=', and neither may contain NUL");
            Opt(OptEnv, Encoding.UTF8.GetBytes($"{k}={v}"));
        }
        foreach (var a in args.Prepend(file))
        {
            if (a.Contains('\0')) throw new ArgumentException($"argument {a} contains NUL");
            Opt(OptArg | OptCritical, Encoding.UTF8.GetBytes(a));
        }
        if (options.WorkingDirectory is { } cwd)
        {
            if (cwd.Length == 0 || cwd.Contains('\0')) throw new ArgumentException("the working directory is empty or contains NUL");
            Opt(OptCwd | OptCritical, Encoding.UTF8.GetBytes(cwd));
        }
        if (options.Terminal is { Term: { } term })
        {
            if (term.Length is 0 or > 64 || !term.All(c => c is > ' ' and < (char)0x7F))
                throw new ArgumentException("TERM must be 1 to 64 printable ASCII characters");
            Opt(OptTerm, Encoding.ASCII.GetBytes(term));
        }
        if (options.Terminal is null) Opt(OptPipes | OptCritical, []);
        // USER: always sent, empty for the guest's default user. A guest from before USER runs everything as root,
        // so only a request for another user is critical.
        string user = options.User ?? "";
        Opt(OptUser | (user is "" or "root" or "0" ? 0 : OptCritical), Encoding.UTF8.GetBytes(user));
        if (b.Count > 0xFFFF) throw new ArgumentException("the OPEN frame is too large; pass less environment");
        return [.. b];
    }

    /// <summary>OPEN's payload for CONNECT: the guest connects to its 127.0.0.1:<paramref name="port"/> and the session becomes a raw byte stream.</summary>
    public static byte[] EncodeConnect(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var b = new byte[10 + 3 + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, Version);
        b[10] = OptConnect | OptCritical;
        b[11] = 2;
        b[12] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(13), (ushort)port);
        return b;
    }

    /// <summary>
    /// Connects to the guest's kwtty server (retrying while it is not listening yet), sends OPEN and waits for OPENED.
    /// </summary>
    public static async Task<(VsockConnection, FrameReader, OpenedInfo)> OpenSessionAsync(VsockHost vsock, byte[] openPayload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        var ct = cts.Token;
        VsockConnection connection;
        try
        {
            await vsock.Ready.WaitAsync(ct).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    connection = await vsock.ConnectAsync(Port, timeout, ct).ConfigureAwait(false);
                    break;
                }
                catch (VsockException ex) when (ex.Code == "ECONNREFUSED")
                {
                    // The guest server is not listening yet (still booting, or respawning)
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GuestProcessException("ETIMEDOUT", $"kwtty: no terminal server on vsock port {Port} within {timeout.TotalSeconds:F0} s");
        }
        catch (VsockException ex) when (ex.Code == "ECONNABORTED")
        {
            throw new GuestProcessException("ECONNABORTED", "kwtty: the kernel exited", ex);
        }

        try
        {
            var reader = new FrameReader(connection);
            await connection.WriteAsync(EncodeFrame(Open, openPayload), ct).ConfigureAwait(false);
            while (true)
            {
                var f = await reader.ReadFrameAsync(ct).ConfigureAwait(false)
                    ?? throw new GuestProcessException("ECONNRESET", "kwtty: the guest closed the connection before OPENED");
                switch (f.Type)
                {
                    case Opened:
                        if (f.Payload.Length < 14) throw new GuestProcessException("EPROTO", $"kwtty: an OPENED frame of {f.Payload.Length} bytes");
                        int version = BinaryPrimitives.ReadUInt16LittleEndian(f.Payload);
                        if (version is < 1 or > Version) throw new GuestProcessException("EPROTO", $"kwtty: the guest chose version {version}");
                        return (connection, reader, new OpenedInfo(version,
                            BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(2)),
                            BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(6)),
                            BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(10))));
                    case Error:
                        throw new GuestProcessException("EREMOTE", Encoding.UTF8.GetString(f.Payload));
                    default:
                        if (f.Type is Data or Exit || (f.Flags & FlagCritical) != 0)
                            throw new GuestProcessException("EPROTO", $"kwtty: frame type {f.Type} before OPENED");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            connection.Reset();
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new GuestProcessException("ETIMEDOUT", "kwtty: no OPENED from the guest in time");
            if (ex is VsockException v) throw new GuestProcessException("ECONNRESET", $"kwtty: {v.Message}", v);
            throw;
        }
    }

    /// <summary>Splits the byte stream of a connection into frames.</summary>
    public sealed class FrameReader(VsockConnection connection)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private byte[] _pending = [];

        /// <summary>Takes the bytes received after the last frame (for a switch to a raw byte stream).</summary>
        public byte[] TakeRest()
        {
            var rest = _pending;
            _pending = [];
            return rest;
        }

        public async ValueTask<Frame?> ReadFrameAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (_pending.Length >= 4)
                {
                    int n = BinaryPrimitives.ReadUInt16LittleEndian(_pending.AsSpan(2));
                    if (_pending.Length >= 4 + n)
                    {
                        var frame = new Frame(_pending[0], _pending[1], _pending.AsSpan(4, n).ToArray());
                        _pending = _pending.AsSpan(4 + n).ToArray();
                        return frame;
                    }
                }
                int read = await connection.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) return null;
                _pending = [.. _pending, .. _buffer.AsSpan(0, read)];
            }
        }
    }
}

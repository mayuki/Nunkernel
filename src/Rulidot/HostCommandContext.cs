using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Rulidot.Devices;

namespace Rulidot;

/// <summary>
/// What a host command's handler gets (<see cref="HostCommandHandler"/>): the guest process that runs it, its
/// arguments, environment and working directory, and its stdin, stdout and stderr. Valid until the handler returns.
/// </summary>
public sealed class HostCommandContext
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly VsockConnection _connection;
    private readonly Kwtty.FrameReader _reader;
    private readonly LinuxMachine? _machine;
    private readonly Func<IReadOnlyList<GuestMount>> _mounts;
    private readonly CancellationTokenSource _aborted = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _lock = new();
    private bool _gone, _completed;

    // stdin: the rest of the last DATA, and the answer to a STDIN that a cancelled read left waiting
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private byte[] _input = [];
    private int _inputOffset;
    private bool _inputEnded, _stdinAsked;
    private Task<Kwtty.Frame?>? _answer;

    internal HostCommandContext(VsockConnection connection, Kwtty.FrameReader reader, LinuxMachine? machine, Func<IReadOnlyList<GuestMount>> mounts,
        IReadOnlyList<string> argv, IReadOnlyDictionary<string, string> environment, ReadOnlySpan<byte> start)
    {
        _connection = connection;
        _reader = reader;
        _machine = machine;
        _mounts = mounts;
        Name = argv[0];
        Arguments = argv.Skip(1).ToArray().AsReadOnly();
        Environment = environment;
        int ttys = BinaryPrimitives.ReadUInt16LittleEndian(start[2..]);
        Terminal = new HostCommandTerminal((ttys & 1) != 0, (ttys & 2) != 0, (ttys & 4) != 0,
            Columns: BinaryPrimitives.ReadUInt16LittleEndian(start[6..]), Rows: BinaryPrimitives.ReadUInt16LittleEndian(start[4..]));
        ProcessId = (int)BinaryPrimitives.ReadUInt32LittleEndian(start[8..]);
        UserId = (int)BinaryPrimitives.ReadUInt32LittleEndian(start[12..]);
        GroupId = (int)BinaryPrimitives.ReadUInt32LittleEndian(start[16..]);
        WorkingDirectory = start.Length > Kwtty.StartSize ? HostCommandRules.Decode(start[Kwtty.StartSize..]) : "/";
        if (WorkingDirectory.Length == 0) WorkingDirectory = "/";
        StandardInput = new InputStream(this);
        StandardOutput = new OutputStream(this, Kwtty.Data);
        StandardError = new OutputStream(this, Kwtty.Stderr);
        // The guest process is gone when its connection is: kwcmd ended (killed, Ctrl-C, a closed pipe) or the kernel exited
        _ = connection.Closed.ContinueWith(_ => Abort(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The machine whose guest runs the command.</summary>
    public LinuxMachine Machine => _machine ?? throw new InvalidOperationException("this context belongs to no machine");

    /// <summary>The name it was run by: the file name of what the guest process ran.</summary>
    public string Name { get; }

    /// <summary>Its arguments, without the name. Decoded as UTF-8 (invalid sequences replaced).</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>The guest process's environment (the last of a repeated name wins). Decoded as UTF-8.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>The guest process's working directory: a guest path, as the process sees it (in its own root).</summary>
    public string WorkingDirectory { get; }

    /// <summary>The guest process's pid as it reports it (in its PID namespace). Not verified: any guest program can claim any.</summary>
    public int ProcessId { get; }

    /// <summary>The guest process's uid as it reports it. Not verified: fine for defaults and logs, not for authorization.</summary>
    public int UserId { get; }

    /// <summary>The guest process's gid as it reports it. Not verified.</summary>
    public int GroupId { get; }

    /// <summary>Which of its stdin, stdout and stderr are terminals, and the terminal's size when it started.</summary>
    public HostCommandTerminal Terminal { get; }

    /// <summary>
    /// Its stdin. Each read asks the guest for one read of its stdin (up to 16 KiB) and waits for it; 0 at its end, or
    /// once the process is gone. Nothing is read ahead: what the handler does not read stays for the guest's next
    /// reader. A read that is cancelled keeps the guest's answer for the next read.
    /// </summary>
    public Stream StandardInput { get; }

    /// <summary>
    /// Its stdout. A write completes once the guest took it (its reader is slow: so is the write); once the process is
    /// gone, writes throw <see cref="IOException"/>. Cancelling a write stops the wait, not the write.
    /// </summary>
    public Stream StandardOutput { get; }

    /// <summary>Its stderr, as <see cref="StandardOutput"/>.</summary>
    public Stream StandardError { get; }

    /// <summary>UTF-8 text over <see cref="StandardInput"/> (no BOM). It reads ahead what one read of the guest gives: use one of the two.</summary>
    public TextReader In => field ??= new StreamReader(StandardInput, s_utf8, detectEncodingFromByteOrderMarks: false, bufferSize: Kwtty.MaxCommandWrite, leaveOpen: true);

    /// <summary>UTF-8 text over <see cref="StandardOutput"/> (no BOM, LF line endings), flushed on each write.</summary>
    public TextWriter Out => field ??= GuestWriter(StandardOutput);

    /// <summary>UTF-8 text over <see cref="StandardError"/>, as <see cref="Out"/>.</summary>
    public TextWriter Error => field ??= GuestWriter(StandardError);

    private static StreamWriter GuestWriter(Stream stream)
        => new(stream, s_utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

    /// <summary>
    /// Cancelled when the guest process is gone before the handler returned: it was killed (Ctrl-C, <c>kill</c>), the
    /// pipe it wrote to closed, or the machine stopped. What the handler returns then is dropped.
    /// </summary>
    public CancellationToken Aborted => _aborted.Token;

    /// <summary>
    /// The host path of a guest path inside one of the machine's mounts (<see cref="LinuxMachine.Mounts"/>): a relative
    /// path is taken against <see cref="WorkingDirectory"/>, "." and ".." are resolved lexically, and the path is refused
    /// if a component of it below the mount's root is a symlink on the host (the 9p server never follows one either).
    /// The path need not exist. Containers' roots are not mapped: a path there is the container's.
    /// </summary>
    /// <param name="guestPath">The guest path, absolute or relative to <see cref="WorkingDirectory"/>.</param>
    /// <param name="hostPath">The host path.</param>
    /// <param name="readOnly">The mount is read-only.</param>
    /// <returns>False if the path is in no mount, or crosses a symlink.</returns>
    public bool TryGetHostPath(string guestPath, [NotNullWhen(true)] out string? hostPath, out bool readOnly)
    {
        hostPath = null;
        readOnly = false;
        if (string.IsNullOrEmpty(guestPath) || guestPath.Contains('\0')) return false;
        string full = Normalize(guestPath.StartsWith('/') ? guestPath : $"{WorkingDirectory}/{guestPath}");
        GuestMount? best = null;
        string bestRoot = "";
        foreach (var mount in _mounts())
        {
            string root = Normalize(mount.GuestPath);
            bool inside = root == "/" || full == root || full.StartsWith(root + "/", StringComparison.Ordinal);
            if (inside && (best is null || root.Length > bestRoot.Length))
            {
                best = mount;
                bestRoot = root;
            }
        }
        if (best is null) return false;
        string current = Path.GetFullPath(best.HostPath);
        foreach (string part in full[bestRoot.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            // A name the host cannot have (a separator or a drive on Windows) is not one the 9p server would serve
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(Path.DirectorySeparatorChar) || part.Contains(Path.AltDirectorySeparatorChar))
                return false;
            current = Path.Join(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null) return false;
        }
        hostPath = current;
        readOnly = best.ReadOnly;
        return true;
    }

    /// <summary>A guest path made absolute, without ".", ".." or empty components.</summary>
    private static string Normalize(string path)
    {
        List<string> parts = [];
        foreach (string part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    // ---- The session's side ----

    internal bool IsGone
    {
        get { lock (_lock) return _gone; }
    }

    private void Abort()
    {
        lock (_lock)
        {
            if (_completed || _gone) return;
            _gone = true;
        }
        try { _aborted.Cancel(); }
        catch (AggregateException) { } // a handler's callback threw; it learns of the end anyway
    }

    private IOException Gone(Exception? inner = null) => new($"{Name}: the guest process is gone", inner);

    /// <summary>Sends <paramref name="data"/> as frames of <paramref name="type"/> (DATA or STDERR), each once the guest has credit for it.</summary>
    internal async ValueTask WriteAsync(int type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (IsGone) throw Gone();
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < data.Length; i += Kwtty.MaxCommandWrite)
            {
                if (IsGone) throw Gone();
                var chunk = data.Slice(i, Math.Min(Kwtty.MaxCommandWrite, data.Length - i));
                await _connection.WriteAsync(Kwtty.EncodeFrame(type, chunk.Span), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (VsockException ex)
        {
            throw Gone(ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async ValueTask<int> ReadInputAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.IsEmpty) return 0;
        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                if (_inputOffset < _input.Length)
                {
                    int n = Math.Min(buffer.Length, _input.Length - _inputOffset);
                    _input.AsSpan(_inputOffset, n).CopyTo(buffer.Span);
                    _inputOffset += n;
                    return n;
                }
                if (_inputEnded || IsGone) return 0;
                if (!_stdinAsked)
                {
                    _stdinAsked = true;
                    try
                    {
                        // Not cancellable: once asked, the guest answers, and the answer is kept for the next read
                        await _connection.WriteAsync(Kwtty.EncodeFrame(Kwtty.Stdin), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (VsockException)
                    {
                        _inputEnded = true;
                        return 0;
                    }
                }
                _answer ??= ReadAnswerAsync();
                var frame = await _answer.WaitAsync(cancellationToken).ConfigureAwait(false);
                _answer = null;
                switch (frame)
                {
                    case null:
                        _inputEnded = true; // the guest is gone (or broke the protocol)
                        break;
                    case { Type: Kwtty.Eof }:
                        _inputEnded = true;
                        _stdinAsked = false;
                        break;
                    case { Type: Kwtty.Data } data when data.Payload.Length > 0:
                        _input = data.Payload;
                        _inputOffset = 0;
                        _stdinAsked = false;
                        break;
                    // An empty DATA, or a frame this host does not know: the answer is still to come (as upstream)
                }
            }
        }
        finally
        {
            _readLock.Release();
        }
    }

    private async Task<Kwtty.Frame?> ReadAnswerAsync()
    {
        try
        {
            var frame = await _reader.ReadFrameAsync().ConfigureAwait(false);
            return frame is { } f && (f.Flags & Kwtty.FlagCritical) != 0 && f.Type is not (Kwtty.Data or Kwtty.Eof) ? null : frame;
        }
        catch (VsockException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ends the session: after the handler's writes, EXIT with <paramref name="result"/>, then the connection closes.
    /// Nothing is sent once the guest process is gone.
    /// </summary>
    internal async Task CompleteAsync(HostCommandResult result)
    {
        lock (_lock) _completed = true;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_gone)
            {
                byte[] exit = result.Signal is { } signal ? [1, 0, .. Encoding.ASCII.GetBytes(signal)] : [0, (byte)result.ExitCode];
                await _connection.WriteAsync(Kwtty.EncodeFrame(Kwtty.Exit, exit)).ConfigureAwait(false);
            }
        }
        catch (VsockException)
        {
            // gone meanwhile
        }
        finally
        {
            _sendLock.Release();
            _connection.Close();
        }
    }

    private sealed class InputStream(HostCommandContext context) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => context.ReadInputAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override int Read(Span<byte> buffer)
        {
            var array = new byte[buffer.Length];
            int n = ReadAsync(array).AsTask().GetAwaiter().GetResult();
            array.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class OutputStream(HostCommandContext context, int type) : Stream
    {
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => context.WriteAsync(type, buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Write(ReadOnlySpan<byte> buffer)
            => WriteAsync(buffer.ToArray()).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

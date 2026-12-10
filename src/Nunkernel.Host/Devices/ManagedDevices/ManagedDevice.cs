using System.IO.Pipelines;

namespace Nunkernel.Devices;

/// <summary>
/// The C# side of a character device of the guest (docs/managed-devices.md): one object serves a node,
/// <c>/dev/NAME</c>, and opens its files. Give it to <see cref="ManagedDevicesOptions.Devices"/> or
/// <see cref="ManagedDeviceCollection.AddAsync(ManagedDeviceDefinition, CancellationToken)"/>.
/// </summary>
public abstract class ManagedDevice
{
    /// <summary>
    /// A guest program opened the node. Throw <see cref="DeviceException"/> to refuse (EACCES, EBUSY, ...). Called
    /// concurrently for concurrent opens; the token is cancelled when the guest's caller gets a signal or the node is
    /// removed. Each open(2) needs a file of its own: a file that is open already is refused (EIO).
    /// </summary>
    public abstract ValueTask<ManagedDeviceFile> OpenAsync(DeviceOpenContext context, CancellationToken cancellationToken);

    /// <summary>A device whose files are made by <paramref name="open"/>, synchronously.</summary>
    public static ManagedDevice Create(Func<DeviceOpenContext, ManagedDeviceFile> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new DelegateDevice(open);
    }

    /// <summary>
    /// A byte pipe in both directions: each open file runs <paramref name="serve"/> with a pipe whose
    /// <see cref="IDuplexPipe.Input"/> is what the guest writes and whose <see cref="IDuplexPipe.Output"/> is what it
    /// reads; the file's readiness follows the pipes (readable when there is output, writable while the input is under
    /// its pause threshold). The file ends for the guest (end of file, EPOLLHUP; EPIPE for a write) when
    /// <paramref name="serve"/> returns, and its token is cancelled (and its Input completed) when the guest closes
    /// the file. An exception from it is the guest's next read's error (EIO).
    /// </summary>
    /// <param name="options">The pipes' options (their pause thresholds); <see cref="PipeOptions.Default"/> when null.</param>
    public static ManagedDevice FromPipe(Func<IDuplexPipe, CancellationToken, Task> serve, PipeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(serve);
        return new PipeDevice(serve, options ?? PipeOptions.Default);
    }

    private sealed class DelegateDevice(Func<DeviceOpenContext, ManagedDeviceFile> open) : ManagedDevice
    {
        public override ValueTask<ManagedDeviceFile> OpenAsync(DeviceOpenContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(open(context));
    }
}

/// <summary>
/// An open file of a node: what one open(2) made, shared by the descriptors dup(2) and fork(2) make of it. Its
/// methods may be called concurrently (two guest threads, or a read that waits while another thread writes), never
/// after <see cref="DisposeAsync"/> has started; <see cref="DisposeAsync"/> is called once, after every other call has
/// returned.
/// </summary>
public abstract class ManagedDeviceFile : IAsyncDisposable
{
    // The readiness (low 32 bits: EPOLL* bits) and its sequence number (high 32 bits, never 0), changed together
    private ulong _readiness = 1UL << 32 | (uint)(PollEvents.In | PollEvents.Out);
    // The transport's record of the file, once its OPEN is answered
    private ManagedDeviceTransport.OpenFile? _open;

    /// <summary>The node the file was opened on (set before the first call).</summary>
    public ManagedDeviceNode Node { get; internal set; } = null!;

    /// <summary>
    /// The file's readiness, which the guest's poll, select and epoll report and wait on, and on whose gain of
    /// <see cref="PollEvents.In"/> or <see cref="PollEvents.Out"/> the guest's SIGIO is sent. Setting it sends it to
    /// the guest (thread-safe; the latest value wins). <c>In | Out</c> until the file sets it.
    /// </summary>
    public PollEvents Readiness
    {
        get => (PollEvents)(uint)Volatile.Read(ref _readiness);
        set
        {
            ulong old, next;
            do
            {
                old = Volatile.Read(ref _readiness);
                if ((PollEvents)(uint)old == value) return;
                uint seq = (uint)(old >> 32) + 1;
                next = (ulong)(seq == 0 ? 1 : seq) << 32 | (uint)value;
            }
            while (Interlocked.CompareExchange(ref _readiness, next, old) != old);
            // After the exchange (a full fence): either the transport bound the file before it and sees this here, or
            // it reads the new value when it binds the file
            if (Volatile.Read(ref _open) is { } open) open.Transport.ReadinessChanged(open);
        }
    }

    /// <summary>Send FLUSH on every close(2) of a descriptor of the file, not only the last.</summary>
    protected bool WantsFlush { get; init; }

    internal bool FlushWanted => WantsFlush;

    /// <summary>The readiness and its sequence number, read together.</summary>
    internal (uint Events, uint Sequence) ReadinessState
    {
        get
        {
            ulong v = Volatile.Read(ref _readiness);
            return ((uint)v, (uint)(v >> 32));
        }
    }

    /// <summary>Binds the file to the transport's record of it; false if it is bound already (another open's).</summary>
    internal bool Bind(ManagedDeviceTransport.OpenFile open) => Interlocked.CompareExchange(ref _open, open, null) is null;

    /// <summary>read(2). Return the bytes put in <paramref name="buffer"/>; 0 is the end of the file.</summary>
    /// <remarks><paramref name="buffer"/> is valid until the call returns.</remarks>
    public virtual ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.EINVAL);

    /// <summary>write(2). Return the bytes taken (fewer is a short write).</summary>
    /// <remarks><paramref name="data"/> is valid until the call returns.</remarks>
    public virtual ValueTask<int> WriteAsync(ReadOnlyMemory<byte> data, DeviceIoContext io, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.EINVAL);

    /// <summary>ioctl(2). Return the syscall's value (≥ 0).</summary>
    public virtual ValueTask<long> IoctlAsync(DeviceIoctl ioctl, CancellationToken cancellationToken)
        => throw new DeviceException(LinuxErrno.ENOTTY);

    /// <summary>close(2) of one descriptor, when <see cref="WantsFlush"/>.</summary>
    public virtual ValueTask FlushAsync(CancellationToken cancellationToken) => default;

    /// <summary>fsync(2), fdatasync(2) (<paramref name="dataOnly"/>).</summary>
    public virtual ValueTask FsyncAsync(bool dataOnly, CancellationToken cancellationToken) => default;

    /// <summary>The guest closed the file for the last time, or the node went away; after every call has returned.</summary>
    public virtual ValueTask DisposeAsync() => default;
}

/// <summary>Who opened a node, and how.</summary>
/// <param name="ProcessId">The caller's thread group, in the guest's initial PID namespace.</param>
/// <param name="ThreadId">The opening thread.</param>
/// <param name="UserId">The caller's fsuid, in the initial user namespace.</param>
/// <param name="GroupId">The caller's fsgid, in the initial user namespace.</param>
/// <param name="Command">The caller's comm (at most 15 bytes).</param>
/// <param name="Flags">open(2)'s flags.</param>
public readonly record struct DeviceOpenContext(int ProcessId, int ThreadId, uint UserId, uint GroupId, string Command, DeviceOpenFlags Flags)
{
    /// <summary>O_ACCMODE of the flags.</summary>
    public FileAccess Access => (Flags & DeviceOpenFlags.AccessMode) switch
    {
        DeviceOpenFlags.ReadOnly => FileAccess.Read,
        DeviceOpenFlags.WriteOnly => FileAccess.Write,
        _ => FileAccess.ReadWrite,
    };
}

/// <summary>One read, write or ioctl.</summary>
/// <param name="Offset">The file position, for a seekable node; 0 for a stream.</param>
/// <param name="Flags">The file's flags now (fcntl(2) can change O_NONBLOCK).</param>
/// <param name="ProcessId">The caller's thread group, in the guest's initial PID namespace.</param>
public readonly record struct DeviceIoContext(long Offset, DeviceOpenFlags Flags, int ProcessId)
{
    /// <summary>O_NONBLOCK: answer EAGAIN rather than wait.</summary>
    public bool NonBlocking => (Flags & DeviceOpenFlags.NonBlocking) != 0;
}

/// <summary>poll(2) and epoll(7) events, with Linux's values.</summary>
[Flags]
public enum PollEvents : uint
{
    None = 0,
    /// <summary>EPOLLIN: a read would not wait.</summary>
    In = 0x1,
    /// <summary>EPOLLPRI: exceptional condition.</summary>
    Priority = 0x2,
    /// <summary>EPOLLOUT: a write would not wait.</summary>
    Out = 0x4,
    /// <summary>EPOLLERR.</summary>
    Error = 0x8,
    /// <summary>EPOLLHUP: the other end went away (reported whether asked for or not).</summary>
    HangUp = 0x10,
    /// <summary>EPOLLRDHUP: the other end will write no more.</summary>
    ReadHangUp = 0x2000,
}

/// <summary>open(2)'s flags as the guest kernel has them (the generic values, with arm64's for O_DIRECTORY and the next three).</summary>
[Flags]
public enum DeviceOpenFlags
{
    ReadOnly = 0,
    WriteOnly = 0x1,
    ReadWrite = 0x2,
    /// <summary>O_ACCMODE.</summary>
    AccessMode = 0x3,
    Create = 0x40,
    Exclusive = 0x80,
    NoControllingTerminal = 0x100,
    Truncate = 0x200,
    Append = 0x400,
    NonBlocking = 0x800,
    DataSync = 0x1000,
    /// <summary>FASYNC: SIGIO is on (fcntl(2) F_SETFL O_ASYNC).</summary>
    Async = 0x2000,
    Directory = 0x4000,
    NoFollow = 0x8000,
    Direct = 0x10000,
    LargeFile = 0x20000,
    NoAccessTime = 0x40000,
    CloseOnExec = 0x80000,
    /// <summary>O_SYNC (with O_DSYNC's bit).</summary>
    Sync = 0x101000,
    Path = 0x200000,
}

/// <summary>
/// An errno for the guest: thrown by a handler, it is what the guest's call fails with. Its value is 1 to
/// <see cref="MaxError"/>; another fails the call with EIO, and is logged.
/// </summary>
public sealed class DeviceException(LinuxErrno error, string? message = null) : IOException(message ?? error.ToString())
{
    /// <summary>The largest errno a guest program can get (larger ones are the kernel's own, as ERESTARTSYS).</summary>
    public const LinuxErrno MaxError = (LinuxErrno)511;

    public LinuxErrno Error { get; } = error;
}

/// <summary>The guest's kernel has no rlcdev driver (or the machine ended before it started): its nodes cannot be made.</summary>
public sealed class ManagedDeviceUnavailableException(string message) : InvalidOperationException(message);

/// <summary>Linux's errno values (the generic ones, which the guest kernel has), by their C names.</summary>
public enum LinuxErrno
{
    EPERM = 1,
    ENOENT = 2,
    ESRCH = 3,
    EINTR = 4,
    EIO = 5,
    ENXIO = 6,
    E2BIG = 7,
    ENOEXEC = 8,
    EBADF = 9,
    ECHILD = 10,
    EAGAIN = 11,
    EWOULDBLOCK = EAGAIN,
    ENOMEM = 12,
    EACCES = 13,
    EFAULT = 14,
    ENOTBLK = 15,
    EBUSY = 16,
    EEXIST = 17,
    EXDEV = 18,
    ENODEV = 19,
    ENOTDIR = 20,
    EISDIR = 21,
    EINVAL = 22,
    ENFILE = 23,
    EMFILE = 24,
    ENOTTY = 25,
    ETXTBSY = 26,
    EFBIG = 27,
    ENOSPC = 28,
    ESPIPE = 29,
    EROFS = 30,
    EMLINK = 31,
    EPIPE = 32,
    EDOM = 33,
    ERANGE = 34,
    EDEADLK = 35,
    ENAMETOOLONG = 36,
    ENOLCK = 37,
    ENOSYS = 38,
    ENOTEMPTY = 39,
    ELOOP = 40,
    ENOMSG = 42,
    EIDRM = 43,
    ENODATA = 61,
    ETIME = 62,
    EPROTO = 71,
    EBADMSG = 74,
    EOVERFLOW = 75,
    EILSEQ = 84,
    EMSGSIZE = 90,
    EOPNOTSUPP = 95,
    ENOTSUP = EOPNOTSUPP,
    EADDRINUSE = 98,
    ECONNRESET = 104,
    ENOBUFS = 105,
    ENOTCONN = 107,
    ETIMEDOUT = 110,
    ECONNREFUSED = 111,
    EHOSTUNREACH = 113,
    EALREADY = 114,
    EINPROGRESS = 115,
    ENOMEDIUM = 123,
    ECANCELED = 125,
}

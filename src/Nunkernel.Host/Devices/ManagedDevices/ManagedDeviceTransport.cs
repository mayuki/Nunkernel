using System.Buffers;
using System.Buffers.Binary;

namespace Nunkernel.Devices;

/// <summary>
/// The host's side of rlcdev (docs/managed-devices.md): a virtio device model behind <see cref="VirtioHost"/> whose
/// requests are the file operations of the guest's nodes, answered by <see cref="ManagedDevice"/>s and
/// <see cref="ManagedDeviceFile"/>s, and whose events make and remove the nodes and carry the files' readiness.
/// </summary>
/// <remarks>
/// <see cref="IVirtioDevice"/>'s calls come on CPU 0's kernel thread and never block: requests are copied out of
/// the ring there and run on the thread pool (or there, for <see cref="ManagedDeviceDispatch.Inline"/>), and their
/// answers go back with <see cref="Virtqueue.Complete"/> from whichever thread finishes them. One lock guards the
/// state; every answer and event is given under it, so that the order in which they reach the guest is the order in
/// which they were made (an OPEN's answer before the file's first READY event).
/// </remarks>
internal sealed class ManagedDeviceTransport : IVirtioDevice
{
    /// <summary>Open files at once, of all nodes (EMFILE past that).</summary>
    public const int MaxOpenFiles = 4096;

    private const int EINTR = 4, EIO = 5, ENODEV = 19, EINVAL = 22, EMFILE = 24, ENOTTY = 25, ENOSYS = 38;

    internal enum NodeState
    {
        /// <summary>Not announced: the guest's driver has not started (or was reset).</summary>
        Pending,
        /// <summary>NODE_ADD is queued or sent, and the driver has not answered it yet.</summary>
        Announced,
        /// <summary>The guest made the node.</summary>
        Live,
        /// <summary>NODE_REMOVE is queued or sent.</summary>
        Removing,
        Removed,
    }

    /// <summary>The transport's record of an open file. Its fields are under the transport's lock.</summary>
    internal sealed class OpenFile(ManagedDeviceTransport transport, ulong handle, ManagedDeviceNode node, ManagedDeviceFile file)
    {
        public readonly ManagedDeviceTransport Transport = transport;
        public readonly ulong Handle = handle;
        public readonly ManagedDeviceNode Node = node;
        public readonly ManagedDeviceFile File = file;
        /// <summary>Requests of the file whose handlers have not returned.</summary>
        public int InFlight;
        /// <summary>Released, or its node removed, or the driver reset: no more requests, disposed once idle.</summary>
        public bool Dead;
        public bool Disposing;
        /// <summary>In the queue of READY events.</summary>
        public bool Queued;
        /// <summary>The newest readiness sequence number sent to the guest.</summary>
        public uint SentSequence;
    }

    /// <summary>A request whose handler runs.</summary>
    private sealed class Call(ManagedDeviceTransport transport, Virtqueue queue, VirtqChain chain, Rlcdev.Request request, byte[] message,
        ManagedDeviceNode node, OpenFile? file) : IThreadPoolWorkItem
    {
        public readonly ManagedDeviceTransport Transport = transport;
        public readonly Virtqueue Queue = queue;
        public readonly VirtqChain Chain = chain;
        public readonly Rlcdev.Request Request = request;
        /// <summary>The chain's readable bytes: the request, then its payload.</summary>
        public readonly byte[] Message = message;
        public readonly ManagedDeviceNode Node = node;
        public readonly OpenFile? File = file;
        public readonly CancellationTokenSource Cancellation = new();
        // Under the transport's lock
        public bool Answered;
        public bool CancelSent;

        void IThreadPoolWorkItem.Execute() => _ = Transport.RunAsync(this);
    }

    private readonly ManagedDevicesOptions _options;
    private readonly Action<string> _log;
    private readonly int _maxPayload;
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Under _lock
    private readonly Dictionary<uint, ManagedDeviceNode> _nodes = [];
    private readonly Dictionary<ulong, OpenFile> _files = [];
    private readonly Dictionary<ulong, Call> _calls = [];
    /// <summary>The OPEN calls whose handlers run, by the handle the driver chose for the file.</summary>
    private readonly Dictionary<ulong, Call> _opening = [];
    private readonly Queue<VirtqChain> _eventBuffers = new();
    private readonly List<(uint Type, ManagedDeviceNode Node)> _nodeEvents = [];
    private readonly Queue<OpenFile> _readyFiles = new();
    /// <summary>The nodes announced when the driver started whose NODE_ADD it has not answered: Ready waits for them.</summary>
    private readonly HashSet<ManagedDeviceNode> _starting = [];
    private Virtqueue? _eventQueue;
    private bool _driverUp, _stopped;
    private uint _nextNode = 1;

    private long _requests, _events, _failures;

    public ManagedDeviceTransport(ManagedDevicesOptions options, Action<string> log)
    {
        _options = options;
        _log = log;
        _maxPayload = Math.Max(options.MaxTransferSize, IoctlCommand.MaxSize);
        // Nobody may wait on it (a machine whose kernel has no driver): its exception is observed here
        _ = _ready.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public Task Ready => _ready.Task;

    /// <summary>Requests taken, events sent, and handlers that failed unexpectedly (EIO).</summary>
    public (long Requests, long Events, long Failures) Statistics => (Interlocked.Read(ref _requests), Interlocked.Read(ref _events), Interlocked.Read(ref _failures));

    public IReadOnlyList<ManagedDeviceNode> Nodes
    {
        get
        {
            lock (_lock) return [.. _nodes.Values.Where(n => n.State != NodeState.Removed).OrderBy(n => n.Id)];
        }
    }

    public NodeState StateOf(ManagedDeviceNode node)
    {
        lock (_lock) return node.State;
    }

    public int OpenFilesOf(ManagedDeviceNode node)
    {
        lock (_lock) return node.Files.Count;
    }

    public long SizeOf(ManagedDeviceNode node)
    {
        lock (_lock) return node.CurrentSize;
    }

    // ---- The application's side ----

    /// <summary>A new node, announced at once if the driver runs. The caller waits on its <see cref="ManagedDeviceNode.Added"/>.</summary>
    public ManagedDeviceNode Add(ManagedDeviceDefinition definition)
    {
        definition.Validate();
        lock (_lock)
        {
            if (_stopped) throw new ObjectDisposedException(nameof(ManagedDeviceCollection), "the machine has ended");
            if (_nodes.Values.Any(n => n.Name == definition.Name)) throw new InvalidOperationException($"/dev/{definition.Name} is a managed device already");
            if (_nodes.Count >= _options.MaxNodes) throw new InvalidOperationException($"at most {_options.MaxNodes} managed devices (ManagedDevicesOptions.MaxNodes)");
            var node = new ManagedDeviceNode(this, _nextNode++, definition);
            _nodes.Add(node.Id, node);
            if (_driverUp) Announce(node);
            return node;
        }
    }

    public async ValueTask RemoveAsync(ManagedDeviceNode node, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            switch (node.State)
            {
                case NodeState.Pending:
                case NodeState.Announced when _nodeEvents.Contains((Rlcdev.EventNodeAdd, node)):
                    // The guest has not heard of it
                    Forget(node);
                    break;
                case NodeState.Announced or NodeState.Live:
                    node.State = NodeState.Removing;
                    KillFiles(node);
                    _nodeEvents.Add((Rlcdev.EventNodeRemove, node));
                    Pump();
                    break;
            }
        }
        await node.Removed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void SetSize(ManagedDeviceNode node, long size)
    {
        lock (_lock)
        {
            if (node.CurrentSize == size) return;
            node.CurrentSize = size;
            if (node.State is not (NodeState.Announced or NodeState.Live) || _nodeEvents.Contains((Rlcdev.EventNodeSize, node))) return;
            _nodeEvents.Add((Rlcdev.EventNodeSize, node));
            Pump();
        }
    }

    /// <summary>A file's readiness changed (<see cref="ManagedDeviceFile.Readiness"/>): a READY event, unless one is queued already.</summary>
    public void ReadinessChanged(OpenFile file)
    {
        lock (_lock)
        {
            if (file.Dead || file.Queued || _stopped) return;
            file.Queued = true;
            _readyFiles.Enqueue(file);
            Pump();
        }
    }

    /// <summary>The guest's user space started: if the driver has not started by now, it is not there.</summary>
    public void Unavailable(string reason)
    {
        bool up;
        lock (_lock) up = _driverUp;
        if (!up) _ready.TrySetException(new ManagedDeviceUnavailableException(reason));
    }

    /// <summary>The machine ended: every node and file goes, and nothing more is sent.</summary>
    public void Stop(string reason)
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            DriverGone();
            foreach (var node in _nodes.Values.ToList())
            {
                node.Added.TrySetResult(ManagedDeviceNode.AddedStopped);
                Forget(node);
            }
        }
        _ready.TrySetException(new ManagedDeviceUnavailableException($"the machine ended before the guest's rlcdev driver started ({reason})"));
    }

    // ---- The device model ----

    int IVirtioDevice.DeviceId => Rlcdev.DeviceId;

    ulong IVirtioDevice.Features => 0;

    IReadOnlyList<int> IVirtioDevice.QueueSizes { get; } = [Rlcdev.RequestQueueSize, Rlcdev.EventQueueSize, Rlcdev.CancelQueueSize];

    void IVirtioDevice.Attach(Action configChanged)
    {
    }

    // struct rlcdev_config
    void IVirtioDevice.ReadConfig(int offset, Span<byte> destination)
    {
        Span<byte> config = stackalloc byte[Rlcdev.ConfigSize];
        BinaryPrimitives.WriteInt32LittleEndian(config, _options.MaxNodes);
        BinaryPrimitives.WriteInt32LittleEndian(config[4..], _options.MaxTransferSize);
        BinaryPrimitives.WriteInt32LittleEndian(config[8..], IoctlCommand.MaxSize);
        BinaryPrimitives.WriteInt32LittleEndian(config[12..], Rlcdev.EventSize);
        if (offset >= config.Length) return;
        config = config[offset..];
        config[..Math.Min(config.Length, destination.Length)].CopyTo(destination);
    }

    void IVirtioDevice.WriteConfig(int offset, ReadOnlySpan<byte> data)
    {
    }

    void IVirtioDevice.SetFeatures(ulong features)
    {
    }

    void IVirtioDevice.Reset()
    {
        lock (_lock) DriverGone();
    }

    void IVirtioDevice.Notify(Virtqueue queue)
    {
        switch (queue.Index)
        {
            case Rlcdev.RequestQueue:
                while (queue.Pop() is { } chain)
                {
                    Interlocked.Increment(ref _requests);
                    if (Accept(queue, chain) is not { } call) continue;
                    if (call.Node.Definition.Dispatch == ManagedDeviceDispatch.Inline) _ = RunAsync(call);
                    else ThreadPool.UnsafeQueueUserWorkItem(call, preferLocal: false);
                }
                break;
            case Rlcdev.EventQueue:
                lock (_lock)
                {
                    // The driver kicks its event buffers once it is ready: the first kick since a reset starts it
                    if (!_driverUp && !_stopped) DriverUp(queue);
                    while (queue.Pop() is { } chain)
                    {
                        if (chain.WritableLength < Rlcdev.EventSize) throw new VirtioException($"rlcdev: an event buffer of {chain.WritableLength} bytes");
                        _eventBuffers.Enqueue(chain);
                    }
                    Pump();
                }
                break;
            case Rlcdev.CancelQueue:
                while (queue.Pop() is { } chain)
                {
                    byte[] id = queue.Read(chain, Rlcdev.CancelSize);
                    CancellationTokenSource? cancel = null;
                    if (id.Length == Rlcdev.CancelSize)
                    {
                        lock (_lock)
                        {
                            if (_calls.TryGetValue(BinaryPrimitives.ReadUInt64LittleEndian(id), out var call) && !call.Answered && !call.CancelSent)
                            {
                                call.CancelSent = true;
                                cancel = call.Cancellation;
                            }
                        }
                    }
                    queue.Complete(chain, []);
                    // Not here: the handler's continuations would run on the kernel's thread
                    if (cancel is not null) ThreadPool.UnsafeQueueUserWorkItem(static c => c.Cancel(), cancel, preferLocal: false);
                }
                break;
        }
    }

    // ---- Requests ----

    /// <summary>
    /// Checks a request against its chain and the state, and answers it at once when it can (errors, RELEASE,
    /// NODE_STATUS); otherwise the call that runs its handler. On the kernel's thread.
    /// </summary>
    private Call? Accept(Virtqueue queue, VirtqChain chain)
    {
        byte[] message = queue.Read(chain, Rlcdev.RequestSize + _maxPayload);
        if (message.Length < Rlcdev.RequestSize)
        {
            Answer(queue, chain, 0, -EINVAL);
            return null;
        }
        var request = Rlcdev.Request.Read(message);
        long payload = chain.ReadableLength - Rlcdev.RequestSize;
        long room = chain.WritableLength - Rlcdev.ResponseSize;
        lock (_lock)
        {
            if (room < 0 || payload > _maxPayload || _stopped) return AnswerNow(_stopped ? -ENODEV : -EINVAL);
            ManagedDeviceNode? node;
            OpenFile? file = null;
            switch (request.Op)
            {
                case Rlcdev.OpNodeStatus:
                    NodeStatus(request);
                    return AnswerNow(0);
                case Rlcdev.OpRelease:
                    Release(request.File);
                    return AnswerNow(0);
                case Rlcdev.OpOpen:
                    // The driver chooses the file's handle, one that names no file of it now
                    if (payload < Rlcdev.OpenSize || request.File == 0 || _files.ContainsKey(request.File) || _opening.ContainsKey(request.File)) return AnswerNow(-EINVAL);
                    if (!_nodes.TryGetValue(request.Node, out node) || node.State is not (NodeState.Announced or NodeState.Live)) return AnswerNow(-ENODEV);
                    if (_files.Count + _opening.Count >= MaxOpenFiles) return AnswerNow(-EMFILE);
                    break;
                case Rlcdev.OpRead or Rlcdev.OpWrite:
                    if (request.Arg1 > (ulong)_options.MaxTransferSize || (long)request.Arg1 > (request.Op == Rlcdev.OpRead ? room : payload)) return AnswerNow(-EINVAL);
                    goto case Rlcdev.OpFlush;
                case Rlcdev.OpIoctl:
                {
                    var command = new IoctlCommand((uint)request.Arg0);
                    if ((command.Direction & IoctlDirection.Write) != 0 && payload < command.Size) return AnswerNow(-EINVAL);
                    if ((command.Direction & IoctlDirection.Read) != 0 && room < command.Size) return AnswerNow(-EINVAL);
                    goto case Rlcdev.OpFlush;
                }
                case Rlcdev.OpFlush:
                case Rlcdev.OpFsync:
                    if (!_files.TryGetValue(request.File, out file) || file.Node.Id != request.Node) return AnswerNow(-ENODEV);
                    node = file.Node;
                    break;
                default:
                    return AnswerNow(-ENOSYS);
            }
            // An id in flight already: the guest's driver is wrong, and the request that has it goes on
            if (_calls.ContainsKey(request.Id)) return AnswerNow(-EINVAL);
            var call = new Call(this, queue, chain, request, message, node, file);
            _calls.Add(request.Id, call);
            if (file is not null) file.InFlight++;
            else _opening.Add(request.File, call);
            return call;
        }

        Call? AnswerNow(int error)
        {
            Answer(queue, chain, request.Id, error);
            return null;
        }
    }

    /// <summary>An answer with no payload and no readiness.</summary>
    private static void Answer(Virtqueue queue, VirtqChain chain, ulong id, int error)
    {
        Span<byte> answer = stackalloc byte[Rlcdev.ResponseSize];
        new Rlcdev.Response(id, error, 0, 0, 0, 0, 0).Write(answer);
        queue.Complete(chain, answer);
    }

    /// <summary>Runs a request's handler and answers it. Never throws.</summary>
    private async Task RunAsync(Call call)
    {
        var request = call.Request;
        var token = call.Cancellation.Token;
        byte[]? buffer = null; // the answer and its payload, when it has one
        int length = 0, error = 0;
        long value = 0;
        ManagedDeviceFile? opened = null;
        try
        {
            switch (request.Op)
            {
                case Rlcdev.OpOpen:
                {
                    var open = Rlcdev.Open.Read(call.Message.AsSpan(Rlcdev.RequestSize));
                    var context = new DeviceOpenContext((int)request.Pid, (int)open.Tid, open.Uid, open.Gid, open.Comm, (DeviceOpenFlags)request.Flags);
                    opened = await call.Node.Definition.Device.OpenAsync(context, token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("OpenAsync returned null");
                    break;
                }
                case Rlcdev.OpRead:
                {
                    int n = (int)request.Arg1;
                    buffer = ArrayPool<byte>.Shared.Rent(Rlcdev.ResponseSize + n);
                    int read = await call.File!.File.ReadAsync(buffer.AsMemory(Rlcdev.ResponseSize, n), Io(request), token).ConfigureAwait(false);
                    if ((uint)read > (uint)n) throw new InvalidOperationException($"ReadAsync returned {read} for {n} bytes");
                    value = length = read;
                    break;
                }
                case Rlcdev.OpWrite:
                {
                    int n = (int)request.Arg1;
                    int written = await call.File!.File.WriteAsync(call.Message.AsMemory(Rlcdev.RequestSize, n), Io(request), token).ConfigureAwait(false);
                    if ((uint)written > (uint)n) throw new InvalidOperationException($"WriteAsync returned {written} for {n} bytes");
                    value = written;
                    break;
                }
                case Rlcdev.OpIoctl:
                {
                    var command = new IoctlCommand((uint)request.Arg0);
                    ReadOnlyMemory<byte> input = (command.Direction & IoctlDirection.Write) != 0 ? call.Message.AsMemory(Rlcdev.RequestSize, command.Size) : default;
                    Memory<byte> output = default;
                    if ((command.Direction & IoctlDirection.Read) != 0)
                    {
                        buffer = ArrayPool<byte>.Shared.Rent(Rlcdev.ResponseSize + command.Size);
                        output = buffer.AsMemory(Rlcdev.ResponseSize, command.Size);
                        if (input.IsEmpty) output.Span.Clear();
                        else input.Span.CopyTo(output.Span);
                    }
                    var ioctl = new DeviceIoctl(command, request.Arg1, new DeviceIoContext(0, (DeviceOpenFlags)request.Flags, (int)request.Pid), input, output);
                    value = await call.File!.File.IoctlAsync(ioctl, token).ConfigureAwait(false);
                    if (value < 0) throw new InvalidOperationException($"IoctlAsync returned {value} (an errno is a DeviceException)");
                    length = output.Length;
                    break;
                }
                case Rlcdev.OpFlush:
                    await call.File!.File.FlushAsync(token).ConfigureAwait(false);
                    break;
                case Rlcdev.OpFsync:
                    await call.File!.File.FsyncAsync(request.Arg0 != 0, token).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            error = ErrnoOf(call, ex);
            value = length = 0;
        }
        Finish(call, error, value, buffer, length, opened);
    }

    private static DeviceIoContext Io(Rlcdev.Request request) => new((long)request.Arg0, (DeviceOpenFlags)request.Flags, (int)request.Pid);

    /// <summary>A handler's exception as the guest's errno (negative).</summary>
    private int ErrnoOf(Call call, Exception ex)
    {
        switch (ex)
        {
            case DeviceException d when d.Error is > 0 and <= DeviceException.MaxError:
                return -(int)d.Error;
            case OperationCanceledException when call.Cancellation.IsCancellationRequested:
                return -EINTR;
            case NotSupportedException:
                return call.Request.Op == Rlcdev.OpIoctl ? -ENOTTY : -EINVAL;
        }
        Interlocked.Increment(ref _failures);
        _log($"[host] managed device {call.Node.Path}: {Rlcdev.OpName(call.Request.Op)}: {ex.GetType().Name}: {ex.Message}");
        return -EIO;
    }

    /// <summary>A handler returned: its answer, with the file's readiness, unless the request was answered already.</summary>
    private void Finish(Call call, int error, long value, byte[]? buffer, int length, ManagedDeviceFile? opened)
    {
        ManagedDeviceFile? dispose = null;
        lock (_lock)
        {
            if (_calls.TryGetValue(call.Request.Id, out var current) && current == call) _calls.Remove(call.Request.Id);
            var file = call.File;
            uint openFlags = 0;
            if (call.Request.Op == Rlcdev.OpOpen)
            {
                if (_opening.TryGetValue(call.Request.File, out var opening) && opening == call) _opening.Remove(call.Request.File);
                if (opened is not null)
                {
                    if (call.Answered || _stopped || !call.Queue.Alive || call.Node.State is not (NodeState.Announced or NodeState.Live))
                    {
                        // The node went (or the driver) while it opened
                        dispose = opened;
                        error = -ENODEV;
                    }
                    else
                    {
                        file = new OpenFile(this, call.Request.File, call.Node, opened);
                        if (!opened.Bind(file))
                        {
                            Interlocked.Increment(ref _failures);
                            _log($"[host] managed device {call.Node.Path}: open: OpenAsync returned a file that is open already");
                            file = null;
                            error = -EIO;
                        }
                        else
                        {
                            opened.Node = call.Node;
                            _files.Add(file.Handle, file);
                            call.Node.Files.Add(file);
                            value = (long)file.Handle;
                            if (opened.FlushWanted) openFlags = Rlcdev.OpenFlush;
                        }
                    }
                }
            }
            else if (file is not null && --file.InFlight == 0 && file.Dead && !file.Disposing)
            {
                file.Disposing = true;
                dispose = file.File;
            }

            if (!call.Answered)
            {
                call.Answered = true;
                uint events = 0, sequence = 0;
                if (file is { Dead: false })
                {
                    (events, sequence) = file.File.ReadinessState;
                    if ((int)(sequence - file.SentSequence) > 0) file.SentSequence = sequence;
                }
                if (error != 0) length = 0;
                Span<byte> header = buffer is null ? stackalloc byte[Rlcdev.ResponseSize] : buffer.AsSpan(0, Rlcdev.ResponseSize);
                new Rlcdev.Response(call.Request.Id, error, (uint)length, error == 0 ? (ulong)value : 0, events, sequence, openFlags).Write(header);
                call.Queue.Complete(call.Chain, buffer is null ? header : buffer.AsSpan(0, Rlcdev.ResponseSize + length));
            }
        }
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        if (dispose is not null) DisposeLater(dispose);
    }

    /// <summary>NODE_STATUS: the driver made the node (or could not), or removed it.</summary>
    private void NodeStatus(Rlcdev.Request request)
    {
        if (!_nodes.TryGetValue(request.Node, out var node)) return;
        int error = (int)(uint)request.Arg1;
        switch ((uint)request.Arg0)
        {
            case Rlcdev.EventNodeAdd when node.State is NodeState.Announced or NodeState.Removing:
                if (error == 0)
                {
                    (node.Major, node.Minor) = Rlcdev.DecodeDevice((uint)(request.Arg1 >> 32));
                    if (node.State == NodeState.Announced) node.State = NodeState.Live;
                    node.Added.TrySetResult(ManagedDeviceNode.AddedOk);
                    Started(node);
                    break;
                }
                _log($"[host] managed device {node.Path}: the guest could not make it ({(error is < 0 and > -4096 ? ((LinuxErrno)(-error)).ToString() : error.ToString())})");
                node.Added.TrySetResult(error is < 0 and > -4096 ? -error : EIO);
                Forget(node);
                break;
            case Rlcdev.EventNodeRemove when node.State is NodeState.Removing:
                Forget(node);
                break;
        }
    }

    /// <summary>RELEASE: the guest closed the file for the last time.</summary>
    private void Release(ulong handle)
    {
        if (!_files.Remove(handle, out var file)) return;
        file.Node.Files.Remove(file);
        Kill(file);
    }

    // ---- Nodes, files and events (under the lock) ----

    private void Announce(ManagedDeviceNode node)
    {
        node.State = NodeState.Announced;
        _nodeEvents.Add((Rlcdev.EventNodeAdd, node));
        Pump();
    }

    /// <summary>The node is gone for good: out of the table, its events dropped, its waiters told.</summary>
    private void Forget(ManagedDeviceNode node)
    {
        node.State = NodeState.Removed;
        node.Major = node.Minor = 0;
        _nodes.Remove(node.Id);
        _nodeEvents.RemoveAll(e => e.Node == node);
        KillFiles(node);
        node.Added.TrySetResult(ManagedDeviceNode.AddedRemoved);
        node.Removed.TrySetResult();
        Started(node);
    }

    /// <summary>The node's files die and its requests are answered ENODEV (their handlers' tokens cancelled).</summary>
    private void KillFiles(ManagedDeviceNode node)
    {
        foreach (var file in node.Files)
        {
            _files.Remove(file.Handle);
            Kill(file);
        }
        node.Files.Clear();
        foreach (var call in _calls.Values.Where(c => c.Node == node).ToList())
        {
            _calls.Remove(call.Request.Id);
            if (!call.Answered)
            {
                call.Answered = true;
                Answer(call.Queue, call.Chain, call.Request.Id, -ENODEV);
            }
            Cancel(call);
        }
    }

    private void Kill(OpenFile file)
    {
        file.Dead = true;
        if (file.InFlight > 0 || file.Disposing) return;
        file.Disposing = true;
        DisposeLater(file.File);
    }

    private static void Cancel(Call call)
    {
        if (call.CancelSent) return;
        call.CancelSent = true;
        ThreadPool.UnsafeQueueUserWorkItem(static c => c.Cancel(), call.Cancellation, preferLocal: false);
    }

    private void DisposeLater(ManagedDeviceFile file)
        => ThreadPool.UnsafeQueueUserWorkItem(static s => _ = s.Transport.DisposeAsync(s.File), (Transport: this, File: file), preferLocal: false);

    private async Task DisposeAsync(ManagedDeviceFile file)
    {
        try
        {
            await file.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failures);
            _log($"[host] managed device {file.Node?.Path ?? "?"}: dispose: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The driver started (its first event kick since a reset): every node it has not heard of is announced, and
    /// <see cref="Ready"/> completes once the driver has answered for each of them.
    /// </summary>
    private void DriverUp(Virtqueue eventQueue)
    {
        _driverUp = true;
        _eventQueue = eventQueue;
        foreach (var node in _nodes.Values.Where(n => n.State == NodeState.Pending).OrderBy(n => n.Id))
        {
            _starting.Add(node);
            Announce(node);
        }
        Started(null);
    }

    /// <summary>The driver answered for <paramref name="node"/>, or the node went: Ready, when it was the last of those.</summary>
    private void Started(ManagedDeviceNode? node)
    {
        if (node is not null && !_starting.Remove(node)) return;
        if (_driverUp && _starting.Count == 0) _ready.TrySetResult();
    }

    /// <summary>
    /// The driver is gone (a reset, or the machine ended): its queues are dead, so nothing is answered any more. Every
    /// file dies, every handler's token is cancelled, and the nodes are announced again when the driver starts again.
    /// </summary>
    private void DriverGone()
    {
        _driverUp = false;
        _eventQueue = null;
        _starting.Clear();
        _eventBuffers.Clear();
        _nodeEvents.Clear();
        foreach (var file in _readyFiles) file.Queued = false;
        _readyFiles.Clear();
        foreach (var call in _calls.Values)
        {
            call.Answered = true;
            Cancel(call);
        }
        _calls.Clear();
        _opening.Clear();
        foreach (var file in _files.Values) Kill(file);
        _files.Clear();
        foreach (var node in _nodes.Values.ToList())
        {
            node.Files.Clear();
            switch (node.State)
            {
                case NodeState.Announced or NodeState.Live:
                    node.State = NodeState.Pending;
                    node.Major = node.Minor = 0;
                    break;
                case NodeState.Removing:
                    // A reset driver has removed its nodes
                    Forget(node);
                    break;
            }
        }
    }

    /// <summary>Fills the free event buffers: the node events in order, then the newest readiness of each file that changed.</summary>
    private void Pump()
    {
        if (!_driverUp || _eventQueue is not { } queue) return;
        Span<byte> buffer = stackalloc byte[Rlcdev.EventSize];
        while (_eventBuffers.Count > 0)
        {
            Rlcdev.Event e;
            if (_nodeEvents.Count > 0)
            {
                var (type, node) = _nodeEvents[0];
                _nodeEvents.RemoveAt(0);
                var d = node.Definition;
                e = type == Rlcdev.EventNodeAdd
                    ? new(type, node.Id, Mode: (uint)d.Mode, Uid: d.UserId, Gid: d.GroupId, Flags: d.Seekable ? Rlcdev.NodeSeekable : 0, Size: (ulong)node.CurrentSize, Name: d.Name)
                    : new(type, node.Id, Size: (ulong)node.CurrentSize);
            }
            else if (_readyFiles.TryDequeue(out var file))
            {
                file.Queued = false;
                if (file.Dead) continue;
                var (events, sequence) = file.File.ReadinessState;
                // An answer carried it already
                if (sequence == file.SentSequence) continue;
                file.SentSequence = sequence;
                e = new(Rlcdev.EventReady, file.Node.Id, file.Handle, events, sequence);
            }
            else
            {
                break;
            }
            e.Write(buffer);
            queue.Complete(_eventBuffers.Dequeue(), buffer);
            Interlocked.Increment(ref _events);
        }
    }
}

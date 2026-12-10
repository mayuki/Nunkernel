using System.Buffers.Binary;
using System.Text;
using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>rlcdev's device model (<see cref="ManagedDeviceTransport"/>), driven the way the guest's driver drives it.</summary>
public sealed class ManagedDeviceTests : IDisposable
{
    private const int EINTR = 4, EIO = 5, EAGAIN = 11, EEXIST = 17, ENODEV = 19, EINVAL = 22, ENOTTY = 25, ENOSYS = 38;
    private const uint ReadWrite = 2, NonBlocking = 0x800;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly IoctlCommand Increment = IoctlCommand.ReadWrite<int>('T', 1);

    private readonly LinearMemory _memory = LinearMemory.Allocate(8);
    private readonly List<string> _log = [];
    private VirtioHost _host = null!;
    private VirtioDriver _driver = null!;
    private ManagedDeviceCollection _devices = null!;
    private ulong _nextId = 1;
    private ulong _nextHandle = 1;

    public void Dispose() => _memory.Dispose();

    private void Log(string message)
    {
        lock (_log) _log.Add(message);
    }

    private string[] Logged
    {
        get { lock (_log) return [.. _log]; }
    }

    // ---- The guest's side ----

    private void Start(params ManagedDeviceDefinition[] boot) => Start(new ManagedDevicesOptions { Devices = boot, MaxTransferSize = 4096 });

    private void Start(ManagedDevicesOptions options)
    {
        VirtioDriver? driver = null;
        _host = new VirtioHost(() => _memory, irq => driver!.RaiseIrq(irq), Log);
        _devices = new ManagedDeviceCollection(options, Log);
        _host.Add(_devices.Transport);
        _driver = driver = new VirtioDriver(_memory, _host);
        _driver.Start(queues: 3);
    }

    /// <summary>Makes <paramref name="buffers"/> event buffers available: the events the host gave during the kick.</summary>
    private List<Rlcdev.Event> KickEvents(int buffers)
    {
        for (int i = 0; i < buffers; i++) _driver.AddWritable(Rlcdev.EventQueue, Rlcdev.EventSize);
        _driver.Notify(Rlcdev.EventQueue);
        return TakeEvents();
    }

    /// <summary>The events in the used ring, without an interrupt: those the host gave inside a notification.</summary>
    private List<Rlcdev.Event> TakeEvents()
    {
        var events = new List<Rlcdev.Event>();
        while (_driver.Reap(Rlcdev.EventQueue) is { } used)
        {
            Assert.Equal(Rlcdev.EventSize, used.Response.Length);
            events.Add(Rlcdev.Event.Read(used.Response));
        }
        return events;
    }

    /// <summary>Takes the interrupt first: the events the host gave from other threads.</summary>
    private List<Rlcdev.Event> ReapEvents()
    {
        _host.Interrupt(0);
        return TakeEvents();
    }

    private async Task<Rlcdev.Event> NextEventAsync()
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            if (ReapEvents() is [var e, ..]) return e;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("no event");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private sealed record Answer(ushort Head, Rlcdev.Response Response, byte[] Payload)
    {
        public int Error => Response.Error;
        public ulong Value => Response.Value;
    }

    /// <summary>A request; an OPEN without <paramref name="file"/> gets a new handle, as the driver chooses them.</summary>
    private ushort Send(uint op, uint node = 0, ulong? file = null, ulong arg0 = 0, ulong arg1 = 0, ReadOnlySpan<byte> payload = default, int room = 0,
        ulong? id = null, uint flags = ReadWrite)
    {
        var request = new byte[Rlcdev.RequestSize + payload.Length];
        new Rlcdev.Request(id ?? _nextId++, op, node, file ?? (op == Rlcdev.OpOpen ? _nextHandle++ : 0), 100, flags, arg0, arg1).Write(request);
        payload.CopyTo(request.AsSpan(Rlcdev.RequestSize));
        ushort head = _driver.Add(Rlcdev.RequestQueue, request, Rlcdev.ResponseSize + room);
        _driver.Notify(Rlcdev.RequestQueue);
        return head;
    }

    private Answer? TryReap()
    {
        if (_driver.Reap(Rlcdev.RequestQueue) is not { } used) return null;
        Assert.True(used.Response.Length >= Rlcdev.ResponseSize);
        var response = Rlcdev.Response.Read(used.Response);
        Assert.Equal(used.Response.Length - Rlcdev.ResponseSize, (int)response.Length);
        return new(used.Head, response, used.Response[Rlcdev.ResponseSize..]);
    }

    /// <summary>A request answered inside the kick (inline handlers, errors, RELEASE, NODE_STATUS).</summary>
    private Answer Call(uint op, uint node = 0, ulong? file = null, ulong arg0 = 0, ulong arg1 = 0, ReadOnlySpan<byte> payload = default, int room = 0,
        ulong? id = null, uint flags = ReadWrite)
    {
        ushort head = Send(op, node, file, arg0, arg1, payload, room, id, flags);
        var answer = TryReap();
        Assert.NotNull(answer);
        Assert.Equal(head, answer.Head);
        return answer;
    }

    /// <summary>The next answer, from whichever thread it came.</summary>
    private async Task<Answer> AnswerAsync()
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            _host.Interrupt(0);
            if (TryReap() is { } answer) return answer;
            if (DateTime.UtcNow > deadline) throw new TimeoutException("no answer");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private void Status(uint answered, uint node, int error, int major = 0, int minor = 0)
        => Assert.Equal(0, Call(Rlcdev.OpNodeStatus, node, arg0: answered, arg1: Rlcdev.NodeStatus(error, major, minor)).Error);

    private void CancelRequest(ulong id)
    {
        var request = new byte[Rlcdev.CancelSize];
        BinaryPrimitives.WriteUInt64LittleEndian(request, id);
        _driver.Add(Rlcdev.CancelQueue, request, 0);
        _driver.Notify(Rlcdev.CancelQueue);
        Assert.NotNull(_driver.Reap(Rlcdev.CancelQueue));
    }

    /// <summary>A machine with one node, made by the guest (240:0); no event buffer left.</summary>
    private ManagedDeviceNode Boot(ManagedDeviceDefinition definition)
    {
        Start(definition);
        var e = Assert.Single(KickEvents(1));
        Assert.Equal(Rlcdev.EventNodeAdd, e.Type);
        Status(Rlcdev.EventNodeAdd, e.Node, 0, 240, 0);
        var node = Assert.Single(_devices);
        Assert.True(node.IsCreated);
        return node;
    }

    private static byte[] OpenPayload()
    {
        var open = new byte[Rlcdev.OpenSize];
        new Rlcdev.Open(101, 1000, 1001, "test").Write(open);
        return open;
    }

    private async Task<Answer> OpenAsync(ManagedDeviceNode node)
    {
        ulong handle = _nextHandle;
        Send(Rlcdev.OpOpen, node.Id, payload: OpenPayload());
        var answer = await AnswerAsync();
        Assert.Equal(0, answer.Error);
        Assert.Equal(handle, answer.Value);
        return answer;
    }

    // ---- The host's side ----

    private sealed class TestFile : ManagedDeviceFile
    {
        public Func<Memory<byte>, DeviceIoContext, CancellationToken, ValueTask<int>>? OnRead;
        public Func<ReadOnlyMemory<byte>, DeviceIoContext, CancellationToken, ValueTask<int>>? OnWrite;
        public Func<DeviceIoctl, CancellationToken, ValueTask<long>>? OnIoctl;
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public int Fsyncs;

        public TestFile(bool flush = false) => WantsFlush = flush;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
            => OnRead is { } read ? read(buffer, io, cancellationToken) : base.ReadAsync(buffer, io, cancellationToken);

        public override ValueTask<int> WriteAsync(ReadOnlyMemory<byte> data, DeviceIoContext io, CancellationToken cancellationToken)
            => OnWrite is { } write ? write(data, io, cancellationToken) : base.WriteAsync(data, io, cancellationToken);

        public override ValueTask<long> IoctlAsync(DeviceIoctl ioctl, CancellationToken cancellationToken)
            => OnIoctl is { } call ? call(ioctl, cancellationToken) : base.IoctlAsync(ioctl, cancellationToken);

        public override ValueTask FsyncAsync(bool dataOnly, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Fsyncs);
            return default;
        }

        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Disposed.TrySetResult();
            return default;
        }
    }

    // ---- Tests ----

    [Fact]
    public void BootNodesAreMadeAtTheDriversFirstEventKick()
    {
        var device = ManagedDevice.Create(_ => new TestFile());
        Start(new ManagedDeviceDefinition("sensor0", device)
        {
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            GroupId = 20,
            Seekable = true,
            Size = 4096,
        }, new ManagedDeviceDefinition("managed/upper0", device));
        Assert.False(_devices.Ready.IsCompleted);
        Assert.Equal(2, _devices.Count);

        // Answered inside the kick: the driver makes them before its probe returns
        var events = KickEvents(4);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(Rlcdev.EventNodeAdd, e.Type));
        Assert.Equal(("sensor0", 0x180u, 0u, 20u, Rlcdev.NodeSeekable, 4096ul), (events[0].Name, events[0].Mode, events[0].Uid, events[0].Gid, events[0].Flags, events[0].Size));
        Assert.Equal(("managed/upper0", 0x1B6u, 0u), (events[1].Name, events[1].Mode, events[1].Flags));
        Assert.NotEqual(events[0].Node, events[1].Node);

        var sensor = _devices.Find("sensor0")!;
        Assert.False(sensor.IsCreated);
        Assert.Equal(0, sensor.Major);
        Status(Rlcdev.EventNodeAdd, events[0].Node, 0, 240, 0);
        // Ready once the driver has answered for every node it was given at its start
        Assert.False(_devices.Ready.IsCompleted);
        Status(Rlcdev.EventNodeAdd, events[1].Node, 0, 240, 0x101);
        Assert.True(_devices.Ready.IsCompletedSuccessfully);
        Assert.True(sensor.IsCreated);
        Assert.Equal((240, 0), (sensor.Major, sensor.Minor));
        Assert.Equal((240, 0x101), (_devices.Find("managed/upper0")!.Major, _devices.Find("managed/upper0")!.Minor));
        Assert.Equal("/dev/sensor0", sensor.Path);
    }

    [Fact]
    public void ConfigurationSpaceHasTheLimits()
    {
        Start(new ManagedDevicesOptions { MaxNodes = 7, MaxTransferSize = 8192 });
        var config = new byte[Rlcdev.ConfigSize];
        _memory.Write(0x100, new byte[16]);
        _host.Config(0, 0, 0x100, Rlcdev.ConfigSize, 0);
        _memory.Read(0x100, config);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(config));
        Assert.Equal(8192u, BinaryPrimitives.ReadUInt32LittleEndian(config.AsSpan(4)));
        Assert.Equal(16383u, BinaryPrimitives.ReadUInt32LittleEndian(config.AsSpan(8)));
        Assert.Equal((uint)Rlcdev.EventSize, BinaryPrimitives.ReadUInt32LittleEndian(config.AsSpan(12)));
        Assert.Equal(Rlcdev.DeviceId, _host.Init(0));
        Assert.Equal(256, _host.QueueMax(0, Rlcdev.RequestQueue));
        Assert.Equal(64, _host.QueueMax(0, Rlcdev.EventQueue));
        Assert.Equal(16, _host.QueueMax(0, Rlcdev.CancelQueue));
    }

    [Fact]
    public void InlineHandlersAnswerInsideTheKick()
    {
        var written = new MemoryStream();
        DeviceOpenContext? opened = null;
        var file = new TestFile(flush: true)
        {
            OnRead = (buffer, io, ct) =>
            {
                "hello"u8.CopyTo(buffer.Span);
                return ValueTask.FromResult(5);
            },
            OnWrite = (data, io, ct) =>
            {
                written.Write(data.Span);
                return ValueTask.FromResult(data.Length);
            },
            OnIoctl = (ioctl, ct) =>
            {
                if (ioctl.Command != Increment) throw new DeviceException(LinuxErrno.ENOTTY);
                Assert.Equal(0xBEEFul, ioctl.Argument);
                ioctl.WriteOutput(ioctl.ReadInput<int>() + 1);
                return ValueTask.FromResult(7L);
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(c =>
        {
            opened = c;
            return file;
        })) { Dispatch = ManagedDeviceDispatch.Inline });

        var open = Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload());
        Assert.Equal(0, open.Error);
        ulong handle = open.Value;
        Assert.Equal(Rlcdev.OpenFlush, open.Response.OpenFlags);
        Assert.Equal((uint)(PollEvents.In | PollEvents.Out), open.Response.Events);
        Assert.Equal(1u, open.Response.EventsSeq);
        Assert.Equal(new DeviceOpenContext(100, 101, 1000, 1001, "test", DeviceOpenFlags.ReadWrite), opened);
        Assert.Equal(FileAccess.ReadWrite, opened!.Value.Access);
        Assert.Same(node, file.Node);
        Assert.Equal(1, node.OpenFiles);

        var read = Call(Rlcdev.OpRead, node.Id, handle, arg1: 16, room: 16);
        Assert.Equal((0, 5ul), (read.Error, read.Value));
        Assert.Equal("hello"u8.ToArray(), read.Payload);

        var write = Call(Rlcdev.OpWrite, node.Id, handle, arg1: 3, payload: "abc"u8);
        Assert.Equal((0, 3ul), (write.Error, write.Value));
        Assert.Equal("abc"u8.ToArray(), written.ToArray());

        var input = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(input, 41);
        var ioctl = Call(Rlcdev.OpIoctl, node.Id, handle, arg0: Increment.Value, arg1: 0xBEEF, payload: input, room: 4);
        Assert.Equal((0, 7ul), (ioctl.Error, ioctl.Value));
        Assert.Equal(42, BinaryPrimitives.ReadInt32LittleEndian(ioctl.Payload));
        Assert.Equal(-ENOTTY, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 9).Value).Error);

        Assert.Equal(0, Call(Rlcdev.OpFsync, node.Id, handle, arg0: 1).Error);
        Assert.Equal(1, file.Fsyncs);
        Assert.Equal(0, Call(Rlcdev.OpFlush, node.Id, handle).Error);
        Assert.Equal(0, Call(Rlcdev.OpRelease, node.Id, handle).Error);
        Assert.Equal(0, node.OpenFiles);
    }

    [Fact]
    public async Task HeldReadIsAnsweredEintrAfterACancel()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new TestFile
        {
            OnRead = async (buffer, io, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return 0;
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        ulong handle = (await OpenAsync(node)).Value;

        Send(Rlcdev.OpRead, node.Id, handle, arg1: 8, room: 8, id: 77);
        await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        _host.Interrupt(0);
        Assert.Null(TryReap());
        // Another request with the id in flight is refused, and the first goes on
        Assert.Equal(-EINVAL, Call(Rlcdev.OpFsync, node.Id, handle, id: 77).Error);

        CancelRequest(77);
        var answer = await AnswerAsync();
        Assert.Equal((77ul, -EINTR), (answer.Response.Id, answer.Error));
        // A cancel for a request answered already does nothing
        CancelRequest(77);
    }

    [Fact]
    public async Task HeldReadKeepsItsDataAfterACancel()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new TestFile
        {
            OnRead = async (buffer, io, ct) =>
            {
                await gate.Task;
                "abc"u8.CopyTo(buffer.Span);
                return 3;
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        ulong handle = (await OpenAsync(node)).Value;
        Send(Rlcdev.OpRead, node.Id, handle, arg1: 8, room: 8, id: 9);
        CancelRequest(9);
        gate.SetResult();
        var answer = await AnswerAsync();
        Assert.Equal((0, 3ul), (answer.Error, answer.Value));
        Assert.Equal("abc"u8.ToArray(), answer.Payload);
    }

    [Fact]
    public async Task ReadinessEventsAreCoalescedPerFile()
    {
        var file = new TestFile();
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        var open = await OpenAsync(node);
        Assert.Equal(((uint)(PollEvents.In | PollEvents.Out), 1u), (open.Response.Events, open.Response.EventsSeq));

        // No buffer: they wait, and only the newest is sent
        file.Readiness = PollEvents.Out;
        file.Readiness = PollEvents.In;
        file.Readiness = PollEvents.In | PollEvents.HangUp;
        file.Readiness = PollEvents.In | PollEvents.HangUp;
        Assert.Empty(ReapEvents());
        var e = Assert.Single(KickEvents(2));
        Assert.Equal((Rlcdev.EventReady, node.Id, open.Value, (uint)(PollEvents.In | PollEvents.HangUp), 4u), (e.Type, e.Node, e.File, e.Events, e.EventsSeq));

        // With a buffer: at once (from this thread, so with the interrupt)
        file.Readiness = PollEvents.Out;
        e = Assert.Single(ReapEvents());
        Assert.Equal(((uint)PollEvents.Out, 5u), (e.Events, e.EventsSeq));
    }

    [Fact]
    public void AnAnswerCarriesTheReadinessAndSparesTheEvent()
    {
        var file = new TestFile();
        file.OnRead = (buffer, io, ct) =>
        {
            buffer.Span[0] = 1;
            file.Readiness = PollEvents.Out; // drained
            return ValueTask.FromResult(1);
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)) { Dispatch = ManagedDeviceDispatch.Inline });
        ulong handle = Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Value;
        var read = Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4);
        Assert.Equal(((uint)PollEvents.Out, 2u), (read.Response.Events, read.Response.EventsSeq));
        Assert.Empty(KickEvents(1));
        // Errors carry it too
        file.OnRead = (_, _, _) => throw new DeviceException(LinuxErrno.EAGAIN);
        var again = Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4, flags: ReadWrite | NonBlocking);
        Assert.Equal((-EAGAIN, (uint)PollEvents.Out, 2u), (again.Error, again.Response.Events, again.Response.EventsSeq));
    }

    [Fact]
    public void MalformedRequestsAreRefused()
    {
        var file = new TestFile { OnRead = (_, _, _) => ValueTask.FromResult(0) };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)) { Dispatch = ManagedDeviceDispatch.Inline });
        ulong handle = Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Value;

        _driver.Add(Rlcdev.RequestQueue, new byte[10], Rlcdev.ResponseSize);
        _driver.Notify(Rlcdev.RequestQueue);
        var shortRequest = TryReap();
        Assert.Equal((0ul, -EINVAL), (shortRequest!.Response.Id, shortRequest.Error));

        Assert.Equal(-EINVAL, Call(Rlcdev.OpRead, node.Id, handle, arg1: 5000, room: 5000).Error); // > MaxTransferSize
        Assert.Equal(-EINVAL, Call(Rlcdev.OpRead, node.Id, handle, arg1: 100, room: 50).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpWrite, node.Id, handle, arg1: 10, payload: "12345"u8).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.Write<long>('T', 2).Value, payload: new byte[4]).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.Read<long>('T', 2).Value, room: 4).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpOpen, node.Id, payload: new byte[8]).Error);
        Assert.Equal(-ENODEV, Call(Rlcdev.OpRead, node.Id, 999, arg1: 4, room: 4).Error);
        Assert.Equal(-ENODEV, Call(Rlcdev.OpRead, node.Id + 1, handle, arg1: 4, room: 4).Error);
        Assert.Equal(-ENODEV, Call(Rlcdev.OpOpen, 999, payload: OpenPayload()).Error);
        Assert.Equal(-ENOSYS, Call(42, node.Id, handle).Error);
        // Answers with nothing to do with a node the host knows are just given back
        Assert.Equal(0, Call(Rlcdev.OpRelease, node.Id, 999).Error);
        Assert.Equal(0, Call(Rlcdev.OpNodeStatus, 999, arg0: Rlcdev.EventNodeAdd).Error);
        // The file is fine
        Assert.Equal(0, Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4).Error);
    }

    [Fact]
    public void HandlersErrorsBecomeErrnos()
    {
        var file = new TestFile
        {
            OnRead = (buffer, _, _) => ValueTask.FromResult(buffer.Length + 1),
            OnWrite = (_, _, _) => throw new NotSupportedException(),
            OnIoctl = (ioctl, _) => ioctl.Command.Number switch
            {
                1 => throw new DeviceException(LinuxErrno.EAGAIN),
                2 => throw new NotSupportedException(),
                3 => throw new InvalidOperationException("boom"),
                4 => ValueTask.FromResult(-1L),
                5 => ValueTask.FromResult((long)ioctl.ReadInput<long>()),
                6 => throw new DeviceException(DeviceException.MaxError),
                7 => throw new DeviceException(DeviceException.MaxError + 1),
                _ => throw new DeviceException((LinuxErrno)5000),
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)) { Dispatch = ManagedDeviceDispatch.Inline });
        ulong handle = Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Value;

        Assert.Equal(-EAGAIN, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 1).Value).Error);
        Assert.Equal(-ENOTTY, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 2).Value).Error);
        Assert.Equal(-EIO, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 3).Value).Error);
        Assert.Contains(Logged, l => l.Contains("/dev/dev0") && l.Contains("boom"));
        Assert.Equal(-EIO, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 4).Value).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.Write<int>('T', 5).Value, payload: new byte[4]).Error);
        // Up to 511: the errnos past it are the guest kernel's own (ERESTARTSYS, ...), which its driver makes EIO too
        Assert.Equal(-511, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 6).Value).Error);
        Assert.Equal(-EIO, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 7).Value).Error);
        Assert.Contains(Logged, l => l.Contains("/dev/dev0") && l.Contains(nameof(DeviceException)));
        Assert.Equal(-EIO, Call(Rlcdev.OpIoctl, node.Id, handle, arg0: IoctlCommand.None('T', 8).Value).Error);
        Assert.Equal(-EIO, Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpWrite, node.Id, handle, arg1: 1, payload: "x"u8).Error);
        // A failed answer has no payload
        Assert.Empty(Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4).Payload);
    }

    [Fact]
    public void AFileIsOpenOnce()
    {
        var file = new TestFile();
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)) { Dispatch = ManagedDeviceDispatch.Inline });
        Assert.Equal(0, Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Error);
        Assert.Equal(-EIO, Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Error);
        Assert.Equal(1, node.OpenFiles);
        Assert.Equal(0, file.Disposals);
    }

    [Fact]
    public void TheDriverChoosesHandles()
    {
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => new TestFile { OnRead = (_, _, _) => ValueTask.FromResult(0) }))
        {
            Dispatch = ManagedDeviceDispatch.Inline,
        });
        // The answer names the file by the handle its OPEN gave
        Assert.Equal(7ul, Call(Rlcdev.OpOpen, node.Id, 7, payload: OpenPayload()).Value);
        // Not 0, nor one in use
        Assert.Equal(-EINVAL, Call(Rlcdev.OpOpen, node.Id, 0, payload: OpenPayload()).Error);
        Assert.Equal(-EINVAL, Call(Rlcdev.OpOpen, node.Id, 7, payload: OpenPayload()).Error);
        Assert.Equal(1, node.OpenFiles);
        Assert.Equal(0, Call(Rlcdev.OpRead, node.Id, 7, arg1: 4, room: 4).Error);
        // Free again once released
        Assert.Equal(0, Call(Rlcdev.OpRelease, node.Id, 7).Error);
        Assert.Equal(7ul, Call(Rlcdev.OpOpen, node.Id, 7, payload: OpenPayload()).Value);
        Assert.Equal(1, node.OpenFiles);
    }

    [Fact]
    public async Task ReleaseDisposesTheFileAfterItsLastCall()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new TestFile
        {
            OnRead = async (buffer, io, ct) =>
            {
                started.TrySetResult();
                await gate.Task;
                return 0;
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        ulong handle = (await OpenAsync(node)).Value;
        // An abandoned request (the guest's waiter was killed) and the file's last close
        Send(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4);
        await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, Call(Rlcdev.OpRelease, node.Id, handle).Error);
        Assert.Equal(0, node.OpenFiles);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(0, file.Disposals);
        gate.SetResult();
        var answer = await AnswerAsync();
        Assert.Equal(0, answer.Error);
        await file.Disposed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(1, file.Disposals);
    }

    [Fact]
    public async Task RemovalAnswersRequestsInFlightAndDisposesFiles()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var file = new TestFile
        {
            OnRead = async (buffer, io, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    await leave.Task;
                    throw;
                }
                return 0;
            },
        };
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        ulong handle = (await OpenAsync(node)).Value;
        Send(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4, id: 5);
        await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        var removing = node.RemoveAsync(TestContext.Current.CancellationToken).AsTask();
        var answer = await AnswerAsync();
        Assert.Equal((5ul, -ENODEV), (answer.Response.Id, answer.Error));
        Assert.Equal(0, node.OpenFiles);
        // NODE_REMOVE waits for a buffer; the file for its handler
        Assert.False(removing.IsCompleted);
        var e = Assert.Single(KickEvents(2));
        Assert.Equal((Rlcdev.EventNodeRemove, node.Id), (e.Type, e.Node));
        Assert.Equal(0, file.Disposals);
        leave.SetResult();
        await file.Disposed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        // Requests that crossed the removal
        Assert.Equal(-ENODEV, Call(Rlcdev.OpRead, node.Id, handle, arg1: 4, room: 4).Error);
        Assert.Equal(-ENODEV, Call(Rlcdev.OpOpen, node.Id, payload: OpenPayload()).Error);
        Assert.False(removing.IsCompleted);
        Status(Rlcdev.EventNodeRemove, node.Id, 0);
        await removing.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(node.IsRemoved);
        Assert.Empty(_devices);
        // And the name is free again
        var again = _devices.AddAsync("dev0", ManagedDevice.Create(_ => new TestFile()), TestContext.Current.CancellationToken).AsTask();
        e = Assert.Single(ReapEvents());
        Assert.Equal((Rlcdev.EventNodeAdd, "dev0"), (e.Type, e.Name));
        Assert.NotEqual(node.Id, e.Node);
        Status(Rlcdev.EventNodeAdd, e.Node, 0, 240, 1);
        Assert.Equal(1, (await again).Minor);
    }

    [Fact]
    public async Task NodesAreAddedWhileTheMachineRuns()
    {
        var device = ManagedDevice.Create(_ => new TestFile());
        Start();
        Assert.Empty(KickEvents(2));
        Assert.True(_devices.Ready.IsCompletedSuccessfully);

        var adding = _devices.AddAsync(new ManagedDeviceDefinition("hot0", device) { UserId = 1000 }, TestContext.Current.CancellationToken).AsTask();
        var e = Assert.Single(ReapEvents());
        Assert.Equal((Rlcdev.EventNodeAdd, "hot0", 1000u), (e.Type, e.Name, e.Uid));
        Assert.False(adding.IsCompleted);
        Status(Rlcdev.EventNodeAdd, e.Node, 0, 240, 3);
        var node = await adding.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal((240, 3), (node.Major, node.Minor));

        var refused = _devices.AddAsync("hot1", device, TestContext.Current.CancellationToken).AsTask();
        e = Assert.Single(ReapEvents());
        Status(Rlcdev.EventNodeAdd, e.Node, -EEXIST);
        var error = await Assert.ThrowsAsync<DeviceException>(() => refused);
        Assert.Equal(LinuxErrno.EEXIST, error.Error);
        Assert.Equal(new[] { node }, _devices);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _devices.AddAsync("hot0", device, TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => _devices.AddAsync("../hot", device, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ACancelledAddTakesTheNodeAway()
    {
        Start();
        using var cts = new CancellationTokenSource();
        var adding = _devices.AddAsync("hot0", ManagedDevice.Create(_ => new TestFile()), cts.Token).AsTask();
        Assert.Single(_devices);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adding);
        Assert.Empty(_devices);
        // Never announced, so nothing is sent when the driver starts
        Assert.Empty(KickEvents(2));
    }

    [Fact]
    public void SizeChangesOfASeekableNodeAreSent()
    {
        var node = Boot(new ManagedDeviceDefinition("disk0", ManagedDevice.Create(_ => new TestFile())) { Seekable = true, Size = 100 });
        node.SetSize(200);
        node.SetSize(300);
        Assert.Equal(300, node.Size);
        var e = Assert.Single(KickEvents(2));
        Assert.Equal((Rlcdev.EventNodeSize, node.Id, 300ul), (e.Type, e.Node, e.Size));
    }

    [Fact]
    public async Task ADriverWithoutRlcdevFaultsReady()
    {
        var device = ManagedDevice.Create(_ => new TestFile());
        Start(new ManagedDeviceDefinition("boot0", device));
        var adding = _devices.AddAsync("hot0", device, TestContext.Current.CancellationToken).AsTask();
        _devices.UserSpaceStarted();
        await Assert.ThrowsAsync<ManagedDeviceUnavailableException>(() => _devices.Ready);
        await Assert.ThrowsAsync<ManagedDeviceUnavailableException>(() => adding);
        Assert.Equal(new[] { "boot0" }, _devices.Select(n => n.Name));
    }

    [Fact]
    public async Task UserSpaceAfterTheDriverChangesNothing()
    {
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => new TestFile())));
        _devices.UserSpaceStarted();
        await _devices.Ready;
        Assert.True(node.IsCreated);
    }

    [Fact]
    public async Task AResetForgetsTheFilesAndAnnouncesTheNodesAgain()
    {
        var file = new TestFile();
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        await OpenAsync(node);
        _driver.Start(queues: 3);
        await file.Disposed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.False(node.IsCreated);
        Assert.Equal(0, node.OpenFiles);
        var e = Assert.Single(KickEvents(1));
        Assert.Equal((Rlcdev.EventNodeAdd, node.Id, "dev0"), (e.Type, e.Node, e.Name));
        Status(Rlcdev.EventNodeAdd, node.Id, 0, 241, 0);
        Assert.True(node.IsCreated);
        Assert.Equal(241, node.Major);
    }

    [Fact]
    public async Task TheMachinesEndTakesEverythingAway()
    {
        var file = new TestFile();
        var node = Boot(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => file)));
        await OpenAsync(node);
        var removed = node.RemoveAsync(TestContext.Current.CancellationToken).AsTask();
        _devices.Stop("halt");
        await removed.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await file.Disposed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Empty(_devices);
        Assert.True(node.IsRemoved);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _devices.AddAsync("dev1", ManagedDevice.Create(_ => file), TestContext.Current.CancellationToken).AsTask());
        // Ready had completed, and stays so
        await _devices.Ready;
    }

    [Fact]
    public async Task TheMachinesEndBeforeTheDriverFaultsReady()
    {
        Start(new ManagedDeviceDefinition("dev0", ManagedDevice.Create(_ => new TestFile())));
        _devices.Stop("halt");
        await Assert.ThrowsAsync<ManagedDeviceUnavailableException>(() => _devices.Ready);
    }

    [Fact]
    public async Task APipeDeviceEchoesWhatTheApplicationWrites()
    {
        var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = ManagedDevice.FromPipe(async (pipe, ct) =>
        {
            try
            {
                while (true)
                {
                    var read = await pipe.Input.ReadAsync(ct);
                    foreach (var segment in read.Buffer)
                        await pipe.Output.WriteAsync(Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(segment.Span).ToUpperInvariant()), ct);
                    pipe.Input.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted) break;
                }
            }
            finally
            {
                served.TrySetResult();
            }
        });
        var node = Boot(new ManagedDeviceDefinition("upper0", device));
        var open = await OpenAsync(node);
        ulong handle = open.Value;
        Assert.Equal((uint)PollEvents.Out, open.Response.Events);
        Assert.Empty(KickEvents(2));

        Send(Rlcdev.OpWrite, node.Id, handle, arg1: 5, payload: "hello"u8);
        var write = await AnswerAsync();
        Assert.Equal((0, 5ul), (write.Error, write.Value));
        var e = await NextEventAsync();
        Assert.Equal(Rlcdev.EventReady, e.Type);
        Assert.Equal(PollEvents.In | PollEvents.Out, (PollEvents)e.Events);

        Send(Rlcdev.OpRead, node.Id, handle, arg1: 16, room: 16);
        var read = await AnswerAsync();
        Assert.Equal((0, 5ul), (read.Error, read.Value));
        Assert.Equal("HELLO"u8.ToArray(), read.Payload);
        Assert.Equal(PollEvents.Out, (PollEvents)read.Response.Events);

        Send(Rlcdev.OpRead, node.Id, handle, arg1: 16, room: 16, flags: ReadWrite | NonBlocking);
        Assert.Equal(-EAGAIN, (await AnswerAsync()).Error);

        Assert.Equal(0, Call(Rlcdev.OpRelease, node.Id, handle).Error);
        await served.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task APipeDeviceEndsWhenTheApplicationReturns()
    {
        var device = ManagedDevice.FromPipe(async (pipe, ct) => await pipe.Output.WriteAsync("bye"u8.ToArray(), ct));
        var node = Boot(new ManagedDeviceDefinition("bye0", device));
        ulong handle = (await OpenAsync(node)).Value;
        Send(Rlcdev.OpRead, node.Id, handle, arg1: 16, room: 16);
        Assert.Equal("bye"u8.ToArray(), (await AnswerAsync()).Payload);
        Send(Rlcdev.OpRead, node.Id, handle, arg1: 16, room: 16);
        var end = await AnswerAsync();
        Assert.Equal((0, 0ul), (end.Error, end.Value));
        Assert.Equal(PollEvents.In | PollEvents.Out | PollEvents.HangUp, (PollEvents)end.Response.Events);
        Send(Rlcdev.OpWrite, node.Id, handle, arg1: 1, payload: "x"u8);
        Assert.Equal(-32, (await AnswerAsync()).Error); // EPIPE
    }

    [Fact]
    public void IoctlCommandsHaveLinuxsEncoding()
    {
        // _IOR('S', 1, int), _IOW('x', 2, long), _IOWR('T', 1, int), _IO('T', 9)
        Assert.Equal(0x80045301u, IoctlCommand.Read<int>('S', 1).Value);
        Assert.Equal(0x40087802u, IoctlCommand.Write<long>('x', 2).Value);
        Assert.Equal(0xC0045401u, Increment.Value);
        Assert.Equal(0x00005409u, IoctlCommand.None('T', 9).Value);
        var command = new IoctlCommand(0xC0105A07);
        Assert.Equal((IoctlDirection.ReadWrite, 16, (byte)'Z', (byte)7), (command.Direction, command.Size, command.Type, command.Number));
        Assert.Throws<ArgumentOutOfRangeException>(() => IoctlCommand.Create(IoctlDirection.Read, 'S', 1, 0x4000));
    }

    [Fact]
    public void NamesAreChecked()
    {
        Assert.True(ManagedDeviceDefinition.IsValidName("mydevice0"));
        Assert.True(ManagedDeviceDefinition.IsValidName("managed/sensor.0_a-b"));
        Assert.False(ManagedDeviceDefinition.IsValidName(""));
        Assert.False(ManagedDeviceDefinition.IsValidName("a//b"));
        Assert.False(ManagedDeviceDefinition.IsValidName("/abs"));
        Assert.False(ManagedDeviceDefinition.IsValidName("a/../b"));
        Assert.False(ManagedDeviceDefinition.IsValidName("."));
        Assert.False(ManagedDeviceDefinition.IsValidName("sp ace"));
        Assert.False(ManagedDeviceDefinition.IsValidName(new string('a', 64)));
        Assert.Throws<ArgumentException>(() => new ManagedDeviceCollection(new ManagedDevicesOptions
        {
            Devices = [new("a", ManagedDevice.Create(_ => new TestFile())), new("a", ManagedDevice.Create(_ => new TestFile()))],
        }, _ => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ManagedDeviceCollection(new ManagedDevicesOptions { MaxNodes = 300 }, _ => { }));
    }

    [Fact]
    public void DeviceNumbersAreLinuxs()
    {
        Assert.Equal((240, 0), Rlcdev.DecodeDevice(Rlcdev.EncodeDevice(240, 0)));
        Assert.Equal((511, 0x12345), Rlcdev.DecodeDevice(Rlcdev.EncodeDevice(511, 0x12345)));
        // new_encode_dev(MKDEV(8, 1)) = 0x801
        Assert.Equal(0x801u, Rlcdev.EncodeDevice(8, 1));
    }
}

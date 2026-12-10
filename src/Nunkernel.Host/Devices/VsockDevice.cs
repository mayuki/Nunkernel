using Nunkernel.Host;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Devices;

/// <summary>
/// The kernel's end of kwvsock (net/vmw_vsock/kwvsock.c; upstream js/core/vsock.ts VsockDevice): a packet pipe.
/// The guest's packets are copied out in <c>wasm_driver_vsock_send</c> and handed to <see cref="PacketFromGuest"/>;
/// <see cref="Deliver"/> queues a packet for the guest and raises the vsock IRQ. No import blocks.
/// </summary>
internal sealed class VsockDevice
{
    public const int Irq = 6;
    private const int ENODEV = 19;

    private readonly bool _enabled;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _toGuest = new();
    private bool _closed;
    // The connections (guest port, host port) a restored kernel keeps
    private HashSet<(uint Guest, uint Host)> _keep = [];
    // The kernel's driver started (Init), with the guest's CID and the largest packet it takes: what a snapshot keeps
    private bool _started;
    private uint _guestCid, _rxMax;

    public VsockDevice(bool enabled, Func<LinearMemory> memory, Action<int> raiseIrq)
    {
        _enabled = enabled;
        _memory = memory;
        _raiseIrq = raiseIrq;
    }

    /// <summary>A packet from the guest (header and payload, a copy). Called on a kernel thread.</summary>
    public Action<byte[]>? PacketFromGuest { get; set; }

    /// <summary>The kernel's driver started: the guest's CID and the largest packet it takes.</summary>
    public Action<uint, uint>? Ready { get; set; }

    public long PacketsFromGuest, PacketsToGuest;

    /// <summary>Queues a packet for the guest and raises the IRQ. Callable from any thread.</summary>
    public void Deliver(byte[] packet)
    {
        lock (_lock)
        {
            if (!_enabled || _closed) return;
            _toGuest.Enqueue(packet);
        }
        _raiseIrq(Irq);
    }

    /// <summary>The kernel exited: drop what is queued.</summary>
    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _toGuest.Clear();
        }
    }

    public int Init(int guestCid, int rxMax)
    {
        if (!_enabled) return -ENODEV;
        (_started, _guestCid, _rxMax) = (true, (uint)guestCid, (uint)rxMax);
        Ready?.Invoke((uint)guestCid, (uint)rxMax);
        return 0;
    }

    /// <summary>What a snapshot keeps: the driver's start (the restored kernel does not start it again); null without the device.</summary>
    public VsockSnapshot? SaveState() => _enabled ? new VsockSnapshot(_started, _guestCid, _rxMax) : null;

    /// <summary>A restored kernel's driver started in the snapshot: tell the host's end, as its start did.</summary>
    public void RestoreState(VsockSnapshot state)
    {
        if (!_enabled || !state.Started) return;
        (_started, _guestCid, _rxMax) = (true, state.GuestCid, state.RxMax);
        Ready?.Invoke(state.GuestCid, state.RxMax);
    }

    public int Send(long header, long data, int length)
    {
        var mem = _memory();
        var packet = new byte[VsockHeader.Size + (uint)length];
        mem.Read((ulong)header, packet.AsSpan(0, VsockHeader.Size));
        if (length > 0) mem.Read((ulong)data, packet.AsSpan(VsockHeader.Size));
        Interlocked.Increment(ref PacketsFromGuest);
        PacketFromGuest?.Invoke(packet);
        return 0;
    }

    /// <summary>
    /// After a restore the kernel resets every connected socket except those the host keeps (its park restore notifier
    /// asks): the mounts' (<see cref="KeepConnections"/>), whose host ends the restored host took over.
    /// </summary>
    public int Keep(int guestPort, int hostPort)
    {
        lock (_lock) return _keep.Contains(((uint)guestPort, (uint)hostPort)) ? 1 : 0;
    }

    /// <summary>A restore, before the kernel runs: the connections (guest port, host port) the kernel keeps.</summary>
    public void KeepConnections(IEnumerable<(uint Guest, uint Host)> connections)
    {
        lock (_lock) _keep = [.. connections];
    }

    /// <summary>Packets wait for the guest (at a snapshot's consistent point: a kept connection would lose them).</summary>
    public bool HasQueued
    {
        get { lock (_lock) return _toGuest.Count > 0; }
    }

    public int RxLength()
    {
        lock (_lock) return _toGuest.TryPeek(out var p) ? p.Length : 0;
    }

    public int Receive(long buffer, int max)
    {
        byte[]? packet;
        lock (_lock)
        {
            if (!_toGuest.TryDequeue(out packet)) return 0;
        }
        if (buffer != 0)
        {
            _memory().Write((ulong)buffer, packet.AsSpan(0, Math.Min(packet.Length, (int)(uint)max)));
            Interlocked.Increment(ref PacketsToGuest);
        }
        return packet.Length;
    }
}

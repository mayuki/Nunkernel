using Nunkernel.Host;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Networking;

/// <summary>
/// The kernel's end of kwnet (drivers/net/kwnet.c; upstream js/core/kernel.ts netImports): frames from the guest go
/// to the attached <see cref="INetworkDevice"/>, frames for the guest are queued and announced with the net IRQ.
/// </summary>
internal sealed class NetDevice
{
    public const int Irq = 2;

    private readonly INetworkDevice? _device;
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Lock _lock = new();
    private readonly Queue<byte[]> _rx = new();
    private bool _closed;
    // The MAC the guest's driver got when it started: what a snapshot keeps
    private byte[]? _mac;

    public NetDevice(INetworkDevice? device, Func<LinearMemory> memory, Action<int> raiseIrq)
    {
        _device = device;
        _memory = memory;
        _raiseIrq = raiseIrq;
    }

    public long FramesFromGuest, FramesToGuest;

    /// <summary>Queues a frame for the guest. Callable from any thread.</summary>
    private void Deliver(byte[] frame)
    {
        lock (_lock)
        {
            if (_closed) return;
            _rx.Enqueue(frame);
        }
        _raiseIrq(Irq);
    }

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
            _rx.Clear();
        }
    }

    /// <summary>wasm_driver_net_init(mac): writes the MAC; -1 without a network.</summary>
    public long Init(long mac)
    {
        if (_device is null) return -1;
        _memory().Write((ulong)mac, _device.MacAddress[..6]);
        _mac = _device.MacAddress[..6].ToArray();
        _device.Attach(Deliver);
        return 0;
    }

    /// <summary>What a snapshot keeps: the MAC the driver got (null if it had not started); null without a network.</summary>
    public NetworkSnapshot? SaveState() => _device is null ? null : new NetworkSnapshot(_mac);

    /// <summary>A restored kernel's driver started in the snapshot: attach the device again, as its start did.</summary>
    public void RestoreState(NetworkSnapshot state)
    {
        if (_device is null || state.Mac is null) return;
        _mac = state.Mac;
        _device.Attach(Deliver);
    }

    public long Send(long buffer, long length)
    {
        Interlocked.Increment(ref FramesFromGuest);
        _device?.Send(_memory().GetSpan((ulong)buffer, (int)length));
        return length;
    }

    public long RxLength()
    {
        lock (_lock) return _rx.TryPeek(out var f) ? f.Length : 0;
    }

    public long Receive(long buffer, long max)
    {
        byte[]? frame;
        lock (_lock)
        {
            if (!_rx.TryDequeue(out frame)) return 0;
        }
        if (buffer != 0)
        {
            _memory().Write((ulong)buffer, frame.AsSpan(0, (int)Math.Min(frame.Length, max)));
            Interlocked.Increment(ref FramesToGuest);
        }
        return frame.Length;
    }
}

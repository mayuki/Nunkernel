using Nunkernel.Devices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Host.Test;

/// <summary>
/// Drives a device of a <see cref="VirtioHost"/> the way the kernel's kwvirtio and a virtio driver do: the rings of
/// its queues and the commands' buffers are in the guest memory, and every call is one of the transport's imports.
/// </summary>
internal sealed class VirtioDriver
{
    public const int QueueSize = 8;
    private const int DescNext = 1, DescWrite = 2;
    private const ulong Rings = 0x1000, RingBytes = 0x1000, Buffers = 0x20000, BufferBytes = 0x4000;

    private readonly LinearMemory _memory;
    private readonly VirtioHost _host;
    private readonly int _device;
    private readonly ushort[] _lastUsed = new ushort[4];
    private readonly ushort[] _nextDescriptor = new ushort[4];

    public VirtioDriver(LinearMemory memory, VirtioHost host, int device = 0)
    {
        _memory = memory;
        _host = host;
        _device = device;
    }

    /// <summary>The interrupts the host raised (WASM_IRQ_VIRTIO each time).</summary>
    public List<int> Irqs { get; } = [];

    public void RaiseIrq(int irq)
    {
        lock (Irqs) Irqs.Add(irq);
    }

    public int IrqCount
    {
        get { lock (Irqs) return Irqs.Count; }
    }

    public static ulong Desc(int queue) => Rings + (ulong)queue * 3 * RingBytes;
    public static ulong Avail(int queue) => Desc(queue) + RingBytes;
    public static ulong Used(int queue) => Desc(queue) + 2 * RingBytes;

    /// <summary>What a driver does when it probes: the status bytes, the features, each queue's rings, DRIVER_OK.</summary>
    public void Start(int queues, long features = 1L << 32)
    {
        _host.Status(_device, 0);
        _host.Status(_device, 1 | 2);
        Assert.Equal(0, _host.SetFeatures(_device, features));
        _host.Status(_device, 1 | 2 | 8);
        for (int q = 0; q < queues; q++)
        {
            _memory.GetSpan(Desc(q), (int)(3 * RingBytes)).Clear();
            _lastUsed[q] = 0;
            _nextDescriptor[q] = 0;
            Assert.Equal(0, _host.QueueSet(_device, q, QueueSize, (long)Desc(q), (long)Avail(q), (long)Used(q)));
        }
        _host.Status(_device, 1 | 2 | 8 | 4);
    }

    public ushort UsedIndex(int queue) => _memory.ReadU16(Used(queue) + 2);

    /// <summary>Where the buffers of the chain whose head is <paramref name="head"/> are: the request, then the response.</summary>
    public static ulong RequestAt(int head) => Buffers + (ulong)head * BufferBytes;
    public static ulong ResponseAt(int head) => RequestAt(head) + BufferBytes / 2;

    /// <summary>
    /// Makes a chain available: the request in a readable buffer, then <paramref name="responseSize"/> writable bytes.
    /// Returns the chain's head. The host hears of it with <see cref="Notify"/>.
    /// </summary>
    public ushort Add(int queue, ReadOnlySpan<byte> request, int responseSize)
    {
        ushort head = _nextDescriptor[queue];
        _nextDescriptor[queue] = (ushort)((head + 2) % QueueSize);
        _memory.Write(RequestAt(head), request);
        _memory.GetSpan(ResponseAt(head), responseSize).Fill(0xEE);
        Descriptor(queue, head, RequestAt(head), request.Length, responseSize > 0 ? DescNext : 0, head + 1);
        if (responseSize > 0) Descriptor(queue, head + 1, ResponseAt(head), responseSize, DescWrite, 0);
        ushort index = _memory.ReadU16(Avail(queue) + 2);
        _memory.WriteU16(Avail(queue) + 4 + 2 * (ulong)(index % QueueSize), head);
        _memory.WriteU16(Avail(queue) + 2, (ushort)(index + 1));
        return head;
    }

    /// <summary>Makes a chain of one writable buffer of <paramref name="size"/> bytes available (an empty buffer for the device to fill). Returns its head.</summary>
    public ushort AddWritable(int queue, int size)
    {
        ushort head = _nextDescriptor[queue];
        _nextDescriptor[queue] = (ushort)((head + 2) % QueueSize);
        _memory.GetSpan(ResponseAt(head), size).Fill(0xEE);
        Descriptor(queue, head, ResponseAt(head), size, DescWrite, 0);
        ushort index = _memory.ReadU16(Avail(queue) + 2);
        _memory.WriteU16(Avail(queue) + 4 + 2 * (ulong)(index % QueueSize), head);
        _memory.WriteU16(Avail(queue) + 2, (ushort)(index + 1));
        return head;
    }

    public void Descriptor(int queue, int index, ulong address, int length, int flags, int next)
    {
        ulong d = Desc(queue) + 16 * (ulong)index;
        _memory.WriteU64(d, address);
        _memory.WriteU32(d + 8, (uint)length);
        _memory.WriteU16(d + 12, (ushort)flags);
        _memory.WriteU16(d + 14, (ushort)next);
    }

    public void Notify(int queue) => _host.Notify(_device, queue);

    /// <summary>The next chain the host returned, with what it wrote, or null when the used ring has nothing new.</summary>
    public (ushort Head, byte[] Response)? Reap(int queue)
    {
        if (UsedIndex(queue) == _lastUsed[queue]) return null;
        ulong entry = Used(queue) + 4 + 8 * (ulong)(_lastUsed[queue] % QueueSize);
        _lastUsed[queue]++;
        ushort head = (ushort)_memory.ReadU32(entry);
        int written = (int)_memory.ReadU32(entry + 4);
        return (head, _memory.GetSpan(ResponseAt(head), written).ToArray());
    }

    /// <summary>A command on queue 0 that the device answers during the notification: its response.</summary>
    public byte[] Send(ReadOnlySpan<byte> request, int responseSize = 2048)
    {
        ushort head = Add(0, request, responseSize);
        Notify(0);
        var used = Reap(0);
        Assert.NotNull(used);
        Assert.Equal(head, used.Value.Head);
        return used.Value.Response;
    }
}

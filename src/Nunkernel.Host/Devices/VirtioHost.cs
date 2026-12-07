using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nunkernel.Runtime.Execution;

namespace Nunkernel.Devices;

/// <summary>
/// A device model behind kwvirtio (<see cref="VirtioHost"/>; upstream js/core/virtio.ts VirtioDeviceModel). The
/// transport owns the status, the features and the queues; the model answers the config space and serves its queues.
/// Everything here is called on a kernel thread, CPU 0's, one call at a time, and must not block.
/// </summary>
internal interface IVirtioDevice
{
    /// <summary>The virtio device ID (16: GPU).</summary>
    int DeviceId { get; }

    /// <summary>The device's feature bits (the transport adds VIRTIO_F_VERSION_1).</summary>
    ulong Features { get; }

    /// <summary>The largest size of each queue; the queue count is the length.</summary>
    IReadOnlyList<int> QueueSizes { get; }

    /// <summary>The transport the device was added to: <paramref name="configChanged"/> tells the driver that the config space changed (callable from any thread).</summary>
    void Attach(Action configChanged);

    /// <summary>Copies the config space from <paramref name="offset"/> on (little endian); what is past its end stays 0.</summary>
    void ReadConfig(int offset, Span<byte> destination);

    /// <summary>The driver wrote <paramref name="data"/> at <paramref name="offset"/> of the config space.</summary>
    void WriteConfig(int offset, ReadOnlySpan<byte> data);

    /// <summary>The driver accepted these features (before FEATURES_OK).</summary>
    void SetFeatures(ulong features);

    /// <summary>A reset (status 0): forget everything the driver told.</summary>
    void Reset();

    /// <summary>The queue has new available chains.</summary>
    void Notify(Virtqueue queue);
}

/// <summary>One buffer of a descriptor chain: kernel memory at <see cref="Address"/>.</summary>
internal readonly record struct VirtqBuffer(ulong Address, uint Length);

/// <summary>A descriptor chain the driver made available: what the device reads, then what it writes.</summary>
internal sealed class VirtqChain(ushort head, VirtqBuffer[] readable, VirtqBuffer[] writable)
{
    /// <summary>The head descriptor's index, which names the chain in the used ring.</summary>
    public ushort Head { get; } = head;
    public VirtqBuffer[] Readable { get; } = readable;
    public VirtqBuffer[] Writable { get; } = writable;
    public long ReadableLength { get; } = readable.Sum(b => (long)b.Length);
    /// <summary>Bytes the device may write.</summary>
    public long WritableLength { get; } = writable.Sum(b => (long)b.Length);
}

/// <summary>A queue's chain is malformed, or names memory the kernel does not have: the device stops until it is reset.</summary>
internal sealed class VirtioException(string message) : Exception(message);

/// <summary>
/// A split virtqueue in kernel memory. The device takes the chains the driver made available (<see cref="Pop"/>, on a
/// kernel thread) and gives each back with its answer (<see cref="Complete"/>, from any thread).
/// </summary>
internal sealed class Virtqueue
{
    private const int DescNext = 1, DescWrite = 2, DescIndirect = 4;
    private const int AvailNoInterrupt = 1;

    private readonly Func<LinearMemory> _memory;
    private readonly Action<Virtqueue, VirtqChain, byte[]> _complete;
    private volatile bool _alive = true;

    internal Virtqueue(int index, int size, ulong desc, ulong avail, ulong used, Func<LinearMemory> memory, Action<Virtqueue, VirtqChain, byte[]> complete)
    {
        Index = index;
        Size = size;
        Desc = desc;
        Avail = avail;
        Used = used;
        _memory = memory;
        _complete = complete;
    }

    public int Index { get; }
    /// <summary>Entries (a power of two).</summary>
    public int Size { get; }
    public ulong Desc { get; }
    public ulong Avail { get; }
    public ulong Used { get; }
    /// <summary>The next slot of the available ring the device has not taken.</summary>
    public ushort LastAvail { get; private set; }

    /// <summary>
    /// False once the driver reset the device or took the queue down: its rings may be freed memory now, so nothing
    /// is taken from it any more and a late answer is dropped.
    /// </summary>
    public bool Alive => _alive;

    internal void Kill() => _alive = false;

    // A ring's index (16 bits at the ring's offset 2), which the other side may be reading or writing meanwhile
    private static ref ushort IndexOf(LinearMemory mem, ulong ring) => ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(mem.GetSpan(ring + 2, 2)));

    // The driver's index: another CPU of an SMP kernel may be adding chains
    private ushort AvailIndex(LinearMemory mem) => Volatile.Read(ref IndexOf(mem, Avail));

    /// <summary>Chains made available and not taken yet.</summary>
    public int Pending => _alive ? (ushort)(AvailIndex(_memory()) - LastAvail) : 0;

    /// <summary>The driver asked for no interrupts for used buffers (virtqueue_disable_cb): it looks itself.</summary>
    internal bool NoInterrupt => (_memory().ReadU16(Avail) & AvailNoInterrupt) != 0;

    /// <summary>Takes the next available chain, or null. Call on a kernel thread only.</summary>
    /// <exception cref="VirtioException">The chain is malformed.</exception>
    public VirtqChain? Pop()
    {
        if (!_alive) return null;
        var mem = _memory();
        if (AvailIndex(mem) == LastAvail) return null;
        ushort head = mem.ReadU16(Avail + 4 + 2 * (ulong)(LastAvail % Size));
        LastAvail++;
        if (head >= Size) throw new VirtioException($"queue {Index}: head {head} is out of range");
        var readable = new List<VirtqBuffer>(2);
        var writable = new List<VirtqBuffer>(1);
        int i = head;
        for (int n = 0; ; n++)
        {
            if (n >= Size) throw new VirtioException($"queue {Index}: the descriptors of chain {head} loop");
            ulong d = Desc + 16 * (ulong)i;
            ulong address = mem.ReadU64(d);
            uint length = mem.ReadU32(d + 8);
            int flags = mem.ReadU16(d + 12);
            int next = mem.ReadU16(d + 14);
            if ((flags & DescIndirect) != 0) throw new VirtioException($"queue {Index}: an indirect descriptor (not negotiated)");
            if (address > mem.Size || length > mem.Size - address) throw new VirtioException($"queue {Index}: the buffer 0x{address:x}+{length} is outside the memory");
            if ((flags & DescWrite) != 0)
            {
                writable.Add(new VirtqBuffer(address, length));
            }
            else
            {
                if (writable.Count > 0) throw new VirtioException($"queue {Index}: a readable descriptor after a writable one");
                readable.Add(new VirtqBuffer(address, length));
            }
            if ((flags & DescNext) == 0) break;
            if (next >= Size) throw new VirtioException($"queue {Index}: next {next} is out of range");
            i = next;
        }
        return new VirtqChain(head, [.. readable], [.. writable]);
    }

    /// <summary>A copy of the chain's readable bytes (at most <paramref name="max"/>). Call on a kernel thread only.</summary>
    public byte[] Read(VirtqChain chain, int max = int.MaxValue)
    {
        var data = new byte[(int)Math.Min(max, chain.ReadableLength)];
        var mem = _memory();
        int at = 0;
        foreach (var b in chain.Readable)
        {
            if (at >= data.Length) break;
            int n = (int)Math.Min(b.Length, (uint)(data.Length - at));
            mem.Read(b.Address, data.AsSpan(at, n));
            at += n;
        }
        return data;
    }

    /// <summary>
    /// Gives the chain back to the driver with <paramref name="response"/> in its writable buffers (what does not fit
    /// is cut). Callable from any thread: the transport writes the answer and the used ring on a kernel thread, at
    /// once when this is one (inside <see cref="IVirtioDevice.Notify"/>), else when the kernel takes the interrupt.
    /// </summary>
    public void Complete(VirtqChain chain, ReadOnlySpan<byte> response) => _complete(this, chain, response.ToArray());

    /// <summary>Writes the answer and the chain's entry of the used ring. On a kernel thread.</summary>
    internal void Return(VirtqChain chain, ReadOnlySpan<byte> response)
    {
        var mem = _memory();
        int written = 0;
        foreach (var b in chain.Writable)
        {
            if (written >= response.Length) break;
            int n = (int)Math.Min(b.Length, (uint)(response.Length - written));
            mem.Write(b.Address, response.Slice(written, n));
            written += n;
        }
        ref ushort used = ref IndexOf(mem, Used);
        ushort index = used;
        ulong entry = Used + 4 + 8 * (ulong)(index % Size);
        mem.WriteU32(entry, chain.Head);
        mem.WriteU32(entry + 4, (uint)written);
        // The entry before the index, which the driver reads first (on any CPU of an SMP kernel)
        Volatile.Write(ref used, (ushort)(index + 1));
    }
}

/// <summary>Counters of the transport.</summary>
internal readonly record struct VirtioStatistics(long Notifies, long Completions, long Interrupts);

/// <summary>
/// The host side of kwvirtio (drivers/virtio/kwvirtio.c; upstream js/core/virtio.ts): a virtio transport whose
/// registers are host imports, and split virtqueues that the host reads and writes in kernel memory. The kernel runs
/// in the direct map and the transport offers no VIRTIO_F_ACCESS_PLATFORM, so every address in a ring or a command is
/// an offset into the kernel's memory.
/// </summary>
/// <remarks>
/// Devices are numbered 0, 1, ... in the order they were added; <c>wasm_driver_virtio_init</c> answers each one's
/// virtio device ID and 0 past the last, so a kernel whose host has no device registers nothing. No import blocks.
/// Features: VIRTIO_F_VERSION_1 always, plus the model's; no indirect descriptors, no event index, no packed rings.
/// <para>
/// The kernel makes every import on CPU 0 (an SMP kernel sends the other CPUs' calls and notifications there), and
/// the rings and the commands are read and written only inside the imports: a model that answers from another thread
/// (<see cref="Virtqueue.Complete"/>) has its answer kept here, and <c>WASM_IRQ_VIRTIO</c> raised, until the kernel's
/// handler asks for the interrupt status (<c>wasm_driver_virtio_interrupt</c>), which writes the answers and their
/// used-ring entries first. A UP kernel, which has no barriers of its own, so never sees a ring change under it.
/// </para>
/// </remarks>
internal sealed class VirtioHost
{
    /// <summary>WASM_IRQ_VIRTIO, which every device shares.</summary>
    public const int Irq = 10;
    public const int MaxDevices = 8;

    private const ulong FeatureVersion1 = 1UL << 32;
    private const int StatusDriverOk = 4, StatusNeedsReset = 0x40;
    // Interrupt status bits (as virtio-mmio's)
    private const int InterruptVring = 1, InterruptConfig = 2;
    private const int ENOENT = 2, ENODEV = 19, EINVAL = 22;

    private sealed class Slot(IVirtioDevice model)
    {
        public readonly IVirtioDevice Model = model;
        public readonly Virtqueue?[] Queues = new Virtqueue?[model.QueueSizes.Count];
        public ulong Features;
        // The thread that is inside the model's Notify, or 0
        public volatile int Notifying;
        // Under the transport's lock: what other threads touch
        public int Status;
        public int Interrupts;
        public List<(Virtqueue Queue, VirtqChain Chain, byte[] Response)> Answers = [];
        // The interrupt was raised for answers that are still kept
        public bool Awaited;
    }

    private readonly List<Slot> _devices = [];
    private readonly Func<LinearMemory> _memory;
    private readonly Action<int> _raiseIrq;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private long _notifies, _completions, _interrupts;

    public VirtioHost(Func<LinearMemory> memory, Action<int> raiseIrq, Action<string> log)
    {
        _memory = memory;
        _raiseIrq = raiseIrq;
        _log = log;
    }

    /// <summary>The kernel asked for device 0: it has kwvirtio.</summary>
    public bool Probed { get; private set; }

    public VirtioStatistics Statistics => new(Interlocked.Read(ref _notifies), Interlocked.Read(ref _completions), Interlocked.Read(ref _interrupts));

    /// <summary>Adds a device, whose number is the order of addition. Only before the kernel starts.</summary>
    public int Add(IVirtioDevice model)
    {
        if (_devices.Count >= MaxDevices) throw new InvalidOperationException($"at most {MaxDevices} virtio devices");
        var slot = new Slot(model);
        _devices.Add(slot);
        model.Attach(() => ConfigChanged(slot));
        return _devices.Count - 1;
    }

    private Slot? Device(int dev) => (uint)dev < (uint)_devices.Count ? _devices[dev] : null;

    // The config space changed: bit 1 of the interrupt status, for a driver that is running
    private void ConfigChanged(Slot d)
    {
        lock (_lock)
        {
            if ((d.Status & StatusDriverOk) == 0) return;
            d.Interrupts |= InterruptConfig;
        }
        Interlocked.Increment(ref _interrupts);
        _raiseIrq(Irq);
    }

    // An answer for the driver, from any thread: kept until a kernel thread writes it
    private void Complete(Slot d, Virtqueue queue, VirtqChain chain, byte[] response)
    {
        // Inside the model's Notify the notify import writes it before it returns. From anywhere else the interrupt
        // is what makes the kernel come for it: once for all the answers it will find
        bool raise = d.Notifying != Environment.CurrentManagedThreadId;
        lock (_lock)
        {
            d.Answers.Add((queue, chain, response));
            if (raise)
            {
                raise = !d.Awaited;
                d.Awaited = true;
            }
        }
        if (!raise) return;
        Interlocked.Increment(ref _interrupts);
        _raiseIrq(Irq);
    }

    /// <summary>
    /// Writes the answers kept for the device and their used-ring entries. On a kernel thread. True when the driver
    /// is to look at its queues: one of them got an answer and its driver wants the interrupt, or the interrupt was
    /// raised for one of the answers already (so the handler must find it claimed).
    /// </summary>
    private bool WriteAnswers(Slot d)
    {
        List<(Virtqueue Queue, VirtqChain Chain, byte[] Response)> answers;
        bool interrupt;
        lock (_lock)
        {
            if (d.Answers.Count == 0) return false;
            answers = d.Answers;
            d.Answers = [];
            interrupt = d.Awaited;
            d.Awaited = false;
        }
        bool written = false;
        foreach (var (queue, chain, response) in answers)
        {
            if (!queue.Alive) continue;
            queue.Return(chain, response);
            Interlocked.Increment(ref _completions);
            written = true;
            interrupt |= !queue.NoInterrupt;
        }
        return written && interrupt;
    }

    private void DropQueues(Slot d)
    {
        for (int i = 0; i < d.Queues.Length; i++)
        {
            d.Queues[i]?.Kill();
            d.Queues[i] = null;
        }
        lock (_lock)
        {
            d.Answers.Clear();
            d.Awaited = false;
        }
    }

    /// <summary>wasm_driver_virtio_init(index): the device's virtio ID, or 0 past the last device.</summary>
    public int Init(int index)
    {
        Probed = true;
        return Device(index)?.Model.DeviceId ?? 0;
    }

    /// <summary>wasm_driver_virtio_features(dev).</summary>
    public long Features(int dev) => Device(dev) is { } d ? (long)(d.Model.Features | FeatureVersion1) : 0;

    /// <summary>wasm_driver_virtio_set_features(dev, features): the features the driver accepted; &lt; 0 refuses them.</summary>
    public int SetFeatures(int dev, long features)
    {
        if (Device(dev) is not { } d) return -ENODEV;
        ulong offered = d.Model.Features | FeatureVersion1;
        if (((ulong)features & ~offered) != 0) return -EINVAL;
        d.Features = (ulong)features;
        d.Model.SetFeatures((ulong)features);
        return 0;
    }

    /// <summary>wasm_driver_virtio_config(dev, offset, buf, len, write): copies config space to or from kernel memory.</summary>
    public void Config(int dev, int offset, long buffer, int length, int write)
    {
        if (Device(dev) is not { } d || offset < 0 || length <= 0) return;
        var span = _memory().GetSpan((ulong)buffer, length);
        if (write != 0)
        {
            d.Model.WriteConfig(offset, span);
            return;
        }
        span.Clear();
        d.Model.ReadConfig(offset, span);
    }

    /// <summary>wasm_driver_virtio_status(dev, status): the driver's status byte; 0 resets the device.</summary>
    public void Status(int dev, int status)
    {
        if (Device(dev) is not { } d) return;
        status &= 0xFF;
        if (status == 0)
        {
            lock (_lock)
            {
                d.Status = 0;
                d.Interrupts = 0;
            }
            d.Features = 0;
            DropQueues(d);
            try
            {
                d.Model.Reset();
            }
            catch (Exception ex)
            {
                _log($"[host] virtio: device {dev}: reset: {ex.Message}");
            }
            return;
        }
        lock (_lock) d.Status = status | (d.Status & StatusNeedsReset);
    }

    /// <summary>wasm_driver_virtio_queue_max(dev, queue): the queue's largest size; 0: the device has no such queue.</summary>
    public int QueueMax(int dev, int queue)
        => Device(dev) is { } d && (uint)queue < (uint)d.Queues.Length ? d.Model.QueueSizes[queue] : 0;

    /// <summary>wasm_driver_virtio_queue_set(dev, queue, num, desc, avail, used): the queue's rings, or with num 0 the queue is no longer in use.</summary>
    public int QueueSet(int dev, int queue, int num, long desc, long avail, long used)
    {
        if (Device(dev) is not { } d || (uint)queue >= (uint)d.Queues.Length) return -ENOENT;
        d.Queues[queue]?.Kill();
        d.Queues[queue] = null;
        if (num == 0) return 0;
        if (num < 0 || num > d.Model.QueueSizes[queue] || (num & (num - 1)) != 0) return -EINVAL;
        ulong size = _memory().Size, n = (ulong)num;
        if (!Fits((ulong)desc, 16 * n, size) || !Fits((ulong)avail, 6 + 2 * n, size) || !Fits((ulong)used, 6 + 8 * n, size)) return -EINVAL;
        d.Queues[queue] = new Virtqueue(queue, num, (ulong)desc, (ulong)avail, (ulong)used, _memory, (q, chain, response) => Complete(d, q, chain, response));
        return 0;

        static bool Fits(ulong address, ulong length, ulong size) => address <= size && length <= size - address;
    }

    /// <summary>wasm_driver_virtio_notify(dev, queue): the queue has new available chains. In atomic context.</summary>
    public void Notify(int dev, int queue)
    {
        Interlocked.Increment(ref _notifies);
        if (Device(dev) is not { } d || (uint)queue >= (uint)d.Queues.Length || d.Queues[queue] is not { } q) return;
        d.Notifying = Environment.CurrentManagedThreadId;
        try
        {
            d.Model.Notify(q);
        }
        catch (Exception ex) when (ex is VirtioException or WasmTrapException)
        {
            // A malformed chain: the device stops until the driver resets it
            _log($"[host] virtio: device {dev} ({d.Model.DeviceId}): {ex.Message}; the device stops");
            lock (_lock) d.Status |= StatusNeedsReset;
            DropQueues(d);
            return;
        }
        finally
        {
            d.Notifying = 0;
        }
        // What the model answered meanwhile goes back now
        if (!WriteAnswers(d)) return;
        lock (_lock) d.Interrupts |= InterruptVring;
        Interlocked.Increment(ref _interrupts);
        _raiseIrq(Irq);
    }

    /// <summary>wasm_driver_virtio_interrupt(dev): the device's interrupt status (bit 0 used buffers, bit 1 config change), cleared by the call.</summary>
    public int Interrupt(int dev)
    {
        if (Device(dev) is not { } d) return 0;
        // Answers from other threads go back first: the handler then finds them in the rings
        bool answered = WriteAnswers(d);
        lock (_lock)
        {
            int status = d.Interrupts | (answered ? InterruptVring : 0);
            d.Interrupts = 0;
            return status;
        }
    }
}

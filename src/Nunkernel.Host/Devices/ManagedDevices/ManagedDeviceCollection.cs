using System.Collections;

namespace Nunkernel.Devices;

/// <summary>
/// The nodes a machine serves (<see cref="ManagedDevicesOptions"/>): those given at boot and those added since. It works
/// before the kernel starts (the nodes are made when the guest's driver starts) and after the machine has ended
/// (<see cref="AddAsync(ManagedDeviceDefinition, CancellationToken)"/> then throws <see cref="ObjectDisposedException"/>).
/// </summary>
public sealed class ManagedDeviceCollection : IReadOnlyCollection<ManagedDeviceNode>
{
    internal ManagedDeviceCollection(ManagedDevicesOptions options, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Options = options;
        Transport = new ManagedDeviceTransport(options, log);
        foreach (var definition in options.Devices) Transport.Add(definition);
    }

    internal ManagedDeviceTransport Transport { get; }

    public ManagedDevicesOptions Options { get; }

    /// <summary>
    /// Completes when the guest's driver has started and made the nodes given at boot (before the guest's init runs;
    /// one it could not make is logged, and has failed); faults with <see cref="ManagedDeviceUnavailableException"/> when the guest's user space started without
    /// it (a kernel without rlcdev; the machine checks this only with vsock) or the machine ended first.
    /// </summary>
    public Task Ready => Transport.Ready;

    /// <summary>The nodes that are not removed (those that are being made or removed included).</summary>
    public int Count => Transport.Nodes.Count;

    public IEnumerator<ManagedDeviceNode> GetEnumerator() => Transport.Nodes.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The node named <paramref name="name"/>, or null.</summary>
    public ManagedDeviceNode? Find(string name) => Transport.Nodes.FirstOrDefault(n => n.Name == name);

    /// <summary>
    /// Adds a node; completes when /dev/NAME exists in the guest (before the guest's driver has started, it waits for
    /// it). Cancelling it takes the node away again.
    /// </summary>
    /// <exception cref="ArgumentException">The definition is not valid (its name, mode or size).</exception>
    /// <exception cref="InvalidOperationException">A node of that name exists already, or there are <see cref="ManagedDevicesOptions.MaxNodes"/> nodes.</exception>
    /// <exception cref="ManagedDeviceUnavailableException">The guest's kernel has no rlcdev driver.</exception>
    /// <exception cref="DeviceException">
    /// The guest refused the node: EEXIST, its /dev has the name already (another device's node, or a directory);
    /// ENOTDIR, a directory of the name is a file there; ENOMEM, ...
    /// </exception>
    /// <exception cref="ObjectDisposedException">The machine has ended.</exception>
    public async ValueTask<ManagedDeviceNode> AddAsync(ManagedDeviceDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var node = Transport.Add(definition);
        int result;
        try
        {
            await Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            result = await node.Added.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _ = node.RemoveAsync(CancellationToken.None).AsTask();
            throw;
        }
        return result switch
        {
            ManagedDeviceNode.AddedOk => node,
            ManagedDeviceNode.AddedStopped => throw new ObjectDisposedException(nameof(ManagedDeviceCollection), $"the machine ended before the guest made {node.Path}"),
            ManagedDeviceNode.AddedRemoved => throw new InvalidOperationException($"{node.Path} was removed before the guest made it"),
            _ => throw new DeviceException((LinuxErrno)result, $"the guest could not make {node.Path}: {(LinuxErrno)result}"),
        };
    }

    /// <summary>Adds a node with the default attributes (mode 0666, owned by root): see <see cref="AddAsync(ManagedDeviceDefinition, CancellationToken)"/>.</summary>
    public ValueTask<ManagedDeviceNode> AddAsync(string name, ManagedDevice device, CancellationToken cancellationToken = default)
        => AddAsync(new ManagedDeviceDefinition(name, device), cancellationToken);

    /// <summary>The guest's user space is up (its kwtty server answered): without the driver by now, there is none.</summary>
    internal void UserSpaceStarted() => Transport.Unavailable("the guest's kernel has no rlcdev driver (its user space started without one)");

    /// <summary>The machine ended: every node goes, and nothing more is sent.</summary>
    internal void Stop(string reason) => Transport.Stop(reason);
}

/// <summary>
/// A node of the guest's /dev served by a <see cref="ManagedDevice"/>. Disposing it removes it, as
/// <see cref="RemoveAsync"/> does.
/// </summary>
public sealed class ManagedDeviceNode : IAsyncDisposable
{
    internal const int AddedOk = 0, AddedStopped = -1, AddedRemoved = -2;

    private readonly ManagedDeviceTransport _transport;

    internal ManagedDeviceNode(ManagedDeviceTransport transport, uint id, ManagedDeviceDefinition definition)
    {
        _transport = transport;
        Id = id;
        Definition = definition;
        CurrentSize = definition.Size;
    }

    /// <summary>The node's path under /dev.</summary>
    public string Name => Definition.Name;

    /// <summary>/dev/NAME.</summary>
    public string Path => "/dev/" + Name;

    public ManagedDeviceDefinition Definition { get; }

    /// <summary>The node's major number in the guest; 0 until the guest has made it.</summary>
    public int Major { get; internal set; }

    /// <summary>The node's minor number in the guest.</summary>
    public int Minor { get; internal set; }

    /// <summary>The guest has made the node and it has not been removed since.</summary>
    public bool IsCreated => _transport.StateOf(this) is ManagedDeviceTransport.NodeState.Live;

    /// <summary>The node has been removed (or the machine has ended).</summary>
    public bool IsRemoved => _transport.StateOf(this) is ManagedDeviceTransport.NodeState.Removed;

    /// <summary>The node's open files now.</summary>
    public int OpenFiles => _transport.OpenFilesOf(this);

    /// <summary>What SEEK_END is relative to, for a seekable node.</summary>
    public long Size => _transport.SizeOf(this);

    /// <summary>A seekable node's new size (what SEEK_END is relative to).</summary>
    /// <exception cref="InvalidOperationException">The node is not seekable.</exception>
    public void SetSize(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (!Definition.Seekable) throw new InvalidOperationException($"{Path} is not seekable");
        _transport.SetSize(this, size);
    }

    /// <summary>
    /// Removes the node from the guest (completes when /dev/NAME is gone) and disposes its open files: the guest's
    /// descriptors of them stay, and fail with ENODEV until closed.
    /// </summary>
    public ValueTask RemoveAsync(CancellationToken cancellationToken = default) => _transport.RemoveAsync(this, cancellationToken);

    /// <summary><see cref="RemoveAsync"/>.</summary>
    public ValueTask DisposeAsync() => RemoveAsync();

    public override string ToString() => Path;

    // ---- The transport's state of the node, under its lock ----

    internal uint Id { get; }
    internal ManagedDeviceTransport.NodeState State;
    internal long CurrentSize;
    internal readonly List<ManagedDeviceTransport.OpenFile> Files = [];
    /// <summary>AddedOk, an errno of the guest's, AddedStopped or AddedRemoved.</summary>
    internal readonly TaskCompletionSource<int> Added = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

namespace Nunkernel.Devices;

/// <summary>
/// The rlcdev device: character devices of the guest served by <see cref="ManagedDevice"/>s (docs/managed-devices.md).
/// The guest's kernel needs the rlcdev driver.
/// </summary>
public sealed record ManagedDevicesOptions
{
    /// <summary>The largest <see cref="MaxNodes"/>.</summary>
    public const int NodeLimit = 256;

    /// <summary>The largest <see cref="MaxTransferSize"/>.</summary>
    public const int TransferSizeLimit = 1024 * 1024;

    /// <summary>The nodes there at boot, before the guest's init runs.</summary>
    public IReadOnlyList<ManagedDeviceDefinition> Devices { get; init; } = [];

    /// <summary>Nodes at once (the minors the guest reserves), 1–256.</summary>
    public int MaxNodes { get; init; } = 64;

    /// <summary>
    /// The largest payload of one read or write request (4 KiB – 1 MiB): a larger read(2) or write(2) is short. The
    /// guest may take less when it cannot allocate that much at once.
    /// </summary>
    public int MaxTransferSize { get; init; } = 64 * 1024;

    internal void Validate()
    {
        if (MaxNodes is < 1 or > NodeLimit) throw new ArgumentOutOfRangeException(nameof(MaxNodes), MaxNodes, $"1 to {NodeLimit} nodes");
        if (MaxTransferSize is < 4096 or > TransferSizeLimit) throw new ArgumentOutOfRangeException(nameof(MaxTransferSize), MaxTransferSize, $"4096 to {TransferSizeLimit} bytes");
        if (Devices.Count > MaxNodes) throw new ArgumentException($"{Devices.Count} devices, and at most {MaxNodes} nodes (MaxNodes)", nameof(Devices));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in Devices)
        {
            ArgumentNullException.ThrowIfNull(definition, nameof(Devices));
            definition.Validate();
            if (!names.Add(definition.Name)) throw new ArgumentException($"two devices are named {definition.Name}", nameof(Devices));
        }
    }
}

/// <summary>A node: its name under /dev, the object that serves it, and its attributes.</summary>
/// <param name="Name">
/// The node's path under /dev: one or more segments of letters, digits, '.', '_' and '-' joined by '/' (devtmpfs
/// makes the directories), at most 63 bytes, with no "." or ".." segment.
/// </param>
/// <param name="Device">The object that opens the node's files.</param>
public sealed record ManagedDeviceDefinition(string Name, ManagedDevice Device)
{
    /// <summary>The longest name.</summary>
    public const int MaxNameLength = 63;

    /// <summary>The node's permission bits (0666 by default); the special bits are allowed.</summary>
    public UnixFileMode Mode { get; init; } = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    /// <summary>The node's owner, in the guest's initial user namespace.</summary>
    public uint UserId { get; init; }

    /// <summary>The node's group, in the guest's initial user namespace.</summary>
    public uint GroupId { get; init; }

    /// <summary>lseek(2) works, and reads and writes get the file position; otherwise the node is a stream (ESPIPE).</summary>
    public bool Seekable { get; init; }

    /// <summary>What SEEK_END is relative to, for a seekable node (<see cref="ManagedDeviceNode.SetSize"/> changes it).</summary>
    public long Size { get; init; }

    /// <summary>Where the handlers of the node's files run.</summary>
    public ManagedDeviceDispatch Dispatch { get; init; } = ManagedDeviceDispatch.ThreadPool;

    /// <summary>Whether <paramref name="name"/> is a name a node may have.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength) return false;
        foreach (var segment in name.Split('/'))
        {
            if (segment is "" or "." or "..") return false;
            foreach (char c in segment)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        }
        return true;
    }

    internal void Validate()
    {
        if (!IsValidName(Name)) throw new ArgumentException($"bad device name \"{Name}\" (segments of [A-Za-z0-9._-] joined by '/', at most {MaxNameLength} bytes)", nameof(Name));
        ArgumentNullException.ThrowIfNull(Device);
        if (((int)Mode & ~0xFFF) != 0) throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "permission bits only");
        ArgumentOutOfRangeException.ThrowIfNegative(Size);
        if (!Enum.IsDefined(Dispatch)) throw new ArgumentOutOfRangeException(nameof(Dispatch));
    }
}

/// <summary>Where the handlers of a node's files run.</summary>
public enum ManagedDeviceDispatch
{
    /// <summary>On the thread pool (the default).</summary>
    ThreadPool,

    /// <summary>
    /// They start on the kernel's thread, inside the guest's request, and an answer they give synchronously is in
    /// the guest at once: only for handlers that never block (state, buffered data), since one that blocks stops the
    /// guest's CPU 0. What does not complete synchronously goes on as usual.
    /// </summary>
    Inline,
}

namespace Nunkernel.Networking;

/// <summary>
/// The host end of the guest's kwnet Ethernet device: it exchanges raw Ethernet frames with the guest.
/// <see cref="NetStack"/> is the built-in implementation (a user-mode NAT); another implementation could bridge the
/// frames elsewhere.
/// </summary>
public interface INetworkDevice : IDisposable
{
    /// <summary>The guest's MAC address (6 bytes).</summary>
    ReadOnlySpan<byte> MacAddress { get; }

    /// <summary>
    /// The guest's driver started. <paramref name="deliver"/> queues a frame for the guest (callable from any thread).
    /// </summary>
    void Attach(Action<byte[]> deliver);

    /// <summary>A frame from the guest. Called on a kernel thread: it must not block.</summary>
    void Send(ReadOnlySpan<byte> frame);
}

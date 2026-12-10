using System.Net.Sockets;
using System.Threading.Channels;
using Nunkernel.Networking;

namespace Nunkernel.Containers;

/// <summary>
/// The far end of a UDP flow between containers: datagrams into another container's guest (its machine's
/// <see cref="NetStack.OpenInboundUdp"/>, in this process or through its sandbox helper).
/// </summary>
internal interface IPeerDatagrams
{
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);
    /// <summary>Drop the flow; no events follow.</summary>
    void Close();
}

/// <summary>A flow into a guest of this process.</summary>
internal sealed class LocalPeerDatagrams(INetworkDatagramSocket flow) : IPeerDatagrams
{
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        flow.Send(data.Span);
        return ValueTask.CompletedTask;
    }

    public void Close() => flow.Close();
}

/// <summary>
/// Datagram events queued for another thread. A <see cref="NetStack"/> reports a flow's events under its lock, so a
/// relay between two stacks must not call into the other stack from there: that could deadlock with the other
/// stack's relay doing the same. Datagrams beyond the queue's capacity are dropped, as a full socket buffer drops them.
/// </summary>
internal sealed class DatagramQueue : INetworkDatagramEvents
{
    private const int Capacity = 256;

    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    public ChannelReader<byte[]> Reader => _channel.Reader;

    /// <summary>The error the flow closed with, once <see cref="Reader"/> completes.</summary>
    public Exception? Error { get; private set; }

    public void OnMessage(ReadOnlySpan<byte> data) => _channel.Writer.TryWrite(data.ToArray());

    public void OnClose(Exception? error)
    {
        Error = error;
        _channel.Writer.TryComplete();
    }
}

/// <summary>
/// One UDP flow of a guest to another container (on a network they share): its datagrams go to the other guest, from
/// this container's address on the network and the guest's own port, and the other guest's answers come back. Both
/// directions are queued (see <see cref="DatagramQueue"/>). A flow that cannot be opened (the container stopped)
/// reaches the guest as ICMP port unreachable.
/// </summary>
internal sealed class PeerDatagramFlow(INetworkDatagramEvents events, Action<PeerDatagramFlow>? forget = null) : INetworkDatagramSocket
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    private readonly Lock _lock = new();
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly DatagramQueue _incoming = new();
    private readonly CancellationTokenSource _cts = new();
    private IPeerDatagrams? _far;
    private bool _closed;

    /// <summary>Opens the far end (given the events it reports to) and relays until either side closes.</summary>
    public void Start(Func<INetworkDatagramEvents, CancellationToken, Task<IPeerDatagrams?>> open) => _ = RunAsync(open);

    private async Task RunAsync(Func<INetworkDatagramEvents, CancellationToken, Task<IPeerDatagrams?>> open)
    {
        IPeerDatagrams? far = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(OpenTimeout);
            far = await open(_incoming, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            // Not running any more, its helper gone, the flow taken: as if nothing listened
        }
        if (far is null)
        {
            Finish(new SocketException((int)SocketError.ConnectionRefused));
            return;
        }
        lock (_lock)
        {
            if (!_closed) _far = far;
        }
        if (_far is null)
        {
            far.Close();
            return;
        }
        try
        {
            await Task.WhenAll(SendLoopAsync(far), ReceiveLoopAsync()).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
        Finish(null);
    }

    private async Task SendLoopAsync(IPeerDatagrams far)
    {
        try
        {
            await foreach (byte[] data in _outgoing.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                await far.SendAsync(data, _cts.Token).ConfigureAwait(false);
        }
        finally
        {
            // The far end is gone (or this flow closed): so is the flow
            _cts.Cancel();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            await foreach (byte[] data in _incoming.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                events.OnMessage(data);
            Finish(_incoming.Error);
        }
        finally
        {
            _cts.Cancel();
        }
    }

    /// <summary>The far end closed, or never opened: the guest's flow closes (once, unless it closed first).</summary>
    private void Finish(Exception? error)
    {
        IPeerDatagrams? far;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            far = _far;
        }
        Stop(far);
        events.OnClose(error);
    }

    private void Stop(IPeerDatagrams? far)
    {
        forget?.Invoke(this);
        _cts.Cancel();
        _outgoing.Writer.TryComplete();
        // Not under the caller's lock (the stack's): closing a flow of this process takes the other stack's
        if (far is not null) _ = Task.Run(far.Close);
    }

    public void Send(ReadOnlySpan<byte> data)
    {
        if (Volatile.Read(ref _closed)) return;
        _outgoing.Writer.TryWrite(data.ToArray());
    }

    public void Close()
    {
        IPeerDatagrams? far;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            far = _far;
        }
        Stop(far);
    }
}

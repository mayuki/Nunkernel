using System.Buffers.Binary;
using System.Threading.Channels;

namespace Nunkernel.Wayland.Link;

/// <summary>Sends link messages to the relay.</summary>
public interface ILinkSender
{
    /// <summary>Queues one message (whole frames). Never blocks.</summary>
    void Send(byte[] message);
}

/// <summary>
/// A link over a byte stream (vsock, a socket): each message travels as a record, a u32 length (1 to 256 MiB) and
/// the message. Reads run on a task of their own; writes are queued and written in order by another.
/// </summary>
public sealed class StreamLinkTransport : ILinkSender, IAsyncDisposable
{
    /// <summary>The largest record either end may send.</summary>
    public const int MaxMessage = 256 << 20;

    private readonly Stream _stream;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writer;
    private readonly CancellationTokenSource _cts = new();

    public StreamLinkTransport(Stream stream)
    {
        _stream = stream;
        _writer = Task.Run(WriteLoopAsync);
    }

    public long MessagesIn, MessagesOut, BytesIn, BytesOut;

    public void Send(byte[] message)
    {
        if (message.Length == 0) return;
        if (message.Length > MaxMessage) throw new ArgumentException("message larger than a record may be", nameof(message));
        _outgoing.Writer.TryWrite(message);
    }

    /// <summary>
    /// Reads records until the stream ends, handing each message to <paramref name="onMessage"/> (on this task).
    /// Returns when the relay closes the link; throws on a malformed record.
    /// </summary>
    public async Task RunAsync(Action<byte[]> onMessage, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var header = new byte[4];
        while (true)
        {
            if (!await ReadExactAsync(header, linked.Token).ConfigureAwait(false)) return;
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length == 0 || length > MaxMessage) throw new InvalidDataException($"link record of {length} bytes");
            var message = new byte[length];
            if (!await ReadExactAsync(message, linked.Token).ConfigureAwait(false))
                throw new EndOfStreamException("the link ended inside a record");
            Interlocked.Increment(ref MessagesIn);
            Interlocked.Add(ref BytesIn, length + 4);
            onMessage(message);
        }
    }

    private async Task<bool> ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException("the link ended inside a record");
            }
            read += n;
        }
        return true;
    }

    private async Task WriteLoopAsync()
    {
        var header = new byte[4];
        try
        {
            while (await _outgoing.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_outgoing.Reader.TryRead(out var message))
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)message.Length);
                    await _stream.WriteAsync(header, _cts.Token).ConfigureAwait(false);
                    await _stream.WriteAsync(message, _cts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref MessagesOut);
                    Interlocked.Add(ref BytesOut, message.Length + 4);
                }
                await _stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _outgoing.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _writer.ConfigureAwait(false); } catch { }
        await _stream.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}

using System.IO.Pipelines;
using Nunkernel.Wayland.Link;
using Nunkernel.Wayland.Wire;

namespace Nunkernel.Wayland.Test;

public class WireTests
{
    [Fact]
    public void MessagesRoundTrip()
    {
        var w = new WireWriter(8);
        w.Begin(7, 3).UInt(42).Int(-5).Fixed(1.5).String("héllo").String(null).Array([1u, 2u, 3u]).End();
        var bytes = w.Written;
        var h = WireHeader.Read(bytes);
        Assert.Equal(7u, h.ObjectId);
        Assert.Equal(3, h.Opcode);
        Assert.Equal(bytes.Length, h.Size);
        Assert.Equal(0, h.Size % 4);
        var r = new WireReader(bytes[WireHeader.Length..]);
        Assert.Equal(42u, r.ReadUInt());
        Assert.Equal(-5, r.ReadInt());
        Assert.Equal(1.5, r.ReadFixed());
        Assert.Equal("héllo", r.ReadString());
        Assert.Null(r.ReadString());
        Assert.Equal(12, r.ReadArray().Length);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void ATruncatedStringIsAnError()
    {
        var w = new WireWriter();
        w.Begin(1, 0).UInt(100).End(); // a string of 100 bytes that is not there
        Assert.Throws<WireException>(() =>
        {
            var r = new WireReader(w.Written[WireHeader.Length..]);
            r.ReadString();
        });
    }
}

public class LinkTests
{
    private sealed class Collector : ILinkFrameHandler
    {
        public List<string> Frames { get; } = [];
        public void OnWire(uint conn, ReadOnlySpan<byte> bytes) => Frames.Add($"wire {conn} {bytes.Length}");
        public void OnConnOpen(uint conn) => Frames.Add($"open {conn}");
        public void OnConnClose(uint conn) => Frames.Add($"close {conn}");
        public void OnConnScale(uint conn, uint scale) => Frames.Add($"scale {conn} {scale}");
        public void OnFdMsg(uint conn, uint kind, ReadOnlySpan<byte> wire, ReadOnlySpan<byte> aux) => Frames.Add($"fd {conn} {kind} {wire.Length} {aux.Length}");
        public void OnHandleOpen(uint conn, uint handle, uint kind, ReadOnlySpan<byte> bytes) => Frames.Add($"handle {conn} {handle} {kind}");
        public void OnHandleClose(uint conn, uint handle) => Frames.Add($"unhandle {conn} {handle}");
        public void OnCommit(in CommitFrame commit) => Frames.Add($"commit {commit.Conn} {commit.Serial} {commit.RectCount}");
        public void OnBuffer(uint conn, uint surface, int width, int height, ReadOnlySpan<byte> rects, ReadOnlySpan<byte> rgba) => Frames.Add($"buffer {width}x{height} {rgba.Length}");
        public void OnFeature(uint feature, ReadOnlySpan<byte> bytes) => Frames.Add($"feature {feature}");
        public void OnUnknownFrame(byte type) => Frames.Add($"unknown {type}");
    }

    [Fact]
    public void ConsecutiveWireFramesOfOneAppShareAFrame()
    {
        var b = new LinkMessageBuilder();
        b.Wire(1, new byte[8]);
        b.Wire(1, new byte[12]);
        b.Wire(2, new byte[8]);
        b.FdMsg(2, FdKind.Memfd, new byte[8], new byte[5]);
        b.Wire(2, new byte[4]);
        var message = b.Take()!;
        Assert.True(b.IsEmpty);
        var c = new Collector();
        LinkFrameParser.Parse(message, c);
        Assert.Equal(["wire 1 20", "wire 2 8", "fd 2 2 8 5", "wire 2 4"], c.Frames);
    }

    [Fact]
    public void AGpuCommitNamesAResourceAndItsBuffer()
    {
        // resource 5, 640x480 XRGB8888, y_invert, offset 0, stride 2560, the implicit modifier, and a field of a later version
        var reference = new byte[40];
        uint[] fields = [5, 640, 480, GpuBuffer.Xrgb8888, 1, 0, 2560, 0xffffffff, 0x00ffffff];
        for (int i = 0; i < fields.Length; i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(reference.AsSpan(i * 4), fields[i]);
        var rect = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rect.AsSpan(8), 640);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rect.AsSpan(12), 480);

        Assert.True(new CommitFrame { Kind = 2, Ref = reference, Rects = rect }.TryGetGpu(out var buffer));
        Assert.Equal(new GpuBuffer(5, 640, 480, GpuBuffer.Xrgb8888, 1, GpuBuffer.ImplicitModifier), buffer);
        Assert.True(buffer.YInvert);
        Assert.True(buffer.Opaque);

        // Another kind, a short ref, no damage, damage outside the buffer, no resource
        Assert.False(new CommitFrame { Kind = 1, Ref = reference, Rects = rect }.TryGetGpu(out _));
        Assert.False(new CommitFrame { Kind = 2, Ref = reference.AsSpan(0, 32), Rects = rect }.TryGetGpu(out _));
        Assert.False(new CommitFrame { Kind = 2, Ref = reference, Rects = default }.TryGetGpu(out _));
        rect[0] = 1;
        Assert.False(new CommitFrame { Kind = 2, Ref = reference, Rects = rect }.TryGetGpu(out _));
        rect[0] = 0;
        reference[0] = 0;
        Assert.False(new CommitFrame { Kind = 2, Ref = reference, Rects = rect }.TryGetGpu(out _));
    }

    [Fact]
    public void ADmabufCreatedFrameComesBetweenAnAppsWireFrames()
    {
        var b = new LinkMessageBuilder();
        b.Wire(1, new byte[8]);
        b.DmabufCreated(1, 20, 0xff000000);
        b.Wire(1, new byte[12]);
        byte[] message = b.Take()!;
        // WIRE (9 + 8 bytes), then type 0x0d, conn, params, buffer, then a WIRE frame of its own
        Assert.Equal(17 + 13 + 21, message.Length);
        Assert.Equal(new byte[] { 0x0d, 1, 0, 0, 0, 20, 0, 0, 0, 0, 0, 0, 0xff }, message[17..30]);
        Assert.Equal(FrameType.Wire, message[30]);
    }

    [Fact]
    public void Lz4BlocksDecode()
    {
        // "abcabcabcabc" + "xyz": literals "abc", a match of 9 at offset 3, then the last literals
        byte[] block = [0x35, (byte)'a', (byte)'b', (byte)'c', 3, 0, 0x30, (byte)'x', (byte)'y', (byte)'z'];
        var output = new byte[15];
        Lz4.DecodeBlock(block, output);
        Assert.Equal("abcabcabcabcxyz", System.Text.Encoding.ASCII.GetString(output));
    }

    [Fact]
    public async Task RecordsTravelOverAStream()
    {
        var toRelay = new Pipe();
        var fromRelay = new Pipe();
        var stream = new DuplexStream(fromRelay.Reader.AsStream(), toRelay.Writer.AsStream());
        await using var link = new StreamLinkTransport(stream);
        var received = new List<byte[]>();
        var run = link.RunAsync(received.Add, TestContext.Current.CancellationToken);

        // The relay sends two records in one write, the second split
        var relayOut = fromRelay.Writer.AsStream();
        await relayOut.WriteAsync(new byte[] { 3, 0, 0, 0, 1, 2, 3, 2, 0 }, TestContext.Current.CancellationToken);
        await relayOut.FlushAsync(TestContext.Current.CancellationToken);
        await relayOut.WriteAsync(new byte[] { 0, 0, 9, 9 }, TestContext.Current.CancellationToken);
        await relayOut.FlushAsync(TestContext.Current.CancellationToken);
        await fromRelay.Writer.CompleteAsync();
        await run;
        Assert.Equal(2, received.Count);
        Assert.Equal([1, 2, 3], received[0]);
        Assert.Equal([9, 9], received[1]);

        // What the compositor sends arrives as records
        link.Send([7, 7, 7]);
        var buffer = new byte[7];
        await toRelay.Reader.AsStream().ReadExactlyAsync(buffer, TestContext.Current.CancellationToken);
        Assert.Equal([3, 0, 0, 0, 7, 7, 7], buffer);
    }

    private sealed class DuplexStream(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => output.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

using System.Buffers.Binary;
using System.Text;

namespace Nunkernel.Wayland.Wire;

/// <summary>Writes Wayland messages back to back into a growing buffer.</summary>
public sealed class WireWriter
{
    private byte[] _buffer;
    private int _length;
    private int _start = -1;

    public WireWriter(int capacity = 256) => _buffer = new byte[capacity];

    /// <summary>The messages written so far.</summary>
    public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

    public int Length => _length;

    public void Clear()
    {
        _length = 0;
        _start = -1;
    }

    /// <summary>Starts a message to <paramref name="objectId"/>.</summary>
    public WireWriter Begin(uint objectId, int opcode)
    {
        if (_start >= 0) throw new InvalidOperationException("a message is already being written");
        _start = _length;
        Reserve(WireHeader.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), objectId);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length + 4), (uint)opcode);
        _length += WireHeader.Length;
        return this;
    }

    /// <summary>Ends the message: patches its size into the header and returns the message's bytes.</summary>
    public ReadOnlySpan<byte> End()
    {
        if (_start < 0) throw new InvalidOperationException("no message is being written");
        int size = _length - _start;
        if (size > ushort.MaxValue) throw new WireException($"message of {size} bytes is too large");
        uint opcode = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_start + 4)) & 0xFFFF;
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_start + 4), ((uint)size << 16) | opcode);
        var message = _buffer.AsSpan(_start, size);
        _start = -1;
        return message;
    }

    /// <summary>Drops the message being written.</summary>
    public void Abort()
    {
        if (_start < 0) return;
        _length = _start;
        _start = -1;
    }

    public WireWriter UInt(uint value)
    {
        Reserve(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
        return this;
    }

    public WireWriter Int(int value) => UInt((uint)value);

    /// <summary>A wl_fixed (24.8 fixed point).</summary>
    public WireWriter Fixed(double value) => Int((int)Math.Round(value * 256.0));

    public WireWriter Object(uint id) => UInt(id);

    public WireWriter String(string? value)
    {
        if (value is null) return UInt(0);
        int n = Encoding.UTF8.GetByteCount(value);
        UInt((uint)n + 1);
        int padded = WireReader.Align(n + 1);
        Reserve(padded);
        _buffer.AsSpan(_length, padded).Clear();
        Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length));
        _length += padded;
        return this;
    }

    public WireWriter Array(ReadOnlySpan<byte> value)
    {
        UInt((uint)value.Length);
        int padded = WireReader.Align(value.Length);
        Reserve(padded);
        _buffer.AsSpan(_length, padded).Clear();
        value.CopyTo(_buffer.AsSpan(_length));
        _length += padded;
        return this;
    }

    /// <summary>An array of 32-bit values (e.g. xdg_toplevel states, the keys of wl_keyboard.enter).</summary>
    public WireWriter Array(ReadOnlySpan<uint> values)
    {
        UInt((uint)values.Length * 4);
        Reserve(values.Length * 4);
        foreach (var v in values)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_length), v);
            _length += 4;
        }
        return this;
    }

    private void Reserve(int n)
    {
        if (_length + n <= _buffer.Length) return;
        System.Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + n));
    }
}

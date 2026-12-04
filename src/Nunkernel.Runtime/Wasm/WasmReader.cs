using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Nunkernel.Runtime.Wasm;

/// <summary>Reads the Wasm binary format (LEB128 and friends).</summary>
public ref struct WasmReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public WasmReader(ReadOnlySpan<byte> data, int position = 0)
    {
        _data = data;
        _pos = position;
    }

    public int Position
    {
        readonly get => _pos;
        set => _pos = value;
    }

    public readonly int Length => _data.Length;
    public readonly bool EndOfData => _pos >= _data.Length;
    public readonly ReadOnlySpan<byte> Data => _data;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte ReadByte()
    {
        if ((uint)_pos >= (uint)_data.Length) ThrowEof();
        return _data[_pos++];
    }

    public readonly byte PeekByte()
    {
        if ((uint)_pos >= (uint)_data.Length) ThrowEof();
        return _data[_pos];
    }

    public uint ReadU32()
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 35) throw new WasmFormatException("LEB128 u32 too long", _pos);
        }
        return result;
    }

    public ulong ReadU64()
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 70) throw new WasmFormatException("LEB128 u64 too long", _pos);
        }
        return result;
    }

    public int ReadS32()
    {
        int result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = ReadByte();
            result |= (b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 35);
        if ((b & 0x80) != 0) throw new WasmFormatException("LEB128 s32 too long", _pos);
        if (shift < 32 && (b & 0x40) != 0) result |= -1 << shift;
        return result;
    }

    public long ReadS64()
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = ReadByte();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 70);
        if ((b & 0x80) != 0) throw new WasmFormatException("LEB128 s64 too long", _pos);
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    /// <summary>A block type (s33). Negative values are value types or empty.</summary>
    public long ReadS33()
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = ReadByte();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 42);
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    public uint ReadFixedU32()
    {
        if (_pos + 4 > _data.Length) ThrowEof();
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_pos, 4));
        _pos += 4;
        return v;
    }

    public ulong ReadFixedU64()
    {
        if (_pos + 8 > _data.Length) ThrowEof();
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_pos, 8));
        _pos += 8;
        return v;
    }

    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        if (count < 0 || _pos + count > _data.Length) ThrowEof();
        var s = _data.Slice(_pos, count);
        _pos += count;
        return s;
    }

    public string ReadName()
    {
        int len = checked((int)ReadU32());
        return Encoding.UTF8.GetString(ReadBytes(len));
    }

    public ValType ReadValType()
    {
        byte b = ReadByte();
        return b switch
        {
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F => (ValType)b,
            _ => throw new WasmFormatException($"invalid value type 0x{b:x2}", _pos - 1),
        };
    }

    public void Skip(int count)
    {
        if (count < 0 || _pos + count > _data.Length) ThrowEof();
        _pos += count;
    }

    private readonly void ThrowEof() => throw new WasmFormatException("unexpected end of data", _pos);
}

public sealed class WasmFormatException(string message, int offset)
    : Exception($"{message} (offset 0x{offset:x})")
{
    public int Offset { get; } = offset;
}

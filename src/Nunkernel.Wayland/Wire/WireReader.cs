using System.Buffers.Binary;
using System.Text;

namespace Nunkernel.Wayland.Wire;

/// <summary>A malformed Wayland message (or one that breaks a rule of its protocol).</summary>
public sealed class WireException(string message) : Exception(message);

/// <summary>The header of a Wayland message: the object, the opcode and the size including the header.</summary>
public readonly record struct WireHeader(uint ObjectId, ushort Opcode, ushort Size)
{
    public const int Length = 8;

    /// <summary>Reads a header; throws when the size is not a multiple of 4 of at least 8 bytes.</summary>
    public static WireHeader Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Length) throw new WireException("truncated message header");
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        uint sizeOpcode = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        var header = new WireHeader(id, (ushort)(sizeOpcode & 0xFFFF), (ushort)(sizeOpcode >> 16));
        if (header.Size < Length || header.Size % 4 != 0) throw new WireException($"bad message size {header.Size}");
        return header;
    }
}

/// <summary>
/// Reads the arguments of one Wayland message (little-endian, 32-bit aligned). File descriptors take no bytes: the
/// relay keeps them and sends what they carry in frames of their own.
/// </summary>
public ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _body;
    private int _offset;

    public WireReader(ReadOnlySpan<byte> body)
    {
        _body = body;
        _offset = 0;
    }

    /// <summary>Bytes left.</summary>
    public readonly int Remaining => _body.Length - _offset;

    public uint ReadUInt()
    {
        if (_offset + 4 > _body.Length) throw new WireException("truncated message");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_body[_offset..]);
        _offset += 4;
        return v;
    }

    public int ReadInt() => (int)ReadUInt();

    /// <summary>A wl_fixed (24.8 fixed point) as a double.</summary>
    public double ReadFixed() => ReadInt() / 256.0;

    /// <summary>An object id (0 for a null object).</summary>
    public uint ReadObject() => ReadUInt();

    public uint ReadNewId() => ReadUInt();

    /// <summary>A string (null for a null string).</summary>
    public string? ReadString()
    {
        uint length = ReadUInt();
        if (length == 0) return null;
        if (length > (uint)Remaining) throw new WireException("truncated string");
        var bytes = _body.Slice(_offset, (int)length);
        if (bytes[^1] != 0) throw new WireException("string without a terminating NUL");
        _offset += Align((int)length);
        if (_offset > _body.Length) throw new WireException("truncated string");
        return Encoding.UTF8.GetString(bytes[..^1]);
    }

    /// <summary>A string that must not be null.</summary>
    public string ReadNonNullString() => ReadString() ?? throw new WireException("null string");

    public ReadOnlySpan<byte> ReadArray()
    {
        uint length = ReadUInt();
        if (length > (uint)Remaining) throw new WireException("truncated array");
        var bytes = _body.Slice(_offset, (int)length);
        _offset += Align((int)length);
        if (_offset > _body.Length) throw new WireException("truncated array");
        return bytes;
    }

    internal static int Align(int n) => (n + 3) & ~3;
}

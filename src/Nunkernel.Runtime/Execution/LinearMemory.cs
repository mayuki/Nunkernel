using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Nunkernel.Runtime.Execution;

/// <summary>
/// A fixed-size Wasm linear memory. It lives in native memory, and every host access is bounds-checked.
/// Wasm addresses are not CLR pointers, so host functions always read and write through this class.
/// </summary>
/// <remarks>
/// A guarded memory (<see cref="TryAllocateGuarded"/>) has inaccessible address space reserved behind it, as far as a
/// 32-bit memory access can reach. Code compiled for one (<see cref="Compilation.WasmCompilerOptions.GuardedMemory"/>)
/// forms its addresses without checking them: an access out of bounds lands in the reservation and faults, which
/// stops the process (the runtime reports an access violation; it is not a trap that can be caught).
/// </remarks>
public sealed unsafe class LinearMemory : IDisposable
{
    public const ulong PageSize = 65536;

    /// <summary>
    /// The address space of a guarded memory: every address a 32-bit index plus a 32-bit offset can form, and the
    /// bytes an access reads or writes there.
    /// </summary>
    public const ulong GuardedReservation = (1UL << 33) + PageSize;

    private static readonly Lazy<bool> s_guardSupported = new(() =>
    {
        if (nint.Size < 8) return false;
        byte* p = VirtualMemory.Reserve(GuardedReservation);
        if (p == null) return false;
        VirtualMemory.Release(p, GuardedReservation);
        return true;
    });

    // NUNKERNEL_HUGEPAGES=0: a guarded memory does not ask for large pages (VirtualMemory.PreferLargePages)
    private static readonly bool s_largePages = Environment.GetEnvironmentVariable("NUNKERNEL_HUGEPAGES") != "0";

    private byte* _base;
    private readonly ulong _reserved; // of a guarded memory; 0: allocated with NativeMemory

    private LinearMemory(byte* pointer, ulong size, ulong reserved = 0)
    {
        _base = pointer;
        _reserved = reserved;
        Size = size;
    }

    /// <summary>Allocates zero-initialized memory.</summary>
    public static LinearMemory Allocate(ulong pages)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian hosts are not supported");
        ulong size = pages * PageSize;
        // Like calloc: the OS maps zero pages on demand for large regions, so do not touch the whole range
        var p = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(size, 16));
        return new LinearMemory(p, size);
    }

    /// <summary>Whether this process can reserve the address space of a guarded memory (<see cref="GuardedReservation"/>).</summary>
    public static bool IsGuardSupported => s_guardSupported.Value;

    /// <summary>
    /// Allocates zero-initialized memory with the rest of <see cref="GuardedReservation"/> reserved behind it and
    /// inaccessible, or returns null when the address space or the memory is not to be had (a 32-bit process, a limit
    /// on the address space).
    /// </summary>
    public static LinearMemory? TryAllocateGuarded(ulong pages)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("big-endian hosts are not supported");
        ulong size = pages * PageSize;
        if (nint.Size < 8 || size > 1UL << 32) return null;
        byte* p = VirtualMemory.Reserve(GuardedReservation);
        if (p == null) return null;
        if (size != 0 && !VirtualMemory.Commit(p, size))
        {
            VirtualMemory.Release(p, GuardedReservation);
            return null;
        }
        if (s_largePages) VirtualMemory.PreferLargePages(p, size);
        return new LinearMemory(p, size, GuardedReservation);
    }

    /// <summary>Whether the memory has guard pages behind it: only then may code compiled for a guarded memory run on it.</summary>
    public bool IsGuarded => _reserved != 0;

    public byte* Pointer
    {
        get
        {
            ObjectDisposedException.ThrowIf(_base == null, this);
            return _base;
        }
    }

    public ulong Size { get; }
    public ulong Pages => Size / PageSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* At(ulong address, ulong length)
    {
        if (address + length > Size || address + length < address)
            ThrowOutOfBounds(address, length);
        return _base + address;
    }

    private static void ThrowOutOfBounds(ulong address, ulong length)
        => throw new WasmTrapException($"host access out of bounds (address 0x{address:x}, length {length})");

    public Span<byte> GetSpan(ulong address, int length) => new(At(address, (ulong)length), length);

    public byte ReadU8(ulong address) => *At(address, 1);
    public void WriteU8(ulong address, byte value) => *At(address, 1) = value;
    public ushort ReadU16(ulong address) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(At(address, 2), 2));
    public void WriteU16(ulong address, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(At(address, 2), 2), value);
    public uint ReadU32(ulong address) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(At(address, 4), 4));
    public void WriteU32(ulong address, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(At(address, 4), 4), value);
    public ulong ReadU64(ulong address) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(At(address, 8), 8));
    public void WriteU64(ulong address, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(At(address, 8), 8), value);

    public void Write(ulong address, ReadOnlySpan<byte> data) => data.CopyTo(GetSpan(address, data.Length));
    public void Read(ulong address, Span<byte> destination) => GetSpan(address, destination.Length).CopyTo(destination);

    /// <summary>Reads a NUL-terminated string of at most <paramref name="max"/> bytes.</summary>
    public string ReadCString(ulong address, int max)
    {
        int len = 0;
        while (len < max && address + (ulong)len < Size && _base[address + (ulong)len] != 0) len++;
        return Encoding.UTF8.GetString(GetSpan(address, len));
    }

    /// <summary>Atomically ORs bits into a 32-bit aligned word (used to raise IRQ bits from the host).</summary>
    public void AtomicOr32(ulong address, uint bits)
    {
        if ((address & 3) != 0) throw new ArgumentException("address must be 4-byte aligned", nameof(address));
        Interlocked.Or(ref *(uint*)At(address, 4), bits);
    }

    public void Dispose()
    {
        var p = _base;
        _base = null;
        if (p == null) return;
        if (_reserved != 0) VirtualMemory.Release(p, _reserved);
        else NativeMemory.Free(p);
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nunkernel.Devices;

/// <summary>An ioctl(2): its command, its argument, and the bytes copied in and out by the command's encoding.</summary>
public sealed class DeviceIoctl
{
    internal DeviceIoctl(IoctlCommand command, ulong argument, DeviceIoContext io, ReadOnlyMemory<byte> input, Memory<byte> output)
    {
        Command = command;
        Argument = argument;
        Io = io;
        Input = input;
        Output = output;
    }

    public IoctlCommand Command { get; }

    /// <summary>The argument as the guest passed it: a value, or the guest's pointer to <see cref="Input"/>/<see cref="Output"/>.</summary>
    public ulong Argument { get; }

    public DeviceIoContext Io { get; }

    /// <summary>The <see cref="IoctlCommand.Size"/> bytes at the argument, for <see cref="IoctlDirection.Write"/>; empty otherwise.</summary>
    /// <remarks>Valid until the call returns.</remarks>
    public ReadOnlyMemory<byte> Input { get; }

    /// <summary>
    /// The <see cref="IoctlCommand.Size"/> bytes written back to the argument, for <see cref="IoctlDirection.Read"/>
    /// (a copy of <see cref="Input"/> for read and write, else zeros); empty otherwise. Written back only when the
    /// call succeeds.
    /// </summary>
    /// <remarks>Valid until the call returns.</remarks>
    public Memory<byte> Output { get; }

    /// <summary>The input as a <typeparamref name="T"/> (the struct's C layout).</summary>
    /// <exception cref="DeviceException">EINVAL: the input is shorter than a <typeparamref name="T"/>.</exception>
    public T ReadInput<T>() where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() > Input.Length)
            throw new DeviceException(LinuxErrno.EINVAL, $"ioctl {Command}: {Input.Length} bytes of input, not a {typeof(T).Name} ({Unsafe.SizeOf<T>()} bytes)");
        return MemoryMarshal.Read<T>(Input.Span);
    }

    /// <summary>Writes <paramref name="value"/> at the start of the output (the struct's C layout).</summary>
    /// <exception cref="DeviceException">EINVAL: the output is shorter than a <typeparamref name="T"/>.</exception>
    public void WriteOutput<T>(in T value) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() > Output.Length)
            throw new DeviceException(LinuxErrno.EINVAL, $"ioctl {Command}: {Output.Length} bytes of output, not a {typeof(T).Name} ({Unsafe.SizeOf<T>()} bytes)");
        MemoryMarshal.Write(Output.Span, in value);
    }
}

/// <summary>
/// An ioctl command number in Linux's generic encoding (the guest kernel's, as arm64's): the number in bits 0–7, the
/// type in bits 8–15, the argument's size in bits 16–29 and the direction in bits 30–31.
/// </summary>
public readonly record struct IoctlCommand(uint Value)
{
    /// <summary>_IOC_SIZEMASK: the largest size an encoding holds.</summary>
    public const int MaxSize = 0x3FFF;

    /// <summary>_IOC_DIR.</summary>
    public IoctlDirection Direction => (IoctlDirection)(Value >> 30);

    /// <summary>_IOC_SIZE: the bytes copied in, out or both.</summary>
    public int Size => (int)(Value >> 16) & MaxSize;

    /// <summary>_IOC_TYPE.</summary>
    public byte Type => (byte)(Value >> 8);

    /// <summary>_IOC_NR.</summary>
    public byte Number => (byte)Value;

    /// <summary>_IOC(direction, type, number, size).</summary>
    public static IoctlCommand Create(IoctlDirection direction, char type, byte number, int size)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(type, (char)0xFF);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, MaxSize);
        if ((uint)direction > 3) throw new ArgumentOutOfRangeException(nameof(direction));
        return new((uint)direction << 30 | (uint)size << 16 | (uint)type << 8 | number);
    }

    /// <summary>_IO(type, number): no argument copied.</summary>
    public static IoctlCommand None(char type, byte number) => Create(IoctlDirection.None, type, number, 0);

    /// <summary>_IOR(type, number, T): the device writes a <typeparamref name="T"/> to the caller.</summary>
    public static IoctlCommand Read<T>(char type, byte number) where T : unmanaged => Create(IoctlDirection.Read, type, number, Unsafe.SizeOf<T>());

    /// <summary>_IOW(type, number, T): the caller gives the device a <typeparamref name="T"/>.</summary>
    public static IoctlCommand Write<T>(char type, byte number) where T : unmanaged => Create(IoctlDirection.Write, type, number, Unsafe.SizeOf<T>());

    /// <summary>_IOWR(type, number, T): both.</summary>
    public static IoctlCommand ReadWrite<T>(char type, byte number) where T : unmanaged => Create(IoctlDirection.ReadWrite, type, number, Unsafe.SizeOf<T>());

    public override string ToString()
    {
        string type = Type is >= 0x20 and < 0x7F ? $"'{(char)Type}'" : $"0x{Type:x2}";
        return $"0x{Value:x8} ({Direction}, {type}, {Number}, {Size})";
    }
}

/// <summary>_IOC_NONE, _IOC_WRITE and _IOC_READ: which way the argument is copied, as the caller sees it.</summary>
[Flags]
public enum IoctlDirection
{
    None = 0,
    /// <summary>From the caller to the device.</summary>
    Write = 1,
    /// <summary>From the device to the caller.</summary>
    Read = 2,
    ReadWrite = Read | Write,
}

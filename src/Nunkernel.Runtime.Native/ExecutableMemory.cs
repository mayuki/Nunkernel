using System.Runtime.InteropServices;

namespace Nunkernel.Runtime.Native;

/// <summary>
/// Memory for generated machine code: chunks mapped readable, writable and executable, handed out by bumping a
/// pointer. Nothing is given back (see the remarks of <see cref="NativeJit"/>): code that a parked kernel task may
/// return into must stay where it is.
/// </summary>
internal static unsafe partial class ExecutableMemory
{
    private const int ChunkSize = 4 << 20;
    private static readonly Lock s_lock = new();
    private static byte* s_next, s_end;
    private static long s_reserved, s_used;

    /// <summary>Bytes of code handed out so far.</summary>
    public static long Used => Volatile.Read(ref s_used);

    /// <summary>Bytes mapped for code so far.</summary>
    public static long Reserved => Volatile.Read(ref s_reserved);

    /// <summary>Copies the code into executable memory (aligned to 64 bytes) and returns its address.</summary>
    public static nint Allocate(ReadOnlySpan<byte> code)
    {
        int size = (code.Length + 63) & ~63;
        byte* p;
        lock (s_lock)
        {
            if (s_next + size > s_end)
            {
                int chunk = Math.Max(ChunkSize, size);
                s_next = Map(chunk);
                s_end = s_next + chunk;
                s_reserved += chunk;
            }
            p = s_next;
            s_next += size;
            s_used += size;
        }
        code.CopyTo(new Span<byte>(p, code.Length));
        return (nint)p;
    }

    private static byte* Map(int size)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, PAGE_EXECUTE_READWRITE = 0x40;
            var p = VirtualAlloc(0, (nuint)size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (p == 0) throw new OutOfMemoryException($"VirtualAlloc of {size} executable bytes failed ({Marshal.GetLastPInvokeError()})");
            return (byte*)p;
        }
        else
        {
            const int PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4;
            int flags = OperatingSystem.IsMacOS() ? 0x1002 /* MAP_PRIVATE | MAP_ANON */ : 0x22 /* MAP_PRIVATE | MAP_ANONYMOUS */;
            var p = mmap(0, (nuint)size, PROT_READ | PROT_WRITE | PROT_EXEC, flags, -1, 0);
            if (p == -1) throw new OutOfMemoryException($"mmap of {size} executable bytes failed ({Marshal.GetLastPInvokeError()})");
            return (byte*)p;
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
}

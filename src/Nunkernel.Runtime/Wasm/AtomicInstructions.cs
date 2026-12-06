namespace Nunkernel.Runtime.Wasm;

/// <summary>What an atomic instruction does.</summary>
public enum AtomicKind : byte
{
    Notify, Wait, Fence, Load, Store, Add, Sub, And, Or, Xor, Exchange, CompareExchange,
}

/// <summary>
/// The atomic instructions of the threads proposal (prefix 0xFE), by sub-opcode: memory.atomic.notify (0),
/// wait32 (1) and wait64 (2), atomic.fence (3), seven loads from 0x10 and seven stores from 0x17, then groups of seven
/// read-modify-writes from 0x1E: add, sub, and, or, xor, xchg and cmpxchg. The seven of a group are i32, i64, then
/// 8 and 16 bits of an i32, and 8, 16 and 32 bits of an i64.
/// </summary>
public static class AtomicInstructions
{
    private const int FirstLoad = 0x10, FirstStore = 0x17, FirstRmw = 0x1E, Last = 0x4E;

    private static readonly int[] s_sizes = [4, 8, 1, 2, 1, 2, 4];
    private static readonly string[] s_widths = ["i32.atomic.{0}", "i64.atomic.{0}", "i32.atomic.{0}8", "i32.atomic.{0}16", "i64.atomic.{0}8", "i64.atomic.{0}16", "i64.atomic.{0}32"];
    private static readonly string[] s_rmw = ["add", "sub", "and", "or", "xor", "xchg", "cmpxchg"];

    public static bool IsValid(int sub) => sub is >= 0 and <= 3 or >= FirstLoad and <= Last;

    public static AtomicKind Kind(int sub) => sub switch
    {
        0 => AtomicKind.Notify,
        1 or 2 => AtomicKind.Wait,
        3 => AtomicKind.Fence,
        < FirstStore => AtomicKind.Load,
        < FirstRmw => AtomicKind.Store,
        _ => (AtomicKind)((int)AtomicKind.Add + (sub - FirstRmw) / 7),
    };

    private static int Width(int sub) => sub < FirstStore ? sub - FirstLoad : sub < FirstRmw ? sub - FirstStore : (sub - FirstRmw) % 7;

    /// <summary>The bytes of memory the instruction accesses, which its address has to be a multiple of (0 for a fence).</summary>
    public static int Size(int sub) => sub switch
    {
        0 or 1 => 4,
        2 => 8,
        3 => 0,
        _ => s_sizes[Width(sub)],
    };

    /// <summary>The type of the value the instruction loads, stores or exchanges (of a wait: the expected value's).</summary>
    public static ValType Type(int sub) => sub switch
    {
        0 or 1 => ValType.I32,
        2 => ValType.I64,
        _ => Width(sub) is 1 or >= 4 ? ValType.I64 : ValType.I32,
    };

    public static string Name(int sub)
    {
        switch (sub)
        {
            case 0: return "memory.atomic.notify";
            case 1: return "memory.atomic.wait32";
            case 2: return "memory.atomic.wait64";
            case 3: return "atomic.fence";
        }
        if (!IsValid(sub)) return $"0xfe {sub}";
        int width = Width(sub);
        var kind = Kind(sub);
        string name = kind switch
        {
            AtomicKind.Load => string.Format(s_widths[width], "load"),
            AtomicKind.Store => string.Format(s_widths[width], "store"),
            _ => string.Format(s_widths[width], "rmw") + "." + s_rmw[(int)kind - (int)AtomicKind.Add],
        };
        // The narrow loads and read-modify-writes zero-extend
        return width >= 2 && kind != AtomicKind.Store ? name + "_u" : name;
    }
}

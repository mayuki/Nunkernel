using System.Buffers.Binary;
using System.Diagnostics;

namespace Nunkernel.Runtime.Native;

/// <summary>The general-purpose registers of x64, numbered as the encoding numbers them.</summary>
internal enum Reg : byte
{
    Rax, Rcx, Rdx, Rbx, Rsp, Rbp, Rsi, Rdi, R8, R9, R10, R11, R12, R13, R14, R15,
    None = 0xFF,
}

/// <summary>The condition codes of x64 (jcc, setcc, cmovcc), numbered as the encoding numbers them.</summary>
internal enum Cond : byte
{
    O, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G,
}

internal static class CondExtensions
{
    /// <summary>The condition that holds exactly when this one does not.</summary>
    public static Cond Negate(this Cond c) => (Cond)((int)c ^ 1);

    /// <summary>The condition for the same comparison with its operands swapped (a &lt; b is b &gt; a).</summary>
    public static Cond Swap(this Cond c) => c switch
    {
        Cond.B => Cond.A, Cond.A => Cond.B, Cond.AE => Cond.BE, Cond.BE => Cond.AE,
        Cond.L => Cond.G, Cond.G => Cond.L, Cond.GE => Cond.LE, Cond.LE => Cond.GE,
        _ => c, // E, NE and the others do not depend on the order
    };
}

/// <summary>A memory operand: [base + index * 2^scale + disp], or [rip + label + disp].</summary>
internal readonly struct Mem
{
    public readonly Reg Base;
    public readonly Reg Index;
    public readonly byte Scale;
    public readonly int Disp;
    public readonly Label? Rip;

    public Mem(Reg @base, int disp)
    {
        Base = @base;
        Index = Reg.None;
        Disp = disp;
    }

    public Mem(Reg @base, Reg index, int scale, int disp)
    {
        Debug.Assert(index != Reg.Rsp);
        Base = @base;
        Index = index;
        Scale = (byte)scale;
        Disp = disp;
    }

    private Mem(Label label, int disp)
    {
        Base = Reg.None;
        Index = Reg.None;
        Rip = label;
        Disp = disp;
    }

    public static Mem RipRelative(Label label, int disp = 0) => new(label, disp);

    public Mem Offset(int delta) => Rip is not null ? new Mem(Rip, Disp + delta) : new Mem(Base, Index, Scale, checked(Disp + delta));

    public override string ToString() => Rip is not null ? $"[rip+L+{Disp}]" : Index == Reg.None ? $"[{Base}+{Disp}]" : $"[{Base}+{Index}*{1 << Scale}+{Disp}]";
}

/// <summary>A position in the code, bound once; branches to it before then are patched when it is.</summary>
internal sealed class Label
{
    public int Position = -1;
    // rel32 fields that refer to the label: where the field is, and the end of the instruction it is relative to
    internal List<(int Field, int End)>? Fixups;

    public bool IsBound => Position >= 0;
}

/// <summary>
/// An encoder of the x64 instructions the native compiler uses, into a growing buffer. The code is
/// position-independent: branches and RIP-relative operands are relative, everything else is absolute.
/// </summary>
internal sealed class X64Assembler
{
    private byte[] _buffer;
    private int _position;

    public X64Assembler(int capacity = 4096) => _buffer = new byte[capacity];

    public int Position => _position;

    public ReadOnlySpan<byte> Code => _buffer.AsSpan(0, _position);

    // ---- Raw bytes ----

    private void Ensure(int n)
    {
        if (_position + n > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _position + n));
    }

    public void Byte(int b)
    {
        Ensure(1);
        _buffer[_position++] = (byte)b;
    }

    public void Int32(int v)
    {
        Ensure(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position), v);
        _position += 4;
    }

    public void Int64(long v)
    {
        Ensure(8);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_position), v);
        _position += 8;
    }

    public void Align(int alignment, byte fill = 0xCC)
    {
        while (_position % alignment != 0) Byte(fill);
    }

    public void PatchInt32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(at), value);

    public int ReadInt32(int at) => BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(at));

    // ---- Labels ----

    public void Bind(Label label)
    {
        Debug.Assert(!label.IsBound);
        label.Position = _position;
        if (label.Fixups is { } fixups)
        {
            foreach (var (field, end) in fixups) PatchInt32(field, _position - end + ReadInt32(field));
            label.Fixups = null;
        }
    }

    /// <summary>A rel32 field to the label (plus what the field already holds), relative to <paramref name="end"/>.</summary>
    private void RelField(Label label, int field, int end)
    {
        if (label.IsBound) PatchInt32(field, label.Position - end + ReadInt32(field));
        else (label.Fixups ??= []).Add((field, end));
    }

    // ---- Encoding ----

    private static bool Fits8(long v) => v == (sbyte)v;

    public static bool Fits32(long v) => v == (int)v;

    private void Rex(bool w, int reg, int index, int rm, bool force)
    {
        int rex = (w ? 8 : 0) | (((reg >> 3) & 1) << 2) | (((index >> 3) & 1) << 1) | ((rm >> 3) & 1);
        if (rex != 0 || force) Byte(0x40 | rex);
    }

    private void Prefix(int prefix)
    {
        if (prefix != 0) Byte(prefix);
    }

    // The opcode, one to three bytes, most significant first (0x0FAF is 0F AF)
    private void Opcode(int op)
    {
        if (op > 0xFFFF) Byte(op >> 16);
        if (op > 0xFF) Byte((op >> 8) & 0xFF);
        Byte(op & 0xFF);
    }

    /// <summary>An instruction with a register operand in r/m (ModRM mod 11).</summary>
    private void RR(int prefix, bool w, int op, int reg, int rm, bool byteRegs = false)
    {
        Prefix(prefix);
        Rex(w, reg, 0, rm, byteRegs && ((reg & 0xC) == 4 || (rm & 0xC) == 4) && reg < 16 && rm < 16);
        Opcode(op);
        Byte(0xC0 | ((reg & 7) << 3) | (rm & 7));
    }

    /// <summary>An instruction with a memory operand; <paramref name="immBytes"/> immediate bytes follow it (for RIP-relative operands).</summary>
    private void RM(int prefix, bool w, int op, int reg, in Mem m, bool byteReg = false, int immBytes = 0)
    {
        Prefix(prefix);
        int b = m.Rip is not null ? 0 : (int)m.Base;
        int x = m.Index == Reg.None ? 0 : (int)m.Index;
        Rex(w, reg, x, b, byteReg && (reg & 0xC) == 4);
        Opcode(op);
        int r = (reg & 7) << 3;
        if (m.Rip is not null)
        {
            Byte(0x05 | r);
            int field = _position;
            Int32(m.Disp);
            RelField(m.Rip, field, field + 4 + immBytes);
            return;
        }
        Debug.Assert(m.Base != Reg.None);
        int mod = m.Disp == 0 && (b & 7) != 5 ? 0 : Fits8(m.Disp) ? 1 : 2;
        if (m.Index == Reg.None && (b & 7) != 4)
        {
            Byte((mod << 6) | r | (b & 7));
        }
        else
        {
            Byte((mod << 6) | r | 4);
            int index = m.Index == Reg.None ? 4 : x & 7;
            Byte((m.Scale << 6) | (index << 3) | (b & 7));
        }
        if (mod == 1) Byte(m.Disp);
        else if (mod == 2) Int32(m.Disp);
    }

    // ---- Moves ----

    /// <summary>mov dst, src (64-bit, or 32-bit with zero extension).</summary>
    public void Mov(Reg dst, Reg src, bool w = true)
    {
        if (dst == src && w) return;
        RR(0, w, 0x8B, (int)dst, (int)src);
    }

    /// <summary>A constant into a register, in the shortest form (a 32-bit move zero-extends). Leaves the flags alone.</summary>
    public void MovImm(Reg dst, long imm)
    {
        if (imm == (uint)imm)
        {
            Rex(false, 0, 0, (int)dst, false);
            Byte(0xB8 | ((int)dst & 7));
            Int32((int)imm);
        }
        else if (Fits32(imm))
        {
            RR(0, true, 0xC7, 0, (int)dst);
            Int32((int)imm);
        }
        else
        {
            Rex(true, 0, 0, (int)dst, false);
            Byte(0xB8 | ((int)dst & 7));
            Int64(imm);
        }
    }

    /// <summary>A load of <paramref name="size"/> bytes, zero- or sign-extended to 32 (<paramref name="w"/> false) or 64 bits.</summary>
    public void Load(Reg dst, in Mem m, int size, bool signed = false, bool w = true)
    {
        switch (size)
        {
            case 8: RM(0, true, 0x8B, (int)dst, m); break;
            case 4 when signed && w: RM(0, true, 0x63, (int)dst, m); break; // movsxd
            case 4: RM(0, false, 0x8B, (int)dst, m); break;
            case 2: RM(0, signed && w, signed ? 0x0FBF : 0x0FB7, (int)dst, m); break;
            case 1: RM(0, signed && w, signed ? 0x0FBE : 0x0FB6, (int)dst, m); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    public void Store(in Mem m, Reg src, int size)
    {
        switch (size)
        {
            case 8: RM(0, true, 0x89, (int)src, m); break;
            case 4: RM(0, false, 0x89, (int)src, m); break;
            case 2: RM(0x66, false, 0x89, (int)src, m); break;
            case 1: RM(0, false, 0x88, (int)src, m, byteReg: true); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    /// <summary>A store of a constant (sign-extended from 32 bits for an 8-byte store).</summary>
    public void StoreImm(in Mem m, int imm, int size)
    {
        switch (size)
        {
            case 8: RM(0, true, 0xC7, 0, m, immBytes: 4); Int32(imm); break;
            case 4: RM(0, false, 0xC7, 0, m, immBytes: 4); Int32(imm); break;
            case 2: RM(0x66, false, 0xC7, 0, m, immBytes: 2); Byte(imm); Byte(imm >> 8); break;
            case 1: RM(0, false, 0xC6, 0, m, immBytes: 1); Byte(imm); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    public void Lea(Reg dst, in Mem m, bool w = true) => RM(0, w, 0x8D, (int)dst, m);

    /// <summary>movsxd dst, src32.</summary>
    public void Movsxd(Reg dst, Reg src) => RR(0, true, 0x63, (int)dst, (int)src);

    /// <summary>movzx/movsx dst, src (8 or 16 bits of a register).</summary>
    public void Extend(Reg dst, Reg src, int size, bool signed, bool w)
    {
        int op = size == 1 ? (signed ? 0x0FBE : 0x0FB6) : (signed ? 0x0FBF : 0x0FB7);
        RR(0, w && signed, op, (int)dst, (int)src, byteRegs: size == 1);
    }

    // ---- Arithmetic and logic ----

    /// <summary>The ALU instructions of opcode group 1, in their /digit order.</summary>
    public enum Alu { Add = 0, Or = 1, Adc = 2, Sbb = 3, And = 4, Sub = 5, Xor = 6, Cmp = 7 }

    /// <summary>dst = dst op src.</summary>
    public void Op(Alu op, Reg dst, Reg src, bool w) => RR(0, w, ((int)op << 3) | 3, (int)dst, (int)src);

    /// <summary>dst = dst op [m].</summary>
    public void Op(Alu op, Reg dst, in Mem m, bool w) => RM(0, w, ((int)op << 3) | 3, (int)dst, m);

    /// <summary>[m] = [m] op src (cmp [m], src for <see cref="Alu.Cmp"/>).</summary>
    public void Op(Alu op, in Mem m, Reg src, bool w) => RM(0, w, ((int)op << 3) | 1, (int)src, m);

    /// <summary>dst = dst op imm (a 32-bit immediate, sign-extended for 64 bits).</summary>
    public void OpImm(Alu op, Reg dst, int imm, bool w)
    {
        if (Fits8(imm))
        {
            RR(0, w, 0x83, (int)op, (int)dst);
            Byte(imm);
        }
        else
        {
            RR(0, w, 0x81, (int)op, (int)dst);
            Int32(imm);
        }
    }

    public void OpImm(Alu op, in Mem m, int imm, bool w)
    {
        if (Fits8(imm))
        {
            RM(0, w, 0x83, (int)op, m, immBytes: 1);
            Byte(imm);
        }
        else
        {
            RM(0, w, 0x81, (int)op, m, immBytes: 4);
            Int32(imm);
        }
    }

    public void Test(Reg a, Reg b, bool w) => RR(0, w, 0x85, (int)b, (int)a);

    public void Test(in Mem m, Reg r, bool w) => RM(0, w, 0x85, (int)r, m);

    public void TestImm(Reg a, int imm, bool w)
    {
        RR(0, w, 0xF7, 0, (int)a);
        Int32(imm);
    }

    public enum Shift { Rol = 0, Ror = 1, Shl = 4, Shr = 5, Sar = 7 }

    public void ShiftImm(Shift op, Reg r, int count, bool w)
    {
        count &= w ? 63 : 31;
        if (count == 0) return;
        if (count == 1) RR(0, w, 0xD1, (int)op, (int)r);
        else
        {
            RR(0, w, 0xC1, (int)op, (int)r);
            Byte(count);
        }
    }

    /// <summary>A shift by cl.</summary>
    public void ShiftCl(Shift op, Reg r, bool w) => RR(0, w, 0xD3, (int)op, (int)r);

    public void Imul(Reg dst, Reg src, bool w) => RR(0, w, 0x0FAF, (int)dst, (int)src);

    public void Imul(Reg dst, in Mem m, bool w) => RM(0, w, 0x0FAF, (int)dst, m);

    public void ImulImm(Reg dst, Reg src, int imm, bool w)
    {
        if (Fits8(imm))
        {
            RR(0, w, 0x6B, (int)dst, (int)src);
            Byte(imm);
        }
        else
        {
            RR(0, w, 0x69, (int)dst, (int)src);
            Int32(imm);
        }
    }

    /// <summary>div or idiv of rdx:rax by the register.</summary>
    public void Div(Reg src, bool signed, bool w) => RR(0, w, 0xF7, signed ? 7 : 6, (int)src);

    /// <summary>cqo (64 bits) or cdq: rdx = the sign of rax.</summary>
    public void SignExtendRax(bool w)
    {
        if (w) Byte(0x48);
        Byte(0x99);
    }

    public void Neg(Reg r, bool w) => RR(0, w, 0xF7, 3, (int)r);

    public void Not(Reg r, bool w) => RR(0, w, 0xF7, 2, (int)r);

    public void Lzcnt(Reg dst, Reg src, bool w) => RR(0xF3, w, 0x0FBD, (int)dst, (int)src);

    public void Tzcnt(Reg dst, Reg src, bool w) => RR(0xF3, w, 0x0FBC, (int)dst, (int)src);

    public void Popcnt(Reg dst, Reg src, bool w) => RR(0xF3, w, 0x0FB8, (int)dst, (int)src);

    public void Setcc(Cond cc, Reg dst) => RR(0, false, 0x0F90 | (int)cc, 0, (int)dst, byteRegs: true);

    public void Cmov(Cond cc, Reg dst, Reg src, bool w) => RR(0, w, 0x0F40 | (int)cc, (int)dst, (int)src);

    public void Cmov(Cond cc, Reg dst, in Mem m, bool w) => RM(0, w, 0x0F40 | (int)cc, (int)dst, m);

    // ---- Control ----

    public void Jmp(Label label)
    {
        if (label.IsBound && Fits8(label.Position - (_position + 2)))
        {
            Byte(0xEB);
            Byte(label.Position - (_position + 1));
            return;
        }
        Byte(0xE9);
        int field = _position;
        Int32(0);
        RelField(label, field, field + 4);
    }

    public void Jcc(Cond cc, Label label)
    {
        if (label.IsBound && Fits8(label.Position - (_position + 2)))
        {
            Byte(0x70 | (int)cc);
            Byte(label.Position - (_position + 1));
            return;
        }
        Byte(0x0F);
        Byte(0x80 | (int)cc);
        int field = _position;
        Int32(0);
        RelField(label, field, field + 4);
    }

    public void JmpReg(Reg r) => RR(0, false, 0xFF, 4, (int)r);

    public void JmpMem(in Mem m) => RM(0, false, 0xFF, 4, m);

    public void CallReg(Reg r) => RR(0, false, 0xFF, 2, (int)r);

    public void Push(Reg r)
    {
        Rex(false, 0, 0, (int)r, false);
        Byte(0x50 | ((int)r & 7));
    }

    public void Pop(Reg r)
    {
        Rex(false, 0, 0, (int)r, false);
        Byte(0x58 | ((int)r & 7));
    }

    public void Ret() => Byte(0xC3);

    public void Int3() => Byte(0xCC);

    public void Vzeroupper()
    {
        Byte(0xC5);
        Byte(0xF8);
        Byte(0x77);
    }

    /// <summary>A 32-bit entry of a jump table: the label's offset from <paramref name="table"/> (both may be bound later).</summary>
    public void TableEntry(Label target, Label table)
    {
        // Patched when both are known (see FinishTables)
        _tableEntries.Add((_position, target, table));
        Int32(0);
    }

    private readonly List<(int At, Label Target, Label Table)> _tableEntries = [];

    /// <summary>Fills in the jump tables; every label they refer to must be bound.</summary>
    public void FinishTables()
    {
        foreach (var (at, target, table) in _tableEntries)
        {
            if (!target.IsBound || !table.IsBound) throw new InvalidOperationException("a jump table refers to an unbound label");
            PatchInt32(at, target.Position - table.Position);
        }
        _tableEntries.Clear();
    }

    // ---- SSE (xmm registers are numbered 0-15 like the general-purpose ones) ----

    /// <summary>An SSE instruction between two xmm registers (or an xmm and a general-purpose register).</summary>
    public void Sse(int prefix, int op, int reg, int rm, bool w = false) => RR(prefix, w, op, reg, rm);

    public void Sse(int prefix, int op, int reg, in Mem m, bool w = false, int immBytes = 0) => RM(prefix, w, op, reg, m, immBytes: immBytes);

    /// <summary>movaps dst, src (a copy of the whole register).</summary>
    public void MovXmm(int dst, int src)
    {
        if (dst != src) Sse(0, 0x0F28, dst, src);
    }

    /// <summary>movq xmm, r64 (or movd with 32 bits).</summary>
    public void MovqToXmm(int xmm, Reg src, bool w = true) => RR(0x66, w, 0x0F6E, xmm, (int)src);

    /// <summary>movq r64, xmm (or movd with 32 bits).</summary>
    public void MovqFromXmm(Reg dst, int xmm, bool w = true) => RR(0x66, w, 0x0F7E, xmm, (int)dst);

    /// <summary>A scalar load (4 or 8 bytes, movss/movsd: the rest of the register is cleared) or a 16-byte load (movdqu).</summary>
    public void LoadXmm(int dst, in Mem m, int size)
    {
        switch (size)
        {
            case 4: Sse(0xF3, 0x0F10, dst, m); break;
            case 8: Sse(0xF2, 0x0F10, dst, m); break;
            case 16: Sse(0xF3, 0x0F6F, dst, m); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    public void StoreXmm(in Mem m, int src, int size)
    {
        switch (size)
        {
            case 4: Sse(0xF3, 0x0F11, src, m); break;
            case 8: Sse(0xF2, 0x0F11, src, m); break;
            case 16: Sse(0xF3, 0x0F7F, src, m); break;
            default: throw new ArgumentOutOfRangeException(nameof(size));
        }
    }

    /// <summary>
    /// A VEX-encoded instruction between xmm registers (128 bits, three-byte form): <paramref name="reg"/> is the
    /// destination, <paramref name="vvvv"/> and <paramref name="rm"/> the sources. <paramref name="map"/> is 1 (0F),
    /// 2 (0F38) or 3 (0F3A); <paramref name="pp"/> is 0 (none), 1 (66), 2 (F3) or 3 (F2).
    /// </summary>
    public void Vex(int map, int pp, bool w, int op, int reg, int vvvv, int rm)
    {
        Byte(0xC4);
        Byte((((~reg >> 3) & 1) << 7) | (1 << 6) | (((~rm >> 3) & 1) << 5) | map);
        Byte((w ? 0x80 : 0) | ((~vvvv & 15) << 3) | pp);
        Byte(op);
        Byte(0xC0 | ((reg & 7) << 3) | (rm & 7));
    }

    /// <summary>An SSE instruction with an 8-bit immediate (roundsd, pinsrq, pshufd, ...).</summary>
    public void SseImm(int prefix, int op, int reg, int rm, int imm, bool w = false)
    {
        RR(prefix, w, op, reg, rm);
        Byte(imm);
    }

    public void SseImm(int prefix, int op, int reg, in Mem m, int imm, bool w = false)
    {
        RM(prefix, w, op, reg, m, immBytes: 1);
        Byte(imm);
    }
}

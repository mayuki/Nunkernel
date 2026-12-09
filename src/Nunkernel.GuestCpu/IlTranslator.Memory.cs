using System.Reflection.Emit;

namespace Nunkernel.GuestCpu;

// Loads and stores. An access looks its page up in the TLB inline; where the TLB has no entry for it (or the
// bytes are in two pages) the block leaves before anything of the instruction has happened, the engine fills the
// TLB and goes on at the instruction (see CpuEngine.RunBlocksIl).
internal sealed unsafe partial class IlTranslator
{
    /// <summary>
    /// <see cref="H"/> = the host address of the bytes at the guest address in ea. Where the TLB has none, a way out
    /// before anything of the instruction has happened: so nothing of it may have happened before this.
    /// </summary>
    private void Access(LocalBuilder ea, int bytes, bool write)
    {
        if (_bounce)
        {
            // The engine's window (CpuEngine.Bounce): bytes outside it are the interpreter's
            Ld(ea); E(OpCodes.Conv_I); SAddr(CpuEngine.SBounceAddend); E(OpCodes.Ldind_I); E(OpCodes.Add); St(H);
            Ld(H); SAddr(CpuEngine.SBounce); E(OpCodes.Sub); I4(CpuEngine.BounceBytes - bytes); E(OpCodes.Conv_I); E(OpCodes.Bgt_Un, HandBack());
            return;
        }
        if (!_soft)
        {
            Ld(ea); E(OpCodes.Conv_I); Ptr(_opt.FixedOffsetBase); E(OpCodes.Add); St(H);
            return;
        }
        Probe(ea, bytes, write, Miss(ea, bytes, write), H);
    }

    /// <summary>The TLB's look-up of a guest address: the host address into dst, or a branch to miss.</summary>
    private void Probe(LocalBuilder ea, int bytes, bool write, Label miss, LocalBuilder dst)
    {
        int tlb = write ? CpuEngine.STlbW : CpuEngine.STlbR;
        E(OpCodes.Ldarg_1); Ld(ea); I4(8); E(OpCodes.Shr_Un); I8((long)(_opt.TlbEntries - 1) << 4); E(OpCodes.And); E(OpCodes.Conv_I); E(OpCodes.Add); St(Te);
        Ld(ea); if (bytes > 1) { I8(bytes - 1); E(OpCodes.Add); } I8(-4096); E(OpCodes.And);
        Ld(Te); I4(tlb); E(OpCodes.Add); E(OpCodes.Ldind_I8);
        E(OpCodes.Bne_Un, miss);
        Ld(ea); E(OpCodes.Conv_I); Ld(Te); I4(tlb + 8); E(OpCodes.Add); E(OpCodes.Ldind_I); E(OpCodes.Add); St(dst);
    }

    // (diagnostics: IL_SPLIT=1 has a pair that the TLB has no entry for at once look its halves up inline, as the
    // machine code does, rather than leave: the bounce of a pair in two pages costs less than that code everywhere)
    private static readonly bool s_noSplit = Environment.GetEnvironmentVariable("IL_SPLIT") != "1";
    private LocalBuilder? _h2, _ea2;
    private LocalBuilder H2 => _h2 ??= il.DeclareLocal(typeof(nint));
    private LocalBuilder Ea2 => _ea2 ??= U8();

    /// <summary>
    /// A pair's access (two of bytes at the guest address in ea): <see cref="H"/> and <see cref="H2"/> the host
    /// addresses of the two. The TLB is asked for both at once; where it has no entry for that, as where the pair
    /// lies in two pages, for each on its own, the second after the first, before anything is loaded or stored.
    /// </summary>
    private void AccessPair(LocalBuilder ea, int bytes, bool write)
    {
        if (_bounce || !_soft || s_noSplit)
        {
            Access(ea, 2 * bytes, write);
            Ld(H); I4(bytes); E(OpCodes.Add); St(H2);
            return;
        }
        // (all of it forward: a branch back would be a loop to the JIT, whose code it then thinks hot)
        Label missLow = Miss(ea, bytes, write), missHigh = Miss(Ea2, bytes, write), split = il.DefineLabel(), done = il.DefineLabel();
        Probe(ea, 2 * bytes, write, split, H);
        Ld(H); I4(bytes); E(OpCodes.Add); St(H2);
        E(OpCodes.Br, done);
        il.MarkLabel(split);
        Probe(ea, bytes, write, missLow, H);
        Ld(ea); I8(bytes); E(OpCodes.Add); St(Ea2);
        Probe(Ea2, bytes, write, missHigh, H2);
        il.MarkLabel(done);
    }

    /// <summary>The way out of a TLB miss: the access (SInfo, SInfo2), and the instruction's pc, which has not run.</summary>
    private Label Miss(LocalBuilder ea, int bytes, bool write)
    {
        Snap snap = Now(_index);
        ulong pc = _pc;
        int info = (write ? 1 : 0) | bytes << 1;
        bool flagsLive = snap.Flags != FK.Stored && FlagsLiveAt(pc); // (from the instruction on, which goes on)
        return Cold(() =>
        {
            SAddr(CpuEngine.SInfo2); Ld(ea); E(OpCodes.Stind_I8);
            Exit(CpuEngine.ExitTlbMiss, pc, snap, flagsLive, info: info);
        });
    }

    /// <summary>An address that must be a multiple of bytes: otherwise the instruction is the interpreter's (which raises the event).</summary>
    private void RequireAligned(LocalBuilder ea, int bytes)
    {
        if (bytes == 1) return;
        Ld(ea); I8(bytes - 1); E(OpCodes.And); E(OpCodes.Brtrue, HandBack());
    }

    /// <summary>Pushes the value at H + at: zero- or sign-extended to 64 bits (to32: sign-extended to 32, the upper half zero).</summary>
    private void LoadInt(int size, bool signed, bool to64 = true, int at = 0, LocalBuilder? from = null)
    {
        Ld(from ?? H); if (at != 0) { I4(at); E(OpCodes.Add); }
        switch (size)
        {
            case 0: E(signed ? OpCodes.Ldind_I1 : OpCodes.Ldind_U1); break;
            case 1: E(signed ? OpCodes.Ldind_I2 : OpCodes.Ldind_U2); break;
            case 2: E(signed ? OpCodes.Ldind_I4 : OpCodes.Ldind_U4); break;
            default: E(OpCodes.Ldind_I8); return;
        }
        E(signed && to64 ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
    }

    /// <summary>The value pushed by push (64 bits) to H + at, at the width.</summary>
    private void StoreInt(int size, Action push, int at = 0, LocalBuilder? to = null)
    {
        Ld(to ?? H); if (at != 0) { I4(at); E(OpCodes.Add); }
        push();
        if (size < 3) E(OpCodes.Conv_U4);
        E(size switch { 0 => OpCodes.Stind_I1, 1 => OpCodes.Stind_I2, 2 => OpCodes.Stind_I4, _ => OpCodes.Stind_I8 });
    }

    private void StoreInt(int size, int rt, int at = 0) => StoreInt(size, () => LdX(rt), at);

    private static int Vreg(int t) => RV + 16 * (t & 31);

    /// <summary>V[t] = the 1 &lt;&lt; scale bytes at H + at, the rest of the register zero.</summary>
    private void VLoad(int scale, int t, int at = 0, LocalBuilder? from = null)
    {
        if (scale == 4)
        {
            RAddr(Vreg(t)); Ld(from ?? H); if (at != 0) { I4(at); E(OpCodes.Add); } I4(16); E(OpCodes.Cpblk);
            return;
        }
        RAddr(Vreg(t));
        Ld(from ?? H); if (at != 0) { I4(at); E(OpCodes.Add); }
        switch (scale)
        {
            case 0: E(OpCodes.Ldind_U1); E(OpCodes.Conv_U8); break;
            case 1: E(OpCodes.Ldind_U2); E(OpCodes.Conv_U8); break;
            case 2: E(OpCodes.Ldind_U4); E(OpCodes.Conv_U8); break;
            default: E(OpCodes.Ldind_I8); break;
        }
        E(OpCodes.Stind_I8);
        RAddr(Vreg(t) + 8); I8(0); E(OpCodes.Stind_I8);
    }

    /// <summary>The low 1 &lt;&lt; scale bytes of V[t] to H + at.</summary>
    private void VStore(int scale, int t, int at = 0, LocalBuilder? to = null)
    {
        Ld(to ?? H); if (at != 0) { I4(at); E(OpCodes.Add); }
        RAddr(Vreg(t));
        if (scale == 4) { I4(16); E(OpCodes.Cpblk); return; }
        switch (scale)
        {
            case 0: E(OpCodes.Ldind_U1); E(OpCodes.Stind_I1); break;
            case 1: E(OpCodes.Ldind_U2); E(OpCodes.Stind_I2); break;
            case 2: E(OpCodes.Ldind_I4); E(OpCodes.Stind_I4); break;
            default: E(OpCodes.Ldind_I8); E(OpCodes.Stind_I8); break;
        }
    }

    /// <summary>Ea = Xn or SP plus a displacement.</summary>
    private void BaseToEa(int rn, long disp = 0)
    {
        LdX(rn, sp: true);
        if (disp != 0) { I8(disp); E(OpCodes.Add); }
        St(Ea);
    }

    /// <summary>Xn or SP += by (an index form's write-back, once the access is made).</summary>
    private void AddToBase(int rn, long by)
    {
        LdX(rn, sp: true); I8(by); E(OpCodes.Add); StX(rn, sp: true);
    }

    private bool LoadStore(uint w, bool emit)
    {
        uint cls = (w >> 28) & 3;
        bool vec = ((w >> 26) & 1) != 0;
        if (cls == 0) return vec ? Struct(w, emit) : Exclusive(w, emit);
        if (cls == 1) return Literal(w, vec, emit);
        if (cls == 2) return Pair(w, vec, emit);
        if (((w >> 24) & 1) == 0 && ((w >> 21) & 1) != 0 && ((w >> 10) & 3) == 0) return Atomic(w, emit);
        return Single(w, vec, emit);
    }

    private bool Literal(uint w, bool vec, bool emit)
    {
        int opc = (int)(w >> 30), rt = (int)w & 31;
        if (opc == 3) return !vec; // PRFM: nothing
        if (!emit) return true;
        I8((long)(_pc + (ulong)(Sext((w >> 5) & 0x7FFFF, 19) << 2))); St(Ea);
        if (vec)
        {
            int scale = 2 + opc;
            Access(Ea, 1 << scale, false);
            VLoad(scale, rt);
            return true;
        }
        int size = opc == 1 ? 3 : 2;
        Access(Ea, 1 << size, false);
        LoadInt(size, signed: opc == 2);
        StX(rt);
        return true;
    }

    private bool Pair(uint w, bool vec, bool emit)
    {
        int opc = (int)(w >> 30), mode = (int)(w >> 23) & 3, rt = (int)w & 31, rt2 = (int)(w >> 10) & 31, rn = (int)(w >> 5) & 31;
        bool load = ((w >> 22) & 1) != 0;
        if (opc == 3) return false;
        if (!vec && opc == 1 && (!load || mode == 0)) return false; // LDPSW only
        if (!emit) return true;
        int scale = vec ? 2 + opc : opc == 2 ? 3 : 2, bytes = 1 << scale;
        long disp = Sext((w >> 15) & 0x7F, 7) << scale;
        BaseToEa(rn, mode == 1 ? 0 : disp);
        AccessPair(Ea, bytes, !load);
        if (vec)
        {
            if (load) { VLoad(scale, rt); VLoad(scale, rt2, from: H2); }
            else { VStore(scale, rt); VStore(scale, rt2, to: H2); }
        }
        else if (load)
        {
            // (both loaded before either register changes: the base may be one of them)
            LoadInt(scale, signed: opc == 1); St(T1);
            LoadInt(scale, signed: opc == 1, from: H2); StX(rt2);
            Ld(T1); StX(rt);
        }
        else { StoreInt(scale, rt); StoreInt(scale, () => LdX(rt2), to: H2); }
        if (mode is 1 or 3) AddToBase(rn, disp);
        return true;
    }

    private bool Single(uint w, bool vec, bool emit)
    {
        int size = (int)(w >> 30), opc = (int)(w >> 22) & 3, rt = (int)w & 31, rn = (int)(w >> 5) & 31;
        if (!vec && opc == 2 && size == 3) return true; // PRFM
        bool load = vec ? (opc & 1) != 0 : opc != 0;
        int scale = vec && (opc & 2) != 0 ? 4 : size;
        if (vec && (opc & 2) != 0 && size != 0) return false;
        if (!vec && opc == 3 && size >= 2) return false;
        if (!emit) return true;
        long? writeBack = null;
        if (((w >> 24) & 1) != 0) BaseToEa(rn, (long)((w >> 10) & 0xFFF) << scale);
        else if (((w >> 21) & 1) != 0)
        {
            // A register offset: UXTW, LSL, SXTW, SXTX, scaled by the access or not
            int rm = (int)(w >> 16) & 31, option = (int)(w >> 13) & 7, shift = ((w >> 12) & 1) != 0 ? scale : 0;
            LdX(rn, sp: true);
            LdX(rm);
            if (option == 2) { E(OpCodes.Conv_U4); E(OpCodes.Conv_U8); }
            else if (option == 6) { E(OpCodes.Conv_I4); E(OpCodes.Conv_I8); }
            if (shift != 0) { I4(shift); E(OpCodes.Shl); }
            E(OpCodes.Add); St(Ea);
        }
        else
        {
            long imm = Sext((w >> 12) & 0x1FF, 9);
            int mode = (int)(w >> 10) & 3;
            BaseToEa(rn, mode == 1 ? 0 : imm);
            if (mode is 1 or 3) writeBack = imm;
        }
        Access(Ea, 1 << scale, !load);
        if (vec)
        {
            if (load) VLoad(scale, rt); else VStore(scale, rt);
        }
        else if (load) { LoadInt(size, signed: opc >= 2, to64: opc == 2); StX(rt); }
        else StoreInt(size, rt);
        if (writeBack is long by) AddToBase(rn, by);
        return true;
    }

    // ---- exclusive, acquire and release, atomic: as for one CPU (with others, they are the interpreter's) ----

    private bool Exclusive(uint w, bool emit)
    {
        if (_shared) return false;
        if (!emit) return true;
        int size = (int)(w >> 30), bytes = 1 << size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        bool load = ((w >> 22) & 1) != 0;
        if (((w >> 23) & 1) != 0)
        {
            if (((w >> 21) & 1) != 0) { Cas(size, rs, rn, rt); return true; }
            // LDAR, STLR
            BaseToEa(rn);
            RequireAligned(Ea, bytes);
            Access(Ea, bytes, !load);
            if (load) { LoadInt(size, false); StX(rt); }
            else StoreInt(size, rt);
            return true;
        }
        BaseToEa(rn);
        RequireAligned(Ea, bytes);
        if (load)
        {
            // LDXR opens the monitor on these bytes, before the access (the interpreter, should it make the access
            // instead, then finds the monitor open as it is to be)
            SAddr(CpuEngine.SExclAddr); Ld(Ea); E(OpCodes.Stind_I8);
            SAddr(CpuEngine.SExclSize); I4(bytes); E(OpCodes.Stind_I4);
            Access(Ea, bytes, false);
            LoadInt(size, false); StX(rt);
            return true;
        }
        // STXR stores if the monitor is open on exactly these bytes, and closes it either way
        Use0(rt);
        Label other = il.DefineLabel(), done = il.DefineLabel();
        SAddr(CpuEngine.SExclAddr); E(OpCodes.Ldind_I8); Ld(Ea); E(OpCodes.Bne_Un, other);
        SAddr(CpuEngine.SExclSize); E(OpCodes.Ldind_I4); I4(bytes); E(OpCodes.Bne_Un, other);
        Access(Ea, bytes, true);
        StoreInt(size, rt);
        I8(0); St(T1); E(OpCodes.Br, done);
        il.MarkLabel(other);
        I8(1); St(T1);
        il.MarkLabel(done);
        SAddr(CpuEngine.SExclAddr); I8(-1); E(OpCodes.Stind_I8);
        Ld(T1); StX(rs);
        return true;
    }

    /// <summary>Pushes the value of the local at the access's width (zero-extended), for comparing.</summary>
    private void Narrow(int size)
    {
        if (size == 3) return;
        E(size switch { 0 => OpCodes.Conv_U1, 1 => OpCodes.Conv_U2, _ => OpCodes.Conv_U4 });
        E(OpCodes.Conv_U8);
    }

    private void Cas(int size, int rs, int rn, int rt)
    {
        int bytes = 1 << size;
        Use0(rs); Use0(rt);
        BaseToEa(rn);
        RequireAligned(Ea, bytes);
        Access(Ea, bytes, true);
        LoadInt(size, false); St(T1);
        Label differs = il.DefineLabel();
        Ld(T1); LdX(rs); Narrow(size); E(OpCodes.Bne_Un, differs);
        StoreInt(size, rt);
        il.MarkLabel(differs);
        Ld(T1); StX(rs); // what was there, also when the compare passed
    }

    private bool Atomic(uint w, bool emit)
    {
        if (_shared) return false;
        if (!emit) return true;
        int size = (int)(w >> 30), bytes = 1 << size, rs = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        if ((w & 0x3FFFFC00) == 0x38BFC000)
        {
            // LDAPR: a load-acquire
            BaseToEa(rn);
            RequireAligned(Ea, bytes);
            Access(Ea, bytes, false);
            LoadInt(size, false); StX(rt);
            return true;
        }
        int op = ((w >> 15) & 1) != 0 ? 8 : (int)(w >> 12) & 7;
        Use0(rs);
        BaseToEa(rn);
        RequireAligned(Ea, bytes);
        Access(Ea, bytes, true);
        LoadInt(size, false); St(T1);
        switch (op)
        {
            case 0: Ld(T1); LdX(rs); E(OpCodes.Add); St(T2); break;
            case 1: Ld(T1); LdX(rs); E(OpCodes.Not); E(OpCodes.And); St(T2); break;
            case 2: Ld(T1); LdX(rs); E(OpCodes.Xor); St(T2); break;
            case 3: Ld(T1); LdX(rs); E(OpCodes.Or); St(T2); break;
            case 8: LdX(rs); St(T2); break;
            default:
                {
                    // The larger or the smaller of the two at the access's width: what is there, unless the register wins
                    bool signed = op is 4 or 5;
                    LdX(rs); St(T2);
                    Label keep = il.DefineLabel();
                    Width(T1); Width(T2);
                    E(op switch { 4 => OpCodes.Ble, 5 => OpCodes.Bge, 6 => OpCodes.Ble_Un, _ => OpCodes.Bge_Un }, keep);
                    Ld(T1); St(T2);
                    il.MarkLabel(keep);

                    void Width(LocalBuilder l)
                    {
                        Ld(l);
                        if (size == 3) return;
                        if (signed) { E(size switch { 0 => OpCodes.Conv_I1, 1 => OpCodes.Conv_I2, _ => OpCodes.Conv_I4 }); E(OpCodes.Conv_I8); }
                        else Narrow(size);
                    }
                    break;
                }
        }
        StoreInt(size, () => Ld(T2));
        Ld(T1); StX(rt);
        return true;
    }

    // ---- AdvSIMD structures (LD1.. LD4, ST1.. ST4, LD1R), element by element where they are not whole registers ----

    private bool Struct(uint w, bool emit)
    {
        bool q = ((w >> 30) & 1) != 0, load = ((w >> 22) & 1) != 0, post = ((w >> 23) & 1) != 0;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rt = (int)w & 31;
        if ((w & 0xBF000000) == 0x0D000000)
        {
            // One element of up to four registers, or LD1R
            int opcode = (int)(w >> 13) & 7, s = (int)(w >> 12) & 1, size = (int)(w >> 10) & 3;
            if (!post && rm != 0) return false;
            int regs = ((opcode & 1) << 1 | (int)(w >> 21) & 1) + 1;
            int scale, index = 0;
            bool replicate = false;
            switch (opcode >> 1)
            {
                case 0: scale = 0; index = (q ? 8 : 0) | s << 2 | size; break;
                case 1 when (size & 1) == 0: scale = 1; index = (q ? 4 : 0) | s << 1 | size >> 1; break;
                case 2 when size == 0: scale = 2; index = (q ? 2 : 0) | s; break;
                case 2 when size == 1 && s == 0: scale = 3; index = q ? 1 : 0; break;
                case 3 when load && s == 0 && regs == 1: scale = size; replicate = true; break;
                default: return false;
            }
            if (!emit) return true;
            BaseToEa(rn);
            Access(Ea, regs << scale, !load);
            if (replicate)
            {
                LoadInt(scale, false);
                if (scale < 3) { I8(scale switch { 0 => 0x0101010101010101, 1 => 0x0001000100010001, _ => 0x0000000100000001 }); E(OpCodes.Mul); }
                St(T1);
                RAddr(Vreg(rt)); Ld(T1); E(OpCodes.Stind_I8);
                RAddr(Vreg(rt) + 8); if (q) Ld(T1); else I8(0); E(OpCodes.Stind_I8);
            }
            else
            {
                for (int r = 0; r < regs; r++)
                {
                    int element = Vreg(rt + r) + (index << scale);
                    if (load) { RAddr(element); LoadInt(scale, false, at: r << scale); Elem(scale); }
                    else StoreInt(scale, () => { RAddr(element); LdElem(scale); }, r << scale);
                }
            }
            if (post)
            {
                if (rm == 31) AddToBase(rn, regs << scale);
                else { LdX(rn, sp: true); LdX(rm); E(OpCodes.Add); StX(rn, sp: true); }
            }
            return true;
        }
        // Whole registers one after the other (LD1, ST1) or their elements in turn (LD2.. ST4)
        if ((w & 0xBF800000) != 0x0C000000 && (w & 0xBFA00000) != 0x0C800000) return false;
        if ((w & 0xBF800000) == 0x0C000000 && ((w >> 16) & 0x3F) != 0) return false;
        int count, sz = (int)(w >> 10) & 3;
        bool inTurn = false;
        switch ((w >> 12) & 15)
        {
            case 7: count = 1; break;
            case 10: count = 2; break;
            case 6: count = 3; break;
            case 2: count = 4; break;
            case 8: count = 2; inTurn = true; break;
            case 4: count = 3; inTurn = true; break;
            case 0: count = 4; inTurn = true; break;
            default: return false;
        }
        if (inTurn && sz == 3 && !q) return false;
        if (!emit) return true;
        int each = q ? 16 : 8, total = count * each;
        BaseToEa(rn);
        Access(Ea, total, !load);
        if (!inTurn)
        {
            for (int i = 0; i < count; i++)
                if (load) VLoad(q ? 4 : 3, rt + i, i * each); else VStore(q ? 4 : 3, rt + i, i * each);
        }
        else
        {
            int elements = each >> sz;
            for (int e = 0; e < elements; e++)
                for (int r = 0; r < count; r++)
                {
                    int inMemory = (e * count + r) << sz, inRegister = Vreg(rt + r) + (e << sz);
                    if (load) { RAddr(inRegister); LoadInt(sz, false, at: inMemory); Elem(sz); }
                    else StoreInt(sz, () => { RAddr(inRegister); LdElem(sz); }, inMemory);
                }
            if (load && !q) for (int r = 0; r < count; r++) { RAddr(Vreg(rt + r) + 8); I8(0); E(OpCodes.Stind_I8); }
        }
        if (post)
        {
            if (rm == 31) AddToBase(rn, total);
            else { LdX(rn, sp: true); LdX(rm); E(OpCodes.Add); StX(rn, sp: true); }
        }
        return true;

        // An element of a register: stored from the 64 bits on the stack (under its address), or pushed as 64 bits
        void Elem(int scale)
        {
            if (scale < 3) E(OpCodes.Conv_U4);
            E(scale switch { 0 => OpCodes.Stind_I1, 1 => OpCodes.Stind_I2, 2 => OpCodes.Stind_I4, _ => OpCodes.Stind_I8 });
        }
        void LdElem(int scale)
        {
            E(scale switch { 0 => OpCodes.Ldind_U1, 1 => OpCodes.Ldind_U2, 2 => OpCodes.Ldind_U4, _ => OpCodes.Ldind_I8 });
            if (scale < 3) E(OpCodes.Conv_U8);
        }
    }
}

using System.Numerics;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Native;

internal sealed partial class X64Compiler
{
    // ---- Registers that stay in memory ----
    //
    // The CIL backend's register homes (FunctionCompiler.Homes, whose reasoning and check this follows): kwemu's
    // functions load every guest register they use from the register file into a local at the entry and store those
    // they write at the exits (and around calls). A local that mirrors memory that way, at a parameter's address plus a
    // constant, gets no frame slot: its "home" stands for it, addressed as [membase + the parameter's view + offset],
    // which is as cheap as a frame slot, and the loads and stores between the two are left out. A chained entry (kwemu
    // chains a block to the next one tens of times per entry) then costs no copying.
    //
    // The check follows two facts per candidate through the function as written: whether its local holds what memory
    // will hold ("local") and whether memory holds it ("memory"). A local.get needs the first; a call and every way out
    // need the second. Accesses through the same parameter that overlap a home disqualify it; what the check cannot
    // see is promised by kwemu (nothing else accesses a home while the function runs, the helpers it calls aside).

    private const int MaxHomes = 64, MaxHomeOffset = 4096, HomeSlots = MaxHomeOffset / 8;

    private int[] _homeOf = [];   // per local: -1, or parameter << 16 | offset
    private bool[] _omit = [];    // per instruction: part of a load or store of a local that stays in memory

    /// <summary>Diagnostics: what became of the candidates.</summary>
    internal string HomeDiagnostics { get; private set; } = "no candidates";
    /// <summary>Diagnostics on (tests and tools): <see cref="HomeDiagnostics"/> and <see cref="AllocationDiagnostics"/> are filled in.</summary>
    internal static bool Diagnose { get; set; }

    /// <summary>Statistics: locals that stay in memory.</summary>
    public int RegistersInMemory { get; private set; }

    private bool IsHome(int local) => local < _homeOf.Length && _homeOf[local] >= 0;

    private Mem HomeOf(int local)
    {
        int home = _homeOf[local];
        return new Mem(MemBase, _localReg[_view[home >> 16]], 0, home & 0xFFFF);
    }

    private struct HomeCandidate
    {
        public int Local, Parameter, Offset;
        public bool Shared;
    }

    /// <summary>A load of a candidate from its home or a store of it there: the index of its first instruction.</summary>
    private readonly record struct HomeAccess(int Start, int Home, bool Load);

    private struct CheckFrame
    {
        public byte Kind;
        public bool Branched, HasElse;
        public ulong Local, Memory, ElseLocal, ElseMemory;
    }

    // The plan: the candidates that pass the check (committed once the registers are chosen: a local that gets a
    // machine register keeps its loads and stores, and is not left in memory)
    private HomeCandidate[] _candidates = [];
    private List<HomeAccess> _homeAccesses = [];
    private ulong _keptHomes;

    /// <summary>The candidates that may stay in memory, per parameter: whether any does (its view must get a register).</summary>
    private bool[] PlannedHomeParameters()
    {
        var any = new bool[_nParams];
        for (int h = 0; h < _candidates.Length; h++)
            if ((_keptHomes >> h & 1) != 0) any[_candidates[h].Parameter] = true;
        return any;
    }

    /// <summary>Whether a local is a candidate that passed the check.</summary>
    private bool IsPlannedHome(int local)
    {
        for (int h = 0; h < _candidates.Length; h++)
            if ((_keptHomes >> h & 1) != 0 && _candidates[h].Local == local) return true;
        return false;
    }

    /// <summary>Leaves the planned candidates that got no register in memory.</summary>
    private void CommitHomes()
    {
        for (int h = 0; h < _candidates.Length; h++)
        {
            if ((_keptHomes >> h & 1) == 0) continue;
            ref var c = ref _candidates[h];
            if (_localReg[c.Local] != Reg.None || _view[c.Parameter] < 0 || _localReg[_view[c.Parameter]] == Reg.None)
            {
                _keptHomes &= ~(1UL << h);
                continue;
            }
            _homeOf[c.Local] = c.Parameter << 16 | c.Offset;
        }
        foreach (var access in _homeAccesses)
        {
            if ((_keptHomes >> access.Home & 1) == 0) continue;
            for (int k = 0; k < 4; k++) _omit[access.Start + k] = true;
        }
        RegistersInMemory = BitOperations.PopCount(_keptHomes);
    }

    /// <summary>Chooses the locals that may stay in memory (see <see cref="CommitHomes"/>).</summary>
    private void PlanHomes()
    {
        _homeOf = new int[_nLocals];
        Array.Fill(_homeOf, -1);
        _omit = new bool[_codeCount];
        if (!_options.RegisterHomes) return;

        // 1. The survey: candidates, their loads and stores, the other accesses through a parameter (with the operand
        // stack followed abstractly, to know an access's address), and what each loop assigns
        Span<HomeCandidate> homes = stackalloc HomeCandidate[MaxHomes];
        int count = 0;
        var homeOf = new int[_nLocals];
        Array.Fill(homeOf, -1);
        var accesses = new List<HomeAccess>();
        var touched = new ulong[_nParams * (HomeSlots / 64)];
        var loopWrites = new List<ulong>();
        // Per open block: kind, operand stack height inside, result, and for a loop its ordinal and writes
        var frames = new List<(byte Kind, int Height, bool Result, int Ordinal, ulong Writes)>();
        var tags = new int[16]; // per operand: 1 + p for (i32.wrap_i64 (local.get p)), else 0
        int sp = 0, dead = 0;
        bool reachable = true;

        void Touch(int tag, long offset, int size)
        {
            if (tag <= 0 || offset >= MaxHomeOffset) return;
            int p = tag - 1;
            int last = (int)Math.Min((offset + size - 1) / 8, HomeSlots - 1);
            for (int slot = (int)offset / 8; slot <= last; slot++) touched[p * (HomeSlots / 64) + slot / 64] |= 1UL << (slot % 64);
        }
        void PushTag(int tag)
        {
            if (sp == tags.Length) Array.Resize(ref tags, sp * 2);
            tags[sp++] = tag;
        }
        void Pop(int n) => sp = Math.Max(0, sp - n);

        for (int i = 0; i < _codeCount; i++)
        {
            ref var ins = ref _code[i];
            ushort op = ins.Opcode;
            if (!reachable)
            {
                switch (op)
                {
                    case 0x02 or 0x03 or 0x04:
                        if (op == 0x03) loopWrites.Add(0);
                        dead++;
                        continue;
                    case 0x05 when dead == 0:
                        break;
                    case 0x0B:
                        if (dead == 0) break;
                        dead--;
                        continue;
                    default:
                        continue;
                }
            }
            switch (op)
            {
                case 0x02 or 0x03 or 0x04:
                    {
                        if (op == 0x04) Pop(1);
                        int ordinal = -1;
                        if (op == 0x03)
                        {
                            ordinal = loopWrites.Count;
                            loopWrites.Add(0);
                        }
                        frames.Add(((byte)op, sp, ins.BlockType != -64, ordinal, 0));
                        break;
                    }
                case 0x05:
                    sp = frames[^1].Height;
                    reachable = true;
                    break;
                case 0x0B:
                    {
                        if (frames.Count == 0) break; // the function's end
                        var f = frames[^1];
                        frames.RemoveAt(frames.Count - 1);
                        if (f.Kind == 0x03)
                        {
                            loopWrites[f.Ordinal] = f.Writes;
                            for (int k = frames.Count - 1; k >= 0; k--)
                            {
                                if (frames[k].Kind != 0x03) continue;
                                var outer = frames[k];
                                outer.Writes |= f.Writes;
                                frames[k] = outer;
                                break;
                            }
                        }
                        sp = f.Height;
                        if (f.Result) PushTag(0);
                        reachable = true;
                        break;
                    }
                case 0x00 or 0x0C or 0x0E or 0x0F or 0x13:
                    reachable = false;
                    break;
                case 0x0D: Pop(1); break;
                case 0x11: Pop(5); PushTag(0); break;
                case 0x1A: Pop(1); break;
                case 0x1B or 0x1C: Pop(3); PushTag(0); break;
                case 0x20:
                    {
                        int l = (int)ins.Imm;
                        if (l < _nParams && !_assigned[l] && _localTypes[l] == ValType.I64 && i + 3 < _codeCount && _code[i + 1].Opcode == 0xA7)
                        {
                            ref var third = ref _code[i + 2];
                            ref var fourth = ref _code[i + 3];
                            bool load = third.Opcode == 0x29 && fourth.Opcode == 0x21;
                            bool store = third.Opcode == 0x20 && fourth.Opcode == 0x37;
                            if (load || store)
                            {
                                int local = (int)(load ? fourth.Imm : third.Imm);
                                long offset = load ? third.Imm : fourth.Imm;
                                int h = -2;
                                if (local >= _nParams && _localTypes[local] == ValType.I64)
                                {
                                    h = homeOf[local];
                                    if (h == -1 && load)
                                    {
                                        // The local's first load: from its home, if no other local has that one
                                        h = -2;
                                        if (offset % 8 == 0 && offset <= MaxHomeOffset - 8 && count < MaxHomes)
                                        {
                                            h = count;
                                            for (int other = 0; other < count; other++)
                                            {
                                                if (homes[other].Parameter != l || homes[other].Offset != offset) continue;
                                                homes[other].Shared = true;
                                                h = -2;
                                            }
                                            if (h >= 0) homes[count++] = new HomeCandidate { Local = local, Parameter = l, Offset = (int)offset };
                                        }
                                        homeOf[local] = h;
                                    }
                                }
                                if (h >= 0 && homes[h].Parameter == l && homes[h].Offset == offset)
                                {
                                    accesses.Add(new HomeAccess(i, h, load));
                                    i += 3;
                                    break;
                                }
                                // An ordinary access through the parameter
                                Touch(1 + l, offset, 8);
                                if (load) CountHomeWrite(local);
                                i += 3;
                                break;
                            }
                            PushTag(-1 - l); // the parameter itself: i32.wrap_i64 makes it an address
                            break;
                        }
                        PushTag(0);
                        break;
                    }
                case 0x21:
                    Pop(1);
                    CountHomeWrite((int)ins.Imm);
                    break;
                case 0x22:
                    Pop(1);
                    PushTag(0);
                    CountHomeWrite((int)ins.Imm);
                    break;
                case 0xA7:
                    {
                        int tag = sp > 0 ? tags[sp - 1] : 0;
                        Pop(1);
                        PushTag(tag < 0 ? -tag : 0);
                        break;
                    }
                case >= 0x28 and <= 0x35:
                    Touch(sp > 0 ? tags[sp - 1] : 0, ins.Imm, AccessSize(op));
                    Pop(1);
                    PushTag(0);
                    break;
                case >= 0x36 and <= 0x3E:
                    Touch(sp > 1 ? tags[sp - 2] : 0, ins.Imm, AccessSize(op));
                    Pop(2);
                    break;
                case 0x3F or (>= 0x41 and <= 0x44): PushTag(0); break;
                case 0x45 or 0x50 or 0x67 or 0x68 or 0x69 or 0x79 or 0x7A or 0x7B: Pop(1); PushTag(0); break;
                case (>= 0x46 and <= 0x4F) or (>= 0x51 and <= 0x66): Pop(2); PushTag(0); break;
                case (>= 0x6A and <= 0x78) or (>= 0x7C and <= 0x8A): Pop(2); PushTag(0); break;
                case (>= 0x8B and <= 0x91) or (>= 0x99 and <= 0x9F): Pop(1); PushTag(0); break;
                case (>= 0x92 and <= 0x98) or (>= 0xA0 and <= 0xA6): Pop(2); PushTag(0); break;
                case >= 0xA8 and <= 0xC4: Pop(1); PushTag(0); break;
                default:
                    if (ins.IsSimd)
                    {
                        int sub = ins.SimdOpcode;
                        switch (sub)
                        {
                            case 0x00 or 0x5C or 0x5D:
                                Touch(sp > 0 ? tags[sp - 1] : 0, ins.Imm, SimdInstructions.AccessSize(sub));
                                Pop(1);
                                PushTag(0);
                                break;
                            case 0x0B:
                                Touch(sp > 1 ? tags[sp - 2] : 0, ins.Imm, 16);
                                Pop(2);
                                break;
                            case 0x0C: PushTag(0); break;
                            case 0x12 or 0x1D or 0x4D: Pop(1); PushTag(0); break;
                            case 0x105 or 0x107: Pop(3); PushTag(0); break;
                            default: Pop(2); PushTag(0); break; // shuffle, swizzle, replace_lane and the binary operations
                        }
                    }
                    break;
            }
        }
        if (count == 0) return;

        ulong eligible = 0;
        for (int h = 0; h < count; h++)
        {
            ref var home = ref homes[h];
            int slot = home.Offset / 8;
            bool shared = home.Shared || (touched[home.Parameter * (HomeSlots / 64) + slot / 64] >> (slot % 64) & 1) != 0;
            if (!shared) eligible |= 1UL << h;
        }
        if (Diagnose) HomeDiagnostics = $"{count} candidates, {BitOperations.PopCount(eligible)} not shared";
        if (eligible == 0) return;

        // 2. The check
        ulong failed = CheckHomes(homeOf, accesses, loopWrites);
        _keptHomes = eligible & ~failed;
        if (Diagnose) HomeDiagnostics += $", {BitOperations.PopCount(_keptHomes)} pass the check";
        _candidates = homes[..count].ToArray();
        _homeAccesses = accesses;

        // Loops' writes of candidates (for the check): a local.set or local.tee inside a loop
        void CountHomeWrite(int local)
        {
            if (local >= homeOf.Length || homeOf[local] < 0) return;
            for (int k = frames.Count - 1; k >= 0; k--)
            {
                if (frames[k].Kind != 0x03) continue;
                var f = frames[k];
                f.Writes |= 1UL << homeOf[local];
                frames[k] = f;
                break;
            }
        }
    }

    private static int AccessSize(int opcode) => opcode switch
    {
        0x29 or 0x2B or 0x37 or 0x39 => 8,
        0x28 or 0x2A or 0x34 or 0x35 or 0x36 or 0x38 or 0x3E => 4,
        0x2E or 0x2F or 0x32 or 0x33 or 0x3B or 0x3D => 2,
        _ => 1,
    };

    /// <summary>Follows the candidates through the function as written and returns those that cannot stay in memory.</summary>
    private ulong CheckHomes(int[] homeOf, List<HomeAccess> accesses, List<ulong> loopWrites)
    {
        var frames = new CheckFrame[32];
        int depth = 0, skipDepth = 0, nextAccess = 0, nextLoop = 0;
        ulong local = 0, memory = ulong.MaxValue, failed = 0;
        bool reachable = true;
        for (int i = 0; i < _codeCount; i++)
        {
            ref var ins = ref _code[i];
            if (!reachable)
            {
                switch (ins.Opcode)
                {
                    case 0x02 or 0x03 or 0x04:
                        if (ins.Opcode == 0x03) nextLoop++;
                        skipDepth++;
                        continue;
                    case 0x05 when skipDepth == 0:
                        break;
                    case 0x0B:
                        if (skipDepth == 0) break;
                        skipDepth--;
                        continue;
                    default:
                        continue;
                }
            }
            switch (ins.Opcode)
            {
                case 0x02 or 0x03 or 0x04:
                    if (depth == frames.Length) Array.Resize(ref frames, depth * 2);
                    if (ins.Opcode == 0x03) memory &= ~loopWrites[nextLoop++];
                    frames[depth++] = ins.Opcode switch
                    {
                        0x03 => new CheckFrame { Kind = 0x03, Local = local, Memory = memory },
                        0x04 => new CheckFrame { Kind = 0x04, Local = ulong.MaxValue, Memory = ulong.MaxValue, ElseLocal = local, ElseMemory = memory },
                        _ => new CheckFrame { Kind = 0x02, Local = ulong.MaxValue, Memory = ulong.MaxValue },
                    };
                    break;
                case 0x05:
                    {
                        ref var f = ref frames[depth - 1];
                        if (reachable)
                        {
                            f.Local &= local;
                            f.Memory &= memory;
                            f.Branched = true;
                        }
                        f.HasElse = true;
                        (local, memory, reachable) = (f.ElseLocal, f.ElseMemory, true);
                        break;
                    }
                case 0x0B:
                    {
                        if (depth == 0)
                        {
                            if (reachable) Fail(~memory, i, "end"); // the function's end returns
                            return failed;
                        }
                        ref var f = ref frames[--depth];
                        if (f.Kind == 0x03) break;
                        if (f.Kind == 0x04 && !f.HasElse)
                        {
                            f.Local &= f.ElseLocal;
                            f.Memory &= f.ElseMemory;
                            f.Branched = true;
                        }
                        if (!f.Branched) break;
                        if (reachable)
                        {
                            local &= f.Local;
                            memory &= f.Memory;
                        }
                        else (local, memory, reachable) = (f.Local, f.Memory, true);
                        break;
                    }
                case 0x00:
                    reachable = false;
                    break;
                case 0x0C:
                    Branch((int)ins.Imm);
                    reachable = false;
                    break;
                case 0x0D:
                    Branch((int)ins.Imm);
                    break;
                case 0x0E:
                    foreach (uint target in _tables[(int)ins.Imm2]) Branch((int)target);
                    reachable = false;
                    break;
                case 0x0F or 0x13:
                    Fail(~memory, i, "return");
                    reachable = false;
                    break;
                case 0x11:
                    Fail(~memory, i, "call");
                    local = 0;
                    break;
                case 0x20:
                    {
                        while (nextAccess < accesses.Count && accesses[nextAccess].Start < i) nextAccess++;
                        if (nextAccess < accesses.Count && accesses[nextAccess].Start == i)
                        {
                            var access = accesses[nextAccess++];
                            ulong bit = 1UL << access.Home;
                            if (access.Load) local = (local & ~bit) | (memory & bit);
                            else memory = (memory & ~bit) | (local & bit);
                            i += 3;
                        }
                        else if (ins.Imm < homeOf.Length && homeOf[ins.Imm] is >= 0 and var h)
                        {
                            Fail(~local & (1UL << h), i, "get");
                        }
                        break;
                    }
                case 0x21 or 0x22 when ins.Imm < homeOf.Length && homeOf[ins.Imm] >= 0:
                    {
                        int h = homeOf[ins.Imm];
                        local |= 1UL << h;
                        memory &= ~(1UL << h);
                        break;
                    }
            }
        }
        return ulong.MaxValue; // the code did not end

        void Fail(ulong bits, int at, string why)
        {
            ulong fresh = bits & ~failed;
            failed |= bits;
            if (fresh != 0 && Diagnose) HomeDiagnostics += $"; {fresh:x} at {at} ({why})";
        }

        void Branch(int label)
        {
            if (label >= depth)
            {
                Fail(~memory, -1, "br to function"); // to the function's label: a return
                return;
            }
            ref var f = ref frames[depth - 1 - label];
            if (f.Kind == 0x03) Fail((f.Local & ~local) | (f.Memory & ~memory), -1, $"br to loop (local {f.Local & ~local:x}, memory {f.Memory & ~memory:x})");
            else
            {
                f.Local &= local;
                f.Memory &= memory;
                f.Branched = true;
            }
        }
    }
}

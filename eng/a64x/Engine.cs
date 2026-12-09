using System.Diagnostics;
using System.Runtime.InteropServices;

namespace A64x;

internal sealed class Options
{
    public bool SoftTlb;          // every access goes through an inline software TLB (as kwemu and QEMU's system mode do)
    public bool NoChain;          // leave generated code after every block (for lock-step checks)
    public bool AlwaysSaveFlags;  // store NZCV after every instruction that sets it
    public bool AbiFlags;         // assume NZCV is dead across calls and returns
    public bool CallRet = true;   // a guest call is a host call, so that the host predicts the guest's returns
    public int MaxBlock = 64;     // guest instructions per block at most
    // Guest registers held in host registers, the most wanted first (31 = SP). Nine fit beside the memory base, ten
    // with a software TLB.
    public int[]? Mapped = [31, 0, 1, 8, 9, 19, 20, 2, 10, 21];
}

/// <summary>
/// The run-time half of the prototype: guest memory, the register file, the code cache, the stubs that enter and
/// leave generated code, and the loop that translates blocks on demand and links them.
/// </summary>
internal unsafe sealed partial class Engine
{
    public const int JcSize = 65536, TlbSize = 16384;

    // Offsets from R14, which points 128 bytes into the state so that X0..X30 and SP have 8-bit displacements.
    public const int Bias = 128;
    public static int Reg(int g) => g * 8 - Bias;
    public const int OffPc = 256 - Bias, OffFlags = 264 - Bias, OffBudget = 272 - Bias, OffIrq = 280 - Bias, OffInfo = 288 - Bias,
        OffSpBase = 304 - Bias, OffSpLimit = 312 - Bias;
    public const int OffJcPc = 512 - Bias, OffJcHost = OffJcPc + JcSize * 8;
    public const int OffTlbRTag = OffJcHost + JcSize * 8, OffTlbRAdd = OffTlbRTag + TlbSize * 8;
    public const int OffTlbWTag = OffTlbRAdd + TlbSize * 8, OffTlbWAdd = OffTlbWTag + TlbSize * 8;
    public const int StateSize = OffTlbWAdd + TlbSize * 8 + Bias;

    public const int ExitLink = 1, ExitIndirect = 2, ExitSyscall = 3, ExitBudget = 4, ExitUnsupported = 5, ExitTlbMiss = 6;

    private static readonly int[] s_hostRegs = [Asm.RBX, Asm.RSI, Asm.RDI, Asm.R8, Asm.R9, Asm.R10, Asm.R11, Asm.RBP, Asm.R12, Asm.R13];
    private const int HotSize = 192 << 20, CacheSize = 256 << 20;

    /// <summary>The host register that holds the instruction budget: R15 where no memory base needs it, else R13.</summary>
    public int BudgetReg => Opt.SoftTlb ? Asm.R15 : Asm.R13;
    public int MappedCount => Opt.SoftTlb ? 10 : 9;
    public byte* ColdP;

    public readonly Options Opt;
    public readonly byte* State, S14, Mem;
    public readonly ulong MemSize;
    public readonly int[] Map = new int[32];
    public readonly Asm A = new();
    public readonly Dictionary<ulong, nint> Blocks = [];
    public readonly List<(nint PatchAt, ulong Target)> Sites = [];
    private readonly byte* _code, _codeEnd;
    private readonly delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, int> _enter;
    public byte* ExitCommon, ExitLinkCommon, IndirectMiss, TlbMiss;
    private readonly Translator _translator;

    public long TranslatedInsns, TranslatedBlocks, TranslateTicks, Exits;
    public long CodeBytes => A.P - _code;
    public long ColdBytes => ColdP - _codeEnd;

    public ulong* X => (ulong*)State;
    public ref ulong Pc => ref *(ulong*)(State + 256);
    public ref ushort Flags => ref *(ushort*)(State + 264);
    public ref long Budget => ref *(long*)(State + 272);
    public ref int Info => ref *(int*)(State + 288);

    public Engine(Options opt, ulong memSize)
    {
        Opt = opt;
        MemSize = memSize;
        Mem = (byte*)Map64(memSize, exec: false);
        State = (byte*)Map64(StateSize, exec: false);
        S14 = State + Bias;
        _code = (byte*)Map64(CacheSize, exec: true);
        _codeEnd = _code + HotSize;
        A.P = _code;
        ColdP = _codeEnd;
        Array.Fill(Map, -1);
        for (int i = 0; i < Math.Min(opt.Mapped!.Length, MappedCount); i++) Map[opt.Mapped[i]] = s_hostRegs[i];
        Flags = FlagsImage(0);
        _enter = (delegate* unmanaged[SuppressGCTransition]<byte*, byte*, byte*, int>)EmitStubs();
        _translator = new Translator(this);
    }

    /// <summary>The stored form of NZCV: AH as LAHF gives it after a compare (so CF is the inverse of C), OF in bit 0.</summary>
    public static ushort FlagsImage(int nzcv)
    {
        int n = (nzcv >> 3) & 1, z = (nzcv >> 2) & 1, c = (nzcv >> 1) & 1, v = nzcv & 1;
        return (ushort)((n << 7 | z << 6 | 2 | (c ^ 1)) << 8 | v);
    }

    public int Nzcv
    {
        get { int ah = Flags >> 8; return ((ah >> 7) & 1) << 3 | ((ah >> 6) & 1) << 2 | ((~ah) & 1) << 1 | (Flags & 1); }
    }

    private byte* EmitStubs()
    {
        var a = A;
        // exit_common: EAX = the reason. Guest registers go back to the register file.
        ExitCommon = a.P;
        for (int g = 0; g < 32; g++) if (Map[g] >= 0) a.MovMR(true, Asm.R14, Reg(g), Map[g]);
        a.MovMR(true, Asm.R14, OffBudget, BudgetReg);
        a.MovRM(true, Asm.RSP, Asm.R14, OffSpBase); // whatever guest calls had pushed goes
        a.AluI(Asm.ADD, true, Asm.RSP, 16 + 8);
        a.Pop(Asm.R15); a.Pop(Asm.R14); a.Pop(Asm.R13); a.Pop(Asm.R12); a.Pop(Asm.RBP); a.Pop(Asm.RBX);
        a.Ret();

        ExitLinkCommon = a.P; // EAX = the site
        a.MovMR(false, Asm.R14, OffInfo, Asm.RAX);
        a.MovRI(Asm.RAX, ExitLink);
        a.JmpTo(ExitCommon);

        IndirectMiss = a.P; // RAX = the guest pc
        a.MovMR(true, Asm.R14, OffPc, Asm.RAX);
        a.MovRI(Asm.RAX, ExitIndirect);
        a.JmpTo(ExitCommon);

        TlbMiss = a.P;
        a.MovRI(Asm.RAX, ExitTlbMiss);
        a.JmpTo(ExitCommon);

        byte* enter = a.P; // (RDI = state + bias, RSI = memory base, RDX = code)
        a.Push(Asm.RBX); a.Push(Asm.RBP); a.Push(Asm.R12); a.Push(Asm.R13); a.Push(Asm.R14); a.Push(Asm.R15);
        a.AluI(Asm.SUB, true, Asm.RSP, 8);
        a.MovRR(true, Asm.R14, Asm.RDI);
        a.MovRR(true, Asm.R15, Asm.RSI);
        a.MovRR(true, Asm.RAX, Asm.RDX);
        // The bottom of the stack of guest calls: an entry that no return address matches.
        a.PushImm(-1); a.PushImm(0);
        a.MovMR(true, Asm.R14, OffSpBase, Asm.RSP);
        a.Lea(true, Asm.RCX, Asm.RSP, -(1 << 20));
        a.MovMR(true, Asm.R14, OffSpLimit, Asm.RCX);
        for (int g = 0; g < 32; g++) if (Map[g] >= 0) a.MovRM(true, Map[g], Asm.R14, Reg(g));
        a.MovRM(true, BudgetReg, Asm.R14, OffBudget);
        a.JmpReg(Asm.RAX);
        while (((nint)a.P & 63) != 0) a.Int3();
        return enter;
    }

    public nint GetBlock(ulong pc)
    {
        if (Blocks.TryGetValue(pc, out nint host)) return host;
        if (_codeEnd - A.P < 1 << 16 || _code + CacheSize - ColdP < 1 << 16) throw new InvalidOperationException("code cache full");
        long t0 = Stopwatch.GetTimestamp();
        host = (nint)_translator.Translate(pc);
        TranslateTicks += Stopwatch.GetTimestamp() - t0;
        return host;
    }

    public uint ReadInsn(ulong pc) => pc + 4 <= MemSize ? *(uint*)(Mem + pc) : 0;

    /// <summary>Runs from <see cref="Pc"/> until generated code leaves for a reason other than linking.</summary>
    public int Run()
    {
        nint host = GetBlock(Pc);
        while (true)
        {
            int reason = _enter(S14, Mem, (byte*)host);
            Exits++;
            switch (reason)
            {
                case ExitLink:
                    var (patchAt, target) = Sites[Info];
                    host = GetBlock(target);
                    if (Opt.NoChain) { Pc = target; return reason; }
                    Asm.Patch32((byte*)patchAt, (byte*)host);
                    break;
                case ExitIndirect:
                    host = GetBlock(Pc);
                    if (Opt.NoChain) return reason;
                    long slot = (long)((Pc >> 2) & (JcSize - 1));
                    *(ulong*)(S14 + OffJcPc + slot * 8) = Pc;
                    *(nint*)(S14 + OffJcHost + slot * 8) = host;
                    break;
                default:
                    return reason;
            }
        }
    }

    public void FillTlb(ulong start, ulong end)
    {
        for (ulong page = start >> 12; page <= (end - 1) >> 12; page++)
        {
            long i = (long)(page & (TlbSize - 1));
            *(ulong*)(S14 + OffTlbRTag + i * 8) = page << 12;
            *(ulong*)(S14 + OffTlbWTag + i * 8) = page << 12;
            *(ulong*)(S14 + OffTlbRAdd + i * 8) = (ulong)Mem;
            *(ulong*)(S14 + OffTlbWAdd + i * 8) = (ulong)Mem;
        }
    }

    public void Dispose()
    {
        munmap((nint)Mem, (nuint)MemSize);
        munmap((nint)State, StateSize);
        munmap((nint)_code, CacheSize);
    }

    [LibraryImport("libc")]
    private static partial int munmap(nint addr, nuint length);

    private static nint Map64(ulong size, bool exec)
    {
        const int PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4, MAP_PRIVATE = 2, MAP_ANONYMOUS = 0x20, MAP_NORESERVE = 0x4000;
        nint p = mmap(0, (nuint)size, PROT_READ | PROT_WRITE | (exec ? PROT_EXEC : 0), MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
        if (p == -1) throw new OutOfMemoryException($"mmap of {size} bytes failed");
        return p;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);
}

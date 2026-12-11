using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// Random tests for the translator: instruction words that the engine has translations for, in runs of one to four,
/// each run with random registers, on a memory of random bytes. The same seed gives the same tests, so a run of them
/// can be compared with another run: with Unicorn's, instruction by instruction (eng/a64x --fuzz, which shares this
/// file), or with the digests of a run that Unicorn agreed with (<see cref="GoldenTests"/>).
/// </summary>
internal sealed unsafe class FuzzCases : IGuestPages, IDisposable
{
    public const ulong CodeBase = 0x10000, CodeSize = 0x40000, DataBase = 0x100000, DataSize = 0x20000, MemorySize = 0x200000;
    public const int RegsSize = 800, OffPc = 256, OffNzcv = 264, OffFpcr = 268, OffFpsr = 272, OffTpidr = 280, OffV = 288; // struct kw_regs
    public const uint Udf = 0, Clrex = 0xD503305F;
    /// <summary>Where a CLREX stands in every round, for whoever must close a monitor.</summary>
    public const ulong ClrexAt = CodeBase + CodeSize - 64;

    public readonly byte* Memory = (byte*)NativeMemory.AlignedAlloc((nuint)MemorySize, 4096);
    /// <summary>The registers the engine runs on, and what they were when the test began.</summary>
    public readonly byte* Regs = (byte*)NativeMemory.AlignedAlloc(RegsSize, 16), Start = (byte*)NativeMemory.AlignedAlloc(RegsSize, 16);

    private readonly Random _rng;
    private readonly uint[]? _words;
    private readonly bool _single, _vectorsOnly;
    private readonly CpuBackend _backend;
    private readonly Architecture _host;

    /// <param name="words">Instruction words to draw from; null: random ones.</param>
    /// <param name="single">One instruction a test.</param>
    /// <param name="vectorsOnly">Random words of the FP and SIMD class only.</param>
    /// <param name="backend">What the engines make blocks as; null: the default (NUNKERNEL_CPU_BACKEND).</param>
    /// <param name="host">The instruction set of the code the engines make (<see cref="CpuEngineOptions.HostArchitecture"/>); null: the default.</param>
    public FuzzCases(int seed, uint[]? words = null, bool single = false, bool vectorsOnly = false, CpuBackend? backend = null, Architecture? host = null)
    {
        _rng = new Random(seed); _words = words; _single = single; _vectorsOnly = vectorsOnly; _host = host ?? CpuEngine.DefaultHost;
        _backend = backend ?? new CpuEngineOptions().Backend;
        new Span<byte>(Memory, (int)MemorySize).Clear();
        _rng.NextBytes(new Span<byte>(Memory + DataBase, (int)DataSize));
    }

    // The code may be read and run, the data read and written; everything else is a fault (the engine hands back).
    public byte* ResolveExec(ulong vpage) => vpage << 12 is >= CodeBase and < CodeBase + CodeSize ? Memory + (vpage << 12) : null;

    public byte* ResolveData(ulong vpage, bool write)
    {
        ulong a = vpage << 12;
        if (a is >= DataBase and < DataBase + DataSize) return Memory + a;
        return !write && a is >= CodeBase and < CodeBase + CodeSize ? Memory + a : null;
    }

    /// <summary>An engine for the tests; shared: as for a CPU among several, whose atomic instructions are the host's locked ones.</summary>
    public CpuEngine NewEngine(bool lazyFlags, int[]? mapped = null, bool shared = false) => new(new CpuEngineOptions
    {
        NoChain = true, AlwaysSaveFlags = !lazyFlags, Mapped = mapped, HostArchitecture = _host,
        Peers = shared ? new CpuEnginePeers() : null, Backend = _backend, DecodedPages = DecodedPages ?? new CpuEngineOptions().DecodedPages,
    }, this);

    /// <summary>The engines' <see cref="CpuEngineOptions.DecodedPages"/>; null: the default.</summary>
    public int? DecodedPages { get; init; }

    // ---- what to run ----

    private static readonly ulong[] s_special =
    [
        0, 1, 2, ulong.MaxValue, 0x80000000, 0x7FFFFFFF, 0xFFFFFFFF, 1UL << 63, (1UL << 63) - 1, 0x100000000, 0xFFFF, 0x8000, 63, 64, 31, 32,
    ];

    private static readonly ulong[] s_double =
    [
        0, 1UL << 63, 0x3FF0000000000000, 0xBFF0000000000000, 0x7FF0000000000000, 0xFFF0000000000000, 0x7FF8000000000000, 0xFFF8000000000000,
        0x7FF0000000000001, 0xFFF4000000000000, 1, 0x000FFFFFFFFFFFFF, 0x0010000000000000, 0x7FEFFFFFFFFFFFFF, 0x4000000000000000,
        0x3FE0000000000000, 0x4059000000000000, 0xC059000000000000, 0x41DFFFFFFFC00000, 0x41E0000000000000, 0x43E0000000000000,
        0xC3E0000000000000, 0x43F0000000000000, 0x3FF8000000000000, 0x4004000000000000, 0xC1E0000000000000, 0x3CA0000000000000,
    ];

    private static readonly uint[] s_single =
    [
        0, 0x80000000, 0x3F800000, 0xBF800000, 0x7F800000, 0xFF800000, 0x7FC00000, 0xFFC00000, 0x7F800001, 0xFFA00000, 1, 0x007FFFFF,
        0x00800000, 0x7F7FFFFF, 0x40000000, 0x3F000000, 0x42C80000, 0xC2C80000, 0x4F000000, 0xCF000000, 0x5F000000, 0xDF000000, 0x4F800000,
        0x3FC00000, 0x40200000,
    ];

    private static readonly (uint Template, int Registers)[] s_rare =
    [
        (0x5E000000, 3), (0x5E001000, 3), (0x5E002000, 3), (0x5E003000, 3), (0x5E004000, 3), (0x5E005000, 3), (0x5E006000, 3), // SHA1C.. SHA256SU1
        (0x5E280800, 2), (0x5E281800, 2), (0x5E282800, 2),                                                                     // SHA1H, SHA1SU1, SHA256SU0
        (0x4E284800, 2), (0x4E285800, 2), (0x4E286800, 2), (0x4E287800, 2),                                                    // AESE, AESD, AESMC, AESIMC
        (0x0EE0E000, 3), (0x4EE0E000, 3),                                                                                      // PMULL, PMULL2 of 64 bits
        (0x0D408000, 2), (0x4D40C400, 2), (0x4D008400, 2), (0xD50B7520, 0),                                                    // LD1 of an element, LD1R, ST1; IC IVAU
        (0xD53B4200, 1), (0xD51B4200, 1), (0xD53B4420, 1),                                                                     // MRS and MSR of NZCV, MRS of FPSR
        (0x4E002000, 3), (0x0E002000, 3), (0x4E000000, 3),                                                                     // TBL of two registers, and of one
        (0xCE608000, 3), (0xCE608400, 3), (0xCE608800, 3), (0xCEC08000, 2),                                                    // SHA512H, SHA512H2, SHA512SU1, SHA512SU0
        (0xCE608C00, 3), (0xCE000000, 4), (0xCE200000, 4), (0xCE800000, 5),                                                    // RAX1, EOR3, BCAX, XAR
        (0x1E780000, 2), (0x9E780000, 2), (0x1E790000, 2), (0x9E790000, 2), (0x1E380000, 2), (0x9E390000, 2),                  // FCVTZS, FCVTZU
        (0x1E600000, 2), (0x9E680000, 2), (0x1E710000, 2), (0x5EE1B800, 2), (0x7EE1B800, 2), (0x5EA1B800, 2),                  // FCVTNS, FCVTPS, FCVTMU; in the register
        (0x1E264000, 2), (0x1E664000, 2), (0x1E240000, 2), (0x9E640000, 2), (0x1E650000, 2),                                   // FRINTA, FCVTAS, FCVTAU
        (0x1E028000, 4), (0x1E438000, 4), (0x9E020000, 5), (0x9E430000, 5), (0x9E420000, 5),                                   // SCVTF, UCVTF with a binary point
        (0x4F809000, 3), (0x0F801000, 3), (0x4FC05000, 3), (0x5F809000, 3), (0x5FC01000, 3),                                   // FMUL, FMLA, FMLS by an element
        (0x0D002000, 2), (0x4D402000, 2), (0x0D20A000, 2), (0x4D60A400, 2),                                                    // ST3, LD3, ST4, LD4 of one element
        (0x4E21D800, 2), (0x6E21D800, 2), (0x4EA1B800, 2), (0x6EA1B800, 2), (0x6E21A800, 2), (0x6E218800, 2),                  // SCVTF, UCVTF, FCVTZS, FCVTZU, FCVTNU, FRINTA of vectors
        (0x0EA00C00, 3), (0x4EA02C00, 3), (0x2EA13800, 2), (0x6E202800, 2), (0x6E206800, 2), (0x6E207400, 3),                  // SQADD, SQSUB of 32 bits, SHLL, UADDLP, UADALP, UABD
        (0x4E004000, 3), (0x0E006000, 3), (0x4E60B400, 3), (0x6E60B400, 3), (0x4F40D000, 3), (0x0F40C000, 3),                  // TBL of three and of four registers, SQDMULH, SQRDMULH, and by an element
        (0x7E30D800, 2), (0x7E70D800, 2), (0x6E30F800, 2), (0x6EB0F800, 2), (0x6E30C800, 2),                                   // FADDP of a pair, FMAXV, FMINV, FMAXNMV
        (0x0F0E9C00, 2), (0x4F129400, 2), (0x2F0C8400, 2), (0x6F1B9400, 2), (0x4F3AFC00, 2), (0x6F38FC00, 2), (0x4F3AE400, 2), // SQRSHRN, SQSHRN, SQSHRUN, UQSHRN; FCVTZS, FCVTZU, SCVTF with a binary point
        (0x1E18E800, 2), (0x9E58F400, 2), (0x1E59A000, 2), (0x9E198000, 2),                                                    // FCVTZS, FCVTZU with a binary point, to a general register
    ];

    private ulong Pointer()
    {
        ulong p = DataBase + 0x4000 + (ulong)_rng.NextInt64((long)DataSize - 0x8000);
        return _rng.Next(10) switch { < 6 => p & ~15UL, < 8 => p & ~7UL, _ => p };
    }

    /// <summary>Registers for a test: many of them pointers into the data, small numbers, edge values; FP registers with the values FP has rules for.</summary>
    public void RandomRegisters()
    {
        ulong* x = (ulong*)Regs;
        new Span<byte>(Regs, RegsSize).Clear();
        int style = _rng.Next(4); // some tests with nearly every register a pointer
        for (int i = 0; i < 31; i++)
        {
            int k = _rng.Next(100);
            if (style == 0) k = k < 70 ? 0 : k;
            x[i] = k switch
            {
                < 40 => Pointer(),
                < 55 => (ulong)_rng.Next(256),
                < 62 => (ulong)_rng.Next(-64, 64),
                < 72 => s_special[_rng.Next(s_special.Length)],
                < 80 => (uint)_rng.NextInt64(),
                _ => (ulong)_rng.NextInt64(long.MinValue, long.MaxValue),
            };
        }
        x[31] = Pointer() & ~15UL;
        *(uint*)(Regs + OffNzcv) = (uint)_rng.Next(16) << 28;
        *(ulong*)(Regs + OffTpidr) = (ulong)_rng.NextInt64();
        if (RandomFpcr && (_apart ??= new Random(977)).Next(4) != 0) *(uint*)(Regs + OffFpcr) = (uint)_apart.Next(32) << 22;
        int vstyle = _rng.Next(4);
        for (int i = 0; i < 32; i++)
        {
            ulong* v = (ulong*)(Regs + OffV + 16 * i);
            for (int h = 0; h < 2; h++)
            {
                int k = vstyle == 3 ? _rng.Next(2) : _rng.Next(5);
                v[h] = k switch
                {
                    0 => s_double[_rng.Next(s_double.Length)],
                    1 => s_single[_rng.Next(s_single.Length)] | (ulong)s_single[_rng.Next(s_single.Length)] << 32,
                    2 => BitConverter.DoubleToUInt64Bits((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-40, 70))),
                    3 => BitConverter.SingleToUInt32Bits((float)((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-20, 40))))
                        | (ulong)BitConverter.SingleToUInt32Bits((float)((_rng.NextDouble() - 0.5) * Math.Pow(2, _rng.Next(-20, 40)))) << 32,
                    _ => (ulong)_rng.NextInt64(long.MinValue, long.MaxValue),
                };
            }
        }
    }

    private uint RandomWord(CpuEngine e)
    {
        for (int tries = 0; ; tries++)
        {
            uint w;
            if (_words is not null)
            {
                w = _words[_rng.Next(_words.Length)];
                // The same instruction with other registers, now and then
                int m = _rng.Next(8);
                if ((m & 4) != 0)
                {
                    if ((m & 1) != 0) w ^= (uint)_rng.Next(32);
                    if ((m & 2) != 0) w ^= (uint)_rng.Next(32) << 5;
                    if (m == 7) w ^= (uint)_rng.Next(32) << 16;
                }
            }
            else if (_rng.Next(24) == 0)
            {
                // Instructions that random words rarely are: the crypto extensions, the element forms of LD1
                var (template, registers) = s_rare[_rng.Next(s_rare.Length)];
                w = template | (uint)_rng.Next(32) | (registers == 1 ? 0 : (uint)_rng.Next(32) << 5) | (registers >= 3 ? (uint)_rng.Next(32) << 16 : 0);
                if (registers >= 4) w |= (uint)_rng.Next(registers == 4 ? 32 : 64) << 10; // a fourth register, or six bits of a count
            }
            else if (_rng.Next(40) == 0)
            {
                // LD2.. ST4: of every size, half of them with a post-index (a register's, or the bytes moved)
                w = 0x0C000000 | (uint)_rng.Next(2) << 30 | (uint)_rng.Next(2) << 22 | (uint)_rng.Next(3) << 14 | (uint)_rng.Next(4) << 10
                    | (uint)_rng.Next(32) << 5 | (uint)_rng.Next(32);
                if (_rng.Next(2) == 0) w |= 1u << 23 | (uint)(_rng.Next(3) == 0 ? 31 : _rng.Next(32)) << 16;
            }
            else
            {
                w = (uint)_rng.NextInt64();
                if (_vectorsOnly) w |= 0x0E000000;
            }
            // Hints other than NOP are instructions to Unicorn's CPU (pointer authentication)
            if ((w & 0xFFFFF01F) == 0xD503201F && w != 0xD503201F) continue;
            if (Unpredictable(w)) continue;
            if (AnyWord || e.CanTranslate(w) || (_words is not null && tries > 4)) return w;
        }
    }

    /// <summary>What the architecture leaves open (and Unicorn and kwemu may settle differently), and what Unicorn gets wrong.</summary>
    public static bool Unpredictable(uint w)
    {
        if ((w & 0xFFFFFFE0) == 0xD53B0020) return true; // CTR_EL0 is each CPU's own
        if ((w & 0xFFFFFFE0) is 0xD51B4420 or 0xD51B4400) return true; // MSR of FPSR and FPCR: which bits stay is each CPU's own (EngineTests has kwemu's)
        // Half-precision forms of two registers: Unicorn 2.1 stops the process at those it does not know
        if ((w & 0x9F7E0C00) == 0x0E780800 || (w & 0xDF7E0C00) == 0x5E780800) return true;
        // (and of three: it stops at the ones it has no arithmetic for)
        if ((w & 0x9F60C400) == 0x0E400400 || (w & 0xDF60C400) == 0x5E400400) return true;
        if (((w >> 25) & 5) != 4) return false;
        uint cls = (w >> 28) & 3, rn = (w >> 5) & 31, rt = w & 31, rt2 = (w >> 10) & 31;
        bool vec = ((w >> 26) & 1) != 0, load = ((w >> 22) & 1) != 0;
        if (cls == 2)
        {
            bool writeBack = ((w >> 23) & 1) != 0;
            if (!vec && writeBack && rn != 31 && (rt == rn || rt2 == rn)) return true;
            return load && rt == rt2;
        }
        if (cls == 3 && ((w >> 24) & 1) == 0 && ((w >> 21) & 1) == 0 && ((w >> 10) & 1) != 0) return !vec && rn != 31 && rt == rn;
        // LDSMAX and LDSMIN of less than 64 bits: Unicorn 2.1 compares the register without its sign
        if (cls == 3 && !vec && (w & 0x3F20EC00) == 0x38204000 && w >> 30 != 3) return true;
        if (cls == 0 && !vec && (w & 0x3F000000) == 0x08000000)
        {
            // Exclusive stores with the status in the base or the data register
            uint rs = (w >> 16) & 31;
            if (((w >> 23) & 1) == 0 && !load && (rs == rn || rs == rt) && rs != 31) return true;
        }
        return false;
    }

    public static bool Stores(uint w) => ((w >> 25) & 5) == 4 || (w & 0xFFFFFFE0) == 0xD50B7420;
    public static bool LoadExclusive(uint w) => (w & 0x3FE07C00) == 0x08407C00;

    private int MakeTest(CpuEngine e, uint* at, int room)
    {
        int n = _single || _rng.Next(10) < 7 ? 1 : _rng.Next(2, 5);
        if (!_single && _rng.Next(40) == 0 && room > 8)
        {
            // An exclusive pair: load, change, store, sometimes to another place. (Another size passes in Unicorn
            // and fails in kwemu, whose monitor knows its bytes: not tried.)
            uint size = (uint)_rng.Next(4), rn = (uint)_rng.Next(32), rt = (uint)_rng.Next(31), rs = (uint)_rng.Next(31), rn2 = _rng.Next(8) == 0 ? (uint)_rng.Next(32) : rn;
            at[0] = size << 30 | 0x085F7C00 | (uint)_rng.Next(2) << 15 | rn << 5 | rt;
            at[1] = 0x91000400 | rt << 5 | rt;
            at[2] = size << 30 | 0x08007C00 | rs << 16 | (uint)_rng.Next(2) << 15 | rn2 << 5 | rt;
            at[3] = Udf;
            return 3;
        }
        if (!_single && !_vectorsOnly && _words is null && _rng.Next(6) == 0 && room > 10) return FrameTest(at);
        if (!_single && !_vectorsOnly && _words is null && _rng.Next(8) == 0 && room > 12) return ConstantTest(at);
        n = Math.Min(n, room - 2);
        for (int i = 0; i < n; i++) at[i] = RandomWord(e);
        at[n] = Udf;
        return n;
    }

    /// <summary>
    /// Accesses through a register that the code itself gives its value, as code reaches statics and tables: MOVZ
    /// and MOVK or ADRP, then loads and stores at constant offsets, with the register copied, moved by an
    /// immediate, or given something else in between. (The translator knows such an address when it makes the block.)
    /// </summary>
    private int ConstantTest(uint* at)
    {
        ulong pc = (ulong)((byte*)at - Memory);
        // Somewhere in the data, now and then just before a page's end
        ulong target = DataBase + 0x2000 + (ulong)_rng.Next((int)DataSize - 0x4000) & ~7UL;
        if (_rng.Next(4) == 0) target = (target | 0xFFF) - (ulong)_rng.Next(12);
        uint b = (uint)_rng.Next(31);
        int n = 0;
        if (_rng.Next(3) == 0)
        {
            // ADRP and ADD
            long pages = (long)(target >> 12) - (long)(pc >> 12);
            at[n++] = 0x90000000 | (uint)(pages & 3) << 29 | (uint)(pages >> 2 & 0x7FFFF) << 5 | b;
            at[n++] = 0x91000000 | (uint)(target & 0xFFF) << 10 | b << 5 | b;
        }
        else
        {
            at[n++] = 0xD2A00000 | (uint)(target >> 16 & 0xFFFF) << 5 | b;   // MOVZ, shifted by 16
            at[n++] = 0xF2800000 | (uint)(target & 0xFFFF) << 5 | b;         // MOVK
        }
        int more = _rng.Next(3, 8);
        for (int i = 0; i < more; i++)
        {
            uint rt = (uint)_rng.Next(31), load = (uint)_rng.Next(2), other = (uint)_rng.Next(31), w;
            if (_rng.Next(10) == 0) rt = b; // (a load into the base: its value is not known any more)
            switch (_rng.Next(13))
            {
                case 0: w = 0xF9000000 | load << 22 | (uint)_rng.Next(16) << 10 | b << 5 | rt; break;                     // LDR, STR X
                case 1: w = 0xB9000000 | load << 22 | (uint)_rng.Next(32) << 10 | b << 5 | rt; break;                     // W
                case 2: w = (_rng.Next(2) == 0 ? 0x39000000u : 0x79000000u) | load << 22 | (uint)_rng.Next(64) << 10 | b << 5 | rt; break; // B, H
                case 3: w = 0xF8000000 | load << 22 | ((uint)_rng.Next(-64, 64) & 0x1FF) << 12 | b << 5 | rt; break;      // LDUR, STUR
                case 4: w = (_rng.Next(3) switch { 0 => 0x39800000u, 1 => 0x79C00000u, _ => 0xB9800000u }) | (uint)_rng.Next(16) << 10 | b << 5 | rt; break; // LDRSB, LDRSH to W, LDRSW
                case 5: w = (_rng.Next(2) == 0 ? 0x91000000 : 0xD1000000) | (uint)_rng.Next(40) << 10 | b << 5 | b; break; // the base moves by an immediate
                case 6: w = 0x91000000 | (uint)_rng.Next(64) << 10 | b << 5 | other; b = other; break;                    // another register at a distance
                case 7: w = 0xAA0003E0 | b << 16 | other; b = other; break;                                              // MOV: another register, the same value
                case 8: w = 0xF2800000 | (uint)_rng.Next(3) << 21 | (uint)_rng.Next(0x10000) << 5 | b; break;             // MOVK: another value, known as well
                case 9: w = 0x8B000000 | other << 16 | b << 5 | b; break;                                                // ADD of a register: not known any more
                case 10: w = 0xF8400400 | (uint)_rng.Next(2) << 11 | ((uint)_rng.Next(-4, 4) * 8 & 0x1FF) << 12 | b << 5 | rt; break; // a load with the base written back
                case 11: w = 0xEB00001F | other << 16 | b << 5; break;                                                   // CMP: flags across the accesses
                default: w = 0xF8206800 | load << 22 | other << 16 | b << 5 | rt; break;                                 // LDR, STR with a register as index
            }
            if (Unpredictable(w)) { i--; continue; }
            at[n++] = w;
        }
        at[n] = Udf;
        return n;
    }

    /// <summary>
    /// Accesses as code makes them of a frame or an object: several through one base register at small offsets,
    /// with the register moved and copied in between. (The translator takes them as a group.)
    /// </summary>
    private int FrameTest(uint* at)
    {
        int n = _rng.Next(3, 8);
        uint b = (uint)(_rng.Next(3) == 0 ? 31 : _rng.Next(31));
        for (int i = 0; i < n; i++)
        {
            uint w;
            do
            {
                uint rt = (uint)_rng.Next(31), rt2 = (uint)_rng.Next(31), load = (uint)_rng.Next(2);
                if (_rng.Next(12) == 0) rt = b; // a load into its own base ends the group
                switch (_rng.Next(14))
                {
                    case 0: w = 0xF9000000 | load << 22 | (uint)_rng.Next(24) << 10 | b << 5 | rt; break;                        // LDR, STR X
                    case 1: w = 0xB9000000 | load << 22 | (uint)_rng.Next(48) << 10 | b << 5 | rt; break;                        // W
                    case 2: w = (_rng.Next(2) == 0 ? 0x39000000u : 0x79000000u) | load << 22 | (uint)_rng.Next(64) << 10 | b << 5 | rt; break; // B, H
                    case 3: w = 0xF8000000 | load << 22 | ((uint)_rng.Next(-96, 96) & 0x1FF) << 12 | b << 5 | rt; break;         // LDUR, STUR
                    case 4: w = 0xF8000400 | (uint)_rng.Next(2) << 11 | load << 22 | ((uint)_rng.Next(-8, 8) * 8 & 0x1FF) << 12 | b << 5 | rt; break; // pre, post
                    case 5: w = 0xA9000000 | load << 22 | ((uint)_rng.Next(-12, 12) & 0x7F) << 15 | rt2 << 10 | b << 5 | rt; break; // LDP, STP
                    case 6: w = (_rng.Next(2) == 0 ? 0xA9800000 : 0xA8800000) | load << 22 | ((uint)_rng.Next(-6, 6) & 0x7F) << 15 | rt2 << 10 | b << 5 | rt; break;
                    case 7: w = 0x3D800000 | load << 22 | (uint)_rng.Next(10) << 10 | b << 5 | rt; break;                        // LDR, STR Q
                    case 8: w = 0xFD000000 | load << 22 | (uint)_rng.Next(20) << 10 | b << 5 | rt; break;                        // D
                    case 9: w = 0xAD000000 | load << 22 | ((uint)_rng.Next(-4, 4) & 0x7F) << 15 | rt2 << 10 | b << 5 | rt; break; // LDP, STP Q
                    case 10: w = (_rng.Next(2) == 0 ? 0x91000000 : 0xD1000000) | (uint)_rng.Next(12) * 8 << 10 | b << 5 | b; break; // the base moves
                    case 11:
                        {
                            // another register becomes the base, at a distance
                            uint other = (uint)_rng.Next(31);
                            w = 0x91000000 | (uint)_rng.Next(8) * 8 << 10 | b << 5 | other;
                            b = other;
                            break;
                        }
                    case 12:
                        // ADDS, SUBS of an immediate (CMP, CMN): the base as an operand, any result register, XZR too
                        w = (_rng.Next(2) == 0 ? 0xB1000000 : 0xF1000000) | (uint)_rng.Next(64) << 10 | (_rng.Next(2) == 0 ? b : (uint)_rng.Next(31)) << 5 | (uint)_rng.Next(32);
                        break;
                    default: w = 0xEB00001F | (uint)_rng.Next(31) << 16 | (uint)_rng.Next(31) << 5; break;                       // CMP: flags across the group
                }
            } while (Unpredictable(w));
            at[i] = w;
        }
        at[n] = 0x9A9F17E0 | (uint)_rng.Next(31); // CSET Xd, EQ: the flags are read after the accesses
        at[n + 1] = Udf;
        return n + 1;
    }

    /// <summary>
    /// Fills the code region with tests for a fresh engine, at most max of them: each a run of instructions and an
    /// undefined word, where every translation ends.
    /// </summary>
    public List<(ulong Pc, int Count)> NewRound(CpuEngine e, long max)
    {
        var tests = new List<(ulong Pc, int Count)>();
        uint* code = (uint*)(Memory + CodeBase);
        int slots = (int)(CodeSize / 4) - 16, used = 0;
        code[slots] = Clrex; code[slots + 1] = Udf;
        while (used < slots - 8 && tests.Count < max)
        {
            int n = MakeTest(e, code + used, slots - used);
            tests.Add((CodeBase + (ulong)used * 4, n));
            used += n + 1;
        }
        return tests;
    }

    /// <summary>
    /// Runs one test on new random registers. Returns how the engine came back and how many of the test's
    /// instructions ran as machine code (the rest is the interpreter's: nothing of it has happened); null when the
    /// first instruction has no translation. NZCV is in <see cref="Regs"/> afterwards.
    /// </summary>
    /// <param name="own">Not 0: so many instructions by the engine's own interpreter (CpuEngine.Interpreter.cs), not as a block.</param>
    /// <param name="again">On the registers of the test before (<see cref="Start"/>), not on new ones.</param>
    public (CpuExit Exit, int Ran)? Run(CpuEngine e, ulong pc, int own = 0, bool again = false)
    {
        if (again) Buffer.MemoryCopy(Start, Regs, RegsSize, RegsSize);
        else
        {
            RandomRegisters();
            ((ulong*)Regs)[32] = pc;
            Buffer.MemoryCopy(Regs, Start, RegsSize, RegsSize);
        }
        e.Flags = CpuEngine.FlagsFromNzcv(*(uint*)(Regs + OffNzcv));
        e.Monitor = null;
        const long Budget = 1000;
        if (own > 0)
        {
            long left = Budget;
            CpuExit way = e.InterpretAlone(Regs, ref left, own);
            OwnWay = way;
            // (for a test all of these are: this instruction has not run)
            if (way is CpuExit.Fault or CpuExit.Unsupported or CpuExit.NoBlock or CpuExit.Illegal or CpuExit.Breakpoint or CpuExit.Misaligned) way = CpuExit.HandBack;
            if (way is not (CpuExit.Block or CpuExit.HandBack)) throw new InvalidOperationException($"the engine's interpreter came back with {way} at {((ulong*)Regs)[32]:x}");
            *(uint*)(Regs + OffNzcv) = CpuEngine.NzcvFromFlags(e.Flags);
            return (way, (int)(Budget - left));
        }
        if (e.Translate(pc) != TranslateResult.Native) return null;
        long budget = Budget;
        CpuExit exit = e.Run(Regs, ref budget);
        if (exit == CpuExit.Fault) exit = CpuExit.HandBack; // (for a test both are: this instruction has not run)
        if (exit is not (CpuExit.Block or CpuExit.HandBack)) throw new InvalidOperationException($"the engine came back with {exit} at {((ulong*)Regs)[32]:x}");
        *(uint*)(Regs + OffNzcv) = CpuEngine.NzcvFromFlags(e.Flags);
        return (exit, (int)(Budget - budget));
    }

    /// <summary>
    /// Runs count tests and gives a digest of every <paramref name="chunk"/> of them: of how each came back, of its
    /// registers afterwards, and of the data at the chunk's end.
    /// </summary>
    public CpuBackend Backend => _backend;

    /// <summary>
    /// For the engine's interpreter, which has every instruction: any random word is a test's instruction, not only
    /// one that the engine makes code for.
    /// </summary>
    public bool AnyWord { get; init; }

    /// <summary>
    /// Tests begin with FPCR's rounding mode, FZ, DN and AHP set at random, not all clear. (Drawn apart from
    /// everything else, so that the tests are otherwise the ones they are without.)
    /// </summary>
    public bool RandomFpcr { get; init; }

    private Random? _apart;

    /// <summary>How the engine's interpreter left the last test it ran, as it said it (<see cref="CpuEngine.InterpretAlone"/>).</summary>
    public CpuExit OwnWay { get; private set; }

    /// <param name="own">Each test by the engine's interpreter, not as a block; how it left is digested as it said it.</param>
    public List<string> Digests(long count, int chunk, bool lazyFlags, bool shared = false, bool own = false)
    {
        var digests = new List<string>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        Span<int> how = stackalloc int[2];
        while (done < count)
        {
            using CpuEngine e = NewEngine(lazyFlags, shared: shared);
            foreach (var (pc, n) in NewRound(e, count - done))
            {
                var result = Run(e, pc, own ? n : 0);
                how[0] = result is null ? -1 : own ? (int)OwnWay : (int)result.Value.Exit;
                how[1] = result?.Ran ?? 0;
                hash.AppendData(MemoryMarshal.AsBytes(how));
                if (how[1] > 0) hash.AppendData(new ReadOnlySpan<byte>(Regs, RegsSize));
                if (++done % chunk == 0 || done == count)
                {
                    hash.AppendData(new ReadOnlySpan<byte>(Memory + DataBase, (int)DataSize));
                    digests.Add(Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 8)));
                }
            }
        }
        return digests;
    }

    /// <summary>
    /// Runs count tests twice from the same registers and data: as a block, and by the engine's own interpreter
    /// (CpuEngine.Interpreter.cs). Gives how many tests the interpreter ran as far as the block (in the others the
    /// block handed an instruction back that the interpreter runs, or the interpreter stopped at one that does not
    /// run), and the first of these that it left with other registers or other data than the block; null when
    /// there is none.
    /// </summary>
    public (long Compared, string? Differs) OwnAgainstBlocks(long count)
    {
        byte* data = Memory + DataBase;
        byte* before = (byte*)NativeMemory.Alloc((nuint)DataSize), after = (byte*)NativeMemory.Alloc((nuint)DataSize), regs = (byte*)NativeMemory.Alloc(RegsSize);
        try
        {
            long done = 0, compared = 0;
            while (done < count)
            {
                using CpuEngine e = NewEngine(lazyFlags: false);
                foreach (var (pc, n) in NewRound(e, count - done))
                {
                    done++;
                    Buffer.MemoryCopy(data, before, DataSize, DataSize);
                    if (Run(e, pc) is not var (exit, ran)) continue;
                    Buffer.MemoryCopy(Regs, regs, RegsSize, RegsSize);
                    Buffer.MemoryCopy(data, after, DataSize, DataSize);
                    Buffer.MemoryCopy(before, data, DataSize, DataSize);
                    var (ownExit, ownRan) = Run(e, pc, own: n, again: true)!.Value;
                    if (ownRan == ran)
                    {
                        compared++;
                        // (a block's FP instruction that goes to the interpreter after all may have left a flag in
                        // FPSR, which is nothing the engine's interpreter writes)
                        *(uint*)(Regs + OffFpsr) = *(uint*)(regs + OffFpsr);
                        // (how each came back is its own: a block ends where an access lies in two pages, and the
                        // interpreter goes on to the next instruction, which may be one that does not run)
                        _ = ownExit;
                        string? what = new ReadOnlySpan<byte>(Regs, RegsSize).CommonPrefixLength(new ReadOnlySpan<byte>(regs, RegsSize)) is var at and < RegsSize
                                ? $"left other registers than the block (at byte {at} of the register file: {*(ulong*)(Regs + (at & ~7)):x} for {*(ulong*)(regs + (at & ~7)):x})"
                            : !new ReadOnlySpan<byte>(data, (int)DataSize).SequenceEqual(new ReadOnlySpan<byte>(after, (int)DataSize)) ? "left other data than the block"
                            : null;
                        if (what is not null)
                        {
                            string words = string.Join(' ', Enumerable.Range(0, n).Select(i => (*(uint*)(Memory + pc + (ulong)i * 4)).ToString("x8")));
                            return (compared, $"test {done - 1} at {pc:x} ({words}): after {ran} instructions the engine's interpreter {what}");
                        }
                    }
                    Buffer.MemoryCopy(after, data, DataSize, DataSize);
                }
            }
            return (compared, null);
        }
        finally
        {
            NativeMemory.Free(before); NativeMemory.Free(after); NativeMemory.Free(regs);
        }
    }

    public void Dispose()
    {
        NativeMemory.AlignedFree(Memory); NativeMemory.AlignedFree(Regs); NativeMemory.AlignedFree(Start);
    }
}

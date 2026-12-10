// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;
using ArmSha1 = System.Runtime.Intrinsics.Arm.Sha1;
using ArmSha256 = System.Runtime.Intrinsics.Arm.Sha256;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Pclmulqdq = System.Runtime.Intrinsics.X86.Pclmulqdq;

namespace Nunkernel.GuestCpu;

// The cryptographic extensions (AES, SHA-1, SHA-256, SHA-512, SHA-3's EOR3, RAX1, XAR and BCAX, PMULL and PMUL) and
// CRC32: a helper an instruction, by the host's own instructions where .NET has them (arm64's are A64's: Aes,
// Sha1, Sha256, Crc32; on x64 AES-NI, as the machine code has it, and PCLMULQDQ), else in software after A64's
// pseudocode. SHA-512 has no host instruction in .NET and is in software on every host.
internal sealed unsafe partial class IlTranslator
{
    private const int CoAese = 0, CoAesd = 1, CoAesmc = 2, CoAesimc = 3, CoSha1c = 4, CoSha1p = 5, CoSha1m = 6, CoSha1su0 = 7,
        CoSha256h = 8, CoSha256h2 = 9, CoSha256su1 = 10, CoSha1h = 11, CoSha1su1 = 12, CoSha256su0 = 13,
        CoSha512h = 14, CoSha512h2 = 15, CoSha512su0 = 16, CoSha512su1 = 17, CoRax1 = 18, CoEor3 = 19, CoBcax = 20, CoXar = 21,
        CoPmull8 = 22, CoPmull64 = 23, CoPmul = 24;

    private static readonly MethodInfo s_crypto = typeof(IlTranslator).GetMethod(nameof(CryptoOp), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo s_crc = typeof(IlTranslator).GetMethod(nameof(Crc), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>Which of the cryptographic extensions' instructions a word is, or -1.</summary>
    private static int CryptoOf(uint w)
    {
        if ((w & 0xFFFFCC00) == 0x4E284800) return CoAese + (int)((w >> 12) & 3);
        if ((w & 0xFFE08C00) == 0x5E000000 && ((w >> 12) & 7) != 7) return CoSha1c + (int)((w >> 12) & 7);
        if ((w & 0xFFFFCC00) == 0x5E280800 && ((w >> 12) & 3) != 3) return CoSha1h + (int)((w >> 12) & 3);
        if ((w & 0xFFE0F000) == 0xCE608000) return ((w >> 10) & 3) switch { 0 => CoSha512h, 1 => CoSha512h2, 2 => CoSha512su1, _ => CoRax1 };
        if ((w & 0xFFFFFC00) == 0xCEC08000) return CoSha512su0;
        if ((w & 0xFFE08000) == 0xCE000000) return CoEor3;
        if ((w & 0xFFE08000) == 0xCE200000) return CoBcax;
        if ((w & 0xFFE00000) == 0xCE800000) return CoXar;
        if ((w & 0xBFE0FC00) == 0x2E209C00) return CoPmul;
        if ((w & 0xBF20FC00) == 0x0E20E000 && ((w >> 22) & 3) is 0 or 3) return ((w >> 22) & 3) == 0 ? CoPmull8 : CoPmull64;
        return -1;
    }

    /// <summary>The optional part of the instruction set (<see cref="CpuEngine.IsaAll"/>) that a word of these extensions belongs to, or 0.</summary>
    internal static ulong IsaOfCrypto(uint w) => CryptoOf(w) switch
    {
        >= CoAese and <= CoAesimc => CpuEngine.IsaAes,
        (>= CoSha1c and <= CoSha1su0) or CoSha1h or CoSha1su1 => CpuEngine.IsaSha1,
        (>= CoSha256h and <= CoSha256su1) or CoSha256su0 => CpuEngine.IsaSha2,
        >= CoSha512h and <= CoSha512su1 => CpuEngine.IsaSha512,
        CoRax1 or CoEor3 or CoBcax or CoXar => CpuEngine.IsaSha3,
        CoPmull64 => CpuEngine.IsaPmull,
        _ => 0, // (PMUL and PMULL of bytes are AdvSIMD's own)
    };

    /// <summary>The helper's last argument for the word: the instruction and what else it needs of the word.</summary>
    private static int CryptoHow(uint w, int op)
    {
        // (Q: PMUL's width; PMULL2's upper halves)
        int q = (int)(w >> 30) & 1, extra = op is CoEor3 or CoBcax ? (int)(w >> 10) & 31 : op == CoXar ? (int)(w >> 10) & 63 : q;
        return op | extra << 8;
    }

    /// <summary>For the interpreter: runs the word on the register file if it is one of these instructions.</summary>
    internal static bool CryptoRun(byte* regs, uint w)
    {
        int op = CryptoOf(w);
        if (op < 0) return false;
        CryptoOp(regs, (int)w & 31, (int)(w >> 5) & 31, (int)(w >> 16) & 31, CryptoHow(w, op));
        return true;
    }

    /// <summary>The words of the cryptographic extensions this translator has; with emit, their code.</summary>
    private bool Crypto(uint w, bool emit)
    {
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        int op = CryptoOf(w);
        if (op < 0) return false;
        if (!emit) return true;
        E(OpCodes.Ldarg_0); I4(rd); I4(rn); I4(rm); I4(CryptoHow(w, op));
        Call(s_crypto);
        return true;
    }

    private static void CryptoOp(byte* regs, int d, int n, int m, int how)
    {
        int op = how & 0xFF, extra = how >> 8;
        Vector128<byte>* v = (Vector128<byte>*)(regs + RV);
        Vector128<byte> vd = v[d], vn = v[n], vm = v[m], r;
        switch (op)
        {
            case CoAese or CoAesd:
                if (ArmAes.IsSupported) r = op == CoAese ? ArmAes.Encrypt(vd, vn) : ArmAes.Decrypt(vd, vn);
                else if (X86Aes.IsSupported) r = op == CoAese ? X86Aes.EncryptLast(vd ^ vn, default) : X86Aes.DecryptLast(vd ^ vn, default);
                else r = op == CoAese ? AesSoft.Encrypt(vd ^ vn) : AesSoft.Decrypt(vd ^ vn);
                break;
            case CoAesmc:
                if (ArmAes.IsSupported) r = ArmAes.MixColumns(vn);
                else if (X86Aes.IsSupported) r = X86Aes.Encrypt(X86Aes.DecryptLast(vn, default), default); // (a round's other steps undone, then a round)
                else r = AesSoft.MixColumns(vn, false);
                break;
            case CoAesimc:
                if (ArmAes.IsSupported) r = ArmAes.InverseMixColumns(vn);
                else if (X86Aes.IsSupported) r = X86Aes.InverseMixColumns(vn);
                else r = AesSoft.MixColumns(vn, true);
                break;
            case CoSha1c or CoSha1p or CoSha1m:
                if (ArmSha1.IsSupported)
                {
                    Vector64<uint> e = Vector64.CreateScalar(vn.AsUInt32().ToScalar());
                    r = (op == CoSha1c ? ArmSha1.HashUpdateChoose(vd.AsUInt32(), e, vm.AsUInt32())
                        : op == CoSha1p ? ArmSha1.HashUpdateParity(vd.AsUInt32(), e, vm.AsUInt32())
                        : ArmSha1.HashUpdateMajority(vd.AsUInt32(), e, vm.AsUInt32())).AsByte();
                }
                else r = Sha1Hash(vd.AsUInt32(), vn.AsUInt32().ToScalar(), vm.AsUInt32(), op).AsByte();
                break;
            case CoSha1su0:
                r = ArmSha1.IsSupported ? ArmSha1.ScheduleUpdate0(vd.AsUInt32(), vn.AsUInt32(), vm.AsUInt32()).AsByte()
                    : (Vector128.Create(vd.AsUInt64().GetElement(1), vn.AsUInt64().GetElement(0)).AsByte() ^ vd ^ vm);
                break;
            case CoSha1h:
                r = Vector128.CreateScalar(BitOperations.RotateLeft(vn.AsUInt32().ToScalar(), 30)).AsByte();
                break;
            case CoSha1su1:
                if (ArmSha1.IsSupported) r = ArmSha1.ScheduleUpdate1(vd.AsUInt32(), vn.AsUInt32()).AsByte();
                else
                {
                    Vector128<uint> t = vd.AsUInt32() ^ Vector128.Create(vn.AsUInt32().GetElement(1), vn.AsUInt32().GetElement(2), vn.AsUInt32().GetElement(3), 0u);
                    r = Vector128.Create(BitOperations.RotateLeft(t[0], 1), BitOperations.RotateLeft(t[1], 1), BitOperations.RotateLeft(t[2], 1),
                        BitOperations.RotateLeft(t[3], 1) ^ BitOperations.RotateLeft(t[0], 2)).AsByte();
                }
                break;
            case CoSha256h or CoSha256h2:
                if (ArmSha256.IsSupported)
                    r = (op == CoSha256h ? ArmSha256.HashUpdate1(vd.AsUInt32(), vn.AsUInt32(), vm.AsUInt32())
                        : ArmSha256.HashUpdate2(vd.AsUInt32(), vn.AsUInt32(), vm.AsUInt32())).AsByte();
                else r = op == CoSha256h ? Sha256Hash(vd.AsUInt32(), vn.AsUInt32(), vm.AsUInt32(), true).AsByte() : Sha256Hash(vn.AsUInt32(), vd.AsUInt32(), vm.AsUInt32(), false).AsByte();
                break;
            case CoSha256su0:
                if (ArmSha256.IsSupported) r = ArmSha256.ScheduleUpdate0(vd.AsUInt32(), vn.AsUInt32()).AsByte();
                else
                {
                    Vector128<uint> a = vd.AsUInt32();
                    uint[] t = [a[1], a[2], a[3], vn.AsUInt32()[0]];
                    r = Vector128.Create(S0(t[0]) + a[0], S0(t[1]) + a[1], S0(t[2]) + a[2], S0(t[3]) + a[3]).AsByte();
                    static uint S0(uint x) => BitOperations.RotateRight(x, 7) ^ BitOperations.RotateRight(x, 18) ^ (x >> 3);
                }
                break;
            case CoSha256su1:
                if (ArmSha256.IsSupported) r = ArmSha256.ScheduleUpdate1(vd.AsUInt32(), vn.AsUInt32(), vm.AsUInt32()).AsByte();
                else
                {
                    Vector128<uint> a = vd.AsUInt32(), b = vn.AsUInt32(), c = vm.AsUInt32();
                    uint t0 = b[1], t1 = b[2], t2 = b[3], t3 = c[0];
                    uint r0 = S1(c[2]) + a[0] + t0, r1 = S1(c[3]) + a[1] + t1;
                    uint r2 = S1(r0) + a[2] + t2, r3 = S1(r1) + a[3] + t3;
                    r = Vector128.Create(r0, r1, r2, r3).AsByte();
                    static uint S1(uint x) => BitOperations.RotateRight(x, 17) ^ BitOperations.RotateRight(x, 19) ^ (x >> 10);
                }
                break;
            case CoSha512h:
                {
                    ulong x0 = vn.AsUInt64()[0], x1 = vn.AsUInt64()[1], y0 = vm.AsUInt64()[0], y1 = vm.AsUInt64()[1], w0 = vd.AsUInt64()[0], w1 = vd.AsUInt64()[1];
                    ulong hi = ((y1 & x0) ^ (~y1 & x1)) + Sigma(y1, 14, 18, 41) + w1;
                    ulong tmp = hi + y0;
                    ulong lo = ((tmp & y1) ^ (~tmp & x0)) + Sigma(tmp, 14, 18, 41) + w0;
                    r = Vector128.Create(lo, hi).AsByte();
                    break;
                }
            case CoSha512h2:
                {
                    ulong x0 = vn.AsUInt64()[0], y0 = vm.AsUInt64()[0], y1 = vm.AsUInt64()[1], w0 = vd.AsUInt64()[0], w1 = vd.AsUInt64()[1];
                    ulong hi = ((x0 & y1) ^ (x0 & y0) ^ (y1 & y0)) + Sigma(y0, 28, 34, 39) + w1;
                    ulong lo = ((hi & y0) ^ (hi & y1) ^ (y1 & y0)) + Sigma(hi, 28, 34, 39) + w0;
                    r = Vector128.Create(lo, hi).AsByte();
                    break;
                }
            case CoSha512su0:
                {
                    ulong w0 = vd.AsUInt64()[0], w1 = vd.AsUInt64()[1], x0 = vn.AsUInt64()[0];
                    r = Vector128.Create(w0 + (BitOperations.RotateRight(w1, 1) ^ BitOperations.RotateRight(w1, 8) ^ (w1 >> 7)),
                        w1 + (BitOperations.RotateRight(x0, 1) ^ BitOperations.RotateRight(x0, 8) ^ (x0 >> 7))).AsByte();
                    break;
                }
            case CoSha512su1:
                {
                    ulong x0 = vn.AsUInt64()[0], x1 = vn.AsUInt64()[1], y0 = vm.AsUInt64()[0], y1 = vm.AsUInt64()[1], w0 = vd.AsUInt64()[0], w1 = vd.AsUInt64()[1];
                    r = Vector128.Create(w0 + (BitOperations.RotateRight(x0, 19) ^ BitOperations.RotateRight(x0, 61) ^ (x0 >> 6)) + y0,
                        w1 + (BitOperations.RotateRight(x1, 19) ^ BitOperations.RotateRight(x1, 61) ^ (x1 >> 6)) + y1).AsByte();
                    break;
                }
            case CoRax1:
                {
                    Vector128<ulong> b = vm.AsUInt64();
                    r = (vn.AsUInt64() ^ ((b << 1) | (b >> 63))).AsByte();
                    break;
                }
            case CoEor3: r = vn ^ vm ^ v[extra]; break;
            case CoBcax: r = vn ^ Vector128.AndNot(vm, v[extra]); break;
            case CoXar:
                {
                    Vector128<ulong> t = (vn ^ vm).AsUInt64();
                    r = extra == 0 ? t.AsByte() : ((t >> extra) | (t << (64 - extra))).AsByte();
                    break;
                }
            case CoPmull64:
                {
                    ulong a = vn.AsUInt64()[extra], b = vm.AsUInt64()[extra];
                    if (ArmAes.IsSupported) r = ArmAes.PolynomialMultiplyWideningLower(Vector64.Create(a), Vector64.Create(b)).AsByte();
                    else if (X86Pclmulqdq.IsSupported) r = X86Pclmulqdq.CarrylessMultiply(Vector128.CreateScalar(a), Vector128.CreateScalar(b), 0).AsByte();
                    else
                    {
                        UInt128 p = 0;
                        for (int i = 0; i < 64; i++) if (((b >> i) & 1) != 0) p ^= (UInt128)a << i;
                        r = Vector128.Create((ulong)p, (ulong)(p >> 64)).AsByte();
                    }
                    break;
                }
            case CoPmull8:
                {
                    // Eight bytes of each (Q: the upper eight), their products of sixteen bits
                    Span<ushort> p = stackalloc ushort[8];
                    for (int i = 0; i < 8; i++) p[i] = Clmul8(vn[8 * extra + i], vm[8 * extra + i]);
                    r = Vector128.Create(p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7]).AsByte();
                    break;
                }
            default:
                {
                    // PMUL: the lower byte of each product
                    Span<byte> p = stackalloc byte[16];
                    for (int i = 0; i < 16; i++) p[i] = (byte)Clmul8(vn[i], vm[i]);
                    r = Vector128.Create(p);
                    if (extra == 0) r = Vector128.Create(r.AsUInt64()[0], 0UL).AsByte();
                    break;
                }
        }
        v[d] = r;

        static ulong Sigma(ulong x, int a, int b, int c) => BitOperations.RotateRight(x, a) ^ BitOperations.RotateRight(x, b) ^ BitOperations.RotateRight(x, c);
        static ushort Clmul8(byte a, byte b)
        {
            int p = 0;
            for (int i = 0; i < 8; i++) if (((b >> i) & 1) != 0) p ^= a << i;
            return (ushort)p;
        }
    }

    /// <summary>SHA1C, SHA1P, SHA1M: four rounds on abcd (and e) with the schedule's words, as A64's pseudocode has them.</summary>
    private static Vector128<uint> Sha1Hash(Vector128<uint> abcd, uint e, Vector128<uint> wk, int op)
    {
        uint x0 = abcd[0], x1 = abcd[1], x2 = abcd[2], x3 = abcd[3], y = e;
        for (int i = 0; i < 4; i++)
        {
            uint t = op switch
            {
                CoSha1c => ((x2 ^ x3) & x1) ^ x3,
                CoSha1p => x1 ^ x2 ^ x3,
                _ => (x1 & x2) | ((x1 | x2) & x3),
            };
            y += BitOperations.RotateLeft(x0, 5) + t + wk[i];
            x1 = BitOperations.RotateLeft(x1, 30);
            // (Y:X turned left by 32 bits)
            (y, x3, x2, x1, x0) = (x3, x2, x1, x0, y);
        }
        return Vector128.Create(x0, x1, x2, x3);
    }

    /// <summary>SHA256H (part1: X is abcd, the result) and SHA256H2 (X is efgh... the result Y): four rounds, after A64's pseudocode.</summary>
    private static Vector128<uint> Sha256Hash(Vector128<uint> xIn, Vector128<uint> yIn, Vector128<uint> wk, bool part1)
    {
        Span<uint> x = [xIn[0], xIn[1], xIn[2], xIn[3]], y = [yIn[0], yIn[1], yIn[2], yIn[3]];
        for (int e = 0; e < 4; e++)
        {
            uint chs = ((y[1] ^ y[2]) & y[0]) ^ y[2];
            uint maj = (x[0] & x[1]) | ((x[0] | x[1]) & x[2]);
            uint t = y[3] + (BitOperations.RotateRight(y[0], 6) ^ BitOperations.RotateRight(y[0], 11) ^ BitOperations.RotateRight(y[0], 25)) + chs + wk[e];
            x[3] = t + x[3];
            y[3] = t + (BitOperations.RotateRight(x[0], 2) ^ BitOperations.RotateRight(x[0], 13) ^ BitOperations.RotateRight(x[0], 22)) + maj;
            // (Y:X turned left by 32 bits)
            uint y3 = y[3], x3 = x[3];
            y[3] = y[2]; y[2] = y[1]; y[1] = y[0]; y[0] = x3;
            x[3] = x[2]; x[2] = x[1]; x[1] = x[0]; x[0] = y3;
        }
        Span<uint> r = part1 ? x : y;
        return Vector128.Create(r[0], r[1], r[2], r[3]);
    }

    /// <summary>AES in software, for a host without its instructions.</summary>
    private static class AesSoft
    {
        private static readonly byte[] s_box = MakeBox(), s_inv = Invert(s_box);

        public static Vector128<byte> Encrypt(Vector128<byte> s)
        {
            // SubBytes and ShiftRows (the state by columns: byte r + 4c is row r of column c)
            Span<byte> o = stackalloc byte[16];
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++) o[r + 4 * c] = s_box[s[r + 4 * ((c + r) & 3)]];
            return Vector128.Create((ReadOnlySpan<byte>)o);
        }

        public static Vector128<byte> Decrypt(Vector128<byte> s)
        {
            Span<byte> o = stackalloc byte[16];
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++) o[r + 4 * c] = s_inv[s[r + 4 * ((c - r + 4) & 3)]];
            return Vector128.Create((ReadOnlySpan<byte>)o);
        }

        public static Vector128<byte> MixColumns(Vector128<byte> s, bool inverse)
        {
            Span<byte> o = stackalloc byte[16];
            for (int c = 0; c < 4; c++)
            {
                byte a0 = s[4 * c], a1 = s[4 * c + 1], a2 = s[4 * c + 2], a3 = s[4 * c + 3];
                if (!inverse)
                {
                    o[4 * c] = (byte)(Mul(a0, 2) ^ Mul(a1, 3) ^ a2 ^ a3);
                    o[4 * c + 1] = (byte)(a0 ^ Mul(a1, 2) ^ Mul(a2, 3) ^ a3);
                    o[4 * c + 2] = (byte)(a0 ^ a1 ^ Mul(a2, 2) ^ Mul(a3, 3));
                    o[4 * c + 3] = (byte)(Mul(a0, 3) ^ a1 ^ a2 ^ Mul(a3, 2));
                }
                else
                {
                    o[4 * c] = (byte)(Mul(a0, 14) ^ Mul(a1, 11) ^ Mul(a2, 13) ^ Mul(a3, 9));
                    o[4 * c + 1] = (byte)(Mul(a0, 9) ^ Mul(a1, 14) ^ Mul(a2, 11) ^ Mul(a3, 13));
                    o[4 * c + 2] = (byte)(Mul(a0, 13) ^ Mul(a1, 9) ^ Mul(a2, 14) ^ Mul(a3, 11));
                    o[4 * c + 3] = (byte)(Mul(a0, 11) ^ Mul(a1, 13) ^ Mul(a2, 9) ^ Mul(a3, 14));
                }
            }
            return Vector128.Create((ReadOnlySpan<byte>)o);
        }

        private static int Mul(int a, int b)
        {
            int p = 0;
            for (; b != 0; b >>= 1, a = (a << 1) ^ ((a & 0x80) != 0 ? 0x11B : 0)) if ((b & 1) != 0) p ^= a;
            return p & 0xFF;
        }

        private static byte[] MakeBox()
        {
            // The multiplicative inverse in GF(2^8), then the affine map
            var box = new byte[256];
            for (int x = 0; x < 256; x++)
            {
                int inv = 0;
                for (int y = 1; y < 256 && x != 0; y++) if (Mul(x, y) == 1) { inv = y; break; }
                int b = inv;
                int s = b ^ Rotl(b, 1) ^ Rotl(b, 2) ^ Rotl(b, 3) ^ Rotl(b, 4) ^ 0x63;
                box[x] = (byte)s;
            }
            return box;
            static int Rotl(int v, int k) => ((v << k) | (v >> (8 - k))) & 0xFF;
        }

        private static byte[] Invert(byte[] box)
        {
            var inv = new byte[256];
            for (int i = 0; i < 256; i++) inv[box[i]] = (byte)i;
            return inv;
        }
    }

    // ---- CRC32 ----

    private static readonly uint[] s_crc32Table = MakeCrcTable(0xEDB88320);

    private static uint[] MakeCrcTable(uint poly)
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ poly : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>CRC32B, H, W, X (how: the bytes' size 0 to 3; bit 2: CRC32C, Castagnoli's polynomial) of the accumulator and the value.</summary>
    internal static ulong Crc(ulong acc, ulong value, int how)
    {
        uint crc = (uint)acc;
        int size = how & 3;
        if ((how & 4) != 0)
        {
            // (.NET's own: the host's instruction where it has one, x64's too)
            return size switch
            {
                0 => BitOperations.Crc32C(crc, (byte)value), 1 => BitOperations.Crc32C(crc, (ushort)value),
                2 => BitOperations.Crc32C(crc, (uint)value), _ => BitOperations.Crc32C(crc, value),
            };
        }
        if (ArmCrc32.IsSupported)
            return size switch
            {
                0 => ArmCrc32.ComputeCrc32(crc, (byte)value), 1 => ArmCrc32.ComputeCrc32(crc, (ushort)value),
                2 => ArmCrc32.ComputeCrc32(crc, (uint)value), _ => ArmCrc32.Arm64.ComputeCrc32(crc, value),
            };
        for (int i = 0; i < 1 << size; i++, value >>= 8) crc = s_crc32Table[(crc ^ (byte)value) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>CRC32 and CRC32C: Wd = the CRC of Wn and the low 1, 2, 4 or 8 bytes of Rm.</summary>
    private bool Crc32(uint w, bool emit)
    {
        bool sf = (w >> 31) != 0;
        int size = (int)(w >> 10) & 3;
        if (sf != (size == 3)) return false;
        if (!emit) return true;
        int rm = (int)(w >> 16) & 31, rn = (int)(w >> 5) & 31, rd = (int)w & 31;
        LdW(rn); E(OpCodes.Conv_U8); LdX(rm); I4(size | (int)((w >> 12) & 1) << 2);
        Call(s_crc);
        StR(rd, false);
        return true;
    }

    /// <summary>Whether a word is CRC32 or CRC32C (which the machine code's classification has not).</summary>
    private static bool IsCrc32(uint w) => (w & 0x7FE0E000) == 0x1AC04000;
}

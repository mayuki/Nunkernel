// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
using System.Numerics;

namespace Nunkernel.GuestCpu;

/// <summary>
/// The guest's floating-point arithmetic on the bits of its numbers: every result and every flag as the
/// architecture has them (the Arm ARM's shared pseudocode for floating point, AArch64, without traps), in whatever
/// the host computes with. Halves (in conversions only), singles and doubles; FPCR's rounding mode, FZ, DN and AHP;
/// FPSR's cumulative flags.
/// </summary>
/// <remarks>
/// A number is taken apart into a sign, an integer and a power of two; an operation makes its exact result as an
/// integer of up to 128 bits, a power of two and one bit that says whether anything is left below, and
/// <see cref="Round"/> makes the format's nearest number of it, by the mode, with the flags. Nothing here depends
/// on how the host rounds, or on which NaN it makes.
/// </remarks>
internal static class SoftFloat
{
    // FPSR's flags, and what this uses of FPCR
    public const uint Ioc = 1, Dzc = 2, Ofc = 4, Ufc = 8, Ixc = 16, Idc = 128;
    public const uint Ahp = 1 << 26, Dn = 1 << 25, Fz = 1 << 24;

    // Rounding: FPCR's four, then to the nearest with ties away from zero, and to odd (the last bit set where anything is lost)
    public const int Nearest = 0, Up = 1, Down = 2, Zero = 3, Away = 4, Odd = 5;

    public static int Mode(uint fpcr) => (int)(fpcr >> 22) & 3;

    private enum Kind : byte { Zero, Number, Infinity, Quiet, Signaling }

    /// <summary>A number taken apart: of a <see cref="Kind.Number"/>, the value is M times two to the E.</summary>
    private struct Parts
    {
        public Kind Kind;
        public bool Sign;
        public ulong M;
        public int E;

        public readonly bool IsNaN => Kind >= Kind.Quiet;
    }

    private static int Fraction(int n) => n == 64 ? 52 : n == 32 ? 23 : 10;
    private static int ExpBits(int n) => n == 64 ? 11 : n == 32 ? 8 : 5;
    private static ulong SignBit(int n) => 1UL << (n - 1);

    public static ulong Infinity(bool sign, int n) => (sign ? SignBit(n) : 0) | ((1UL << ExpBits(n)) - 1) << Fraction(n);
    public static ulong MaxNormal(bool sign, int n) => Infinity(sign, n) - 1;
    public static ulong DefaultNaN(int n) => Infinity(false, n) | 1UL << (Fraction(n) - 1);
    private static ulong ZeroOf(bool sign, int n) => sign ? SignBit(n) : 0;
    public static ulong Negated(ulong x, int n) => x ^ SignBit(n);

    private static Parts Unpack(ulong bits, int n, uint fpcr, ref uint fpsr)
    {
        int f = Fraction(n), eb = ExpBits(n);
        Parts p;
        p.Sign = (bits >> (n - 1) & 1) != 0;
        ulong frac = bits & ((1UL << f) - 1);
        int exp = (int)(bits >> f) & ((1 << eb) - 1), bias = (1 << (eb - 1)) - 1;
        p.M = 0; p.E = 0;
        if (exp == 0)
        {
            if (frac == 0) p.Kind = Kind.Zero;
            else if ((fpcr & Fz) != 0 && n != 16)
            {
                // A denormal that FZ takes for zero, which is said
                p.Kind = Kind.Zero;
                fpsr |= Idc;
            }
            else
            {
                p.Kind = Kind.Number;
                p.M = frac;
                p.E = 1 - bias - f;
            }
        }
        else if (exp == (1 << eb) - 1 && !(n == 16 && (fpcr & Ahp) != 0))
        {
            p.Kind = frac == 0 ? Kind.Infinity : (frac >> (f - 1) & 1) != 0 ? Kind.Quiet : Kind.Signaling;
        }
        else
        {
            p.Kind = Kind.Number;
            p.M = frac | 1UL << f;
            p.E = exp - bias - f;
        }
        return p;
    }

    /// <summary>The same number with its integer's highest bit at bit 62.</summary>
    private static void Normalize(ref Parts p)
    {
        int up = BitOperations.LeadingZeroCount(p.M) - 1;
        p.M <<= up;
        p.E -= up;
    }

    /// <summary>A NaN operand as the result: quiet, the default one with DN; a signaling one is an invalid operation.</summary>
    private static ulong NaN(Kind kind, ulong bits, int n, uint fpcr, ref uint fpsr)
    {
        if (kind == Kind.Signaling)
        {
            bits |= 1UL << (Fraction(n) - 1);
            fpsr |= Ioc;
        }
        return (fpcr & Dn) != 0 ? DefaultNaN(n) : bits;
    }

    /// <summary>The NaN that two operands make, if either is one: a signaling one before a quiet one, the first before the second.</summary>
    private static bool NaNs(in Parts a, in Parts b, ulong x, ulong y, int n, uint fpcr, ref uint fpsr, out ulong result)
    {
        result = 0;
        if (a.Kind == Kind.Signaling) result = NaN(a.Kind, x, n, fpcr, ref fpsr);
        else if (b.Kind == Kind.Signaling) result = NaN(b.Kind, y, n, fpcr, ref fpsr);
        else if (a.Kind == Kind.Quiet) result = NaN(a.Kind, x, n, fpcr, ref fpsr);
        else if (b.Kind == Kind.Quiet) result = NaN(b.Kind, y, n, fpcr, ref fpsr);
        else return false;
        return true;
    }

    private static ulong Invalid(int n, ref uint fpsr)
    {
        fpsr |= Ioc;
        return DefaultNaN(n);
    }

    /// <summary>
    /// The format's number for m times two to the e (m not zero; sticky: and something more, less than one of m's
    /// units), by the rounding, with overflow, underflow and inexact said.
    /// </summary>
    private static ulong Round(bool sign, UInt128 m, int e, bool sticky, int n, int rounding, uint fpcr, ref uint fpsr)
    {
        int f = Fraction(n), eb = ExpBits(n), minimum = 2 - (1 << (eb - 1));
        int top = 127 - (int)UInt128.LeadingZeroCount(m), exponent = e + top;
        if ((fpcr & Fz) != 0 && n != 16 && exponent < minimum)
        {
            fpsr |= Ufc;
            return ZeroOf(sign, n);
        }
        int biased = Math.Max(exponent - minimum + 1, 0);
        // The integer of f fraction bits (and the one above them, of a normal number), and what is lost below it
        int down = biased != 0 ? top - f : minimum - f - e;
        ulong mant;
        bool half = false, more = sticky;
        if (down <= 0) mant = (ulong)(m << -down);
        else if (down > 127)
        {
            // (all of it is below the integer: half of a unit or more only where the highest bit is just below)
            mant = 0;
            half = down == 128 && m >> 127 != 0;
            more |= !half || m << 1 != 0;
        }
        else
        {
            mant = (ulong)(m >> down);
            UInt128 lost = m & ((UInt128.One << down) - 1), middle = UInt128.One << (down - 1);
            half = lost >= middle;
            more |= (lost & (middle - 1)) != 0;
        }
        bool inexact = half || more;
        if (biased == 0 && inexact) fpsr |= Ufc;
        bool up, toInfinity;
        switch (rounding)
        {
            case Nearest: up = half && (more || (mant & 1) != 0); toInfinity = true; break;
            case Up: up = inexact && !sign; toInfinity = !sign; break;
            case Down: up = inexact && sign; toInfinity = sign; break;
            case Away: up = half; toInfinity = true; break;
            default: up = false; toInfinity = false; break;
        }
        if (up)
        {
            mant++;
            if (mant == 1UL << f) biased = 1;
            if (mant == 1UL << (f + 1))
            {
                biased++;
                mant >>= 1;
            }
        }
        if (inexact && rounding == Odd) mant |= 1;
        ulong result;
        if (n != 16 || (fpcr & Ahp) == 0)
        {
            if (biased >= (1 << eb) - 1)
            {
                result = toInfinity ? Infinity(sign, n) : MaxNormal(sign, n);
                fpsr |= Ofc;
                inexact = true;
            }
            else result = ZeroOf(sign, n) | (ulong)biased << f | (mant & ((1UL << f) - 1));
        }
        else if (biased >= 1 << eb)
        {
            // (the other form of halves has no infinity: the largest number, and an invalid operation)
            result = ZeroOf(sign, n) | 0x7FFF;
            fpsr |= Ioc;
            inexact = false;
        }
        else result = ZeroOf(sign, n) | (ulong)biased << f | (mant & ((1UL << f) - 1));
        if (inexact) fpsr |= Ixc;
        return result;
    }

    // ---- arithmetic ----

    public static ulong Add(ulong x, ulong y, int n, uint fpcr, ref uint fpsr) => AddSub(x, y, false, n, fpcr, ref fpsr);
    public static ulong Sub(ulong x, ulong y, int n, uint fpcr, ref uint fpsr) => AddSub(x, y, true, n, fpcr, ref fpsr);

    private static ulong AddSub(ulong x, ulong y, bool subtract, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (NaNs(a, b, x, y, n, fpcr, ref fpsr, out ulong nan)) return nan;
        if (subtract) b.Sign = !b.Sign;
        int rounding = Mode(fpcr);
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity, zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero;
        if (infA && infB && a.Sign != b.Sign) return Invalid(n, ref fpsr);
        if (infA) return Infinity(a.Sign, n);
        if (infB) return Infinity(b.Sign, n);
        if (zeroA && zeroB) return ZeroOf(a.Sign == b.Sign ? a.Sign : rounding == Down, n);
        if (zeroA) return Sum(b, default, false, n, rounding, fpcr, ref fpsr);
        if (zeroB) return Sum(a, default, false, n, rounding, fpcr, ref fpsr);
        Normalize(ref a);
        Normalize(ref b);
        return Sum(a, b, true, n, rounding, fpcr, ref fpsr);
    }

    /// <summary>a + b, exactly and then rounded (both: b is a number too, and both have their highest bit at bit 62).</summary>
    private static ulong Sum(Parts a, Parts b, bool both, int n, int rounding, uint fpcr, ref uint fpsr)
    {
        if (!both) return Round(a.Sign, a.M, a.E, false, n, rounding, fpcr, ref fpsr);
        return Sum(a.Sign, a.M, a.E, b.Sign, b.M, b.E, n, rounding, fpcr, ref fpsr);
    }

    /// <summary>
    /// The sum of two numbers, each an integer of less than 2^127 times a power of two, rounded. Where their powers
    /// are far apart, the smaller number's integer must have its highest bit near the top of its range (so that
    /// what is cut from it does not come to matter).
    /// </summary>
    private static ulong Sum(bool signA, UInt128 ma, int ea, bool signB, UInt128 mb, int eb, int n, int rounding, uint fpcr, ref uint fpsr)
    {
        // The one with the larger power moves up to meet the other as far as there is room; then the other moves down
        if (ea < eb)
        {
            (signA, signB) = (signB, signA);
            (ma, mb) = (mb, ma);
            (ea, eb) = (eb, ea);
        }
        int room = (int)UInt128.LeadingZeroCount(ma) - 1, apart = ea - eb, up = Math.Min(room, apart);
        ma <<= up;
        ea -= up;
        bool sticky = false;
        int down = ea - eb;
        if (down > 0)
        {
            if (down > 127)
            {
                sticky = mb != 0;
                mb = 0;
            }
            else
            {
                sticky = (mb & ((UInt128.One << down) - 1)) != 0;
                mb >>= down;
            }
        }
        UInt128 m;
        bool sign;
        if (signA == signB)
        {
            m = ma + mb;
            sign = signA;
        }
        else if (ma > mb)
        {
            // (what was cut from b is taken too: one more from the integer, and something is left below. Something
            // is cut only from a b that is far below a)
            m = ma - mb - (sticky ? UInt128.One : UInt128.Zero);
            sign = signA;
        }
        else
        {
            m = mb - ma;
            sign = signB;
        }
        if (m == 0) return ZeroOf(rounding == Down, n);
        return Round(sign, m, ea, sticky, n, rounding, fpcr, ref fpsr);
    }

    public static ulong Mul(ulong x, ulong y, int n, uint fpcr, ref uint fpsr, bool extended = false)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (NaNs(a, b, x, y, n, fpcr, ref fpsr, out ulong nan)) return nan;
        bool sign = a.Sign != b.Sign;
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity, zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero;
        // (FMULX: infinity times zero is two)
        if ((infA && zeroB) || (zeroA && infB)) return extended ? Two(sign, n) : Invalid(n, ref fpsr);
        if (infA || infB) return Infinity(sign, n);
        if (zeroA || zeroB) return ZeroOf(sign, n);
        return Round(sign, (UInt128)a.M * b.M, a.E + b.E, false, n, Mode(fpcr), fpcr, ref fpsr);
    }

    private static ulong Two(bool sign, int n) => ZeroOf(sign, n) | 1UL << (n - 2);
    private static ulong OneAndAHalf(int n) => (((1UL << (ExpBits(n) - 1)) - 1) << Fraction(n)) | 1UL << (Fraction(n) - 1);

    public static ulong Div(ulong x, ulong y, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (NaNs(a, b, x, y, n, fpcr, ref fpsr, out ulong nan)) return nan;
        bool sign = a.Sign != b.Sign;
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity, zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero;
        if ((infA && infB) || (zeroA && zeroB)) return Invalid(n, ref fpsr);
        if (infA || zeroB)
        {
            if (!infA) fpsr |= Dzc;
            return Infinity(sign, n);
        }
        if (zeroA || infB) return ZeroOf(sign, n);
        Normalize(ref a);
        Normalize(ref b);
        // (62 bits over 62 bits, the dividend 64 higher: a quotient of 64 or 65 bits)
        UInt128 dividend = (UInt128)a.M << 64;
        UInt128 q = dividend / b.M;
        return Round(sign, q, a.E - b.E - 64, q * b.M != dividend, n, Mode(fpcr), fpcr, ref fpsr);
    }

    public static ulong Sqrt(ulong x, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN) return NaN(a.Kind, x, n, fpcr, ref fpsr);
        if (a.Kind == Kind.Zero) return ZeroOf(a.Sign, n);
        if (a.Sign) return Invalid(n, ref fpsr);
        if (a.Kind == Kind.Infinity) return Infinity(false, n);
        Normalize(ref a);
        // An even power, and the integer as high as it goes: its root has 63 or 64 bits
        UInt128 m = (UInt128)a.M << 64;
        int e = a.E - 64;
        if ((e & 1) != 0)
        {
            m <<= 1;
            e--;
        }
        UInt128 root = Root(m);
        return Round(false, root, e >> 1, root * root != m, n, Mode(fpcr), fpcr, ref fpsr);
    }

    /// <summary>The largest integer whose square is not above m (m below 2^128).</summary>
    private static UInt128 Root(UInt128 m)
    {
        if (m == 0) return 0;
        // By halves from the host's own root, which is right to some fifty bits
        UInt128 r = (UInt128)Math.Sqrt((double)m);
        for (int i = 0; i < 4; i++)
        {
            if (r == 0) break;
            r = (r + m / r) >> 1;
        }
        while (r > ulong.MaxValue || r * r > m) r--;
        while (r < ulong.MaxValue && (r + 1) * (r + 1) <= m) r++;
        return r;
    }

    /// <summary>addend + x times y, the product not rounded (FMADD and its kin; FMLA).</summary>
    public static ulong MulAdd(ulong addend, ulong x, ulong y, int n, uint fpcr, ref uint fpsr)
    {
        Parts c = Unpack(addend, n, fpcr, ref fpsr), a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity, zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero;
        bool done = true;
        ulong result = 0;
        if (c.Kind == Kind.Signaling) result = NaN(c.Kind, addend, n, fpcr, ref fpsr);
        else if (a.Kind == Kind.Signaling) result = NaN(a.Kind, x, n, fpcr, ref fpsr);
        else if (b.Kind == Kind.Signaling) result = NaN(b.Kind, y, n, fpcr, ref fpsr);
        else if (c.Kind == Kind.Quiet) result = NaN(c.Kind, addend, n, fpcr, ref fpsr);
        else if (a.Kind == Kind.Quiet) result = NaN(a.Kind, x, n, fpcr, ref fpsr);
        else if (b.Kind == Kind.Quiet) result = NaN(b.Kind, y, n, fpcr, ref fpsr);
        else done = false;
        // (infinity times zero is invalid even beside a quiet NaN to add)
        if (c.Kind == Kind.Quiet && ((infA && zeroB) || (zeroA && infB))) return Invalid(n, ref fpsr);
        if (done) return result;
        int rounding = Mode(fpcr);
        bool infC = c.Kind == Kind.Infinity, zeroC = c.Kind == Kind.Zero, signP = a.Sign != b.Sign, infP = infA || infB, zeroP = zeroA || zeroB;
        if ((infA && zeroB) || (zeroA && infB) || (infC && infP && c.Sign != signP)) return Invalid(n, ref fpsr);
        if (infC) return Infinity(c.Sign, n);
        if (infP) return Infinity(signP, n);
        if (zeroC && zeroP) return ZeroOf(c.Sign == signP ? c.Sign : rounding == Down, n);
        if (zeroP) return Round(c.Sign, c.M, c.E, false, n, rounding, fpcr, ref fpsr);
        Normalize(ref a);
        Normalize(ref b);
        UInt128 product = (UInt128)a.M * b.M; // (124 or 125 bits)
        if (zeroC) return Round(signP, product, a.E + b.E, false, n, rounding, fpcr, ref fpsr);
        Normalize(ref c);
        return Sum(signP, product, a.E + b.E, c.Sign, (UInt128)c.M << 62, c.E - 62, n, rounding, fpcr, ref fpsr);
    }

    /// <summary>FRECPS: two minus x times y, fused. FRSQRTS: three minus x times y, halved.</summary>
    public static ulong Step(ulong x, ulong y, bool rootStep, int n, uint fpcr, ref uint fpsr)
    {
        x ^= SignBit(n);
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (NaNs(a, b, x, y, n, fpcr, ref fpsr, out ulong nan)) return nan;
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity, zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero, sign = a.Sign != b.Sign;
        int rounding = Mode(fpcr);
        if ((infA && zeroB) || (zeroA && infB)) return rootStep ? OneAndAHalf(n) : Two(false, n);
        if (infA || infB) return Infinity(sign, n);
        // The constant, as an integer with its highest bit at bit 124: two, or three; the root's step is half the sum
        UInt128 constant = rootStep ? (UInt128)3 << 123 : UInt128.One << 124;
        const int ce = -123;
        int halve = rootStep ? 1 : 0;
        if (zeroA || zeroB) return Round(false, constant, ce - halve, false, n, rounding, fpcr, ref fpsr);
        Normalize(ref a);
        Normalize(ref b);
        return Sum(sign, (UInt128)a.M * b.M, a.E + b.E - halve, false, constant, ce - halve, n, rounding, fpcr, ref fpsr);
    }

    // ---- comparing ----

    /// <summary>NZCV of x compared with y (N 8, Z 4, C 2, V 1); signaling: any NaN is an invalid operation, not only a signaling one.</summary>
    public static uint Compare(ulong x, ulong y, bool signaling, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (a.IsNaN || b.IsNaN)
        {
            if (signaling || a.Kind == Kind.Signaling || b.Kind == Kind.Signaling) fpsr |= Ioc;
            return 3;
        }
        int order = Order(a, b);
        return order == 0 ? 6u : order < 0 ? 8u : 2u;
    }

    /// <summary>-1, 0, 1 as a is below, equal to or above b (neither a NaN).</summary>
    private static int Order(in Parts a, in Parts b)
    {
        bool zeroA = a.Kind == Kind.Zero, zeroB = b.Kind == Kind.Zero;
        if (zeroA && zeroB) return 0;
        if (zeroA) return b.Sign ? 1 : -1;
        if (zeroB) return a.Sign ? -1 : 1;
        if (a.Sign != b.Sign) return a.Sign ? -1 : 1;
        int magnitude = Magnitude(a, b);
        return a.Sign ? -magnitude : magnitude;
    }

    private static int Magnitude(in Parts a, in Parts b)
    {
        bool infA = a.Kind == Kind.Infinity, infB = b.Kind == Kind.Infinity;
        if (infA || infB) return infA == infB ? 0 : infA ? 1 : -1;
        Parts p = a, q = b;
        Normalize(ref p);
        Normalize(ref q);
        return p.E != q.E ? p.E.CompareTo(q.E) : p.M.CompareTo(q.M);
    }

    /// <summary>
    /// FCMEQ, FCMGE, FCMGT and the absolute FACGE, FACGT (how 0 to 4): whether it holds. A signaling NaN is an
    /// invalid operation, and for the ordered ones any NaN is.
    /// </summary>
    public static bool Holds(ulong x, ulong y, int how, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (a.IsNaN || b.IsNaN)
        {
            if (how != 0 || a.Kind == Kind.Signaling || b.Kind == Kind.Signaling) fpsr |= Ioc;
            return false;
        }
        if (how >= 3) a.Sign = b.Sign = false;
        int order = Order(a, b);
        return how switch { 0 => order == 0, 1 or 3 => order >= 0, _ => order > 0 };
    }

    /// <summary>FMAX, FMIN, and with number: FMAXNM, FMINNM, which take a number before a quiet NaN.</summary>
    public static ulong MinMax(ulong x, ulong y, bool min, bool number, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr), b = Unpack(y, n, fpcr, ref fpsr);
        if (number)
        {
            // (a quiet NaN beside a number is the infinity that loses)
            if (a.Kind == Kind.Quiet && !b.IsNaN)
            {
                x = Infinity(!min, n);
                a = Unpack(x, n, fpcr, ref fpsr);
            }
            else if (b.Kind == Kind.Quiet && !a.IsNaN)
            {
                y = Infinity(!min, n);
                b = Unpack(y, n, fpcr, ref fpsr);
            }
        }
        if (NaNs(a, b, x, y, n, fpcr, ref fpsr, out ulong nan)) return nan;
        int order = Order(a, b);
        if (order == 0 && a.Kind == Kind.Zero) return ZeroOf(min ? a.Sign || b.Sign : a.Sign && b.Sign, n);
        Parts r = order == 0 || (order > 0) != min ? a : b;
        if (r.Kind == Kind.Infinity) return Infinity(r.Sign, n);
        if (r.Kind == Kind.Zero) return ZeroOf(r.Sign, n);
        return Round(r.Sign, r.M, r.E, false, n, Mode(fpcr), fpcr, ref fpsr);
    }

    // ---- to integers and back ----

    /// <summary>
    /// The number as an integer in its own format (FRINT): by the rounding; exact: what is lost is said (FRINTX).
    /// </summary>
    public static ulong RoundToIntegral(ulong x, int rounding, bool exact, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN) return NaN(a.Kind, x, n, fpcr, ref fpsr);
        if (a.Kind == Kind.Infinity) return Infinity(a.Sign, n);
        if (a.Kind == Kind.Zero) return ZeroOf(a.Sign, n);
        if (a.E >= 0) return x; // (an integer already)
        UInt128 whole = Whole(a.M, a.E, a.Sign, rounding, out bool inexact);
        if (inexact && exact) fpsr |= Ixc;
        if (whole == 0) return ZeroOf(a.Sign, n);
        return Round(a.Sign, whole, 0, false, n, Zero, fpcr, ref fpsr);
    }

    /// <summary>The integer nearest m times two to the e (of a number of the sign) by the rounding: its magnitude.</summary>
    private static UInt128 Whole(UInt128 m, int e, bool sign, int rounding, out bool inexact)
    {
        inexact = false;
        if (e >= 0) return e > 70 ? UInt128.MaxValue : m << e; // (m is below 2^54)
        int down = -e;
        UInt128 whole, lost, middle;
        if (down > 127)
        {
            whole = 0;
            inexact = m != 0;
            // (less than a half)
            return rounding switch { Up => !sign && inexact ? UInt128.One : 0, Down => sign && inexact ? UInt128.One : 0, _ => 0 };
        }
        whole = m >> down;
        lost = m & ((UInt128.One << down) - 1);
        middle = UInt128.One << (down - 1);
        inexact = lost != 0;
        bool up = rounding switch
        {
            Nearest => lost > middle || (lost == middle && (whole & 1) != 0),
            Up => inexact && !sign,
            Down => inexact && sign,
            Away => lost >= middle,
            _ => false,
        };
        return up ? whole + 1 : whole;
    }

    /// <summary>
    /// The number times two to the fraction bits as an integer of bits bits (FCVT to integer, and to fixed point):
    /// by the rounding, the range's end where it does not fit, zero for a NaN, both of which are invalid operations.
    /// </summary>
    public static ulong ToFixed(ulong x, int n, int bits, int fractionBits, bool unsigned, int rounding, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN)
        {
            fpsr |= Ioc;
            return 0;
        }
        ulong most = unsigned ? (bits == 64 ? ulong.MaxValue : (1UL << bits) - 1) : (1UL << (bits - 1)) - 1;
        ulong least = unsigned ? 0 : 1UL << (bits - 1); // (its magnitude)
        ulong mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        if (a.Kind == Kind.Zero) return 0;
        if (a.Kind == Kind.Infinity)
        {
            fpsr |= Ioc;
            return a.Sign ? (unsigned ? 0 : least) & mask : most;
        }
        UInt128 whole = Whole(a.M, a.E + fractionBits, a.Sign, rounding, out bool inexact);
        if (!a.Sign ? whole > most : whole > least)
        {
            fpsr |= Ioc;
            return a.Sign ? (unsigned ? 0 : least) & mask : most;
        }
        if (inexact) fpsr |= Ixc;
        ulong v = (ulong)whole;
        return (a.Sign ? 0 - v : v) & mask;
    }

    /// <summary>An integer of bits bits, with fraction bits, as a number of the format (SCVTF, UCVTF).</summary>
    public static ulong FromFixed(ulong value, int bits, int fractionBits, bool unsigned, int n, uint fpcr, ref uint fpsr)
    {
        if (bits < 64) value = unsigned ? value & ((1UL << bits) - 1) : (ulong)((long)(value << (64 - bits)) >> (64 - bits));
        bool sign = !unsigned && (long)value < 0;
        ulong magnitude = sign ? 0 - value : value;
        if (magnitude == 0) return 0;
        return Round(sign, magnitude, -fractionBits, false, n, Mode(fpcr), fpcr, ref fpsr);
    }

    /// <summary>A number of one format in another (FCVT; rounding: FPCR's, or to odd for FCVTXN).</summary>
    public static ulong Convert(ulong x, int from, int to, int rounding, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, from, fpcr, ref fpsr);
        bool otherHalves = (fpcr & Ahp) != 0;
        if (a.IsNaN)
        {
            ulong result;
            if (to == 16 && otherHalves) result = ZeroOf(a.Sign, to);
            else if ((fpcr & Dn) != 0) result = DefaultNaN(to);
            else
            {
                // The sign, quiet, and as many of the fraction's bits below its highest as the format has, from the top
                int ff = Fraction(from), ft = Fraction(to);
                ulong payload = x & ((1UL << (ff - 1)) - 1);
                payload = ft >= ff ? payload << (ft - ff) : payload >> (ff - ft);
                result = ZeroOf(a.Sign, to) | DefaultNaN(to) | payload;
            }
            if (a.Kind == Kind.Signaling || (to == 16 && otherHalves)) fpsr |= Ioc;
            return result;
        }
        if (a.Kind == Kind.Infinity)
        {
            if (to == 16 && otherHalves)
            {
                fpsr |= Ioc;
                return ZeroOf(a.Sign, to) | 0x7FFF;
            }
            return Infinity(a.Sign, to);
        }
        if (a.Kind == Kind.Zero) return ZeroOf(a.Sign, to);
        return Round(a.Sign, a.M, a.E, false, to, rounding, fpcr, ref fpsr);
    }

    // ---- estimates ----

    private static int RecipEstimate(int a)
    {
        a = a * 2 + 1;
        int b = (1 << 19) / a;
        return (b + 1) / 2;
    }

    private static int RecipSqrtEstimate(int a)
    {
        if (a < 256) a = a * 2 + 1;
        else a = ((a >> 1 << 1) + 1) * 2;
        int b = 512;
        while ((long)a * (b + 1) * (b + 1) < 1L << 28) b++;
        return (b + 1) / 2;
    }

    /// <summary>FRECPE: an estimate of one over the number, of eight bits.</summary>
    public static ulong RecipEstimate(ulong x, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN) return NaN(a.Kind, x, n, fpcr, ref fpsr);
        if (a.Kind == Kind.Infinity) return ZeroOf(a.Sign, n);
        if (a.Kind == Kind.Zero)
        {
            fpsr |= Dzc;
            return Infinity(a.Sign, n);
        }
        int f = Fraction(n), eb = ExpBits(n);
        ulong fraction = (x & ((1UL << f) - 1)) << (52 - f);
        int exp = (int)(x >> f) & ((1 << eb) - 1);
        // (below a quarter of the smallest normal number the result does not fit)
        if (exp == 0 && (fraction >> 50) == 0)
        {
            int rounding = Mode(fpcr);
            bool toInfinity = rounding == Nearest || (rounding == Up && !a.Sign) || (rounding == Down && a.Sign);
            fpsr |= Ofc | Ixc;
            return toInfinity ? Infinity(a.Sign, n) : MaxNormal(a.Sign, n);
        }
        if ((fpcr & Fz) != 0 && exp >= (1 << eb) - 3)
        {
            fpsr |= Ufc;
            return ZeroOf(a.Sign, n);
        }
        if (exp == 0)
        {
            if ((fraction >> 51 & 1) == 0)
            {
                exp = -1;
                fraction = fraction << 2 & ((1UL << 52) - 1);
            }
            else fraction = fraction << 1 & ((1UL << 52) - 1);
        }
        int scaled = 0x100 | (int)(fraction >> 44);
        int resultExp = (1 << eb) - 3 - exp;
        ulong estimate = (ulong)RecipEstimate(scaled) & 0xFF;
        fraction = estimate << 44;
        if (resultExp == 0) fraction = 1UL << 51 | fraction >> 1;
        else if (resultExp == -1)
        {
            fraction = 1UL << 50 | fraction >> 2;
            resultExp = 0;
        }
        return ZeroOf(a.Sign, n) | (ulong)resultExp << f | fraction >> (52 - f);
    }

    /// <summary>FRSQRTE: an estimate of one over the number's root.</summary>
    public static ulong RecipSqrtEstimate(ulong x, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN) return NaN(a.Kind, x, n, fpcr, ref fpsr);
        if (a.Kind == Kind.Zero)
        {
            fpsr |= Dzc;
            return Infinity(a.Sign, n);
        }
        if (a.Sign) return Invalid(n, ref fpsr);
        if (a.Kind == Kind.Infinity) return 0;
        int f = Fraction(n), eb = ExpBits(n);
        ulong fraction = (x & ((1UL << f) - 1)) << (52 - f);
        int exp = (int)(x >> f) & ((1 << eb) - 1);
        if (exp == 0)
        {
            while ((fraction >> 51 & 1) == 0)
            {
                fraction <<= 1;
                exp--;
            }
            fraction = fraction << 1 & ((1UL << 52) - 1);
        }
        int scaled = (exp & 1) == 0 ? 0x100 | (int)(fraction >> 44) : 0x80 | (int)(fraction >> 45);
        int resultExp = (3 * ((1 << (eb - 1)) - 1) - 1 - exp) / 2;
        ulong estimate = (ulong)RecipSqrtEstimate(scaled) & 0xFF;
        return (ulong)resultExp << f | estimate << (f - 8);
    }

    /// <summary>FRECPX: the number's exponent, turned over.</summary>
    public static ulong RecipExponent(ulong x, int n, uint fpcr, ref uint fpsr)
    {
        Parts a = Unpack(x, n, fpcr, ref fpsr);
        if (a.IsNaN) return NaN(a.Kind, x, n, fpcr, ref fpsr);
        int f = Fraction(n), eb = ExpBits(n);
        ulong exp = x >> f & ((1UL << eb) - 1), ones = (1UL << eb) - 1;
        return ZeroOf(a.Sign, n) | (exp == 0 ? ones - 1 : ~exp & ones) << f;
    }

    /// <summary>URECPE and URSQRTE: the estimates of a fraction of 32 bits.</summary>
    public static uint UnsignedRecipEstimate(uint x) => (x >> 31) == 0 ? uint.MaxValue : (uint)RecipEstimate((int)(x >> 23)) << 23;

    public static uint UnsignedRecipSqrtEstimate(uint x) => (x >> 30) == 0 ? uint.MaxValue : (uint)RecipSqrtEstimate((int)(x >> 23)) << 23;
}

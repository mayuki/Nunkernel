using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

public class NumericTests
{
    private static Func<int, int, int> MakeI32Binary(byte op) => Function<Func<int, int, int>>(I32I32, I32, c => c.Get(0).Get(1).Op(op));
    private static Func<long, long, long> MakeI64Binary(byte op) => Function<Func<long, long, long>>(I64I64, I64, c => c.Get(0).Get(1).Op(op));
    private static Func<int, int> MakeI32Unary(byte op) => Function<Func<int, int>>(I32, I32, c => c.Get(0).Op(op));

    [Theory]
    [InlineData(Op.I32Add, int.MaxValue, 1, int.MinValue)]
    [InlineData(Op.I32Sub, int.MinValue, 1, int.MaxValue)]
    [InlineData(Op.I32Mul, 0x10000, 0x10000, 0)]
    [InlineData(Op.I32DivS, -7, 2, -3)]
    [InlineData(Op.I32DivU, -1, 2, int.MaxValue)]
    [InlineData(Op.I32RemS, -7, 2, -1)]
    [InlineData(Op.I32RemS, int.MinValue, -1, 0)]
    [InlineData(Op.I32RemU, -1, 10, 5)]
    [InlineData(Op.I32Shl, 1, 33, 2)]
    [InlineData(Op.I32ShrS, int.MinValue, 31, -1)]
    [InlineData(Op.I32ShrU, int.MinValue, 63, 1)]
    [InlineData(Op.I32Rotl, unchecked((int)0x80000001), 1, 3)]
    [InlineData(Op.I32Rotr, 3, 1, unchecked((int)0x80000001))]
    [InlineData(Op.I32Xor, 0x0F0F, 0x00FF, 0x0FF0)]
    [InlineData(Op.I32LtU, -1, 1, 0)]
    [InlineData(Op.I32LtS, -1, 1, 1)]
    [InlineData(Op.I32LeS, 5, 5, 1)]
    public void I32Binary(byte op, int a, int b, int expected) => Assert.Equal(expected, MakeI32Binary(op)(a, b));

    [Theory]
    [InlineData(Op.I64Add, long.MaxValue, 1, long.MinValue)]
    [InlineData(Op.I64Mul, 0x100000000, 0x100000000, 0)]
    [InlineData(Op.I64DivS, -9, 4, -2)]
    [InlineData(Op.I64DivU, -1, 2, long.MaxValue)]
    [InlineData(Op.I64RemS, long.MinValue, -1, 0)]
    [InlineData(Op.I64RemU, -1, 10, 5)]
    [InlineData(Op.I64Shl, 1, 65, 2)]
    [InlineData(Op.I64ShrS, long.MinValue, 63, -1)]
    [InlineData(Op.I64ShrU, long.MinValue, 127, 1)]
    [InlineData(Op.I64Rotl, unchecked((long)0x8000000000000001), 1, 3)]
    [InlineData(Op.I64Rotr, 3, 65, unchecked((long)0x8000000000000001))]
    public void I64Binary(byte op, long a, long b, long expected) => Assert.Equal(expected, MakeI64Binary(op)(a, b));

    [Theory]
    [InlineData(Op.I32Clz, 0, 32)]
    [InlineData(Op.I32Clz, 1, 31)]
    [InlineData(Op.I32Ctz, 0, 32)]
    [InlineData(Op.I32Ctz, 0x100, 8)]
    [InlineData(Op.I32Popcnt, -1, 32)]
    [InlineData(Op.I32Eqz, 0, 1)]
    [InlineData(Op.I32Extend8S, 0x80, -128)]
    [InlineData(Op.I32Extend16S, 0x7FFF, 0x7FFF)]
    public void I32Unary(byte op, int a, int expected) => Assert.Equal(expected, MakeI32Unary(op)(a));

    [Fact]
    public void I64UnaryAndConversions()
    {
        Assert.Equal(64L, Function<Func<long, long>>(I64, I64, c => c.Get(0).Op(Op.I64Clz))(0));
        Assert.Equal(63L, Function<Func<long, long>>(I64, I64, c => c.Get(0).Op(Op.I64Ctz))(long.MinValue));
        Assert.Equal(1, Function<Func<long, int>>(I64, I32, c => c.Get(0).Op(Op.I64Eqz))(0));
        Assert.Equal(-1L, Function<Func<int, long>>(I32, I64, c => c.Get(0).Op(Op.I64ExtendI32S))(-1));
        Assert.Equal(0xFFFFFFFFL, Function<Func<int, long>>(I32, I64, c => c.Get(0).Op(Op.I64ExtendI32U))(-1));
        Assert.Equal(-1L, Function<Func<long, long>>(I64, I64, c => c.Get(0).Op(Op.I64Extend32S))(0xFFFFFFFF));
        Assert.Equal(unchecked((int)0x89ABCDEF), Function<Func<long, int>>(I64, I32, c => c.Get(0).Op(Op.I32WrapI64))(0x0123456789ABCDEF));
    }

    [Fact]
    public void IntegerDivisionTraps()
    {
        var divS = MakeI32Binary(Op.I32DivS);
        AssertTrap(() => divS(1, 0));
        AssertTrap(() => divS(int.MinValue, -1));
        AssertTrap(() => MakeI32Binary(Op.I32RemU)(1, 0));
        AssertTrap(() => MakeI64Binary(Op.I64DivS)(long.MinValue, -1));
        AssertTrap(() => MakeI64Binary(Op.I64DivU)(1, 0));
    }

    [Fact]
    public void FloatMinMaxFollowWasmSemantics()
    {
        var min = Function<Func<double, double, double>>(F64F64, F64, c => c.Get(0).Get(1).Op(Op.F64Min));
        var max = Function<Func<double, double, double>>(F64F64, F64, c => c.Get(0).Get(1).Op(Op.F64Max));
        Assert.True(double.IsNaN(min(double.NaN, 1)));
        Assert.True(double.IsNaN(max(1, double.NaN)));
        Assert.True(double.IsNegative(min(0.0, -0.0)));
        Assert.False(double.IsNegative(max(-0.0, 0.0)));
        var minF = Function<Func<float, float, float>>(F32F32, F32, c => c.Get(0).Get(1).Op(Op.F32Min));
        Assert.Equal(-1f, minF(-1f, 2f));
    }

    [Theory]
    [InlineData(2.5, 2.0)]
    [InlineData(3.5, 4.0)]
    [InlineData(-2.5, -2.0)]
    [InlineData(0.49999999999999994, 0.0)]
    public void Nearest(double value, double expected)
    {
        Assert.Equal(expected, Function<Func<double, double>>(F64, F64, c => c.Get(0).Op(Op.F64Nearest))(value));
        Assert.Equal((float)expected, Function<Func<float, float>>(F32, F32, c => c.Get(0).Op(Op.F32Nearest))((float)value));
    }

    [Fact]
    public void NearestKeepsNegativeZero()
        => Assert.True(double.IsNegative(Function<Func<double, double>>(F64, F64, c => c.Get(0).Op(Op.F64Nearest))(-0.5)));

    [Fact]
    public void TruncationTrapsOutOfRange()
    {
        var truncS = Function<Func<double, int>>(F64, I32, c => c.Get(0).Op(Op.I32TruncF64S));
        Assert.Equal(-2147483648, truncS(-2147483648.9));
        Assert.Equal(2147483647, truncS(2147483647.9));
        AssertTrap(() => truncS(2147483648.0));
        AssertTrap(() => truncS(double.NaN));
        var truncU = Function<Func<double, int>>(F64, I32, c => c.Get(0).Op(Op.I32TruncF64U));
        Assert.Equal(-1, truncU(4294967295.0));
        Assert.Equal(0, truncU(-0.9));
        AssertTrap(() => truncU(-1.0));
        var truncU64 = Function<Func<double, long>>(F64, I64, c => c.Get(0).Op(Op.I64TruncF64U));
        Assert.Equal(unchecked((long)0x8000000000000000), truncU64(9223372036854775808.0));
        AssertTrap(() => truncU64(18446744073709551616.0));
        var truncF32 = Function<Func<float, int>>(F32, I32, c => c.Get(0).Op(Op.I32TruncF32S));
        AssertTrap(() => truncF32(float.PositiveInfinity));
    }

    [Fact]
    public void SaturatingTruncation()
    {
        var satS = Function<Func<double, int>>(F64, I32, c => c.Get(0).Fc(2));
        Assert.Equal(int.MaxValue, satS(1e10));
        Assert.Equal(int.MinValue, satS(-1e10));
        Assert.Equal(0, satS(double.NaN));
        var satU64 = Function<Func<double, long>>(F64, I64, c => c.Get(0).Fc(7));
        Assert.Equal(-1L, satU64(1e30));
        Assert.Equal(0L, satU64(-5));
    }

    [Theory]
    [InlineData(0x8000008000000001UL, 9223373136366403584f /* 0x1.000002p+63 */)]
    [InlineData(0xFFFFFE8000000001UL, 18446742974197923840f /* 0x1.fffffep+63 */)]
    [InlineData(ulong.MaxValue, 18446744073709551616f /* 0x1p+64 */)]
    [InlineData(1UL, 1f)]
    public void F32ConvertI64URoundsOnce(ulong value, float expected)
        => Assert.Equal(expected, Function<Func<long, float>>(I64, F32, c => c.Get(0).Op(Op.F32ConvertI64U))((long)value));

    [Fact]
    public void FloatConversionsAndReinterpret()
    {
        Assert.Equal(4294967295.0, Function<Func<int, double>>(I32, F64, c => c.Get(0).Op(Op.F64ConvertI32U))(-1));
        Assert.Equal(18446744073709551616.0, Function<Func<long, double>>(I64, F64, c => c.Get(0).Op(Op.F64ConvertI64U))(-1));
        Assert.Equal(0x3F800000, Function<Func<float, int>>(F32, I32, c => c.Get(0).Op(Op.I32ReinterpretF32))(1f));
        Assert.Equal(1.0, Function<Func<long, double>>(I64, F64, c => c.Get(0).Op(Op.F64ReinterpretI64))(0x3FF0000000000000));
        Assert.Equal(-2.0, Function<Func<double, double, double>>(F64F64, F64, c => c.Get(0).Get(1).Op(Op.F64Copysign))(2.0, -0.0));
    }

    [Fact]
    public void FloatComparisonsWithNaN()
    {
        var ge = Function<Func<double, double, int>>(F64F64, I32, c => c.Get(0).Get(1).Op(Op.F64Ge));
        Assert.Equal(1, ge(2, 1));
        Assert.Equal(1, ge(1, 1));
        Assert.Equal(0, ge(double.NaN, 1));
        Assert.Equal(0, ge(1, double.NaN));
        var lt = Function<Func<float, float, int>>(F32F32, I32, c => c.Get(0).Get(1).Op(Op.F32Lt));
        Assert.Equal(0, lt(float.NaN, 1));
        Assert.Equal(1, lt(-1, 1));
    }
}

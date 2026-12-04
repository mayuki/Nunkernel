using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

public class ControlFlowTests
{
    [Fact]
    public void BranchDiscardsExtraOperands()
    {
        // block (result i32): 10 20 30 br 0 -> 30 (10 and 20 are dropped)
        var f = Function<Func<int>>(None, I32, c => c
            .Block(ValType.I32).I32(10).I32(20).I32(30).Br(0).End());
        Assert.Equal(30, f());
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(0, 9)]
    public void BranchIfCarriesValue(int condition, int expected)
    {
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Block(ValType.I32)
                .I32(100).Drop()
                .I32(7).Get(0).BrIf(0)
                .Drop().I32(9)
            .End());
        Assert.Equal(expected, f(condition));
    }

    [Fact]
    public void BranchIfWithExtraOperandsOnTheStack()
    {
        // Branch to the outer block with a value; when not taken, the stack is used as is.
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Block(ValType.I32)
                .I32(1)                       // an extra value (dropped when branching)
                .Block(ValType.I32)
                    .I32(40).Get(0).BrIf(1)   // leave to the outer block with 40
                .End()                        // 40 becomes the inner block's result
                .Op(Op.I32Add)                // 1 + 40
            .End());
        Assert.Equal(40, f(1));
        Assert.Equal(41, f(0));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(1, 101)]
    [InlineData(2, 102)]
    [InlineData(3, 199)]
    [InlineData(-1, 199)]
    public void BranchTable(int index, int expected)
    {
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Block().Block().Block().Block()
                .Get(0).BrTable([0, 1, 2], 3)
            .End().I32(100).Return()
            .End().I32(101).Return()
            .End().I32(102).Return()
            .End().I32(199));
        Assert.Equal(expected, f(index));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 6)]
    [InlineData(7, 6)]
    public void BranchTableWithValueAndExtraOperands(int index, int expected)
    {
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Block(ValType.I32)
                .Block(ValType.I32)
                    .I32(123)             // an extra value
                    .I32(5)
                    .Get(0).BrTable([1], 0)
                .End()
                .I32(1).Op(Op.I32Add)     // +1 when leaving the inner block
            .End());
        Assert.Equal(expected, f(index));
    }

    [Fact]
    public void LoopSumsNumbers()
    {
        // Sum 1..n with (i, sum)
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Block()
                .Loop()
                    .Get(0).Op(Op.I32Eqz).BrIf(1)
                    .Get(1).Get(0).Op(Op.I32Add).Set(1)
                    .Get(0).I32(1).Op(Op.I32Sub).Set(0)
                    .Br(0)
                .End()
            .End()
            .Get(1), ValType.I32);
        Assert.Equal(5050, f(100));
    }

    [Fact]
    public void LoopWithParameterUsesBlockType()
    {
        var b = new WasmModuleBuilder();
        int loopType = b.Type(I32, I32);
        // A loop with a parameter: double the value until it exceeds 1000
        int f = b.Function(I32, I32, c => c
            .Get(0)
            .BlockOfType(0x03, loopType)
                .I32(2).Op(Op.I32Mul)
                .Tee(1).Get(1).I32(1000).Op(Op.I32LeS).BrIf(0)
                .Get(1).Op(Op.I32Add) // the value leaving the loop + the last value
            .End(), ValType.I32);
        b.Export("f", f);
        Assert.Equal(2048, Instantiate(b).GetFunction<Func<int, int>>("f")(1));
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(3, 10)]
    public void IfElseWithResult(int condition, int expected)
    {
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Get(0).If(ValType.I32).I32(10).Else().I32(20).End());
        Assert.Equal(expected, f(condition));
    }

    [Fact]
    public void IfWithoutElse()
    {
        var f = Function<Func<int, int>>(I32, I32, c => c
            .Get(0).If().I32(5).Set(0).End().Get(0));
        Assert.Equal(5, f(1));
        Assert.Equal(0, f(0));
    }

    [Fact]
    public void ReturnFromNestedBlockDiscardsOperands()
    {
        var f = Function<Func<int>>(None, I32, c => c
            .Block().Block(ValType.I32).I32(1).I32(2).I32(3).Return().End().Drop().End().I32(-1));
        Assert.Equal(3, f());
    }

    [Fact]
    public void DeadCodeAfterBranchIsPolymorphic()
    {
        // After br the stack is polymorphic: i32.add must compile even without operands
        var f = Function<Func<int>>(None, I32, c => c
            .Block(ValType.I32)
                .I32(5).Br(0)
                .Op(Op.I32Add).Drop().Block().Unreachable().End().I32(1)
            .End());
        Assert.Equal(5, f());
    }

    [Fact]
    public void UnreachableTraps()
        => AssertTrap(() => Function<Action>(None, None, c => c.Unreachable())(), "unreachable");

    [Fact]
    public void RecursionAndSelect()
    {
        var b = new WasmModuleBuilder();
        int fib = 0;
        fib = b.Function(I32, I32, c => c
            .Get(0).I32(2).Op(Op.I32LtS)
            .If(ValType.I32)
                .Get(0)
            .Else()
                .Get(0).I32(1).Op(Op.I32Sub).Call(fib)
                .Get(0).I32(2).Op(Op.I32Sub).Call(fib)
                .Op(Op.I32Add)
            .End());
        int max = b.Function(I32I32, I32, c => c
            .Get(0).Get(1).Get(0).Get(1).Op(Op.I32GtS).Select());
        b.Export("fib", fib).Export("max", max);
        var instance = Instantiate(b);
        Assert.Equal(6765, instance.GetFunction<Func<int, int>>("fib")(20));
        Assert.Equal(7, instance.GetFunction<Func<int, int, int>>("max")(-3, 7));
        Assert.Equal(9, instance.GetFunction<Func<int, int, int>>("max")(9, 7));
    }
}

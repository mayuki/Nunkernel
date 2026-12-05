using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// State machines as kwemu's regions are: a loop whose body starts with a br_table on a local (one target per
/// state), and states that end by assigning the local and branching to the loop. Where the next state is a constant
/// the branch goes straight to its code, without the table (an indirect jump that is hard to predict).
/// </summary>
public class DispatchLoopTests
{
    private const int States = 5;

    /// <summary>
    /// f(state, steps): acc = acc * 31 + state per step; even states go on to the constant state (2 s + 1) % 5,
    /// odd ones to acc % 5; returns acc after the steps. <paramref name="wide"/>: the state is an i64 local.
    /// <paramref name="head"/>: code at the loop's head, before the table.
    /// </summary>
    private static WasmModuleBuilder Machine(bool wide, Action<Code>? head = null, int outOfRange = -1)
    {
        var b = new WasmModuleBuilder();
        var st = wide ? ValType.I64 : ValType.I32;
        // locals: 0 state, 1 steps (i64), 2 acc (i64), 3 passes of the head (i64)
        b.Export("f", b.Function([st, ValType.I64], I64, c =>
        {
            c.Block().Loop();
            head?.Invoke(c);
            for (int s = 0; s < States; s++) c.Block();
            c.Get(0);
            if (wide) c.Op(Op.I32WrapI64);
            c.BrTable([.. Enumerable.Range(0, States)], States + 1); // out of range: leave
            for (int s = 0; s < States; s++)
            {
                c.End();
                int top = States - 1 - s, exit = top + 1;
                c.Get(2).I64(31).Op(Op.I64Mul).I64(s).Op(Op.I64Add).Set(2);
                c.Get(1).I64(1).Op(Op.I64Sub).Tee(1).Op(Op.I64Eqz).BrIf(exit);
                if (s == outOfRange) Const(c, 1000);
                else if (s % 2 == 0) Const(c, (2 * s + 1) % States);
                else
                {
                    c.Get(2).I64(States).Op(Op.I64RemU);
                    if (!wide) c.Op(Op.I32WrapI64);
                }
                c.Set(0).Br(top);
            }
            c.End().End();
            c.Get(2).Get(3).I64(1_000_000_007).Op(Op.I64Mul).Op(Op.I64Add);

            void Const(Code code, int value) { if (wide) code.I64(value); else code.I32(value); }
        }, ValType.I64, ValType.I64));
        return b;
    }

    private static long Expected(int state, long steps, bool countHead = false, int outOfRange = -1)
    {
        ulong acc = 0;
        long passes = 0;
        while (true)
        {
            passes++;
            if (state is < 0 or >= States) break;
            acc = acc * 31 + (ulong)state;
            if (--steps == 0) break;
            state = state == outOfRange ? 1000 : state % 2 == 0 ? (2 * state + 1) % States : (int)(acc % States);
        }
        return (long)(acc + (countHead ? (ulong)passes * 1_000_000_007 : 0));
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public void ConstantTransitionsRunLikeComputedOnes(bool wide)
    {
        var m = Instantiate(Machine(wide));
        for (int state = 0; state < States; state++)
        {
            foreach (long steps in new long[] { 1, 2, 3, 10, 1000, 100_001 })
            {
                long actual = wide
                    ? m.GetFunction<Func<long, long, long>>("f")(state, steps)
                    : m.GetFunction<Func<int, long, long>>("f")(state, steps);
                Assert.True(Expected(state, steps) == actual, $"state {state}, {steps} steps");
            }
        }
    }

    [Fact]
    public void AConstantOutsideTheTableTakesTheDefault()
    {
        var f = Instantiate(Machine(wide: true, outOfRange: 2)).GetFunction<Func<long, long, long>>("f");
        // State 2 goes on to state 1000: the table's default leaves the loop
        Assert.Equal(Expected(2, 50, outOfRange: 2), f(2, 50));
        Assert.Equal(Expected(0, 50, outOfRange: 2), f(0, 50));
        Assert.Equal(Expected(4, 50, outOfRange: 2), f(4, 50));
    }

    [Fact]
    public void CodeAtTheLoopsHeadRunsOnEveryPass()
    {
        // The head counts its passes before the table: no transition may skip it
        var f = Instantiate(Machine(wide: true, head: c => c.Get(3).I64(1).Op(Op.I64Add).Set(3))).GetFunction<Func<long, long, long>>("f");
        foreach (long steps in new long[] { 1, 7, 500 })
            Assert.Equal(Expected(0, steps, countHead: true), f(0, steps));
    }

    [Fact]
    public void AConstantTransitionDoesNotGoThroughTheTable()
    {
        // Every state of this machine goes on to a constant one
        var b = new WasmModuleBuilder();
        int f = b.Function(I64I64, I64, c =>
        {
            c.Block().Loop();
            for (int s = 0; s < 3; s++) c.Block();
            c.Get(0).Op(Op.I32WrapI64).BrTable([0, 1, 2], 4);
            for (int s = 0; s < 3; s++)
            {
                c.End();
                c.Get(1).I64(1).Op(Op.I64Sub).Tee(1).Op(Op.I64Eqz).BrIf(3 - s);
                c.I64((s + 1) % 3).Set(0).Br(2 - s);
            }
            c.End().End().Get(0);
        });
        b.Export("f", f);
        var compiled = WasmCompiler.Compile(WasmModule.Parse(b.Build()), new WasmCompilerOptions { AssemblyName = $"Nunkernel.Test.Dispatch{Guid.NewGuid():N}", Collectible = true });
        var method = compiled.GetFunctionMethod(f);
        Assert.Equal(1, WasmInstance.Instantiate(compiled, new WasmImports()).GetFunction<Func<long, long, long>>("f")(0, 5));

        // In the IL: the switch, and no branch back to the code that loads its index (the loop's head)
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        var (switchAt, targets) = Branches(il);
        Assert.True(switchAt > 0, "no switch");
        Assert.DoesNotContain(targets, t => t < switchAt);
    }

    /// <summary>The offset of the IL's (only) switch and the targets of its other branches.</summary>
    private static (int Switch, List<int> Targets) Branches(byte[] il)
    {
        var one = new Dictionary<int, OperandType>();
        var two = new Dictionary<int, OperandType>();
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode op) (op.Size == 2 ? two : one)[(ushort)op.Value & 0xFF] = op.OperandType;
        int at = -1;
        var targets = new List<int>();
        for (int o = 0; o < il.Length;)
        {
            int start = o, opcode = il[o++];
            var type = opcode == 0xFE ? two[il[o++]] : one[opcode];
            switch (type)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: targets.Add(o + 1 + (sbyte)il[o]); o += 1; break;
                case OperandType.ShortInlineI or OperandType.ShortInlineVar: o += 1; break;
                case OperandType.InlineVar: o += 2; break;
                case OperandType.InlineBrTarget: targets.Add(o + 4 + BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(o))); o += 4; break;
                case OperandType.InlineSwitch: at = start; o += 4 + 4 * BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(o)); break;
                case OperandType.InlineI8 or OperandType.InlineR: o += 8; break;
                default: o += 4; break;
            }
        }
        return (at, targets);
    }
}

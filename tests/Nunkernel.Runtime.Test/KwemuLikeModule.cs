using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Builds modules shaped like the regions kwemu's JIT emits, the largest functions the compiler meets at run time:
/// f(x, cpu, irqp, jl) keeps the guest's registers in i64 locals (loaded from cpu-relative memory in a prologue,
/// stored back in an epilogue), and its members are the arms of a br_table in a loop. A member is a run of
/// statements over the registers with kwemu's mix: constants and shifts by constants, masks, cpu-relative loads and
/// stores, compares that decide an if or a br_if. The statements are random, from a seed.
/// </summary>
internal static class KwemuLikeModule
{
    public static readonly ValType[] Signature = [ValType.I64, ValType.I64, ValType.I64, ValType.I64];
    public const int Registers = 40;
    /// <summary>The bytes at cpu a module reads and writes.</summary>
    public const int CpuSize = 4096;
    private const int FirstRegister = 4, Position = FirstRegister + Registers, LocalCount = Registers + 1;

    /// <summary>
    /// f runs member x first; every member counts jl down, leaves at zero and otherwise goes on to another member.
    /// It returns a hash of the registers; they are also stored back at cpu.
    /// </summary>
    /// <param name="chainSlot">When not negative, f ends with a tail call into that table slot while x is not zero (kwemu's chained exit).</param>
    public static WasmModuleBuilder Build(int members, int statements, int seed = 1, int chainSlot = -1)
    {
        var rng = new Random(seed);
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        int type = b.Type(Signature, I64);
        var locals = Enumerable.Repeat(ValType.I64, LocalCount).ToArray();
        b.Export("f", b.Function(Signature, I64, c =>
        {
            for (int r = 0; r < Registers; r++) c.Get(1).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8 * r).Set(FirstRegister + r);
            c.Get(0).Set(Position);

            c.Block().Loop();
            for (int m = 0; m < members; m++) c.Block();
            c.Get(Position).Op(Op.I32WrapI64).BrTable([.. Enumerable.Range(0, members)], members + 1);
            for (int m = 0; m < members; m++)
            {
                c.End();
                int top = members - 1 - m, exit = top + 1;
                // jl -= 1; leave at zero
                c.Get(3).I64(1).Op(Op.I64Sub).Tee(3).Op(Op.I64Eqz).BrIf(exit);
                for (int s = 0; s < statements; s++) Statement(c, rng);
                // The next member: one the registers decide, as a guest branch would
                c.Get(Reg(rng)).I64(rng.Next(1, 60)).Op(Op.I64ShrU).I64(members).Op(Op.I64RemU).Set(Position);
                c.Br(top);
            }
            c.End().End();

            for (int r = 0; r < Registers; r++) c.Get(1).Op(Op.I32WrapI64).Get(FirstRegister + r).Store(Op.I64Store, offset: 8 * r);
            if (chainSlot >= 0)
            {
                // x - 1 more modules to run: enter the slot's module
                c.Get(0).Op(Op.I64Eqz).If().Else()
                    .Get(0).I64(1).Op(Op.I64Sub).Get(1).Get(2).I64(3).I32(chainSlot).ReturnCallIndirect(type)
                .End();
            }
            c.I64(0);
            for (int r = 0; r < Registers; r++) c.I64(31).Op(Op.I64Mul).Get(FirstRegister + r).Op(Op.I64Add);
        }, locals));
        return b;
    }

    private static int Reg(Random rng) => FirstRegister + rng.Next(Registers);

    private static void Statement(Code c, Random rng)
    {
        int d = Reg(rng), a = Reg(rng), b = Reg(rng);
        int offset = 8 * rng.Next(CpuSize / 8);
        switch (rng.Next(100))
        {
            case < 30: // d = (a << k) | (b & mask)
                c.Get(a).I64(rng.Next(1, 63)).Op(Op.I64Shl).Get(b).I64(rng.NextInt64()).Op(Op.I64And).Op(Op.I64Or).Set(d);
                break;
            case < 45: // d = (a >> k) + constant
                c.Get(a).I64(rng.Next(1, 63)).Op(Op.I64ShrU).I64(rng.Next(-4096, 4096)).Op(Op.I64Add).Set(d);
                break;
            case < 60: // d = mem[cpu + offset]
                c.Get(1).Op(Op.I32WrapI64).Load(Op.I64Load, offset).Set(d);
                break;
            case < 68: // d = mem[cpu + (a & mask)], zero-extended from 32 bits
                c.Get(1).Get(a).I64(CpuSize - 8).Op(Op.I64And).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load32U).Set(d);
                break;
            case < 74: // mem[cpu + offset] = a
                c.Get(1).Op(Op.I32WrapI64).Get(a).Store(Op.I64Store, offset);
                break;
            case < 86: // if (a <u b) d ^= a
                c.Get(a).Get(b).Op(Op.I64LtU).If().Get(d).Get(a).Op(Op.I64Xor).Set(d).End();
                break;
            case < 92: // unless (a == 0) d -= b
                c.Block().Get(a).Op(Op.I64Eqz).BrIf(0).Get(d).Get(b).Op(Op.I64Sub).Set(d).End();
                break;
            case < 96: // d = a == b
                c.Get(a).Get(b).Op(0x51).Op(Op.I64ExtendI32U).Set(d);
                break;
            default: // d = a << b
                c.Get(a).Get(b).Op(Op.I64Shl).Set(d);
                break;
        }
    }
}

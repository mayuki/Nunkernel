using Nunkernel.Runtime.Compilation;
using Nunkernel.Runtime.Execution;
using Nunkernel.Runtime.Wasm;
using static Nunkernel.Runtime.Test.TestModule;

namespace Nunkernel.Runtime.Test;

/// <summary>
/// Locals that mirror memory (kwemu's guest registers: loaded from the register file when a function starts, written
/// back before it calls or leaves) stay in that memory instead of in a local of the method (<c>registerHomes</c> of
/// <see cref="WasmCompiler.CompileLinked"/>). Every function here is compiled both ways and must compute the same,
/// results and memory.
/// </summary>
public class RegisterHomeTests
{
    private static readonly ValType[] Sig = KwemuLikeModule.Signature;
    /// <summary>Where the tests put the register file (x) and the rest of the guest's state (cpu).</summary>
    private const int X = 1024, Cpu = 4096;
    private const int FirstLocal = 4;

    /// <summary>
    /// A guarded memory and a table of helpers that work on the register file as kwemu's do, through memory. Slot 1:
    /// r[b] += r[a] + 1, returning the new r[b] (a and b: the helper's third and fourth arguments). Slot 2: returns
    /// r[a] and leaves memory alone.
    /// </summary>
    private static WasmInstance Host(bool guarded = true)
    {
        Assert.SkipUnless(LinearMemory.IsGuardSupported, "address space cannot be reserved here");
        var b = new WasmModuleBuilder().Memory(1).Table(4);
        int add = b.Function(Sig, I64, c => c
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64)
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load)
            .Get(0).Get(2).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load)
            .Op(Op.I64Add).I64(1).Op(Op.I64Add)
            .Store(Op.I64Store)
            .Get(0).Get(3).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load));
        int read = b.Function(Sig, I64, c => c.Get(0).Get(2).I64(3).Op(Op.I64Shl).Op(Op.I64Add).Op(Op.I32WrapI64).Load(Op.I64Load));
        b.Elements(1, add, read);
        return Instantiate(b, guarded: guarded);
    }

    private static WasmModule Module(Action<Code, int> body, int locals = 8)
    {
        var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
        int type = b.Type(Sig, I64);
        b.Export("f", b.Function(Sig, I64, c => body(c, type), [.. Enumerable.Repeat(ValType.I64, locals)]));
        return WasmModule.Parse(b.Build());
    }

    private static void Fill(WasmInstance host, int seed)
    {
        var bytes = new byte[8192];
        new Random(seed).NextBytes(bytes);
        host.Memory.Write(X, bytes);
    }

    private static (long Result, byte[] Memory) Run(WasmInstance host, LinkedModule module, long jl, int seed)
    {
        Fill(host, seed);
        long result = module.Function.CreateDelegate<Func<long, long, long, long, long>>()(X, Cpu, 0, jl);
        return (result, host.Memory.GetSpan(X, 8192).ToArray());
    }

    /// <summary>
    /// Compiles the function with its registers in locals and with those that qualify in memory, checks that both
    /// compute the same for every <paramref name="jl"/>, and returns how many registers stayed in memory.
    /// </summary>
    private static int Agree(Action<Code, int> body, params long[] jl) => Agree(Host(), Module(body), jl);

    private static int Agree(WasmInstance host, WasmModule module, params long[] jl)
    {
        var plain = WasmCompiler.CompileLinked(module, host.Compiled, "f");
        var homes = WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: true);
        Assert.Equal(0, plain.RegistersInMemory);
        foreach (long value in jl.Length == 0 ? [0L] : jl)
        {
            var expected = Run(host, plain, value, seed: 7);
            var actual = Run(host, homes, value, seed: 7);
            Assert.Equal(expected.Result, actual.Result);
            Assert.Equal(expected.Memory, actual.Memory);
        }
        return homes.RegistersInMemory;
    }

    // The code kwemu emits around a register r (local 4 + r, at x + 8 r)
    private static Code LoadRegister(Code c, int r) => c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8 * r).Set(FirstLocal + r);
    private static Code StoreRegister(Code c, int r) => c.Get(0).Op(Op.I32WrapI64).Get(FirstLocal + r).Store(Op.I64Store, offset: 8 * r);
    private static Code CallHelper(Code c, int type, int slot, int a, int b) => c.Get(0).Get(1).I64(a).I64(b).I32(slot).CallIndirect(type);

    [Fact]
    public void RegistersUsedOnceStayInMemory()
    {
        // r1 = r0 + jl, written back; the result is r1 + r2
        Action<Code, int> body = (c, _) =>
        {
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.Get(4).Get(3).Op(Op.I64Add).Set(5);
            StoreRegister(c, 1);
            c.Get(5).Get(6).Op(Op.I64Add);
        };
        Assert.Equal(3, Agree(body, 0, 5));

        // Neither the loads nor a local remain: one less to load and to keep per register
        var host = Host();
        var plain = WasmCompiler.CompileLinked(Module(body), host.Compiled, "f");
        var homes = WasmCompiler.CompileLinked(Module(body), host.Compiled, "f", registerHomes: true);
        Assert.Equal(3, homes.RegistersInMemory);
        Assert.Equal(plain.Measured.Locals - 3, homes.Measured.Locals);
        Assert.True(homes.Measured.Instructions < plain.Measured.Instructions, $"{homes.Measured} against {plain.Measured}");
    }

    [Fact]
    public void WithoutTheOptionEveryRegisterIsALocal()
    {
        var host = Host();
        var module = Module((c, _) => LoadRegister(LoadRegister(c, 0), 1).Get(4).Get(5).Op(Op.I64Add));
        Assert.Equal(0, WasmCompiler.CompileLinked(module, host.Compiled, "f").RegistersInMemory);
        Assert.Equal(2, WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: true).RegistersInMemory);
    }

    [Fact]
    public void ATeeStoresAndLeavesItsValue()
    {
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).I64(3).Op(Op.I64Mul).Tee(5).Get(3).Op(Op.I64Add);
            StoreRegister(c, 1);
        }, 0, 9));
        // And what it stored is read without a load
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).I64(3).Op(Op.I64Mul).Tee(5).Get(5).Op(Op.I64Add).Get(3).Op(Op.I64Add);
            StoreRegister(c, 1);
        }, 0, 9));
    }

    [Fact]
    public void ARegisterReadAfterItIsWrittenIsNotLoadedAgain()
    {
        // r1 = r0 + jl, written back; the result is r1 * 3 + r1: two reads of what the code has just stored
        static Action<Code, int> Body(bool join) => (c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).Get(3).Op(Op.I64Add).Set(5);
            StoreRegister(c, 1);
            if (join) c.Block().End(); // other code could come in here: not this stretch of code any more
            c.Get(5).I64(3).Op(Op.I64Mul).Get(5).Op(Op.I64Add);
        };
        Assert.Equal(2, Agree(Body(join: false), 0, 5));
        Assert.Equal(2, Agree(Body(join: true), 0, 5));

        // A read from the temporary the store took its value from is one instruction; a load from the register file
        // (the address base, the offset, the add, the load) is four
        var host = Host();
        int straight = WasmCompiler.CompileLinked(Module(Body(join: false)), host.Compiled, "f", registerHomes: true).Measured.Instructions;
        int joined = WasmCompiler.CompileLinked(Module(Body(join: true)), host.Compiled, "f", registerHomes: true).Measured.Instructions;
        Assert.Equal(2 * 3, joined - straight);
    }

    [Fact]
    public void InAFunctionThatUsesSimdARegisterIsLoadedAgain()
    {
        // The same function with a vector constant made and dropped. The JIT's inlined vector code gives a method
        // more locals than it tracks, and a temporary per register would add to them: the stores share one
        static Action<Code, int> Body(bool join) => (c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Simd(0x0C /* v128.const */).Data(new byte[16]).Drop();
            c.Get(4).Get(3).Op(Op.I64Add).Set(5);
            StoreRegister(c, 1);
            if (join) c.Block().End();
            c.Get(5).I64(3).Op(Op.I64Mul).Get(5).Op(Op.I64Add);
        };
        Assert.Equal(2, Agree(Body(join: false), 0, 5));

        var host = Host();
        var straight = WasmCompiler.CompileLinked(Module(Body(join: false)), host.Compiled, "f", split: FunctionSplitOptions.Never, registerHomes: true);
        var joined = WasmCompiler.CompileLinked(Module(Body(join: true)), host.Compiled, "f", split: FunctionSplitOptions.Never, registerHomes: true);
        Assert.Equal(joined.Measured.Instructions, straight.Measured.Instructions);
        Assert.Equal(joined.Measured.Locals, straight.Measured.Locals);
        // And the planner counts the loads
        Assert.Equal(joined.Estimated.Instructions, straight.Estimated.Instructions);
        Assert.True(straight.Estimated.Instructions >= straight.Measured.Instructions);
    }

    [Fact]
    public void AReadWherePathsJoinLoadsTheRegister()
    {
        // An if without an else that may assign r1 again
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).I64(1).Op(Op.I64Add).Set(5);
            c.Get(3).Op(Op.I64Eqz).If().Get(5).I64(2).Op(Op.I64Mul).Set(5).End();
            StoreRegister(c, 1);
            c.Get(5);
        }, 0, 1));

        // The arms of an if: the else arm reads what was written before the if, not what the other arm wrote
        Assert.Equal(3, Agree((c, _) =>
        {
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.Get(4).I64(1).Op(Op.I64Add).Set(5);
            c.Get(3).Op(Op.I64Eqz).If().I64(77).Set(5).Else().Get(5).I64(3).Op(Op.I64Mul).Set(6).End();
            StoreRegister(c, 1);
            StoreRegister(c, 2);
            c.Get(5).Get(6).Op(Op.I64Add);
        }, 0, 1));

        // A block that a branch leaves before it assigns r1 again
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).Set(5);
            c.Block().Get(3).Op(Op.I64Eqz).BrIf(0).Get(5).I64(7).Op(Op.I64Add).Set(5).End();
            StoreRegister(c, 1);
            c.Get(5);
        }, 0, 1));

        // A loop: every round reads the r1 the round before wrote, not the one from before the loop
        Assert.Equal(3, Agree((c, _) =>
        {
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.I64(1).Set(5);
            c.Block().Loop()
                .Get(3).Op(Op.I64Eqz).BrIf(1)
                .Get(6).Get(5).Op(Op.I64Add).Set(6)
                .Get(5).I64(2).Op(Op.I64Mul).Set(5)
                .Get(3).I64(1).Op(Op.I64Sub).Set(3)
                .Br(0)
            .End().End();
            StoreRegister(c, 1);
            StoreRegister(c, 2);
            c.Get(6).Get(5).Op(Op.I64Add);
        }, 0, 1, 9));
    }

    [Fact]
    public void AReadAfterACallLoadsTheRegister()
    {
        // r1 += 5; the helper adds r0 + 1 to r1 in memory; the result is r1 as the helper left it
        Assert.Equal(2, Agree((c, type) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(5).I64(5).Op(Op.I64Add).Set(5);
            StoreRegister(c, 1);
            CallHelper(c, type, slot: 1, a: 0, b: 1).Drop();
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(5).Get(4).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void ARegisterThatAMemberUsesOftenKeepsItsLocal()
    {
        // r0 is read twenty times in a row; r1 once
        Assert.Equal(1, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(5);
            for (int i = 0; i < 20; i++) c.Get(4).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void ARegisterUsedOftenButNotByOneMemberStaysInMemory()
    {
        // Two members of a region read r0 ten times each: an entry that runs one of them pays for ten
        Assert.Equal(2, Agree((c, _) =>
        {
            const int state = 11, sum = 8;
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Block().Loop().Block().Block();
            c.Get(state).Op(Op.I32WrapI64).BrTable([0, 1], 3);
            c.End();
            for (int i = 0; i < 10; i++) c.Get(sum).Get(4).Op(Op.I64Add).Set(sum);
            c.I64(1).Set(state).Br(1);
            c.End();
            for (int i = 0; i < 10; i++) c.Get(sum).Get(4).Op(Op.I64Xor).I64(3).Op(Op.I64Mul).Set(sum);
            c.Br(1);
            c.End().End();
            c.Get(sum).Get(5).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void RegistersUsedInALoopStayInMemory()
    {
        // The loop adds r0 to r2 jl times; r1 is read once after it
        Assert.Equal(3, Agree((c, _) =>
        {
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.Block().Loop()
                .Get(3).Op(Op.I64Eqz).BrIf(1)
                .Get(6).Get(4).Op(Op.I64Add).Set(6)
                .Get(3).I64(1).Op(Op.I64Sub).Set(3)
                .Br(0)
            .End().End();
            StoreRegister(c, 2);
            c.Get(5);
        }, 0, 1, 40));
    }

    /// <summary>
    /// A region as kwemu emits one: a loop over a br_table on a state local (local 11), a member per state. Here
    /// member 0 runs <paramref name="member"/> and goes round while jl counts down; then the registers written
    /// (<paramref name="written"/>) are stored and the function returns <paramref name="result"/>.
    /// </summary>
    private static Action<Code, int> Region(int registers, Action<Code, int> member, int[] written, Action<Code> result) => (c, type) =>
    {
        const int state = 11;
        for (int r = 0; r < registers; r++) LoadRegister(c, r);
        c.Block().Loop().Block();
        c.Get(state).Op(Op.I32WrapI64).BrTable([0], 2);
        c.End();
        member(c, type);
        // jl -= 1; leave at zero, else enter member 0 again
        c.Get(3).I64(1).Op(Op.I64Sub).Tee(3).Op(Op.I64Eqz).BrIf(1);
        c.I64(0).Set(state).Br(0);
        c.End().End();
        foreach (int r in written) StoreRegister(c, r);
        result(c);
    };

    [Fact]
    public void ARegisterOfAMemberThatIsEnteredAgainStaysInMemory()
    {
        // Going round through the table is not a loop of the guest's: each round reads r0 once and adds it to r1
        Assert.Equal(2, Agree(Region(2, (c, _) => c.Get(5).Get(4).Op(Op.I64Add).Set(5), [1], c => c.Get(5)), 1, 2, 30));
    }

    [Fact]
    public void ACallSeesTheRegistersAndWhatItWritesIsSeen()
    {
        // r1 += 5; helper: r2 += r1 + 1 (it reads what the function wrote and writes what the function reads next);
        // then r0 = r2. kwemu writes back what the function writes before the call and loads everything after it.
        Action<Code, int> member = (c, type) =>
        {
            c.Get(5).I64(5).Op(Op.I64Add).Set(5);
            StoreRegister(c, 0);
            StoreRegister(c, 1);
            CallHelper(c, type, slot: 1, a: 1, b: 2).Drop();
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.Get(6).Set(4);
        };
        Assert.Equal(3, Agree(Region(3, member, [0, 1], c => c.Get(4).Get(5).Op(Op.I64Add).Get(6).Op(Op.I64Add)), 1, 2, 7));
    }

    [Fact]
    public void ARegisterNotWrittenBackBeforeACallKeepsItsLocal()
    {
        // The helper returns r0 as memory has it: the value from before the function's write
        Action<Code, int> body = (c, type) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).I64(1).Op(Op.I64Add).Set(4);
            CallHelper(c, type, slot: 2, a: 0, b: 0).Set(8);
            LoadRegister(c, 1);
            StoreRegister(c, 0);
            c.Get(8).Get(5).Op(Op.I64Add);
        };
        Assert.Equal(1, Agree(body)); // r1 only
    }

    [Fact]
    public void ARegisterNotLoadedAgainAfterACallKeepsItsLocal()
    {
        // The helper adds to r1 in memory; the function goes on with the r1 it has, and r0 it loads again
        Action<Code, int> body = (c, type) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            CallHelper(c, type, slot: 1, a: 0, b: 1).Drop();
            LoadRegister(c, 0);
            c.Get(4).Get(5).Op(Op.I64Add);
        };
        Assert.Equal(1, Agree(body)); // r0 only
    }

    [Fact]
    public void ARegisterStaleWhereAMemberIsEnteredAgainKeepsItsLocal()
    {
        // Each round reads r1 and then calls the helper that adds to r1 in memory, without loading it again: every
        // round sees the r1 of the function's start
        Action<Code, int> member = (c, type) =>
        {
            c.Get(5).Get(4).Op(Op.I64Add).Set(4);
            StoreRegister(c, 0);
            CallHelper(c, type, slot: 1, a: 0, b: 1).Drop();
            LoadRegister(c, 0);
        };
        Assert.Equal(1, Agree(Region(2, member, [0], c => c.Get(4)), 1, 3, 10)); // r0 only
    }

    [Fact]
    public void ARegisterNotWrittenBackKeepsItsLocal()
    {
        // r0 is a scratch value after its load: memory keeps what it had
        Assert.Equal(1, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(5).I64(1).Op(Op.I64Add).Set(4).Get(4);
        }));
    }

    [Fact]
    public void ARegisterWrittenBackOnSomePathsOnlyKeepsItsLocal()
    {
        // An early return before the store (jl is not 0), and a return through the function's label
        foreach (bool branch in new[] { false, true })
        {
            Assert.Equal(1, Agree((c, _) =>
            {
                LoadRegister(c, 0);
                LoadRegister(c, 1);
                c.Get(5).I64(1).Op(Op.I64Add).Set(4);
                if (branch) c.Get(4).Get(3).Op(Op.I64Eqz).Op(Op.I32Eqz).BrIf(0).Drop();
                else c.Get(3).Op(Op.I64Eqz).If().Else().Get(4).Return().End();
                StoreRegister(c, 0);
                c.Get(4);
            }, 0, 1));
        }
    }

    [Fact]
    public void ARegisterWrittenBackOnEveryPathStaysInMemory()
    {
        // Both arms store r0 before they leave
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(5).I64(1).Op(Op.I64Add).Set(4);
            c.Get(3).Op(Op.I64Eqz).If();
            StoreRegister(c, 0);
            c.I64(1).Return();
            c.End();
            StoreRegister(c, 0);
            c.I64(2);
        }, 0, 1));
    }

    [Fact]
    public void ARegisterReadBeforeItIsLoadedKeepsItsLocal()
    {
        // Zero, as every local starts
        Assert.Equal(1, Agree((c, _) =>
        {
            c.Get(4).Set(8);
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(8).Get(5).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void MemoryOfARegisterThatIsAccessedOtherwiseKeepsItsLocal()
    {
        // The upper half of r0's memory is read as it was at the start; r1's memory is written with a constant that
        // the store of r1 replaces
        Assert.Equal(1, Agree((c, _) =>
        {
            for (int r = 0; r < 3; r++) LoadRegister(c, r);
            c.Get(4).I64(1).Op(Op.I64Add).Set(4);
            c.Get(5).I64(2).Op(Op.I64Add).Set(5);
            c.Get(0).Op(Op.I32WrapI64).I64(-1).Store(0x3E /* i64.store32 */, offset: 8);
            c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load32U, offset: 4).Set(9);
            StoreRegister(c, 0);
            StoreRegister(c, 1);
            c.Get(9).Get(6).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void TwoLocalsOfTheSameMemoryKeepTheirLocals()
    {
        Assert.Equal(0, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 0).Set(9);
            c.Get(4).I64(1).Op(Op.I64Add).Set(4);
            StoreRegister(c, 0);
            c.Get(9).Get(4).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void ALocalLoadedFromTwoPlacesKeepsItsLocal()
    {
        // Local 4 is r0, and later r1's memory is loaded into it: an ordinary assignment
        Assert.Equal(1, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 2);
            c.Get(4).Set(8);
            c.Get(0).Op(Op.I32WrapI64).Load(Op.I64Load, offset: 8).Set(4);
            c.Get(4).Get(8).Op(Op.I64Add).Get(6).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void AParameterThatIsAssignedHasNoRegisters()
    {
        Assert.Equal(0, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            c.Get(0).I64(8).Op(Op.I64Add).Set(0);
            LoadRegister(c, 1);
            c.Get(4).Get(5).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void CodeThatIsNeverReachedIsNotChecked()
    {
        // The return ends the function; the write after it, which nothing stores, is not compiled
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).Get(5).Op(Op.I64Add).Return();
            c.Get(4).I64(1).Op(Op.I64Add).Set(4).Get(4);
        }));
    }

    [Fact]
    public void AStoreInTheMiddleOfAnExpressionIsLeftOut()
    {
        // r1's value is on the stack while r1 is written back
        Assert.Equal(2, Agree((c, _) =>
        {
            LoadRegister(c, 0);
            LoadRegister(c, 1);
            c.Get(4).I64(1).Op(Op.I64Add).Set(5);
            c.Get(5);
            StoreRegister(c, 1);
            c.Get(4).Op(Op.I64Add);
        }));
    }

    [Fact]
    public void WithBoundsChecksEveryRegisterIsALocal()
    {
        // The address of a register is base + parameter, kept for the guarded memory's accesses
        var host = Host(guarded: false);
        var module = Module((c, _) => LoadRegister(LoadRegister(c, 0), 1).Get(4).Get(5).Op(Op.I64Add));
        Assert.Equal(0, WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: true).RegistersInMemory);
    }

    [Fact]
    public void AFunctionThatIsSplitKeepsItsRegistersInLocals()
    {
        var host = Host();
        var module = Module(Region(2, (c, _) => c.Get(5).Get(4).Op(Op.I64Add).Set(5), [1], c => c.Get(5)));
        var split = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: Forced, registerHomes: true);
        Assert.True(split.SplitRegions > 0);
        Assert.Equal(0, split.RegistersInMemory);
        var whole = WasmCompiler.CompileLinked(module, host.Compiled, "f", registerHomes: true);
        var (expected, actual) = (Run(host, whole, 5, seed: 3), Run(host, split, 5, seed: 3));
        Assert.Equal(expected.Result, actual.Result);
        Assert.Equal(expected.Memory, actual.Memory);
    }

    [Fact]
    public void AFunctionNearTheLimitsKeepsTheLocalsThatWouldTakeItPast()
    {
        // r20 is read twelve times and r21 once, among three hundred instructions on constants. A load from memory
        // is more IL than a local's (the address, the offset): r20 in memory makes the function 4% larger, r21 in
        // memory makes it smaller
        var host = Host();
        var module = Module((c, _) =>
        {
            LoadRegister(c, 20);
            LoadRegister(c, 21);
            c.Get(FirstLocal + 21);
            for (int i = 0; i < 12; i++) c.Get(FirstLocal + 20).Op(Op.I64Add);
            for (int i = 0; i < 150; i++) c.I64(i).Op(Op.I64Xor);
        }, locals: 24);
        var plain = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never);
        var whole = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never, registerHomes: true);
        Assert.Equal(2, whole.RegistersInMemory);
        Assert.True(whole.Estimated.Load > plain.Estimated.Load * 1.03, $"{whole.Estimated} against {plain.Estimated}");

        // A planner that splits anything larger than the function with its registers in locals: no split, r20 a local
        double limit = plain.Estimated.Load * 1.01;
        var tight = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Default with { Threshold = limit, Target = limit },
            registerHomes: true);
        Assert.Equal(0, tight.SplitRegions);
        Assert.Equal(1, tight.RegistersInMemory);
        Assert.True(tight.Estimated.Load <= limit, $"{tight.Estimated}");
        Assert.True(tight.Estimated.Instructions >= tight.Measured.Instructions);
        Assert.Equal(Run(host, plain, 0, seed: 5).Result, Run(host, tight, 0, seed: 5).Result);
        Assert.Equal(Run(host, plain, 0, seed: 5).Result, Run(host, whole, 0, seed: 5).Result);
    }

    [Theory]
    [InlineData(4, 6), InlineData(6, 12), InlineData(3, 30)]
    public void RandomRegionsComputeTheSameWithTheirRegistersInMemory(int members, int statements)
    {
        var host = Host();
        int inMemory = 0;
        for (int seed = 1; seed <= 25; seed++)
        {
            var module = WasmModule.Parse(RandomRegion.Build(members, statements, seed).Build());
            inMemory += Agree(host, module, 1, 3, 50);
        }
        // Most of a region's sixteen registers, less those of a region whose call or exit the check does not accept
        Assert.True(inMemory >= 25 * 8, $"{inMemory} registers in memory");
    }

    [Fact]
    public void TheEstimateOfTheILCoversRegistersInMemory()
    {
        var host = Host();
        for (int seed = 1; seed <= 8; seed++)
        {
            var module = WasmModule.Parse(RandomRegion.Build(members: 6, statements: 10, seed).Build());
            var plain = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never);
            var homes = WasmCompiler.CompileLinked(module, host.Compiled, "f", split: FunctionSplitOptions.Never, registerHomes: true);
            Assert.True(homes.RegistersInMemory > 0, $"seed {seed}: no register in memory");
            // The planner counts the instructions and the references to locals of what the change emits and leaves
            // out as they are: its estimate is off by what it was off before
            Assert.Equal(plain.Estimated.Instructions - plain.Measured.Instructions, homes.Estimated.Instructions - homes.Measured.Instructions);
            Assert.Equal(plain.Estimated.LocalReferences - plain.Measured.LocalReferences, homes.Estimated.LocalReferences - homes.Measured.LocalReferences);
            Assert.Equal(plain.Estimated.BasicBlocks, homes.Estimated.BasicBlocks);
            // The bytes depend on the numbers of the locals: never below, and not far above
            Assert.True(homes.Estimated.Bytes >= homes.Measured.Bytes && homes.Estimated.Bytes <= homes.Measured.Bytes * 1.1 + 16,
                $"bytes: estimated {homes.Estimated.Bytes}, measured {homes.Measured.Bytes}");
        }
    }

    /// <summary>
    /// Random regions with kwemu's handling of the guest's registers: sixteen registers at x, loaded in a prologue;
    /// members reached through a br_table in a loop, each a run of statements; a helper call writes back the
    /// registers the function writes and loads all of them again; the exit stores the registers written. A few
    /// registers are used by most statements and the others seldom, as in guest code.
    /// </summary>
    private static class RandomRegion
    {
        private const int Registers = 16, State = FirstLocal + Registers, Scratch = State + 1, Counter = State + 2;

        private readonly record struct Statement(int Kind, int D, int A, int B, long K);

        public static WasmModuleBuilder Build(int members, int statements, int seed)
        {
            var rng = new Random(seed);
            // The statements first: the prologue's and the exit's registers depend on them
            var code = new Statement[members][];
            var written = new SortedSet<int>();
            for (int m = 0; m < members; m++)
            {
                code[m] = new Statement[statements];
                for (int s = 0; s < statements; s++)
                {
                    var statement = new Statement(rng.Next(100), Reg(rng), Reg(rng), Reg(rng), rng.NextInt64());
                    code[m][s] = statement;
                    if (statement.Kind is < 60 or >= 68) written.Add(statement.D);
                }
            }

            var b = new WasmModuleBuilder().ImportMemory("env", "memory", 0).ImportTable("env", "table", 0);
            int type = b.Type(Sig, I64);
            b.Export("f", b.Function(Sig, I64, c =>
            {
                // jl = 0: nothing to run
                c.Get(3).Op(Op.I64Eqz).If().I64(0).Return().End();
                for (int r = 0; r < Registers; r++) LoadRegister(c, r);

                c.Block().Loop();
                for (int m = 0; m < members; m++) c.Block();
                c.Get(State).Op(Op.I32WrapI64).BrTable([.. Enumerable.Range(0, members)], members + 1);
                for (int m = 0; m < members; m++)
                {
                    c.End();
                    int top = members - 1 - m, exit = top + 1;
                    // The member's own loop: a guest block that branches to itself continues it
                    c.Loop();
                    c.Get(3).I64(1).Op(Op.I64Sub).Tee(3).Op(Op.I64Eqz).BrIf(exit + 1);
                    foreach (var statement in code[m]) Emit(c, statement, written, type);
                    if (rng.Next(4) == 0) c.Get(FirstLocal + Reg(rng)).I64(1).Op(Op.I64And).Op(Op.I64Eqz).BrIf(0);
                    c.End();
                    // The next member: a constant, as a guest branch to a known block is
                    c.I64(rng.Next(members)).Set(State).Br(top);
                }
                c.End().End();

                foreach (int r in written) StoreRegister(c, r);
                c.I64(0);
                for (int r = 0; r < Registers; r += 5) c.I64(31).Op(Op.I64Mul).Get(FirstLocal + r).Op(Op.I64Add);
            }, [.. Enumerable.Repeat(ValType.I64, Registers + 3)]));
            return b;
        }

        // Three registers take most of the uses
        private static int Reg(Random rng) => rng.Next(100) < 75 ? rng.Next(3) : rng.Next(Registers);

        private static void Emit(Code c, Statement s, SortedSet<int> written, int type)
        {
            int d = FirstLocal + s.D, a = FirstLocal + s.A, b = FirstLocal + s.B;
            int offset = 8 * (int)((ulong)s.K % 256);
            switch (s.Kind)
            {
                case < 25: // d = (a << k) ^ b
                    c.Get(a).I64((s.K & 31) + 1).Op(Op.I64Shl).Get(b).Op(Op.I64Xor).Set(d);
                    break;
                case < 40: // d = a + constant
                    c.Get(a).I64(s.K >> 40).Op(Op.I64Add).Set(d);
                    break;
                case < 50: // d = mem[cpu + offset]
                    c.Get(1).Op(Op.I32WrapI64).Load(Op.I64Load, offset).Set(d);
                    break;
                case < 55: // if (a <u b) d ^= a
                    c.Get(a).Get(b).Op(Op.I64LtU).If().Get(d).Get(a).Op(Op.I64Xor).Set(d).End();
                    break;
                case < 60: // d = b + a three times: a loop of its own
                    c.I64(3).Set(Counter).Get(b).Set(Scratch)
                        .Loop()
                            .Get(Scratch).Get(a).Op(Op.I64Add).Set(Scratch)
                            .Get(Counter).I64(1).Op(Op.I64Sub).Tee(Counter).Op(Op.I64Eqz).Op(Op.I32Eqz).BrIf(0)
                        .End()
                        .Get(Scratch).Set(d);
                    break;
                case < 68: // mem[cpu + offset] = a
                    c.Get(1).Op(Op.I32WrapI64).Get(a).Store(Op.I64Store, offset);
                    break;
                case < 75: // r[D] += r[A] + 1 in a helper, which sees and changes the registers in memory
                    foreach (int r in written) StoreRegister(c, r);
                    CallHelper(c, type, slot: 1, s.A, s.D).Drop();
                    for (int r = 0; r < Registers; r++) LoadRegister(c, r);
                    break;
                case < 90: // d = tee(a - b) | 1
                    c.Get(a).Get(b).Op(Op.I64Sub).Tee(d).I64(1).Op(Op.I64Or).Set(d);
                    break;
                default: // unless (a == 0) d -= b
                    c.Block().Get(a).Op(Op.I64Eqz).BrIf(0).Get(d).Get(b).Op(Op.I64Sub).Set(d).End();
                    break;
            }
        }
    }
}

using System.Runtime.InteropServices;

namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// A guest for the engine alone: pages of memory, a table that says which virtual page is which of them and what
/// the guest may do there, and the registers. There is no interpreter: a test plays it where the engine asks.
/// </summary>
internal sealed unsafe class TestMachine : IGuestPages, IDisposable
{
    public const ulong CodeAt = 0x40_0000, DataAt = 0x80_0000, StackTop = 0x90_0000;
    public const int CodePage = 0, DataPage = 4, StackPage = 5, StackPages = 4, SparePage = 10, Pages = 16;

    private readonly byte* _memory;
    private readonly Dictionary<ulong, (int Page, bool Write, bool Execute)> _map;
    private readonly bool _another;
    public readonly byte* Regs = (byte*)NativeMemory.AlignedAlloc(800, 16); // struct kw_regs
    public readonly CpuEngine Engine;

    /// <summary>One more CPU of a machine: its memory and mappings, registers and an engine of its own.</summary>
    public TestMachine(TestMachine first, CpuEngineOptions options)
    {
        _memory = first._memory; _map = first._map; _another = true;
        new Span<byte>(Regs, 800).Clear();
        Engine = new CpuEngine(options, this);
        Engine.Flags = CpuEngine.FlagsFromNzcv(0);
        X(31) = StackTop - 2 * 4096;
    }

    public TestMachine(CpuEngineOptions? options = null)
    {
        _memory = (byte*)NativeMemory.AlignedAlloc(Pages * 4096, 4096);
        _map = [];
        new Span<byte>(_memory, Pages * 4096).Clear();
        new Span<byte>(Regs, 800).Clear();
        Engine = new CpuEngine(options ?? new CpuEngineOptions(), this);
        Engine.Flags = CpuEngine.FlagsFromNzcv(0);
        // The programs where their offsets say, data, and a stack
        foreach (var (at, words) in Programs.Runs) words.CopyTo(new Span<uint>(_memory + CodePage * 4096 + at, words.Length));
        Map(CodeAt, CodePage, execute: true);
        Map(CodeAt + 4096, CodePage + 1, execute: true);
        Map(DataAt, DataPage, write: true);
        for (int i = 0; i < StackPages; i++) Map(StackTop - (ulong)(i + 1) * 4096, StackPage + i, write: true);
        X(31) = StackTop;
    }

    public byte* Page(int page) => _memory + page * 4096;
    public void Map(ulong address, int page, bool write = false, bool execute = false) => _map[address >> 12] = (page, write, execute);
    public void Unmap(ulong address) => _map.Remove(address >> 12);

    public byte* ResolveExec(ulong vpage) => _map.TryGetValue(vpage, out var m) && m.Execute ? Page(m.Page) : null;
    public byte* ResolveData(ulong vpage, bool write) => _map.TryGetValue(vpage, out var m) && (m.Write || !write) ? Page(m.Page) : null;

    /// <summary>The host's address of a guest address that is mapped.</summary>
    public byte* At(ulong address) => Page(_map[address >> 12].Page) + (address & 0xFFF);

    /// <summary>X0..X30, and 31: SP.</summary>
    public ref ulong X(int n) => ref ((ulong*)Regs)[n];
    public ref ulong Pc => ref ((ulong*)Regs)[32];
    public ref uint Fpsr => ref *(uint*)(Regs + 272);
    /// <summary>A half of a V register: 0 the lower, 1 the upper.</summary>
    public ref ulong V(int n, int half = 0) => ref ((ulong*)(Regs + 288))[2 * n + half];
    public ref double D(int n) => ref *(double*)(Regs + 288 + 16 * n);
    public Span<byte> VBytes(int n) => new(Regs + 288 + 16 * n, 16);
    public uint Nzcv => CpuEngine.NzcvFromFlags(Engine.Flags) >> 28;

    /// <summary>
    /// Runs from pc within the budget, translating what is reached, until the engine has something to say but "no
    /// code here yet": the end of the budget, an instruction without a translation (every program ends in one), an
    /// instruction handed back.
    /// </summary>
    public CpuExit Run(out long used, long budget = 1_000_000)
    {
        long left = budget;
        while (true)
        {
            CpuExit exit = Engine.Run(Regs, ref left);
            if (exit == CpuExit.NoBlock)
            {
                TranslateResult made = Engine.Translate(Pc);
                if (made == TranslateResult.Native) continue;
                if (made == TranslateResult.Interpreted) exit = CpuExit.Unsupported;
            }
            used = budget - left;
            return exit;
        }
    }

    /// <summary>Runs a program of <see cref="Programs"/> to its end, which must be the undefined word it ends in.</summary>
    public long RunToEnd(int program)
    {
        Pc = CodeAt + (ulong)program;
        CpuExit exit = Run(out long used);
        Assert.Equal(CpuExit.Unsupported, exit);
        Assert.Equal(0u, Engine.ExitWord);
        return used;
    }

    public void Dispose()
    {
        Engine.Dispose();
        if (!_another) NativeMemory.AlignedFree(_memory);
        NativeMemory.AlignedFree(Regs);
    }
}

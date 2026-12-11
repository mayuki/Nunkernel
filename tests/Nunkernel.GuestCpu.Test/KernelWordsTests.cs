using System.Runtime.InteropServices;
using System.Text;

namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// What the kernel's host and the kernel's CPU say to each other through the kernel (kernel/cpu/kw_emu.c: the
/// kernel's exports kw_emu_option, kw_emu_text and kw_emu_close, which are calls of the CPU's kw_option, kw_text
/// and kw_close): text in a page of the kernel's memory.
/// </summary>
public unsafe class KernelWordsTests
{
    private const int Words = 0x2000, Size = 4096;

    private sealed class Kernel : IDisposable
    {
        public readonly byte* Memory = (byte*)NativeMemory.AllocZeroed(0x10000);
        private readonly IReadOnlyDictionary<string, Delegate> _imports;

        public Kernel()
        {
            object part = KwEmu.Open();
            ((KwEmu.Part)part).Attach((nint)Memory, 0x10000);
            _imports = ((KwEmu.Part)part).Imports;
        }

        public int Option(string words)
        {
            Encoding.UTF8.GetBytes(words + "\0").CopyTo(new Span<byte>(Memory + Words, Size));
            return ((Func<long, long, int>)_imports["kw_option"])(Words, Size);
        }

        public string Said => Marshal.PtrToStringUTF8((nint)(Memory + Words))!;

        public string[] Lines(int kind)
        {
            List<string> lines = [];
            for (int index = 0; ((Func<int, int, long, long, int>)_imports["kw_text"])(kind, index, Words, Size) is var length and >= 0; index++)
            {
                Assert.Equal(length, Encoding.UTF8.GetByteCount(Said));
                lines.Add(Said);
            }
            return [.. lines];
        }

        public void Close() => ((Action)_imports["kw_close"])();

        public void Dispose()
        {
            Close();
            NativeMemory.Free(Memory);
        }
    }

    [Fact]
    public void TheCpuIsWhatItWasAskedToBeAndSaysWhatItIs()
    {
        using var kernel = new Kernel();
        Assert.Equal(0, kernel.Option("engine=interpreter"));
        Assert.Equal(0, kernel.Option("instances=1"));
        Assert.Equal(0, kernel.Option("somebody=else's"));
        Assert.Equal(["the guest CPU engine, its interpreter alone"], kernel.Lines(0));
        Assert.Contains(kernel.Lines(1), note => note.Contains("interprets"));
        Assert.NotEmpty(kernel.Lines(2));
        string[] counters = kernel.Lines(3);
        Assert.Contains("instructions=0", counters);
        Assert.All(counters, line => Assert.True(long.TryParse(line[(line.IndexOf('=') + 1)..], out _), line));
        Assert.Empty(kernel.Lines(4));
    }

    [Fact]
    public void AValueThatIsNoneOfAnOptionsIsRefusedWithWhy()
    {
        using var kernel = new Kernel();
        Assert.Equal(-1, kernel.Option("engine=fast"));
        Assert.Contains("fast", kernel.Said);
        Assert.Contains("interpreter", kernel.Said);
        Assert.Equal(-1, kernel.Option("instances=many"));
        // (made at the first thing asked of it: what it is does not change afterwards)
        Assert.NotEmpty(kernel.Lines(0));
        Assert.Equal(-1, kernel.Option("engine=interpreter"));
    }

    [Fact]
    public void TheCpusOfOneMemoryAreMadeAndClosedEachForItself()
    {
        using var first = new Kernel();
        Assert.Equal(0, first.Option("instances=2"));
        Assert.Equal(0, first.Option("engine=interpreter"));
        Assert.NotEmpty(first.Lines(0));
        first.Close();
        // (closed, it is made again by what is asked of it next, with what it was asked to be)
        Assert.Equal(["the guest CPU engine, its interpreter alone"], first.Lines(0));
    }
}

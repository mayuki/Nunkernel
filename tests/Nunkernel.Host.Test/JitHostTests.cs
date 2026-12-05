namespace Nunkernel.Host.Test;

public class JitHostTests
{
    [Theory]
    // One core is the kernel's: it runs one guest task at a time; the others compile, up to four of them
    [InlineData(1, 1), InlineData(2, 1), InlineData(4, 3), InlineData(5, 4), InlineData(64, 4)]
    public void TheCompilerThreadsLeaveACoreToTheKernel(int processors, int expected)
        => Assert.Equal(expected, JitHost.CompilerThreads(requested: 0, processors));

    [Theory]
    [InlineData(1, 1), InlineData(2, 2), InlineData(6, 6), InlineData(1000, 64)]
    public void ARequestedNumberOfCompilerThreadsIsTaken(int requested, int expected)
        => Assert.Equal(expected, JitHost.CompilerThreads(requested, processors: 4));
}

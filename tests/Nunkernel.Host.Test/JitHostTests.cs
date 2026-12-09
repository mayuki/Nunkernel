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

    [Theory]
    // kw_host_jit_compile's result: 2 asks kwemu for twice its compile threshold, 0 leaves it alone, and only a
    // negative one is a failure, so nothing a setting holds may make it one
    [InlineData(null, 2), InlineData("", 2), InlineData("0", 0), InlineData("1", 1), InlineData("3", 3), InlineData("30", 30)]
    [InlineData("-1", 2), InlineData("31", 2), InlineData("2147483648", 2), InlineData("two", 2)]
    public void TheCompileResultAsksForTwiceTheThresholdUnlessSet(string? setting, int expected)
        => Assert.Equal(expected, JitHost.CompileResult(setting));

    [Theory]
    // Sixteen modules share a collectible assembly; 1 gives each an assembly of its own
    [InlineData(null, 16), InlineData("", 16), InlineData("1", 1), InlineData("16", 16), InlineData("64", 64), InlineData("1024", 1024)]
    [InlineData("0", 16), InlineData("-1", 16), InlineData("1025", 16), InlineData("2147483648", 16), InlineData("many", 16)]
    public void SixteenModulesShareAnAssemblyUnlessSet(string? setting, int expected)
        => Assert.Equal(expected, JitHost.ModulesPerAssembly(setting));
}

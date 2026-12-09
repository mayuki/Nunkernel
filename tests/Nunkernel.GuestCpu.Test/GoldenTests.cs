namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// The translator against Unicorn, without Unicorn: the random tests of <see cref="FuzzCases"/> give the digests
/// that they gave when eng/a64x --fuzz ran the same tests beside Unicorn and found no difference.
/// </summary>
/// <remarks>
/// A golden file is the digests of one such run. When the set of translated instructions changes, so do the tests
/// drawn and the files must be made again (eng/a64x/README.md): first the comparison with Unicorn, then --record.
/// </remarks>
public class GoldenTests
{
    [Theory]
    [InlineData("fuzz.txt", false)]
    [InlineData("fuzz-vectors.txt", false)]
    // A CPU among several computes the same when it runs alone: its atomic instructions are other code (locked)
    [InlineData("fuzz.txt", true)]
    public void TranslatedInstructionsComputeWhatUnicornAgreedWith(string file, bool shared)
    {
        Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI), for Linux and Windows");
        string[] lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Golden", file));
        var header = lines[0].Split(' ').Select(p => p.Split('=')).ToDictionary(p => p[0], p => long.Parse(p[1]));
        Assert.SkipUnless(header["fma"] == (System.Runtime.Intrinsics.X86.Fma.IsSupported ? 1 : 0), "recorded on a host with another instruction set");

        using var cases = new FuzzCases((int)header["seed"], vectorsOnly: header["vectors"] != 0);
        var digests = cases.Digests(header["tests"], (int)header["chunk"], lazyFlags: false, shared);
        Assert.Equal(lines.Length - 1, digests.Count);
        for (int i = 0; i < digests.Count; i++)
            Assert.True(lines[i + 1] == digests[i],
                $"tests {i * header["chunk"]} to {(i + 1) * header["chunk"] - 1} of seed {header["seed"]} give another result than when Unicorn agreed: run eng/a64x --fuzz {header["tests"]} --seed {header["seed"]}");
    }
}

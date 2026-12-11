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
    [InlineData("fuzz", false)]
    [InlineData("fuzz-vectors", false)]
    // A CPU among several computes the same when it runs alone: its atomic instructions are other code (locked)
    [InlineData("fuzz", true)]
    // Blocks made as CIL (CpuBackend.Il), on any 64-bit host: what they translate and compute is the host's own on none
    [InlineData("fuzz-il", false)]
    [InlineData("fuzz-il-vectors", false)]
    [InlineData("fuzz-il", true)]
    // The engine's interpreter (CpuEngine.Interpreter.cs), which has every instruction: random words of every kind,
    // and of the FP and SIMD class, in every mode of FPCR; what it has for no instruction among them
    [InlineData("fuzz-own", false)]
    [InlineData("fuzz-own-vectors", false)]
    [InlineData("fuzz-own", true)]
    public void TranslatedInstructionsComputeWhatUnicornAgreedWith(string name, bool shared)
    {
        bool il = name.StartsWith("fuzz-il", StringComparison.Ordinal) || name.StartsWith("fuzz-own", StringComparison.Ordinal);
        if (il) Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        else Assert.SkipUnless(CpuEngine.IsSupported, "the engine makes x64 code (AVX2, BMI) and arm64 code, for Linux and Windows");
        // Each back end has its own files: which instructions have a translation, and which cases are handed
        // back to the interpreter, is each one's own, and both are part of what is digested
        bool arm = !il && CpuEngine.DefaultHost == System.Runtime.InteropServices.Architecture.Arm64;
        string[] lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Golden", name + (arm ? "-arm64.txt" : ".txt")));
        var header = lines[0].Split(' ').Select(p => p.Split('=')).ToDictionary(p => p[0], p => long.Parse(p[1]));
        if (arm)
        {
            // (recorded where the host has every extension that a copied instruction may be of)
            using var probe = cases(header).NewEngine(lazyFlags: false);
            Assert.SkipUnless(probe.HostFeatures == Arm64Features.All, "recorded on a host with every extension: this one lacks some");
        }
        else if (!il) Assert.SkipUnless(header["fma"] == (System.Runtime.Intrinsics.X86.Fma.IsSupported ? 1 : 0), "recorded on a host with another instruction set");

        using var tests = cases(header);
        var digests = tests.Digests(header["tests"], (int)header["chunk"], lazyFlags: false, shared, own: header.GetValueOrDefault("own") != 0);
        Assert.Equal(lines.Length - 1, digests.Count);
        for (int i = 0; i < digests.Count; i++)
            Assert.True(lines[i + 1] == digests[i],
                $"tests {i * header["chunk"]} to {(i + 1) * header["chunk"] - 1} of seed {header["seed"]} give another result than when Unicorn agreed: run eng/a64x --fuzz {header["tests"]} --seed {header["seed"]}");

        static FuzzCases cases(Dictionary<string, long> header)
            => new((int)header["seed"], vectorsOnly: header["vectors"] != 0, backend: header.GetValueOrDefault("il") != 0 ? CpuBackend.Il : CpuBackend.Native)
            {
                AnyWord = header.GetValueOrDefault("any") != 0, RandomFpcr = header.GetValueOrDefault("fpcr") != 0,
            };
    }

    /// <summary>
    /// The first tier of blocks made as CIL, the engine's own interpreter of integer code, against the blocks that
    /// Unicorn agreed with: the same tests, each run both ways from the same registers and data. (Beside Unicorn
    /// itself: eng/a64x --fuzz with FUZZ_OWN=1.)
    /// </summary>
    [Theory]
    [InlineData(20240611, false)]
    [InlineData(977, true)]
    public void TheEnginesInterpreterComputesWhatItsBlocksCompute(int seed, bool single)
    {
        Assert.SkipUnless(CpuEngine.IlSupported, "blocks as CIL need a 64-bit process that compiles dynamic code");
        const long Tests = 150_000;
        using var cases = new FuzzCases(seed, single: single, backend: CpuBackend.Il);
        var (compared, differs) = cases.OwnAgainstBlocks(Tests);
        Assert.True(differs is null, $"seed {seed}: {differs}");
        // (random words are FP and SIMD instructions more often than code is: what it does not run itself, it leaves)
        Assert.True(compared > Tests / 4, $"the engine's interpreter ran {compared:N0} of {Tests:N0} tests as far as the blocks");
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Nunkernel.Host.Test;

/// <summary>
/// Kernel patches (KWP1): how a bundle carries the SMP kernel as a difference from its UP kernel. The patches here are
/// made by hand in the format of upstream's kernel/tools/kwdiff.mjs; the integration tests apply the real one.
/// </summary>
public class KernelPatchTests
{
    private static void Uleb(List<byte> to, long value)
    {
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            to.Add(value != 0 ? (byte)(b | 0x80) : b);
        } while (value != 0);
    }

    private static void Zig(List<byte> to, long value) => Uleb(to, value < 0 ? -value * 2 - 1 : value * 2);

    /// <summary>A patch: the header, the remap tables if any, the controls, the difference runs, then the bytes to copy.</summary>
    private static byte[] Patch(byte[] source, byte[] target, byte[]? remap, (int Add, int Copy, int Seek)[] controls, (int Skip, byte[] Bytes)[] runs, byte[] extra,
        byte[]? sourceHash = null)
    {
        var p = new List<byte>("KWP1"u8.ToArray());
        Uleb(p, remap is null ? 0 : 1);
        Uleb(p, source.Length);
        Uleb(p, target.Length);
        p.AddRange(sourceHash ?? SHA256.HashData(source));
        p.AddRange(SHA256.HashData(target));
        if (remap is not null) p.AddRange(remap);
        Uleb(p, controls.Length);
        foreach (var (add, copy, seek) in controls)
        {
            Uleb(p, add);
            Uleb(p, copy);
            Zig(p, seek);
        }
        // The runs account for every byte that the controls add: zeros up to the end are a run without bytes
        int covered = 0;
        foreach (var (skip, bytes) in runs)
        {
            Uleb(p, skip);
            Uleb(p, bytes.Length);
            p.AddRange(bytes);
            covered += skip + bytes.Length;
        }
        if (controls.Sum(c => c.Add) - covered is > 0 and var rest)
        {
            Uleb(p, rest);
            Uleb(p, 0);
        }
        p.AddRange(extra);
        return [.. p];
    }

    private static readonly byte[] Source = Encoding.ASCII.GetBytes("hello world, kernel!");
    private static readonly byte[] Target = Encoding.ASCII.GetBytes("hello WORLD, kernel? and more");
    // "world" to "WORLD" at 6 (each byte less 32), "!" to "?" at 19
    private static readonly (int, byte[])[] Runs = [(6, [0xE0, 0xE0, 0xE0, 0xE0, 0xE0]), (8, [0x1E])];

    [Fact]
    public void APatchAddsDifferencesToTheBaseAndCopiesNewBytes()
    {
        byte[] patch = Patch(Source, Target, null, [(20, 9, 0)], Runs, Encoding.ASCII.GetBytes(" and more"));
        Assert.Equal(Target, KernelPatch.Apply(Source, patch));
    }

    [Fact]
    public void ARunOfDifferencesGoesOnAcrossControls()
    {
        // The first run (6..11) crosses from the first control (0..8) into the second, which follows a copy
        byte[] target = Encoding.ASCII.GetBytes("hello WO--RLD, kernel? and more");
        byte[] patch = Patch(Source, target, null, [(8, 2, 0), (12, 9, 0)], Runs, Encoding.ASCII.GetBytes("-- and more"));
        Assert.Equal(target, KernelPatch.Apply(Source, patch));
    }

    [Fact]
    public void AControlSeeksInTheBase()
    {
        // "kernel" (13..19), back to "hello " (0..6), on to "world" (6..11)
        byte[] target = Encoding.ASCII.GetBytes("kernel: hello world");
        // (a control that adds nothing moves to 13 first)
        byte[] patch = Patch(Source, target, null, [(0, 0, 13), (6, 2, -19), (6, 0, 0), (5, 0, 0)], [], Encoding.ASCII.GetBytes(": "));
        Assert.Equal(target, KernelPatch.Apply(Source, patch));
    }

    [Fact]
    public void APatchForAnotherBaseIsRefused()
    {
        byte[] patch = Patch(Source, Target, null, [(20, 9, 0)], Runs, Encoding.ASCII.GetBytes(" and more"));
        byte[] other = [.. Source];
        other[3] ^= 1;
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(other, patch));
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source.AsSpan(1), patch));
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source, Encoding.ASCII.GetBytes("KWP2 is not a patch at all, and long enough for a header to be read from it without running out of bytes")));
        // Without the check, the result's hash still has to match
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(other, Patch(Source, Target, null, [(20, 9, 0)], Runs, Encoding.ASCII.GetBytes(" and more"), SHA256.HashData(other))));
    }

    [Fact]
    public void ADamagedPatchIsRefused()
    {
        byte[] patch = Patch(Source, Target, null, [(20, 9, 0)], Runs, Encoding.ASCII.GetBytes(" and more"));
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source, patch.AsSpan(0, patch.Length - 3)));
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source, [.. patch, 0]));
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source, patch.AsSpan(0, 40)));
        // A control that reads past the base
        Assert.Throws<InvalidDataException>(() => KernelPatch.Apply(Source, Patch(Source, Target, null, [(21, 8, 0)], Runs, Encoding.ASCII.GetBytes("and more"))));
    }

    /// <summary>A module of three functions; only its code section matters here, the indices need not exist.</summary>
    private static byte[] Module(byte[] body) =>
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x08, 0x02, 0x60, 0x00, 0x00, 0x60, 0x01, 0x7F, 0x00,   // types: () and (i32)
        0x03, 0x04, 0x03, 0x00, 0x00, 0x00,                           // three functions
        0x0A, (byte)(body.Length + 9), 0x03, (byte)(body.Length + 1), 0x00, .. body, 0x02, 0x00, 0x0B, 0x02, 0x00, 0x0B,
        0x00, 0x05, 0x04, (byte)'t', (byte)'a', (byte)'i', (byte)'l', // a custom section after the code
    ];

    [Fact]
    public void ARemapRenumbersTheBaseBeforeTheDifferences()
    {
        // call 2; global.get 1; drop; i32.const 1000; i32.load offset=2000; drop; i32.const 0; call_indirect (type 1);
        // i32.const 5000 (outside the range); block (type 1) end; i64.const 2999; drop; end
        byte[] source = Module([0x10, 0x02, 0x23, 0x01, 0x1A, 0x41, 0xE8, 0x07, 0x28, 0x02, 0xD0, 0x0F, 0x1A, 0x41, 0x00, 0x11, 0x01, 0x00,
            0x41, 0x88, 0x27, 0x02, 0x01, 0x0B, 0x42, 0xB7, 0x17, 0x1A, 0x0B]);
        // Functions 0, 1, 2 become 0, 1, 5; globals 0, 1 become 0, 3; types 0, 1 become 0, 2; data at 1000..3000 moves up by 70000
        var remap = new List<byte>();
        Uleb(remap, 3); Zig(remap, 0); Zig(remap, 0); Zig(remap, 3);
        Uleb(remap, 2); Zig(remap, 0); Zig(remap, 2);
        Uleb(remap, 2); Zig(remap, 0); Zig(remap, 1);
        Uleb(remap, 1); Uleb(remap, 1000); Uleb(remap, 2000); Zig(remap, 70000);
        byte[] target = Module([0x10, 0x05, 0x23, 0x03, 0x1A, 0x41, 0xD8, 0xAA, 0x04, 0x28, 0x02, 0xC0, 0xB2, 0x04, 0x1A, 0x41, 0x00, 0x11, 0x02, 0x00,
            0x41, 0x88, 0x27, 0x02, 0x02, 0x0B, 0x42, 0xA7, 0xBA, 0x04, 0x1A, 0x0B]);

        // Renumbered, the base is the target already: the patch adds all of it and changes nothing
        byte[] patch = Patch(source, target, [.. remap], [(target.Length, 0, 0)], [], []);
        Assert.Equal(target, KernelPatch.Apply(source, patch));
    }

    [Fact]
    public void TheSmpKernelOfABundleIsItsKernelPatchedWithItsOtherSections()
    {
        static byte[] Custom(string name, byte[] data) => [0x00, (byte)(name.Length + 1 + data.Length), (byte)name.Length, .. Encoding.ASCII.GetBytes(name), .. data];
        byte[] header = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];
        byte[] types = [0x01, 0x04, 0x01, 0x60, 0x00, 0x00];
        byte[] other = Custom("name", [1, 2, 3]);
        byte[] kernel = [.. header, .. types, .. other];
        // The SMP kernel: the type section's function type takes an i32
        byte[] smp = [.. header, 0x01, 0x05, 0x01, 0x60, 0x01, 0x7F, 0x00, .. other];
        byte[] patch = Patch(kernel, smp, null, [(8, 7, 6), (other.Length, 0, 0)], [], [0x01, 0x05, 0x01, 0x60, 0x01, 0x7F, 0x00]);
        byte[] initrd = Custom("unkernel.initrd", [9, 9]), cmdline = Custom("unkernel.cmdline", Encoding.ASCII.GetBytes("quiet"));

        byte[] bundle = [.. header, .. types, .. initrd, .. other, .. cmdline, .. Custom(KernelPatch.SmpPatchSection, patch)];
        Assert.Equal((byte[])[.. smp, .. initrd, .. cmdline], KernelPatch.SmpKernelFromBundle(bundle));
        // A bundle without the patch has no SMP kernel
        Assert.Null(KernelPatch.SmpKernelFromBundle([.. header, .. types, .. initrd]));
    }
}

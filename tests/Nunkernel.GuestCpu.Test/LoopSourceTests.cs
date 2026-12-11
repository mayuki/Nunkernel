using System.Text;
using System.Text.RegularExpressions;

namespace Nunkernel.GuestCpu.Test;

/// <summary>
/// The interpreter's loop of an engine that makes no blocks (kernel/cpu/CpuEngine.Interpreter.Alone.g.cs) is
/// written out from the loop itself (CpuEngine.Interpreter.cs, <c>Loop</c>): the same forms, of which those that
/// run most end each in their own jump by the next op's form, where the loop has one jump for all. A CPU that
/// predicts a jump by where it is from (one of many targets, badly) predicts each of those by what follows that
/// form. The file is made here, so that it cannot be another loop than the one it is made from: this test fails
/// when it is, and writes the file when NUNKERNEL_WRITE_LOOP is 1.
/// </summary>
public class LoopSourceTests
{
    private const string Head = "        Op* op = (Op*)(toOp + ((nint)at << 2));\n        switch ((Kind)op->Kind)\n        {\n";
    private const string Rest = "            // (From its word: an instruction without a form here)\n            case Kind.Slow:";
    private const string Tail = "    next:\n        at += 4;\n        if (--left != 0) goto top;\n        // The last of the instructions asked for\n";
    private const string Most = "        // The forms that run most, each of which ends in its own jump among them\n";

    private static string Cpu()
    {
        string? at = AppContext.BaseDirectory;
        while (at is not null && !File.Exists(Path.Combine(at, "kernel", "cpu", "CpuEngine.Interpreter.cs"))) at = Path.GetDirectoryName(at);
        Assert.SkipWhen(at is null, "the engine's sources are not beside the tests");
        return Path.Combine(at!, "kernel", "cpu");
    }

    /// <summary>The loop with its own jumps, as source, from the loop's and the forms that run most.</summary>
    private static string Make(string source, string forms)
    {
        // The loop: from its attributes' place to the brace that ends it
        int start = source.IndexOf("    private static Why Loop(ulong* x, byte* state, Lap* lap)\n", StringComparison.Ordinal);
        int end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal) + "\n    }\n".Length;
        string loop = source[start..end];
        // The forms that run most: the enum's line under the words that say so
        int most = forms.IndexOf(Most, StringComparison.Ordinal) + Most.Length;
        HashSet<string> hot = [.. forms[most..forms.IndexOf('\n', most)].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

        int a = loop.IndexOf(Head, StringComparison.Ordinal), b = loop.IndexOf(Rest, StringComparison.Ordinal), c = loop.IndexOf(Tail, b, StringComparison.Ordinal);
        Assert.True(start >= 0 && most >= Most.Length && a >= 0 && b > a && c > b, "the loop is not written as this test knows it");
        // Each form's code, by the form
        string[] parts = Regex.Split(loop[(a + Head.Length)..b], @"^            case Kind\.(\w+):", RegexOptions.Multiline);
        List<(string Kind, string Code)> cases = [];
        for (int i = 1; i < parts.Length; i += 2) cases.Add((parts[i], parts[i + 1]));

        string all = "switch ((Kind)op->Kind) { " + string.Join(" ", cases.Select(k => $"case Kind.{k.Kind}: goto {k.Kind}_;")) + " default: why = Why.Slow; goto back; }";
        string among = "switch ((Kind)op->Kind) { " + string.Join(" ", cases.Where(k => hot.Contains(k.Kind)).Select(k => $"case Kind.{k.Kind}: goto {k.Kind}_;")) + " default: goto top; }";
        var made = new StringBuilder();
        made.Append("        op = (Op*)(toOp + ((nint)at << 2));\n        ").Append(all).Append('\n');
        foreach (var (kind, code) in cases)
        {
            bool own = hot.Contains(kind), goesOn = code.Contains("break;"), jumps = code.Contains("goto jump;");
            string text = code.Replace("break;", $"goto {kind}_n;");
            if (jumps && own) text = text.Replace("goto jump;", $"goto {kind}_j;");
            made.Append($"    {kind}_:\n        {{{text.TrimEnd()}\n        }}\n");
            if (jumps && own)
            {
                // The loop's `jump`, as two ways on, each with its own jump by the next op's form: not taken
                // (the form's way to the next instruction, below), and taken. The host predicts which, as it
                // does any branch, and then what follows a branch of this form that was taken, or one that was not.
                made.Append($$"""
                        {{kind}}_j:
                            if (isTaken == 0) goto {{kind}}_n;
                            {
                                byte* to = at + by;
                                if (!lap->Plain || (((nint)to ^ (nint)at) & ~(nint)0xFFF) != 0)
                                {
                                    target = (ulong)((nint)at + toPc + by);
                                    goto taken;
                                }
                                at = to;
                                lap->More++;
                                if (--left == 0 || **(uint**)(state + SIrq) != 0 || *(int*)(state + SPoll) != 0) goto done;
                                op = (Op*)(toOp + ((nint)at << 2));
                                {{among}}
                            }

                    """);
                goesOn = true;
            }
            if (!goesOn) continue;
            if (own)
            {
                made.Append($$"""
                        {{kind}}_n:
                            at += 4;
                            if (--left == 0) goto done;
                            op = (Op*)(toOp + ((nint)at << 2));
                            {{among}}

                    """);
            }
            else made.Append($"    {kind}_n:\n        goto next;\n");
        }
        string body = loop[..a] + made + "    next:\n        at += 4;\n        if (--left != 0) goto top;\n    done:\n        // The last of the instructions asked for\n" + loop[(c + Tail.Length)..];
        body = body.Replace("    private static Why Loop(ulong* x, byte* state, Lap* lap)\n", "    [MethodImpl(MethodImplOptions.AggressiveOptimization)]\n    private static Why LoopAlone(ulong* x, byte* state, Lap* lap)\n");
        body = body.Replace("        nint by, isTaken;\n", "        nint by, isTaken;\n        Op* op;\n");
        return $$"""
            // SPDX-License-Identifier: GPL-2.0-or-later
            // Copyright (C) 2026 Mayuki Sawatari
            // <auto-generated>
            // Made from CpuEngine.Interpreter.cs (Loop) by tests/Nunkernel.GuestCpu.Test/LoopSourceTests.cs, which writes it
            // when NUNKERNEL_WRITE_LOOP is 1 and fails when it is not what the loop makes. Not to be changed here.
            // </auto-generated>
            #nullable enable
            #pragma warning disable CS0162, CS0164 // (what of the loop only the loop's one jump reached)
            using System.Buffers.Binary;
            using System.Numerics;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;

            namespace Nunkernel.GuestCpu;

            public sealed unsafe partial class CpuEngine
            {
                /// <summary>
                /// <see cref="Loop"/> for an engine that makes no blocks: each of the forms that run most ends in its own jump
                /// by the next op's form, among those forms. It is compiled once, with every optimization (its many ways back
                /// would have the tiers compile it many times).
                /// </summary>

            """ + body + "}\n";
    }

    [Fact]
    public void TheLoopWithItsOwnJumpsIsMadeFromTheLoop()
    {
        string cpu = Cpu(), path = Path.Combine(cpu, "CpuEngine.Interpreter.Alone.g.cs");
        string made = Make(File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.cs")).ReplaceLineEndings("\n"),
            File.ReadAllText(Path.Combine(cpu, "CpuEngine.Interpreter.Decode.cs")).ReplaceLineEndings("\n"));
        if (Environment.GetEnvironmentVariable("NUNKERNEL_WRITE_LOOP") == "1") File.WriteAllText(path, made);
        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == made,
            "kernel/cpu/CpuEngine.Interpreter.Alone.g.cs is not what CpuEngine.Interpreter.cs's loop makes: run this test with NUNKERNEL_WRITE_LOOP=1 and build again");
    }
}

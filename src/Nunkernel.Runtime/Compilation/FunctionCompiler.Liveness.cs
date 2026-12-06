using Nunkernel.Runtime.Wasm;

namespace Nunkernel.Runtime.Compilation;

/// <summary>
/// The liveness of a split function's locals, for what a region's call passes (<see cref="EmitSplitRegion"/>): a local
/// is live at a point if some path from there reads it before it is assigned. A region needs only the locals live
/// where it starts, and the caller only those that are live where the region leaves for.
/// </summary>
internal sealed partial class FunctionCompiler
{
    /// <summary>The locals live where a region starts, and where it ends or branches to (bit sets, one bit per Wasm local).</summary>
    private sealed record RegionLiveness(ulong[] In, ulong[] Out);

    private Dictionary<int, RegionLiveness>? _liveness; // by the region's start

    private enum Flow : byte { Get, Set, Block, Loop, If, Else, End, Br, BrIf, BrTable, Leave, RegionStart, RegionStop }

    /// <summary>What matters of an instruction: a local, a label's depth, the index of a table's targets, a loop's or a region's index.</summary>
    private readonly record struct FlowEvent(Flow Kind, int Operand);

    /// <summary>A construct around the point the backwards pass is at: what is live where a branch to its label goes.</summary>
    private struct FlowFrame
    {
        public ulong[] Label;
        public ulong[]? ElseStart; // of an if with an else: live at the start of the else arm
    }

    private const int Other = -1, FunctionEnd = -2;

    private static bool IsLive(ulong[] set, int local) => (set[local >> 6] >> (local & 63) & 1) != 0;

    /// <summary>
    /// Liveness at the starts and the leaving points of <paramref name="regions"/>. One pass backwards over the
    /// function's structure gives it but for loops, whose labels are live with what is live at their heads: the pass
    /// repeats until those sets stay as they are (once more per level of nested loops at most).
    /// </summary>
    private Dictionary<int, RegionLiveness> FindLiveness(Dictionary<int, Region> regions)
    {
        // The events, in code order: region boundaries are events of their own, before the instruction at that offset
        var ordered = regions.Values.OrderBy(r => r.Start).ToArray();
        var starts = new Dictionary<int, int>(ordered.Length);
        var stops = new Dictionary<int, int>(ordered.Length);
        for (int r = 0; r < ordered.Length; r++)
        {
            starts[ordered[r].Start] = r;
            stops[ordered[r].Stop] = r;
        }
        var events = new List<FlowEvent>(_body.Code.Length / 4);
        var tables = new List<uint[]>();
        var openers = new Stack<int>(); // per open construct: the loop's index, or Other
        int loops = 0;
        var reader = new InstructionReader(_body.Code.Span);
        while (reader.Read(out var ins))
        {
            if (stops.TryGetValue(ins.Offset, out int stopped)) events.Add(new(Flow.RegionStop, stopped));
            if (starts.TryGetValue(ins.Offset, out int started)) events.Add(new(Flow.RegionStart, started));
            switch (ins.Opcode)
            {
                case 0x02: openers.Push(Other); events.Add(new(Flow.Block, 0)); break;
                case 0x03: openers.Push(loops); events.Add(new(Flow.Loop, loops++)); break;
                case 0x04: openers.Push(Other); events.Add(new(Flow.If, 0)); break;
                case 0x05: events.Add(new(Flow.Else, 0)); break;
                // An end's operand: the index of the loop it ends, Other for a block or an if, or the function's own
                case 0x0B: events.Add(new(Flow.End, openers.Count > 0 ? openers.Pop() : FunctionEnd)); break;
                case 0x0C: events.Add(new(Flow.Br, (int)ins.Imm)); break;
                case 0x0D: events.Add(new(Flow.BrIf, (int)ins.Imm)); break;
                case 0x0E:
                    events.Add(new(Flow.BrTable, tables.Count));
                    tables.Add([.. ins.Targets]);
                    break;
                case 0x00 or 0x0F or 0x12 or 0x13: events.Add(new(Flow.Leave, 0)); break;
                case 0x20: events.Add(new(Flow.Get, (int)ins.Imm)); break;
                case 0x21 or 0x22: events.Add(new(Flow.Set, (int)ins.Imm)); break;
            }
        }

        int words = (_localTypes.Length + 63) >> 6;
        var heads = new ulong[loops][];
        for (int i = 0; i < loops; i++) heads[i] = new ulong[words];
        var liveIn = new ulong[ordered.Length][];
        var liveOut = new ulong[ordered.Length][];
        var live = new ulong[words];
        var frames = new List<FlowFrame>(64);
        bool changed;
        do
        {
            changed = false;
            Array.Clear(live);
            frames.Clear();
            frames.Add(new FlowFrame { Label = new ulong[words] }); // the function's label: a return, nothing is live
            int region = -1, outside = 0;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                var (kind, operand) = events[i];
                switch (kind)
                {
                    case Flow.Get:
                        live[operand >> 6] |= 1UL << (operand & 63);
                        break;
                    case Flow.Set:
                        live[operand >> 6] &= ~(1UL << (operand & 63));
                        break;
                    case Flow.End when operand == FunctionEnd:
                        Array.Clear(live);
                        break;
                    // Backwards, a construct opens at its end. A loop's label is its head; the others' is here
                    case Flow.End:
                        frames.Add(new FlowFrame { Label = operand == Other ? [.. live] : heads[operand] });
                        break;
                    case Flow.Else:
                        {
                            var f = frames[^1];
                            f.ElseStart = [.. live];
                            frames[^1] = f;
                            f.Label.CopyTo(live, 0); // the then arm ends where the if does
                            break;
                        }
                    case Flow.If:
                        {
                            // The condition chooses between the then arm and the else arm (or the end)
                            var f = frames[^1];
                            Or(live, f.ElseStart ?? f.Label);
                            frames.RemoveAt(frames.Count - 1);
                            break;
                        }
                    case Flow.Block:
                        frames.RemoveAt(frames.Count - 1);
                        break;
                    case Flow.Loop:
                        {
                            var head = heads[operand];
                            for (int w = 0; w < words; w++)
                            {
                                if ((live[w] & ~head[w]) == 0) continue;
                                head[w] |= live[w];
                                changed = true;
                            }
                            frames.RemoveAt(frames.Count - 1);
                            break;
                        }
                    case Flow.Br:
                        Target(operand).CopyTo(live, 0);
                        break;
                    case Flow.BrIf:
                        Or(live, Target(operand));
                        break;
                    case Flow.BrTable:
                        Array.Clear(live);
                        foreach (uint depth in tables[operand]) Or(live, Target((int)depth));
                        break;
                    case Flow.Leave:
                        Array.Clear(live);
                        break;
                    case Flow.RegionStop:
                        // What follows the region's last instruction
                        region = operand;
                        outside = frames.Count;
                        liveOut[region] = [.. live];
                        break;
                    case Flow.RegionStart:
                        liveIn[operand] = [.. live];
                        region = -1;
                        break;
                }
            }

            // The label a branch of that depth goes to; from inside a region to a label around it, the region leaves for it
            ulong[] Target(int depth)
            {
                int frame = frames.Count - 1 - depth;
                var label = frames[frame].Label;
                if (region >= 0 && frame < outside) Or(liveOut[region], label);
                return label;
            }
        } while (changed);

        var result = new Dictionary<int, RegionLiveness>(ordered.Length);
        for (int r = 0; r < ordered.Length; r++) result[ordered[r].Start] = new RegionLiveness(liveIn[r], liveOut[r]);
        return result;

        static void Or(ulong[] into, ulong[] from)
        {
            for (int w = 0; w < into.Length; w++) into[w] |= from[w];
        }
    }
}

using System.Security.Cryptography;

namespace Nunkernel.Host;

/// <summary>
/// Kernel patches (KWP1, made by upstream's kernel/tools/kwdiff.mjs): how one bundle carries the UP kernel and the SMP
/// kernel. The bundle's custom section <see cref="SmpPatchSection"/> holds the difference from its kernel to the SMP
/// build of the same tree: tables that renumber the base's function, global and type indices and its data addresses
/// to the target's (so that the two modules' code is the same bytes wherever they do the same), then a byte
/// difference in the manner of bsdiff. The counterpart of upstream js/core/kpatch.ts and js/core/kremap.ts.
/// </summary>
public static class KernelPatch
{
    /// <summary>The custom section of a bundle with the patch from its kernel to the SMP kernel.</summary>
    public const string SmpPatchSection = "unkernel.kernel.smp.kwpatch";

    private const string BundlePrefix = "unkernel.";

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        public int Position;

        public long Uleb()
        {
            long value = 0;
            int shift = 0;
            byte b;
            do
            {
                if (Position >= _bytes.Length || shift > 56) throw new InvalidDataException("kernel patch: truncated");
                b = _bytes[Position++];
                value |= (long)(b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            return value;
        }

        public long Zig()
        {
            long v = Uleb();
            return (v & 1) != 0 ? -(v + 1) / 2 : v / 2;
        }

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || Position + count > _bytes.Length) throw new InvalidDataException("kernel patch: truncated");
            var taken = _bytes.Slice(Position, count);
            Position += count;
            return taken;
        }
    }

    /// <summary>The index maps of a patch: an entry for every index of the base, and data ranges that move.</summary>
    private sealed record Remap(int[] Functions, int[] Globals, int[] Types, (long Start, long End, long Delta)[] Data);

    /// <summary>
    /// The target module's bytes from the base module's and the patch.
    /// </summary>
    /// <param name="verify">Compare the SHA-256 of the base and of the result with the patch's.</param>
    /// <exception cref="InvalidDataException">The patch is damaged, or it was not made for this base.</exception>
    public static byte[] Apply(ReadOnlySpan<byte> @base, ReadOnlySpan<byte> patch, bool verify = true)
    {
        var r = new Reader(patch);
        var magic = r.Take(4);
        if (!magic.SequenceEqual("KWP1"u8)) throw new InvalidDataException("kernel patch: not a KWP1 patch");
        long flags = r.Uleb(), baseLength = r.Uleb(), targetLength = r.Uleb();
        var baseHash = r.Take(32);
        var targetHash = r.Take(32);
        if (@base.Length != baseLength) throw new InvalidDataException($"kernel patch: the base is {@base.Length} bytes, the patch wants {baseLength}");
        if (targetLength is < 0 or > int.MaxValue) throw new InvalidDataException("kernel patch: corrupt header");
        if (verify && !SHA256.HashData(@base).AsSpan().SequenceEqual(baseHash))
            throw new InvalidDataException("kernel patch: the base module is not the one the patch was made for");

        var source = @base;
        if ((flags & 1) != 0) source = ApplyRemap(@base, DecodeRemap(ref r));

        long count = r.Uleb();
        if (count > patch.Length) throw new InvalidDataException("kernel patch: corrupt control");
        var controls = new (long Add, long Copy, long Seek)[count];
        long addTotal = 0, copyTotal = 0;
        for (int i = 0; i < controls.Length; i++)
        {
            controls[i] = (r.Uleb(), r.Uleb(), r.Zig());
            addTotal += controls[i].Add;
            copyTotal += controls[i].Copy;
        }
        // The bytes to copy are the patch's tail; the difference runs before them are read while the controls are walked
        long extraStart = patch.Length - copyTotal;
        if (extraStart < r.Position) throw new InvalidDataException("kernel patch: corrupt extra bytes");

        var output = new byte[targetLength];
        long o = 0, op = 0, dp = 0, ep = extraStart, diffAt = 0;
        int literalEnd = r.Position;
        foreach (var (add, copy, seek) in controls)
        {
            if (add < 0 || copy < 0 || o + add + copy > output.Length || op < 0 || op + add > source.Length) throw new InvalidDataException("kernel patch: corrupt control");
            source.Slice((int)op, (int)add).CopyTo(output.AsSpan((int)o));
            // A run of differences can go on across control entries
            long end = dp + add;
            while (diffAt < end)
            {
                if (r.Position == literalEnd)
                {
                    diffAt += r.Uleb();
                    long literal = r.Uleb();
                    if (diffAt + literal > addTotal) throw new InvalidDataException("kernel patch: corrupt difference bytes");
                    if (r.Position + literal > extraStart) throw new InvalidDataException("kernel patch: truncated (its difference runs reach into the extra bytes at its end)");
                    literalEnd = r.Position + (int)literal;
                }
                long changed = Math.Min(end - diffAt, literalEnd - r.Position);
                if (changed <= 0) continue;
                var differences = patch.Slice(r.Position, (int)changed);
                var at = output.AsSpan((int)(o + (diffAt - dp)), (int)changed);
                for (int k = 0; k < at.Length; k++) at[k] += differences[k];
                diffAt += changed;
                r.Position += (int)changed;
            }
            o += add;
            op += add;
            dp = end;
            patch.Slice((int)ep, (int)copy).CopyTo(output.AsSpan((int)o));
            o += copy;
            ep += copy;
            op += seek;
        }
        if (r.Position != extraStart) throw new InvalidDataException("kernel patch: bytes left between its difference runs and its extra bytes");
        if (o != output.Length) throw new InvalidDataException("kernel patch: short output");
        if (verify && !SHA256.HashData(output).AsSpan().SequenceEqual(targetHash))
            throw new InvalidDataException("kernel patch: the result does not match the patch's hash");
        return output;
    }

    /// <summary>
    /// The SMP kernel from a bundle that carries a patch for it: the bundle's kernel (every section but the
    /// unkernel.* ones) patched, followed by the bundle's other unkernel.* sections (the initramfs, the command line,
    /// the data disk template), so that it is read as the bundle is. Null if the bundle has no patch.
    /// </summary>
    /// <exception cref="InvalidDataException">The patch is damaged, or it is not for this bundle's kernel.</exception>
    public static byte[]? SmpKernelFromBundle(ReadOnlySpan<byte> bundle, bool verify = true)
    {
        ReadOnlySpan<byte> patch = default;
        bool found = false;
        var kernel = new List<(int Start, int End)> { (0, 8) };
        var extra = new List<(int Start, int End)>();
        foreach (var (id, start, payload, end) in Sections(bundle))
        {
            if (id == 0)
            {
                int p = payload;
                int length = (int)ReadUleb(bundle, ref p);
                if (length < 0 || p + length > end) throw new InvalidDataException("kernel bundle: bad custom section");
                var name = bundle.Slice(p, length);
                if (name.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(SmpPatchSection)))
                {
                    patch = bundle[(p + length)..end];
                    found = true;
                    continue;
                }
                if (name.StartsWith(System.Text.Encoding.ASCII.GetBytes(BundlePrefix)))
                {
                    extra.Add((start, end));
                    continue;
                }
            }
            kernel.Add((start, end));
        }
        if (!found) return null;

        byte[] smp = Apply(Concat(bundle, kernel), patch, verify);
        byte[] rest = Concat(bundle, extra);
        return [.. smp, .. rest];

        static byte[] Concat(ReadOnlySpan<byte> bytes, List<(int Start, int End)> parts)
        {
            var result = new byte[parts.Sum(p => p.End - p.Start)];
            int at = 0;
            foreach (var (start, end) in parts)
            {
                bytes[start..end].CopyTo(result.AsSpan(at));
                at += end - start;
            }
            return result;
        }
    }

    // ---- Renumbering (upstream js/core/kremap.ts) ----

    private static Remap DecodeRemap(ref Reader r)
    {
        int[] functions = Map(ref r), globals = Map(ref r), types = Map(ref r);
        var data = new (long, long, long)[CheckCount(r.Uleb())];
        long at = 0;
        for (int i = 0; i < data.Length; i++)
        {
            long start = at += r.Uleb();
            long end = at += r.Uleb();
            data[i] = (start, end, r.Zig());
        }
        return new Remap(functions, globals, types, data);

        // Each map: a count, then for every index the zigzag difference from the entry before it plus one
        static int[] Map(ref Reader r)
        {
            var map = new int[CheckCount(r.Uleb())];
            long previous = -1;
            for (int i = 0; i < map.Length; i++) map[i] = (int)(previous = previous + 1 + r.Zig());
            return map;
        }

        static int CheckCount(long count) => count is >= 0 and < 1 << 24 ? (int)count : throw new InvalidDataException("kernel patch: corrupt index maps");
    }

    /// <summary>Section boundaries of a module: the id, the start, the start of the payload and the end.</summary>
    private static List<(int Id, int Start, int Payload, int End)> Sections(ReadOnlySpan<byte> module)
    {
        var sections = new List<(int, int, int, int)>();
        int p = 8;
        while (p < module.Length)
        {
            int start = p, id = module[p++];
            long size = ReadUleb(module, ref p);
            if (size < 0 || p + size > module.Length) throw new InvalidDataException("kernel patch: a section runs past the module's end");
            sections.Add((id, start, p, p + (int)size));
            p += (int)size;
        }
        return sections;
    }

    private static long ReadUleb(ReadOnlySpan<byte> bytes, ref int p)
    {
        long value = 0;
        int shift = 0;
        byte b;
        do
        {
            if (p >= bytes.Length || shift > 56) throw new InvalidDataException("kernel patch: truncated");
            b = bytes[p++];
            value |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        return value;
    }

    /// <summary>A signed LEB128 of at most seven bytes (49 bits); a longer one is skipped and reported as not small.</summary>
    private static long ReadSleb(ReadOnlySpan<byte> bytes, ref int p, out bool small)
    {
        int start = p;
        long value = 0;
        int shift = 0;
        byte b;
        do
        {
            b = bytes[p++];
            if (p - start > 7)
            {
                while ((b & 0x80) != 0) b = bytes[p++];
                small = false;
                return 0;
            }
            value |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if ((b & 0x40) != 0) value -= 1L << shift;
        small = true;
        return value;
    }

    private enum Immediate { Function, Global, Type, BlockType, Const, Offset }

    /// <summary>The base module with its code section's indices and data addresses renumbered; everything else as it is.</summary>
    private static ReadOnlySpan<byte> ApplyRemap(ReadOnlySpan<byte> module, Remap map)
    {
        var sections = Sections(module);
        int code = sections.FindIndex(s => s.Id == 10);
        if (code < 0) return module;
        var (_, codeStart, codePayload, codeEnd) = sections[code];

        var output = new Output(module.Length + (1 << 16));
        output.Bytes(module[..(codeStart + 1)]);
        int codeWidth = codePayload - codeStart - 1;
        int codeSize = output.ReserveSize(codeWidth);
        int p = codePayload;
        long functions = ReadUleb(module, ref p);
        output.Uleb(functions);
        // The ranges are sorted and disjoint: the first start and the last end bound every address that moves
        long dataLow = map.Data.Length > 0 ? map.Data[0].Start : long.MaxValue, dataHigh = map.Data.Length > 0 ? map.Data[^1].End : long.MinValue;

        for (long i = 0; i < functions; i++)
        {
            int sizeAt = p;
            int size = (int)ReadUleb(module, ref p);
            int start = p, end = p + size;
            if (size < 0 || end > codeEnd) throw new InvalidDataException("kernel patch: a function body runs past the code section");
            int width = start - sizeAt;
            int bodySize = output.ReserveSize(width);
            int last = start;

            // The body's instructions: every index or address immediate that the maps change is written anew
            long locals = ReadUleb(module, ref p);
            for (long l = 0; l < locals; l++)
            {
                ReadUleb(module, ref p);
                p++;
            }
            while (p < end)
            {
                byte op = module[p++];
                if (op <= 0x01 || op is 0x05 or 0x0B or 0x0F or 0x1A or 0x1B or 0xD1 || (op >= 0x45 && op <= 0xC4)) continue;
                switch (op)
                {
                    case 0x02 or 0x03 or 0x04:
                        {
                            byte b = module[p];
                            if (b == 0x40 || (b >= 0x6F && b <= 0x7F)) p++;
                            else
                            {
                                int s = p;
                                long type = ReadSleb(module, ref p, out _);
                                Rewrite(Immediate.BlockType, type, s, p, module);
                            }
                            break;
                        }
                    case 0x0C or 0x0D or 0x20 or 0x21 or 0x22 or 0x25 or 0x26 or 0x3F or 0x40:
                        ReadUleb(module, ref p);
                        break;
                    case 0x0E:
                        for (long n = ReadUleb(module, ref p); n >= 0; n--) ReadUleb(module, ref p);
                        break;
                    case 0x10 or 0x12 or 0xD2:
                        {
                            int s = p;
                            Rewrite(Immediate.Function, ReadUleb(module, ref p), s, p, module);
                            break;
                        }
                    case 0x11 or 0x13:
                        {
                            int s = p;
                            Rewrite(Immediate.Type, ReadUleb(module, ref p), s, p, module);
                            ReadUleb(module, ref p);
                            break;
                        }
                    case 0x1C:
                        p += (int)ReadUleb(module, ref p);
                        break;
                    case 0x23 or 0x24:
                        {
                            int s = p;
                            Rewrite(Immediate.Global, ReadUleb(module, ref p), s, p, module);
                            break;
                        }
                    case 0x41 or 0x42:
                        {
                            int s = p;
                            long value = ReadSleb(module, ref p, out bool small);
                            if (small && value >= dataLow && value < dataHigh) Rewrite(Immediate.Const, value, s, p, module);
                            break;
                        }
                    case 0x43: p += 4; break;
                    case 0x44: p += 8; break;
                    case 0xD0: p++; break;
                    case 0xFC:
                        {
                            long sub = ReadUleb(module, ref p);
                            if (sub <= 7) break;
                            if (sub is 9 or 11 or 13 or 15 or 16 or 17) ReadUleb(module, ref p);
                            else if (sub is 8 or 10 or 12 or 14)
                            {
                                ReadUleb(module, ref p);
                                ReadUleb(module, ref p);
                            }
                            else throw new InvalidDataException($"kernel patch: unknown opcode 0xfc {sub}");
                            break;
                        }
                    case 0xFE:
                        if (ReadUleb(module, ref p) == 3) p++;
                        else MemoryArgument(module);
                        break;
                    case >= 0x28 and <= 0x3E:
                        MemoryArgument(module);
                        break;
                    default:
                        throw new InvalidDataException($"kernel patch: unknown opcode 0x{op:x} at {p - 1}");
                }
            }
            output.Bytes(module[last..end]);
            output.FinishSize(bodySize, width);
            p = end;

            void MemoryArgument(ReadOnlySpan<byte> module)
            {
                long align = ReadUleb(module, ref p);
                if ((align & 0x40) != 0) ReadUleb(module, ref p); // a memory index
                int s = p;
                long offset = ReadUleb(module, ref p);
                if (offset >= dataLow && offset < dataHigh) Rewrite(Immediate.Offset, offset, s, p, module);
            }

            void Rewrite(Immediate kind, long value, int s, int e, ReadOnlySpan<byte> module)
            {
                long mapped = kind switch
                {
                    Immediate.Function => Index(map.Functions, value),
                    Immediate.Global => Index(map.Globals, value),
                    Immediate.Type or Immediate.BlockType => Index(map.Types, value),
                    Immediate.Offset => MapData(map.Data, value),
                    _ => value is > 0 and <= 0xFFFFFFFF ? MapData(map.Data, value) : value,
                };
                if (mapped == value) return;
                output.Bytes(module[last..s]);
                if (kind is Immediate.Const or Immediate.BlockType) output.Sleb(mapped);
                else output.Uleb(mapped);
                last = e;
            }
        }
        output.FinishSize(codeSize, codeWidth);
        output.Bytes(module[codeEnd..]);
        return output.Written;

        static long Index(int[] table, long value) => value >= 0 && value < table.Length ? table[value] : value;
    }

    /// <summary>The address moved by the data range that holds it, or the address.</summary>
    private static long MapData((long Start, long End, long Delta)[] data, long value)
    {
        int low = 0, high = data.Length - 1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            if (value < data[mid].Start) high = mid - 1;
            else if (value >= data[mid].End) low = mid + 1;
            else return value + data[mid].Delta;
        }
        return value;
    }

    /// <summary>The rewritten module as it grows: size fields are reserved at their old width and moved if the new size needs another.</summary>
    private sealed class Output(int capacity)
    {
        private byte[] _buffer = new byte[capacity];
        private int _length;

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

        private void Grow(int more)
        {
            if (_length + more > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + more));
        }

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            Grow(bytes.Length);
            bytes.CopyTo(_buffer.AsSpan(_length));
            _length += bytes.Length;
        }

        public void Uleb(long value)
        {
            Grow(10);
            _length = WriteUleb(_length, value);
        }

        private int WriteUleb(int at, long value)
        {
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>>= 7;
                _buffer[at++] = value != 0 ? (byte)(b | 0x80) : b;
            } while (value != 0);
            return at;
        }

        public void Sleb(long value)
        {
            Grow(10);
            while (true)
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                if ((value == 0 && (b & 0x40) == 0) || (value == -1 && (b & 0x40) != 0))
                {
                    _buffer[_length++] = b;
                    return;
                }
                _buffer[_length++] = (byte)(b | 0x80);
            }
        }

        public int ReserveSize(int width)
        {
            Grow(width);
            int at = _length;
            _length += width;
            return at;
        }

        public void FinishSize(int at, int width)
        {
            int start = at + width, length = _length - start, actual = 1;
            for (int v = length; v >= 128; v >>= 7) actual++;
            int shift = actual - width;
            if (shift != 0)
            {
                if (shift > 0) Grow(shift);
                _buffer.AsSpan(start, length).CopyTo(_buffer.AsSpan(start + shift));
                _length += shift;
            }
            WriteUleb(at, length);
        }
    }
}

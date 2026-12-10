#:project ../src/Nunkernel/Nunkernel.csproj
#:property TieredPGO=false
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// The checks behind docs/host-commands.md, "What was checked": a throwaway host side of upstream's kwcmd protocol
// (vsock port 1020) and the guest's half as the bundled kwbox has it (kwbox cmd run/sync), on a booted machine.
// It is a spike, not the design's implementation: one file, no error handling beyond what the checks need.
//
//   dotnet run --file eng/host-commands-spike.cs -c Release              the base shell (kw.root=base)
//   dotnet run --file eng/host-commands-spike.cs -c Release -- alpine    Alpine (an overlay root over the distro image)
//
// The machine boots with a second cpio archive appended to the bundled initramfs, which links /usr/local/bin/boot-cmd
// (base shell) and /kw/layer/usr/local/bin/boot-cmd (the distro's overlay, whose top lower layer is /kw/layer) to
// /usr/bin/kwbox: a command at a path from the first process on, without writing the distro's root.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Nunkernel;
using Nunkernel.Devices;
using Nunkernel.Host;
using Nunkernel.Runtime.Wasm;

string? distro = args.FirstOrDefault();
string kernel = LinuxMachine.FindKernel() ?? throw new InvalidOperationException("no kernel (kernel/unkernel.wasm)");
byte[] bundled = KernelHost.GetBundledBoot(WasmModule.Parse(File.ReadAllBytes(kernel))).Initrd!;
byte[] links = Cpio.Build(
    ("usr/local", 0x41ED, null), ("usr/local/bin", 0x41ED, null),
    ("usr/local/bin/boot-cmd", 0xA1FF, "/usr/bin/kwbox"),
    ("kw/layer/usr/local/bin/boot-cmd", 0xA1FF, "/usr/bin/kwbox"));

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = kernel,
    DistroImage = distro is null ? null : await DistroImages.FetchAsync(distro),
    ExtraCommandLine = distro is null ? "kw.root=base" : null,
    Initrd = [.. bundled, .. links],
});
await machine.StartAsync();
using var listener = machine.Vsock!.Listen(1020, c => _ = Kwcmd.ServeAsync(c));

async Task Check(string label, string script, GuestProcessOptions? options = null)
{
    var r = await machine.ExecuteAsync("sh", ["-c", script], (options ?? new()) with { User = options?.User ?? "root", Timeout = TimeSpan.FromSeconds(120) });
    Console.WriteLine($"--- {label}\n{r.StandardOutput}{(r.StandardError.Length > 0 ? $"[stderr]\n{r.StandardError}" : "")}");
}

const string All = "show hcat big hang die nop resetme closeonly";
await Check("no host command server on the name yet: sync, then the layout", $"ls /run/kw/bin 2>&1; kwbox cmd sync {All} && ls -l /run/kw/bin | tail -n +2 | head -3; echo PATH=$PATH");
await Check("arguments, environment, working directory, exit code", "cd /tmp && FOO=bar show a 'b c'; echo rc=$?");
await Check("a link of our own to kwbox elsewhere, and kwbox cmd run", "ln -sf /usr/bin/kwbox /usr/local/bin/show && /usr/local/bin/show x; echo rc=$?; kwbox cmd run show y; echo rc=$?");
await Check("a link chain into /run/kw/bin: the name is argv[0]'s file name", "ln -sf /run/kw/bin/show /tmp/show && /tmp/show; echo rc=$?; ln -sf /run/kw/bin/show /tmp/other && /tmp/other; echo rc=$?");
await Check("the link chain once the name is gone", $"kwbox cmd sync {All.Replace("show ", "")}; /tmp/show; echo rc=$?; kwbox cmd sync {All}");
await Check("stdin, pulled a read at a time", "printf 'abc\\ndef\\n' | hcat | tr a-z A-Z; head -c 1000000 /dev/zero | tr '\\0' a | hcat | wc -c");
await Check("4 MB of stdout", "big 4000000 | wc -c");
await Check("a reader that closes the pipe early", "big 1000000 | head -c 10; echo; echo rc=$?");
await Check("the guest process killed while the command runs", "hang & p=$!; sleep 1; kill $p; wait $p; echo rc=$?");
await Check("a command that ends its process with a signal", "die; echo rc=$?");
await Check("the host resets the connection, or closes it without EXIT", "resetme; echo rc=$?; closeonly; echo rc=$?");
await Check("an unknown name; a name the host does not serve", "nosuch; echo rc=$?; kwbox cmd sync nosuch; nosuch; echo rc=$?; kwbox cmd sync " + All);
await Check("a name kwbox refuses; sync as another user", "kwbox cmd sync 'a/b'; echo rc=$?; adduser -D -u 1234 u 2>/dev/null; su u -c 'kwbox cmd sync x'; echo rc=$?; su u -c 'show as-u'; echo rc=$?");
await Check("a link in the appended initramfs, before any sync", "ls -l /usr/local/bin/boot-cmd; /usr/local/bin/boot-cmd from-boot; echo rc=$?; boot-cmd by-path; echo rc=$?");
await Check("a container's root: chroot and new namespaces, kwbox copied in", "mkdir -p /c/bin /c/usr/bin /c/run/kw/bin && cp /bin/busybox /c/bin/ && cp /usr/bin/kwbox /c/usr/bin/ && ln -sf /usr/bin/kwbox /c/run/kw/bin/show && unshare -m -p -f chroot /c /run/kw/bin/show in-chroot; echo rc=$?");
await Check("binfmt_misc with kwbox as the interpreter (flags PF)", "printf '%s' ':kwcmd:M::#!kwcmd\\x0a::/usr/bin/kwbox:PF' > /proc/sys/fs/binfmt_misc/register; cat /proc/sys/fs/binfmt_misc/kwcmd | head -3; printf '#!kwcmd\\n' > /c/bin/show; chmod +x /c/bin/show; chroot /c /bin/show; echo rc=$?; echo -1 > /proc/sys/fs/binfmt_misc/kwcmd");

// The cost of a call: 100 in a loop, against /bin/true (a fork and exec of busybox) and an empty loop
foreach (var (label, body) in new[] { ("host command (nop)", "nop"), ("/bin/true", "/bin/true"), ("empty loop", ":") })
{
    var sw = Stopwatch.StartNew();
    await machine.ExecuteAsync("sh", ["-c", $"i=0; while [ $i -lt 100 ]; do {body}; i=$((i+1)); done"]);
    Console.WriteLine($"--- 100 x {label}: {sw.Elapsed.TotalMilliseconds / 100:F2} ms each (the session included)");
}

// On a terminal: what START says, and Ctrl-C while a command runs
await using (var tty = await machine.SpawnAsync("sh", [], new GuestProcessOptions { User = "root", Terminal = new GuestTerminal(100, 30) }))
{
    var output = new StreamReader(tty.StandardOutput).ReadToEndAsync();
    await tty.StandardInput.WriteAsync("show on-a-terminal; hang\n"u8.ToArray());
    await Task.Delay(1500);
    await tty.StandardInput.WriteAsync("\u0003"u8.ToArray());
    await Task.Delay(500);
    await tty.StandardInput.WriteAsync("echo rc=$?; exit\n"u8.ToArray());
    Console.WriteLine($"--- on a terminal, Ctrl-C during hang\n{(await output).Replace("\u001b[6n", "")}");
}

static class Kwcmd
{
    // Frame types: the guest sends ARG, ENV, START, then DATA (one read of its stdin) or EOF for each STDIN;
    // the host sends STDIN, DATA (stdout), STDERR, then EXIT, or ERROR instead of anything.
    const int Start = 1, Data = 2, Exit = 4, Error = 5, Eof = 7, Stderr = 8, Stdin = 9, Arg = 10, Env = 11;

    public static async Task ServeAsync(VsockConnection c)
    {
        var reader = new FrameReader(c);
        var argv = new List<string>();
        var env = new List<string>();
        byte[]? start = null;
        while (await reader.ReadAsync() is { } f)
        {
            if (f.Type == Arg) argv.Add(Encoding.UTF8.GetString(f.Payload));
            else if (f.Type == Env) env.Add(Encoding.UTF8.GetString(f.Payload));
            else if (f.Type == Start) { start = f.Payload; break; }
        }
        if (start is not { Length: >= 20 } || argv.Count == 0) { c.Reset(); return; }
        var s = start.AsSpan();
        string info = $"START v{BinaryPrimitives.ReadUInt16LittleEndian(s)} ttys={BinaryPrimitives.ReadUInt16LittleEndian(s[2..])} " +
            $"rows={BinaryPrimitives.ReadUInt16LittleEndian(s[4..])} cols={BinaryPrimitives.ReadUInt16LittleEndian(s[6..])} " +
            $"pid={BinaryPrimitives.ReadUInt32LittleEndian(s[8..])} uid={BinaryPrimitives.ReadUInt32LittleEndian(s[12..])} " +
            $"gid={BinaryPrimitives.ReadUInt32LittleEndian(s[16..])} cwd={Encoding.UTF8.GetString(s[20..])}";

        var gate = new SemaphoreSlim(1, 1);
        async Task Send(int type, ReadOnlyMemory<byte> payload)
        {
            var b = new byte[4 + payload.Length];
            b[0] = (byte)type;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)payload.Length);
            payload.Span.CopyTo(b.AsSpan(4));
            await gate.WaitAsync();
            try { await c.WriteAsync(b); } finally { gate.Release(); }
        }
        Task Out(string text) => Send(Data, Encoding.UTF8.GetBytes(text));
        async Task<byte[]?> ReadStdin()
        {
            await Send(Stdin, ReadOnlyMemory<byte>.Empty);
            while (await reader.ReadAsync() is { } f)
            {
                if (f.Type == Eof) return null;
                if (f.Type == Data) return f.Payload;
            }
            return null;
        }

        byte[] exit = [0, 0];
        var sw = Stopwatch.StartNew();
        try
        {
            switch (argv[0])
            {
                case "show" or "boot-cmd" or "other":
                    await Out($"{info}\nargv=[{string.Join(", ", argv)}] FOO={env.FirstOrDefault(e => e.StartsWith("FOO="))?[4..]} TERM={env.FirstOrDefault(e => e.StartsWith("TERM="))?[5..]} ({env.Count} variables)\n");
                    await Send(Stderr, "this is stderr\n"u8.ToArray());
                    exit = [0, 3];
                    break;
                case "hcat":
                    long total = 0, reads = 0;
                    while (await ReadStdin() is { } data)
                    {
                        total += data.Length; reads++;
                        await Send(Data, data);
                    }
                    Console.Error.WriteLine($"[host] hcat: {total} bytes in {reads} reads, {sw.Elapsed.TotalMilliseconds:F0} ms");
                    break;
                case "big":
                    long n = long.Parse(argv[1]);
                    var chunk = new byte[16384];
                    Array.Fill(chunk, (byte)'x');
                    for (long w = 0; w < n; w += chunk.Length) await Send(Data, chunk.AsMemory(0, (int)Math.Min(chunk.Length, n - w)));
                    Console.Error.WriteLine($"[host] big: {n} bytes in {sw.Elapsed.TotalMilliseconds:F0} ms");
                    break;
                case "hang":
                    var closed = await Task.WhenAny(Task.Delay(30_000), c.Closed);
                    Console.Error.WriteLine($"[host] hang: {(closed == c.Closed ? $"the guest process went away ({c.Closed.Result})" : "timed out")} after {sw.Elapsed.TotalMilliseconds:F0} ms");
                    return;
                case "die":
                    exit = [1, 0, .. "TERM"u8];
                    break;
                case "nop":
                    break;
                case "resetme":
                    await Out("partial\n");
                    c.Reset();
                    return;
                case "closeonly":
                    await Out("partial\n");
                    c.Close();
                    return;
                default:
                    await Send(Error, "the host does not provide this command"u8.ToArray());
                    c.Close();
                    return;
            }
            await Send(Exit, exit);
            c.Close();
        }
        catch (VsockException ex)
        {
            Console.Error.WriteLine($"[host] {argv[0]}: {ex.Code} after {sw.Elapsed.TotalMilliseconds:F0} ms (the guest process is gone)");
        }
    }

    sealed class FrameReader(VsockConnection c)
    {
        private readonly byte[] _buffer = new byte[65536];
        private byte[] _pending = [];

        public async ValueTask<(int Type, int Flags, byte[] Payload)?> ReadAsync()
        {
            while (true)
            {
                if (_pending.Length >= 4)
                {
                    int n = BinaryPrimitives.ReadUInt16LittleEndian(_pending.AsSpan(2));
                    if (_pending.Length >= 4 + n)
                    {
                        var f = (_pending[0], _pending[1], _pending.AsSpan(4, n).ToArray());
                        _pending = _pending.AsSpan(4 + n).ToArray();
                        return f;
                    }
                }
                int read;
                try { read = await c.ReadAsync(_buffer); } catch (VsockException) { return null; }
                if (read == 0) return null;
                _pending = [.. _pending, .. _buffer.AsSpan(0, read)];
            }
        }
    }
}

/// <summary>A newc cpio archive (what the kernel unpacks after the bundled one when they are concatenated).</summary>
static class Cpio
{
    public static byte[] Build(params (string Name, int Mode, string? LinkTarget)[] entries)
    {
        var o = new MemoryStream();
        int ino = 0x7F000000;
        void Pad() { while (o.Length % 4 != 0) o.WriteByte(0); }
        void Entry(string name, int mode, byte[] data)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name + "\0");
            o.Write(Encoding.ASCII.GetBytes($"070701{ino++:X8}{mode:X8}{0:X8}{0:X8}{1:X8}{0:X8}{data.Length:X8}{0:X8}{0:X8}{0:X8}{0:X8}{nameBytes.Length:X8}{0:X8}"));
            o.Write(nameBytes);
            Pad();
            o.Write(data);
            Pad();
        }
        foreach (var (name, mode, target) in entries) Entry(name, mode, target is null ? [] : Encoding.UTF8.GetBytes(target));
        Entry("TRAILER!!!", 0, []);
        while (o.Length % 512 != 0) o.WriteByte(0);
        return o.ToArray();
    }
}

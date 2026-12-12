using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Rulidot.Devices;

namespace Rulidot.Test;

/// <summary>
/// Host commands without a guest: the table's sessions against a scripted kwcmd on the host's end of vsock, the rules
/// for names and paths, results, and the initramfs archive the boot links go in.
/// </summary>
public class HostCommandSessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The guest's end of vsock: packets from the host by guest port.</summary>
    private sealed class FakeGuest
    {
        private readonly ConcurrentDictionary<uint, BlockingCollection<(VsockHeader Header, byte[] Payload)>> _ports = new();
        private int _nextPort = 7000;

        public FakeGuest()
        {
            Host = new VsockHost(packet =>
            {
                var h = VsockHeader.Read(packet);
                Queue(h.DstPort).Add((h, packet[VsockHeader.Size..]));
            }, _ => { });
            Host.DeviceReady(3, 65536);
        }

        public VsockHost Host { get; }

        public BlockingCollection<(VsockHeader Header, byte[] Payload)> Queue(uint port) => _ports.GetOrAdd(port, _ => []);

        public FakeKwcmd Connect()
        {
            var kwcmd = new FakeKwcmd(this, (uint)Interlocked.Increment(ref _nextPort));
            kwcmd.Send(VsockHeader.OpRequest);
            Assert.Equal(VsockHeader.OpResponse, kwcmd.Next().Header.Op);
            return kwcmd;
        }
    }

    /// <summary>kwcmd as the host sees it: one guest process's connection to port 1020.</summary>
    private sealed class FakeKwcmd(FakeGuest guest, uint port)
    {
        private const uint BufAlloc = 256 * 1024;
        private readonly List<byte> _received = [];
        private uint _fwdCnt, _sentFwd;

        public bool Closed { get; private set; }

        public void Send(ushort op, uint flags = 0, byte[]? payload = null)
        {
            _sentFwd = _fwdCnt;
            guest.Host.Receive(new VsockHeader(3, 2, port, Kwtty.CommandPort, 0, VsockHeader.TypeStream, op, flags, BufAlloc, _fwdCnt).Encode(payload));
        }

        public (VsockHeader Header, byte[] Payload) Next()
        {
            Assert.True(guest.Queue(port).TryTake(out var p, Timeout), "no packet from the host");
            return p;
        }

        public void SendFrame(int type, string text) => SendFrame(type, Encoding.UTF8.GetBytes(text));

        public void SendFrame(int type, byte[]? payload = null, int flags = 0) => Send(VsockHeader.OpRw, payload: Kwtty.EncodeFrame(type, payload, flags));

        public void Start(string[] argv, string[]? environment = null, string cwd = "/tmp", int ttys = 0, int rows = 0, int columns = 0,
            uint pid = 42, uint uid = 1000, uint gid = 1000, int version = 1)
        {
            foreach (string a in argv) SendFrame(Kwtty.Arg, a);
            foreach (string e in environment ?? []) SendFrame(Kwtty.Env, e);
            byte[] start = [.. new byte[Kwtty.StartSize], .. Encoding.UTF8.GetBytes(cwd)];
            BinaryPrimitives.WriteUInt16LittleEndian(start, (ushort)version);
            BinaryPrimitives.WriteUInt16LittleEndian(start.AsSpan(2), (ushort)ttys);
            BinaryPrimitives.WriteUInt16LittleEndian(start.AsSpan(4), (ushort)rows);
            BinaryPrimitives.WriteUInt16LittleEndian(start.AsSpan(6), (ushort)columns);
            BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(8), pid);
            BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(12), uid);
            BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(16), gid);
            SendFrame(Kwtty.Start, start);
        }

        /// <summary>The next frame from the host, or null once the host closed or reset the connection.</summary>
        public Kwtty.Frame? ReadFrame()
        {
            while (true)
            {
                if (_received.Count >= 4 && _received.Count >= 4 + (_received[2] | _received[3] << 8))
                {
                    int n = _received[2] | _received[3] << 8;
                    var frame = new Kwtty.Frame(_received[0], _received[1], [.. _received.GetRange(4, n)]);
                    _received.RemoveRange(0, 4 + n);
                    return frame;
                }
                if (Closed) return null;
                var (h, payload) = Next();
                switch (h.Op)
                {
                    case VsockHeader.OpRw:
                        _received.AddRange(payload);
                        _fwdCnt += (uint)payload.Length;
                        if (_fwdCnt - _sentFwd >= BufAlloc / 4) Send(VsockHeader.OpCreditUpdate);
                        break;
                    case VsockHeader.OpCreditRequest:
                        Send(VsockHeader.OpCreditUpdate);
                        break;
                    case VsockHeader.OpShutdown:
                        // The host closed: Linux answers with RST
                        Closed = true;
                        Send(VsockHeader.OpRst);
                        break;
                    case VsockHeader.OpRst:
                        Closed = true;
                        break;
                }
            }
        }

        public Kwtty.Frame Expect(int type)
        {
            var f = ReadFrame();
            Assert.True(f is not null, $"the connection ended before frame type {type}");
            Assert.True(f.Value.Type == type, $"frame type {f.Value.Type} ({Encoding.UTF8.GetString(f.Value.Payload)}), not {type}");
            return f.Value;
        }

        public void ExpectEnd() => Assert.Null(ReadFrame());

        /// <summary>Nothing more comes from the host.</summary>
        public bool Idle() => !guest.Queue(port).TryTake(out _, TimeSpan.FromMilliseconds(200));

        /// <summary>The guest process is gone: its socket is closed both ways.</summary>
        public void Exit() => Send(VsockHeader.OpShutdown, VsockHeader.ShutdownSend | VsockHeader.ShutdownReceive);
    }

    private static (FakeGuest Guest, HostCommandTable Table, List<string> Log) Serve(params HostCommand[] commands)
    {
        var guest = new FakeGuest();
        List<string> log = [];
        var table = new HostCommandTable(null, guest.Host, m => { lock (log) log.Add(m); });
        table.Initialize(commands, null);
        return (guest, table, log);
    }

    private static string Text(Kwtty.Frame f) => Encoding.UTF8.GetString(f.Payload);

    [Fact]
    public async Task ArgumentsEnvironmentAndStartReachTheHandler()
    {
        var seen = new TaskCompletionSource<HostCommandContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (guest, _, _) = Serve(new HostCommand("myapp", context =>
        {
            seen.SetResult(context);
            return ValueTask.FromResult<HostCommandResult>(3);
        }));
        var kwcmd = guest.Connect();
        kwcmd.Start(["myapp", "a", "b c", "ü"], ["FOO=bar", "FOO=baz", "EMPTY=", "=x", "NOEQUALS"], cwd: "/work/dir",
            ttys: 0b101, rows: 30, columns: 100, pid: 77, uid: 1234, gid: 99);
        Assert.Equal([0, 3], kwcmd.Expect(Kwtty.Exit).Payload);
        kwcmd.ExpectEnd();

        var c = await seen.Task.WaitAsync(Timeout, Token);
        Assert.Equal("myapp", c.Name);
        Assert.Equal(["a", "b c", "ü"], c.Arguments);
        Assert.Equal("EMPTY=,FOO=baz", string.Join(",", c.Environment.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}")));
        Assert.Equal("/work/dir", c.WorkingDirectory);
        Assert.Equal(new HostCommandTerminal(Input: true, Output: false, Error: true, Columns: 100, Rows: 30), c.Terminal);
        Assert.Equal((77, 1234, 99), (c.ProcessId, c.UserId, c.GroupId));
        Assert.Throws<InvalidOperationException>(() => c.Machine);
    }

    [Fact]
    public void UnknownNamesAndBadStartsAreRefused()
    {
        var (guest, _, _) = Serve(new HostCommand("myapp", _ => ValueTask.FromResult(HostCommandResult.Success)));

        var kwcmd = guest.Connect();
        kwcmd.Start(["other", "x"]);
        Assert.Equal("the host does not provide this command", Text(kwcmd.Expect(Kwtty.Error)));
        kwcmd.ExpectEnd();

        kwcmd = guest.Connect();
        kwcmd.Start(["myapp"], version: 0);
        Assert.Equal("kwcmd speaks no protocol version of this host", Text(kwcmd.Expect(Kwtty.Error)));
        kwcmd.ExpectEnd();

        // No argv, a START too short, or an unknown critical frame first: reset, as upstream does
        kwcmd = guest.Connect();
        kwcmd.SendFrame(Kwtty.Start, new byte[Kwtty.StartSize]);
        kwcmd.ExpectEnd();
        kwcmd = guest.Connect();
        kwcmd.SendFrame(Kwtty.Arg, "myapp");
        kwcmd.SendFrame(Kwtty.Start, new byte[12]);
        kwcmd.ExpectEnd();
        kwcmd = guest.Connect();
        kwcmd.SendFrame(Kwtty.Arg, "myapp");
        kwcmd.SendFrame(99, [], Kwtty.FlagCritical);
        kwcmd.ExpectEnd();
    }

    [Fact]
    public void StandardInputIsReadOnlyWhenTheHandlerReads()
    {
        var (guest, _, _) = Serve(new HostCommand("hcat", async context =>
        {
            var two = new byte[2];
            Assert.Equal(2, await context.StandardInput.ReadAsync(two));
            var rest = new byte[64];
            int n = await context.StandardInput.ReadAsync(rest); // the rest of the same DATA: no second STDIN
            await context.Out.WriteAsync($"got:{Encoding.UTF8.GetString(two)}{Encoding.UTF8.GetString(rest, 0, n)}");
            Assert.Equal(0, await context.StandardInput.ReadAsync(rest));
            Assert.Equal(0, await context.StandardInput.ReadAsync(rest)); // stays at its end, without asking again
            return 0;
        }));
        var kwcmd = guest.Connect();
        kwcmd.Start(["hcat"]);
        Assert.Empty(kwcmd.Expect(Kwtty.Stdin).Payload);
        kwcmd.SendFrame(Kwtty.Data, "hello");
        Assert.Equal("got:hello", Text(kwcmd.Expect(Kwtty.Data)));
        kwcmd.Expect(Kwtty.Stdin);
        kwcmd.SendFrame(Kwtty.Eof);
        Assert.Equal([0, 0], kwcmd.Expect(Kwtty.Exit).Payload);
        kwcmd.ExpectEnd();
    }

    [Fact]
    public async Task ACancelledReadKeepsTheGuestsAnswer()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (guest, _, _) = Serve(new HostCommand("peek", async context =>
        {
            var buffer = new byte[64];
            using (var cts = new CancellationTokenSource())
            {
                var read = context.StandardInput.ReadAsync(buffer, cts.Token).AsTask();
                await asked.Task;
                await cts.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            }
            cancelled.SetResult();
            int n = await context.StandardInput.ReadAsync(buffer);
            await context.Out.WriteAsync($"got:{Encoding.UTF8.GetString(buffer, 0, n)}");
            return 0;
        }));
        var kwcmd = guest.Connect();
        kwcmd.Start(["peek"]);
        kwcmd.Expect(Kwtty.Stdin);
        asked.SetResult();
        await cancelled.Task.WaitAsync(Timeout, Token);
        kwcmd.SendFrame(Kwtty.Data, "late");
        Assert.Equal("got:late", Text(kwcmd.Expect(Kwtty.Data))); // no second STDIN before it
        kwcmd.Expect(Kwtty.Exit);
    }

    [Fact]
    public void OutputIsSentIn16KiBFramesInOrder()
    {
        var data = new byte[40_000];
        new Random(5).NextBytes(data);
        var (guest, _, _) = Serve(new HostCommand("big", async context =>
        {
            await context.StandardOutput.WriteAsync(data);
            context.Error.WriteLine("err");
            await context.Out.WriteLineAsync("ü");
            return 0;
        }));
        var kwcmd = guest.Connect();
        kwcmd.Start(["big"]);
        var received = new List<byte>();
        foreach (int size in (int[])[16384, 16384, 40_000 - 2 * 16384])
        {
            var f = kwcmd.Expect(Kwtty.Data);
            Assert.Equal(size, f.Payload.Length);
            received.AddRange(f.Payload);
        }
        Assert.Equal(data, received);
        Assert.Equal("err\n", Text(kwcmd.Expect(Kwtty.Stderr)));
        Assert.Equal("ü\n"u8.ToArray(), kwcmd.Expect(Kwtty.Data).Payload); // UTF-8, no BOM, guest line ending
        kwcmd.Expect(Kwtty.Exit);
    }

    [Fact]
    public void SignalsAndThrowsEndTheProcess()
    {
        var (guest, _, log) = Serve(
            new HostCommand("term", _ => ValueTask.FromResult(HostCommandResult.Killed("SIGTERM"))),
            new HostCommand("boom", _ => throw new InvalidOperationException("it broke")));
        var kwcmd = guest.Connect();
        kwcmd.Start(["term"]);
        Assert.Equal((byte[])[1, 0, .. "TERM"u8], kwcmd.Expect(Kwtty.Exit).Payload);

        kwcmd = guest.Connect();
        kwcmd.Start(["boom"]);
        Assert.Equal("boom: it broke\n", Text(kwcmd.Expect(Kwtty.Stderr)));
        Assert.Equal([0, 1], kwcmd.Expect(Kwtty.Exit).Payload);
        kwcmd.ExpectEnd();
        lock (log) Assert.Contains(log, m => m.StartsWith("[host] command boom failed: System.InvalidOperationException: it broke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AbortedOnceTheGuestProcessIsGone()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (guest, _, log) = Serve(new HostCommand("slow", async context =>
        {
            running.SetResult();
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, context.Aborted);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    await context.Out.WriteAsync("too late");
                    outcome.SetResult("written");
                }
                catch (IOException ex)
                {
                    outcome.SetResult(ex.Message);
                }
                throw;
            }
            return 0;
        }));
        var kwcmd = guest.Connect();
        kwcmd.Start(["slow"]);
        await running.Task.WaitAsync(Timeout, Token);
        kwcmd.Exit();
        Assert.Equal("slow: the guest process is gone", await outcome.Task.WaitAsync(Timeout, Token));
        await Task.Delay(200, Token);
        // Nothing more is sent (the host answered the shutdown with RST), and nothing is logged for the cancellation
        Assert.Equal(VsockHeader.OpRst, kwcmd.Next().Header.Op);
        Assert.True(kwcmd.Idle());
        lock (log) Assert.Empty(log);
    }

    [Fact]
    public async Task TheTableServesWhatItHasNow()
    {
        var (guest, table, _) = Serve(new HostCommand("tool", _ => ValueTask.FromResult<HostCommandResult>(1)));
        // Before the machine started: only the table changes
        await table.AddAsync(new HostCommand("tool", _ => ValueTask.FromResult<HostCommandResult>(2)), Token);
        await table.AddAsync("more", _ => ValueTask.FromResult(HostCommandResult.Success), Token);
        Assert.Equal(["more", "tool"], table.Select(c => c.Name).Order());
        Assert.True(table.TryGet("tool", out var tool));
        Assert.Equal("tool", tool.Name);

        var kwcmd = guest.Connect();
        kwcmd.Start(["tool"]);
        Assert.Equal([0, 2], kwcmd.Expect(Kwtty.Exit).Payload);

        Assert.True(await table.RemoveAsync("tool", Token));
        Assert.False(await table.RemoveAsync("tool", Token));
        kwcmd = guest.Connect();
        kwcmd.Start(["tool"]);
        kwcmd.Expect(Kwtty.Error);

        // An equal command changes nothing
        HostCommandHandler handler = _ => ValueTask.FromResult(HostCommandResult.Success);
        await table.AddAsync(new HostCommand("/usr/bin/eq", handler), Token);
        Assert.True(table.TryGet("eq", out var first));
        await table.AddAsync(new HostCommand("eq", handler) { Paths = ["/usr/bin/eq"] }, Token);
        Assert.True(table.TryGet("eq", out var second));
        Assert.Same(first, second);

        table.Shutdown();
        var ex = await Assert.ThrowsAsync<HostCommandException>(() => table.AddAsync("late", handler, Token));
        Assert.Equal("ECONNABORTED", ex.Code);
        await Assert.ThrowsAsync<HostCommandException>(() => table.Ready);
    }

    [Fact]
    public async Task ATableWithoutVsockRefuses()
    {
        var table = new HostCommandTable(null, null, null);
        Assert.Equal("ENODEV", Assert.Throws<HostCommandException>(() => table.Initialize([new HostCommand("x", _ => default)], null)).Code);
        var ex = await Assert.ThrowsAsync<HostCommandException>(() => table.AddAsync("x", _ => default, Token));
        Assert.Equal("ENODEV", ex.Code);
        var guest = new FakeGuest();
        using var taken = guest.Host.Listen(Kwtty.CommandPort);
        table = new HostCommandTable(null, guest.Host, null);
        ex = await Assert.ThrowsAsync<HostCommandException>(() => table.AddAsync("x", _ => default, Token));
        Assert.Equal("EADDRINUSE", ex.Code);
        Assert.Empty(table);
        Assert.Throws<ArgumentException>(() => new HostCommandTable(null, guest.Host, null).Initialize([new HostCommand("x", _ => default), new HostCommand("/bin/x", _ => default)], null));
    }

    [Fact]
    public void NamesAndPathsFollowTheRules()
    {
        HostCommandHandler h = _ => default;
        foreach (string name in (string[])["myapp", "a.b_c+d-e", "_x", "+x", "X1", new string('a', 64), "ls"])
            Assert.Equal(name, new HostCommand(name, h).Name);
        foreach (string name in (string[])["", ".x", "-x", "a b", "kwbox", "kwcmd", new string('a', 65), "a:b", "é"])
            Assert.Throws<ArgumentException>(() => new HostCommand(name, h));

        var c = new HostCommand("/usr/local/bin/myapp", h);
        Assert.Equal("myapp", c.Name);
        Assert.Equal(["/usr/local/bin/myapp"], c.Paths);
        Assert.Equal(["/myapp", "/opt/myapp"], (c with { Paths = ["/myapp", "/opt/myapp", "/myapp"] }).Paths);
        foreach (string path in (string[])["/usr//bin/x", "/usr/bin/../x", "/usr/./x", "/usr/bin/x/", "/proc/x", "/sys/x", "/dev/x", "/run/kw/bin/x",
            "/run/kw", "/a\nb/x", "/usr/bin/.x", "/usr/bin/kwbox", "/" + new string('a', 4095)])
        {
            Assert.Throws<ArgumentException>(() => new HostCommand(path, h));
        }
        Assert.Equal("x", new HostCommand("/run/kwx/x", h).Name);
        Assert.Throws<ArgumentException>(() => new HostCommand("myapp", h) { Paths = ["/usr/bin/other"] });
        Assert.Throws<ArgumentException>(() => new HostCommand("myapp", h) { Paths = ["usr/bin/myapp"] });
    }

    [Fact]
    public void CommandsCompareByValue()
    {
        HostCommandHandler h = _ => default, other = _ => default;
        var a = new HostCommand("/usr/bin/x", h);
        Assert.Equal(a, new HostCommand("x", h) { Paths = ["/usr/bin/x"] });
        Assert.Equal(a.GetHashCode(), new HostCommand("x", h) { Paths = ["/usr/bin/x"] }.GetHashCode());
        Assert.NotEqual(a, new HostCommand("/usr/bin/x", other));
        Assert.NotEqual(a, a with { ReplaceExisting = true });
        Assert.NotEqual(a, a with { Paths = [] });
        Assert.Equal("x (/usr/bin/x)", a.ToString());
        Assert.Equal("x", new HostCommand("x", h).ToString());
    }

    [Fact]
    public void ResultsAreExitCodesOrSignals()
    {
        HostCommandResult r = 2;
        Assert.Equal((2, (string?)null), (r.ExitCode, r.Signal));
        Assert.Equal(0, HostCommandResult.Success.ExitCode);
        Assert.Equal("KILL", HostCommandResult.Killed("SIGKILL").Signal);
        Assert.Equal("TERM", HostCommandResult.Killed("TERM").Signal);
        Assert.Equal("SIGTERM", HostCommandResult.Killed("TERM").ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => HostCommandResult.Exit(256));
        Assert.Throws<ArgumentOutOfRangeException>(() => HostCommandResult.Exit(-1));
        Assert.Throws<ArgumentException>(() => HostCommandResult.Killed("NOPE"));
        Assert.Throws<ArgumentException>(() => HostCommandResult.Killed("STKFLT"));
    }

    [Fact]
    public void ArchivesReadBack()
    {
        var a = new InitramfsArchive();
        a.AddDirectory("/usr");
        a.AddFile("usr/hello", "hi"u8, 0x1ED);
        a.AddSymlink("usr/link", "/usr/hello");
        byte[] first = a.ToArray();
        Assert.Equal(0, first.Length % 512);
        Assert.Equal("070701"u8.ToArray(), first[..6]);

        var b = new InitramfsArchive();
        b.AddSymlink("usr/hello", "/elsewhere");
        var entries = InitramfsArchive.ReadEntries([.. first, .. b.ToArray()]);
        Assert.Equal(new Dictionary<string, int>
        {
            ["usr"] = InitramfsArchive.DirectoryMode,
            ["usr/hello"] = InitramfsArchive.SymlinkMode, // the later archive's
            ["usr/link"] = InitramfsArchive.SymlinkMode,
        }, entries);

        // gzip-compressed, and junk after the archives
        var gz = new MemoryStream();
        using (var z = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) z.Write(first);
        Assert.Equal(3, InitramfsArchive.ReadEntries(gz.ToArray()).Count);
        Assert.Equal(3, InitramfsArchive.ReadEntries([.. first, .. "junk"u8]).Count);
    }

    [Fact]
    public void BootLinksGoWhereTheRootHasDirectories()
    {
        var bundled = new InitramfsArchive();
        foreach (string d in (string[])["bin", "usr", "usr/bin", "kw", "kw/layer", "kw/layer/usr", "kw/layer/usr/local", "kw/layer/usr/local/bin"])
            bundled.AddDirectory(d);
        bundled.AddSymlink("usr/sbin", "/usr/bin");
        byte[] initramfs = bundled.ToArray();
        HostCommand[] commands =
        [
            new("/usr/local/bin/a", _ => default),
            new("/bin/b", _ => default),
            new("c", _ => default) { Paths = ["/usr/sbin/c", "/c"] },
        ];

        // The base shell's root is the initramfs: what it lacks on the way is made, a symlink on the way is not crossed
        var links = HostCommandTable.BuildBootLinks(initramfs, commands, baseRoot: true, out var linked);
        Assert.Equal(["/usr/local/bin/a", "/bin/b", "/c"], linked);
        var entries = InitramfsArchive.ReadEntries(links);
        Assert.Equal(["bin/b", "c", "usr/local", "usr/local/bin", "usr/local/bin/a"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(InitramfsArchive.DirectoryMode, entries["usr/local"]);
        Assert.Equal(InitramfsArchive.SymlinkMode, entries["usr/local/bin/a"]);

        // A distro's root: the kw layer, only in directories it has
        links = HostCommandTable.BuildBootLinks(initramfs, commands, baseRoot: false, out linked);
        Assert.Equal(["/usr/local/bin/a", "/c"], linked);
        Assert.Equal(["kw/layer/c", "kw/layer/usr/local/bin/a"], InitramfsArchive.ReadEntries(links).Keys.Order(StringComparer.Ordinal));

        Assert.Null(HostCommandTable.BuildBootLinks(initramfs, [new("/opt/x/d", _ => default)], baseRoot: false, out linked));
        Assert.Empty(linked);
    }
}

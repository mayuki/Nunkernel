using Nunkernel.Host;

namespace Nunkernel.Test;

/// <summary>A machine of the base shell with host commands, and a host directory mounted at /work.</summary>
public sealed class HostCommandMachine : IAsyncLifetime
{
    private LinuxMachine? _machine;

    public readonly List<string> Log = [];
    public readonly TaskCompletionSource WaitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource WaitAborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource<string> FloodEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string WorkDirectory { get; } = Directory.CreateTempSubdirectory("nunkernel-commands-").FullName;

    public LinuxMachine Machine
    {
        get
        {
            Assert.SkipWhen(_machine is null, "unkernel.wasm was not found (the repository's kernel/unkernel.wasm)");
            return _machine;
        }
    }

    public HostCommand[] Commands =>
    [
        new("/usr/local/bin/info", async context =>
        {
            await context.Out.WriteLineAsync($"name={context.Name} args=[{string.Join(",", context.Arguments)}] cwd={context.WorkingDirectory} uid={context.UserId} FOO={context.Environment.GetValueOrDefault("FOO")} pid={(context.ProcessId > 1 ? "ok" : "?")}");
            var t = context.Terminal;
            await context.Out.WriteLineAsync($"tty={t.Input},{t.Output},{t.Error} {t.Columns}x{t.Rows} TERM={context.Environment.GetValueOrDefault("TERM")}");
            await context.Error.WriteLineAsync("to stderr");
            return 3;
        }),
        new("hcat", async context =>
        {
            await context.StandardInput.CopyToAsync(context.StandardOutput, context.Aborted);
            return 0;
        }),
        new("boom", _ => throw new InvalidOperationException("it broke")),
        new("term", _ => ValueTask.FromResult(HostCommandResult.Killed("TERM"))),
        new("wait-aborted", async context =>
        {
            WaitStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, context.Aborted);
            }
            finally
            {
                WaitAborted.TrySetResult();
            }
            return 0;
        }),
        new("flood", async context =>
        {
            var chunk = new byte[16384];
            try
            {
                while (true) await context.StandardOutput.WriteAsync(chunk);
            }
            catch (IOException ex)
            {
                FloodEnded.TrySetResult(ex.Message);
                throw;
            }
        }),
        HostCommand.Create("whereis", context =>
        {
            foreach (string path in context.Arguments)
            {
                string mapped = context.TryGetHostPath(path, out string? host, out bool ro)
                    ? Path.GetRelativePath(WorkDirectory, host).Replace('\\', '/') + (ro ? " ro" : "")
                    : "none";
                context.Out.WriteLine($"{path} -> {mapped}");
            }
            return 0;
        }),
    ];

    public async ValueTask InitializeAsync()
    {
        if (LinuxMachine.FindKernel() is null) return; // each test skips itself
        Directory.CreateDirectory(Path.Combine(WorkDirectory, "sub"));
        File.WriteAllText(Path.Combine(WorkDirectory, "sub", "file.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(WorkDirectory, "real"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(WorkDirectory, "link"), Path.Combine(WorkDirectory, "real"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no symlinks here (Windows without the privilege): the test checks for it
        }
        _machine = BootedMachine.CreateOrSkip(o => o with { Commands = Commands, Log = m => { lock (Log) Log.Add(m); } });
        await _machine.StartAsync(TestContext.Current.CancellationToken);
        await _machine.Commands.Ready.WaitAsync(BootedMachine.BootTimeout, TestContext.Current.CancellationToken);
        await _machine.MountAsync(WorkDirectory, "/work", cancellationToken: TestContext.Current.CancellationToken);
    }

    public async Task<GuestExecResult> RunAsync(string script, string? user = null)
        => await Machine.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], new GuestProcessOptions { User = user, Timeout = TimeSpan.FromSeconds(60) },
            TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_machine is not null) await _machine.DisposeAsync();
        try { Directory.Delete(WorkDirectory, recursive: true); } catch (IOException) { }
    }
}

/// <summary>Host commands run by the guest (docs/host-commands.md): kwcmd's sessions, the guest's names and paths, mounts, snapshots.</summary>
public class HostCommandTests(HostCommandMachine fixture) : IClassFixture<HostCommandMachine>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ArgumentsEnvironmentAndWorkingDirectory()
    {
        var r = await fixture.RunAsync("""
            cd /tmp && FOO=bar info a 'b c'; echo rc=$?
            /usr/local/bin/info; echo rc=$?
            for f in /run/kw/bin/info /usr/local/bin/info; do echo "$f -> $(readlink $f)"; done
            """);
        Assert.Equal("""
            name=info args=[a,b c] cwd=/tmp uid=0 FOO=bar pid=ok
            tty=False,False,False 0x0 TERM=
            rc=3
            name=info args=[] cwd=/tmp uid=0 FOO= pid=ok
            tty=False,False,False 0x0 TERM=
            rc=3
            /run/kw/bin/info -> /usr/bin/kwbox
            /usr/local/bin/info -> /usr/bin/kwbox

            """.ReplaceLineEndings("\n"), r.StandardOutput);
        Assert.Equal("to stderr\nto stderr\n", r.StandardError);
    }

    [Fact]
    public async Task AMegabyteThroughStdinAndStdout()
    {
        var r = await fixture.RunAsync("head -c 1048576 /dev/urandom > /tmp/in && hcat < /tmp/in | cmp - /tmp/in && echo same; echo x | hcat; hcat < /dev/null; echo rc=$?");
        Assert.Equal("same\nx\nrc=0\n", r.StandardOutput);
    }

    [Fact]
    public async Task ThrowsSignalsAndUnknownNames()
    {
        var r = await fixture.RunAsync("boom; echo rc=$?; term; echo rc=$?; kwbox cmd run nosuch; echo rc=$?");
        Assert.Equal("rc=1\nrc=143\nrc=127\n", r.StandardOutput);
        Assert.Contains("boom: it broke\n", r.StandardError);
        Assert.Contains("nosuch: the host does not provide this command\n", r.StandardError);
        lock (fixture.Log) Assert.Contains(fixture.Log, m => m.StartsWith("[host] command boom failed: System.InvalidOperationException: it broke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AbortedWhenTheProcessIsKilledOrItsPipeCloses()
    {
        var run = fixture.RunAsync("wait-aborted & p=$!; sleep 1; kill $p; wait $p; echo rc=$?");
        await fixture.WaitStarted.Task.WaitAsync(Timeout, Token);
        await fixture.WaitAborted.Task.WaitAsync(Timeout, Token);
        Assert.Equal("rc=143\n", (await run).StandardOutput);

        var r = await fixture.RunAsync("flood | head -c 100 | wc -c");
        Assert.Equal("100", r.StandardOutput.Trim());
        Assert.Equal("flood: the guest process is gone", await fixture.FloodEnded.Task.WaitAsync(Timeout, Token));
    }

    [Fact]
    public async Task OtherUsersRunThemToo()
    {
        await fixture.RunAsync("grep -q ^cmduser: /etc/passwd || echo cmduser:x:1234:1234::/tmp:/bin/sh >> /etc/passwd");
        var r = await fixture.RunAsync("info x | head -1", user: "cmduser");
        Assert.Equal("name=info args=[x] cwd=/tmp uid=1234 FOO= pid=ok\n", r.StandardOutput);
    }

    [Fact]
    public async Task TerminalsAreReported()
    {
        await using var p = await fixture.Machine.SpawnAsync("sh", ["-c", "info"], new GuestProcessOptions { Terminal = new GuestTerminal(100, 30) }, Token);
        var output = new MemoryStream();
        await p.StandardOutput.CopyToAsync(output, Token);
        Assert.Equal(3, (await p.Exited.WaitAsync(Timeout, Token)).ExitCode);
        Assert.Contains("tty=True,True,True 100x30 TERM=xterm-256color", System.Text.Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task CommandsComeAndGoWhileTheMachineRuns()
    {
        var commands = fixture.Machine.Commands;
        await commands.AddAsync(new HostCommand("/usr/local/bin/late", _ => ValueTask.FromResult<HostCommandResult>(7)), Token);
        await commands.AddAsync("byname", _ => ValueTask.FromResult<HostCommandResult>(8), Token);
        var r = await fixture.RunAsync("echo \"/usr/local/bin/late -> $(readlink /usr/local/bin/late)\"; late; echo rc=$?; byname; echo rc=$?");
        Assert.Equal("/usr/local/bin/late -> /run/kw/bin/late\nrc=7\nrc=8\n", r.StandardOutput);

        // A new handler for the same name: no guest work, the next call is the new one's
        await commands.AddAsync(new HostCommand("/usr/local/bin/late", _ => ValueTask.FromResult<HostCommandResult>(9)), Token);
        Assert.Equal("rc=9\n", (await fixture.RunAsync("late; echo rc=$?")).StandardOutput);

        Assert.True(await commands.RemoveAsync("late", Token));
        Assert.True(await commands.RemoveAsync("byname", Token));
        r = await fixture.RunAsync("[ -e /usr/local/bin/late ] || [ -L /usr/local/bin/late ] || echo gone; ls /run/kw/bin; late; echo rc=$?");
        Assert.Equal("gone\nboom\nflood\nhcat\ninfo\nterm\nwait-aborted\nwhereis\nrc=127\n", r.StandardOutput);
        Assert.False(commands.TryGet("late", out _));
    }

    [Fact]
    public async Task WhatAPathHoldsIsRefusedOrTakenOverAndGivenBack()
    {
        var commands = fixture.Machine.Commands;
        await fixture.RunAsync("mkdir -p /tmp/taken /tmp/taken/dir && printf original > /tmp/taken/file && chmod +x /tmp/taken/file && ln -sf /bin/busybox /tmp/taken/sym");
        HostCommandHandler replaced = async context =>
        {
            await context.Out.WriteAsync("replaced");
            return 0;
        };
        var ex = await Assert.ThrowsAsync<HostCommandException>(() => commands.AddAsync(new HostCommand("/tmp/taken/file", replaced), Token));
        Assert.Equal("EEXIST", ex.Code);
        Assert.False(commands.TryGet("file", out _));
        Assert.Equal("original", (await fixture.RunAsync("ls /run/kw/bin | grep -c '^file$'; cat /tmp/taken/file")).StandardOutput.Split('\n')[1]);

        await commands.AddAsync(new HostCommand("/tmp/taken/file", replaced) { ReplaceExisting = true }, Token);
        Assert.Equal("replaced", (await fixture.RunAsync("/tmp/taken/file")).StandardOutput);
        Assert.True(await commands.RemoveAsync("file", Token));
        Assert.Equal("original\n0\n", (await fixture.RunAsync("cat /tmp/taken/file; echo; grep -c /tmp/taken /proc/mounts")).StandardOutput);

        // A symlink or a directory is refused even so: a bind mount onto a symlink would land on its target
        foreach (string path in (string[])["/tmp/taken/sym", "/tmp/taken/dir"])
        {
            ex = await Assert.ThrowsAsync<HostCommandException>(() => commands.AddAsync(new HostCommand(path, replaced) { ReplaceExisting = true }, Token));
            Assert.Equal("EEXIST", ex.Code);
        }
        Assert.Equal("/bin/busybox\n0\n", (await fixture.RunAsync("readlink /tmp/taken/sym; grep -c /tmp/taken /proc/mounts")).StandardOutput);
    }

    [Fact]
    public async Task HostPathsGoThroughTheMounts()
    {
        var r = await fixture.RunAsync("cd /work/sub && whereis . file.txt ../real/new /work/../work/sub /etc/passwd ../link/inner");
        bool symlinks = new DirectoryInfo(Path.Combine(fixture.WorkDirectory, "link")).LinkTarget is not null;
        Assert.Equal($"""
            . -> sub
            file.txt -> sub/file.txt
            ../real/new -> real/new
            /work/../work/sub -> sub
            /etc/passwd -> none
            ../link/inner -> {(symlinks ? "none" : "link/inner")}

            """.ReplaceLineEndings("\n"), r.StandardOutput);
    }

    [Fact]
    public async Task HostProgramsRunInTheMountedDirectory()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the host programs of this test are Unix ones");
        var commands = fixture.Machine.Commands;
        await commands.AddAsync(HostCommand.FromProcess("hostpwd", "pwd", new HostProcessOptions { WorkingDirectory = "/" }), Token);
        await commands.AddAsync(HostCommand.FromProcess("hostcat", "cat"), Token);
        try
        {
            var r = await fixture.RunAsync("cd /work/sub && hostpwd && echo piped | hostcat - file.txt; echo; hostcat missing; echo rc=$?; cd /tmp && hostpwd; hostcat < /dev/null; echo rc=$?");
            Assert.Equal($"{Path.Combine(fixture.WorkDirectory, "sub")}\npiped\nhello\nrc=1\n/\nrc=1\n", r.StandardOutput);
            Assert.Contains("missing", r.StandardError);
            Assert.Contains("hostcat: the working directory /tmp is not in a directory of the host (a mount)", r.StandardError);
        }
        finally
        {
            await commands.RemoveAsync("hostpwd", Token);
            await commands.RemoveAsync("hostcat", Token);
        }
    }

    [Fact]
    public async Task ADistroHasBootLinksInItsLayerAndTheOthersAtRunTime()
    {
        string image;
        try
        {
            image = await DistroImages.FetchAsync("alpine", cancellationToken: Token).WaitAsync(TimeSpan.FromMinutes(3), Token);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            Assert.Skip($"the alpine image is not available: {ex.Message}");
            return;
        }
        await using var m = BootedMachine.CreateOrSkip(o => o with
        {
            DistroImage = image,
            MemoryMiB = 256,
            Commands = [new("/usr/local/bin/atboot", _ => ValueTask.FromResult<HostCommandResult>(4)), new("/bin/atrun", _ => ValueTask.FromResult<HostCommandResult>(5))],
        });
        await m.StartAsync(Token);
        // The distro's default user; /run/kw/bin is first on the PATH of a login shell
        var r = await m.ExecuteAsync("sh", ["-c", "readlink /usr/local/bin/atboot; readlink /bin/atrun; atboot; echo rc=$?; /bin/atrun; echo rc=$?; id -un; ls /bin | wc -l"], cancellationToken: Token);
        var lines = r.StandardOutput.Split('\n');
        Assert.Equal(["/usr/bin/kwbox", "/run/kw/bin/atrun", "rc=4", "rc=5", "user"], lines[..5]);
        Assert.True(int.Parse(lines[5]) > 10, "the distro's /bin is still there");
    }

    [Fact]
    public async Task ARestoreReplacesTheSnapshotsCommands()
    {
        KernelSnapshot snapshot;
        HostCommandHandler one = _ => ValueTask.FromResult<HostCommandResult>(1);
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Commands = [new("/usr/local/bin/keep", one), new("gone", one)] }))
        {
            await m.StartAsync(Token);
            await m.ExecuteAsync("sh", ["-c", "printf original > /tmp/bound; chmod +x /tmp/bound"], cancellationToken: Token);
            await m.Commands.AddAsync(new HostCommand("/tmp/rt/linked", one), Token);
            await m.Commands.AddAsync(new HostCommand("/tmp/bound", one) { ReplaceExisting = true }, Token);
            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }
        var saved = snapshot.Devices.Vsock!.Commands;
        Assert.Equal(["bound", "gone", "keep", "linked"], saved.Select(c => c.Name));
        Assert.Equal([new CommandPathSnapshot("/tmp/bound", CommandPathKind.Bind)], saved[0].Paths);
        Assert.Empty(saved[1].Paths);
        Assert.Equal([new CommandPathSnapshot("/usr/local/bin/keep", CommandPathKind.Boot)], saved[2].Paths);
        Assert.Equal([new CommandPathSnapshot("/tmp/rt/linked", CommandPathKind.Link)], saved[3].Paths);

        var stream = new MemoryStream();
        snapshot.WriteTo(stream);
        stream.Position = 0;
        await using (var m = BootedMachine.CreateOrSkip(o => o with
        {
            Restore = KernelSnapshot.ReadFrom(stream),
            Commands = [new("/usr/local/bin/keep", _ => ValueTask.FromResult<HostCommandResult>(5)), new("fresh", _ => ValueTask.FromResult<HostCommandResult>(6))],
        }))
        {
            await m.StartAsync(Token);
            var r = await m.ExecuteAsync("sh", ["-c", "ls /run/kw/bin; keep; echo rc=$?; fresh; echo rc=$?; [ -L /tmp/rt/linked ] || echo unlinked; cat /tmp/bound; echo; grep -c /tmp/bound /proc/mounts"], cancellationToken: Token);
            Assert.Equal("fresh\nkeep\nrc=5\nrc=6\nunlinked\noriginal\n0\n", r.StandardOutput);
            Assert.True(m.Commands.Ready.IsCompletedSuccessfully);
        }
    }

    [Fact]
    public async Task ARestoreSyncsWhenTheSnapshotDidNotKnowTheGuestsNames()
    {
        // A sync that failed leaves the guest's names unknown (here: "gone" stays in /run/kw/bin although the table
        // dropped it); a snapshot then and a restore with the same table must still sync the guest
        HostCommandHandler one = _ => ValueTask.FromResult<HostCommandResult>(1);
        KernelSnapshot snapshot;
        await using (var m = BootedMachine.CreateOrSkip(o => o with { Commands = [new("keep", one), new("gone", one)] }))
        {
            await m.StartAsync(Token);
            await m.ExecuteAsync("sh", ["-c", "printf '#!/bin/sh\\nexit 1\\n' > /tmp/fail; chmod +x /tmp/fail; mount --bind /tmp/fail /usr/bin/kwbox"],
                new GuestProcessOptions { User = "root" }, Token);
            await Assert.ThrowsAsync<HostCommandException>(() => m.Commands.RemoveAsync("gone", Token));
            var r = await m.ExecuteAsync("sh", ["-c", "umount /usr/bin/kwbox; ls /run/kw/bin"], new GuestProcessOptions { User = "root" }, Token);
            Assert.Equal("gone\nkeep\n", r.StandardOutput);
            snapshot = await m.SnapshotAsync(new SnapshotOptions { Stop = true }, Token);
        }

        await using (var m = BootedMachine.CreateOrSkip(o => o with { Restore = snapshot, Commands = [new("keep", one)] }))
        {
            await m.StartAsync(Token);
            var r = await m.ExecuteAsync("ls", ["/run/kw/bin"], cancellationToken: Token);
            Assert.Equal("keep\n", r.StandardOutput);
        }
    }
}

using System.Text;

namespace Nunkernel.Test;

/// <summary>Running guest programs over vsock (kwtty): output, exit status, stdin, signals, errors and guest ports.</summary>
public class GuestProgramTests(BootedMachine booted) : IClassFixture<BootedMachine>
{
    private LinuxMachine Machine
    {
        get
        {
            Assert.SkipWhen(LinuxMachine.FindKernel() is null, "artifacts/unkernel.wasm was not found");
            return booted.Machine;
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutputAndExitCode()
    {
        var r = await Machine.ExecuteAsync("sh", ["-c", "echo out; echo err >&2; exit 3"], cancellationToken: Token);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal("out\n", r.StandardOutput);
        Assert.Equal("err\n", r.StandardError);

        r = await Machine.ExecuteAsync("uname", ["-sm"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("Linux aarch64\n", r.StandardOutput);
    }

    [Fact]
    public async Task StandardInputEnvironmentAndWorkingDirectory()
    {
        var input = Encoding.UTF8.GetBytes(new string('x', 100_000) + "\n");
        var r = await Machine.ExecuteAsync("wc", ["-c"], new GuestProcessOptions { StandardInput = input }, Token);
        Assert.Equal("100001", r.StandardOutput.Trim());

        r = await Machine.ExecuteAsync("sh", ["-c", "echo $GREETING; pwd"], new GuestProcessOptions
        {
            Environment = new Dictionary<string, string> { ["GREETING"] = "hello" },
            WorkingDirectory = "/proc",
        }, Token);
        Assert.Equal("hello\n/proc\n", r.StandardOutput);
    }

    [Fact]
    public async Task LargeOutput()
    {
        var r = await Machine.ExecuteAsync("sh", ["-c", "head -c 500000 /dev/zero | tr '\\0' z"], cancellationToken: Token);
        Assert.Equal(500_000, r.StandardOutputBytes.Length);
        Assert.All(r.StandardOutputBytes, b => Assert.Equal((byte)'z', b));
    }

    [Fact]
    public async Task SignalsAndTimeouts()
    {
        var r = await Machine.ExecuteAsync("sh", ["-c", "kill -TERM $$"], cancellationToken: Token);
        Assert.Null(r.ExitCode);
        Assert.Equal("TERM", r.Status.Signal);
        Assert.Equal(143, r.Status.ShellExitCode);

        await Assert.ThrowsAsync<TimeoutException>(() => Machine.ExecuteAsync("sleep", ["30"], new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(1) }, Token));
    }

    [Fact]
    public async Task MissingProgramsFailToStart()
    {
        var ex = await Assert.ThrowsAsync<GuestProcessException>(() => Machine.ExecuteAsync("/no/such/program", cancellationToken: Token));
        Assert.Equal("EREMOTE", ex.Code);
        Assert.Contains("No such file", ex.Message);
    }

    [Fact]
    public async Task SpawnStreamsStdio()
    {
        await using var p = await Machine.SpawnAsync("sh", ["-c", "while read line; do echo \"got $line\"; done"], cancellationToken: Token);
        var reader = new StreamReader(p.StandardOutput);
        await p.StandardInput.WriteAsync("one\n"u8.ToArray(), Token);
        Assert.Equal("got one", await reader.ReadLineAsync(Token));
        await p.StandardInput.WriteAsync("two\n"u8.ToArray(), Token);
        Assert.Equal("got two", await reader.ReadLineAsync(Token));
        await p.StandardInput.DisposeAsync(); // EOF ends the loop
        var status = await p.Exited.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(0, status.ExitCode);
        Assert.True(p.Pid > 1);
    }

    [Fact]
    public async Task ConnectToAGuestPort()
    {
        // A one-shot server on the guest's loopback: it sends 100 KB and records what it receives
        await Machine.ExecuteAsync("sh", ["-c", "(head -c 100000 /dev/zero | tr '\\0' g | nc -l -p 7777 > /tmp/received 2>&1 &); sleep 1"], cancellationToken: Token);
        await using (var socket = await Machine.ConnectGuestAsync(7777, cancellationToken: Token))
        {
            await socket.WriteAsync("from the host"u8.ToArray(), Token);
            socket.ShutdownSend();
            var received = new MemoryStream();
            await socket.CopyToAsync(received, Token);
            Assert.Equal(100_000, received.Length);
        }
        var r = await Machine.ExecuteAsync("sh", ["-c", "sleep 0.5; cat /tmp/received"], cancellationToken: Token);
        Assert.Equal("from the host", r.StandardOutput);

        var ex = await Assert.ThrowsAsync<GuestProcessException>(() => Machine.ConnectGuestAsync(7778, cancellationToken: Token));
        Assert.Equal("ECONNREFUSED", ex.Code);
    }

    [Fact]
    public async Task HostDirectoriesMountInTheGuest()
    {
        string dir = Directory.CreateTempSubdirectory("nunkernel-mount-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "from-host.txt"), "written on the host\n", Token);
            await using (var mount = await Machine.MountAsync(dir, "/mnt/share", cancellationToken: Token))
            {
                var r = await Machine.ExecuteAsync("sh", ["-c", "cat /mnt/share/from-host.txt; mkdir /mnt/share/d && echo from-guest > /mnt/share/d/note && mv /mnt/share/d/note /mnt/share/d/moved"], cancellationToken: Token);
                Assert.Equal(0, r.ExitCode);
                Assert.Equal("written on the host\n", r.StandardOutput);
                Assert.Equal("from-guest\n", await File.ReadAllTextAsync(Path.Combine(dir, "d", "moved"), Token));
                Assert.True(mount.Statistics.Requests > 0);
                await mount.UnmountAsync(Token);
            }
            var after = await Machine.ExecuteAsync("sh", ["-c", "mountpoint -q /mnt/share; echo $?"], cancellationToken: Token);
            Assert.Equal("1\n", after.StandardOutput); // unmounted

            await using var ro = await Machine.MountAsync(dir, "/mnt/ro", readOnly: true, cancellationToken: Token);
            var w = await Machine.ExecuteAsync("sh", ["-c", "cat /mnt/ro/d/moved && echo x > /mnt/ro/new"], cancellationToken: Token);
            Assert.Equal("from-guest\n", w.StandardOutput);
            Assert.NotEqual(0, w.ExitCode);
            Assert.Contains("Read-only", w.StandardError);
            Assert.False(File.Exists(Path.Combine(dir, "new")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

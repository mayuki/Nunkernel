using System.Text;
using System.Threading.Channels;
using Nunkernel.Devices;

namespace Nunkernel.Test;

/// <summary>Managed devices with the real kernel: /dev nodes whose file operations C# answers (rlcdev).</summary>
public class ManagedDeviceTests
{
    private static readonly byte[] Greeting = "hello from C#\n"u8.ToArray();
    // BLKGETSIZE64, which busybox's blockdev asks a device for
    private static readonly IoctlCommand GetSize64 = IoctlCommand.Read<ulong>((char)0x12, 114);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<LinuxMachine> StartAsync(int cpus, params ManagedDeviceDefinition[] devices)
    {
        var machine = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, ManagedDevices = new ManagedDevicesOptions { Devices = devices } });
        await machine.StartAsync(Token);
        await machine.ManagedDevices!.Ready.WaitAsync(BootedMachine.BootTimeout, Token);
        return machine;
    }

    private static async Task<string> ShellAsync(LinuxMachine machine, string script)
    {
        var r = await machine.ExecuteAsync("sh", ["-c", BootedMachine.Script(script)], new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(60) }, Token);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode}: {r.StandardOutput}{r.StandardError}");
        return r.StandardOutput;
    }

    /// <summary>
    /// The nodes given at boot are there when user space starts, with their modes and owners, and each file operation
    /// reaches its handler: reads at an offset, writes, ioctl, poll, a pipe in both directions, and a signal that
    /// cancels a read the host holds. On one CPU and on several (whose requests reach CPU 0's host by an interrupt).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheGuestUsesTheNodesOfTheHost(int cpus)
    {
        var written = new StringBuilder();
        DeviceOpenContext? writer = null;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var machine = await StartAsync(cpus,
            new ManagedDeviceDefinition("rltest/greeting", ManagedDevice.Create(_ => new TextFile(Greeting)))
            {
                Seekable = true,
                Size = Greeting.Length,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                UserId = 1000,
                GroupId = 1001,
            },
            new ManagedDeviceDefinition("rltest/sink", ManagedDevice.Create(c =>
            {
                writer = c;
                return new SinkFile(written);
            })),
            new ManagedDeviceDefinition("rltest/disk", ManagedDevice.Create(_ => new DiskFile())),
            new ManagedDeviceDefinition("rltest/bell", ManagedDevice.Create(_ => new BellFile(ring: true))),
            new ManagedDeviceDefinition("rltest/quiet", ManagedDevice.Create(_ => new BellFile(ring: false))),
            new ManagedDeviceDefinition("rltest/held", ManagedDevice.Create(_ => new HeldFile(held, heldDisposed))),
            new ManagedDeviceDefinition("rltest/echo", ManagedDevice.FromPipe(EchoAsync)));
        var devices = machine.ManagedDevices!;
        Assert.All(devices, n => Assert.True(n.IsCreated, n.Path));
        var greeting = devices.Find("rltest/greeting")!;

        string output = await ShellAsync(machine, """
            stat -c '%A %u %g %t:%T' /dev/rltest/greeting
            cat /dev/rltest/greeting
            dd if=/dev/rltest/greeting bs=1 skip=6 count=4 2>/dev/null; echo
            printf 'abc' > /dev/rltest/sink
            blockdev --getsize64 /dev/rltest/disk
            read -t 20 line < /dev/rltest/bell && echo "bell: $line"
            read -t 1 line < /dev/rltest/quiet || echo "quiet: $?"
            exec 3<>/dev/rltest/echo
            echo ping >&3
            read -t 20 line <&3 && echo "echo: $line"
            exec 3>&-
            ls /sys/class/rlcdev | sort | xargs
            """);
        Assert.Equal($"""
            crw-r----- 1000 1001 {greeting.Major:x}:{greeting.Minor:x}
            hello from C#
            from
            123456789
            bell: ring
            quiet: {QuietStatus(output)}
            echo: ping
            rltest!bell rltest!disk rltest!echo rltest!greeting rltest!held rltest!quiet rltest!sink

            """.ReplaceLineEndings("\n"), output);
        Assert.Equal("abc", written.ToString());
        Assert.Equal(("sh", 0u, FileAccess.Write), (writer!.Value.Command, writer.Value.UserId, writer.Value.Access));

        // A read the host holds: timeout's SIGTERM ends cat, and the host's handler is cancelled
        var r = await machine.ExecuteAsync("sh", ["-c", "timeout 2 cat /dev/rltest/held; echo rc=$?"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        Assert.NotEqual("rc=0\n", r.StandardOutput);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        await heldDisposed.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(0, devices.Find("rltest/held")!.OpenFiles);
    }

    // busybox's read gives 128 + SIGALRM's number (142) when -t expires; others give 1
    private static string QuietStatus(string output)
    {
        int at = output.IndexOf("quiet: ", StringComparison.Ordinal);
        Assert.True(at >= 0, output);
        string status = output[(at + 7)..].Split('\n')[0];
        Assert.NotEqual("0", status);
        return status;
    }

    /// <summary>
    /// The answer to a read that fails takes the file's readiness to the guest as one that succeeds does: here a
    /// read drops EPOLLIN and fails with EAGAIN while every event buffer is used (an inline handler, which the guest
    /// cannot take events during, changes the readiness more often than there are buffers), so the host sends the
    /// change in the answer alone and spares the READY event. The next poll sees no EPOLLIN and does not read.
    /// </summary>
    [Fact]
    public async Task AFailedReadTakesTheReadinessToTheGuest()
    {
        var file = new DrainedFile();
        await using var machine = await StartAsync(1,
            new ManagedDeviceDefinition("rltest/drained", ManagedDevice.Create(_ => file)) { Dispatch = ManagedDeviceDispatch.Inline });
        string output = await ShellAsync(machine, """
            exec 3</dev/rltest/drained
            read -t 20 -n 1 line <&3; echo "first: $?"
            read -t 1 -n 1 line <&3; echo "second: $? [$line]"
            exec 3<&-
            """);
        Assert.Matches(@"^first: [1-9][0-9]*\nsecond: [1-9][0-9]* \[\]\n$", output);
        Assert.Equal(1, Volatile.Read(ref file.Reads));
    }

    /// <summary>Nodes added and removed while the guest runs; a file open on a removed node fails, and is released.</summary>
    [Fact]
    public async Task NodesComeAndGoWhileTheMachineRuns()
    {
        await using var machine = await StartAsync(1);
        var devices = machine.ManagedDevices!;
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = await devices.AddAsync(new ManagedDeviceDefinition("hot/plug", ManagedDevice.Create(_ => new TextFile(Greeting, disposed))), Token);
        Assert.True(node.IsCreated);
        Assert.Equal("hello from C#\n", await ShellAsync(machine, "cat /dev/hot/plug"));

        // A name the guest has already is refused
        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(async () => await devices.AddAsync("hot/plug", ManagedDevice.Create(_ => new TextFile(Greeting)), Token));
        Assert.Contains("already", duplicate.Message);

        // Names the guest's /dev has already: another device's node, the directory of a node, a node as a directory
        foreach (var (name, error) in new[] { ("null", LinuxErrno.EEXIST), ("hot", LinuxErrno.EEXIST), ("null/x", LinuxErrno.ENOTDIR) })
        {
            var refused = await Assert.ThrowsAsync<DeviceException>(async () => await devices.AddAsync(name, ManagedDevice.Create(_ => new TextFile(Greeting)), Token));
            Assert.Equal(error, refused.Error);
            Assert.Null(devices.Find(name));
        }
        Assert.Equal("crw-rw-rw- 1:3\nhot!plug\n", await ShellAsync(machine, "stat -c '%A %t:%T' /dev/null; ls /sys/class/rlcdev"));

        // Remove it while a shell holds it open
        var holder = machine.ExecuteAsync("sh", ["-c", "exec 3</dev/hot/plug; echo opened; sleep 3; cat <&3; echo rc=$?"],
            new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(60) }, Token);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (node.OpenFiles == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the shell did not open the node");
            await Task.Delay(20, Token);
        }
        await node.RemoveAsync(Token);
        Assert.True(node.IsRemoved);
        var r = await holder;
        Assert.Equal("opened\nrc=1\n", r.StandardOutput);
        Assert.Contains("No such device", r.StandardError);
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal("gone\n", await ShellAsync(machine, "test -e /dev/hot/plug || echo gone"));

        // The name is free again, with another device number or the same
        var again = await devices.AddAsync("hot/plug", ManagedDevice.Create(_ => new TextFile("again\n"u8.ToArray())), Token);
        Assert.Equal("again\n", await ShellAsync(machine, "cat /dev/hot/plug"));
        Assert.True(again.IsCreated);
    }

    // ---- Devices ----

    private static async Task EchoAsync(System.IO.Pipelines.IDuplexPipe pipe, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var result = await pipe.Input.ReadAsync(cancellationToken);
                foreach (var segment in result.Buffer) await pipe.Output.WriteAsync(segment, cancellationToken);
                pipe.Input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Text at the file's offset (seekable nodes), or from its own position (streams).</summary>
    private sealed class TextFile(byte[] content, TaskCompletionSource? disposed = null) : ManagedDeviceFile
    {
        private long _position;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        {
            long offset = Node.Definition.Seekable ? io.Offset : _position;
            if (offset >= content.Length) return ValueTask.FromResult(0);
            int n = (int)Math.Min(buffer.Length, content.Length - offset);
            content.AsSpan((int)offset, n).CopyTo(buffer.Span);
            _position = offset + n;
            return ValueTask.FromResult(n);
        }

        public override ValueTask DisposeAsync()
        {
            disposed?.TrySetResult();
            return default;
        }
    }

    private sealed class SinkFile(StringBuilder into) : ManagedDeviceFile
    {
        public override ValueTask<int> WriteAsync(ReadOnlyMemory<byte> data, DeviceIoContext io, CancellationToken cancellationToken)
        {
            lock (into) into.Append(Encoding.UTF8.GetString(data.Span));
            return ValueTask.FromResult(data.Length);
        }
    }

    private sealed class DiskFile : ManagedDeviceFile
    {
        public override ValueTask<long> IoctlAsync(DeviceIoctl ioctl, CancellationToken cancellationToken)
        {
            if (ioctl.Command != GetSize64) throw new DeviceException(LinuxErrno.ENOTTY);
            ioctl.WriteOutput(123456789UL);
            return ValueTask.FromResult(0L);
        }
    }

    /// <summary>Not readable until, half a second after the open, it rings: then "ring\n" can be read.</summary>
    private sealed class BellFile : ManagedDeviceFile
    {
        private readonly Channel<byte> _bytes = Channel.CreateUnbounded<byte>();

        public BellFile(bool ring)
        {
            Readiness = PollEvents.Out;
            if (ring) _ = RingAsync();
        }

        private async Task RingAsync()
        {
            await Task.Delay(500);
            foreach (byte b in "ring\n"u8) _bytes.Writer.TryWrite(b);
            Readiness = PollEvents.In | PollEvents.Out;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        {
            int n = 0;
            while (n == 0)
            {
                while (n < buffer.Length && _bytes.Reader.TryRead(out byte b)) buffer.Span[n++] = b;
                if (n > 0) break;
                if (io.NonBlocking) throw new DeviceException(LinuxErrno.EAGAIN);
                await _bytes.Reader.WaitToReadAsync(cancellationToken);
            }
            if (_bytes.Reader.Count == 0) Readiness = PollEvents.Out;
            return n;
        }
    }

    /// <summary>
    /// Readable until its first read, which changes its readiness twice as often as there are event buffers (64),
    /// drops EPOLLIN and fails with EAGAIN; a later read gets a byte.
    /// </summary>
    private sealed class DrainedFile : ManagedDeviceFile
    {
        public int Reads;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Reads) > 1)
            {
                buffer.Span[0] = (byte)'x';
                return ValueTask.FromResult(1);
            }
            for (int i = 0; i < 128; i++) Readiness = PollEvents.In | PollEvents.Out | (i % 2 == 0 ? PollEvents.Priority : 0);
            Readiness = PollEvents.Out;
            throw new DeviceException(LinuxErrno.EAGAIN);
        }
    }

    /// <summary>A read that waits until it is cancelled.</summary>
    private sealed class HeldFile(TaskCompletionSource cancelled, TaskCompletionSource disposed) : ManagedDeviceFile
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, DeviceIoContext io, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        }

        public override ValueTask DisposeAsync()
        {
            disposed.TrySetResult();
            return default;
        }
    }
}

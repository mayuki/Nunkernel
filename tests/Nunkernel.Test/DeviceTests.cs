using System.Net;
using System.Net.Sockets;
using System.Text;
using Nunkernel.Devices;
using Nunkernel.Networking;

namespace Nunkernel.Test;

/// <summary>Block devices, the data disk, the network and distro images with the real kernel.</summary>
public class DeviceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheDataDiskPersistsAcrossBoots()
    {
        string dir = Directory.CreateTempSubdirectory("nunkernel-test-").FullName;
        try
        {
            string data = Path.Combine(dir, "data.img");
            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                var r = await m.ExecuteAsync("sh", ["-c", "mountpoint /data && echo kept > /data/note && sync"], cancellationToken: Token);
                Assert.Equal(0, r.ExitCode);
                await m.ExecuteAsync("poweroff", cancellationToken: Token).ContinueWith(_ => { }, Token);
                await m.Completion.WaitAsync(BootedMachine.BootTimeout, Token);
            }
            Assert.True(new FileInfo(data).Length >= 1L << 30); // created from the bundled template (sparse)

            await using (var m = BootedMachine.CreateOrSkip(o => o with { DataDiskPath = data }))
            {
                await m.StartAsync(Token);
                var r = await m.ExecuteAsync("cat", ["/data/note"], cancellationToken: Token);
                Assert.Equal("kept\n", r.StandardOutput);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task TheGuestReachesTheHostThroughTheNat()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Token);
            var stream = client.GetStream();
            var buffer = new byte[4096];
            await stream.ReadAtLeastAsync(buffer, 16, throwOnEndOfStream: false, Token);
            await stream.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 15\r\n\r\nhello the guest"u8.ToArray(), Token);
        }, Token);

        using var network = new NetStack(new NetStackOptions { HostLoopback = true });
        await using var m = BootedMachine.CreateOrSkip(o => o with { Network = network });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", $"ip -4 addr show eth0 | grep -o 'inet [0-9.]*'; wget -qO- http://10.0.2.2:{port}/"],
            new GuestProcessOptions { Timeout = TimeSpan.FromSeconds(60) }, Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("inet 10.0.2.15\nhello the guest", r.StandardOutput);
        await serve;
        Assert.True(network.Statistics.TcpOpened >= 1);
    }

    /// <summary>virtio-gpu over kwvirtio: the stock driver finds the card, on one CPU and on several.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheGuestGetsAGraphicsCardWhenItIsOfferedOne(int cpus)
    {
        await using var m = BootedMachine.CreateOrSkip(o => o with { Cpus = cpus, Gpu = new VirtioGpuOptions { Width = 1024, Height = 600 } });
        await m.StartAsync(Token);
        // The connector's modes come from the host's EDID once it is probed
        var r = await m.ExecuteAsync("sh", ["-c", "ls /dev/dri; cd /sys/class/drm/card0-Virtual-1 && echo detect > status && cat status modes; " +
            "dmesg | grep -o 'Initialized virtio_gpu [0-9.]* for kwvirtio.0'"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        Assert.Matches(@"^card0\nrenderD128\nconnected\n1024x600\nInitialized virtio_gpu [0-9.]+ for kwvirtio\.0\n$", r.StandardOutput);
        Assert.Equal((1024, 600, 96), m.Gpu!.DisplaySize);
        Assert.Equal(0, m.Gpu.Statistics.Errors);
        Assert.True(m.Gpu.Statistics.Commands >= 2); // the display info and the EDID at least
    }

    [Fact]
    public async Task AGuestThatIsOfferedNoGraphicsCardHasNone()
    {
        await using var m = BootedMachine.CreateOrSkip();
        await m.StartAsync(Token);
        Assert.Null(m.Gpu);
        var r = await m.ExecuteAsync("sh", ["-c", "ls /dev/dri /sys/bus/virtio/devices 2>&1; dmesg | grep -c -i -E 'kwvirtio|drm'"], cancellationToken: Token);
        Assert.Equal("ls: /dev/dri: No such file or directory\n/sys/bus/virtio/devices:\n0\n", r.StandardOutput);
    }
    [Fact]
    public async Task AlpineBootsFromItsDistroImage()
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
        await using var m = BootedMachine.CreateOrSkip(o => o with { DistroImage = image, MemoryMiB = 256 });
        await m.StartAsync(Token);
        var r = await m.ExecuteAsync("sh", ["-c", "cat /etc/alpine-release; id -un; touch ~/written && echo writable"], cancellationToken: Token);
        Assert.Equal(0, r.ExitCode);
        var lines = r.StandardOutput.Split('\n');
        Assert.Matches(@"^3\.\d+", lines[0]);
        Assert.Equal("user", lines[1]); // the distro images' default user
        Assert.Equal("writable", lines[2]); // the overlay root takes writes
        await m.WaitForConsoleOutputAsync("Welcome to Alpine Linux", BootedMachine.CommandTimeout, Token);
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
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

using System.Net;
using System.Net.Sockets;
using System.Text;
using Nunkernel.Devices;
using Nunkernel.Networking;

namespace Nunkernel.Test;

/// <summary>
/// The Debian distro image with networking, a graphics card and the guest programs of tests/guest (built into
/// artifacts/guest by the solution) mounted at /guest. Debian has what CoreCLR needs (glibc, libstdc++, libgcc_s, OpenSSL); the programs run
/// without ICU (invariant globalization).
/// </summary>
public sealed class DebianDotNetMachine : IAsyncLifetime
{
    public const string GuestApps = "/guest";

    private NetStack? _network;
    private LinuxMachine? _machine;

    public LinuxMachine Machine => _machine ?? throw new InvalidOperationException("the machine was not started");

    /// <summary>Why the tests are skipped, or null.</summary>
    public string? SkipReason { get; private set; }

    /// <summary>artifacts/guest, found above the test's directory.</summary>
    public static string? FindGuestApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "artifacts", "guest");
            if (File.Exists(Path.Combine(candidate, "Nunkernel.GuestApp", "Nunkernel.GuestApp"))) return candidate;
        }
        return null;
    }

    public async ValueTask InitializeAsync()
    {
        string? kernel = LinuxMachine.FindKernel();
        string? apps = FindGuestApps();
        if (kernel is null) { SkipReason = "artifacts/unkernel.wasm was not found"; return; }
        if (apps is null) { SkipReason = "the guest programs were not built (artifacts/guest)"; return; }
        string debian;
        try
        {
            debian = await DistroImages.FetchAsync("debian", cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            SkipReason = $"the Debian image is not available: {ex.Message}";
            return;
        }

        _network = new NetStack(new NetStackOptions { HostLoopback = true });
        _machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = kernel,
            DistroImage = debian,
            MemoryMiB = 1024,
            Network = _network,
            Gpu = new VirtioGpuOptions { Width = 640, Height = 400 },
        });
        await _machine.StartAsync(TestContext.Current.CancellationToken);
        await _machine.MountAsync(apps, GuestApps, readOnly: true, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_machine is not null) await _machine.DisposeAsync();
        _network?.Dispose();
    }
}

/// <summary>.NET in the guest (M7): CoreCLR and ASP.NET Core programs built for linux-arm64.</summary>
public class GuestDotNetTests(DebianDotNetMachine debian) : IClassFixture<DebianDotNetMachine>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly GuestProcessOptions Long = new() { Timeout = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromMinutes(3) };

    private LinuxMachine Machine
    {
        get
        {
            Assert.SkipWhen(debian.SkipReason is not null, debian.SkipReason ?? "");
            return debian.Machine;
        }
    }

    [Fact]
    public async Task CoreClrPassesTheRuntimeChecks()
    {
        var machine = Machine;
        // A server on the host, reached as 10.0.2.2 through the NAT
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = ServeOnceAsync(listener, "hello from the host\n");

        var r = await machine.ExecuteAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestApp/Nunkernel.GuestApp",
            ["--http", $"http://10.0.2.2:{port}/"], Long, Token);

        Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        foreach (string check in new[] { "runtime", "threads", "tasks", "gc", "pinvoke", "exceptions", "codegen", "simd", "crypto", "files", "process", "sockets", "http" })
            Assert.Contains($"ok   {check} ", r.StandardOutput);
        Assert.Contains("linux-arm64 Arm64", r.StandardOutput);
        Assert.Contains("hello from the host", r.StandardOutput);
        Assert.EndsWith("0 failure(s)\n", r.StandardOutput);
        await server;
    }

    [Fact]
    public async Task NativeAotPassesTheRuntimeChecks()
    {
        var machine = Machine;
        Assert.SkipWhen(!File.Exists(Path.Combine(DebianDotNetMachine.FindGuestApps()!, "Nunkernel.GuestApp.Aot", "Nunkernel.GuestApp")),
            "the Native AOT build was not made (eng/build-guest-aot.sh)");

        var r = await machine.ExecuteAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestApp.Aot/Nunkernel.GuestApp", options: Long, cancellationToken: Token);

        Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        Assert.Contains("Native AOT", r.StandardOutput);
        Assert.Contains("ok   codegen ", r.StandardOutput); // expression trees interpreted
        Assert.EndsWith("0 failure(s)\n", r.StandardOutput);
    }

    [Fact]
    public async Task KestrelServesTheHostThroughAForwardedPort()
    {
        var machine = Machine;
        await using var web = await machine.SpawnAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestWeb/Nunkernel.GuestWeb",
            options: new GuestProcessOptions
            {
                Environment = new Dictionary<string, string> { ["ASPNETCORE_URLS"] = "http://127.0.0.1:5000" },
                ConnectTimeout = TimeSpan.FromMinutes(3),
            }, cancellationToken: Token);
        var stdout = new StreamReader(web.StandardOutput);
        string? line = await stdout.ReadLineAsync(Token).AsTask().WaitAsync(TimeSpan.FromMinutes(3), Token);
        Assert.StartsWith("listening on http://127.0.0.1:5000", line);

        using var forward = machine.ForwardPort(0, 5000);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{forward.LocalEndPoint.Port}/"), Timeout = TimeSpan.FromMinutes(2) };
        Assert.Equal("Hello from ASP.NET Core on .NET 10", (await http.GetStringAsync("", Token))[..34]);
        var echo = await http.PostAsync("echo", new StringContent("hello kestrel"), Token);
        Assert.Equal("13:lertsek olleh", await echo.Content.ReadAsStringAsync(Token));
        Assert.Equal("""{"n":1000,"sum":500500}""", await http.GetStringAsync("sum/1000", Token));
        for (int i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("", Token)).StatusCode);

        Assert.Equal("bye\n", await (await http.PostAsync("quit", null, Token)).Content.ReadAsStringAsync(Token));
        var status = await web.Exited.WaitAsync(TimeSpan.FromMinutes(2), Token);
        Assert.Equal(0, status.ExitCode);
    }

    /// <summary>
    /// A KMS client on the virtio-gpu card (the guest program's kms check): what it draws into a dumb buffer and
    /// flushes is the picture the host reads, and nothing of it stays once the client is gone.
    /// </summary>
    [Fact]
    public async Task AKmsClientsPictureReachesTheHost()
    {
        var machine = Machine;
        var gpu = machine.Gpu!;
        var (width, height, _) = gpu.DisplaySize;
        byte[]? picture = null;
        var flushed = new List<GpuRectangle>();
        // On a kernel thread, with the picture as the guest has just flushed it
        void OnFlushed(GpuRectangle rectangle)
        {
            var copy = new byte[width * height * 4];
            if (!gpu.CopyScanout(copy)) return;
            lock (flushed)
            {
                picture = copy;
                flushed.Add(rectangle);
            }
        }

        gpu.Flushed += OnFlushed;
        try
        {
            var r = await machine.ExecuteAsync($"{DebianDotNetMachine.GuestApps}/Nunkernel.GuestApp/Nunkernel.GuestApp", ["kms"], Long with { User = "root" }, Token);
            Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
            Assert.Contains($"ok   kms ", r.StandardOutput);
            Assert.Contains($": {width}x{height} on connector ", r.StandardOutput);
            // The card closed, the driver turns the CRTC off and gives the buffer's resource back
            Assert.True(SpinWait.SpinUntil(() => gpu.ScanoutSize is null, TimeSpan.FromSeconds(30)), "the scanout is still set");
        }
        finally
        {
            gpu.Flushed -= OnFlushed;
        }

        lock (flushed)
        {
            // The whole picture when the mode was set, then only the rectangle the client flushed
            Assert.True(flushed.Count >= 2, $"{flushed.Count} flush(es)");
            var middle = new GpuRectangle(width / 4, height / 4, width / 2, height / 2);
            Assert.Equal(middle, flushed[^1]);
            Assert.NotNull(picture);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    bool inside = x >= middle.X && x < middle.X + middle.Width && y >= middle.Y && y < middle.Y + middle.Height;
                    (byte Blue, byte Green, byte Red) expected = inside ? ((byte)0x40, (byte)0x80, (byte)0xFF) : ((byte)x, (byte)y, (byte)(x ^ y));
                    int at = (y * width + x) * 4;
                    if ((picture[at], picture[at + 1], picture[at + 2]) != expected)
                        Assert.Fail($"the pixel at {x},{y} is {picture[at + 2]:x2}{picture[at + 1]:x2}{picture[at]:x2}, not {expected.Red:x2}{expected.Green:x2}{expected.Blue:x2}");
                }
        }
        var statistics = gpu.Statistics;
        Assert.True(statistics.Transfers >= 2 && statistics.Errors == 0, statistics.ToString());
    }
    /// <summary>Answers one HTTP request with <paramref name="body"/>.</summary>
    private static async Task ServeOnceAsync(TcpListener listener, string body)
    {
        using var client = await listener.AcceptTcpClientAsync(Token);
        var stream = client.GetStream();
        var request = new StringBuilder();
        var buffer = new byte[4096];
        while (!request.ToString().Contains("\r\n\r\n"))
        {
            int n = await stream.ReadAsync(buffer, Token);
            if (n == 0) return;
            request.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        await stream.WriteAsync(response, Token);
    }
}

/// <summary>
/// The .NET SDK in the guest (M7's last step): <c>dotnet new</c>, <c>dotnet build</c> (MSBuild and Roslyn, several
/// processes) and <c>dotnet run</c>. It takes minutes even with the precompiled kernel, so it runs only when asked
/// (<c>dotnet test -- --explicit on</c>) and when eng/fetch-guest-sdk.sh has fetched the SDK.
/// </summary>
public class GuestSdkTests
{
    [Fact(Explicit = true)]
    public async Task SdkCreatesBuildsAndRunsAConsoleApp()
    {
        var token = TestContext.Current.CancellationToken;
        string? kernel = LinuxMachine.FindKernel();
        Assert.SkipWhen(kernel is null, "artifacts/unkernel.wasm was not found");
        string? sdk = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && sdk is null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "artifacts", "guest-sdk", "dotnet"))) sdk = Path.Combine(dir.FullName, "artifacts", "guest-sdk");
        Assert.SkipWhen(sdk is null, "the SDK was not fetched (eng/fetch-guest-sdk.sh)");

        await using var machine = LinuxMachine.Create(new LinuxMachineOptions
        {
            KernelPath = kernel,
            DistroImage = await DistroImages.FetchAsync("debian", cancellationToken: token),
            MemoryMiB = 2048,
            Precompile = true,
        });
        await machine.StartAsync(token);
        await using var mount = await machine.MountAsync(sdk!, "/sdk", readOnly: true, token);
        var r = await machine.ExecuteAsync("sh", ["-c", BootedMachine.Script("""
            export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 PATH=/sdk:$PATH
            cd /tmp && dotnet new console -o hello >/dev/null 2>&1 && cd hello &&
            dotnet build --disable-build-servers -v:q -nologo && dotnet run --no-build
            """)], new GuestProcessOptions { Timeout = TimeSpan.FromMinutes(40), ConnectTimeout = TimeSpan.FromMinutes(3) }, token);

        Assert.True(r.ExitCode == 0, $"exit code {r.ExitCode}:\n{r.StandardOutput}{r.StandardError}");
        Assert.EndsWith("Hello, World!\n", r.StandardOutput);
    }
}

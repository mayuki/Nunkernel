using System.Formats.Tar;
using System.Text;

namespace Nunkernel.Containers.Test;

/// <summary>Mounts, volumes and archives of containers in machines in this process (skipped without the kernel).</summary>
public sealed class InProcessStorageTests() : StorageTests(helper: false);

/// <summary>Mounts, volumes and archives of containers in helper processes (skipped without the kernel or nunc).</summary>
public sealed class HelperStorageTests() : StorageTests(helper: true);

/// <summary>Tmpfs, bind mounts, volumes, and copying files into and out of containers, of <see cref="TestImage"/>.</summary>
public abstract class StorageTests(bool helper) : IAsyncLifetime
{
    private const string Image = TestImage.Reference;
    private readonly string _store = Path.Combine(Path.GetTempPath(), "nunkernel-containers-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _host = Path.Combine(Path.GetTempPath(), "nunkernel-containers-host-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private ContainerEngine _engine = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(LinuxMachine.FindKernel() is null, "unkernel.wasm was not found (kernel/unkernel.wasm, or run eng/fetch-unkernel)");
        Assert.SkipWhen(helper && !File.Exists(TestImage.Helper.FileName), $"{TestImage.Helper.FileName} was not built");
        Directory.CreateDirectory(_host);
        (await TestImage.BuildAsync()).Push(_registry, "test/busybox", "1");
        _engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
        {
            StoreDirectory = _store,
            HttpClient = _registry.CreateClient(),
            Credentials = new NoCredentials(),
            SandboxHelper = helper ? TestImage.Helper : null,
        }, Token);
        await _engine.Images.PullAsync(Image, cancellationToken: Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null)
        {
            foreach (var container in _engine.Containers.List())
            {
                try { await _engine.Containers.Get(container.Id).KillAsync(cancellationToken: CancellationToken.None); }
                catch (Exception) { }
            }
            await _engine.DisposeAsync();
        }
        foreach (string directory in (string[])[_store, _host])
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task<Container> CreateAsync(ContainerSpec spec) => _engine.Containers.CreateAsync(spec with { MemoryMiB = spec.MemoryMiB ?? 256 }, Token);

    /// <summary>Runs a container to its end: its exit code and output (both streams).</summary>
    private async Task<(int ExitCode, string Output)> RunAsync(ContainerSpec spec)
    {
        var output = new StringBuilder();
        var container = await CreateAsync(spec);
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        var exit = await container.WaitAsync(Token).WaitAsync(TimeSpan.FromMinutes(2), Token);
        if (spec.AutoRemove)
        {
            for (int i = 0; i < 50 && _engine.Containers.Find(container.Id) is not null; i++) await Task.Delay(100, Token);
        }
        else
        {
            await container.RemoveAsync(cancellationToken: Token);
        }
        lock (output) return (exit.ExitCode, output.ToString());
    }

    private Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<ContainerMount> mounts, string script)
        => RunAsync(new ContainerSpec { Image = Image, Command = ["sh", "-c", script], Mounts = mounts });

    private static MemoryStream Tar(params (string Name, string? Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = new PaxTarEntry(content is null ? TarEntryType.Directory : TarEntryType.RegularFile, name)
                {
                    Mode = content is null ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100,
                };
                if (content is not null) entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content));
                writer.WriteEntry(entry);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static async Task<Dictionary<string, string?>> ReadTarAsync(Stream tar)
    {
        var entries = new Dictionary<string, string?>();
        await using var reader = new TarReader(tar);
        while (await reader.GetNextEntryAsync(copyData: false, Token) is { } entry)
        {
            string? content = null;
            if (entry.DataStream is { } data)
            {
                using var text = new StreamReader(data);
                content = await text.ReadToEndAsync(Token);
            }
            entries[entry.Name.TrimEnd('/')] = entry.EntryType == TarEntryType.Directory ? null : content;
        }
        return entries;
    }

    [Fact]
    public async Task MountsTmpfsAndHostDirectoriesAndFiles()
    {
        string shared = Directory.CreateDirectory(Path.Combine(_host, "shared")).FullName;
        string readOnly = Directory.CreateDirectory(Path.Combine(_host, "read-only")).FullName;
        File.WriteAllText(Path.Combine(shared, "in.txt"), "from the host\n");
        string file = Path.Combine(_host, "app.conf");
        File.WriteAllText(file, "setting=1\n");

        var (exitCode, output) = await RunAsync(
            [ContainerMount.Bind(shared, "/mnt/shared"), ContainerMount.Bind(readOnly, "/mnt/ro", readOnly: true),
             ContainerMount.Bind(file, "/etc/app.conf", readOnly: true), ContainerMount.Tmpfs("/scratch", "size=4m")],
            "cat /mnt/shared/in.txt; echo back > /mnt/shared/out.txt; cat /etc/app.conf; " +
            "echo x > /mnt/ro/f 2>/dev/null || echo refused; grep ' /scratch tmpfs ' /proc/mounts; echo y > /scratch/y && cat /scratch/y");

        Assert.Equal(0, exitCode);
        Assert.Contains("from the host\n", output);
        Assert.Contains("setting=1\n", output);
        Assert.Contains("refused\n", output);
        Assert.Contains("size=4096k", output);
        Assert.Contains("y\n", output);
        Assert.Equal("back\n", File.ReadAllText(Path.Combine(shared, "out.txt")));
        Assert.Empty(Directory.GetFiles(readOnly));
    }

    [Fact]
    public async Task KeepsAVolumeAcrossContainersWithTheImageFilesCopiedUpOnce()
    {
        // /etc/dir of the image holds b: copied into the new volume, then the volume's own content
        var mounts = new[] { ContainerMount.Volume("data", "/etc/dir") };
        var first = await RunAsync(mounts, "ls /etc/dir; echo mine > /etc/dir/mine; rm /etc/dir/b");
        var second = await RunAsync(mounts, "ls /etc/dir; cat /etc/dir/mine");

        Assert.Equal((0, "b\n"), first);
        Assert.Equal((0, "mine\nmine\n"), second);
        var volume = _engine.Volumes.Get("data");
        Assert.False(volume.Anonymous);
        Assert.True(volume.Size > 0 && volume.Size < 256L << 20, $"the volume's disk takes {volume.Size} bytes");
    }

    [Fact]
    public async Task GivesAVolumeToOneRunningContainerAndKeepsItWhileUsed()
    {
        var holder = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sleep", "1000"], Mounts = [ContainerMount.Volume("shared", "/data")] });
        await holder.StartAsync(cancellationToken: Token);
        var other = await CreateAsync(new ContainerSpec { Image = Image, Command = ["true"], Mounts = [ContainerMount.Volume("shared", "/data")] });

        await Assert.ThrowsAsync<VolumeInUseException>(() => other.StartAsync(cancellationToken: Token));
        await Assert.ThrowsAsync<VolumeInUseException>(() => _engine.Volumes.RemoveAsync("shared", Token));
        Assert.Equal(2, _engine.Volumes.GetUsers("shared").Count);

        await holder.RemoveAsync(force: true, Token);
        await other.StartAsync(cancellationToken: Token);
        Assert.Equal(0, (await other.WaitAsync(Token)).ExitCode);
        await other.RemoveAsync(cancellationToken: Token);
        await _engine.Volumes.RemoveAsync("shared", Token);
        Assert.Null(_engine.Volumes.Find("shared"));
    }

    [Fact]
    public async Task RemovesAnonymousVolumesWithTheirContainer()
    {
        var container = await CreateAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["true"],
            Mounts = [ContainerMount.Volume(null, "/anonymous"), ContainerMount.Volume("named", "/named")],
        });
        Assert.Equal(2, _engine.Volumes.List().Count);
        Assert.Single(_engine.Volumes.List(), v => v.Anonymous);

        await container.RemoveAsync(cancellationToken: Token, removeVolumes: true);
        Assert.Equal(["named"], _engine.Volumes.List().Select(v => v.Name));

        var (exitCode, _) = await RunAsync(new ContainerSpec
        {
            Image = Image,
            Command = ["sh", "-c", "echo x > /anonymous/x"],
            Mounts = [ContainerMount.Volume(null, "/anonymous")],
            AutoRemove = true,
        });
        Assert.Equal(0, exitCode);
        Assert.Equal(["named"], _engine.Volumes.List().Select(v => v.Name));
    }

    [Fact]
    public async Task CopiesFilesIntoAndOutOfACreatedOrExitedContainer()
    {
        var container = await CreateAsync(new ContainerSpec { Image = Image, Command = ["cat", "/etc/in/hello.txt"] });
        await container.CopyToAsync("/etc", Tar(("in", null), ("in/hello.txt", "hello\n")), Token);
        var stat = await container.StatPathAsync("/etc/in/hello.txt", Token);
        Assert.Equal(("hello.txt", 6L, false), (stat.Name, stat.Size, stat.IsDirectory));
        Assert.True((await container.StatPathAsync("/etc/in", Token)).IsDirectory);

        var output = new StringBuilder();
        await container.StartAsync((_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data)); }, Token);
        Assert.Equal(0, (await container.WaitAsync(Token)).ExitCode);
        lock (output) Assert.Equal("hello\n", output.ToString());

        await using var tar = await container.CopyFromAsync("/etc/in", Token);
        var entries = await ReadTarAsync(tar);
        Assert.Equal(new Dictionary<string, string?> { ["in"] = null, ["in/hello.txt"] = "hello\n" }, entries);
        await Assert.ThrowsAsync<ContainerPathNotFoundException>(() => container.StatPathAsync("/nope", Token));
        await Assert.ThrowsAsync<ContainerPathNotFoundException>(() => container.CopyFromAsync("/nope", Token));
    }

    [Fact]
    public async Task CopiesFilesIntoAndOutOfARunningContainer()
    {
        var container = await CreateAsync(new ContainerSpec { Image = Image, Command = ["sleep", "1000"] });
        await container.StartAsync(cancellationToken: Token);
        await container.CopyToAsync("/", Tar(("x.txt", "copied in\n")), Token);

        var result = await container.ExecAsync(["cat", "/x.txt"], cancellationToken: Token);
        Assert.Equal((0, "copied in\n"), (result.ExitCode, result.StandardOutput));
        await using var tar = await container.CopyFromAsync("/etc/kept", Token);
        Assert.Equal(new Dictionary<string, string?> { ["kept"] = "kept\n" }, await ReadTarAsync(tar));
        Assert.Equal(5, (await container.StatPathAsync("/etc/kept", Token)).Size);
        await Assert.ThrowsAsync<ContainerPathNotFoundException>(() => container.CopyToAsync("/nope", Tar(("y", "y")), Token));
        await container.RemoveAsync(force: true, Token);
    }
}

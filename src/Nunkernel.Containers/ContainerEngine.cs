using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers;

/// <summary>How an engine is set up.</summary>
public sealed record ContainerEngineOptions
{
    /// <summary>Where images, containers and volumes are kept. Default: <see cref="ContainerEngine.DefaultStoreDirectory"/>.</summary>
    public string? StoreDirectory { get; init; }

    /// <summary>The HTTP client registries are reached with; default: one shared, without a time-out.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Where registry credentials come from; default: <see cref="DockerConfigCredentials"/> (what <c>docker login</c> keeps).</summary>
    public IRegistryCredentialProvider? Credentials { get; init; }

    /// <summary>
    /// Registries that may be reached over plain HTTP when HTTPS fails, besides loopback ones (<c>localhost:5000</c>).
    /// Default: <c>NUNKERNEL_INSECURE_REGISTRIES</c>, separated by commas.
    /// </summary>
    public IReadOnlyList<string>? InsecureRegistries { get; init; }

    /// <summary>The kernel containers' machines run; default: <see cref="LinuxMachine.FindKernel"/>.</summary>
    public string? KernelPath { get; init; }

    /// <summary>Run the precompiled kernel (built once and cached; see <see cref="LinuxMachineOptions.Precompile"/>). Default: true.</summary>
    public bool Precompile { get; init; } = true;

    /// <summary>What precompiling the kernel (the first time) reports.</summary>
    public Action<KernelPrecompileProgress>? PrecompileProgress { get; init; }

    /// <summary>
    /// Run containers' guest code on the host's own engine (<see cref="LinuxMachineOptions.EnableGuestCpu"/>; experimental,
    /// several times as fast where it runs) unless a container says otherwise. Default: <c>NUNKERNEL_CONTAINERS_CPU_NATIVE=1</c>.
    /// </summary>
    public bool GuestCpu { get; init; } = Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_CPU_NATIVE") is "1" or "true";

    /// <summary>
    /// Make containers' roots of their image's layers, shared: each layer an erofs image (made as the image is pulled),
    /// mounted read-only under an overlay whose upper directory is on the container's disk, instead of unpacking the
    /// layers onto each container's disk. Containers made before keep the root they have. Default: true, unless
    /// <c>NUNKERNEL_CONTAINERS_SHARED_LAYERS=0</c>.
    /// </summary>
    public bool ShareImageLayers { get; init; } = Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_SHARED_LAYERS") is not ("0" or "false");

    /// <summary>The machines' messages (boot, devices).</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// The program that runs a container's machine in a helper process of its own (one that calls
    /// <see cref="ContainerSandboxHelper.RunAsync"/>), so that containers outlive this process and other processes
    /// on the store can stop, kill, exec in and attach to them. Default: none, containers run in this process.
    /// </summary>
    public SandboxHelperCommand? SandboxHelper { get; init; }

    /// <summary>
    /// With <see cref="SandboxHelper"/>, how many helper processes to keep ready for the next containers (0: none, a
    /// helper is started for each container): each has booted a machine and taken it apart, so that its container
    /// takes the loaded kernel (as the containers of one process do), and one whose container has stopped comes back
    /// for another. The helpers kept ready end with the engine; those with a container end once it stops.
    /// </summary>
    public int WarmSandboxHelpers { get; init; }
}

/// <summary>
/// Containers on Nunkernel: OCI images pulled into a store, run as containers each in a Linux machine of its own
/// (see docs/containers.md). Several engines (in this process or others, such as the daemon) may share a store.
/// </summary>
public sealed class ContainerEngine : IAsyncDisposable
{
    private readonly Lazy<string?> _kernelRelease;

    private ContainerEngine(string storeDirectory, ImageService images, ContainerEngineOptions options)
    {
        StoreDirectory = storeDirectory;
        Images = images;
        Volumes = new VolumeService(storeDirectory);
        Networks = new NetworkService(storeDirectory);
        Containers = new ContainerService(storeDirectory, images, Volumes, Networks, options);
        _kernelRelease = new(() => ReadKernelRelease(options.KernelPath ?? LinuxMachine.FindKernel()));
    }

    /// <summary>The release of the kernel the containers run (what <c>uname -r</c> says in them), from its banner; null when the kernel is not found.</summary>
    public string? KernelRelease => _kernelRelease.Value;

    // "Linux version 7.3.8+ (builder) ..." is in the kernel's data (with the "Linux version %s" format beside it)
    private static string? ReadKernelRelease(string? kernel)
    {
        if (kernel is null || !File.Exists(kernel)) return null;
        try
        {
            byte[] data = File.ReadAllBytes(kernel);
            ReadOnlySpan<byte> banner = "Linux version "u8;
            var rest = data.AsSpan();
            while (rest.IndexOf(banner) is var at and >= 0)
            {
                rest = rest[(at + banner.Length)..];
                int end = rest.IndexOfAny((byte)' ', (byte)0);
                if (end > 0 && rest[0] != (byte)'%' && end < 64) return System.Text.Encoding.ASCII.GetString(rest[..end]);
            }
        }
        catch (IOException)
        {
        }
        return null;
    }

    /// <summary>The store's directory.</summary>
    public string StoreDirectory { get; }

    /// <summary>The images.</summary>
    public ImageService Images { get; }

    /// <summary>The containers.</summary>
    public ContainerService Containers { get; }

    /// <summary>The volumes.</summary>
    public VolumeService Volumes { get; }

    /// <summary>The networks.</summary>
    public NetworkService Networks { get; }

    /// <summary>
    /// <c>NUNKERNEL_CONTAINERS_DIR</c>, else the user's data directory: <c>%LOCALAPPDATA%\Nunkernel\containers</c> on
    /// Windows, <c>$XDG_DATA_HOME/nunkernel/containers</c> or <c>~/.local/share/nunkernel/containers</c> elsewhere.
    /// </summary>
    public static string DefaultStoreDirectory
    {
        get
        {
            if (Environment.GetEnvironmentVariable("NUNKERNEL_CONTAINERS_DIR") is { Length: > 0 } dir) return Path.GetFullPath(dir);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nunkernel", "containers");
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(data, "nunkernel", "containers");
        }
    }

    /// <summary>Opens the store (creating it when there is none).</summary>
    public static Task<ContainerEngine> OpenAsync(ContainerEngineOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ContainerEngineOptions();
        string store = Path.GetFullPath(options.StoreDirectory ?? DefaultStoreDirectory);
        Directory.CreateDirectory(store);
        var insecure = options.InsecureRegistries
            ?? (Environment.GetEnvironmentVariable("NUNKERNEL_INSECURE_REGISTRIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var registry = new RegistryClient(options.HttpClient, options.Credentials ?? new DockerConfigCredentials(), insecure);
        return Task.FromResult(new ContainerEngine(store, new ImageService(store, registry, options.ShareImageLayers), options));
    }

    /// <summary>Kills the containers this process runs (their machines cannot outlive it); those in helper processes go on.</summary>
    public async ValueTask DisposeAsync()
    {
        Containers.ShutDown();
        await Containers.DisposeHelperPoolAsync();
        await Containers.DetachAllAsync();
        await Containers.CancelRestartsAsync();
        foreach (var container in Containers.List().Where(c => Containers.GetRunning(c.Id) is not null))
            await Containers.Get(container.Id).DisposeAsync();
    }
}

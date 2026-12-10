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

    /// <summary>The machines' messages (boot, devices).</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// The program that runs a container's machine in a helper process of its own (one that calls
    /// <see cref="ContainerSandboxHelper.RunAsync"/>), so that containers outlive this process and other processes
    /// on the store can stop, kill, exec in and attach to them. Default: none, containers run in this process.
    /// </summary>
    public SandboxHelperCommand? SandboxHelper { get; init; }
}

/// <summary>
/// Containers on Nunkernel: OCI images pulled into a store, run as containers each in a Linux machine of its own
/// (see docs/containers.md). Several engines (in this process or others, such as the daemon) may share a store.
/// </summary>
public sealed class ContainerEngine : IAsyncDisposable
{
    private ContainerEngine(string storeDirectory, ImageService images, ContainerEngineOptions options)
    {
        StoreDirectory = storeDirectory;
        Images = images;
        Volumes = new VolumeService(storeDirectory);
        Containers = new ContainerService(storeDirectory, images, Volumes, options);
    }

    /// <summary>The store's directory.</summary>
    public string StoreDirectory { get; }

    /// <summary>The images.</summary>
    public ImageService Images { get; }

    /// <summary>The containers.</summary>
    public ContainerService Containers { get; }

    /// <summary>The volumes.</summary>
    public VolumeService Volumes { get; }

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
        return Task.FromResult(new ContainerEngine(store, new ImageService(store, registry), options));
    }

    /// <summary>Kills the containers this process runs (their machines cannot outlive it); those in helper processes go on.</summary>
    public async ValueTask DisposeAsync()
    {
        await Containers.DetachAllAsync();
        foreach (var container in Containers.List().Where(c => Containers.GetRunning(c.Id) is not null))
            await Containers.Get(container.Id).DisposeAsync();
    }
}

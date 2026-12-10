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
}

/// <summary>
/// Containers on Nunkernel: OCI images pulled into a store, run as containers each in a Linux machine of its own
/// (see docs/containers.md). Several engines (in this process or others, such as the daemon) may share a store.
/// </summary>
public sealed class ContainerEngine : IAsyncDisposable
{
    private ContainerEngine(string storeDirectory, ImageService images)
    {
        StoreDirectory = storeDirectory;
        Images = images;
    }

    /// <summary>The store's directory.</summary>
    public string StoreDirectory { get; }

    /// <summary>The images.</summary>
    public ImageService Images { get; }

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
        return Task.FromResult(new ContainerEngine(store, new ImageService(store, registry)));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

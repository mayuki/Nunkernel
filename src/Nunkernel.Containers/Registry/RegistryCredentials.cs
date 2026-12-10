using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nunkernel.Containers.Registry;

/// <summary>Credentials for a registry: a user name and password, or a token.</summary>
public sealed record RegistryCredential
{
    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>A refresh token for the registry's token endpoint (what <c>docker login</c> keeps for some registries).</summary>
    public string? IdentityToken { get; init; }

    /// <summary>A bearer token sent to the registry as it is.</summary>
    public string? RegistryToken { get; init; }
}

/// <summary>Finds the credentials for a registry.</summary>
public interface IRegistryCredentialProvider
{
    /// <param name="registry">The registry as references name it: <c>docker.io</c>, <c>ghcr.io</c>, <c>localhost:5000</c>.</param>
    /// <returns>The credentials, or null to pull anonymously.</returns>
    ValueTask<RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken);
}

/// <summary>
/// The credentials <c>docker login</c> keeps: <c>config.json</c> in <c>DOCKER_CONFIG</c> or <c>~/.docker</c>, with its
/// <c>credHelpers</c> (a helper per registry), <c>credsStore</c> (a helper for all of them) and <c>auths</c>
/// (base64 <c>user:password</c> or tokens in the file). A helper is the program <c>docker-credential-NAME</c>, run with
/// <c>get</c> and the server's address on its input.
/// </summary>
public sealed class DockerConfigCredentials : IRegistryCredentialProvider
{
    private const string DockerHubServer = "https://index.docker.io/v1/";
    private readonly string _configPath;

    /// <param name="configPath">The <c>config.json</c> to read; default: the one the docker CLI reads.</param>
    public DockerConfigCredentials(string? configPath = null)
    {
        _configPath = configPath ?? Path.Combine(
            Environment.GetEnvironmentVariable("DOCKER_CONFIG") is { Length: > 0 } dir
                ? dir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker"),
            "config.json");
    }

    public async ValueTask<RegistryCredential?> GetCredentialAsync(string registry, CancellationToken cancellationToken)
    {
        if (!File.Exists(_configPath)) return null;
        DockerConfigFile? config;
        try
        {
            await using var stream = File.OpenRead(_configPath);
            config = await JsonSerializer.DeserializeAsync(stream, CredentialsJson.Default.DockerConfigFile, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
        if (config is null) return null;

        string? helper = config.CredHelpers?.FirstOrDefault(h => SameRegistry(h.Key, registry)).Value ?? config.CredsStore;
        if (helper is { Length: > 0 })
        {
            var fromHelper = await RunHelperAsync(helper, ServerAddress(registry, config), cancellationToken);
            if (fromHelper is not null) return fromHelper;
        }

        foreach (var (key, entry) in config.Auths ?? [])
        {
            if (!SameRegistry(key, registry)) continue;
            if (entry.Auth is { Length: > 0 } auth)
            {
                string decoded;
                try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth)); }
                catch (FormatException) { continue; }
                int colon = decoded.IndexOf(':');
                if (colon > 0)
                    return new RegistryCredential { Username = decoded[..colon], Password = decoded[(colon + 1)..], IdentityToken = Empty(entry.IdentityToken) };
            }
            if (entry.Username is { Length: > 0 } || entry.IdentityToken is { Length: > 0 } || entry.RegistryToken is { Length: > 0 })
                return new RegistryCredential
                {
                    Username = Empty(entry.Username), Password = Empty(entry.Password),
                    IdentityToken = Empty(entry.IdentityToken), RegistryToken = Empty(entry.RegistryToken),
                };
        }
        return null;
    }

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>Whether a key of <c>auths</c> or <c>credHelpers</c> (a host or a URL) names the registry.</summary>
    internal static bool SameRegistry(string key, string registry)
    {
        string host = key;
        int scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) host = host[(scheme + 3)..];
        int slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        return Normalize(host) == Normalize(registry);

        static string Normalize(string name) => name.ToLowerInvariant() switch
        {
            "index.docker.io" or "registry-1.docker.io" or "registry.hub.docker.com" => ImageReference.DockerHub,
            var other => other,
        };
    }

    /// <summary>The address a helper knows the registry by: Docker Hub's v1 URL, else the key it was stored under.</summary>
    private static string ServerAddress(string registry, DockerConfigFile config)
    {
        if (registry == ImageReference.DockerHub) return DockerHubServer;
        return config.Auths?.Keys.FirstOrDefault(k => SameRegistry(k, registry)) ?? registry;
    }

    private static async Task<RegistryCredential?> RunHelperAsync(string helper, string server, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("docker-credential-" + helper, "get")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;    // no such helper: the file's own entries, if any
        }
        using (process)
        {
            try
            {
                await process.StandardInput.WriteAsync(server);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It exited without reading: its exit code says why
            }
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0) return null;    // "credentials not found in native keychain"
            HelperCredential? found;
            try { found = JsonSerializer.Deserialize(await output, CredentialsJson.Default.HelperCredential); }
            catch (JsonException) { return null; }
            _ = await error;
            if (found is null || string.IsNullOrEmpty(found.Secret)) return null;
            return found.Username == "<token>"
                ? new RegistryCredential { IdentityToken = found.Secret }
                : new RegistryCredential { Username = found.Username, Password = found.Secret };
        }
    }
}

internal sealed record DockerConfigFile
{
    [JsonPropertyName("auths")] public Dictionary<string, DockerAuthEntry>? Auths { get; init; }
    [JsonPropertyName("credHelpers")] public Dictionary<string, string>? CredHelpers { get; init; }
    [JsonPropertyName("credsStore")] public string? CredsStore { get; init; }
}

internal sealed record DockerAuthEntry
{
    [JsonPropertyName("auth")] public string? Auth { get; init; }
    [JsonPropertyName("username")] public string? Username { get; init; }
    [JsonPropertyName("password")] public string? Password { get; init; }
    [JsonPropertyName("identitytoken")] public string? IdentityToken { get; init; }
    [JsonPropertyName("registrytoken")] public string? RegistryToken { get; init; }
}

internal sealed record HelperCredential
{
    public string? ServerURL { get; init; }
    public string? Username { get; init; }
    public string? Secret { get; init; }
}

internal sealed record TokenResponse
{
    [JsonPropertyName("token")] public string? Token { get; init; }
    [JsonPropertyName("access_token")] public string? AccessToken { get; init; }
}

internal sealed record RegistryErrors
{
    [JsonPropertyName("errors")] public IReadOnlyList<RegistryError>? Errors { get; init; }
}

internal sealed record RegistryError
{
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(DockerConfigFile))]
[JsonSerializable(typeof(HelperCredential))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(RegistryErrors))]
internal sealed partial class CredentialsJson : JsonSerializerContext;

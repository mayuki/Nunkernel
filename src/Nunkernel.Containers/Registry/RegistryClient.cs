using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Internal;

namespace Nunkernel.Containers.Registry;

/// <summary>A manifest or an index as a registry served it.</summary>
/// <param name="MediaType">The media type from <c>Content-Type</c> (or the document's own <c>mediaType</c>).</param>
/// <param name="Content">The bytes as served; their digest is the manifest's.</param>
/// <param name="Digest">The SHA-256 digest of <paramref name="Content"/>.</param>
public sealed record RegistryManifest(string? MediaType, byte[] Content, string Digest);

/// <summary>A registry refused a request or answered with an error.</summary>
public sealed class RegistryException(string message, HttpStatusCode? statusCode = null, string? code = null, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;

    /// <summary>The distribution API's error code, e.g. <c>MANIFEST_UNKNOWN</c>, <c>DENIED</c>, <c>TOOMANYREQUESTS</c>.</summary>
    public string? Code { get; } = code;
}

/// <summary>
/// A client of the OCI distribution API (v2), for pulling: manifests and blobs, with the registry's authentication
/// (anonymous or credentialed bearer tokens from the realm its <c>WWW-Authenticate</c> names, or basic).
/// </summary>
public sealed class RegistryClient
{
    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("nunkernel-containers/1.0");
        return client;
    });

    private readonly HttpClient _http;
    private readonly IRegistryCredentialProvider? _credentials;
    private readonly IReadOnlySet<string> _insecure;
    private readonly ConcurrentDictionary<string, AuthenticationHeaderValue> _authorizations = new();
    private readonly ConcurrentDictionary<string, string> _schemes = new();

    // Credentials a caller gave for the requests it makes (a Docker API client's X-Registry-Auth), over the provider's
    private static readonly AsyncLocal<RegistryCredential?> GivenCredential = new();

    /// <summary>Uses <paramref name="credential"/> instead of the provider's for the requests made in the current async flow.</summary>
    internal static void UseCredential(RegistryCredential? credential) => GivenCredential.Value = credential;

    /// <param name="http">The client to send requests with; default: one shared, with no time-out (layers are big).</param>
    /// <param name="credentials">Where credentials come from; null pulls anonymously.</param>
    /// <param name="insecureRegistries">Registries that may be reached over plain HTTP when HTTPS fails (as loopback ones may).</param>
    public RegistryClient(HttpClient? http = null, IRegistryCredentialProvider? credentials = null, IEnumerable<string>? insecureRegistries = null)
    {
        _http = http ?? SharedHttp.Value;
        _credentials = credentials;
        _insecure = new HashSet<string>(insecureRegistries ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Gets a manifest or an index by tag or digest.</summary>
    public async Task<RegistryManifest> GetManifestAsync(ImageReference image, string tagOrDigest, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(image, "manifests/" + tagOrDigest, MediaTypes.ManifestAccept, cancellationToken);
        await ThrowIfFailedAsync(response, image, tagOrDigest, cancellationToken);
        byte[] content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null or "application/json" or "text/plain" or "application/octet-stream")
            mediaType = SniffMediaType(content) ?? mediaType;
        return new RegistryManifest(mediaType, content, Digests.Sha256(content));
    }

    /// <summary>Starts getting a blob; the caller reads (and checks) its content.</summary>
    public async Task<HttpResponseMessage> GetBlobAsync(ImageReference image, string digest, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(image, "blobs/" + digest, null, cancellationToken);
        try
        {
            await ThrowIfFailedAsync(response, image, digest, cancellationToken);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    // The media type of a document served without one: its own mediaType, else its shape
    private static string? SniffMediaType(byte[] content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.TryGetProperty("mediaType", out var mediaType) && mediaType.ValueKind == JsonValueKind.String) return mediaType.GetString();
            if (root.TryGetProperty("manifests", out _)) return MediaTypes.OciIndex;
            if (root.TryGetProperty("config", out _)) return MediaTypes.OciManifest;
            if (root.TryGetProperty("schemaVersion", out var version) && version.ValueKind == JsonValueKind.Number && version.GetInt32() == 1)
                return MediaTypes.DockerManifestV1;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(ImageReference image, string path, string[]? accept, CancellationToken cancellationToken)
    {
        string scope = $"repository:{image.Repository}:pull";
        // Authorizations got with given credentials are kept apart from the provider's
        string key = image.Registry + " " + scope + (GivenCredential.Value is { } given ? " " + given.GetHashCode() : "");
        for (int attempt = 0; ; attempt++)
        {
            var response = await SendOnceAsync(image, path, accept, _authorizations.GetValueOrDefault(key), cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return response;

            // Unauthorized: authorize as the challenge says (again, when a token expired) and retry once
            var challenges = response.Headers.WwwAuthenticate.ToArray();
            var authorization = await AuthorizeAsync(image, challenges, scope, cancellationToken);
            if (authorization is null) return response;
            response.Dispose();
            _authorizations[key] = authorization;
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(ImageReference image, string path, string[]? accept, AuthenticationHeaderValue? authorization, CancellationToken cancellationToken)
    {
        string scheme = _schemes.GetValueOrDefault(image.Registry, "https");
        try
        {
            return await _http.SendAsync(CreateRequest(scheme), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException) when (scheme == "https" && MayUseHttp(image.Registry))
        {
            _schemes[image.Registry] = "http";
            return await _http.SendAsync(CreateRequest("http"), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        HttpRequestMessage CreateRequest(string scheme)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://{image.RegistryHost}/v2/{image.Repository}/{path}");
            foreach (string type in accept ?? []) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(type));
            request.Headers.Authorization = authorization;
            return request;
        }
    }

    private bool MayUseHttp(string registry)
    {
        if (_insecure.Contains(registry)) return true;
        string host = registry.StartsWith('[') ? registry[..(registry.IndexOf(']') + 1)] : registry.Split(':')[0];
        return host == "localhost" || host == "[::1]" || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
    }

    private async Task<AuthenticationHeaderValue?> AuthorizeAsync(ImageReference image, AuthenticationHeaderValue[] challenges, string scope, CancellationToken cancellationToken)
    {
        var credential = GivenCredential.Value
            ?? (_credentials is null ? null : await _credentials.GetCredentialAsync(image.Registry, cancellationToken));
        if (credential?.RegistryToken is { } registryToken) return new AuthenticationHeaderValue("Bearer", registryToken);

        if (challenges.FirstOrDefault(c => c.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) is { } bearer)
        {
            var parameters = ParseChallenge(bearer.Parameter);
            if (!parameters.TryGetValue("realm", out string? realm) || !Uri.TryCreate(realm, UriKind.Absolute, out var realmUri))
                throw new RegistryException($"{image.Registry} asked for a bearer token without saying where to get one");
            string token = await GetTokenAsync(image, realmUri, parameters.GetValueOrDefault("service"), scope, credential, cancellationToken);
            return new AuthenticationHeaderValue("Bearer", token);
        }
        if (challenges.Any(c => c.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) && credential is { Username: { } user, Password: { } password })
            return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return null;
    }

    private async Task<string> GetTokenAsync(ImageReference image, Uri realm, string? service, string scope, RegistryCredential? credential, CancellationToken cancellationToken)
    {
        HttpRequestMessage request;
        if (credential?.IdentityToken is { } refreshToken)
        {
            // OAuth2: a refresh token is exchanged at the realm (what the docker CLI does with identity tokens)
            var form = new List<KeyValuePair<string, string>>
            {
                new("grant_type", "refresh_token"), new("refresh_token", refreshToken), new("client_id", "nunkernel"), new("scope", scope),
            };
            if (service is not null) form.Add(new("service", service));
            request = new HttpRequestMessage(HttpMethod.Post, realm) { Content = new FormUrlEncodedContent(form) };
        }
        else
        {
            var query = new StringBuilder(realm.Query.Length > 1 ? realm.Query[1..] + "&" : "");
            if (service is not null) query.Append("service=").Append(Uri.EscapeDataString(service)).Append('&');
            query.Append("scope=").Append(Uri.EscapeDataString(scope));
            request = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(realm) { Query = query.ToString() }.Uri);
            if (credential is { Username: { } user, Password: { } password })
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        }

        using (request)
        using (var response = await _http.SendAsync(request, cancellationToken))
        {
            if (!response.IsSuccessStatusCode)
            {
                string? detail = await ReadErrorAsync(response, cancellationToken);
                throw response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? new RegistryException($"{image.Registry} refused the credentials for {image.FamiliarName}{(detail is null ? "" : ": " + detail)}", response.StatusCode, "UNAUTHORIZED")
                    : new RegistryException($"getting a token for {image.FamiliarName} from {realm.Host} failed: {(int)response.StatusCode} {response.ReasonPhrase}{(detail is null ? "" : ": " + detail)}", response.StatusCode);
            }
            var token = await response.Content.ReadFromJsonAsync(CredentialsJson.Default.TokenResponse, cancellationToken);
            return token?.Token ?? token?.AccessToken ?? throw new RegistryException($"{realm.Host} answered without a token");
        }
    }

    /// <summary>The parameters of a challenge: <c>realm="...",service="...",scope="..."</c> (commas may be quoted).</summary>
    internal static Dictionary<string, string> ParseChallenge(string? parameter)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (parameter is null) return result;
        int i = 0;
        while (i < parameter.Length)
        {
            while (i < parameter.Length && (parameter[i] == ',' || parameter[i] == ' ')) i++;
            int eq = parameter.IndexOf('=', i);
            if (eq < 0) break;
            string name = parameter[i..eq].Trim();
            i = eq + 1;
            var value = new StringBuilder();
            if (i < parameter.Length && parameter[i] == '"')
            {
                for (i++; i < parameter.Length && parameter[i] != '"'; i++)
                {
                    if (parameter[i] == '\\' && i + 1 < parameter.Length) i++;
                    value.Append(parameter[i]);
                }
                i++;
            }
            else
            {
                for (; i < parameter.Length && parameter[i] != ','; i++) value.Append(parameter[i]);
            }
            result[name] = value.ToString().Trim();
        }
        return result;
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, ImageReference image, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        string? body = await ReadErrorAsync(response, cancellationToken);
        string? code = null;
        if (body is not null && body.StartsWith('{'))
        {
            try
            {
                var errors = JsonSerializer.Deserialize(body, CredentialsJson.Default.RegistryErrors);
                if (errors?.Errors is [var first, ..])
                {
                    code = first.Code;
                    body = string.Join("; ", errors.Errors.Select(e => $"{e.Code?.ToLowerInvariant().Replace('_', ' ')}: {e.Message}"));
                }
            }
            catch (JsonException)
            {
            }
        }
        string reference = what.StartsWith("sha256:", StringComparison.Ordinal) ? $"{image.FamiliarName}@{what}" : $"{image.FamiliarName}:{what}";
        string message = response.StatusCode switch
        {
            // Docker Hub answers 401 for repositories that do not exist, as for private ones
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                $"pull access denied for {image.FamiliarName}, repository does not exist or may require 'docker login'",
            HttpStatusCode.NotFound => $"manifest for {reference} not found",
            HttpStatusCode.TooManyRequests => $"{image.Registry} limits how many pulls are made: try again later or log in",
            _ => $"{image.Registry} answered {(int)response.StatusCode} {response.ReasonPhrase} for {reference}",
        };
        throw new RegistryException(body is { Length: > 0 } ? $"{message}: {body}" : message, response.StatusCode, code);
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            string body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            return body.Length == 0 ? null : body.Length > 500 ? body[..500] : body;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }
}

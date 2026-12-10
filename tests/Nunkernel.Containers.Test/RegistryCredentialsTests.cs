using System.Text;
using Nunkernel.Containers.Images;
using Nunkernel.Containers.Registry;

namespace Nunkernel.Containers.Test;

public sealed class RegistryCredentialsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nunkernel-docker-config-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string WriteConfig(string json)
    {
        string path = Path.Combine(_directory, "config.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string Auth(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task ReadsAuthsUnderTheKeysDockerWrites()
    {
        var credentials = new DockerConfigCredentials(WriteConfig($$"""
            {
              "auths": {
                "https://index.docker.io/v1/": { "auth": "{{Auth("hub-user:hub:pass")}}" },
                "ghcr.io": { "auth": "{{Auth("gh-user:token")}}" },
                "http://localhost:5000/v2/": { "username": "local", "password": "pw" },
                "quay.io": { "identitytoken": "refresh" }
              }
            }
            """));

        var hub = await credentials.GetCredentialAsync("docker.io", TestContext.Current.CancellationToken);
        Assert.Equal(("hub-user", "hub:pass"), (hub?.Username, hub?.Password));
        var ghcr = await credentials.GetCredentialAsync("ghcr.io", TestContext.Current.CancellationToken);
        Assert.Equal(("gh-user", "token"), (ghcr?.Username, ghcr?.Password));
        var local = await credentials.GetCredentialAsync("localhost:5000", TestContext.Current.CancellationToken);
        Assert.Equal(("local", "pw"), (local?.Username, local?.Password));
        Assert.Equal("refresh", (await credentials.GetCredentialAsync("quay.io", TestContext.Current.CancellationToken))?.IdentityToken);
        Assert.Null(await credentials.GetCredentialAsync("mcr.microsoft.com", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AsksTheCredentialHelper()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the fake helper is a shell script");
        string bin = Path.Combine(_directory, "bin");
        Directory.CreateDirectory(bin);
        string helper = Path.Combine(bin, "docker-credential-fake");
        File.WriteAllText(helper, """
            #!/bin/sh
            read server
            case "$server" in
              https://index.docker.io/v1/) echo '{"ServerURL":"https://index.docker.io/v1/","Username":"<token>","Secret":"identity"}' ;;
              ghcr.io) echo '{"ServerURL":"ghcr.io","Username":"helper-user","Secret":"helper-secret"}' ;;
              *) echo "credentials not found in native keychain"; exit 1 ;;
            esac
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var credentials = new DockerConfigCredentials(WriteConfig("""
            { "credHelpers": { "ghcr.io": "fake" }, "credsStore": "fake", "auths": { "quay.io": { "auth": "cXVheTpwdw==" } } }
            """));
        string? path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
        try
        {
            var ghcr = await credentials.GetCredentialAsync("ghcr.io", TestContext.Current.CancellationToken);
            Assert.Equal(("helper-user", "helper-secret"), (ghcr?.Username, ghcr?.Password));
            var hub = await credentials.GetCredentialAsync("docker.io", TestContext.Current.CancellationToken);
            Assert.Equal("identity", hub?.IdentityToken);
            // Not in the helper: the file's own entry
            var quay = await credentials.GetCredentialAsync("quay.io", TestContext.Current.CancellationToken);
            Assert.Equal(("quay", "pw"), (quay?.Username, quay?.Password));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }
    }

    [Fact]
    public async Task WorksWithoutAConfig()
    {
        var credentials = new DockerConfigCredentials(Path.Combine(_directory, "none.json"));
        Assert.Null(await credentials.GetCredentialAsync("docker.io", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("docker.io", "index.docker.io")]
    [InlineData("docker.io", "https://index.docker.io/v1/")]
    [InlineData("docker.io", "registry-1.docker.io")]
    [InlineData("ghcr.io", "https://ghcr.io")]
    [InlineData("localhost:5000", "localhost:5000")]
    public void MatchesRegistryKeys(string registry, string key) => Assert.True(DockerConfigCredentials.SameRegistry(key, registry));

    [Fact]
    public void ParsesChallenges()
    {
        var parameters = RegistryClient.ParseChallenge("""realm="https://auth.docker.io/token",service="registry.docker.io",scope="repository:library/redis:pull,push",error=insufficient_scope""");
        Assert.Equal("https://auth.docker.io/token", parameters["realm"]);
        Assert.Equal("registry.docker.io", parameters["service"]);
        Assert.Equal("repository:library/redis:pull,push", parameters["scope"]);
        Assert.Equal("insufficient_scope", parameters["error"]);
    }

    [Theory]
    [InlineData("linux/arm64", true)]
    [InlineData("linux/arm64/v8", true)]
    [InlineData("arm64", true)]
    [InlineData("linux/amd64", false)]
    [InlineData("linux/arm/v7", false)]
    [InlineData("windows/arm64", false)]
    public void KnowsWhichPlatformRuns(string platform, bool supported) => Assert.Equal(supported, ImagePlatform.IsSupported(platform));
}

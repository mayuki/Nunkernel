namespace Nunkernel.Containers.Test;

public class ImageReferenceTests
{
    private const string Sha = "sha256:52d1ea8a654b0f7cbbbb85e7f33b2ad5a1f1b05ad21a44f9bd2a89c8f35d0e2a";

    [Theory]
    [InlineData("redis", "docker.io", "library/redis", "latest", null, "docker.io/library/redis:latest", "redis:latest")]
    [InlineData("redis:7-alpine", "docker.io", "library/redis", "7-alpine", null, "docker.io/library/redis:7-alpine", "redis:7-alpine")]
    [InlineData("bitnami/redis", "docker.io", "bitnami/redis", "latest", null, "docker.io/bitnami/redis:latest", "bitnami/redis:latest")]
    [InlineData("docker.io/redis", "docker.io", "library/redis", "latest", null, "docker.io/library/redis:latest", "redis:latest")]
    [InlineData("index.docker.io/library/redis:7", "docker.io", "library/redis", "7", null, "docker.io/library/redis:7", "redis:7")]
    [InlineData("ghcr.io/microsoft/garnet:1.0", "ghcr.io", "microsoft/garnet", "1.0", null, "ghcr.io/microsoft/garnet:1.0", "ghcr.io/microsoft/garnet:1.0")]
    [InlineData("mcr.microsoft.com/dotnet/aspire-dashboard", "mcr.microsoft.com", "dotnet/aspire-dashboard", "latest", null, "mcr.microsoft.com/dotnet/aspire-dashboard:latest", "mcr.microsoft.com/dotnet/aspire-dashboard:latest")]
    [InlineData("localhost/app", "localhost", "app", "latest", null, "localhost/app:latest", "localhost/app:latest")]
    [InlineData("localhost:5000/team/app:v2", "localhost:5000", "team/app", "v2", null, "localhost:5000/team/app:v2", "localhost:5000/team/app:v2")]
    [InlineData("Registry/app", "Registry", "app", "latest", null, "Registry/app:latest", "Registry/app:latest")]
    [InlineData("[::1]:5000/app", "[::1]:5000", "app", "latest", null, "[::1]:5000/app:latest", "[::1]:5000/app:latest")]
    [InlineData("library/redis/sub", "docker.io", "library/redis/sub", "latest", null, "docker.io/library/redis/sub:latest", "library/redis/sub:latest")]
    [InlineData("my_app.v2--x", "docker.io", "library/my_app.v2--x", "latest", null, "docker.io/library/my_app.v2--x:latest", "my_app.v2--x:latest")]
    public void Normalizes(string input, string registry, string repository, string? tag, string? digest, string full, string familiar)
    {
        var r = ImageReference.Parse(input);
        Assert.Equal(registry, r.Registry);
        Assert.Equal(repository, r.Repository);
        Assert.Equal(tag, r.Tag);
        Assert.Equal(digest, r.Digest);
        Assert.Equal(full, r.ToString());
        Assert.Equal(familiar, r.FamiliarString);
        Assert.Equal(r, ImageReference.Parse(full));
    }

    [Fact]
    public void KeepsADigestWithOrWithoutATag()
    {
        var byDigest = ImageReference.Parse($"postgres@{Sha}");
        Assert.Null(byDigest.Tag);
        Assert.Equal(Sha, byDigest.Digest);
        Assert.Equal($"docker.io/library/postgres@{Sha}", byDigest.ToString());

        var both = ImageReference.Parse($"postgres:17@{Sha}");
        Assert.Equal("17", both.Tag);
        Assert.Equal(Sha, both.Digest);
        Assert.Equal($"postgres:17@{Sha}", both.FamiliarString);
    }

    [Fact]
    public void SendsDockerHubRequestsToItsApiHost()
    {
        Assert.Equal("registry-1.docker.io", ImageReference.Parse("redis").RegistryHost);
        Assert.Equal("ghcr.io", ImageReference.Parse("ghcr.io/a/b").RegistryHost);
        Assert.Equal("localhost:5000", ImageReference.Parse("localhost:5000/a").RegistryHost);
    }

    [Fact]
    public void ChangesTagAndDigest()
    {
        var r = ImageReference.Parse("redis:7");
        Assert.Equal("docker.io/library/redis:8", r.WithTag("8").ToString());
        Assert.Equal($"docker.io/library/redis:7@{Sha}", r.WithDigest(Sha).ToString());
        Assert.Throws<FormatException>(() => r.WithTag("-bad"));
        Assert.Throws<FormatException>(() => r.WithDigest("sha256:xyz"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Redis")]                       // upper case in a Docker Hub repository
    [InlineData("ghcr.io/Org/app")]             // upper case in a repository
    [InlineData("redis:")]                      // empty tag
    [InlineData(":7")]                          // no name
    [InlineData("redis:-7")]                    // a tag cannot start with '-'
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("-redis")]
    [InlineData("redis@sha256:abc")]            // digest too short
    [InlineData("redis@md5")]
    [InlineData("bad_host.io:port/app")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")] // an image ID
    public void RefusesInvalidReferences(string input)
    {
        Assert.False(ImageReference.TryParse(input, out _, out string? error));
        Assert.False(string.IsNullOrEmpty(error));
        Assert.Throws<FormatException>(() => ImageReference.Parse(input));
    }

    [Fact]
    public void RefusesTooLongNames()
    {
        Assert.False(ImageReference.TryParse("a/" + new string('b', 300), out _));
    }
}

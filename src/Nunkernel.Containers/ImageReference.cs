using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Nunkernel.Containers;

/// <summary>
/// A reference to an image in a registry (<c>[registry/]repository[:tag][@digest]</c>), normalized as Docker
/// normalizes it: without a registry it is on Docker Hub (<c>docker.io</c>), a single name there is in
/// <c>library/</c>, and without a tag or a digest the tag is <c>latest</c>.
/// </summary>
/// <remarks>
/// The grammar is that of the distribution project's reference package (what <c>docker pull</c> accepts): the first
/// path component is the registry when it contains a dot or a colon, is <c>localhost</c>, or has an upper-case
/// letter; repository components are lower case. A bare 64-digit hexadecimal name is refused, since Docker reads it
/// as an image ID.
/// </remarks>
public sealed partial record ImageReference
{
    /// <summary>Docker Hub's registry name in references.</summary>
    public const string DockerHub = "docker.io";
    /// <summary>The tag of a reference without a tag or a digest.</summary>
    public const string DefaultTag = "latest";
    private const int MaxNameLength = 255;

    private ImageReference(string registry, string repository, string? tag, string? digest)
    {
        Registry = registry;
        Repository = repository;
        Tag = tag;
        Digest = digest;
    }

    /// <summary>The registry, e.g. <c>docker.io</c>, <c>ghcr.io</c> or <c>localhost:5000</c>.</summary>
    public string Registry { get; }

    /// <summary>The repository in the registry, e.g. <c>library/redis</c>.</summary>
    public string Repository { get; }

    /// <summary>The tag; null when the reference has a digest and no tag.</summary>
    public string? Tag { get; }

    /// <summary>The digest (<c>sha256:...</c>), or null.</summary>
    public string? Digest { get; }

    /// <summary>The host to send registry requests to: Docker Hub's API is at <c>registry-1.docker.io</c>.</summary>
    public string RegistryHost => Registry == DockerHub ? "registry-1.docker.io" : Registry;

    /// <summary>The fully qualified name, e.g. <c>docker.io/library/redis</c>.</summary>
    public string Name => $"{Registry}/{Repository}";

    /// <summary>The name as Docker shows it, e.g. <c>redis</c>, <c>bitnami/redis</c> or <c>ghcr.io/org/app</c>.</summary>
    public string FamiliarName => Registry != DockerHub
        ? Name
        : Repository.StartsWith("library/", StringComparison.Ordinal) && Repository.IndexOf('/', 8) < 0 ? Repository[8..] : Repository;

    /// <summary>The reference as Docker shows it, e.g. <c>redis:7</c>.</summary>
    public string FamiliarString => FamiliarName + Suffix;

    /// <summary>The fully qualified reference, e.g. <c>docker.io/library/redis:7</c>.</summary>
    public override string ToString() => Name + Suffix;

    private string Suffix => (Tag is null ? "" : ":" + Tag) + (Digest is null ? "" : "@" + Digest);

    /// <summary>The same repository with another tag (and no digest).</summary>
    public ImageReference WithTag(string tag)
    {
        if (!TagPattern.IsMatch(tag)) throw new FormatException($"invalid tag: {tag}");
        return new ImageReference(Registry, Repository, tag, null);
    }

    /// <summary>The same repository at a digest (the tag kept, as Docker keeps it in <c>name:tag@digest</c>).</summary>
    public ImageReference WithDigest(string digest)
    {
        if (!DigestPattern.IsMatch(digest)) throw new FormatException($"invalid digest: {digest}");
        return new ImageReference(Registry, Repository, Tag, digest);
    }

    /// <exception cref="FormatException">The reference is not valid; the message says why.</exception>
    public static ImageReference Parse(string reference)
        => TryParse(reference, out var result, out string? error) ? result : throw new FormatException(error);

    public static bool TryParse([NotNullWhen(true)] string? reference, [NotNullWhen(true)] out ImageReference? result)
        => TryParse(reference, out result, out _);

    /// <summary>Parses and normalizes a reference; <paramref name="error"/> says why one is not valid.</summary>
    public static bool TryParse([NotNullWhen(true)] string? reference, [NotNullWhen(true)] out ImageReference? result, [NotNullWhen(false)] out string? error)
    {
        result = null;
        if (string.IsNullOrEmpty(reference)) return Fail("the reference is empty", out error);

        string name = reference;
        string? digest = null, tag = null;
        int at = name.IndexOf('@');
        if (at >= 0)
        {
            digest = name[(at + 1)..];
            name = name[..at];
            if (!DigestPattern.IsMatch(digest)) return Fail($"invalid digest in {reference}", out error);
        }
        // The tag follows the last colon after the last slash (a colon before it is the registry's port)
        int colon = name.LastIndexOf(':');
        if (colon > name.LastIndexOf('/'))
        {
            tag = name[(colon + 1)..];
            name = name[..colon];
            if (!TagPattern.IsMatch(tag)) return Fail($"invalid tag in {reference}", out error);
        }
        if (name.Length == 0) return Fail($"no repository name in {reference}", out error);
        if (name.Length > MaxNameLength) return Fail($"the repository name is longer than {MaxNameLength} characters", out error);

        string registry, repository;
        int slash = name.IndexOf('/');
        string first = slash < 0 ? name : name[..slash];
        if (slash >= 0 && (first.Contains('.') || first.Contains(':') || first == "localhost" || first.Any(char.IsAsciiLetterUpper)))
        {
            registry = first;
            repository = name[(slash + 1)..];
            if (!RegistryPattern.IsMatch(registry)) return Fail($"invalid registry {registry} in {reference}", out error);
            if (registry == "index.docker.io") registry = DockerHub;
        }
        else
        {
            registry = DockerHub;
            repository = name;
        }
        if (repository.Any(char.IsAsciiLetterUpper)) return Fail($"repository names must be lower case: {reference}", out error);
        if (!RepositoryPattern.IsMatch(repository)) return Fail($"invalid repository name in {reference}", out error);
        if (registry == DockerHub && !repository.Contains('/'))
        {
            if (HexId.IsMatch(repository)) return Fail($"invalid repository name ({repository}): a 64-digit hexadecimal string is an image ID", out error);
            repository = "library/" + repository;
        }
        if (tag is null && digest is null) tag = DefaultTag;

        result = new ImageReference(registry, repository, tag, digest);
        error = null;
        return true;
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    // distribution/reference: a registry is DNS labels with an optional port, or a bracketed IPv6 address
    [GeneratedRegex(@"^(?:(?:[a-zA-Z0-9]|[a-zA-Z0-9][a-zA-Z0-9-]*[a-zA-Z0-9])(?:\.(?:[a-zA-Z0-9]|[a-zA-Z0-9][a-zA-Z0-9-]*[a-zA-Z0-9]))*|\[[a-fA-F0-9:]+\])(?::[0-9]+)?$")]
    private static partial Regex RegistryPattern { get; }

    [GeneratedRegex(@"^[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*$")]
    private static partial Regex RepositoryPattern { get; }

    [GeneratedRegex(@"^[\w][\w.-]{0,127}$")]
    private static partial Regex TagPattern { get; }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*(?:[-_+.][A-Za-z][A-Za-z0-9]*)*:[0-9A-Fa-f]{32,}$")]
    private static partial Regex DigestPattern { get; }

    [GeneratedRegex(@"^[a-f0-9]{64}$")]
    private static partial Regex HexId { get; }
}

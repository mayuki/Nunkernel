namespace Nunkernel.Containers.Images;

/// <summary>
/// The platform containers run on: <c>linux/arm64</c>, since the guest's user space is aarch64 code (run by kwemu or
/// the guest CPU engine) and neither runs x86 code.
/// </summary>
public static class ImagePlatform
{
    public const string Os = "linux";
    public const string Architecture = "arm64";

    /// <summary>The platform as Docker names it.</summary>
    public const string Name = "linux/arm64";

    /// <summary>Whether an image for this OS, architecture and variant runs (arm64 with variant v8 or none).</summary>
    public static bool Matches(string? os, string? architecture, string? variant)
        => os == Os && architecture is Architecture or "aarch64" && variant is null or "" or "v8";

    internal static bool Matches(Platform? platform)
        => platform is not null && Matches(platform.Os, platform.Architecture, platform.Variant);

    /// <summary>Whether a <c>--platform</c> value names the platform that runs (linux/arm64, arm64, linux/arm64/v8).</summary>
    public static bool IsSupported(string platform)
    {
        string[] parts = platform.ToLowerInvariant().Split('/');
        return parts switch
        {
            [var arch] => Matches(Os, arch, null),
            [var os, var arch] => Matches(os, arch, null),
            [var os, var arch, var variant] => Matches(os, arch, variant),
            _ => false,
        };
    }

    /// <summary>The manifest of an index that runs here, or null. Attestations and other artifacts are passed over.</summary>
    internal static Descriptor? Select(ImageIndex index)
        => index.Manifests.FirstOrDefault(m => Matches(m.Platform) && (m.MediaType is null || MediaTypes.IsManifest(m.MediaType)) && !IsAttestation(m));

    /// <summary>The platforms an index offers (for the message when none runs here).</summary>
    internal static IReadOnlyList<string> Available(ImageIndex index)
        => [.. index.Manifests.Where(m => m.Platform is { Os.Length: > 0 } p && p.Os != "unknown" && !IsAttestation(m))
            .Select(m => m.Platform!.ToString()).Distinct()];

    private static bool IsAttestation(Descriptor descriptor)
        => descriptor.Annotations?.ContainsKey("vnd.docker.reference.type") == true;
}

/// <summary>An image has no variant for <c>linux/arm64</c>.</summary>
public sealed class ImagePlatformException(string reference, IReadOnlyList<string> available)
    : Exception($"{reference} has no {ImagePlatform.Name} variant (it has {(available.Count == 0 ? "none that is named" : string.Join(", ", available))}): " +
        "containers run aarch64 code only, so images for other platforms cannot run")
{
    /// <summary>The image's reference.</summary>
    public string Reference { get; } = reference;

    /// <summary>The platforms the image has, e.g. <c>linux/amd64</c>.</summary>
    public IReadOnlyList<string> Available { get; } = available;
}

using System.Security.Cryptography;

namespace Nunkernel.Containers.Internal;

/// <summary>Content digests (<c>sha256:</c> and 64 lower-case hexadecimal digits, the only algorithm pulled).</summary>
internal static class Digests
{
    public const string Sha256Prefix = "sha256:";

    public static string Sha256(ReadOnlySpan<byte> data) => Sha256Prefix + Convert.ToHexStringLower(SHA256.HashData(data));

    public static string FromHash(byte[] hash) => Sha256Prefix + Convert.ToHexStringLower(hash);

    public static bool IsSha256(string? digest)
        => digest is { Length: 71 } && digest.StartsWith(Sha256Prefix, StringComparison.Ordinal) && !digest.AsSpan(7).ContainsAnyExcept("0123456789abcdef");

    /// <summary>The digest's hexadecimal part.</summary>
    /// <exception cref="NotSupportedException">Not a SHA-256 digest.</exception>
    public static string Hex(string digest)
        => IsSha256(digest) ? digest[7..] : throw new NotSupportedException($"unsupported digest {digest}: only sha256 digests are pulled");

    /// <summary>The first 12 hexadecimal digits, as Docker shows IDs and layers.</summary>
    public static string Short(string digest)
    {
        string hex = digest.StartsWith(Sha256Prefix, StringComparison.Ordinal) ? digest[7..] : digest;
        return hex[..Math.Min(12, hex.Length)];
    }
}

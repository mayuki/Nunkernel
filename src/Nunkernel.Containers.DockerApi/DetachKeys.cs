namespace Nunkernel.Containers.DockerApi;

/// <summary>
/// Docker's detach keys: a sequence in what a client types into a terminal (a container or exec with a TTY) that ends
/// its attachment and leaves the process running. <c>ctrl-p,ctrl-q</c> by default.
/// </summary>
public static class DetachKeys
{
    public const string Default = "ctrl-p,ctrl-q";

    private static readonly string[] Controls =
    [
        "ctrl-@", "ctrl-a", "ctrl-b", "ctrl-c", "ctrl-d", "ctrl-e", "ctrl-f", "ctrl-g", "ctrl-h", "ctrl-i", "ctrl-j", "ctrl-k",
        "ctrl-l", "ctrl-m", "ctrl-n", "ctrl-o", "ctrl-p", "ctrl-q", "ctrl-r", "ctrl-s", "ctrl-t", "ctrl-u", "ctrl-v", "ctrl-w",
        "ctrl-x", "ctrl-y", "ctrl-z", "ctrl-[", "ctrl-\\", "ctrl-]", "ctrl-^", "ctrl-_",
    ];

    /// <summary>The bytes of a detach-keys setting: comma-separated keys, each a character, <c>ctrl-X</c> or <c>DEL</c>; null or empty: the default.</summary>
    /// <exception cref="FormatException">A key is none of those.</exception>
    public static byte[] Parse(string? keys)
    {
        if (string.IsNullOrEmpty(keys)) keys = Default;
        var bytes = new List<byte>();
        foreach (string key in keys.Split(','))
        {
            if (key.Length == 1 && key[0] < 0x80) bytes.Add((byte)key[0]);
            else if (Array.IndexOf(Controls, key) is >= 0 and var code) bytes.Add((byte)code);
            else if (key == "DEL") bytes.Add(0x7F);
            else throw new FormatException($"Invalid detach keys ({keys}) provided: Unknown character: '{key}'");
        }
        return [.. bytes];
    }

    /// <summary>
    /// Copies a client's input to a process until the input ends or has the detach sequence (which is not passed on;
    /// bytes that began to match it and then did not are).
    /// </summary>
    /// <returns>Whether the sequence ended it.</returns>
    public static async Task<bool> CopyAsync(Stream source, Stream destination, byte[] sequence, CancellationToken cancellationToken = default)
    {
        byte[] buffer = new byte[4096];
        var output = new List<byte>(buffer.Length);
        int matched = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            output.Clear();
            for (int i = 0; i < read; i++)
            {
                byte b = buffer[i];
                if (sequence.Length > 0 && b == sequence[matched])
                {
                    if (++matched < sequence.Length) continue;
                    if (output.Count > 0) await destination.WriteAsync(output.ToArray(), cancellationToken);
                    return true;
                }
                if (matched > 0)
                {
                    output.AddRange(sequence.AsSpan(0, matched));
                    matched = 0;
                    if (b == sequence[0])
                    {
                        matched = 1;
                        continue;
                    }
                }
                output.Add(b);
            }
            if (output.Count > 0) await destination.WriteAsync(output.ToArray(), cancellationToken);
        }
        return false;
    }
}

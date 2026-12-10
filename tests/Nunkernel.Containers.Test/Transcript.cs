using System.Text;

namespace Nunkernel.Containers.Test;

/// <summary>What a container's process printed, as it comes, for tests that answer what they see (terminals).</summary>
internal sealed class Transcript
{
    private readonly StringBuilder _text = new();
    private readonly List<ContainerStream> _streams = [];

    public ContainerOutputHandler Handler => Append;

    public string Text
    {
        get { lock (_text) return _text.ToString(); }
    }

    /// <summary>The streams the output came on, a chunk at a time.</summary>
    public IReadOnlyList<ContainerStream> Streams
    {
        get { lock (_text) return [.. _streams]; }
    }

    /// <summary>The text's lines, a terminal's line ends (CR LF) taken as one.</summary>
    public string[] Lines => Text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public void Append(ContainerStream stream, ReadOnlySpan<byte> data)
    {
        lock (_text)
        {
            _text.Append(Encoding.UTF8.GetString(data));
            _streams.Add(stream);
        }
    }

    /// <summary>Copies a stream into the transcript until it ends.</summary>
    public Task PumpAsync(Stream source, ContainerStream stream = ContainerStream.StandardOutput) => Task.Run(async () =>
    {
        byte[] buffer = new byte[4096];
        int n;
        while ((n = await source.ReadAsync(buffer)) > 0) Append(stream, buffer.AsSpan(0, n));
    });

    public async Task WaitForAsync(string text, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (!Text.Contains(text, StringComparison.Ordinal))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"waited for \"{text}\"; the output so far: \"{Text}\"");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}

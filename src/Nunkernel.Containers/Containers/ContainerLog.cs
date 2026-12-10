using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Nunkernel.Containers;

/// <summary>
/// A container's log: its main process's output as JSON lines in Docker's json-file format
/// (<c>{"log":"text\n","stream":"stdout","time":"..."}</c>), a line per line of output.
/// </summary>
internal sealed class ContainerLog : IDisposable
{
    private const int MaxLine = 16 * 1024;
    private readonly FileStream _file;
    private readonly Lock _lock = new();
    private readonly MemoryStream _stdout = new(), _stderr = new();

    public ContainerLog(string path)
    {
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    public void Write(ContainerStream stream, ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            var buffer = stream == ContainerStream.StandardError ? _stderr : _stdout;
            while (data.Length > 0)
            {
                int newline = data.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    buffer.Write(data);
                    if (buffer.Length >= MaxLine) Flush(stream, buffer);
                    break;
                }
                buffer.Write(data[..(newline + 1)]);
                Flush(stream, buffer);
                data = data[(newline + 1)..];
            }
        }
    }

    /// <summary>Writes what is left of unfinished lines.</summary>
    public void Complete()
    {
        lock (_lock)
        {
            if (_stdout.Length > 0) Flush(ContainerStream.StandardOutput, _stdout);
            if (_stderr.Length > 0) Flush(ContainerStream.StandardError, _stderr);
            _file.Flush();
        }
    }

    private void Flush(ContainerStream stream, MemoryStream buffer)
    {
        string text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        buffer.SetLength(0);
        var line = new MemoryStream();
        using (var writer = new Utf8JsonWriter(line))
        {
            writer.WriteStartObject();
            writer.WriteString("log", text);
            writer.WriteString("stream", stream == ContainerStream.StandardError ? "stderr" : "stdout");
            writer.WriteString("time", DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"));
            writer.WriteEndObject();
        }
        line.WriteByte((byte)'\n');
        _file.Write(line.GetBuffer(), 0, (int)line.Length);
        _file.Flush();
    }

    public void Dispose()
    {
        Complete();
        _file.Dispose();
    }

    /// <summary>Reads a log; with <paramref name="follow"/>, keeps reading what is written until <paramref name="running"/> says the container stopped.</summary>
    public static async IAsyncEnumerable<ContainerLogEntry> ReadAsync(string path, bool follow, Func<bool> running, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!File.Exists(path) && !follow) yield break;
        while (!File.Exists(path))
        {
            if (!running()) yield break;
            await Task.Delay(200, cancellationToken);
        }
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        var partial = new StringBuilder();
        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                if (!follow) yield break;
                bool stillRunning = running();
                await Task.Delay(100, cancellationToken);
                if (!stillRunning && reader.Peek() < 0) yield break;
                continue;
            }
            // A line being written may be read in parts: a JSON line is whole when it parses
            partial.Append(line);
            ContainerLogEntry? entry = Parse(partial.ToString());
            if (entry is null && partial.Length < 1 << 20) continue;
            partial.Clear();
            if (entry is not null) yield return entry;
        }
    }

    private static ContainerLogEntry? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            string text = root.GetProperty("log").GetString() ?? "";
            var stream = root.GetProperty("stream").GetString() == "stderr" ? ContainerStream.StandardError : ContainerStream.StandardOutput;
            var time = root.TryGetProperty("time", out var t) && t.TryGetDateTimeOffset(out var parsed) ? parsed : DateTimeOffset.MinValue;
            return new ContainerLogEntry(time, stream, text);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
}

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nunkernel.Containers.Images;

namespace Nunkernel.Containers.Sandboxes;

// The sandbox helper's protocol, on a Unix socket per container. A client sends one request, a JSON line; the
// helper answers with JSON lines (progress lines, then the result). After the result of attach and exec, both sides
// send frames: Docker's 8-byte header (type, three zero bytes, length big-endian) and the data; an exec on a terminal
// takes resize frames (columns and rows, u16 big-endian each). After the result of connect, the bytes of a connection
// to the guest's port, as they are, each side half-closing its direction. After the result of udp, datagram frames
// both ways (one datagram each), between the guest's port and the source given, until either side closes.

internal sealed class HelperRequest
{
    /// <summary>start, attach, kill, stop, exec, connect, udp, resize (the main process's terminal).</summary>
    [JsonPropertyName("op")] public string Op { get; set; } = "";

    /// <summary>The guest's port (connect, udp).</summary>
    [JsonPropertyName("port")] public int Port { get; set; }

    /// <summary>udp: the address and port the datagrams come from, as the guest sees them (another container's).</summary>
    [JsonPropertyName("source")] public string? SourceAddress { get; set; }
    [JsonPropertyName("sourcePort")] public int SourcePort { get; set; }
    [JsonPropertyName("signal")] public string? Signal { get; set; }
    [JsonPropertyName("timeout")] public double? TimeoutSeconds { get; set; }
    [JsonPropertyName("stdin")] public bool Stdin { get; set; }
    [JsonPropertyName("command")] public List<string>? Command { get; set; }
    [JsonPropertyName("env")] public Dictionary<string, string>? Environment { get; set; }
    [JsonPropertyName("workdir")] public string? WorkingDirectory { get; set; }
    [JsonPropertyName("user")] public string? User { get; set; }

    /// <summary>exec: on a terminal of <see cref="Columns"/> by <see cref="Rows"/> (0: the default size).</summary>
    [JsonPropertyName("tty")] public bool Tty { get; set; }

    /// <summary>The terminal's size (exec, resize).</summary>
    [JsonPropertyName("columns")] public int Columns { get; set; }
    [JsonPropertyName("rows")] public int Rows { get; set; }
}

internal sealed class HelperResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }

    /// <summary>conflict, notfound, image, volume-in-use, refused (nothing listens on the port), container.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    /// <summary>A precompile progress line (not the result).</summary>
    [JsonPropertyName("progress")] public string? Progress { get; set; }
    [JsonPropertyName("loaded")] public long Loaded { get; set; }
    [JsonPropertyName("total")] public long? Total { get; set; }

    public static HelperResponse Success { get; } = new() { Ok = true };

    public static HelperResponse From(Exception e) => new()
    {
        Kind = e switch
        {
            ContainerConflictException => "conflict",
            ContainerNotFoundException => "notfound",
            ImageNotFoundException => "image",
            VolumeInUseException => "volume-in-use",
            GuestProcessException { Code: "ECONNREFUSED" } => "refused",
            _ => "container",
        },
        Error = e.Message,
    };

    public Exception ToException() => Kind switch
    {
        "conflict" => new ContainerConflictException(Error ?? "conflict"),
        "notfound" => new ContainerNotFoundException(Error ?? ""),
        "image" => new ImageNotFoundException(Error ?? ""),
        "volume-in-use" => new VolumeInUseException(Error ?? "the volume is in use"),
        "refused" => new GuestProcessException("ECONNREFUSED", Error ?? "connection refused"),
        _ => new ContainerException(Error ?? "the sandbox helper failed"),
    };
}

internal sealed class HelperExit
{
    [JsonPropertyName("exitCode")] public int ExitCode { get; set; }
    [JsonPropertyName("signal")] public string? Signal { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(HelperRequest))]
[JsonSerializable(typeof(HelperResponse))]
[JsonSerializable(typeof(HelperExit))]
internal sealed partial class HelperJson : JsonSerializerContext;

internal static class HelperFrames
{
    public const byte Stdin = 0, Stdout = 1, Stderr = 2, Datagram = 3, Exit = 0x80, StdinClose = 0x81, Resize = 0x82;

    public static byte[] EncodeSize(TerminalSize size)
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)size.Columns);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)size.Rows);
        return data;
    }

    public static TerminalSize? DecodeSize(byte[] data)
        => data.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(data) is > 0 and var columns && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)) is > 0 and var rows
            ? new TerminalSize(columns, rows)
            : null;
    private const int MaxLine = 1 << 20;

    /// <summary>Writes a frame; <paramref name="gate"/> keeps the frames of concurrent writers whole.</summary>
    public static async Task WriteAsync(Stream stream, SemaphoreSlim gate, byte type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        byte[] frame = new byte[8 + data.Length];
        frame[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), data.Length);
        data.CopyTo(frame.AsMemory(8));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(frame, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads a frame; null at the end of the stream.</summary>
    public static async Task<(byte Type, byte[] Data)?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[8];
        int read = 0;
        while (read < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(read), cancellationToken);
            if (n == 0)
            {
                if (read == 0) return null;
                throw new EndOfStreamException("the sandbox helper's stream ended inside a frame");
            }
            read += n;
        }
        int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        if (length is < 0 or > 16 << 20) throw new InvalidDataException($"a frame of {length} bytes from the sandbox helper");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        return (header[0], data);
    }

    public static async Task WriteLineAsync<T>(Stream stream, SemaphoreSlim gate, T message, JsonTypeInfo<T> type, CancellationToken cancellationToken = default)
    {
        byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(message, type), (byte)'\n'];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(line, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads a JSON line, a byte at a time (frames may follow it); null at the end of the stream.</summary>
    public static async Task<T?> ReadLineAsync<T>(Stream stream, JsonTypeInfo<T> type, CancellationToken cancellationToken = default) where T : class
    {
        var line = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                if (line.Length == 0) return null;
                throw new EndOfStreamException("the sandbox helper's stream ended inside a line");
            }
            if (one[0] == '\n') break;
            line.WriteByte(one[0]);
            if (line.Length > MaxLine) throw new InvalidDataException("a line of more than 1 MiB from the sandbox helper");
        }
        return JsonSerializer.Deserialize(line.GetBuffer().AsSpan(0, (int)line.Length), type)
            ?? throw new InvalidDataException("an empty message from the sandbox helper");
    }
}

internal static class HelperPaths
{
    /// <summary>
    /// The socket of a container's helper: <c>run/ID12.sock</c> in the store, or under the temporary directory when that
    /// path is too long for a Unix socket (104 bytes on macOS).
    /// </summary>
    public static string Socket(string storeDirectory, string id)
    {
        string path = Path.Combine(storeDirectory, "run", id[..12] + ".sock");
        if (Encoding.UTF8.GetByteCount(path) < 100) return path;
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(storeDirectory)))[..12];
        return Path.Combine(Path.GetTempPath(), "nunkernel-" + hash, id[..12] + ".sock");
    }

    public static async Task<NetworkStream> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

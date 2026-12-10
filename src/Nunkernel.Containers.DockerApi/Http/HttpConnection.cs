using System.Globalization;
using System.Text;

namespace Nunkernel.Containers.DockerApi.Http;

/// <summary>A client's connection: buffered reads (a request's head, its body, then a hijacked stream's first bytes).</summary>
internal sealed class HttpConnection(Stream stream, Action? closeWrite)
{
    private const int MaxHead = 64 * 1024;
    private byte[] _buffer = new byte[16 * 1024];
    private int _start, _end;

    public Stream Stream => stream;

    /// <summary>Ends the connection's sending side, keeping its receiving side (a socket's half-close), when it can.</summary>
    public void CloseWrite() => closeWrite?.Invoke();

    public bool CanCloseWrite => closeWrite is not null;

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0) return 0;
        if (_start < _end)
        {
            int n = Math.Min(destination.Length, _end - _start);
            _buffer.AsSpan(_start, n).CopyTo(destination.Span);
            _start += n;
            return n;
        }
        return await stream.ReadAsync(destination, cancellationToken);
    }

    /// <summary>Reads more into the buffer; false at the end of the stream.</summary>
    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_start == _end) _start = _end = 0;
        if (_end == _buffer.Length)
        {
            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            else if (_buffer.Length < MaxHead)
            {
                Array.Resize(ref _buffer, Math.Min(_buffer.Length * 2, MaxHead));
            }
            else
            {
                throw new HttpProtocolException(431, "request header fields too large");
            }
        }
        int read = await stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken);
        if (read == 0) return false;
        _end += read;
        return true;
    }

    /// <summary>A line (without its CRLF), for chunk sizes and trailers.</summary>
    public async ValueTask<string> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newline >= 0)
            {
                string line = Encoding.Latin1.GetString(_buffer, _start, newline - _start).TrimEnd('\r');
                _start = newline + 1;
                return line;
            }
            if (_end - _start >= 8192) throw new HttpProtocolException(400, "line too long");
            if (!await FillAsync(cancellationToken)) throw new IOException("the connection closed in a chunked body");
        }
    }

    /// <summary>The next request, or null when the client closed the connection between requests.</summary>
    public async Task<HttpRequest?> ReadRequestAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Empty lines before a request are allowed
            while (_start < _end && _buffer[_start] is (byte)'\r' or (byte)'\n') _start++;
            int end = _buffer.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                string head = Encoding.Latin1.GetString(_buffer, _start, end);
                _start += end + 4;
                return HttpRequest.Parse(head, this);
            }
            if (!await FillAsync(cancellationToken))
            {
                if (_start < _end) throw new HttpProtocolException(400, "the connection closed in a request's head");
                return null;
            }
        }
    }

    /// <summary>Waits for the client to close the connection (or send more), while a response is long in coming.</summary>
    /// <returns>Whether it closed.</returns>
    public async Task<bool> WaitForCloseAsync(CancellationToken cancellationToken)
    {
        try { return !await FillAsync(cancellationToken); }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is IOException or ObjectDisposedException or HttpProtocolException) { return true; }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}

/// <summary>A request: its line, headers and body.</summary>
internal sealed class HttpRequest
{
    private HttpRequest(string method, string path, string target, Dictionary<string, List<string>> query, Dictionary<string, string> headers, bool http11)
    {
        Method = method;
        Path = path;
        Target = target;
        Query = query;
        Headers = headers;
        Http11 = http11;
    }

    public string Method { get; }

    /// <summary>The path, percent-decoded.</summary>
    public string Path { get; }

    /// <summary>The request target as sent.</summary>
    public string Target { get; }
    public Dictionary<string, List<string>> Query { get; }
    public Dictionary<string, string> Headers { get; }
    public bool Http11 { get; }
    public HttpBody Body { get; private set; } = null!;

    public bool KeepAlive => Http11
        ? !HasConnectionToken("close")
        : HasConnectionToken("keep-alive");

    /// <summary>The client asks to take the connection over (<c>Connection: Upgrade</c> and <c>Upgrade: tcp</c>).</summary>
    public bool WantsUpgrade => HasConnectionToken("upgrade") && Headers.ContainsKey("Upgrade");

    public string? Header(string name) => Headers.GetValueOrDefault(name);

    private bool HasConnectionToken(string token)
        => Headers.TryGetValue("Connection", out var value) && value.Split(',').Any(t => t.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));

    public static HttpRequest Parse(string head, HttpConnection connection)
    {
        string[] lines = head.Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || !requestLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new HttpProtocolException(400, "malformed request line");
        string method = requestLine[0], target = requestLine[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new HttpProtocolException(400, "malformed header");
            string name = line[..colon].Trim(), value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
        }

        // origin-form, or absolute-form from a proxy-minded client
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https") target = absolute.PathAndQuery;
        int question = target.IndexOf('?');
        string rawPath = question < 0 ? target : target[..question];
        var query = ParseQuery(question < 0 ? "" : target[(question + 1)..]);
        string path;
        try { path = Uri.UnescapeDataString(rawPath); }
        catch (UriFormatException) { throw new HttpProtocolException(400, "malformed path"); }

        var request = new HttpRequest(method, path, target, query, headers, requestLine[2] == "HTTP/1.1");
        bool expectContinue = headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
        if (headers.TryGetValue("Transfer-Encoding", out var encoding))
        {
            if (!encoding.Split(',')[^1].Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase))
                throw new HttpProtocolException(501, $"transfer encoding {encoding} is not supported");
            request.Body = new HttpBody(connection, length: null, expectContinue);
        }
        else if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            if (!long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out long length))
                throw new HttpProtocolException(400, "malformed Content-Length");
            request.Body = new HttpBody(connection, length, expectContinue && length > 0);
        }
        else
        {
            request.Body = new HttpBody(connection, 0, expectContinue: false);
        }
        return request;
    }

    /// <summary>A query string as Go reads it: <c>+</c> is a space, keys may repeat.</summary>
    public static Dictionary<string, List<string>> ParseQuery(string query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = Decode(eq < 0 ? pair : pair[..eq]), value = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
            if (!result.TryGetValue(key, out var values)) result[key] = values = [];
            values.Add(value);
        }
        return result;

        static string Decode(string text)
        {
            try { return Uri.UnescapeDataString(text.Replace('+', ' ')); }
            catch (UriFormatException) { throw new HttpProtocolException(400, "malformed query"); }
        }
    }
}

/// <summary>A request's body: Content-Length bytes, or chunks.</summary>
internal sealed class HttpBody(HttpConnection connection, long? length, bool expectContinue) : Stream
{
    private long _remaining = length ?? 0; // in the body (Content-Length) or in the current chunk
    private bool _done = length == 0;
    private bool _continueSent = !expectContinue;

    public bool IsComplete => _done;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_done || buffer.Length == 0) return 0;
        if (!_continueSent)
        {
            _continueSent = true;
            await connection.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), cancellationToken);
        }
        if (length is null && _remaining == 0)
        {
            string line = await connection.ReadLineAsync(cancellationToken);
            int semicolon = line.IndexOf(';');
            if (!long.TryParse(semicolon < 0 ? line.Trim() : line[..semicolon].Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _remaining) || _remaining < 0)
                throw new HttpProtocolException(400, "malformed chunk size");
            if (_remaining == 0)
            {
                while ((await connection.ReadLineAsync(cancellationToken)).Length > 0) { } // trailers
                _done = true;
                return 0;
            }
        }
        int read = await connection.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
        if (read == 0) throw new IOException("the connection closed in a request body");
        _remaining -= read;
        if (_remaining == 0)
        {
            if (length is null)
            {
                if ((await connection.ReadLineAsync(cancellationToken)).Length != 0) throw new HttpProtocolException(400, "malformed chunk");
            }
            else
            {
                _done = true;
            }
        }
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Reads what is left of the body (at most <paramref name="limit"/> bytes), so that the next request can be read.</summary>
    /// <returns>Whether the body ended within the limit; the connection cannot go on otherwise.</returns>
    public async Task<bool> TryDrainAsync(long limit, CancellationToken cancellationToken)
    {
        if (_done) return true;
        if (!_continueSent) return false; // the client waits for 100 Continue: it sends nothing more, and the connection ends
        byte[] buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > limit) return false;
        }
        return true;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>A response: written at once, streamed in chunks, or the connection hijacked.</summary>
internal sealed class HttpResponse(HttpConnection connection, HttpRequest? request)
{
    private ChunkedStream? _chunked;

    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasStarted { get; private set; }
    public bool IsHijacked { get; private set; }
    public bool CloseAfter { get; private set; }
    public int StatusCode { get; private set; }

    public async Task WriteAsync(int status, string? contentType, ReadOnlyMemory<byte> body, bool close = false)
    {
        Begin(status);
        CloseAfter |= close;
        var head = Head(status, contentType, status is 204 or 304 || status < 200 ? null : body.Length);
        if (close) head.Append("Connection: close\r\n");
        head.Append("\r\n");
        byte[] headBytes = Encoding.Latin1.GetBytes(head.ToString());
        bool withBody = request?.Method != "HEAD" && status is not (204 or 304) && body.Length > 0;
        if (withBody && body.Length <= 64 * 1024)
        {
            byte[] all = new byte[headBytes.Length + body.Length];
            headBytes.CopyTo(all, 0);
            body.Span.CopyTo(all.AsSpan(headBytes.Length));
            await connection.WriteAsync(all);
        }
        else
        {
            await connection.Stream.WriteAsync(headBytes);
            if (withBody) await connection.Stream.WriteAsync(body);
            await connection.Stream.FlushAsync();
        }
    }

    /// <summary>Starts a streamed response (chunked; HTTP/1.0: until the connection closes); every write is flushed.</summary>
    public async Task<Stream> StartStreamAsync(int status, string contentType)
    {
        Begin(status);
        var head = Head(status, contentType, length: null);
        bool chunked = request?.Http11 != false;
        if (chunked) head.Append("Transfer-Encoding: chunked\r\n");
        else CloseAfter = true;
        head.Append("\r\n");
        await connection.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()));
        _chunked = new ChunkedStream(connection, chunked);
        return _chunked;
    }

    /// <summary>
    /// Takes the connection over: 101 and <c>Upgrade: tcp</c> when the client asked for it (as Docker's clients do),
    /// else 200 and the raw stream until the connection closes.
    /// </summary>
    public async Task<HijackedStream> HijackAsync(string contentType)
    {
        bool upgrade = request?.WantsUpgrade == true;
        Begin(upgrade ? 101 : 200);
        IsHijacked = true;
        var head = Head(StatusCode, contentType, length: null);
        if (upgrade) head.Append("Connection: Upgrade\r\nUpgrade: tcp\r\n");
        head.Append("\r\n");
        await connection.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()));
        return new HijackedStream(connection);
    }

    public async Task CompleteAsync()
    {
        if (_chunked is not null) await _chunked.FinishAsync();
        else if (!HasStarted) await WriteAsync(204, null, ReadOnlyMemory<byte>.Empty);
    }

    private void Begin(int status)
    {
        if (HasStarted) throw new InvalidOperationException("the response has started");
        HasStarted = true;
        StatusCode = status;
    }

    private StringBuilder Head(int status, string? contentType, long? length)
    {
        var head = new StringBuilder($"HTTP/1.1 {status} {Reason(status)}\r\n");
        foreach (var (name, value) in Headers) head.Append(name).Append(": ").Append(value).Append("\r\n");
        head.Append("Date: ").Append(DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
        if (contentType is not null) head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        if (length is { } n) head.Append("Content-Length: ").Append(n.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        return head;
    }

    private static string Reason(int status) => status switch
    {
        100 => "Continue",
        101 => "UPGRADED",
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Status",
    };

    private sealed class ChunkedStream(HttpConnection connection, bool chunked) : Stream
    {
        private bool _finished;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return;
            if (!chunked)
            {
                await connection.WriteAsync(buffer, cancellationToken);
                return;
            }
            byte[] size = Encoding.ASCII.GetBytes($"{buffer.Length:x}\r\n");
            byte[] chunk = new byte[size.Length + buffer.Length + 2];
            size.CopyTo(chunk, 0);
            buffer.Span.CopyTo(chunk.AsSpan(size.Length));
            chunk[^2] = (byte)'\r';
            chunk[^1] = (byte)'\n';
            await connection.WriteAsync(chunk, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public async Task FinishAsync()
        {
            if (_finished) return;
            _finished = true;
            if (chunked) await connection.WriteAsync("0\r\n\r\n"u8.ToArray());
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>A connection taken over by a handler: what the client sends after the request, and what it is sent.</summary>
internal sealed class HijackedStream(HttpConnection connection) : Stream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => connection.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => connection.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => new(connection.WriteAsync(buffer, cancellationToken));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => connection.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Ends what the client is sent and keeps reading what it sends (where the connection can).</summary>
    public void CloseWrite() => connection.CloseWrite();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>A request being handled.</summary>
internal sealed class HttpContext(HttpConnection connection, HttpRequest request, HttpResponse response, CancellationTokenSource aborted)
{
    private Task? _monitor;
    private CancellationTokenSource? _monitorStop;

    public HttpRequest Request => request;
    public HttpResponse Response => response;

    /// <summary>Cancelled when the client goes away (once <see cref="MonitorDisconnect"/> watches for it) or the server stops.</summary>
    public CancellationToken Aborted => aborted.Token;

    /// <summary>
    /// Watches for the client closing the connection while the response is long in coming (wait, a followed log):
    /// call it once the request's body is read.
    /// </summary>
    public void MonitorDisconnect()
    {
        if (_monitor is not null || !request.Body.IsComplete) return;
        _monitorStop = new CancellationTokenSource();
        var stop = _monitorStop.Token;
        _monitor = Task.Run(async () =>
        {
            if (await connection.WaitForCloseAsync(stop))
            {
                try { await aborted.CancelAsync(); }
                catch (ObjectDisposedException) { }
            }
        });
    }

    /// <summary>Stops watching, before the connection's next request is read.</summary>
    public async Task StopMonitoringAsync()
    {
        if (_monitor is null) return;
        await _monitorStop!.CancelAsync();
        try { await _monitor; }
        catch (Exception) { }
        _monitorStop.Dispose();
    }
}

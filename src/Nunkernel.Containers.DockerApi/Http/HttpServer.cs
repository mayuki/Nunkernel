using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace Nunkernel.Containers.DockerApi.Http;

/// <summary>
/// A small HTTP/1.1 server for the Docker API on sockets (Unix and TCP) and named pipes. Docker's clients take over
/// the connection for attach and exec (<c>Upgrade: tcp</c>, 101, then the raw stream, closed one way at a time), with
/// a request body on the upgrade request, which general servers refuse to upgrade; this one does what they need and
/// no more.
/// </summary>
internal sealed class HttpServer(Func<HttpContext, Task> handler, Action<string>? log) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _acceptLoops = [];
    private readonly List<IDisposable> _listeners = [];
    private readonly ConcurrentDictionary<Stream, byte> _connections = new();

    /// <summary>Serves the connections a bound, listening socket accepts.</summary>
    public void Listen(Socket listener)
    {
        _listeners.Add(listener);
        _acceptLoops.Add(Task.Run(() => AcceptAsync(listener)));
    }

    /// <summary>Serves a named pipe (Windows), for the current user only.</summary>
    [SupportedOSPlatform("windows")]
    public void ListenNamedPipe(string name)
    {
        var first = CreatePipe(name); // fails here, not later, when another process has the name
        _acceptLoops.Add(Task.Run(() => AcceptPipesAsync(name, first)));
    }

    private async Task AcceptAsync(Socket listener)
    {
        while (!_stopping.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await listener.AcceptAsync(_stopping.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { break; }
            catch (SocketException e)
            {
                log?.Invoke($"accept: {e.Message}");
                continue;
            }
            if (socket.ProtocolType == ProtocolType.Tcp) socket.NoDelay = true;
            _ = ServeAsync(new NetworkStream(socket, ownsSocket: true), () =>
            {
                try { socket.Shutdown(SocketShutdown.Send); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task AcceptPipesAsync(string name, NamedPipeServerStream pipe)
    {
        while (!_stopping.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(_stopping.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                await pipe.DisposeAsync();
                break;
            }
            catch (IOException e)
            {
                log?.Invoke($"named pipe: {e.Message}");
                await pipe.DisposeAsync();
                pipe = CreatePipe(name);
                continue;
            }
            _ = ServeAsync(pipe, null);
            pipe = CreatePipe(name);
        }
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreatePipe(string name)
        => new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ServeAsync(Stream stream, Action? closeWrite)
    {
        _connections[stream] = 0;
        var connection = new HttpConnection(stream, closeWrite);
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                HttpRequest? request;
                try { request = await connection.ReadRequestAsync(_stopping.Token); }
                catch (HttpProtocolException e)
                {
                    await new HttpResponse(connection, null).WriteAsync(e.StatusCode, "application/json",
                        System.Text.Encoding.UTF8.GetBytes($"{{\"message\":{System.Text.Json.JsonSerializer.Serialize(e.Message, HttpJson.Default.String)}}}\n"), close: true);
                    break;
                }
                if (request is null) break;
                using var aborted = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                var response = new HttpResponse(connection, request);
                var context = new HttpContext(connection, request, response, aborted);
                try
                {
                    await handler(context);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException || e is OperationCanceledException && aborted.IsCancellationRequested)
                {
                    break; // the client went away, or the server stops
                }
                if (response.IsHijacked || !response.HasStarted && context.Aborted.IsCancellationRequested) break;
                await response.CompleteAsync();
                if (!request.KeepAlive || response.CloseAfter || !await request.Body.TryDrainAsync(1 << 20, _stopping.Token)) break;
                await context.StopMonitoringAsync();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or HttpProtocolException)
        {
        }
        catch (Exception e)
        {
            log?.Invoke($"connection: {e}");
        }
        finally
        {
            _connections.TryRemove(stream, out _);
            try { await stream.DisposeAsync(); }
            catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        foreach (var listener in _listeners) listener.Dispose();
        foreach (var connection in _connections.Keys)
        {
            try { await connection.DisposeAsync(); }
            catch (Exception) { }
        }
        try { await Task.WhenAll(_acceptLoops).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { }
        _stopping.Dispose();
    }
}

/// <summary>A request that is not HTTP/1.x as this server reads it.</summary>
internal sealed class HttpProtocolException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class HttpJson : System.Text.Json.Serialization.JsonSerializerContext;

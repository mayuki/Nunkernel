using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Nunkernel.Containers.DockerApi.Http;

namespace Nunkernel.Containers.DockerApi;

/// <summary><c>/containers/{id}/exec</c> and <c>/exec/...</c>: create, start (on the hijacked connection), inspect.</summary>
internal static class ExecEndpoints
{
    public static void Map(Router router)
    {
        router.Map("POST", "/containers/{id}/exec", CreateAsync);
        router.Map("POST", "/exec/{id}/start", StartAsync);
        router.Map("GET", "/exec/{id}/json", InspectAsync);
        router.Map("POST", "/exec/{id}/resize", c => { Get(c); return c.NoContentAsync(200); });
    }

    private static ExecInstance Get(ApiContext context)
        => context.State.Execs.TryGetValue(context.Route("id"), out var exec) ? exec : throw new DockerApiException(404, $"No such exec instance: {context.Route("id")}");

    private static async Task CreateAsync(ApiContext context)
    {
        if (context.State.Reapers.Find(context.Route("id")) is { } reaper)
            throw new DockerApiException(409, $"Container {reaper.Id} cannot run processes (the reaper is part of the server)");
        var body = await context.ReadJsonAsync();
        var container = context.Engine.Containers.Get(context.Route("id"));
        var info = container.Info;
        if (info.Status != ContainerStatus.Running) throw new DockerApiException(409, $"Container {info.Id} is not running");
        var command = Json.Strings(body, "Cmd") ?? [];
        if (command.Count == 0) throw new DockerApiException(400, "No exec command specified");
        var env = new Dictionary<string, string>();
        foreach (string pair in Json.Strings(body, "Env") ?? [])
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) env[pair[..eq]] = pair[(eq + 1)..];
        }
        var exec = new ExecInstance
        {
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            ContainerId = info.Id,
            Command = command,
            Environment = env,
            WorkingDirectory = Json.Str(body, "WorkingDir") is { Length: > 0 } dir ? dir : null,
            User = Json.Str(body, "User") is { Length: > 0 } user ? user : null,
            AttachStdin = Json.Bool(body, "AttachStdin"),
            AttachStdout = Json.Bool(body, "AttachStdout"),
            AttachStderr = Json.Bool(body, "AttachStderr"),
            Tty = Json.Bool(body, "Tty"),
            Privileged = Json.Bool(body, "Privileged"),
        };
        context.State.Execs[exec.Id] = exec;
        context.State.Events.Publish("container", $"exec_create: {string.Join(' ', command)}", info.Id, EventHub.ContainerAttributes(info));
        await context.JsonAsync(new JsonObject { ["Id"] = exec.Id }, 201);
    }

    private static async Task StartAsync(ApiContext context)
    {
        var exec = Get(context);
        var body = await context.ReadJsonAsync();
        bool detach = Json.Bool(body, "Detach");
        if (!exec.TryBegin()) throw new DockerApiException(409, $"Exec {exec.Id} has already run");
        var container = context.Engine.Containers.Get(exec.ContainerId);
        var info = container.Info;
        ContainerProcess process;
        try
        {
            if (info.Status != ContainerStatus.Running) throw new DockerApiException(409, $"Container {info.Id} is not running");
            process = await container.StartExecAsync(exec.Command, new ContainerExecOptions
            {
                Environment = exec.Environment.Count > 0 ? exec.Environment : null,
                WorkingDirectory = exec.WorkingDirectory,
                User = exec.User,
            }, CancellationToken.None);
        }
        catch
        {
            exec.End(126);
            throw;
        }
        context.State.Events.Publish("container", $"exec_start: {string.Join(' ', exec.Command)}", info.Id, EventHub.ContainerAttributes(info));

        if (detach)
        {
            _ = Task.Run(async () =>
            {
                await using (process)
                {
                    await process.StandardInput.DisposeAsync();
                    var drain = Task.WhenAll(process.StandardOutput.CopyToAsync(Stream.Null), process.StandardError.CopyToAsync(Stream.Null));
                    var status = await process.Exited;
                    await drain.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
                    exec.End(status.ExitCode);
                    context.State.Events.Publish("container", "exec_die", info.Id, ExecAttributes(info, exec));
                }
            });
            await context.NoContentAsync(200);
            return;
        }

        var hijacked = await context.Response.HijackAsync(StreamFramer.ContentTypeFor(exec.Tty));
        var framer = new StreamFramer(hijacked, multiplexed: !exec.Tty);
        await using (process)
        {
            if (exec.AttachStdin) _ = PumpInputAsync(hijacked, process.StandardInput);
            else await process.StandardInput.DisposeAsync();
            // With a terminal, both outputs are one raw stream
            var stdout = CopyAsync(process.StandardOutput, exec.AttachStdout, StreamFramer.Stdout);
            var stderr = CopyAsync(process.StandardError, exec.AttachStderr, exec.Tty ? StreamFramer.Stdout : StreamFramer.Stderr);
            var status = await process.Exited;
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            // The exit code is there before the client sees the end (it inspects next)
            exec.End(status.ExitCode);
            context.State.Events.Publish("container", "exec_die", info.Id, ExecAttributes(info, exec));
        }
        hijacked.CloseWrite();

        async Task CopyAsync(Stream source, bool attached, byte streamType)
        {
            byte[] buffer = new byte[16 * 1024];
            bool clientGone = false;
            try
            {
                int n;
                while ((n = await source.ReadAsync(buffer)) > 0)
                {
                    if (!attached || clientGone) continue;
                    try { await framer.WriteAsync(streamType, buffer.AsMemory(0, n)); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { clientGone = true; }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static Dictionary<string, string> ExecAttributes(ContainerInfo info, ExecInstance exec)
        => new(EventHub.ContainerAttributes(info)) { ["execID"] = exec.Id, ["exitCode"] = exec.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "" };

    // What the client sends goes to the process until the client closes its side (or the connection ends)
    private static async Task PumpInputAsync(HijackedStream connection, Stream input)
    {
        try
        {
            await connection.CopyToAsync(input);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
        finally
        {
            try { await input.DisposeAsync(); }
            catch (Exception) { }
        }
    }

    private static Task InspectAsync(ApiContext context)
    {
        var exec = Get(context);
        return context.JsonAsync(new JsonObject
        {
            ["CanRemove"] = false,
            ["ContainerID"] = exec.ContainerId,
            ["DetachKeys"] = "",
            ["ExitCode"] = exec.ExitCode,
            ["ID"] = exec.Id,
            ["OpenStderr"] = exec.AttachStderr,
            ["OpenStdin"] = exec.AttachStdin,
            ["OpenStdout"] = exec.AttachStdout,
            ["ProcessConfig"] = new JsonObject
            {
                ["arguments"] = DockerShapes.Strings(exec.Command.Skip(1)),
                ["entrypoint"] = exec.Command[0],
                ["privileged"] = exec.Privileged,
                ["tty"] = exec.Tty,
                ["user"] = exec.User ?? "",
            },
            ["Running"] = exec.Running,
            ["Pid"] = 0,
        });
    }
}

/// <summary>A process made by <c>POST /containers/{id}/exec</c>, run once by <c>POST /exec/{id}/start</c>.</summary>
internal sealed class ExecInstance
{
    private int _state; // 0 created, 1 running, 2 exited

    public required string Id { get; init; }
    public required string ContainerId { get; init; }
    public required IReadOnlyList<string> Command { get; init; }
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }
    public bool AttachStdin { get; init; }
    public bool AttachStdout { get; init; }
    public bool AttachStderr { get; init; }
    public bool Tty { get; init; }
    public bool Privileged { get; init; }

    public bool Running => Volatile.Read(ref _state) == 1;

    /// <summary>Null until it has exited, as Docker reports it.</summary>
    public int? ExitCode { get; private set; }

    public bool TryBegin() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    public void End(int exitCode)
    {
        ExitCode = exitCode;
        Volatile.Write(ref _state, 2);
    }
}

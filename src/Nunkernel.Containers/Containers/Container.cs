namespace Nunkernel.Containers;

/// <summary>
/// A container of the store. Starting it boots its machine, in this process (where it runs until its main process
/// ends, it is stopped, or this process ends) or in a helper process of its own
/// (<see cref="ContainerEngineOptions.SandboxHelper"/>, where it outlives this process).
/// </summary>
public sealed class Container : IAsyncDisposable
{
    private readonly ContainerService _service;

    internal Container(ContainerService service, string id)
    {
        _service = service;
        Id = id;
    }

    /// <summary>The container's ID (64 hexadecimal digits).</summary>
    public string Id { get; }

    /// <summary>Its state and config now.</summary>
    public ContainerInfo Info => _service.Inspect(Id);

    public string Name => Info.Name;

    /// <summary>
    /// Boots the container's machine, unpacks its image there on the first start, publishes its ports and starts its
    /// main process. Completes once the main process runs.
    /// </summary>
    /// <param name="output">Called with the main process's output as it comes (it also goes to the log); with a helper
    /// process, until <see cref="WaitAsync"/> returns or the engine is disposed.</param>
    public Task StartAsync(ContainerOutputHandler? output = null, CancellationToken cancellationToken = default)
        => _service.StartAsync(Id, output, cancellationToken);

    /// <summary>The main process's standard input (<see cref="ContainerSpec.OpenStdin"/>), when this engine started it.</summary>
    public Stream? StandardInput => Info.OpenStdin ? _service.GetStandardInput(Id) : null;

    /// <summary>Attaches to the running main process: its output from now on, and its standard input if asked for and kept open.</summary>
    public Task<ContainerAttachment> AttachAsync(ContainerOutputHandler? output, bool standardInput = false, CancellationToken cancellationToken = default)
        => _service.AttachAsync(Id, output, standardInput, cancellationToken);

    /// <summary>Waits for the main process to end (the run going on, or the next one while it is restarting).</summary>
    public Task<ContainerExitStatus> WaitAsync(CancellationToken cancellationToken = default) => _service.WaitAsync(Id, cancellationToken);

    /// <summary>Sends the stop signal, then SIGKILL after <paramref name="timeout"/> (default: the container's, 10 s), and waits for the end.</summary>
    public Task StopAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => _service.StopAsync(Id, timeout, cancellationToken);

    /// <summary>Sends a signal to the main process (SIGKILL waits for the end, and powers the machine off if it does not come).</summary>
    public Task KillAsync(string signal = "SIGKILL", CancellationToken cancellationToken = default)
        => _service.KillAsync(Id, signal, cancellationToken);

    /// <summary>
    /// Changes the size of the main process's terminal (<see cref="ContainerSpec.Tty"/>); nothing for a container without
    /// one, or that is not running.
    /// </summary>
    public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
        => _service.ResizeAsync(Id, new TerminalSize(columns, rows).Validate("terminal size"), cancellationToken);

    /// <summary>Starts a process in the running container (<c>docker exec</c>), on pipes or on a terminal (<see cref="ContainerExecOptions.Tty"/>).</summary>
    public Task<ContainerProcess> StartExecAsync(IReadOnlyList<string> command, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
        => _service.StartExecAsync(Id, command, options, cancellationToken);

    /// <summary>Runs a process in the running container to its end and collects its output.</summary>
    public async Task<ContainerExecResult> ExecAsync(IReadOnlyList<string> command, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        await using var process = await StartExecAsync(command, options, cancellationToken);
        await process.StandardInput.DisposeAsync();
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        await Task.WhenAll(process.StandardOutput.CopyToAsync(stdout, cancellationToken), process.StandardError.CopyToAsync(stderr, cancellationToken));
        var status = await process.Exited.WaitAsync(cancellationToken);
        return new ContainerExecResult(status.ExitCode, stdout.ToArray(), stderr.ToArray());
    }

    /// <summary>The host port a container port is published on, while the container runs.</summary>
    /// <exception cref="ContainerException">The port is not published.</exception>
    public int GetHostPort(int containerPort, string protocol = "tcp")
        => Info.Ports.FirstOrDefault(p => p.ContainerPort == containerPort && p.Protocol.Equals(protocol, StringComparison.OrdinalIgnoreCase))?.HostPort
            ?? throw new ContainerException($"port {containerPort}/{protocol} of container {Name} is not published");

    /// <summary>The log of the main process's output; with <paramref name="follow"/>, until the container stops (restarts included).</summary>
    public IAsyncEnumerable<ContainerLogEntry> GetLogsAsync(bool follow = false, CancellationToken cancellationToken = default)
        => ContainerLog.ReadAsync(_service.LogPath(Id), follow,
            () => File.Exists(_service.LogPath(Id)) && _service.Find(Id)?.Info.Status is ContainerStatus.Running or ContainerStatus.Restarting, cancellationToken);

    /// <summary>Changes the restart policy (<c>docker update --restart</c>); a running container's next end follows the new one.</summary>
    public Task UpdateRestartPolicyAsync(ContainerRestartPolicy policy, CancellationToken cancellationToken = default)
        => _service.UpdateRestartPolicyAsync(Id, policy, cancellationToken);

    /// <summary>
    /// Waits until the health checks find the container healthy. An unhealthy container may become healthy again, as
    /// in Docker: give the token a deadline.
    /// </summary>
    /// <exception cref="ContainerException">It has no health check, or it is not running.</exception>
    public async Task WaitUntilHealthyAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var info = Info;
            if (info.HealthCheck is not { IsEnabled: true }) throw new ContainerException($"container {info.Name} has no health check");
            if (info.Status is not (ContainerStatus.Running or ContainerStatus.Restarting))
                throw new ContainerException($"container {info.Name} is not running");
            if (info is { Status: ContainerStatus.Running, Health.Status: ContainerHealthStatus.Healthy }) return;
            await Task.Delay(200, cancellationToken);
        }
    }

    /// <summary>Removes the container and its disk (a running one only with <paramref name="force"/>), and with <paramref name="removeVolumes"/> its anonymous volumes.</summary>
    public Task RemoveAsync(bool force = false, CancellationToken cancellationToken = default, bool removeVolumes = false)
        => _service.RemoveAsync(Id, force, removeVolumes, cancellationToken);

    /// <summary>
    /// Extracts a tar into a directory of the container (<c>docker cp</c>, Docker's <c>PUT /archive</c>): at once
    /// when it runs, else at its next start (or before a copy from it).
    /// </summary>
    public Task CopyToAsync(string directory, Stream tar, CancellationToken cancellationToken = default)
        => _service.CopyToAsync(Id, directory, tar, cancellationToken);

    /// <summary>A tar of a path in the container, its last element at the top (when it is not running, a machine is booted for the copy).</summary>
    /// <exception cref="ContainerPathNotFoundException">The path is not there.</exception>
    public Task<Stream> CopyFromAsync(string path, CancellationToken cancellationToken = default)
        => _service.CopyFromAsync(Id, path, cancellationToken);

    /// <summary>What a path in the container is (when it is not running, a machine is booted for it).</summary>
    /// <exception cref="ContainerPathNotFoundException">The path is not there.</exception>
    public Task<ContainerPathStat> StatPathAsync(string path, CancellationToken cancellationToken = default)
        => _service.StatPathAsync(Id, path, cancellationToken);

    /// <summary>Kills the container if this process runs its machine (it cannot outlive this process); one in a helper process goes on.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_service.RunsHere(Id)) return;
        try
        {
            if (_service.GetRunning(Id) is not null) await KillAsync();
            else await StopAsync(TimeSpan.Zero);    // waiting to restart: not any more
        }
        catch (Exception e) when (e is ContainerException or ContainerConflictException or GuestProcessException) { }
    }
}

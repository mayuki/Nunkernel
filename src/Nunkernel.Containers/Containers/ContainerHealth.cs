using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Nunkernel.Containers;

/// <summary>
/// A container's health check (Docker's <c>HEALTHCHECK</c>): a command run in the container on an interval, which
/// is healthy when it exits with 0. Null fields take the image's, then Docker's defaults.
/// </summary>
public sealed record ContainerHealthCheck
{
    /// <summary>The default interval and timeout (30 s), start interval (5 s) and retries (3), as Docker's.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30), DefaultTimeout = TimeSpan.FromSeconds(30), DefaultStartInterval = TimeSpan.FromSeconds(5);

    /// <inheritdoc cref="DefaultInterval"/>
    public const int DefaultRetries = 3;

    /// <summary>No health check, not even the image's (<c>--no-healthcheck</c>).</summary>
    public static ContainerHealthCheck None { get; } = new() { Test = ["NONE"] };

    /// <summary>A command run in the container's shell (<c>/bin/sh -c</c>), as <c>--health-cmd</c> gives it.</summary>
    public static ContainerHealthCheck Shell(string command) => new() { Test = ["CMD-SHELL", command] };

    /// <summary>A program and its arguments.</summary>
    public static ContainerHealthCheck Exec(params IReadOnlyList<string> command) => new() { Test = ["CMD", .. command] };

    /// <summary>
    /// <c>["CMD", program, args...]</c>, <c>["CMD-SHELL", command]</c>, <c>["NONE"]</c> (none), or null or empty
    /// (the image's).
    /// </summary>
    public IReadOnlyList<string>? Test { get; init; }

    /// <summary>The time between two checks; default 30 s.</summary>
    public TimeSpan? Interval { get; init; }

    /// <summary>How long a check may take before it counts as failed; default 30 s.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>How long after the start failed checks do not count (until one passes); default none.</summary>
    public TimeSpan? StartPeriod { get; init; }

    /// <summary>The time between two checks in the start period; default 5 s.</summary>
    public TimeSpan? StartInterval { get; init; }

    /// <summary>How many failed checks in a row make the container unhealthy; default 3.</summary>
    public int? Retries { get; init; }

    /// <summary>Whether it checks anything (a test other than <c>NONE</c>).</summary>
    [JsonIgnore] public bool IsEnabled => Test is [not "NONE", ..];

    /// <summary>This check, with what it leaves unset taken from <paramref name="image"/>'s (Docker's merge).</summary>
    internal ContainerHealthCheck Over(ContainerHealthCheck? image) => image is null ? this : new()
    {
        Test = Test is { Count: > 0 } ? Test : image.Test,
        Interval = Interval is { Ticks: > 0 } ? Interval : image.Interval,
        Timeout = Timeout is { Ticks: > 0 } ? Timeout : image.Timeout,
        StartPeriod = StartPeriod is { Ticks: > 0 } ? StartPeriod : image.StartPeriod,
        StartInterval = StartInterval is { Ticks: > 0 } ? StartInterval : image.StartInterval,
        Retries = Retries is > 0 ? Retries : image.Retries,
    };

    /// <summary>Docker's checks of a health check's fields, with its messages.</summary>
    internal ContainerHealthCheck Validate()
    {
        foreach (var (name, value) in (ReadOnlySpan<(string, TimeSpan?)>)[("Interval", Interval), ("Timeout", Timeout), ("StartPeriod", StartPeriod), ("StartInterval", StartInterval)])
        {
            if (value is { } v && v != TimeSpan.Zero && v < TimeSpan.FromMilliseconds(1))
                throw new FormatException($"{name} in Healthcheck cannot be less than 1ms");
        }
        if (Retries is < 0) throw new FormatException("Retries in Healthcheck cannot be negative");
        switch (Test)
        {
            case null or [] or ["NONE"]:
                break;
            case ["CMD", _, ..] or ["CMD-SHELL", _, ..]:
                break;
            case ["CMD" or "CMD-SHELL"]:
                throw new FormatException($"a {Test[0]} health check needs a command");
            default:
                throw new FormatException($"unknown health check type {Test[0]}: one of NONE, CMD, CMD-SHELL");
        }
        return this;
    }

    internal TimeSpan IntervalOrDefault => Interval is { Ticks: > 0 } i ? i : DefaultInterval;
    internal TimeSpan TimeoutOrDefault => Timeout is { Ticks: > 0 } t ? t : DefaultTimeout;
    internal TimeSpan StartPeriodOrDefault => StartPeriod is { Ticks: > 0 } p ? p : TimeSpan.Zero;
    internal TimeSpan StartIntervalOrDefault => StartInterval is { Ticks: > 0 } i ? i : DefaultStartInterval;
    internal int RetriesOrDefault => Retries is > 0 and var r ? r : DefaultRetries;
}

/// <summary>A container's health, as its checks found it.</summary>
public enum ContainerHealthStatus
{
    /// <summary>No check has passed since the start, and too few have failed to say unhealthy.</summary>
    Starting,
    Healthy,

    /// <summary>The checks failed <see cref="ContainerHealthCheck.Retries"/> times in a row (or the container stopped).</summary>
    Unhealthy,
}

/// <summary>A container's health (Docker's <c>State.Health</c>).</summary>
/// <param name="Status">What the checks found.</param>
/// <param name="FailingStreak">How many checks have failed in a row.</param>
/// <param name="Log">The last checks (at most five), oldest first.</param>
public sealed record ContainerHealth(ContainerHealthStatus Status, int FailingStreak, IReadOnlyList<ContainerHealthProbe> Log)
{
    /// <summary>
    /// The last changes the checks made to it (at most five), oldest first; not the unhealthy of a stop. One that
    /// looks now and then, as a daemon's <c>health_status</c> events, can tell those that came and went between
    /// two looks.
    /// </summary>
    public IReadOnlyList<ContainerHealthChange> Changes { get; init; } = [];
}

/// <summary>A change of a container's health by its checks.</summary>
/// <param name="Number">Which change: 1 for the first since the container was created.</param>
/// <param name="Status">What it became (healthy or unhealthy).</param>
/// <param name="At">When the check that changed it ended.</param>
public sealed record ContainerHealthChange(int Number, ContainerHealthStatus Status, DateTimeOffset At);

/// <summary>A health check that ran.</summary>
/// <param name="ExitCode">The command's exit code: 0 healthy, else unhealthy; -1 when it could not run or took too long.</param>
/// <param name="Output">What it wrote to stdout and stderr (its first 4096 bytes).</param>
public sealed record ContainerHealthProbe(DateTimeOffset Start, DateTimeOffset End, int ExitCode, string Output);

/// <summary>When a container is started again after its main process ends (Docker's restart policies).</summary>
public enum ContainerRestartMode
{
    /// <summary>Never (<c>no</c>).</summary>
    No,

    /// <summary>Whatever it ended with, unless it was stopped (<c>always</c>); also when the engine's daemon starts.</summary>
    Always,

    /// <summary>When it ends with an exit code other than 0, up to <see cref="ContainerRestartPolicy.MaximumRetryCount"/> times (<c>on-failure</c>).</summary>
    OnFailure,

    /// <summary>As <see cref="Always"/>, but not when the daemon starts if it was stopped (<c>unless-stopped</c>).</summary>
    UnlessStopped,
}

/// <summary>
/// A container's restart policy. A restart waits 100 ms, twice as long after each restart in a row (at most a
/// minute), from 100 ms again once a run has lasted 10 s. Stopping the container, or killing it with SIGKILL or its
/// stop signal, ends the restarts until it is started again.
/// </summary>
/// <param name="Mode">When.</param>
/// <param name="MaximumRetryCount">With <see cref="ContainerRestartMode.OnFailure"/>, the most restarts (0: no limit).</param>
public sealed record ContainerRestartPolicy(ContainerRestartMode Mode = ContainerRestartMode.No, int MaximumRetryCount = 0)
{
    public static ContainerRestartPolicy No { get; } = new();
    public static ContainerRestartPolicy Always { get; } = new(ContainerRestartMode.Always);
    public static ContainerRestartPolicy UnlessStopped { get; } = new(ContainerRestartMode.UnlessStopped);
    public static ContainerRestartPolicy OnFailure(int maximumRetryCount = 0) => new(ContainerRestartMode.OnFailure, maximumRetryCount);

    /// <summary>Docker's name of the mode: <c>no</c>, <c>always</c>, <c>on-failure</c>, <c>unless-stopped</c>.</summary>
    [JsonIgnore] public string Name => Mode switch
    {
        ContainerRestartMode.Always => "always",
        ContainerRestartMode.OnFailure => "on-failure",
        ContainerRestartMode.UnlessStopped => "unless-stopped",
        _ => "no",
    };

    /// <summary>A policy from Docker's name (empty: <c>no</c>) and retry count.</summary>
    /// <exception cref="FormatException">An unknown name, or a count that does not go with it.</exception>
    public static ContainerRestartPolicy FromName(string? name, int maximumRetryCount = 0)
    {
        var mode = name switch
        {
            null or "" => ContainerRestartMode.No, // an empty name takes any count (Docker before 25 sent one)
            "always" => ContainerRestartMode.Always,
            "on-failure" => ContainerRestartMode.OnFailure,
            "unless-stopped" => ContainerRestartMode.UnlessStopped,
            "no" => ContainerRestartMode.No,
            _ => throw new FormatException($"invalid restart policy: unknown policy '{name}'; use one of 'no', 'always', 'on-failure', or 'unless-stopped'"),
        };
        if (name is null or "") return No;
        return new ContainerRestartPolicy(mode, maximumRetryCount).Validate();
    }

    /// <summary>The <c>--restart</c> syntax: <c>no</c>, <c>always</c>, <c>on-failure[:N]</c>, <c>unless-stopped</c>.</summary>
    public static ContainerRestartPolicy Parse(string text)
    {
        int colon = text.IndexOf(':');
        if (colon < 0) return FromName(text);
        if (!int.TryParse(text.AsSpan(colon + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int count))
            throw new FormatException($"invalid restart policy format: maximum retry count must be an integer: {text}");
        return FromName(text[..colon], count);
    }

    /// <summary>Docker's checks, with its messages.</summary>
    internal ContainerRestartPolicy Validate()
    {
        if (Mode != ContainerRestartMode.OnFailure && MaximumRetryCount != 0)
            throw new FormatException("invalid restart policy: maximum retry count can only be used with 'on-failure'" + (MaximumRetryCount < 0 ? " and cannot be negative" : ""));
        if (MaximumRetryCount < 0) throw new FormatException("invalid restart policy: maximum retry count cannot be negative");
        return this;
    }

    public override string ToString() => Mode == ContainerRestartMode.OnFailure && MaximumRetryCount > 0 ? $"{Name}:{MaximumRetryCount}" : Name;
}

/// <summary>Runs a container's health checks while it runs (in the process that runs it), into its record.</summary>
internal sealed class HealthMonitor
{
    public const int MaxLogEntries = 5, MaxOutputBytes = 4096;

    private readonly ContainerHealthCheck _check;
    private readonly IReadOnlyList<string> _command;
    private readonly DateTimeOffset _started;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<GuestProcess>> _exec;
    private readonly Func<Func<ContainerHealth?, ContainerHealth>, Task> _update;
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;
    private ContainerHealth _health;

    /// <param name="shell">The image's shell for <c>CMD-SHELL</c> (default <c>/bin/sh -c</c>).</param>
    /// <param name="exec">Starts a process in the container.</param>
    /// <param name="update">Changes the health in the container's record (and returns once it is written).</param>
    public HealthMonitor(ContainerHealthCheck check, IReadOnlyList<string>? shell, ContainerHealth? previous, DateTimeOffset started,
        Func<IReadOnlyList<string>, CancellationToken, Task<GuestProcess>> exec, Func<Func<ContainerHealth?, ContainerHealth>, Task> update)
    {
        _check = check;
        _command = check.Test![0] == "CMD-SHELL" ? [.. shell is { Count: > 0 } ? shell : ["/bin/sh", "-c"], .. check.Test.Skip(1)] : [.. check.Test.Skip(1)];
        _started = started;
        _exec = exec;
        _update = update;
        // A start keeps the log of the runs before, as Docker's
        _health = new ContainerHealth(ContainerHealthStatus.Starting, 0, previous?.Log ?? []) { Changes = previous?.Changes ?? [] };
    }

    /// <summary>The health now.</summary>
    public ContainerHealth Health => Volatile.Read(ref _health);

    /// <summary>Raised when the status changes (on the monitor's task).</summary>
    public event Action<ContainerHealthStatus>? StatusChanged;

    public async Task StartAsync()
    {
        var health = Health;
        await _update(_ => health);
        _running = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>Stops the checks (the container ended); its health is then unhealthy, as Docker reports it.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        try { await _running; } catch (Exception) { }
        var health = Health with { Status = ContainerHealthStatus.Unhealthy };
        Volatile.Write(ref _health, health);
        try { await _update(_ => health); } catch (Exception) { }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var health = Health;
            bool inStartPeriod = health.Status == ContainerHealthStatus.Starting && DateTimeOffset.UtcNow - _started < _check.StartPeriodOrDefault;
            try { await Task.Delay(inStartPeriod ? _check.StartIntervalOrDefault : _check.IntervalOrDefault, cancellationToken); }
            catch (OperationCanceledException) { return; }

            var probe = await ProbeAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            var next = Apply(health, probe, _started, _check);
            Volatile.Write(ref _health, next);
            try { await _update(_ => next); }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception) { }
            if (next.Status != health.Status)
            {
                try { StatusChanged?.Invoke(next.Status); } catch (Exception) { }
            }
        }
    }

    /// <summary>A check's result applied to the health, as Docker does.</summary>
    internal static ContainerHealth Apply(ContainerHealth health, ContainerHealthProbe probe, DateTimeOffset started, ContainerHealthCheck check)
    {
        var log = health.Log.Append(probe).TakeLast(MaxLogEntries).ToList();
        if (probe.ExitCode == 0) return Changed(new ContainerHealth(ContainerHealthStatus.Healthy, 0, log));
        // A failure in the start period counts only once a check has passed
        if (health.Status == ContainerHealthStatus.Starting && probe.Start - started < check.StartPeriodOrDefault)
            return health with { Log = log };
        int streak = health.FailingStreak + 1;
        return Changed(new ContainerHealth(streak >= check.RetriesOrDefault ? ContainerHealthStatus.Unhealthy : health.Status, streak, log));

        ContainerHealth Changed(ContainerHealth after) => after with
        {
            Changes = after.Status == health.Status ? health.Changes
                : [.. health.Changes.Append(new ContainerHealthChange((health.Changes.LastOrDefault()?.Number ?? 0) + 1, after.Status, probe.End)).TakeLast(MaxLogEntries)],
        };
    }

    private async Task<ContainerHealthProbe> ProbeAsync(CancellationToken cancellationToken)
    {
        var start = DateTimeOffset.UtcNow;
        var timeout = _check.TimeoutOrDefault;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        GuestProcess? process = null;
        var output = new MemoryStream();
        try
        {
            process = await _exec(_command, limit.Token);
            await process.StandardInput.DisposeAsync();
            var gate = new Lock();
            async Task CollectAsync(Stream stream)
            {
                byte[] buffer = new byte[4096];
                int n;
                while ((n = await stream.ReadAsync(buffer, limit.Token)) > 0)
                    lock (gate) if (output.Length < MaxOutputBytes) output.Write(buffer, 0, (int)Math.Min(n, MaxOutputBytes - output.Length));
            }
            await Task.WhenAll(CollectAsync(process.StandardOutput), CollectAsync(process.StandardError));
            var status = await process.Exited.WaitAsync(limit.Token);
            return new ContainerHealthProbe(start, DateTimeOffset.UtcNow, status.ShellExitCode, Text(output));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (process is not null) try { await process.KillAsync("KILL", CancellationToken.None); } catch (Exception) { }
            return new ContainerHealthProbe(start, DateTimeOffset.UtcNow, -1, $"Health check exceeded timeout ({GoDuration(timeout)})");
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return new ContainerHealthProbe(start, DateTimeOffset.UtcNow, -1, e.Message);
        }
        catch (Exception)
        {
            return new ContainerHealthProbe(start, DateTimeOffset.UtcNow, -1, "the container stopped");
        }
        finally
        {
            if (process is not null) try { await process.DisposeAsync(); } catch (Exception) { }
        }
    }

    private static string Text(MemoryStream output) => Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);

    /// <summary>A duration as Go prints one (<c>30s</c>, <c>1m30s</c>, <c>500ms</c>), for Docker's messages.</summary>
    internal static string GoDuration(TimeSpan value)
    {
        if (value < TimeSpan.FromSeconds(1)) return $"{value.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}ms";
        var text = new StringBuilder();
        if (value.Hours + value.Days * 24 > 0) text.Append(CultureInfo.InvariantCulture, $"{(int)value.TotalHours}h");
        if (text.Length > 0 || value.Minutes > 0) text.Append(CultureInfo.InvariantCulture, $"{value.Minutes}m");
        double seconds = value.Seconds + value.Milliseconds / 1000.0;
        text.Append(seconds.ToString(CultureInfo.InvariantCulture)).Append('s');
        return text.ToString();
    }
}

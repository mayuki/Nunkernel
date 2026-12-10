namespace Nunkernel.Containers;

/// <summary>A process in a container (<c>docker exec</c>), on pipes.</summary>
public sealed class ContainerProcess : IAsyncDisposable
{
    private readonly Func<ValueTask>? _dispose;

    internal ContainerProcess(Stream standardInput, Stream standardOutput, Stream standardError, Task<ContainerExitStatus> exited, Func<ValueTask>? dispose)
    {
        StandardInput = standardInput;
        StandardOutput = standardOutput;
        StandardError = standardError;
        Exited = exited;
        _dispose = dispose;
    }

    internal static ContainerProcess FromGuest(GuestProcess process)
    {
        async Task<ContainerExitStatus> ExitedAsync()
        {
            var status = await process.Exited;
            return new ContainerExitStatus(status.ShellExitCode, status.Signal);
        }
        return new ContainerProcess(process.StandardInput, process.StandardOutput, process.StandardError, ExitedAsync(), process.DisposeAsync);
    }

    /// <summary>Its standard input: dispose it to close the process's.</summary>
    public Stream StandardInput { get; }

    public Stream StandardOutput { get; }

    public Stream StandardError { get; }

    /// <summary>Completes when it exits.</summary>
    public Task<ContainerExitStatus> Exited { get; }

    public ValueTask DisposeAsync() => _dispose?.Invoke() ?? ValueTask.CompletedTask;
}

/// <summary>An attachment to a container's main process (<c>docker attach</c>): its output goes to a handler until it exits.</summary>
public sealed class ContainerAttachment : IAsyncDisposable
{
    private readonly Func<ValueTask> _dispose;

    internal ContainerAttachment(Stream? standardInput, Task<ContainerExitStatus?> exited, Func<ValueTask> dispose)
    {
        StandardInput = standardInput;
        ExitedOrDetached = exited;
        _dispose = dispose;
    }

    /// <summary>The main process's standard input, when the container keeps it open and it was asked for.</summary>
    public Stream? StandardInput { get; }

    /// <summary>Completes when the main process exits (with its status), or with null when the attachment ends first.</summary>
    public Task<ContainerExitStatus?> ExitedOrDetached { get; }

    /// <summary>Detaches (the container goes on).</summary>
    public ValueTask DisposeAsync() => _dispose();
}

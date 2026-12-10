using System.ComponentModel;
using System.Diagnostics;

namespace Nunkernel;

/// <summary>Options for <see cref="HostCommandExtensions.FromProcess"/>: how a host program is run for a guest process.</summary>
public sealed record HostProcessOptions
{
    /// <summary>Arguments put before the guest's.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// The host directory the program runs in when the guest's working directory is not in a mount
    /// (<see cref="HostCommandContext.TryGetHostPath"/>). Null refuses such calls (exit 1, with a message).
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Changes to the environment the program gets, which is this process's: a null value removes a variable. The
    /// guest's environment is not passed: its PATH or HOME mean nothing on the host.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    /// <summary>Relay the guest's stdin to the program (on by default); false gives it an empty stdin.</summary>
    public bool RelayStandardInput { get; init; } = true;
}

/// <summary>Shortcuts for host commands of common shapes.</summary>
public static class HostCommandExtensions
{
    extension(HostCommand)
    {
        /// <summary>A host command with a synchronous handler (it runs on the thread pool).</summary>
        public static HostCommand Create(string nameOrPath, Func<HostCommandContext, HostCommandResult> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            return new(nameOrPath, context => ValueTask.FromResult(handler(context)));
        }

        /// <summary>Arguments in, text out: what <paramref name="handler"/> returns is written to stdout, and the exit code is 0; a throw is its message on stderr and exit 1.</summary>
        public static HostCommand FromText(string nameOrPath, Func<IReadOnlyList<string>, string> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            return new(nameOrPath, async context =>
            {
                await context.Out.WriteAsync(handler(context.Arguments)).ConfigureAwait(false);
                return HostCommandResult.Success;
            });
        }

        /// <summary>
        /// A host command that runs the host program <paramref name="fileName"/> for each guest process: with the
        /// options' arguments and then the guest's, in the host directory of the guest's working directory (through
        /// the machine's mounts; else <see cref="HostProcessOptions.WorkingDirectory"/>), with stdin, stdout and stderr
        /// relayed and its exit code passed back (one above 255 is 1). It is killed, with its children, when the
        /// guest process goes away. The guest chooses the arguments: this hands it a way to run that host program
        /// with any, so expose only programs that are safe so.
        /// </summary>
        public static HostCommand FromProcess(string nameOrPath, string fileName, HostProcessOptions? options = null)
        {
            ArgumentException.ThrowIfNullOrEmpty(fileName);
            var o = options ?? new HostProcessOptions();
            return new(nameOrPath, context => RunProcessAsync(context, fileName, o));
        }
    }

    extension(HostCommandTable table)
    {
        /// <summary>Adds the host command <c>new HostCommand(nameOrPath, handler)</c> (<see cref="HostCommandTable.AddAsync(HostCommand, CancellationToken)"/>).</summary>
        public Task AddAsync(string nameOrPath, HostCommandHandler handler, CancellationToken cancellationToken = default)
            => table.AddAsync(new HostCommand(nameOrPath, handler), cancellationToken);
    }

    private static async ValueTask<HostCommandResult> RunProcessAsync(HostCommandContext context, string fileName, HostProcessOptions options)
    {
        string? directory = context.TryGetHostPath(context.WorkingDirectory, out string? mapped, out _) && Directory.Exists(mapped) ? mapped : options.WorkingDirectory;
        if (directory is null)
        {
            await context.Error.WriteLineAsync($"{context.Name}: the working directory {context.WorkingDirectory} is not in a directory of the host (a mount)").ConfigureAwait(false);
            return 1;
        }
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in options.Arguments) info.ArgumentList.Add(a);
        foreach (string a in context.Arguments) info.ArgumentList.Add(a);
        foreach (var (name, value) in options.Environment ?? new Dictionary<string, string?>())
        {
            if (value is null) info.Environment.Remove(name);
            else info.Environment[name] = value;
        }

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            await context.Error.WriteLineAsync($"{context.Name}: cannot run {fileName}: {ex.Message}").ConfigureAwait(false);
            return 127;
        }
        using var stopInput = CancellationTokenSource.CreateLinkedTokenSource(context.Aborted);
        await using var kill = context.Aborted.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
        }).ConfigureAwait(false);

        var input = options.RelayStandardInput
            ? RelayAsync(context.StandardInput, process.StandardInput.BaseStream, closeTarget: true, stopInput.Token)
            : CloseAsync(process.StandardInput.BaseStream);
        var output = RelayAsync(process.StandardOutput.BaseStream, context.StandardOutput, closeTarget: false, CancellationToken.None);
        var error = RelayAsync(process.StandardError.BaseStream, context.StandardError, closeTarget: false, CancellationToken.None);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        await Task.WhenAll(output, error).ConfigureAwait(false);
        // The guest's stdin is left where the program left it: a read still waiting for the guest is dropped
        await stopInput.CancelAsync().ConfigureAwait(false);
        await input.ConfigureAwait(false);
        int code = process.ExitCode;
        return code is >= 0 and <= 255 ? code : 1;
    }

    private static async Task RelayAsync(Stream from, Stream to, bool closeTarget, CancellationToken cancellationToken)
    {
        var buffer = new byte[Kwtty.MaxCommandWrite];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                await to.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // one side is gone: the program exited, or the guest process did
        }
        finally
        {
            if (closeTarget) await CloseAsync(to).ConfigureAwait(false);
        }
    }

    private static async Task CloseAsync(Stream stream)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // the program closed its stdin already
        }
    }
}

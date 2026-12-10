using System.Buffers.Binary;
using System.Text;
using Nunkernel.Devices;

namespace Nunkernel;

/// <summary>
/// One guest process running a host command: one connection to vsock port 1020 from the guest's kwcmd (upstream
/// js/core/commands.ts, serve). The guest sends ARG, ENV and START; the host looks the command up, runs its handler
/// with a <see cref="HostCommandContext"/>, and ends with EXIT (or refuses with ERROR).
/// </summary>
internal static class HostCommandSession
{
    /// <summary>How long a guest may take to send its arguments, environment and START.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The most ARG and ENV bytes before START (Linux's own limit for argv and envp is lower).</summary>
    private const int MaxPreamble = 8 << 20;

    public static async Task RunAsync(VsockConnection connection, Func<string, HostCommand?> lookup, LinuxMachine? machine,
        Func<IReadOnlyList<GuestMount>> mounts, Action<string>? log)
    {
        var reader = new Kwtty.FrameReader(connection);
        List<string> argv = [];
        Dictionary<string, string> environment = new(StringComparer.Ordinal);
        byte[]? start = null;
        long received = 0;
        using (var timeout = new CancellationTokenSource(StartTimeout))
        {
            try
            {
                while (await reader.ReadFrameAsync(timeout.Token).ConfigureAwait(false) is { } f)
                {
                    received += 4 + f.Payload.Length;
                    if (received > MaxPreamble) break;
                    if (f.Type == Kwtty.Arg) argv.Add(HostCommandRules.Decode(f.Payload));
                    else if (f.Type == Kwtty.Env)
                    {
                        string pair = HostCommandRules.Decode(f.Payload);
                        int eq = pair.IndexOf('=');
                        if (eq > 0) environment[pair[..eq]] = pair[(eq + 1)..];
                    }
                    else if (f.Type == Kwtty.Start)
                    {
                        start = f.Payload;
                        break;
                    }
                    else if ((f.Flags & Kwtty.FlagCritical) != 0) break;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or VsockException)
            {
                // too slow, or gone: reset below
            }
        }
        if (start is null || start.Length < Kwtty.StartSize || argv.Count == 0)
        {
            connection.Reset();
            return;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(start) < 1)
        {
            await RefuseAsync(connection, "kwcmd speaks no protocol version of this host").ConfigureAwait(false);
            return;
        }
        // kwcmd prints "NAME: MESSAGE" and exits with 127
        if (lookup(argv[0]) is not { } command)
        {
            await RefuseAsync(connection, "the host does not provide this command").ConfigureAwait(false);
            return;
        }

        var context = new HostCommandContext(connection, reader, machine, mounts, argv, environment, start);
        HostCommandResult result;
        try
        {
            // On the thread pool: a handler that blocks before its first await holds no thread of the session's
            result = await Task.Run(async () => await command.Handler(context).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception ex) when (context.IsGone)
        {
            // Gone first (Aborted, or a write that failed): nothing to tell it
            result = 1;
            if (ex is not (OperationCanceledException or IOException)) log?.Invoke($"[host] command {context.Name} failed after its guest process was gone: {ex}");
        }
        catch (Exception ex)
        {
            result = 1;
            log?.Invoke($"[host] command {context.Name} failed: {ex}");
            try
            {
                await context.WriteAsync(Kwtty.Stderr, Encoding.UTF8.GetBytes($"{context.Name}: {ex.Message}\n"), CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // gone meanwhile
            }
        }
        await context.CompleteAsync(result).ConfigureAwait(false);
    }

    private static async Task RefuseAsync(VsockConnection connection, string message)
    {
        try
        {
            await connection.WriteAsync(Kwtty.EncodeFrame(Kwtty.Error, Encoding.UTF8.GetBytes(message))).ConfigureAwait(false);
        }
        catch (VsockException)
        {
            // gone
        }
        connection.Close();
    }
}

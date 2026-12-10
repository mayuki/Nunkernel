using System.Text;

namespace Nunkernel;

/// <summary>
/// A method of the host that the guest runs as a program (<see cref="HostCommand"/>): called once per guest process
/// that runs it, with the process's arguments, environment, working directory and stdio
/// (<see cref="HostCommandContext"/>). What it returns is how the process ends.
/// </summary>
public delegate ValueTask<HostCommandResult> HostCommandHandler(HostCommandContext context);

/// <summary>
/// A host command: a program of the guest whose code is a method of the host. The guest runs it by its
/// <see cref="Name"/> (<c>/run/kw/bin/NAME</c>, first on the PATH of kwtty's sessions and login shells) and at each of
/// its <see cref="Paths"/>; the guest's kwbox (kwcmd) relays the process to the host over vsock port 1020, where
/// <see cref="Handler"/> runs. See <see cref="LinuxMachineOptions.Commands"/> and <see cref="LinuxMachine.Commands"/>.
/// </summary>
public sealed record HostCommand
{
    /// <param name="nameOrPath">
    /// A name ("myapp": <c>/run/kw/bin/myapp</c>), or an absolute guest path ("/usr/local/bin/myapp": the name is its
    /// file name, and the path is the first of <see cref="Paths"/>).
    /// </param>
    /// <param name="handler">The method that runs for each guest process.</param>
    /// <exception cref="ArgumentException">The name or the path breaks the rules (see <see cref="Name"/> and <see cref="Paths"/>).</exception>
    public HostCommand(string nameOrPath, HostCommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(nameOrPath);
        ArgumentNullException.ThrowIfNull(handler);
        if (nameOrPath.StartsWith('/'))
        {
            HostCommandRules.ThrowIfBadPath(nameOrPath, nameof(nameOrPath));
            Name = HostCommandRules.FileName(nameOrPath);
            Paths = [nameOrPath];
        }
        else
        {
            HostCommandRules.ThrowIfBadName(nameOrPath, nameof(nameOrPath));
            Name = nameOrPath;
        }
        Handler = handler;
    }

    /// <summary>
    /// The name the guest runs it by: <c>/run/kw/bin/NAME</c>, and the file name of each of <see cref="Paths"/> (kwcmd
    /// sends the file name of what was run). 1 to 64 letters, digits, ".", "_", "+" or "-", not starting with "." or
    /// "-", and not "kwcmd" or "kwbox". Unique per machine; it may be that of a guest program, which it then shadows
    /// wherever <c>/run/kw/bin</c> comes first on PATH.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Absolute guest paths that run it too, each ending in <see cref="Name"/>: normalized, without "." or "..", not
    /// under /proc, /sys, /dev or /run/kw. Default: the constructor's path, if it was given one. For processes without
    /// <c>/run/kw/bin</c> on PATH (services, a program that runs another by its path) and for fixed locations.
    /// </summary>
    /// <exception cref="ArgumentException">A path breaks the rules, or its file name is not <see cref="Name"/>.</exception>
    public IReadOnlyList<string> Paths
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            List<string> paths = [];
            foreach (string path in value)
            {
                HostCommandRules.ThrowIfBadPath(path, nameof(Paths));
                if (HostCommandRules.FileName(path) != Name)
                    throw new ArgumentException($"host command {Name}: the path {path} does not end in its name (kwcmd runs the command named by the file name)", nameof(Paths));
                if (!paths.Contains(path)) paths.Add(path);
            }
            field = paths.AsReadOnly();
        }
    } = [];

    /// <summary>The method that runs for each guest process that runs the command.</summary>
    public HostCommandHandler Handler { get; }

    /// <summary>
    /// A path added while the machine runs that holds a regular file is taken over (kwbox bind-mounted over the file
    /// until the command is removed or the machine stops; the file itself is left unchanged) instead of refused. A
    /// path that holds a symlink, a directory or anything else is refused even so. Paths given at boot shadow what
    /// the distro has there either way (they are links in the initramfs's layer above the distro's root).
    /// </summary>
    public bool ReplaceExisting { get; init; }

    /// <summary>Equal when the name, the paths, the handler and <see cref="ReplaceExisting"/> are.</summary>
    public bool Equals(HostCommand? other)
        => other is not null && Name == other.Name && Handler == other.Handler && ReplaceExisting == other.ReplaceExisting
            && Paths.SequenceEqual(other.Paths);

    public override int GetHashCode() => HashCode.Combine(Name, Handler, ReplaceExisting, Paths.Count);

    public override string ToString() => Paths.Count == 0 ? Name : $"{Name} ({string.Join(", ", Paths)})";
}

/// <summary>How the guest process of a host command ends: an exit code (0 to 255), or a signal it dies by.</summary>
public readonly record struct HostCommandResult
{
    private HostCommandResult(int exitCode, string? signal)
    {
        ExitCode = exitCode;
        Signal = signal;
    }

    /// <summary>The exit code (0 when it dies by a signal).</summary>
    public int ExitCode { get; }

    /// <summary>The signal it dies by, as kwtty names them ("TERM", "KILL", ...: without SIG), or null.</summary>
    public string? Signal { get; }

    /// <summary>Exit code 0.</summary>
    public static HostCommandResult Success => default;

    /// <summary>The process exits with <paramref name="exitCode"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not 0 to 255.</exception>
    public static HostCommandResult Exit(int exitCode)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(exitCode);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(exitCode, 255);
        return new(exitCode, null);
    }

    /// <summary>The process dies by <paramref name="signal"/> ("TERM" or "SIGTERM"): its parent sees 128 + its number.</summary>
    /// <exception cref="ArgumentException">Not a signal kwcmd knows.</exception>
    public static HostCommandResult Killed(string signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        string name = signal.StartsWith("SIG", StringComparison.Ordinal) ? signal[3..] : signal;
        // kwcmd's signals are kwtty's, less STKFLT (upstream's TTY_SIGNALS)
        if (Array.IndexOf(Kwtty.SignalNames, name) <= 0 || name == "STKFLT") throw new ArgumentException($"unknown signal {signal}", nameof(signal));
        return new(0, name);
    }

    /// <summary><c>return 2;</c> in a handler: <see cref="Exit"/>.</summary>
    public static implicit operator HostCommandResult(int exitCode) => Exit(exitCode);

    public override string ToString() => Signal is null ? $"exit {ExitCode}" : $"SIG{Signal}";
}

/// <summary>The terminal state of a host command's guest process when it started.</summary>
/// <param name="Input">Its stdin is a terminal.</param>
/// <param name="Output">Its stdout is a terminal.</param>
/// <param name="Error">Its stderr is a terminal.</param>
/// <param name="Columns">The terminal's width (0 when none of the three is one).</param>
/// <param name="Rows">The terminal's height (0 when none of the three is one).</param>
public readonly record struct HostCommandTerminal(bool Input, bool Output, bool Error, int Columns, int Rows);

/// <summary>A host command could not be added, removed or put into the guest.</summary>
public sealed class HostCommandException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>
    /// ENODEV (no vsock device), ENOENT (the guest has no kwbox), EEXIST (a path holds something else), ETIMEDOUT (no
    /// answer from the guest's kwtty), ECONNABORTED (the machine stopped), EADDRINUSE (vsock port 1020 is taken) or
    /// EREMOTE (the guest's error).
    /// </summary>
    public string Code { get; } = code;
}

/// <summary>The rules for names and paths of host commands (upstream's checkCommandName, and this host's for paths).</summary>
internal static class HostCommandRules
{
    private static readonly string[] s_forbiddenRoots = ["/proc", "/sys", "/dev", "/run/kw"];

    /// <summary>Why <paramref name="name"/> cannot be a command's name, or null.</summary>
    public static string? NameError(string name)
    {
        static bool Valid(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-';
        bool ok = name.Length is >= 1 and <= 64 && (char.IsAsciiLetterOrDigit(name[0]) || name[0] is '_' or '+') && name.All(Valid)
            && name is not ("kwcmd" or "kwbox");
        return ok ? null : $"command name \"{name}\": 1 to 64 letters, digits, \".\", \"_\", \"+\" or \"-\", not starting with \".\" or \"-\", and not \"kwcmd\" or \"kwbox\"";
    }

    /// <summary>Why <paramref name="path"/> cannot be a command's path, or null.</summary>
    public static string? PathError(string path)
    {
        if (path.Length is < 2 or > 4095 || path[0] != '/') return $"command path \"{path}\": an absolute guest path is needed";
        if (path.Any(c => c < ' ' || c == '\x7F')) return $"command path \"{path}\": control characters are not allowed";
        if (path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal) || path.Contains("/./", StringComparison.Ordinal)
            || path.Contains("/../", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal) || path.EndsWith("/.", StringComparison.Ordinal))
            return $"command path \"{path}\": it must be normalized (no empty, \".\" or \"..\" components, no trailing \"/\")";
        foreach (string root in s_forbiddenRoots)
        {
            if (path == root || path.StartsWith(root + "/", StringComparison.Ordinal))
                return $"command path \"{path}\": paths under {root} are not allowed";
        }
        return NameError(FileName(path)) is { } error ? $"command path \"{path}\": its file name is the command's name: {error}" : null;
    }

    public static void ThrowIfBadName(string name, string parameter)
    {
        if (NameError(name) is { } error) throw new ArgumentException(error, parameter);
    }

    public static void ThrowIfBadPath(string path, string parameter)
    {
        if (PathError(path) is { } error) throw new ArgumentException(error, parameter);
    }

    public static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>A guest's bytes as text: UTF-8, invalid sequences replaced.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);
}

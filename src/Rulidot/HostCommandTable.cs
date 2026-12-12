using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Rulidot.Devices;
using Rulidot.Host;

namespace Rulidot;

/// <summary>
/// The host commands of a machine (<see cref="LinuxMachine.Commands"/>): the table the guest's kwcmd sessions are
/// served from, and what the guest has of it, its names in /run/kw/bin and its paths. Changes to the table take effect
/// at once on the host; <see cref="AddAsync"/> and <see cref="RemoveAsync"/> complete once the guest has them too.
/// </summary>
public sealed class HostCommandTable : IReadOnlyCollection<HostCommand>
{
    /// <summary>The most guest processes served at once; a connection beyond them waits for one to end.</summary>
    internal const int MaxSessions = 256;
    internal static readonly TimeSpan BootTimeout = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan GuestTimeout = TimeSpan.FromSeconds(30);
    internal const string Kwbox = "/usr/bin/kwbox";

    // Syncs /run/kw/bin ($1: the names, separated by spaces), then works on the paths: triples of an operation, a
    // name and a path. "link" makes PATH -> /run/kw/bin/NAME where nothing is, "bind" also takes over a regular file
    // (kwbox bind-mounted over it); both accept what already runs the command and print what PATH is: linked (a link
    // into /run/kw/bin), boot (a link to kwbox, from the initramfs), bound, exists (something else: refused) or failed.
    // "unlink" and "unbind" undo them, and only them.
    internal static readonly string Script = """
        set -f
        /usr/bin/kwbox cmd sync $1 || exit
        shift
        k=/usr/bin/kwbox
        while [ $# -ge 3 ]; do
          op=$1 n=$2 p=$3
          shift 3
          t=/run/kw/bin/$n
          l=
          if [ -L "$p" ]; then l=$(readlink "$p"); fi
          case $op in
          link|bind)
            if [ "$l" = "$t" ]; then echo "linked $p"
            elif [ "$l" = "$k" ]; then echo "boot $p"
            elif [ -n "$l" ]; then echo "exists $p"
            elif [ -e "$p" ] && [ "$p" -ef "$k" ]; then echo "bound $p"
            elif [ -e "$p" ] && { [ "$op" = link ] || [ ! -f "$p" ]; }; then echo "exists $p"
            elif [ -e "$p" ]; then
              if mount --bind "$k" "$p"; then echo "bound $p"; else echo "failed $p"; fi
            elif mkdir -p "${p%/*}/" && ln -s "$t" "$p"; then echo "linked $p"
            else echo "failed $p"; fi;;
          unlink)
            if [ "$l" = "$t" ]; then rm -f "$p"; fi;;
          unbind)
            if [ -z "$l" ] && [ -e "$p" ] && [ "$p" -ef "$k" ]; then umount -l "$p"; fi;;
          esac
        done
        exit 0
        """.ReplaceLineEndings("\n");

    private readonly LinuxMachine? _machine;
    private readonly VsockHost? _vsock;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HostCommand> _commands = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _guestLock = new(1, 1);
    private readonly SemaphoreSlim _sessions = new(MaxSessions, MaxSessions);
    private readonly HashSet<Task> _running = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private VsockListener? _listener;
    private bool _started, _down;

    // What the guest has: the names in /run/kw/bin (null: not known), the paths that run a command, and whether the
    // paths of the table were checked in the guest since the start
    private HashSet<string>? _guestNames;
    private readonly Dictionary<string, (string Name, CommandPathKind Kind)> _guestPaths = new(StringComparer.Ordinal);
    private bool _verified;

    internal HostCommandTable(LinuxMachine? machine, VsockHost? vsock, Action<string>? log)
    {
        _machine = machine;
        _vsock = vsock;
        _log = log;
        _ = _ready.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Completes once the guest has the commands it started with (<see cref="LinuxMachineOptions.Commands"/>, and
    /// those added before the start): their names in /run/kw/bin and their paths. Faults with the
    /// <see cref="HostCommandException"/> of what failed (the calls that waited for it then throw it too, and the
    /// machine runs on), or ECONNABORTED once the machine stopped. <see cref="LinuxMachine.SpawnAsync"/>,
    /// <see cref="LinuxMachine.ExecuteAsync"/> and <see cref="LinuxMachine.ConnectGuestAsync"/> wait for it.
    /// </summary>
    public Task Ready => _ready.Task;

    public int Count
    {
        get { lock (_lock) return _commands.Count; }
    }

    public IEnumerator<HostCommand> GetEnumerator()
    {
        HostCommand[] commands;
        lock (_lock) commands = [.. _commands.Values];
        return ((IEnumerable<HostCommand>)commands).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The command named <paramref name="name"/>.</summary>
    public bool TryGet(string name, [NotNullWhen(true)] out HostCommand? command)
    {
        lock (_lock) return _commands.TryGetValue(name, out command);
    }

    /// <summary>
    /// Adds a command, or replaces the one of its name. Calls from the guest that come after this returned are
    /// served by it; calls already running keep the handler they started with. Completes once the guest has its name
    /// and paths: at once when only the handler changed, or when the machine has not started (the start puts it in;
    /// its paths are then made at run time, not at boot).
    /// </summary>
    /// <exception cref="HostCommandException">
    /// EEXIST (a path holds something else; see <see cref="HostCommand.ReplaceExisting"/>), ENODEV (no vsock device),
    /// ENOENT (the guest has no kwbox), ETIMEDOUT, ECONNABORTED (the machine stopped), EADDRINUSE or EREMOTE. The table
    /// is then as it was before.
    /// </exception>
    public async Task AddAsync(HostCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        HostCommand? had;
        bool apply;
        lock (_lock)
        {
            ThrowIfUnusable();
            _commands.TryGetValue(command.Name, out had);
            if (command.Equals(had)) return;
            _commands[command.Name] = command;
            apply = _started;
        }
        try
        {
            Listen();
        }
        catch
        {
            Restore(command, had);
            throw;
        }
        if (!apply || had is not null && had.ReplaceExisting == command.ReplaceExisting && had.Paths.SequenceEqual(command.Paths)) return;

        List<Problem> problems;
        try
        {
            problems = await ReconcileAsync(GuestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Restore(command, had);
            throw;
        }
        if (problems.FirstOrDefault(p => p.Name == command.Name && command.Paths.Contains(p.Path)) is { } problem)
        {
            // Back to the table before it, and the guest with it (the command's other paths are made already)
            Restore(command, had);
            try
            {
                await ReconcileAsync(GuestTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (HostCommandException ex)
            {
                _log?.Invoke($"[host] host commands: undoing {command.Name}: {ex.Message}");
            }
            throw problem.ToException();
        }
    }

    /// <summary>
    /// Removes a command: its name leaves /run/kw/bin, and its paths made while the machine ran are removed (a path in
    /// the initramfs stays, and answers that the host does not provide the command). Calls already running go on.
    /// </summary>
    /// <returns>False if there was no such command.</returns>
    /// <exception cref="HostCommandException">The guest could not be updated (ETIMEDOUT, ECONNABORTED, EREMOTE); the command is removed from the table all the same.</exception>
    public async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        bool apply;
        lock (_lock)
        {
            if (!_commands.Remove(name)) return false;
            apply = _started && !_down;
        }
        if (apply) await ReconcileAsync(GuestTimeout, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void Restore(HostCommand command, HostCommand? had)
    {
        lock (_lock)
        {
            if (!_commands.TryGetValue(command.Name, out var current) || !ReferenceEquals(current, command)) return;
            if (had is null) _commands.Remove(command.Name);
            else _commands[command.Name] = had;
        }
    }

    private void ThrowIfUnusable()
    {
        if (_down) throw new HostCommandException("ECONNABORTED", "host commands: the machine stopped");
        if (_vsock is null) throw new HostCommandException("ENODEV", "host commands need the vsock device (LinuxMachineOptions.EnableVsock), which this machine has not");
    }

    // ---- The machine's side ----

    /// <summary>The commands of the options, and with a restore what the snapshot's guest had of its own. Before the kernel runs.</summary>
    internal void Initialize(IReadOnlyList<HostCommand> commands, VsockSnapshot? restored)
    {
        lock (_lock)
        {
            foreach (var command in commands)
            {
                ArgumentNullException.ThrowIfNull(command, nameof(commands));
                if (!_commands.TryAdd(command.Name, command)) throw new ArgumentException($"two host commands are named {command.Name}", nameof(commands));
            }
            if (_commands.Count > 0) ThrowIfUnusable();
            if (restored is { Commands.Count: > 0 })
            {
                _guestNames = [.. restored.Commands.Select(c => c.Name)];
                foreach (var c in restored.Commands)
                {
                    foreach (var p in c.Paths) _guestPaths[p.Path] = (c.Name, p.Kind);
                }
            }
        }
        // Up before the kernel runs: a guest process that runs a command at any point is served
        if (commands.Count > 0) Listen();
    }

    /// <summary>The kernel runs: the guest gets the table (and a restored guest loses what the snapshot had beyond it).</summary>
    internal void OnStarted()
    {
        bool work;
        lock (_lock)
        {
            if (_down || _started) return;
            _started = true;
            work = _commands.Count > 0 || _guestNames is not null || _guestPaths.Count > 0;
        }
        if (!work)
        {
            _ready.TrySetResult();
            return;
        }
        _ = BootAsync();
    }

    private async Task BootAsync()
    {
        try
        {
            var problems = await ReconcileAsync(BootTimeout, CancellationToken.None).ConfigureAwait(false);
            foreach (var p in problems) _log?.Invoke($"[host] host commands: {p.Message}");
            if (problems.Count > 0) throw problems[0].ToException();
            _ready.TrySetResult();
        }
        catch (Exception ex)
        {
            bool down;
            lock (_lock) down = _down;
            if (!down && ex is HostCommandException { Code: not "EEXIST" }) _log?.Invoke($"[host] {ex.Message}");
            _ready.TrySetException(ex is HostCommandException ? ex : new HostCommandException("EREMOTE", $"host commands: {ex.Message}", ex));
        }
    }

    /// <summary>For <see cref="LinuxMachine.SpawnAsync"/> and the like: waits for <see cref="Ready"/> while it is pending, and throws what it failed with.</summary>
    internal async ValueTask WaitReadyAsync(CancellationToken cancellationToken)
    {
        var ready = _ready.Task;
        if (ready.IsCompleted) return;
        try
        {
            await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HostCommandException ex) when (ex.Code == "ECONNABORTED")
        {
            // The machine stopped: the call fails as it would have
        }
    }

    /// <summary>The machine ended: no more sessions; running handlers see Aborted (their connections are gone).</summary>
    internal void Shutdown()
    {
        VsockListener? listener;
        lock (_lock)
        {
            if (_down) return;
            _down = true;
            listener = _listener;
        }
        listener?.Close();
        _ready.TrySetException(new HostCommandException("ECONNABORTED", "host commands: the machine stopped"));
    }

    /// <summary>Waits for running handlers, at most <paramref name="timeout"/>.</summary>
    internal async Task DrainAsync(TimeSpan timeout)
    {
        Task[] running;
        lock (_lock) running = [.. _running];
        if (running.Length == 0) return;
        try
        {
            await Task.WhenAll(running).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log?.Invoke($"[host] host commands: {running.Count(t => !t.IsCompleted)} handlers still running after the machine stopped; not waiting for them");
        }
    }

    /// <summary>What the guest has, for a snapshot.</summary>
    internal IReadOnlyList<CommandSnapshot> Save()
    {
        lock (_lock)
        {
            var names = new SortedSet<string>(_guestNames ?? (IEnumerable<string>)_commands.Keys, StringComparer.Ordinal);
            foreach (var (_, (name, _)) in _guestPaths) names.Add(name);
            return [.. names.Select(name => new CommandSnapshot(name)
            {
                Paths = [.. _guestPaths.Where(p => p.Value.Name == name).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new CommandPathSnapshot(p.Key, p.Value.Kind))],
            })];
        }
    }

    // ---- Sessions ----

    private void Listen()
    {
        VsockListener listener;
        lock (_lock)
        {
            ThrowIfUnusable();
            if (_listener is not null) return;
            try
            {
                listener = _listener = _vsock!.Listen(Kwtty.CommandPort);
            }
            catch (VsockException ex)
            {
                throw new HostCommandException(ex.Code == "ECONNABORTED" ? "ECONNABORTED" : "EADDRINUSE",
                    $"host commands cannot be served on vsock port {Kwtty.CommandPort}: {ex.Message}", ex);
            }
        }
        _ = AcceptAsync(listener);
    }

    private async Task AcceptAsync(VsockListener listener)
    {
        while (true)
        {
            await _sessions.WaitAsync().ConfigureAwait(false);
            VsockConnection? connection;
            try
            {
                connection = await listener.AcceptAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                connection = null;
            }
            if (connection is null)
            {
                _sessions.Release();
                return;
            }
            var session = ServeAsync(connection);
            lock (_lock)
            {
                if (!session.IsCompleted) _running.Add(session);
            }
            _ = session.ContinueWith(t =>
            {
                lock (_lock) _running.Remove(t);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task ServeAsync(VsockConnection connection)
    {
        await Task.Yield(); // the accept loop goes on
        try
        {
            await HostCommandSession.RunAsync(connection, Lookup, _machine, Mounts, _log).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[host] host command session: {ex}");
            connection.Reset();
        }
        finally
        {
            _sessions.Release();
        }
    }

    private HostCommand? Lookup(string name)
    {
        lock (_lock) return _commands.GetValueOrDefault(name);
    }

    private IReadOnlyList<GuestMount> Mounts() => _machine?.Mounts ?? [];

    // ---- The guest's side ----

    private sealed record Problem(string Name, string Path, string Code, string Message)
    {
        public HostCommandException ToException() => new(Code, Message);
    }

    /// <summary>
    /// Makes the guest match the table: /run/kw/bin synced, the paths of the table made (all of them checked the first
    /// time), those of commands that are gone removed. Serialized; the table is read when it starts, so changes made
    /// meanwhile are folded into the next. Returns the paths that could not be made.
    /// </summary>
    private async Task<List<Problem>> ReconcileAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _guestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            HostCommand[] commands;
            Dictionary<string, (string Name, CommandPathKind Kind)> guestPaths;
            HashSet<string>? guestNames;
            bool verified;
            lock (_lock)
            {
                if (_down) throw new HostCommandException("ECONNABORTED", "host commands: the machine stopped");
                commands = [.. _commands.Values];
                guestPaths = new(_guestPaths, StringComparer.Ordinal);
                guestNames = _guestNames;
                verified = _verified;
            }
            string[] names = [.. commands.Select(c => c.Name).Order(StringComparer.Ordinal)];
            Dictionary<string, HostCommand> wanted = new(StringComparer.Ordinal);
            foreach (var c in commands)
            {
                foreach (string p in c.Paths) wanted[p] = c;
            }
            List<string> ops = [];
            List<string> removed = [];
            foreach (var (path, (name, kind)) in guestPaths)
            {
                if (wanted.ContainsKey(path) || kind == CommandPathKind.Boot) continue;
                ops.AddRange([kind == CommandPathKind.Bind ? "unbind" : "unlink", name, path]);
                removed.Add(path);
            }
            List<(string Path, string Name)> made = [];
            foreach (var (path, c) in wanted)
            {
                if (verified && guestPaths.ContainsKey(path)) continue;
                ops.AddRange([c.ReplaceExisting ? "bind" : "link", c.Name, path]);
                made.Add((path, c.Name));
            }
            // Names restored from a snapshot are what the table had when the guest's were not known (a snapshot
            // before the first sync, or after a failed one): sync at least once before trusting them
            if (verified && guestNames is not null && guestNames.SetEquals(names) && ops.Count == 0)
            {
                lock (_lock) _verified = true;
                return [];
            }

            GuestExecResult r;
            try
            {
                r = ops.Count == 0
                    ? await RunAsync(Kwbox, ["cmd", "sync", .. names], timeout, verified, cancellationToken).ConfigureAwait(false)
                    : await RunAsync("/bin/sh", ["-c", Script, "sh", string.Join(' ', names), .. ops], timeout, verified, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // What the guest has is not known now: the next time, everything is synced and checked again
                lock (_lock)
                {
                    _guestNames = null;
                    _verified = false;
                }
                throw;
            }

            Dictionary<string, string> status = new(StringComparer.Ordinal);
            foreach (string line in r.StandardOutput.Split('\n'))
            {
                int space = line.IndexOf(' ');
                if (space > 0) status[line[(space + 1)..]] = line[..space];
            }
            string detail = LastLine(r.StandardError);
            List<Problem> problems = [];
            lock (_lock)
            {
                _guestNames = [.. names];
                _verified = true;
                foreach (string path in removed) _guestPaths.Remove(path);
                foreach (var (path, name) in made)
                {
                    switch (status.GetValueOrDefault(path))
                    {
                        case "linked":
                            _guestPaths[path] = (name, CommandPathKind.Link);
                            break;
                        case "boot":
                            _guestPaths[path] = (name, CommandPathKind.Boot);
                            break;
                        case "bound":
                            _guestPaths[path] = (name, CommandPathKind.Bind);
                            break;
                        case "exists":
                            _guestPaths.Remove(path);
                            problems.Add(new(name, path, "EEXIST", $"host command {name}: {path} holds something else in the guest"
                                + (wanted[path].ReplaceExisting ? " (only a regular file is taken over)" : " (HostCommand.ReplaceExisting takes over a regular file)")));
                            break;
                        default:
                            _guestPaths.Remove(path);
                            problems.Add(new(name, path, "EREMOTE", $"host command {name}: {path} could not be made in the guest{(detail.Length > 0 ? $": {detail}" : "")}"));
                            break;
                    }
                }
            }
            return problems;
        }
        finally
        {
            _guestLock.Release();
        }
    }

    /// <summary>Runs a program as root in the guest (not waiting for <see cref="Ready"/>), with upstream's errors.</summary>
    private async Task<GuestExecResult> RunAsync(string file, string[] args, TimeSpan timeout, bool booted, CancellationToken cancellationToken)
    {
        var machine = _machine ?? throw new HostCommandException("ENODEV", "host commands: no machine");
        var options = new GuestProcessOptions
        {
            User = "root",
            Timeout = timeout,
            // The first time, the guest may still be booting
            ConnectTimeout = booted ? timeout : BootTimeout,
        };
        GuestExecResult r;
        try
        {
            r = await machine.ExecuteCoreAsync(file, args, options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool down;
            lock (_lock) down = _down;
            string code = ex is GuestProcessException g ? g.Code : ex is TimeoutException ? "ETIMEDOUT" : "";
            if (down || code is "ECONNABORTED" or "ECONNRESET" || ex is InvalidOperationException)
                throw new HostCommandException("ECONNABORTED", "host commands: the machine stopped", ex);
            if (code == "ETIMEDOUT")
                throw new HostCommandException("ETIMEDOUT", ex is TimeoutException ? $"host commands: {ex.Message}"
                    : $"host commands: no answer from the guest's kwtty within {options.ConnectTimeout.TotalSeconds:F0} s (an image without kwtty, or still booting?)", ex);
            if (code == "EREMOTE" && ex.Message.Contains($"exec {file}: No such file", StringComparison.Ordinal))
                throw new HostCommandException("ENOENT", $"host commands: the guest has no {file}{(file == Kwbox ? " (a base from before kwbox)" : "")}", ex);
            throw new HostCommandException("EREMOTE", $"host commands: {ex.Message}", ex);
        }
        if (r.ExitCode != 0)
        {
            string text = LastLine(r.StandardError.Length > 0 ? r.StandardError : r.StandardOutput);
            if (text.StartsWith("kwcmd: ", StringComparison.Ordinal)) text = text["kwcmd: ".Length..];
            if (text.EndsWith(')') && text.LastIndexOf(" (errno ", StringComparison.Ordinal) is var errno and > 0) text = text[..errno];
            if (text.Contains("kwbox: not found", StringComparison.Ordinal) || text.Contains("kwbox: No such file", StringComparison.Ordinal))
                throw new HostCommandException("ENOENT", $"host commands: the guest has no {Kwbox} (a base from before kwbox)");
            throw new HostCommandException("EREMOTE", $"host commands: {(text.Length > 0 ? text : $"{Path.GetFileName(file)} exited with {r.ExitCode?.ToString() ?? $"signal {r.Status.Signal}"}")}");
        }
        return r;
    }

    private static string LastLine(string text) => text.Trim().Split('\n')[^1].Trim();

    // ---- Boot links ----

    /// <summary>
    /// An archive to append to <paramref name="initramfs"/> with a symlink to kwbox at each path of
    /// <paramref name="commands"/> that can have one at boot, or null when none can: in the base shell's root (the
    /// initramfs itself: the directories on the way are made), or in the kw layer above a distro's root, where only
    /// directories the layer has already are used (a directory of its own would hide what the distro has at its
    /// path, such as /bin -> usr/bin). The others are made at run time, by the first sync.
    /// </summary>
    internal static byte[]? BuildBootLinks(ReadOnlySpan<byte> initramfs, IEnumerable<HostCommand> commands, bool baseRoot, out List<string> linked)
    {
        var entries = InitramfsArchive.ReadEntries(initramfs);
        var archive = new InitramfsArchive();
        HashSet<string> directories = new(StringComparer.Ordinal);
        linked = [];
        foreach (string path in commands.SelectMany(c => c.Paths).Distinct(StringComparer.Ordinal))
        {
            string relative = path[1..];
            string parent = relative.Contains('/') ? relative[..relative.LastIndexOf('/')] : "";
            if (baseRoot)
            {
                if (!Directories(parent, out var missing)) continue;
                foreach (string d in missing)
                {
                    if (directories.Add(d)) archive.AddDirectory(d);
                }
                archive.AddSymlink(relative, Kwbox);
            }
            else
            {
                string layer = parent.Length == 0 ? "kw/layer" : $"kw/layer/{parent}";
                if (!entries.TryGetValue(layer, out int mode) || !InitramfsArchive.IsDirectory(mode)) continue;
                archive.AddSymlink($"kw/layer/{relative}", Kwbox);
            }
            linked.Add(path);
        }
        return linked.Count == 0 ? null : archive.ToArray();

        // The directories on the way that the initramfs lacks; false if something else is on the way
        bool Directories(string parent, out List<string> missing)
        {
            missing = [];
            if (parent.Length == 0) return true;
            string at = "";
            foreach (string part in parent.Split('/'))
            {
                at = at.Length == 0 ? part : $"{at}/{part}";
                if (entries.TryGetValue(at, out int mode))
                {
                    if (!InitramfsArchive.IsDirectory(mode)) return false;
                }
                else missing.Add(at);
            }
            return true;
        }
    }
}

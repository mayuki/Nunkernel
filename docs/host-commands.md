# Host commands: C# methods as guest programs

This document is the design, and the record of its implementation, for exposing methods of the C# host to the Linux guest as programs: the guest runs
`/bin/myapp a b` (or `myapp a b` from `PATH`) as it runs any program, and a method of the host is called with its
arguments, environment, working directory, stdin, stdout and stderr; what the method returns is the program's exit
status. Upstream calls these *host commands* (`createKernel({ commands })`, `commands.ts`), and so does this
document; a host command is a *managed executable* from the guest's point of view.

It is built (milestones 1 to 4): `HostCommand`, `LinuxMachineOptions.Commands`, `LinuxMachine.Commands`
(`HostCommandTable`) and the CLI's `--command`. [As built](#as-built) lists where the implementation departs from
the design or adds to it. What is marked *verified* was first run in this repository's guest with a throwaway host
side of the protocol, `eng/host-commands-spike.cs` (see [Reproducing](#reproducing)); the integration tests
(`tests/Nunkernel.Test/HostCommandTests.cs`) check the same on the implementation.

## In short

- **The guest's half already exists.** The bundled base initramfs carries kwbox, and kwbox carries kwcmd, the guest
  side of upstream's host commands: a program whose `argv[0]` is not one of kwbox's tools connects to the host on
  vsock port 1020 and sends its arguments, environment, working directory, user and terminal state; then it relays
  its stdin, stdout and stderr and ends with the exit status the host sends. `kwbox cmd sync NAME...` makes
  `/run/kw/bin/NAME -> /usr/bin/kwbox` for exactly the names given, and kwtty puts `/run/kw/bin` first on `PATH`.
  kwbox is in every root (the kw layer is the top lower layer of each distro's overlay, and the base shell's root
  is the initramfs), so Alpine, Debian and the base shell all have it. What Nunkernel lacked was the host's half.
- **The host's half** is a port of upstream's `commands.ts`: a vsock listener on port 1020, one session per guest
  process, the wire format of kwcmd version 1 (kwtty's framing with six frame types of its own), and
  `kwbox cmd sync` run as root through kwtty whenever the set of names changes.
- **What Nunkernel adds to upstream's design:** a C# API (`HostCommand`, `HostCommandContext`, `Stream`s,
  `TextReader`/`TextWriter`, a `CancellationToken` for a guest process that is gone), and **commands at absolute
  paths** such as `/bin/myapp`, not only names in `/run/kw/bin`: links known when the machine is created go into a
  second cpio archive appended to the initramfs where the root can take them (present from the first process,
  nothing written to the distro's root), and the other links are symlinks into `/run/kw/bin`, made by the first
  sync or when a command is added, which dangle harmlessly once the command is gone.
- **The cost of a call** is that of running a small guest program: 1.2 ms against 0.8 ms for `/bin/true` on the base
  shell, 1.5 ms against 1.8 ms on Alpine (Release, the default guest JIT, a 4-core container). Throughput is enough
  for tools, not for bulk data: 4 MB of stdout in 0.12–0.18 s, 1 MB of stdin in 0.18–0.22 s (stdin is pulled a guest
  read at a time, by design).
- **What kwcmd cannot do yet:** forward signals other than its own death (Ctrl-C ends the guest process, and the
  host sees the session close), resize a terminal, or switch it to raw mode; a command that wants those needs
  kwbox changes upstream (see [Protocol extensions](#protocol-extensions-later)).
- **The guest is untrusted.** Every guest process can run every registered command, with any arguments, and the
  user and process it names are what it says (any process can speak the protocol on vsock port 1020 itself). A
  host command is a capability given to the whole guest, and its arguments are input from a sandbox.

```csharp
await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    DistroImage = await DistroImages.FetchAsync("alpine"),
    Commands =
    [
        new HostCommand("/bin/myapp", async context =>
        {
            await context.Out.WriteLineAsync($"hello from {Environment.MachineName}: {string.Join(' ', context.Arguments)}");
            return 0;
        }),
    ],
});
await machine.StartAsync();
var result = await machine.ExecuteAsync("sh", ["-c", "/bin/myapp a b; myapp c"]);
```

## What was checked

On the repository's kernel and its bundled initramfs, with `eng/host-commands-spike.cs`, on the base shell
(`kw.root=base`) and on Alpine.

### The guest's half (kwbox)

kwbox is a static aarch64 program of 174 KB (`/kw/layer/usr/bin/kwbox`, linked from `/usr/bin/kwbox`). Its usage
names the tools `tty 9p vsock shm wasi cmd vtest growfs`, and `kwbox cmd` prints
`kwbox cmd run NAME [ARG...] | kwbox cmd sync [NAME...]`.

| What | Result |
|---|---|
| Dispatch | kwbox runs as kwcmd when the file name of `argv[0]` is not one of its tools (`kwtty`, `kw9p`, `kwvsock`, `kwwasi`, `kwhotplug`, ...); `kwcmd` itself is `kwbox cmd` (its usage) |
| The name sent | the file name of `argv[0]` as the process was run: `/bin/hello` sends `hello`, and a link chain `/tmp/other -> /run/kw/bin/show` sends `other`, not `show`; `kwbox cmd run NAME` sends NAME |
| `kwbox cmd sync NAME...` | `/run/kw/bin` (created, on the `/run` tmpfs) holds exactly the links `NAME -> /usr/bin/kwbox`: names not given are removed, a file in the way is replaced |
| Names | `^[A-Za-z0-9_+][A-Za-z0-9._+-]{0,63}$` and not `kwcmd` or `kwbox` (upstream's host checks the same); `kwbox cmd sync a/b` fails with `not a command name (errno 22)` |
| Who can sync | root only: as another user `kwcmd: link /run/kw/bin/x: Permission denied (errno 13)` |
| `PATH` | kwtty's sessions get `/run/kw/bin:$HOME/.local/bin:/usr/local/sbin:...:/usr/lib/kw/bin`; the distros' login shells get `/run/kw/bin` first too (`/etc/profile.d/kw-path.sh` of the kw layer). Services, cron jobs and other processes started without either do not |
| No host listening | `NAME: the host does not provide this command (kwcmd: Connection reset by peer)`, exit 127 |
| The host answers ERROR | `NAME: MESSAGE` on stderr, exit 127 |
| The host resets or closes without EXIT | `NAME: lost the connection to the host`, exit 126 |
| binfmt_misc | mounted, with upstream's `wasi` format (`kwwasi`, flag P). kwbox registered as the interpreter of a magic of our own (flags `PF`) prints its usage and exits 2: binfmt_misc gives the interpreter `argv[0]` = its own path and cannot insert `cmd run`, so this needs a kwbox change (see Protocol extensions) |

### The protocol, against a host of our own

The spike's host listens on vsock port 1020 and answers as upstream's `serve()` does.

| Check | Result |
|---|---|
| `cd /tmp && FOO=bar show a 'b c'` | ARG frames `show`, `a`, `b c`; ENV frames for the 9 variables (`FOO=bar` among them, none dropped); START: version 1, no terminals, pid 72, uid 0, gid 0, cwd `/tmp`; stdout and stderr arrive apart; exit code 3 |
| A link `/usr/local/bin/show -> /usr/bin/kwbox`, and `kwbox cmd run show y` | the same as from `/run/kw/bin` |
| A link chain `/tmp/show -> /run/kw/bin/show` | runs `show`; once `show` is synced away, `sh: /tmp/show: not found`, exit 127 |
| stdin: `printf 'abc\ndef\n' \| hcat`, 1 MB through `hcat` | 8 bytes in one read; 1,000,000 bytes in 101 reads (135 on Alpine), 0.18 s (0.22 s): a read per STDIN request, as large as what the guest's `read` returned (at most 16 KiB) |
| 4 MB of stdout | 0.12 s (0.18 s on Alpine), frames of 16 KiB |
| `big 1000000 \| head -c 10` | the guest process dies of SIGPIPE; the host's next write fails (EPIPE) 5 ms after the start |
| `kill` of the guest process during a command | the host sees the connection close at once; the shell reports 143 |
| A command that answers EXIT with signal `TERM` | the guest process dies of SIGTERM: `Terminated`, the shell reports 143 |
| On a terminal (kwtty with a pty of 100x30) | START: ttys 7 (stdin, stdout and stderr), rows 30, cols 100, `TERM=xterm-256color` in the environment; Ctrl-C ends the guest process (the host sees the close), the shell reports 130 |
| As uid 1234 (`su u`) | START says uid 1234 and gid 1234; a non-root user can run every command |
| In a container's root: `unshare -m -p -f chroot /c /run/kw/bin/show`, kwbox copied into `/c` | runs; START says pid 1 (the pid in the caller's PID namespace) and cwd `/` (in the caller's root) |

### Paths at boot (an appended initramfs)

The machine booted with the bundled initramfs and, after it, a second newc archive of four entries:
`usr/local` and `usr/local/bin` (directories), `usr/local/bin/boot-cmd -> /usr/bin/kwbox` and
`kw/layer/usr/local/bin/boot-cmd -> /usr/bin/kwbox`.

| Root | Result |
|---|---|
| Base shell | `/usr/local/bin/boot-cmd` is there before anything ran in the guest, and runs the host command, by path and by name (`/usr/local/bin` is on `PATH`) |
| Alpine (overlay of `/kw/layer` over the image, tmpfs upper) | the same, from the kw layer: `/usr/local/bin/boot-cmd` shows next to the image's own `/usr/local/bin` files, dated 1970 as the archive has it, so it is the lower layer's and nothing was written to the upper one |

### Numbers

100 calls in a shell loop, timed from the host (an `ExecuteAsync` of the loop, so the session's setup is spread over
the 100), Release, the default guest JIT, a 4-core x64 container:

| | Base shell | Alpine |
|---|---|---|
| A host command that returns at once | 1.17 ms | 1.53 ms |
| `/bin/true` (fork and exec of BusyBox) | 0.77 ms | 1.84 ms |
| An empty iteration | 0.36 ms | 0.37 ms |

A host command costs about as much as starting a small program in the guest: the guest forks and execs kwbox (a
static program, probably why it beats Alpine's dynamically linked BusyBox), connects, and sends a dozen frames.

## Goals and non-goals

Goals, in order:

1. Any C# method can be a guest program: called once per guest process, with that process's arguments,
   environment, working directory and stdio, its return value the exit status.
2. At a name on `PATH` and at absolute paths (`/bin/myapp`, `/usr/local/bin/tool`), on every root the machine boots
   (the base shell, Alpine, Debian, an image of the user's) and in containers.
3. Wire-compatible with upstream's guest: the bundled kwbox, unchanged.
4. Added and removed while the machine runs; given again to a restored snapshot.
5. Conveniences that make the common cases a line: text in and out, an exit code, System.CommandLine, a host
   program run as the command.

Not goals (now): changing kwbox (the guest's half is upstream's, and the bundled initramfs is the release's);
interactive terminal programs (raw mode, resize) and signal forwarding, which need kwbox changes; host commands
served across processes (a command whose delegate lives in another process than the machine); authorization by the
guest's user, which the host cannot verify.

## Architecture

```text
 guest process: /bin/myapp a b   (or myapp on PATH: /run/kw/bin/myapp)
   │  /bin/myapp -> /run/kw/bin/myapp -> /usr/bin/kwbox      (or a boot link straight to /usr/bin/kwbox)
   ▼
 kwbox as kwcmd: connect(AF_VSOCK, CID 2, port 1020)
   ARG "myapp", ARG "a", ARG "b", ENV ..., START {version, ttys, rows, cols, pid, uid, gid, cwd}
   ⇄ STDIN / DATA / EOF (stdin, pulled)   ← DATA (stdout), STDERR   ← EXIT {code | signal}
   ▼
 VsockHost (host CID 2) ── listener on port 1020
   ▼
 HostCommandTable          (LinuxMachine.Commands)  names → HostCommand, the guest's links, kwbox cmd sync over kwtty
   ▼
 HostCommandSession        one per connection: decodes ARG/ENV/START, builds the HostCommandContext,
   │                        streams (stdin pull, stdout/stderr frames), EXIT or ERROR, cancellation on close
   ▼
 your method: ValueTask<HostCommandResult> Handler(HostCommandContext context)
```

The host side lives in `src/Nunkernel` (next to `GuestProcess`, whose `Kwtty` framing it shares), not in
`Nunkernel.Host`: it needs `LinuxMachine` for kwtty (the sync), for the mounts (host paths) and for the context's
`Machine`.

## The protocol (kwcmd, version 1)

Upstream's, as `guest/src/kwcmd.c` and `js/core/commands.ts` have it; the checks above confirm each part with the
bundled kwbox. Frames are kwtty's: `u8 type, u8 flags (bit 0 CRITICAL), u16 length, payload`, little-endian, at
most 65,535 bytes of payload. The guest connects to host CID 2, port 1020.

| Type | Direction | Payload |
|---|---|---|
| 10 ARG | guest → host | one element of argv, UTF-8 (in practice bytes); the first is the command's name (the file name of `argv[0]`) |
| 11 ENV | guest → host | one environment entry, `NAME=VALUE` |
| 1 START | guest → host | `u16 version` (1), `u16 ttys` (bit 0 stdin, bit 1 stdout, bit 2 stderr is a terminal), `u16 rows`, `u16 cols` (0 without a terminal), `u32 pid`, `u32 uid`, `u32 gid`, then the working directory (the rest of the payload, UTF-8) |
| 5 ERROR | host → guest | a message; instead of anything else, then the host closes. kwcmd prints `NAME: MESSAGE` and exits 127 |
| 9 STDIN | host → guest | empty: read stdin once |
| 2 DATA | guest → host | the bytes of one read of stdin (1 to 16 KiB), in answer to STDIN |
| 7 EOF | guest → host | stdin is at its end (or failed), in answer to STDIN |
| 2 DATA | host → guest | bytes for stdout (the host sends at most 16 KiB a frame) |
| 8 STDERR | host → guest | bytes for stderr |
| 4 EXIT | host → guest | `u8 0, u8 code`: exit with the code; or `u8 1, u8 0, signal name` (ASCII, `TERM`, as kwtty's names): kill itself with the signal. Then the host closes |

Rules:

- The guest sends ARG and ENV frames, then START. A frame other than these before START, with CRITICAL set, ends the
  session; one without is ignored. No START, a START shorter than 20 bytes or no ARG: the host resets the
  connection. A version below 1: ERROR. An unknown name: ERROR `the host does not provide this command`.
- Stdin is a pull: one STDIN, one read of the guest's stdin, one DATA or EOF. The guest reads nothing the host did
  not ask for, so a command that does not read its stdin leaves it alone (a shell's typeahead, the rest of a pipe
  for the next program). At most one STDIN is outstanding.
- Output frames are written in order on one connection, so what the command wrote to stdout and stderr reaches the
  guest in the order it was written. A write completes once vsock has sent it within the guest's credit, so a slow
  reader in the guest slows the command (`VsockConnection`'s flow control).
- EXIT is the last frame. A connection that ends without it (the host reset it, the machine was restored from a
  snapshot) makes kwcmd exit 126 with `lost the connection to the host`.
- The guest process going away (killed, Ctrl-C, SIGPIPE on its stdout, the kernel exiting) closes or resets the
  connection; that is the only signal the host gets.

## Where a command is in the guest

### By name: /run/kw/bin

Every command has a name, and `/run/kw/bin/NAME -> /usr/bin/kwbox`, made by `kwbox cmd sync` with the full set of
names, as root, through kwtty: once when the guest's kwtty first answers (for the commands of
`LinuxMachineOptions.Commands`), and again after each add or remove that changes the set. A sync replaces the
directory's contents, so it is idempotent and needs no bookkeeping in the guest. Syncs are serialized; the set is
read when a sync starts, so adds that come while one runs are folded into the next.

`/run` is a tmpfs: the links are gone at the next boot, and in memory, so a snapshot has them.

### By path: links at boot

`HostCommand.Paths` (absolute guest paths whose file name is the command's name) known when the machine is created
are put into the initramfs: `LinuxMachine` appends a second newc archive to the initramfs it boots (the bundled one,
or `LinuxMachineOptions.Initrd`) with, for each path, a symlink to `/usr/bin/kwbox` at

- `kw/layer/PATH`, which the distros' overlay root shows at `PATH` (the kw layer is its top lower layer), when the
  machine boots a distro: only where the archive has the directory already in the kw layer (`/usr/bin`,
  `/usr/sbin`, `/usr/local/bin`, `/usr/lib/...`, `/`). A directory of the layer's own would hide what the distro has
  at its path: on a merged-/usr distro `/bin` is a symlink to `usr/bin`, and a `kw/layer/bin` directory would leave
  `/bin` holding nothing but the link. The other paths (`/bin/myapp` among them) are made by the first sync, as
  run-time links.
- `PATH` itself, when it boots the base shell, whose root is the initramfs, with the directories on the way that the
  archive does not have (an existing directory is left out: the kernel's unpacker would chown and chmod it; a path
  that crosses a symlink of the archive is left to the first sync).

Which root a machine boots is read from its options (a distro image, and no `kw.root=base` on the command line); a
wrong guess costs a run-time link, since the first sync checks every path. *Verified* on the base shell and Alpine.
The link is there before the first process of the guest runs, so a service started at boot finds it, and nothing is
written to the distro's root: on a machine with a data disk, the overlay's upper layer is
`/data/distros/NAME/upper` and outlives the machine.

A boot link shadows whatever the image has at that path (the kw layer is above the image), which is how a host
command replaces a guest program. In the base shell it replaces a file of the initramfs at that path (the unpacker
removes it first). Boot links point at kwbox, not into `/run/kw/bin`, so that they work before the first sync.

### By path: links at run time

Paths added after the boot (`Commands.AddAsync` on a running machine, or a command of a restore) are made by a
short script run as root through kwtty: for each path, `ln -s /run/kw/bin/NAME PATH`, creating the directories on
the way. A link chain keeps the name (kwcmd sends the file name of the path that was run, *verified*), and it
dangles once the command is not in `/run/kw/bin`: after it is removed, after the machine stops (the upper layer
keeps the link, `/run` does not keep the target), at the next boot. A dangling link is `not found` (exit 127), as
a program that is not installed, rather than a program that fails.

The script refuses a path that holds anything other than such a link (a file, a directory, a link elsewhere), unless
the command says `ReplaceExisting` and the path is a regular file: then kwbox is bind-mounted over it
(`mount --bind /usr/bin/kwbox PATH`). Running the path then runs the command under the file's name, the file itself
is untouched, and the mount ends with the command's removal or with the machine, so nothing is left changed on a
disk (*verified*: the name is the file's, and `umount` gives the file back). A symlink is refused even then: a bind
mount onto it lands on its target (*verified*), which for a BusyBox applet would be BusyBox itself. To replace an
image's program at boot, a boot link does it without either (the kw layer shadows the image).

Removing a command removes its run-time links that still point at `/run/kw/bin/NAME`, and unmounts its bind mounts,
and nothing else. A run-time link on a distro root with a data disk is written to the overlay's upper layer, that
is, to the data disk: harmless once it dangles, and `kw-overlay discard` takes it away with the rest of the
changes.

### The rules

- The name is the file name of every path of the command: kwcmd sends the file name of what was run, so
  `/usr/local/bin/foo` cannot run a command named `bar`. Two paths with the same file name are one command.
- Names follow kwcmd's rule (above) and are unique per machine. A name can be that of a guest program (`ls`):
  `/run/kw/bin` is first on `PATH`, so the host command wins there. That is allowed, as upstream allows it.
- Paths are absolute, normalized (no empty, `.` or `..` components, no trailing `/`), without control characters,
  at most 4095 bytes, not under `/proc`, `/sys`, `/dev` or `/run/kw`.
- Paths matter for processes without `/run/kw/bin` on `PATH` (services, cron, a container's entrypoint, a program
  that runs another by absolute path) and for a fixed location (`/usr/bin/xdg-open`, `/usr/lib/git-core/...`).

### Containers' roots

A container (docs/containers.md) runs in a root of its own, entered with `chroot`: neither `/usr/bin/kwbox` nor
`/run/kw/bin` is there. The agent already copies the base's BusyBox into the container's `/dev/.kw/` (a tmpfs); it
would copy kwbox beside it (static, 174 KB), make `/dev/.kw/bin/NAME -> /dev/.kw/kwbox` for the container's
commands, link each of their paths in the container's root to `/dev/.kw/bin/NAME` (in its writable layer, so
`docker diff` shows them), and put `/dev/.kw/bin` in no `PATH` unless asked: a container's environment is the
image's. *Verified* in a chroot with new mount and PID namespaces: START then says pid 1 and the working directory
as the container sees them. vsock is not namespaced, so kwcmd reaches the host from any namespace.

## Host API

The API follows `GuestProcess` and `GuestMount`: records for what is configured, a context object for a running
call, `ValueTask`s, `Stream`s. All of it is in `Nunkernel`.

### Commands and their registration

```csharp
namespace Nunkernel;

/// <summary>A method of the host that the guest runs as a program: called once per guest process that runs it.</summary>
public delegate ValueTask<HostCommandResult> HostCommandHandler(HostCommandContext context);

/// <summary>A host command: its name, the guest paths that run it, and its handler.</summary>
public sealed record HostCommand
{
    /// <param name="nameOrPath">A name ("myapp": /run/kw/bin/myapp) or an absolute guest path ("/bin/myapp": the
    /// name is its file name, and the path is the first of <see cref="Paths"/>).</param>
    public HostCommand(string nameOrPath, HostCommandHandler handler);

    /// <summary>The name the guest runs it by: /run/kw/bin/NAME, and the file name of each of <see cref="Paths"/>.</summary>
    public string Name { get; }

    /// <summary>Absolute guest paths that run it, each ending in <see cref="Name"/>. Default: the constructor's path, if it was one.</summary>
    public IReadOnlyList<string> Paths { get; init; }

    public HostCommandHandler Handler { get; }

    /// <summary>A path that holds a regular file is taken over (kwbox bind-mounted over it until the command is removed) instead of refused.</summary>
    public bool ReplaceExisting { get; init; }
}

public sealed record LinuxMachineOptions
{
    // ...
    /// <summary>
    /// Host commands: in /run/kw/bin once the guest's kwtty answers (SpawnAsync and ExecuteAsync wait for that), and their
    /// paths from the first process on (links in the initramfs). With <see cref="Restore"/>, the snapshot's are replaced by these.
    /// Needs <see cref="EnableVsock"/>.
    /// </summary>
    public IReadOnlyList<HostCommand> Commands { get; init; } = [];
}

public sealed class LinuxMachine
{
    // ...
    /// <summary>The machine's host commands: add and remove them while it runs.</summary>
    public HostCommandTable Commands { get; }
}

/// <summary>The host commands of a machine (<see cref="LinuxMachine.Commands"/>).</summary>
public sealed class HostCommandTable : IReadOnlyCollection<HostCommand>
{
    /// <summary>Completes once the commands of <see cref="LinuxMachineOptions.Commands"/> are in the guest (or failed).</summary>
    public Task Ready { get; }

    /// <summary>
    /// Adds a command, or replaces the handler of the one with its name (at once: no guest work unless its paths change).
    /// Completes once the guest has its name and paths. Calls already running keep the handler they started with.
    /// </summary>
    /// <exception cref="HostCommandException">EINVAL, EEXIST (a path holds another file), ENODEV, ENOENT, ETIMEDOUT, ECONNABORTED, EREMOTE.</exception>
    public Task AddAsync(HostCommand command, CancellationToken cancellationToken = default);

    /// <summary>Removes a command: its name and its run-time links leave the guest; calls already running go on.</summary>
    public Task<bool> RemoveAsync(string name, CancellationToken cancellationToken = default);

    public bool TryGet(string name, [NotNullWhen(true)] out HostCommand? command);
}

/// <summary>A host command could not be added or removed. <see cref="Code"/> as upstream's CommandError, and EEXIST.</summary>
public sealed class HostCommandException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
```

`HostCommand` is a record so that a set of commands can be built with collection expressions and `with`, and so
that `AddAsync` of an equal command does nothing. The handler is a delegate rather than an interface: lambdas,
method groups and static local functions all convert to it, and a class with state passes its method.

### The context

```csharp
/// <summary>What a host command gets: the guest process that runs it.</summary>
public sealed class HostCommandContext
{
    public LinuxMachine Machine { get; }

    /// <summary>The name it was run by (the file name of argv[0]).</summary>
    public string Name { get; }
    /// <summary>Its arguments, without the name.</summary>
    public IReadOnlyList<string> Arguments { get; }
    /// <summary>The guest process's environment (the last of a repeated name wins).</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }
    /// <summary>The guest process's working directory: a guest path, in its own root.</summary>
    public string WorkingDirectory { get; }

    /// <summary>The guest process's pid, uid and gid as it reports them (in its PID namespace). Not verified: any guest process can claim any.</summary>
    public int ProcessId { get; }
    public int UserId { get; }
    public int GroupId { get; }

    /// <summary>Which of its stdin, stdout and stderr are terminals, and the terminal's size when it started.</summary>
    public HostCommandTerminal Terminal { get; }

    /// <summary>Its stdin: each read reads the guest's stdin once (up to 16 KiB); 0 at its end. Nothing is read ahead.</summary>
    public Stream StandardInput { get; }
    /// <summary>Its stdout and stderr. A write completes once the guest took it, and throws once the guest process is gone.</summary>
    public Stream StandardOutput { get; }
    public Stream StandardError { get; }

    /// <summary>UTF-8 text over the three streams (no BOM; the writers flush on each write, like Console).</summary>
    public TextReader In { get; }
    public TextWriter Out { get; }
    public TextWriter Error { get; }

    /// <summary>Cancelled when the guest process is gone before the handler returned (killed, Ctrl-C, a closed pipe, the machine stopped).</summary>
    public CancellationToken Aborted { get; }

    /// <summary>
    /// The host path of a guest path inside one of the machine's mounts (<see cref="LinuxMachine.Mounts"/>), relative paths
    /// against <see cref="WorkingDirectory"/>. Lexical, and refused across a symlink, as the 9p server refuses one.
    /// </summary>
    public bool TryGetHostPath(string guestPath, [NotNullWhen(true)] out string? hostPath, out bool readOnly);
}

/// <param name="Input">stdin is a terminal.</param>
/// <param name="Output">stdout is a terminal.</param>
/// <param name="Error">stderr is a terminal.</param>
public readonly record struct HostCommandTerminal(bool Input, bool Output, bool Error, int Columns, int Rows);

/// <summary>How the guest process ends: an exit code (0 to 255) or a signal it dies by.</summary>
public readonly record struct HostCommandResult
{
    public int ExitCode { get; }
    /// <summary>"TERM", "KILL", ... (kwtty's names, without SIG), or null.</summary>
    public string? Signal { get; }

    public static HostCommandResult Success => default;
    public static HostCommandResult Exit(int exitCode);       // 0 to 255, else ArgumentOutOfRangeException
    public static HostCommandResult Killed(string signal);    // "TERM" or "SIGTERM"
    public static implicit operator HostCommandResult(int exitCode) => Exit(exitCode);
}
```

The implicit conversion lets a handler `return 0;` or `return 2;`. Arguments and environment are decoded as UTF-8
(invalid sequences replaced); Linux allows any bytes but NUL, so a later addition may expose the raw bytes for the
few commands that pass file names through.

### Results and failures

| The handler | The guest process |
|---|---|
| returns `HostCommandResult.Exit(n)` (or `n`) | exits with n, once what was written is sent |
| returns `HostCommandResult.Killed("TERM")` | dies of SIGTERM (its parent sees 128 + 15) |
| throws | `NAME: MESSAGE` on its stderr, exit 1; the exception is logged (`LinuxMachineOptions.Log`) |
| throws `OperationCanceledException` after `Aborted` | nothing: it is gone |
| is still running when the guest process goes away | `Aborted` is cancelled; writes throw `IOException` (EPIPE); what it returns is dropped |
| does not exist (removed meanwhile) | `NAME: the host does not provide this command`, exit 127 |

The session waits for the handler's writes, sends EXIT, closes the connection and disposes the context's streams.
A handler runs on the thread pool, as many at once as guest processes run commands; `HostCommandTable` caps the
sessions at 256 (a connection beyond them waits for a session to end), so a guest cannot start host work
without bound.

### Conveniences

Overloads for the common shapes, as C# 14 extension members so that `HostCommand` itself stays one constructor:

```csharp
public static class HostCommandExtensions
{
    extension(HostCommand)
    {
        /// <summary>A synchronous handler (on the thread pool).</summary>
        public static HostCommand Create(string nameOrPath, Func<HostCommandContext, HostCommandResult> handler)
            => new(nameOrPath, context => ValueTask.FromResult(handler(context)));

        /// <summary>Arguments in, text out (stdout, exit 0); a throw is stderr and exit 1.</summary>
        public static HostCommand FromText(string nameOrPath, Func<IReadOnlyList<string>, string> handler)
            => new(nameOrPath, async context =>
            {
                await context.Out.WriteAsync(handler(context.Arguments));
                return 0;
            });
    }

    extension(HostCommandTable table)
    {
        public Task AddAsync(string nameOrPath, HostCommandHandler handler, CancellationToken cancellationToken = default)
            => table.AddAsync(new HostCommand(nameOrPath, handler), cancellationToken);
    }
}
```

**System.CommandLine.** The repository's CLIs use System.CommandLine (3.0); a `RootCommand` maps onto a host
command directly, since `Command.Parse(IReadOnlyList<string>)` takes the guest's arguments and
`InvocationConfiguration` takes the output writers. `ProcessTerminationTimeout = null` keeps it from handling the
host process's Ctrl-C, which is not the guest's. A sample, not part of `Nunkernel` (which does not reference the
package):

```csharp
static HostCommand FromCommandLine(string nameOrPath, RootCommand root) => new(nameOrPath, async context =>
    await root.Parse(context.Arguments).InvokeAsync(
        new InvocationConfiguration { Output = context.Out, Error = context.Error, ProcessTerminationTimeout = null },
        context.Aborted));
```

`--help`, parse errors (on stderr, exit 1) and the exit code of the action then behave as in a program of its own.

**Host programs.** `HostCommand.FromProcess(nameOrPath, fileName, options)` runs a program of the host for each
call: the guest's arguments after the options' own, the working directory mapped through `TryGetHostPath` (refused,
or the options' directory, when the guest's is not in a mount), an environment of the options' choosing (the
guest's `PATH` or `HOME` mean nothing on the host), stdin, stdout and stderr relayed, the exit code passed back,
the process killed when the guest process goes away. It is what `xdg-open URL` opening the host's browser, or a
`git credential` helper backed by the host's credential manager, are made of. It hands the guest a way to run host
programs with arguments of its choosing, so it is opt-in, and the docs say so.

### Uses

- A program in the guest calls back into the application that hosts it: a test harness that records what the code
  under test executed, a build step that asks the host for a secret or a file, an agent sandbox whose tools are
  host methods.
- The desktop app would register `xdg-open` (at `/usr/bin/xdg-open` and by name) so that links clicked in Chromium
  or foot open in the Windows browser, and `notify-send` for Windows notifications.
- `--mount .:/work` plus a host command `code` that opens the guest's `/work/src/x.cs` in the host's editor
  (`TryGetHostPath`).

## Lifecycle

- **Boot.** With `Commands` given, `StartAsync` adds the boot links to the initramfs and the listener on port 1020
  before the kernel runs, so a guest process that runs a command at any point is served (a name still waits for the
  sync). When the guest's kwtty first answers, the table syncs `/run/kw/bin`, checks every path and makes run-time
  links for the paths that have no boot link (those the initramfs could not carry, and a restore's commands: a
  restore does not unpack an initramfs). `SpawnAsync`, `ExecuteAsync` and `ConnectGuestAsync` wait for that first
  sync, as upstream's `spawn()` and `exec()` do; if it failed (a path refused included), the calls that waited throw
  its `HostCommandException`, `Ready` holds it, and later calls go on.
- **Running.** `AddAsync` and `RemoveAsync` change the table at once (a call that comes after `AddAsync` returned is
  served) and complete after the guest's sync and links. Replacing a handler does not touch the guest.
- **Stop.** The listener closes with the machine; running handlers see `Aborted` (the kernel exited, every vsock
  connection is aborted). `DisposeAsync` waits for them up to a few seconds, then gives up on them (they hold
  nothing of the machine but the context).
- **Snapshots.** `/run/kw/bin`, the links and the bind mounts are in the guest's memory and disks, so a snapshot
  has them; the table's handlers are host objects and do not travel. The snapshot records the commands' names and
  paths, and which paths were boot links or bind mounts (`VsockSnapshot.Commands`, ignored by readers that do not
  know it). A restore is given its commands (`LinuxMachineOptions.Commands`): the listener is up before the kernel
  resumes, the first sync replaces the snapshot's names with these, and the run-time links and bind mounts of
  commands that are gone are removed. A boot link of a command that is gone stays (it is in the initramfs's root,
  which is read-only under a distro) and answers `the host does not provide this command`, exit 127. A command
  running at the snapshot does not survive: kwvsock resets its connection at the restore, and kwcmd then ends as it
  does when the host resets one (exit 126, `lost the connection to the host`; the reset was verified, a restore
  during a command not yet). A command writing output while the machine has a mount can make the snapshot fail
  with a `SnapshotException` (vsock packets queued for the guest), as any vsock traffic does; a retry takes it.

## Terminals, signals and flow control

- **Terminals.** START says which of the three are terminals and the size, and `TERM` is in the environment, so a
  command can color its output and wrap at the width. The terminal stays in the guest's mode: canonical, echoing,
  with the line discipline's editing. Input arrives a line at a time, and a host command cannot read keys or redraw
  a screen properly. There is no resize.
- **Signals.** The host learns of one thing: the guest process is gone. Ctrl-C ends it (`Aborted`; the shell shows
  130), so does `kill` (143). SIGTSTP stops it, and the host does not know: its writes stall once the guest's
  credit is used up, and resume with `fg`. There is no way to ask a host command to stop gracefully before the
  process dies.
- **Flow control.** Output waits for the guest's credit (a reader that is slow slows the handler); stdin moves only
  when the handler reads. A handler that wants to stream big input pays a round trip per read of at most 16 KiB.

## Security

- The guest is the untrusted side, and host commands are its way into the host process. A command's arguments,
  environment and working directory are as trustworthy as anything else the guest sends: validate them, never put
  them into a shell command line, and check paths (`TryGetHostPath` keeps to the mounts, refuses `..` past a mount's
  root and symlinks, as the 9p server does).
- `UserId`, `GroupId` and `ProcessId` are what the guest process reports: a guest program can open vsock port 1020
  and send any START (vsock carries no peer credentials across the host boundary). They are fine for logs and for
  defaults (a home directory), not for authorization: every user of the guest, and every container in the machine,
  can run every command.
- A command is only reachable by guests of the machine it is registered on: each machine has its own `VsockHost`.
- The guest controls how often commands run: the session cap (256), and the handler's own limits for what it does
  per call (how much stdin it takes, how long it runs).
- `FromProcess` turns a host command into host process execution and is opt-in; the CLI marks it as such.

## The CLI

`Nunkernel.Cli` cannot take C# methods, but it can expose host programs:

| Option | Description |
|---|---|
| `--command NAME\|PATH=PROGRAM` | A host command that runs the host program PROGRAM with the guest's arguments (`FromProcess`), the working directory mapped through `--mount` (the host's current directory otherwise), stdio relayed. Repeatable. It lets the guest run that host program with arguments of its choosing |

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --mount .:/work --command /usr/local/bin/hostgit=git --exec 'cd /work && hostgit log -1 --oneline'
```

## Containers

The containers' engine (docs/containers.md) can give a container host commands once the core is there:
`ContainerSpec.Commands` (in-process engines only: a delegate cannot cross into a helper process), with the agent
copying kwbox into the container as above. In the daemon's mode the machine runs in a helper process, so serving
commands of a client process would need the helper to relay sessions over its socket (its `exec` frames are close
to what is needed); the Docker Engine API has no notion of host commands, so nothing of it reaches `nunc` or the
daemon's clients. Not before there is a use for it.

## Alternatives considered

| Alternative | Why not |
|---|---|
| A guest program of our own (C, or C# with Native AOT for linux-arm64) | kwbox already has kwcmd, in every root, with upstream's tests behind it; a second binary would need a cross toolchain and its own place in every root |
| A shell script per command around `kwbox vsock connect` | one byte stream: no argument framing, no stderr, no exit status, no terminal state |
| The host as a kwtty server (kwtty in reverse) | the guest has kwtty's server, not a client |
| binfmt_misc: a file with a magic header runs kwbox (flag `F` keeps the interpreter open, so it works in any root without copying kwbox) | the bundled kwbox cannot be its interpreter (*verified*: its usage, exit 2); needs a kwcmd mode taking binfmt's `PATH ARGV0 ARG...` as kwwasi does |
| A synthetic 9p export at `/run/kw/bin`, every file kwbox's bytes | lists commands without a sync, but keeps a 9p session open (and the snapshot rules for mounts with it) and reads kwbox over 9p; a sync is one kwtty call |
| Links at every path at run time only | a service started at boot misses them, and each link written to a distro root with a data disk outlives the machine |
| Links at paths straight to kwbox at run time | a link left behind (the machine stopped, the command removed) runs and fails with exit 127, where a dangling chain is `not found` |
| Replacing a file at run time by moving it aside | if the machine stops before the command is removed, the file stays moved on the data disk; a bind mount ends with the machine |

## Protocol extensions (later)

Each needs kwbox changes, which belong upstream (the base initramfs is the release's); kwcmd's START has a version
and the frames a CRITICAL bit for that:

- **Signals:** a SIGNAL frame from the guest (kwcmd catches SIGINT, SIGTERM, SIGHUP and SIGWINCH and forwards them
  instead of dying at once), so that a command can stop gracefully and follow a resize; `Aborted` would then come
  with the signal's name.
- **Raw terminals:** a frame from the host asking kwcmd to put the terminal in raw mode (and restore it at exit), for
  REPLs and full-screen programs.
- **Read-ahead:** a window of stdin the guest may send unasked, for bulk input, chosen by the command (it gives up
  the "leaves alone what it does not read" rule).
- **binfmt_misc:** `kwbox cmd exec PATH ARGV0 ARG...` for flag P, so that a file with a magic header is a host
  command in any root without copying kwbox, and so that the name can differ from the file name (the header could
  carry it).

## As built

What the implementation does beyond the design above, or otherwise:

- **One script for the guest's side.** A sync with path work is one shell script run as root through kwtty
  (`HostCommandTable.Script`: `kwbox cmd sync` with the names, then for each path an operation, a name and the
  path as arguments, never in the script's text); without path work, `kwbox cmd sync` runs alone. For each path the
  script prints what the path is now (`linked` into `/run/kw/bin`, `boot` for a link to kwbox from the initramfs,
  `bound` for kwbox bind-mounted over a file, `exists` for something else, `failed`); the table keeps that as what
  the guest has, and removes only what it made (`unlink`, `unbind` with `umount -l`, since the file may be running).
- **The first sync checks every path** of the table, boot links included, so a path the initramfs could not carry is
  made then, and after a restore the paths the snapshot had are taken as they are. After a sync that failed or was
  cancelled, the next one checks everything again.
- **Failures.** A path refused at the start (EEXIST) faults `Ready` and the calls that waited for it; the command
  stays, by name and with its other paths. `AddAsync` that fails puts the table back as it was and undoes the paths
  it made. `RemoveAsync` removes the command from the table even when the guest's sync then fails (and throws).
- **Before the start**, `AddAsync` and `RemoveAsync` change the table only; the start puts the table into the guest,
  so the paths of a command added then are run-time links. `Ready` completes at the start.
- **`FromProcess`** takes `HostProcessOptions`: `Arguments` (put before the guest's), `WorkingDirectory` (when the
  guest's is in no mount; null refuses such calls), `Environment` (changes to this process's environment; the
  guest's is not passed) and `RelayStandardInput`. A program that cannot start is exit 127, an exit code above 255
  (Windows) is 1. The CLI's `--command` uses the current directory as `WorkingDirectory`.
- **kwcmd leaves at EXIT** even while it waits on a terminal for the stdin read that a handler asked for and then
  gave up (*verified*), so a handler may leave its stdin unread whatever it is.
- **Snapshots** record `VsockSnapshot.Commands`: `CommandSnapshot(Name)` with `CommandPathSnapshot(Path, Kind)`
  (`CommandPathKind.Boot`, `Link`, `Bind`), which `KernelHost.CommandSnapshots` gives at the snapshot point.
- `HostCommand` compares by value (`Paths` element by element), `HostCommandResult.Killed` takes kwcmd's signals
  (kwtty's less STKFLT), and `InitramfsArchive` is internal for now.

## Implementation

| File | Contents |
|---|---|
| `src/Nunkernel/HostCommand.cs` | `HostCommand`, `HostCommandHandler`, `HostCommandResult`, `HostCommandTerminal`, `HostCommandException`, the name and path rules |
| `src/Nunkernel/HostCommandContext.cs` | The context, its stdin stream (pull, keeps the rest of a frame for the next read, a cancelled read keeps the answer for the next), output streams (16 KiB frames under the session's send lock), text readers and writers, `TryGetHostPath` over `GuestMount` |
| `src/Nunkernel/HostCommandTable.cs` | The listener on port 1020, the session cap, the table, syncs and the run-time link script (serialized, over `ExecuteAsync` as root), boot gating, snapshot record and restore |
| `src/Nunkernel/HostCommandSession.cs` | One connection: ARG/ENV/START, ERROR, running the handler, EXIT, logging |
| `src/Nunkernel/GuestProcess.cs` | `Kwtty` gains kwcmd's frame types (START 1, STDIN 9, ARG 10, ENV 11); the framing is shared |
| `src/Nunkernel/Initramfs.cs` | A newc writer (`InitramfsArchive`: directories, files, symlinks) and the list of names in an archive, for the boot links; the containers' generated initramfs (their design's sandbox section) can use it too |
| `src/Nunkernel/LinuxMachine.cs` | `Commands` option and property; the initramfs appended at start; `SpawnAsync` waits for the first sync |
| `src/Nunkernel/HostCommandExtensions.cs` | The extension members, `FromProcess` |
| `src/Nunkernel.Host/KernelSnapshot.cs` | `VsockSnapshot.Commands` (names, paths, which were boot links or bind mounts) |
| `src/Nunkernel.Cli/Program.cs` | `--command` |

About 1,600 lines of C# (`HostCommandTable.cs` 630, `HostCommandContext.cs` 370), and 840 of tests.

## Tests

- **Unit** (`tests/Nunkernel.Test/HostCommandSessionTests.cs`, no guest): the table's sessions against a scripted
  kwcmd on the host's end of vsock: arguments, environment (the last of a name wins), START's fields; ERROR for an
  unknown name and an old version, a reset for a START that is short or missing; the stdin pull (one STDIN for a
  DATA read in parts, nothing asked again at its end, a cancelled read keeping the answer); output in 16 KiB frames;
  EXIT for a signal, stderr and exit 1 for a throw; `Aborted` and `IOException` once the guest process is gone; the
  table before the start, an equal command, a stopped table, ENODEV and EADDRINUSE. The name and path rules, value
  equality, results. The newc writer and reader (later archives win, gzip, junk after), and where boot links go in
  the base shell's root and in a distro's. `tests/Nunkernel.Host.Test/SnapshotTests.cs` round-trips
  `VsockSnapshot.Commands` through the file format.
- **Integration** (`tests/Nunkernel.Test/HostCommandTests.cs`, skipped without the kernel): arguments, environment,
  working directory and a boot link; a megabyte through stdin and stdout; a throw, a signal and an unknown name; a
  killed process and a closed pipe (`Aborted`, `IOException`); another user; a terminal's START; commands added and
  removed while the machine runs, by name and at a run-time path, and the dangling link after; a file refused, taken
  over and given back with `ReplaceExisting`, a symlink and a directory refused even then; `TryGetHostPath` through a
  mount (`..`, paths outside, a symlink); `FromProcess` in the mounted directory (Unix hosts); Alpine's boot link in
  the kw layer and `/bin/atrun` made at run time; a restore with another set of commands (names replaced, the old
  run-time link and bind mount removed). The twelve take about 7 s.

## Milestones

Milestones 1 to 4 are done; 5 and 6 are to come.

1. **Names** (upstream's feature): the protocol, the session and context, `LinuxMachineOptions.Commands` and
   `Commands.AddAsync`/`RemoveAsync`, `/run/kw/bin` through `kwbox cmd sync`, `SpawnAsync` waiting for the first
   sync, errors as upstream's. README's "not supported yet" loses host commands.
2. **Paths**: boot links in the appended initramfs, run-time links into `/run/kw/bin`, `ReplaceExisting` (a bind
   mount), removal.
3. **Conveniences**: the extension members, `TryGetHostPath`, `FromProcess`, the CLI's `--command`, the
   System.CommandLine sample in the docs.
4. **Snapshots**: the record in the snapshot, a restore's commands replacing the snapshot's.
5. **Desktop and containers**: `xdg-open` in the desktop app; `ContainerSpec.Commands` for in-process engines.
6. **Upstream**: the protocol extensions above, proposed to unkernel; adopted here once a release's base carries
   them (the host offers them only to a kwcmd whose START version says it has them).

## Risks and open questions

- **The guest's half is upstream's.** The protocol is version 1 of a kwcmd that is not documented outside its source;
  a release that changes it changes the bundled initramfs, and the host checks START's version. Upstream's host and
  this one must agree; the integration tests pin the behaviour.
- **A user's initramfs.** Boot links are appended as an uncompressed archive, which the kernel unpacks after a
  compressed one too. An initramfs without kwbox (not the bundled base) has no kwcmd at all: `AddAsync` fails with
  ENOENT, as `MountAsync` fails without `kwbox 9p`.
- **Names that shadow.** `/run/kw/bin` is first on `PATH` in kwtty sessions and login shells, so a command named like
  a guest program replaces it there. Allowed (upstream allows it); a warning in the log might help.
- **Throughput of stdin.** A round trip per read; enough for tools and text, not for streaming files (mount a host
  directory for that).
- **Encoding.** Arguments and environment are bytes in Linux and strings here; non-UTF-8 file names are mangled until
  raw bytes are exposed.
- **Processes stopped with Ctrl-Z** look to the host like slow readers.

## Reproducing

```bash
dotnet run --file eng/host-commands-spike.cs -c Release              # the base shell
dotnet run --file eng/host-commands-spike.cs -c Release -- alpine    # Alpine (downloads the image once)
```

It boots a machine with the boot-link archive appended, serves kwcmd on vsock port 1020 with a few test commands,
runs every check of [What was checked](#what-was-checked) and prints what the guest saw, and the timings.
Inspecting the guest's half needs no host side at all:

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --distro none --no-net --user root --exec 'kwbox cmd sync myapp; ls -l /run/kw/bin; echo $PATH; myapp; echo rc=$?'
```

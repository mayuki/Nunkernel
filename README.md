# Rulidot

Rulidot runs the Linux kernel of [unkernel](https://github.com/pithings/unkernel) (WebAssembly) on .NET (CoreCLR) by compiling it to CIL.
The upstream JavaScript host is rewritten in C#, so Linux boots from managed code only: no Node.js, no Wasmtime, no native DLLs
(the one exception is optional: OpenGL for the guest on Windows, through virglrenderer).

```text
$ dotnet run --project src/Rulidot.Cli -c Release
[    0.000000] Linux version 7.3.8+ (unkernel@unkernel) (clang version 22.1.8 ...
...
[    0.377477] kwblk: wda: 3 MiB, ro
...
[    0.752467] erofs (device wda): mounted with root inode @ nid 128.
Welcome to Alpine Linux v3.24 on unkernel (aarch64)
~ ⇒ uname -a
Linux unkernel 7.3.8+ #f1ffc885cd96 Sun Dec  6 00:19:17 UTC 2026 aarch64 Linux
```

The guest user space is aarch64 (Alpine, Debian or the BusyBox base shell). Upstream's kernel executes it with kwemu,
an aarch64 user-mode emulator linked into the kernel; the kernel here is built without kwemu and executes it
with a CPU engine of its own (`kernel/cpu`, C#), which translates the guest's code to the host's machine code or to
CIL.

## Status

Milestones M0–M7 of the design document work, and the precompiled kernel of M8:

- The whole kernel (14,119 functions, 6.4 MB of code) is compiled to CIL and runs on CoreCLR. The repository carries it
  compiled (`kernel/unkernel.cil.dll`), so it starts without compiling; when that is stale, it is compiled at start-up
  (about a second).
  Four of its functions are too large for CoreCLR's JIT to optimize (the kernel's start, process creation, the
  device ioctls and Zstandard's block decoder): those are compiled in several methods each.
  Optionally (`--precompile`) the kernel is precompiled to native code once (ReadyToRun, with crossgen2; about 11 s,
  then cached), so that it starts in a second and runs faster still: its functions whole, and optimized from the start.
- **Console**: interactive (terminal keys go to the guest tty), scripted or piped input.
- **Block devices** (kwblk): disk image files, in-memory and copy-on-write disks; upstream's distro images (Alpine, Debian)
  boot read-only under an overlay root; the persistent data disk (`/data`) is created from the kernel's template.
- **vsock**: the host end of virtio-vsock. On top of it, guest programs run from the host with their stdin, stdout,
  stderr and exit status (the guest's kwtty server), and TCP ports on the guest's loopback are reachable from the host
  (port forwarding).
- **Network** (kwnet): a user-mode NAT of TCP and UDP over host sockets, with DHCP, DNS and ping to the gateway; UDP
  ports of the guest are reachable from the host too (UDP port forwarding).
- **Host directories** in the guest: a 9P2000.L server over vsock, read-write or read-only.
- **Host commands**: methods of the C# host that the guest runs as programs, by name (`myapp`, from `/run/kw/bin`,
  first on `PATH`) or at a path (`/usr/local/bin/myapp`, `/bin/myapp`), with their arguments, environment, working
  directory, stdin, stdout, stderr and exit status relayed by the guest's kwcmd (upstream's protocol, vsock port 1020);
  added and removed while the machine runs, kept across a snapshot's restore by name and path. Host programs can be
  exposed so too (`--command`). See [docs/host-commands.md](docs/host-commands.md).
- **A graphics card** (virtio-gpu over kwvirtio, optional): the guest's stock `virtio_gpu` driver gets a card with one
  display, whose picture the host reads. On Windows (x64 and arm64) the card can do 3D: the guest's Mesa renders on
  the host's OpenGL through [virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer), a native library that
  a script fetches (see [Requirements](#requirements)).
- **Managed devices**: character devices that the host adds to the guest (`/dev/NAME`, at boot or while it runs)
  and serves in C#: a `ManagedDevice` answers `open`, `read`, `write`, `ioctl` and `poll`, through a driver of the
  guest's kernel (rlcdev) and a virtio device of its own (see [docs/managed-devices.md](docs/managed-devices.md)).
- **The kernel's CPU engine** (`kernel/cpu`; x64 and arm64, Linux and Windows, and any other host through CIL): the
  repository's kernel has no kwemu in it, and the guest's AArch64 code runs on an engine written in C# that answers
  the kernel's contract with its CPU in kwemu's place. It translates the guest's code straight to x64 or arm64
  machine code the first time it runs, or to CIL for the runtime's JIT where it makes no machine code, and has an
  interpreter of every instruction behind that: the .NET SDK's commands, Node.js and shell workloads run 3 to 4
  times as fast as with kwemu's JIT, a headless Chromium's layout and painting more, on one guest CPU or several
  (see [docs/guest-cpu-engine.md](docs/guest-cpu-engine.md)). The arm64 back end copies most of the guest's
  instructions: built to a first stage, and run on emulated arm64 CPUs and on Windows on Arm, where a browser
  in the guest has been run on it (nothing is timed there yet). The engine is a part of the kernel, under the kernel's license (GPL-2.0-or-later), in an assembly
  that the host has no reference to.
- **.NET in the guest**: CoreCLR apps (threads, GC, P/Invoke, sockets, `Process.Start`, ...), Native AOT apps,
  ASP.NET Core (Kestrel, reached from the host through a forwarded port) and even the .NET SDK (`dotnet new`,
  `dotnet build`, `dotnet run`) run on the Debian image as linux-arm64 programs.
- **Linux GUI apps**: a Wayland compositor in C# (`Rulidot.Wayland`, platform-independent, without a UI of its own)
  serves the guest's Wayland relay over vsock and reads the apps' buffers in place through kwshm (the guest's shared
  memory device). On Windows, the desktop app (`Rulidot.Desktop.Windows`, WPF) shows each app window as a window of
  its own, with menus and popups, the keyboard and mouse, high DPI and window controls. foot, GTK 3 and weston's
  clients run, and with the graphics card's 3D, GL apps render on the host's GPU (linux-dmabuf): Chromium composites
  and rasterizes there.
- **Snapshots**: a running machine is saved (its memory without the pages the kernel reports free: 23 MiB of a
  256 MiB base shell, in 25 ms) and resumed in another machine or process, its programs where they were, host
  directories still mounted with the files the guest has open. Disks are not copied but checked: a restore refuses a
  disk written since the snapshot.
- A public API, `LinuxMachine`.

Not supported yet: pty sessions over vsock, signals and raw terminals for host commands, sound and the other devices,
the memory64 kernel, guest programs, port forwards and connections across a snapshot's restore; the Windows clipboard and input methods for GUI apps. The 3D of the graphics card is
built for Windows on arm64 as for x64, but has only run on x64.
See [docs/architecture.md](docs/architecture.md).

## Requirements

- .NET 10 SDK or later

The kernel is in the repository: `kernel/unkernel.wasm`, upstream unkernel's kernel built from the source pinned in
`upstream/manifest.json` without kwemu, upstream's emulator of the guest's CPU: the kernel's CPU is the engine of
`kernel/cpu`, built with the rest (`Rulidot.Kernel.Cpu.dll`) and put into the kernel's saved assemblies, which the kernel calls through imports
([kernel/SOURCE.md](kernel/SOURCE.md)); and
`kernel/unkernel.cil.dll`, that kernel compiled to CIL (`kernel/unkernel.smp.cil.dll` is the same for the SMP kernel
of the same build, which the kernel file carries as a patch and `--cpus` above 1 runs; `eng/update-kernel` saves
both). They are GPL-2.0 (see [License](#license)).
`eng/build-kernel.sh` builds the kernel from source (Linux; see [kernel/SOURCE.md](kernel/SOURCE.md)). Upstream's own
kernel, which has kwemu in it and asks its host to serve kwemu's JIT, does not run on this host any more.

The saved CIL is tied to the source of `src/Rulidot.Runtime`. After that changes, the kernel is compiled at
start-up as before, until `eng/update-kernel.sh` (or `eng/update-kernel.ps1`) saves it again.
Distro images are downloaded on first use from the matching upstream release and kept in a cache directory
(`~/.cache/rulidot`, `%LOCALAPPDATA%\Rulidot\cache` on Windows, or `RULIDOT_CACHE_DIR`).
Precompiled kernels (`--precompile`) go to the same cache. They are built with crossgen2 of the running runtime's version
(the `Microsoft.NETCore.App.Crossgen2.<rid>` package), taken from the NuGet packages folder or downloaded once from nuget.org
(`RULIDOT_CROSSGEN2` points at another crossgen2 executable).

OpenGL for the guest (optional, Windows only) needs the native virglrenderer, which the repository does not carry:

```powershell
eng/fetch-virglrenderer.ps1
```

The script (`eng/fetch-virglrenderer.sh` does the same from a POSIX shell) downloads the packages pinned in
`eng/virglrenderer.txt` (virglrenderer 1.3.0, libepoxy and winpthreads as [MSYS2](https://www.msys2.org) builds them,
1.3 MB an architecture), checks their SHA-256 and puts the three DLLs and their licenses into
`artifacts/virglrenderer/win-x64` and `artifacts/virglrenderer/win-arm64` (name one to fetch only that:
`eng/fetch-virglrenderer.ps1 win-arm64`). A build after that copies them next to the apps (`runtimes/<rid>/native`),
and a process loads its own architecture's. `RULIDOT_VIRGLRENDERER` names another directory to load them from.
Without the library everything else works as before, and the guest renders in software.

## Usage

```bash
dotnet run --project src/Rulidot.Cli -c Release
```

As upstream's CLI, it boots Alpine with networking by default. Started from a terminal, the CLI is interactive.
`Ctrl-]` quits (`Ctrl-C` goes to the guest).

| Option | Description |
|---|---|
| `--kernel PATH` | The kernel (`unkernel.wasm` or `vmlinux32.wasm`). Default: the repository's `kernel/unkernel.wasm`. A saved `unkernel.cil.dll` next to it is used when current |
| `--mem MiB` | Guest memory (default 256) |
| `--append "ARGS"` | Kernel command line (default: the bundled one) |
| `--initrd FILE\|none` | The initramfs (default: the bundled one) |
| `--distro NAME\|FILE\|none` | Distro image: `alpine` (default), `debian`, an image file, or `none` for the base shell |
| `--disk FILE[:ro]` | Attach a disk image (`/dev/wda`, `wdb`, ... after the distro; repeatable). Without a distro it boots `root=/dev/wda` |
| `--snapshot` | Keep writes to `--disk` images in memory |
| `--data FILE` | Attach the persistent data disk (mounted at `/data`), created from the kernel's template if missing |
| `--exec "COMMAND"` | Run `sh -c COMMAND` in the guest, relay stdin, stdout and stderr, exit with its status |
| `--user NAME` | The guest user `--exec` runs as (default: the distro's own, e.g. `user` on Alpine; `root` for `apk add`) |
| `--forward HOSTPORT:GUESTPORT` | Forward the host's 127.0.0.1:HOSTPORT to the guest's 127.0.0.1:GUESTPORT (repeatable) |
| `--mount HOSTDIR:GUESTPATH[:ro]` | Mount a host directory in the guest (9p over vsock; repeatable) |
| `--command NAME\|PATH=PROGRAM` | A host command: the guest runs NAME (from `/run/kw/bin`) or PATH, and the host runs its program PROGRAM with the guest's arguments, in the host directory of the guest's working directory (through `--mount`; else the current directory), with stdin, stdout and stderr relayed and its exit code passed back (repeatable). The guest then runs PROGRAM with arguments of its choosing |
| `--no-net` | No network. By default the guest is 10.0.2.15, the gateway 10.0.2.2 is the host's 127.0.0.1, DNS is 10.0.2.3 |
| `--net-mtu N` | The MTU handed out by DHCP |
| `--no-vsock` | Do not offer the vsock device (`--exec`, `--forward`, `--mount` and `--command` need it) |
| `--shm` | Offer kwshm (`/dev/kwshm`: guest shared memory files the host reads in place; the Wayland relay needs it) |
| `--gpu` | Offer a graphics card (virtio-gpu: `/dev/dri/card0` and `renderD128` in the guest, KMS on one display of 1280×800). The guest renders in software |
| `--gl` | That card with 3D: the guest's Mesa (its `virtio_gpu` driver) renders on the host's OpenGL through virglrenderer (Windows; `eng/fetch-virglrenderer` gets the native library). Where the library or OpenGL is missing, the card is as with `--gpu` |
| `--cpu-engine NAME` | How the kernel's CPU engine runs guest code: `interpreter` (its interpreter alone), `il` (the interpreter, and hot code as CIL for the runtime's JIT) or `jit` (machine code that the engine writes itself, x64 or arm64, with the interpreter for what has no translation). Default: the best the process can have, which is `jit` on x64 and arm64, Linux and Windows; a kind the process cannot have gives way to the next, and the log says so |
| `--cpus N` | The guest's CPUs (default 1, at most 16). More than one run the bundle's SMP kernel, every CPU on threads of its own: the guest's programs run at the same time (two CPU-bound jobs in half the time), while a program that starts and stops takes longer, since every CPU compiles the guest code it runs for itself |
| `--no-kernel-split` | Compile every function of the kernel in one method: the JIT then leaves the largest unoptimized (process creation and the device ioctls among them; by default they are split; a precompiled kernel has them whole either way, crossgen2 optimizes them whatever their size) |
| `--precompile` | Run the kernel precompiled to native code (ReadyToRun): the kernel's own code is optimized whatever a function's size, and the kernel boots in a second. The first run builds the image (about 10 s) and downloads crossgen2 once; the image is cached per kernel |
| `--checked-memory` | Check every guest memory access against the bounds. By default 8 GiB of address space is reserved behind the guest memory and accesses are unchecked, which is markedly faster; an access out of bounds (a kernel or JIT bug) then ends the process with an access violation instead of the "trap" exit |
| `--input "TEXT"` | Text to type into the console. `\n` is Enter, `^C` is Ctrl-C, `{N}` waits N seconds, `{save=FILE}` saves a snapshot of the machine to FILE and lets it run on, `{suspend=FILE}` saves one and stops the machine once the file is written |
| `--restore FILE` | Resume a snapshot instead of booting. It needs the same kernel, `--disk` and `--data` images unchanged since, the same devices (`--no-net`, `--no-vsock`, `--shm`), the snapshot's CPUs, and a `--mount` for each of its mounts (the same guest path, `:ro` as it was; other `--mount`s are mounted as at boot); the distro image is the one the snapshot names unless `--distro` is given; `--mem`, `--initrd` and `--append` do not apply |
| `--timeout SECONDS` | Stop after SECONDS (exit code 124) |
| `-v`, `--verbose` | Timings, statistics (the CPU engine's too) and host diagnostics; and what runs the guest's code, at the start and at the end (`[host] guest code: the guest CPU engine, x64 code`) |
| `--save-assembly PATH` | Compile the kernel to CIL, save it as an assembly and exit (what `eng/update-kernel` does for `kernel/unkernel.cil.dll`); with `--no-kernel-split`, with every function whole; with `--cpus` above 1, the SMP kernel (`kernel/unkernel.smp.cil.dll`) |

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --exec 'cat /etc/os-release; id'
```

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --distro none --data data.img
```

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --mount .:/work --exec 'ls -la /work'
```

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --mount .:/work --command /usr/local/bin/hostgit=git --exec 'cd /work && hostgit log -1 --oneline'
```

```bash
dotnet run --project src/Rulidot.Cli -c Release -- --data data.img --mount work:/work --input 'echo hello > /tmp/note\n{4}{suspend=alpine.snap}'
dotnet run --project src/Rulidot.Cli -c Release -- --data data.img --mount work:/work --restore alpine.snap --exec 'cat /tmp/note; ls /work'
```

A writable `--disk` or `--data` image gets an `IMAGE.kwsnap` next to it with its write generation, the first time a
snapshot includes it; the guest's first write after a snapshot or restore starts a new generation, and the snapshot
can no longer be restored with that image. Mounts survive a restore, given their directories again, with the files
the guest has open; `--exec` sessions, port forwards and the guest's TCP connections do not (the guest's ends are
reset).

The exit codes match the upstream CLI: 0 power off, 1 halt, 2 restart, 124 timeout, 253 panic, 254 trap, 255 host error.
With `--exec` the exit code is the command's.

### .NET in the guest

The guest is Linux on arm64, so .NET programs for it are built for `linux-arm64` (`linux-musl-arm64` for Alpine, which
also needs `apk add libstdc++`). The Debian image has everything CoreCLR needs; publish self-contained with invariant
globalization (the images have no ICU) and mount the output:

```bash
dotnet publish MyApp -c Release -r linux-arm64 --self-contained -p:InvariantGlobalization=true -o out
dotnet run --project src/Rulidot.Cli -c Release -- --distro debian --mem 1024 --mount out:/app:ro --exec /app/MyApp
```

`--precompile` makes such programs start several times faster. `eng/build-guest-aot.sh` shows a Native AOT cross build
(clang, lld and a Debian arm64 sysroot it assembles), and `eng/fetch-guest-sdk.sh` fetches the linux-arm64 SDK for
`--mount artifacts/guest-sdk:/sdk:ro`. See [docs/architecture.md](docs/architecture.md) for what was tested.

### Linux GUI apps (Windows)

```powershell
dotnet run --project src/Rulidot.Desktop.Windows -c Release -- --run-root "apt-get update && apt-get install -y foot gtk-3-examples" --run foot
```

The desktop app for Windows boots Debian with the Wayland relay (`kw.wayland=1`), kwshm and the network, and opens a window with
the guest's console log and a command box: a command runs in the guest as `user` with the Wayland environment
(`apt-get ...` runs as root), and each window the app opens shows up as a window of its own on the Windows desktop.
Installed packages stay on the data disk (`%LOCALAPPDATA%\Rulidot\desktop\debian-data.img`), and the log is written
next to it (`desktop.log`).

GL apps render on the host's GPU once `eng/fetch-virglrenderer.ps1` has fetched virglrenderer (see
[Requirements](#requirements)): the guest gets a graphics card with 3D, the relay offers the apps linux-dmabuf, and
Mesa's virgl driver in the guest (Debian's `libgl1-mesa-dri`, which GL apps depend on) does the rest. The log then
says `GL apps render on` and the host's OpenGL renderer, and Chromium's `chrome://gpu` shows hardware compositing and
rasterization on `virgl`. Without the library, or with `--no-gl`, apps render in software as before.

| Option | Description |
|---|---|
| `--run "COMMAND"` | Run a command once the guest is up (repeatable: each waits for the one before to end) |
| `--run-root "COMMAND"` | The same, as root |
| `--distro NAME\|FILE` | The distro image (default `debian`) |
| `--mem MiB` | Guest memory (default 2048) |
| `--cpus N` | The guest's CPUs (default 1, at most 16; more than one run the SMP kernel, as the CLI's `--cpus`) |
| `--data FILE` | The data disk (default above) |
| `--no-precompile` | Run the kernel compiled at start-up instead of the precompiled one |
| `--no-gl` | No graphics card for the guest: GL apps render in software (by default they render on the host's GPU when virglrenderer is there) |
| `--verbose` | Log the compositor's protocol traces (window, pointer and state changes) |
| `--control` | Listen on the named pipe `rulidot-desktop` for commands from scripts: `run`, `exec CMD`, `windows`, `screenshot DIR`, `stats`, `counters`, `type TEXT`, `key NAME`, `click X Y`, `wheel X Y VALUE120 [COUNT [INTERVAL]]` |

### As a library

```csharp
using Rulidot;
using Rulidot.Host;
using Rulidot.Networking;

string alpine = await DistroImages.FetchAsync("alpine");
using var network = new NetStack(new NetStackOptions { HostLoopback = true });

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = "kernel/unkernel.wasm",
    DistroImage = alpine,
    DataDiskPath = "data.img",
    Network = network,
    // A method of the host as a guest program: `myapp a b` or /usr/local/bin/myapp in the guest
    Commands =
    [
        new HostCommand("/usr/local/bin/myapp", async context =>
        {
            await context.Out.WriteLineAsync($"{string.Join(' ', context.Arguments)} from {context.WorkingDirectory}");
            return 0; // the exit code
        }),
    ],
});
await machine.StartAsync();

// Run a program in the guest (waits for the guest's kwtty server while it boots)
var result = await machine.ExecuteAsync("sh", ["-c", "uname -a; exit 3"]);
Console.WriteLine($"{result.StandardOutput} (exit code {result.ExitCode})");

// Stream a program's stdio
await using var process = await machine.SpawnAsync("cat");
await process.StandardInput.WriteAsync("hello\n"u8.ToArray());
await process.StandardInput.DisposeAsync();
Console.WriteLine(await new StreamReader(process.StandardOutput).ReadToEndAsync());

// Add and remove host commands while the machine runs
await machine.Commands.AddAsync("hello", async context =>
{
    string name = await context.In.ReadLineAsync() ?? "nobody";
    await context.Out.WriteLineAsync($"hello, {name}");
    return 0;
});
Console.WriteLine((await machine.ExecuteAsync("sh", ["-c", "myapp a b; echo you | hello"])).StandardOutput);
await machine.Commands.RemoveAsync("hello");

// Reach a port on the guest's loopback, or forward a host port to it
using var forward = machine.ForwardPort(8080, 80);

// Mount a host directory in the guest
await using var mount = await machine.MountAsync(".", "/work", readOnly: true);
Console.WriteLine((await machine.ExecuteAsync("ls", ["/work"])).StandardOutput);

// Save the machine and stop it; resume it later, in this process or another
var snapshot = await machine.SnapshotAsync(new SnapshotOptions { Commit = (s, ct) => s.SaveAsync("alpine.snap", ct) });
await using var restored = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = "kernel/unkernel.wasm",
    DistroImage = alpine,
    DataDiskPath = "data.img",
    Network = network,
    Restore = await KernelSnapshot.LoadAsync("alpine.snap"),
});
await restored.StartAsync();
```

`StartAsync` runs the kernel's saved assembly (`unkernel.cil.dll` next to the kernel, `KernelAssembly`) when it is
current, and compiles the kernel otherwise (`UseKernelAssembly = false` always compiles).
With `Precompile = true`, `StartAsync` runs the precompiled kernel and builds it first when it is not cached
(`KernelPrecompiler.PrecompileAsync` builds it ahead of time).
The guest runs on a guarded memory by default (`GuardedMemory`): 8 GiB of address space is reserved behind it so that
memory accesses need no bounds checks. `GuardedMemory = false` checks every access instead, slower, but a kernel bug
then ends the machine with a trap rather than the process with an access violation.
On Linux that memory asks for large pages (transparent huge pages; 7% off the boot of the .NET SDK benchmark where the
system gives them on request); `RULIDOT_HUGEPAGES=0` in the environment leaves the request out.
The repository's apps are built without dynamic PGO (`<TieredPGO>false</TieredPGO>` in the project file), which the
runtime's compile of kwemu's interpreter did better without when the kernel had kwemu (6% off the same boot with
`Precompile`); a host of your own gets that by setting the property in its project.
Disks are `IBlockDevice`s: `FileBlockDevice`, `MemoryBlockDevice` (also a copy-on-write overlay over another device) or your own.
The console API (`SendConsoleInput`, `WaitForConsoleOutputAsync`) automates the console expect-style.
`SnapshotAsync` saves the running machine: without options it runs on (its next disk write makes the snapshot
unrestorable with that disk), with `Stop` it stops right after the copy, and with `Commit` it waits at the snapshot
point while the snapshot is stored and stops only once that succeeded (a failed or timed-out commit throws
`SnapshotCommitException` and the machine runs on). Disks in a snapshot are `ISnapshotBlockDevice`s: `FileBlockDevice`,
and a `MemoryBlockDevice` as long as nothing wrote it. A restore continues the snapshot's mounts on the directories
given in `RestoreMounts` (`new HostMount(hostDirectory, guestPath)`), listed in `machine.Mounts`.
Host commands (`HostCommand`: a name or path and a handler) run once per guest process: the handler's
`HostCommandContext` has the process's arguments, environment, working directory, terminal state and stdio
(`StandardInput` is pulled a guest read at a time; `Out` and `Error` are UTF-8 writers), `Aborted` for a process that
went away, and `TryGetHostPath` for a guest path inside a mount; what it returns is the exit code or a signal
(`HostCommandResult.Killed("TERM")`), and a throw is its message on stderr and exit 1. `HostCommand.Create`,
`FromText` and `FromProcess` (a host program; it gives the guest that program with any arguments) cover common
shapes. A path holding a file is refused unless `ReplaceExisting` (kwbox is bind-mounted over the file until the
command goes). Every guest process can run every command, and what it says of its user is not checked: a host
command is a capability given to the whole guest.
`Gpu = new VirtioGpuOptions { Virgl = VirglMode.Preferred }` offers the guest a graphics card, with 3D where the host
can (`machine.Gpu`: the display's picture and its frames, a resource's picture read back from the GPU, counters).

## Containers (in progress)

Pulling OCI (Docker) images and running them, each container in a Linux machine of its own, with a .NET API, a
Docker Engine API daemon (for the docker CLI, Testcontainers and Aspire) and a Docker-like CLI, `rulic`: the design,
what was checked on the guest kernel and the milestones are in [docs/containers.md](docs/containers.md). So far
images are pulled (their linux/arm64 variants, from Docker Hub, ghcr.io, mcr.microsoft.com and other registries,
with the credentials of `docker login`) and kept in a store (`RULIDOT_CONTAINERS_DIR`, default
`~/.local/share/rulidot/containers`), each layer made an erofs image that every container's root shares (under
an overlay), and containers run, each in a helper process of its own (so they outlive the command that starts
them), with volumes, bind mounts and tmpfs, files copied in and out, published TCP and UDP ports, networks on which
containers reach each other by name, alias and address (TCP and UDP), terminals (`-it`), health checks and restart policies; the daemon serves the Docker Engine API to the `docker` CLI,
to Testcontainers and to Aspire:

```bash
alias rulic='dotnet run --project src/Rulidot.Containers.Cli -c Release --'
rulic pull redis:7-alpine
rulic images
rulic run --rm alpine sh -c 'cat /etc/os-release; id'
rulic run --rm -it alpine                    # a shell on a terminal; Ctrl+P Ctrl+Q detaches (rulic attach to return)
rulic run --rm -e POSTGRES_PASSWORD=pw -p 5432:5432 postgres:17-alpine    # Ctrl+C stops it
rulic run -d --name cache -p 6379:6379 --restart unless-stopped --health-cmd 'redis-cli ping' redis:7-alpine
rulic exec cache redis-cli ping
rulic exec -it cache redis-cli
rulic ps; rulic logs cache; rulic stop cache; rulic rm cache          # ps shows "Up 10 seconds (healthy)"
rulic run -d --name db -e POSTGRES_PASSWORD=pw -v pgdata:/var/lib/postgresql/data postgres:17-alpine
rulic run --rm -v "$PWD":/src:ro alpine ls /src
rulic cp ./init.sql db:/tmp/; rulic cp db:/var/lib/postgresql/data/postgresql.conf .
rulic volume ls
rulic network create app
rulic run -d --name api --network app --network-alias backend nginx:alpine
rulic run --rm --network app alpine wget -qO- http://backend/ | head -4    # by alias, name or address
rulic run --rm alpine wget -qO- http://host.docker.internal:8000/            # a server on the host's loopback
```

The Docker Engine API (1.48, as Docker 28), for the `docker` CLI and Testcontainers (Testcontainers' Ryuk is served
by the daemon itself):

```bash
rulic daemon &                  # prints DOCKER_HOST, keeps a helper with the kernel loaded ready; containers go on after it ends
export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock
docker run --rm -p 8080:80 -d --name web nginx:alpine && curl -s localhost:8080 | head -4
docker exec web nginx -v; docker logs web; docker rm -f web
dotnet test                    # Testcontainers finds the daemon through DOCKER_HOST
```

Aspire, through the `docker` CLI pointed at the daemon, with the container tunnel off (containers reach the host's
processes at `host.docker.internal`); `samples/Rulidot.Containers.AspireCheck` is an AppHost that checks Redis,
PostgreSQL, nginx and name resolution between its containers by itself:

```bash
export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
cd samples/Rulidot.Containers.AspireCheck && aspire run
```

From .NET:

```csharp
await using var engine = await ContainerEngine.OpenAsync();
await engine.Images.PullAsync("redis:7-alpine");
await using var redis = await engine.Containers.CreateAsync(new ContainerSpec
{
    Image = "redis:7-alpine",
    Ports = [new PortBinding(6379)],         // a free host port
});
await redis.StartAsync();
int port = redis.GetHostPort(6379);
var ping = await redis.ExecAsync(["redis-cli", "ping"]);
```

## Layout

| Project | Contents |
|---|---|
| `src/Rulidot.Runtime` | Wasm parser, Wasm-to-CIL compiler (Reflection.Emit, dynamic or saved assemblies), linear memory, instantiation |
| `src/Rulidot.Host` | The kernel host: WASI, unkernel imports, task switching, IRQs, console, devices (block, vsock, 9p, network, shared memory, virtio-gpu) |
| `src/Rulidot` | The public API: `LinuxMachine`, guest programs, port forwarding, mounts, distro images, the kernel precompiler |
| `src/Rulidot.Cli` | The console CLI (`rulidot`) |
| `src/Rulidot.Kernel` | The `Rulidot.Kernel` package: `kernel/` and the kernel's CPU, laid beside the application that references it (no code of its own) |
| `src/Rulidot.Containers` | Containers (docs/containers.md): image references, the registry client, the image store, sandboxes (a machine per container) and its guest agent, volumes, networks |
| `src/Rulidot.Containers.Cli` | `rulic`, the Docker-like CLI for containers (images, containers, volumes, networks, `cp`, `daemon`) |
| `src/Rulidot.Containers.DockerApi` | The Docker Engine API daemon (an HTTP/1.1 server of its own on a Unix socket, a named pipe or TCP), with Testcontainers' Ryuk emulated |
| `src/Rulidot.Wayland` | A Wayland compositor for the apps behind the guest's relay: the relay's link protocol, the Wayland protocols, buffers, input; platform-independent, no UI |
| `src/Rulidot.Desktop.Windows` | The desktop app for Windows (WPF): boots the guest, serves its Wayland relay, a window per app window |
| `src/Rulidot.Tools.Inspect` | Prints the imports, exports and instruction statistics of a Wasm module as JSON |
| `tests/Rulidot.Runtime.Test` | Compiler unit tests (Wasm modules built in C#) |
| `tests/Rulidot.Host.Test` | Task switcher, block device, vsock, 9p backend, network stack, virtio transport, graphics card and snapshot format unit tests |
| `tests/Rulidot.Test` | Integration tests that boot the kernel (skipped without the kernel), and the host commands' sessions against a scripted kwcmd |
| `tests/Rulidot.Containers.Test` | Containers tests: references, credentials, pulls against a registry in memory, containers in real machines, networks, the Docker Engine API with raw requests and Testcontainers (skipped without the kernel) |
| `samples/Rulidot.Containers.AspireCheck` | An Aspire AppHost that checks itself against `rulic daemon` (not in the solution: it needs the Aspire CLI and the `docker` CLI) |
| `tests/Rulidot.Wayland.Test` | Compositor unit tests against a scripted relay (no guest) |
| `tests/guest` | .NET programs for the guest (runtime checks, an ASP.NET Core app), built into `artifacts/guest` |
| `kernel/` | The kernel (`unkernel.wasm`: upstream's, built with the patches in `patches/`) and its CIL (`unkernel.cil.dll`, and `unkernel.smp.cil.dll` for several CPUs), GPL-2.0, with where their source is (`SOURCE.md`) |
| `upstream/manifest.json` | The upstream commit and release the kernel is built from, and hashes |
| `eng/` | The CLIs' .NET tool and single-file settings (`RulidotTool.targets`), the packages' README (`package/`), `pack.sh` and `publish-binary.sh` for releases; scripts that build and update the kernel, build the Native AOT guest program, fetch the guest SDK and fetch virglrenderer; spikes (`host-commands-spike.cs`, the checks behind docs/host-commands.md) |

## Packages

```bash
eng/pack.sh artifacts/packages -p:Version=0.1.0
```

Releases are made by the Release workflow (`.github/workflows/release.yml`, run by hand with the version): it runs
the tests, packs, builds the binaries below, pushes the packages to nuget.org and creates the GitHub release
`v<version>` with the packages, the binaries and their `SHA256SUMS.txt`.

### Releases: single-file binaries

Each release also has `rulidot` and `rulic` as single self-contained executables for `linux-x64`, `linux-arm64`,
`win-x64` and `win-arm64` (`rulidot-<version>-<rid>.tar.gz`, `.zip` for Windows; no .NET needed), each built and
started on a machine of its platform by the workflow:

```bash
eng/publish-binary.sh rulidot linux-x64 0.1.0 artifacts/binaries
```

The kernel is in the file. The host reads the kernel, its CPU and (for the precompiled kernel) the runtime's
assemblies as files, so the executable extracts its content the first time it starts (about 100 MB, under `~/.net`,
`%TEMP%\.net` on Windows, or `DOTNET_BUNDLE_EXTRACT_BASE_DIR`) and runs from there
(`IncludeAllContentForSelfExtract`, `eng/RulidotTool.targets`).

| Package | Project | License |
|---|---|---|
| `Rulidot.Runtime`, `Rulidot.Host`, `Rulidot`, `Rulidot.Containers`, `Rulidot.Containers.DockerApi` | `src/` (libraries) | MIT |
| `Rulidot.Kernel` | `src/Rulidot.Kernel`: `kernel/` (`unkernel.wasm`, its saved assemblies) and `Rulidot.Kernel.Cpu.dll`, laid as `kernel/` beside the application on build and publish (`buildTransitive`; `RulidotKernelFiles=false` and `RulidotKernelCpuBeside=false` leave them out) | GPL-2.0-only (the CPU GPL-2.0-or-later) |
| `Rulidot.Cli` (`rulidot`), `rulic` | `src/Rulidot.Cli`, `src/Rulidot.Containers.Cli`, as .NET tools with the kernel in them (`eng/RulidotTool.targets`) | MIT and GPL-2.0 |

`Rulidot` depends on `Rulidot.Kernel`, so an application that references it finds the kernel beside itself
(`LinuxMachine.FindKernel`). `Rulidot.Wayland`, `Rulidot.Desktop.Windows` and `Rulidot.Tools.Inspect` are not packed.
The version is `VersionPrefix` in `Directory.Build.props` (`-p:VersionSuffix=preview.1`, or `-p:Version=...`).

The tools are framework-dependent, one package for every machine.

## Tests

```bash
dotnet test
```

The tests run on Microsoft.Testing.Platform (xUnit v3), selected in `global.json`.
The Alpine and Debian integration tests download their images on first run and are skipped when they cannot.
The guest .NET tests run the programs the solution builds into `artifacts/guest`; the Native AOT one needs
`eng/build-guest-aot.sh` first, and the SDK one (minutes long) needs `eng/fetch-guest-sdk.sh` and `dotnet test -- --explicit on`.
The graphics card's 3D tests run where `eng/fetch-virglrenderer` has put the native library and the machine has OpenGL,
and are skipped elsewhere.

## License

Rulidot's own code is under the [MIT license](LICENSE). Everything that comes from elsewhere keeps its upstream
license; [THIRD-PARTY.md](THIRD-PARTY.md) lists what and where:

- Parts of the host are ports of upstream unkernel's JavaScript SDK (MIT, © Pooya Parsa); its notice is in
  THIRD-PARTY.md.
- The kernel in `kernel/` (Linux and the base initramfs with BusyBox) is GPL-2.0, its CPU engine in `kernel/cpu` is
  GPL-2.0-or-later, and so is the kernel's translation to
  CIL (`kernel/unkernel.cil.dll`, `kernel/unkernel.smp.cil.dll`) and any precompiled image built from it: translating Wasm to CIL mechanically does
  not make the result independent of the kernel's license. [kernel/SOURCE.md](kernel/SOURCE.md) says where the
  corresponding source is, and [kernel/COPYING](kernel/COPYING) is the license's text.
- The distro images, crossgen2, virglrenderer and the other things downloaded at run time or by the scripts keep their
  own licenses and are not part of this repository.

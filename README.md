# Nunkernel

Nunkernel runs the Linux kernel of [unkernel](https://github.com/pithings/unkernel) (WebAssembly) on .NET (CoreCLR) by compiling it to CIL.
The upstream JavaScript host is rewritten in C#, so Linux boots from managed code only: no Node.js, no Wasmtime, no native DLLs.

```text
$ dotnet run --project src/Nunkernel.Cli -c Release
[    0.000000] Linux version 7.3.4+ (unkernel@unkernel) (Ubuntu clang version 22.1.8 ...
...
[    0.542974] kwblk: wda: 3 MiB, ro
...
[    1.204305] erofs (device wda): mounted with root inode @ nid 128.
Welcome to Alpine Linux v3.24 on unkernel (aarch64)
~ ⇒ uname -a
Linux unkernel 7.3.4+ #c7a405545d92 Tue Dec  1 05:18:16 UTC 2026 aarch64 Linux
```

The guest user space is aarch64 (Alpine, Debian or the BusyBox base shell), executed by kwemu, the aarch64 user-mode
emulator linked into the kernel.

## Status

Milestones M0–M7 of the design document work, and the precompiled kernel of M8:

- The whole kernel (15,398 functions, 7 MB of code) is compiled to CIL and runs on CoreCLR. The repository carries it
  compiled (`kernel/unkernel.cil.dll`), so it starts without compiling; when that is stale, it is compiled at start-up
  (about 2 s).
  Optionally (`--precompile`) it is precompiled to native code once (ReadyToRun, with crossgen2; about 11 s, then
  cached), so that it starts in a second and kwemu's huge interpreter functions are optimized, which the JIT does not do.
- **Console**: interactive (terminal keys go to the guest tty), scripted or piped input.
- **Block devices** (kwblk): disk image files, in-memory and copy-on-write disks; upstream's distro images (Alpine, Debian)
  boot read-only under an overlay root; the persistent data disk (`/data`) is created from the kernel's template.
- **vsock**: the host end of virtio-vsock. On top of it, guest programs run from the host with their stdin, stdout,
  stderr and exit status (the guest's kwtty server), and TCP ports on the guest's loopback are reachable from the host
  (port forwarding).
- **Network** (kwnet): a user-mode NAT of TCP and UDP over host sockets, with DHCP, DNS and ping to the gateway.
- **Host directories** in the guest: a 9P2000.L server over vsock, read-write or read-only.
- **Guest JIT**: kwemu translates hot guest code into Wasm modules, which the host compiles to CIL in the background and
  installs in the kernel's function table; functions too big for the JIT to optimize are split into several methods;
  released code is unloaded.
- **.NET in the guest**: CoreCLR apps (threads, GC, P/Invoke, sockets, `Process.Start`, ...), Native AOT apps,
  ASP.NET Core (Kestrel, reached from the host through a forwarded port) and even the .NET SDK (`dotnet new`,
  `dotnet build`, `dotnet run`) run on the Debian image as linux-arm64 programs.
- **Linux GUI apps**: a Wayland compositor in C# (`Nunkernel.Wayland`, platform-independent, without a UI of its own)
  serves the guest's Wayland relay over vsock and reads the apps' buffers in place through kwshm (the guest's shared
  memory device). On Windows, the desktop app (`Nunkernel.Desktop.Windows`, WPF) shows each app window as a window of
  its own, with menus and popups, the keyboard and mouse, high DPI and window controls. foot, GTK 3 and weston's
  clients run.
- A public API, `LinuxMachine`.

Not supported yet: host commands run by the guest, pty sessions over vsock, the GPU, sound and the other devices,
SIMD in the guest JIT, SMP, the memory64 kernel, snapshots; the Windows clipboard and input methods for GUI apps.
See [docs/architecture.md](docs/architecture.md).

## Requirements

- .NET 10 SDK or later

The kernel is in the repository: `kernel/unkernel.wasm`, upstream unkernel's kernel built from the source pinned in
`upstream/manifest.json` with Nunkernel's patches to its emulator (`kernel/patches/`: a larger cache of decoded
blocks and a later compile threshold, which make .NET in the guest faster for 23 MiB of its memory, the
interpreter's loop kept apart from its cold paths, a larger exec TLB, and the next block's table entry read ahead), and
`kernel/unkernel.cil.dll`, that kernel compiled to CIL. Both are GPL-2.0 (see [License](#license)).
`eng/build-kernel.sh` builds the kernel from source (Linux; see [kernel/SOURCE.md](kernel/SOURCE.md)). Upstream's own
kernel runs too: `eng/fetch-unkernel.sh` (or `.ps1`) downloads the release's to `artifacts/upstream/unkernel.wasm`,
for `--kernel`.

The saved CIL is tied to the source of `src/Nunkernel.Runtime`. After that changes, the kernel is compiled at
start-up as before, until `eng/update-kernel.sh` (or `eng/update-kernel.ps1`) saves it again.
Distro images are downloaded on first use from the matching upstream release and kept in a cache directory
(`~/.cache/nunkernel`, `%LOCALAPPDATA%\Nunkernel\cache` on Windows, or `NUNKERNEL_CACHE_DIR`).
Precompiled kernels (`--precompile`) go to the same cache. They are built with crossgen2 of the running runtime's version
(the `Microsoft.NETCore.App.Crossgen2.<rid>` package), taken from the NuGet packages folder or downloaded once from nuget.org
(`NUNKERNEL_CROSSGEN2` points at another crossgen2 executable).

## Usage

```bash
dotnet run --project src/Nunkernel.Cli -c Release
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
| `--no-net` | No network. By default the guest is 10.0.2.15, the gateway 10.0.2.2 is the host's 127.0.0.1, DNS is 10.0.2.3 |
| `--net-mtu N` | The MTU handed out by DHCP |
| `--no-vsock` | Do not offer the vsock device (`--exec`, `--forward` and `--mount` need it) |
| `--shm` | Offer kwshm (`/dev/kwshm`: guest shared memory files the host reads in place; the Wayland relay needs it) |
| `--no-jit` | Interpret guest code only (by default kwemu's JIT tier compiles hot code) |
| `--jit-threads N` | Background threads compiling the guest JIT's code (default: the processors less one, four at most) |
| `--jit-local-registers` | Compiled guest code copies the guest's registers into locals when it is entered and back when it is left, as kwemu emits it (slower; by default it works on kwemu's register file directly) |
| `--precompile` | Run the kernel precompiled to native code (ReadyToRun): guest code runs about twice as fast without the guest JIT, a third faster with it, and the kernel boots in a second. The first run builds the image (about 10 s) and downloads crossgen2 once; the image is cached per kernel |
| `--checked-memory` | Check every guest memory access against the bounds. By default 8 GiB of address space is reserved behind the guest memory and accesses are unchecked, which is markedly faster; an access out of bounds (a kernel or JIT bug) then ends the process with an access violation instead of the "trap" exit |
| `--input "TEXT"` | Text to type into the console. `\n` is Enter, `^C` is Ctrl-C, `{N}` waits N seconds |
| `--timeout SECONDS` | Stop after SECONDS (exit code 124) |
| `-v`, `--verbose` | Timings, statistics (the guest JIT's too) and host diagnostics |
| `--save-assembly PATH` | Compile the kernel to CIL, save it as an assembly and exit (what `eng/update-kernel` does for `kernel/unkernel.cil.dll`) |

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --exec 'cat /etc/os-release; id'
```

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --distro none --data data.img
```

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --mount .:/work --exec 'ls -la /work'
```

The exit codes match the upstream CLI: 0 power off, 1 halt, 2 restart, 124 timeout, 253 panic, 254 trap, 255 host error.
With `--exec` the exit code is the command's.

### .NET in the guest

The guest is Linux on arm64, so .NET programs for it are built for `linux-arm64` (`linux-musl-arm64` for Alpine, which
also needs `apk add libstdc++`). The Debian image has everything CoreCLR needs; publish self-contained with invariant
globalization (the images have no ICU) and mount the output:

```bash
dotnet publish MyApp -c Release -r linux-arm64 --self-contained -p:InvariantGlobalization=true -o out
dotnet run --project src/Nunkernel.Cli -c Release -- --distro debian --mem 1024 --mount out:/app:ro --exec /app/MyApp
```

`--precompile` makes such programs start several times faster. `eng/build-guest-aot.sh` shows a Native AOT cross build
(clang, lld and a Debian arm64 sysroot it assembles), and `eng/fetch-guest-sdk.sh` fetches the linux-arm64 SDK for
`--mount artifacts/guest-sdk:/sdk:ro`. See [docs/architecture.md](docs/architecture.md) for what was tested.

### Linux GUI apps (Windows)

```powershell
dotnet run --project src/Nunkernel.Desktop.Windows -c Release -- --run-root "apt-get update && apt-get install -y foot gtk-3-examples" --run foot
```

The desktop app for Windows boots Debian with the Wayland relay (`kw.wayland=1`), kwshm and the network, and opens a window with
the guest's console log and a command box: a command runs in the guest as `user` with the Wayland environment
(`apt-get ...` runs as root), and each window the app opens shows up as a window of its own on the Windows desktop.
Installed packages stay on the data disk (`%LOCALAPPDATA%\Nunkernel\desktop\debian-data.img`), and the log is written
next to it (`desktop.log`).

| Option | Description |
|---|---|
| `--run "COMMAND"` | Run a command once the guest is up (repeatable: each waits for the one before to end) |
| `--run-root "COMMAND"` | The same, as root |
| `--distro NAME\|FILE` | The distro image (default `debian`) |
| `--mem MiB` | Guest memory (default 2048) |
| `--data FILE` | The data disk (default above) |
| `--no-precompile` | Run the kernel compiled at start-up instead of the precompiled one |
| `--verbose` | Log the compositor's protocol traces (window, pointer and state changes) |
| `--control` | Listen on the named pipe `nunkernel-desktop` for commands from scripts: `run`, `windows`, `screenshot DIR`, `stats`, `type TEXT`, `key NAME`, `click X Y` |

### As a library

```csharp
using Nunkernel;
using Nunkernel.Networking;

string alpine = await DistroImages.FetchAsync("alpine");
using var network = new NetStack(new NetStackOptions { HostLoopback = true });

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = "kernel/unkernel.wasm",
    DistroImage = alpine,
    DataDiskPath = "data.img",
    Network = network,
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

// Reach a port on the guest's loopback, or forward a host port to it
using var forward = machine.ForwardPort(8080, 80);

// Mount a host directory in the guest
await using var mount = await machine.MountAsync(".", "/work", readOnly: true);
Console.WriteLine((await machine.ExecuteAsync("ls", ["/work"])).StandardOutput);

await machine.StopAsync();
```

`StartAsync` runs the kernel's saved assembly (`unkernel.cil.dll` next to the kernel, `KernelAssembly`) when it is
current, and compiles the kernel otherwise (`UseKernelAssembly = false` always compiles).
With `Precompile = true`, `StartAsync` runs the precompiled kernel and builds it first when it is not cached
(`KernelPrecompiler.PrecompileAsync` builds it ahead of time).
The guest runs on a guarded memory by default (`GuardedMemory`): 8 GiB of address space is reserved behind it so that
memory accesses need no bounds checks. `GuardedMemory = false` checks every access instead, slower, but a kernel bug
then ends the machine with a trap rather than the process with an access violation.
On Linux that memory asks for large pages (transparent huge pages; 7% off the boot of the .NET SDK benchmark where the
system gives them on request); `NUNKERNEL_HUGEPAGES=0` in the environment leaves the request out.
The repository's apps are built without dynamic PGO (`<TieredPGO>false</TieredPGO>` in the project file), which the
runtime's compile of kwemu's interpreter does better without (6% off the same boot with `Precompile`); a host of
your own gets that by setting the property in its project.
Disks are `IBlockDevice`s: `FileBlockDevice`, `MemoryBlockDevice` (also a copy-on-write overlay over another device) or your own.
The console API (`SendConsoleInput`, `WaitForConsoleOutputAsync`) automates the console expect-style.

## Layout

| Project | Contents |
|---|---|
| `src/Nunkernel.Runtime` | Wasm parser, Wasm-to-CIL compiler (Reflection.Emit, dynamic or saved assemblies), linear memory, instantiation |
| `src/Nunkernel.Host` | The kernel host: WASI, unkernel imports, task switching, IRQs, console, devices (block, vsock, 9p, network) |
| `src/Nunkernel` | The public API: `LinuxMachine`, guest programs, port forwarding, mounts, distro images, the kernel precompiler |
| `src/Nunkernel.Cli` | The console CLI |
| `src/Nunkernel.Wayland` | A Wayland compositor for the apps behind the guest's relay: the relay's link protocol, the Wayland protocols, buffers, input; platform-independent, no UI |
| `src/Nunkernel.Desktop.Windows` | The desktop app for Windows (WPF): boots the guest, serves its Wayland relay, a window per app window |
| `src/Nunkernel.Tools.Inspect` | Prints the imports, exports and instruction statistics of a Wasm module as JSON |
| `tests/Nunkernel.Runtime.Test` | Compiler unit tests (Wasm modules built in C#) |
| `tests/Nunkernel.Host.Test` | Task switcher, block device, vsock, 9p backend and network stack unit tests |
| `tests/Nunkernel.Test` | Integration tests that boot the kernel (skipped without the kernel) |
| `tests/Nunkernel.Wayland.Test` | Compositor unit tests against a scripted relay (no guest) |
| `tests/guest` | .NET programs for the guest (runtime checks, an ASP.NET Core app), built into `artifacts/guest` |
| `kernel/` | The kernel (`unkernel.wasm`: upstream's, built with the patches in `patches/`) and its CIL (`unkernel.cil.dll`), GPL-2.0, with where their source is (`SOURCE.md`) |
| `upstream/manifest.json` | The upstream commit and release the kernel is built from, and hashes |
| `eng/` | Scripts that build and update the kernel, build the Native AOT guest program and fetch the guest SDK |

## Tests

```bash
dotnet test
```

The tests run on Microsoft.Testing.Platform (xUnit v3), selected in `global.json`.
The Alpine and Debian integration tests download their images on first run and are skipped when they cannot.
The guest .NET tests run the programs the solution builds into `artifacts/guest`; the Native AOT one needs
`eng/build-guest-aot.sh` first, and the SDK one (minutes long) needs `eng/fetch-guest-sdk.sh` and `dotnet test -- --explicit on`.

## License

Nunkernel's own code is under the [MIT license](LICENSE). Everything that comes from elsewhere keeps its upstream
license; [THIRD-PARTY.md](THIRD-PARTY.md) lists what and where:

- Parts of the host are ports of upstream unkernel's JavaScript SDK (MIT, © Pooya Parsa); its notice is in
  THIRD-PARTY.md.
- The kernel in `kernel/` (Linux, kwemu and the base initramfs with BusyBox) is GPL-2.0, and so is its translation to
  CIL (`kernel/unkernel.cil.dll`) and any precompiled image built from it: translating Wasm to CIL mechanically does
  not make the result independent of the kernel's license. [kernel/SOURCE.md](kernel/SOURCE.md) says where the
  corresponding source is, and [kernel/COPYING](kernel/COPYING) is the license's text.
- The distro images, crossgen2 and the other things downloaded at run time keep their own licenses and are not part
  of this repository.

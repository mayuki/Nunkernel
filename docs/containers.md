# Containers: research and design

This document is the research and the design for running OCI (Docker) images on Nunkernel: pulling an image,
running it as a container, and connecting that to the ecosystem through a Docker-compatible API, so that
[Aspire](https://aspire.dev) and [Testcontainers for .NET](https://dotnet.testcontainers.org) can use Nunkernel in
place of Docker. Milestones 1 to 7 are built (see [Milestones](#milestones)): images, containers in helper
processes, volumes and files, the Engine API daemon, networks, machines that are taken apart when they end (their
kernel kept for the next one, and helper processes kept ready by the daemon), terminals (`run -it`, `attach`,
`exec -it`), health checks and restart policies, and the `docker` CLI, Testcontainers and Aspire run against it; each part has an *As built* note below. What is marked *verified* was run in this repository's
guest, with the commands in [Reproducing](#reproducing).

## In short

- **It is feasible.** The guest kernel has what containers need: all eight namespaces, cgroup v2 (with the `pids`
  controller, `cgroup.freeze` and `cgroup.kill`), overlayfs, erofs, ext4, loop devices, veth, bridges, seccomp
  filters. Images of linux/arm64 run as they are: the official `alpine`, `redis` and `postgres` images were pulled
  from Docker Hub, unpacked and run in the guest in namespaces of their own, Redis answered the host through a
  forwarded port, and PostgreSQL ran `initdb` and accepted connections 12 s after it was started (3 s with
  `--cpu-native`).
- **One micro-VM per container.** Each container is a `LinuxMachine` of its own (a sandbox), booted on the bundled
  base initramfs (`kw.root=base`, BusyBox and kwbox, no distro image), with the image's layers as read-only disks
  under an overlay and a writable ext4 disk. A machine with one CPU boots and runs a program in 0.3 s with the
  precompiled kernel, four run side by side in one process, and each costs some 95 MiB besides what its guest uses.
  Containers then get their own CPU thread, their own loopback (no port conflicts) and their own memory limit,
  which a shared VM on the UP kernel would not give them.
- **Images are pulled and converted on the host.** A C# client of the OCI distribution API pulls the linux/arm64
  variant (the guest runs aarch64 code only), and each layer becomes an erofs image once, cached by its chain ID.
  Unpacking in the guest works too (the prototype did it, and containers did until milestone 8) but takes seconds
  for `postgres:17-alpine` and a copy of the image on every container's disk.
- **The container is started by the guest's own tools.** A script on the base initramfs assembles the root,
  enters new mount, PID, UTS and IPC namespaces (`unshare`), moves the root in place (`mount --move` and `chroot`:
  `pivot_root` is not allowed out of an initramfs) and runs the entrypoint as PID 1. `docker exec` is `nsenter`
  into those namespaces. Both run over kwtty, so stdio, exit status and signals use what `LinuxMachine` already has.
- **Three layers of API.** A library (`Nunkernel.Containers`: images, containers, networks, volumes), a Docker
  Engine API daemon on top of it (an HTTP/1.1 server of its own on a Unix socket, a named pipe or TCP), and a CLI
  (`nunc`) that a human uses like `docker`.
- **Testcontainers: feasible**, as a client of the Engine API: it pins API version 1.44 and uses some 30 endpoints.
  Its resource reaper (Ryuk) can be emulated by the daemon. What it cannot run is an image without a linux/arm64
  variant: SQL Server (`mcr.microsoft.com/mssql/server`, 2022 and 2025) and the classic Cosmos DB emulator among
  them. *Verified* with Testcontainers 4.17 (milestones 4 and 5): generic containers, networks with aliases, its
  PostgreSQL and Redis modules.
- **Aspire: feasible with the real `docker` CLI** pointed at the daemon (`DOCKER_HOST` or a docker context). Aspire's
  orchestrator (DCP) runs the `docker` executable from `PATH`, checks its version (25 or later) and parses its
  output, so a `docker` look-alike would have to reproduce Docker's output exactly; the daemon only has to answer
  the Engine API as Docker does, `/events` included. Aspire's container tunnel needs `docker build` and a binary of
  the host's architecture, so it is turned off (`ASPIRE_ENABLE_CONTAINER_TUNNEL=false`) and containers reach the
  host through `host.docker.internal`, which the guest's NAT already maps to the host's loopback. *Verified* with
  Aspire 17.0.1 under `aspire run` (milestone 5): Redis, PostgreSQL, nginx, a process on the host and containers
  that reach each other by their resource names, persistent containers across runs.
- **What it costs.** Guest code is emulated: start-up and CPU-bound work take seconds where Docker takes
  milliseconds (the numbers below). There is no `docker build` at first, no IPv6, and bind mounts go through 9p
  (files show as uid 1000, `chown` is ignored).

## What was checked

### The guest kernel

On the repository's kernel with Alpine (`--user root --exec`), then on the base shell (`--distro none`):

| Feature | Result |
|---|---|
| Namespaces | `cgroup ipc mnt net pid time user uts` in `/proc/self/ns`; `unshare -m -u -i -n -p -f --mount-proc` gives PID 1, its own hostname and its own loopback; `unshare -U -r` maps root |
| cgroups | cgroup v2 mounted by the base's `rc`; controllers: `pids` only; `cgroup.freeze`, `cgroup.kill`, PSI files |
| File systems | `overlay erofs ext2/3/4 squashfs 9p fuse tmpfs vfat exfat iso9660` (`/proc/filesystems`) |
| Block | kwblk disks (`/dev/wd*`, at most 16, attached at boot only: the driver has no hot-plug), `/dev/loop-control` and `losetup` |
| Network devices | `veth`, `bridge`, `dummy` created with `ip link add`; `/dev/net/tun`; `ip_forward`; no IPv6; `/proc/net/ip_tables_names` absent |
| Security | seccomp filters (`kill_process ... user_notif ... allow`), full capabilities as root |
| Root | an overlay of the distro image with `pivot_root` working (Alpine); the base shell's root is the initramfs (rootfs), out of which `pivot_root` fails with EINVAL, as on any Linux, so a container root there is moved in place with `mount --move` and entered with `chroot` |
| Tools | BusyBox 1.37 in the base initramfs: `unshare nsenter chroot switch_root pivot_root setpriv losetup mount ip brctl nc tar timeout`; kwbox (`tty serve`, `9p`, `vsock connect/listen`, `growfs`, `hotplug`, ...) |

### Running images (the prototype)

A Python script pulled the linux/arm64 manifests and layers from Docker Hub, the directory was mounted into the guest
(9p), and a shell script on the base shell unpacked the layers onto a tmpfs (`tar -xzf` per layer, whiteouts
removed), set up `/proc`, `/sys`, `/dev`, `/tmp` and `resolv.conf`, and ran the image's entrypoint and command in
`unshare -m -u -i -p -f` with the root moved in place and the image's working directory. 4-core x64 host,
precompiled kernel, `--mem 1024` (2048 for PostgreSQL); one run each:

| Image | What ran | Result |
|---|---|---|
| `alpine:3.21` | `cat /etc/os-release; ps; wget http://example.com` | PID 1 in its namespace, its own hostname, the NAT works; 2.3 s from the host's command line to exit, the CLI's start included |
| `redis:7-alpine` | `docker-entrypoint.sh redis-server` (which `chown`s `/data` and drops to `redis` with su-exec) | listening; the host's `PING`, `SET`, `GET` through `--forward 16379:6379` answered `+PONG +OK v` |
| `postgres:17-alpine` | `docker-entrypoint.sh postgres` with `POSTGRES_PASSWORD` (initdb, then the server) | ready 12 s after the start; 3 s with `--cpu-native`. Unpacking its 296 MB in the guest took 15 s (9 s with `--cpu-native`) |
| `redis:7-alpine` (running) | `nsenter -t PID -m -u -i -p -r -w sh -c ...` from the base shell | the exec sees the container's PIDs (it is PID 11, the container's init PID 1), hostname and root; `setpriv --reuid=999 --regid=1000` switches the user; SIGTERM to PID 1 without a handler is ignored (as in Docker), SIGKILL ends it |

Things the prototype showed that the design takes care of: an image's `WorkingDir` must be applied (Redis's
entrypoint `chown`s the current directory, which was `/`); the guest's default `RLIMIT_NOFILE` is 4,096 (Redis
lowered `maxclients`; Docker gives 1,048,576); IPv6 sockets fail (`errno 97`), which images tolerate.

Not verified: [crun](https://github.com/containers/crun) (a static arm64 binary of 1.8 MB) as the guest's OCI
runtime. Running it in the guest was refused by this session's permission policy, so whether kwemu runs it (it uses
`clone3`, the new mount API, and copies itself to a memfd) is open.

### Machines in one process

A file-based app (`#:project src/Nunkernel`) started machines with `kw.root=base`, 512 MiB and the precompiled
kernel, and ran a shell loop of 20,000 iterations in each:

| | Wall time | Working set | Threads |
|---|---|---|---|
| 1 machine | 3.3 s | 164 MiB | 50 |
| 4 machines at once | 4.5 s | 447 MiB | 161 |

Starting and stopping machines one after another (`ExecuteAsync("true")`, 256 MiB) takes 0.27–0.39 s each, and the
process grows by about 85 MiB a machine (145 MiB after the first, 2,047 MiB after the 24th): kernel load contexts are
never unloaded (`KernelLoadContext`), and the threads of a stopped machine's tasks, with its memory, stay until
the process exits (architecture.md, Exit). From the 17th machine on, a start takes 1.2 s: past
`KernelHost.MaxCpus` loads, the precompiled image is loaded again without its native code and the JIT compiles the
kernel. A host that runs machines for a long time (the daemon) needs either the kernel's instances reused or a
process per machine: see [Processes](#processes). (Milestone 6 made the first: a disposed machine is taken apart and
its kernel taken by the next machine; 24 machines one after another leave the process at 134 MiB, and each starts in
0.18 s.)

### Images for linux/arm64

The registries' indexes, read on 2026-12-10:

| Image | linux/arm64 |
|---|---|
| `postgres`, `redis`, `valkey/valkey`, `rabbitmq`, `mongo`, `mysql`, `mariadb`, `nginx`, `nats`, `apache/kafka`, `confluentinc/cp-kafka`, `docker.elastic.co/elasticsearch/elasticsearch`, `quay.io/keycloak/keycloak`, `datalust/seq`, `axllent/mailpit`, `ollama/ollama`, `qdrant/qdrant`, `ghcr.io/microsoft/garnet` | yes |
| `mcr.microsoft.com/azure-storage/azurite`, `.../azure-messaging/servicebus-emulator`, `.../azure-messaging/eventhubs-emulator`, `.../cosmosdb/linux/azure-cosmos-emulator:vnext-preview`, `.../dotnet/aspire-dashboard`, `.../azurelinux/base/core:3.0` | yes |
| `testcontainers/ryuk:0.14.0`, `testcontainers/sshd:1.4.0` | yes |
| `mcr.microsoft.com/mssql/server:2022-latest` and `:2025-latest`, `mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:latest` | **no** (linux/amd64 only) |

The guest's user space is aarch64 code run by kwemu (or the guest CPU engine), and neither runs x86 code, so
images without a linux/arm64 variant are refused at pull time, as Docker on an arm64 machine without emulation
refuses them.

## Goals and non-goals

Goals, in order:

1. An embedded API: a .NET program pulls an image and runs, inspects, execs into, stops and removes containers,
   with ports, environment, volumes, bind mounts and networks, without Docker installed and without native code.
2. A CLI, `nunc`, that a human uses like `docker` (`pull`, `run`, `ps`, `exec`, `logs`, ...).
3. A Docker Engine API daemon complete enough for Testcontainers for .NET and, through the real `docker` CLI, for
   Aspire's run mode (`aspire run`, `dotnet run` of an AppHost).

Not goals (now): images of other architectures; `docker build` and BuildKit (later, see Milestones); Swarm,
plugins, checkpoints; Docker Compose beyond what the Engine API gives the `docker compose` plugin for free;
isolation against a hostile guest beyond what the machine already gives.

## Architecture

```text
 Aspire (DCP) ── docker CLI ──┐
 Testcontainers (Docker.DotNet)┼─► Docker Engine API daemon     Nunkernel.Containers.DockerApi (HTTP/1.1:
 nunc (CLI) ───────────────────┘   (unix socket / npipe / tcp)   versioned routes, hijacked streams, events, Ryuk)
 a .NET program ─────────────────────────┐        │
                                         ▼        ▼
                              ContainerEngine                    Nunkernel.Containers
            ┌──────────────┬──────────────┼──────────────┬───────────────┐
        ImageStore     Containers      Networks        Volumes        Events, logs
   (registry client,  (records,      (virtual nets,  (ext4 images,
    content store,     state, logs)   DNS, routing)   9p binds)
    layers → erofs)        │
                           ▼
                    ContainerSandbox  ── one per running (or created) container
                     LinuxMachine (kw.root=base, generated initramfs with the agent)
                       disks: rw ext4, volumes, the layers' erofs images (one disk)
                       NetStack with a ContainerNetworkBackend (DNS, routes to other sandboxes)
                       kwtty: the container's main process, exec, port forwards, 9p binds
                           ▼
                    guest: /kw/ctr scripts → losetup, overlay, mounts → unshare → mount --move, chroot → entrypoint
```

### Why a machine per container

| | A machine per container | One shared machine, containers as namespaces |
|---|---|---|
| CPU | each container runs on its own host thread (the UP kernel) | every container shares the UP kernel's one thread, or the SMP kernel's CPUs, which cost more per program (architecture.md, Several CPUs) |
| Ports | each container has its own loopback; the host forwards to it | containers share the guest's network, or each needs a netns, a veth and a relay for every published port |
| Limits | `--memory` is the machine's memory, `--cpus` its CPUs | the guest has no memory or CPU controller (only `pids`) |
| Disks | known at create time, attached at boot | the driver cannot add disks after boot, so layers pulled later need another path (9p, or a disk that grows) |
| Faults | a guest panic ends one container | it ends all of them |
| Cost | ~95 MiB and a kernel load per container; the guest JIT warms up per container | one kernel; the JIT's code is shared by containers of the same image |
| Precedents | Kata Containers, Apple's Containerization framework | Docker Desktop, Podman machine, Colima |

The first column is what Docker semantics need with the least work in the guest, and what makes parallel containers
(Testcontainers runs them by the dozen) actually run in parallel. The guest agent is written so that it could later
run several containers in one machine (a pod: `--network container:X`), but nothing depends on that.

### The sandbox

A sandbox is a `LinuxMachine` built for one container:

- **Kernel and root.** The bundled kernel with `kw.root=base` on the command line: the base initramfs's `init` skips
  the distro image and runs BusyBox `init`, whose `inittab` starts `kwbox tty serve` (kwtty on vsock port 1022). The
  initramfs is the bundled one with a second cpio archive appended (the kernel unpacks concatenated archives) that
  adds `/kw/ctr/` (the agent's scripts) and the container's spec files. Building a newc cpio in C# is a few dozen
  lines.
- **Disks.** `wda` is the image's layers (below), `wdb` the container's writable layer (an ext4 image made from the
  kernel's data disk template, `KwsparseImage`, 4 GiB sparse, its label patched so that `init` does not mount it on
  `/data`), `wdc` and on its named volumes. At most 16 disks.
- **Memory and CPUs.** `--memory` (default 1 GiB: images like PostgreSQL need more than the base's 256 MiB), `--cpus`
  (default 1).
- **Network.** A `NetStack` of its own (user-mode NAT; `HostLoopback`), with a backend that resolves and routes the
  names of the container's networks (see [Networking](#networking)).
- **Guest code.** The engine's options choose the precompiled kernel and `--cpu-native` for every sandbox.
- **When it boots.** At `create`, not at `start`: a created container's machine is up with its root assembled and
  waits for `start`. Clients copy files into created containers (Testcontainers and Aspire both do, between create
  and start), may exec before start, and the 0.3 s boot overlaps with the client's next request. A created
  container left alone is shut down after a while and booted again when needed. An exited container has no
  machine: `start` boots a new one on the same disks, so its writable layer survives (Docker semantics), and
  `docker cp` from it boots one without starting the entrypoint.

**As built in milestone 2** (`Sandboxes/Sandbox.cs`), simpler than the above until the erofs layers come:

- The bundled initramfs as it is, with `kw.root=base`; the agent's two scripts (`Sandboxes/Agent/agent.sh` and
  `exec.sh`, embedded resources) are written to `/run/kw-ctr/` over kwtty after the boot, not appended as a cpio.
- One disk, the container's `rw.img`: the data disk template (ext4, label `kwdata`) made 16 GiB sparse. The base
  `init` mounts it on `/data` and grows the file system to the file (`kwbox growfs`). The image's layers are
  unpacked into `/data/rootfs` at the first start: the host decompresses each layer and streams the plain tar into
  `tar -x` in the guest, after removing what the layer's whiteouts delete (they are read on the host first). A
  marker file names the image, so later starts skip the unpack, and the files the container wrote survive.
  (Milestone 8 replaced this with the layers' erofs images under an overlay; see Images, As built in milestone 8.)
- The machine boots at `start`, not at `create`, and runs until the main process ends. About 0.6 s to boot with the
  precompiled kernel cached; alpine unpacks in 0.2 s. PostgreSQL is ready 17 s after `run`, initdb included.
- One `NetStack` per sandbox (`HostLoopback`); published ports are `PortForward`s on 0.0.0.0 unless an address is
  given, as in Docker.
- (Milestone 3) Volumes are further disks, `wdb` and on, in the order of the container's volume mounts, made from the
  same template but labelled `kwvol` so that `init` takes only the container's disk for `/data`. The agent mounts
  each on `/run/kw-ctr/vol/N` (growing it to its file), host directories come over 9p (`LinuxMachine.MountAsync`) to
  `/run/kw-ctr/bind/N`, and the container's init binds them, and mounts the tmpfs, into the root before it moves the
  root onto `/`. `start` returns once the init's root is the container's (the agent waits for it in the guest), so
  an exec or a copy right after it finds the mounts in place.

### Images

**References.** `[registry/]repository[:tag][@digest]` with Docker's normalization: no registry means `docker.io`,
a single name on Docker Hub gets `library/`, no tag and no digest means `latest`, and Docker Hub is reached at
`registry-1.docker.io` (`ImageReference`, in the skeleton).

**Pulling.** The OCI distribution API (v2): `GET /v2/<name>/manifests/<ref>` with the OCI and Docker media types
in `Accept`, an image index (or Docker manifest list) resolved to `linux/arm64` (variant `v8` or none), then the
manifest, the config and the layers (`GET /v2/<name>/blobs/<digest>`), each checked against its digest.
Authentication: anonymous bearer tokens from the realm of `WWW-Authenticate`, basic and bearer credentials from
`~/.docker/config.json` (`auths`, `credHelpers`, `credsStore`: the helper `docker-credential-<name> get`), and,
through the daemon, the client's `X-Registry-Auth`. Media types: OCI and Docker v2 schema 2; layers `tar`,
`tar+gzip` and `tar+zstd` (`ZstandardStream`, in `System.IO.Compression` from .NET 11; on .NET 10 zstd layers are
refused). Schema 1 manifests and foreign (non-distributable) layers are refused.

**Store.** Under the engine's directory (`NUNKERNEL_CONTAINERS_DIR`; default `~/.local/share/nunkernel/containers`,
`%LOCALAPPDATA%\Nunkernel\containers` on Windows), not the download cache, since containers and volumes are data:

```text
blobs/sha256/<hex>          manifests, configs and compressed layers as pulled (kept for push and save; prunable)
layers/<chain-id hex>.erofs layers converted for the guest (.unsupported: one that cannot be, and why)
images.json                 images (ID = config digest, manifest, tags, digests pulled by, layers) and layers checked
pulls/<random>.txt          the blobs of a pull in progress, which garbage collection keeps
containers/<id>/            container.json (spec and state), rw.img, layers (its root is made of them), log (JSON
                            lines), archives to apply at start
volumes/<name>/             volume.json, volume.img
networks/<id>.json
run/docker.sock             the daemon's socket (Linux, macOS)
```

The store is shared by the daemon and in-process users of the library; writes take a lock file per area.

**Layers for the guest.** Each layer is converted once, while it is pulled, into an erofs image: the tar stream
(`System.Formats.Tar`: PAX and GNU long names, hard links, devices, `SCHILY.xattr.*`) is decompressed, its diff ID
checked against the config's `rootfs.diff_ids`, file data written to the image as it comes, and the metadata
(extended inodes with uid, gid, mode and mtime; directories; xattrs; inline symlinks) after it. OCI whiteouts become
overlayfs ones: `.wh.NAME` a character device 0/0 named `NAME`, `.wh..wh..opq` the directory's
`trusted.overlay.opaque=y`. The writer is uncompressed erofs only, a few hundred lines; tests check it against
`fsck.erofs` from erofs-utils where it is installed and by mounting it in the guest. This is what containerd's erofs
snapshotter does, and erofs is what the distro images already are.

**The root in the guest.** The layers of an image are one disk: a `CompositeBlockDevice` (new) that lays the
layers' erofs files end to end at aligned offsets, read in place. The agent attaches each with
`losetup -r -o OFFSET` and mounts it, and the root is
`overlay lowerdir=lN:...:l1,upperdir=/kw/rw/upper,workdir=/kw/rw/work`. Layers are shared between images and never
copied. (Until the erofs writer exists, the first milestone unpacks the layers in the guest onto the writable
disk at the container's first start, as the prototype did.)

**As built in milestone 8** (`Images/Erofs.cs`, `Sandboxes/LayerDisk.cs`, the agent's `layers`):

- `ErofsLayerWriter` reads the tar once (`TarReader`, no copy of the data): each file's whole blocks go to the
  image as they come, its tail is kept (in memory, past 32 MiB in a temporary file) and written inline after its
  inode where it fits in the inode's block (a tail of 4033 to 4095 bytes gets a block of its own instead), and
  the metadata follows the data: an extended inode for every file (owner, mode with setuid and sticky bits, mtime
  to the nanosecond, links), extended attributes inline (`user.`, `security.`, and `trusted.` but overlayfs' own;
  not ACLs), directories' entries sorted by their bytes as the kernel's lookup needs, and the root at nid 1. Hard
  links share an inode; one to a file the layer does not have (OCI allows a lower layer's) makes the layer
  unsupported, and such an image's containers unpack their root instead. A directory the tar does not list (only
  files in it) takes the attributes it has in the layers below, read back with `ErofsReader` (overlayfs' view:
  whiteouts and opaque directories hide what is under them), or 0755 root's, as unpacking the layers one over the
  other would leave it. An image is named by its layer's chain ID (the layers below are part of what it is),
  written to a temporary file and moved into place, so that two processes making it at once both get it, and
  deleted by the garbage collection of `rmi` and `image prune` once no image has the chain. Tests read images back,
  check them with `fsck.erofs --extract` (erofs-utils, where installed) against the tar's files, and mount them in
  the guest.
- A pull makes the images after the downloads, lowest layer first, and reports Docker's `Extracting` with the bytes
  of the tar read (`PullProgressKind.Extracting`); a layer's `Pull complete` comes after it. An image pulled
  before is converted at its first container's start. `postgres:17-alpine`'s 295 MB layer takes 1.4 s.
- The container's machine gets the images as one more disk after the volumes' (`LayerDisk`: the files opened
  shared and read in place, so a container has at most 14 volumes), and the agent's `layers DEV OFFSET...` binds
  each to a loop device (`losetup -r -o`), mounts it read-only (`erofs`), and mounts the overlay on
  `/data/rootfs` with its upper and work directories on the container's disk (`/data/upper`, `/data/work`,
  `index=off`). The rest of the agent (`extract`, `archive`, `stat`, `init`) works on `/data/rootfs` as it did.
  `/data/kw-layers` on the disk and `containers/<id>/layers` on the host say that the container's root is made of
  the layers, so its later starts mount them again (making images that went missing); a container with a disk and
  no such file (made before) keeps its unpacked root, and `ContainerEngineOptions.ShareImageLayers`
  (`NUNKERNEL_CONTAINERS_SHARED_LAYERS=0`) makes new containers unpack theirs as before.
- Renaming a directory of a lower layer fails with `EXDEV` (the overlay's `redirect_dir` is off, as Docker's
  overlay2 has it by default) and `mv` copies instead.

`postgres:17-alpine` in process (4 CPUs, Debug build, precompiled kernel; `postgres --version`, so that the
entrypoint returns at once):

| | 1st container | 2nd and 3rd | Its disk |
|---|---|---|---|
| Unpacked | 5.65 s | 5.19 s | 342 MB |
| Shared layers | 2.40 s (the layers converted at this start: an image pulled before) | 1.40–1.51 s | 15 MB |

The layers take 306 MB once, for every container. PostgreSQL itself (`run -d` to the second "ready to accept
connections", initdb included) is ready in 13.9 s instead of 18.7 s, with 143 MiB of the guest's page cache in use
instead of 373 MiB (the unpacked root's files went through it). The loop devices read the disk through its page
cache (BusyBox's `losetup` cannot ask for direct I/O), so a file's data can be cached twice; that has not shown in
the numbers.

**What the engine keeps per image:** the config's `Env`, `Entrypoint`, `Cmd`, `WorkingDir`, `User`,
`ExposedPorts`, `Volumes`, `Labels`, `StopSignal`, `Healthcheck`, for inspect and for creating containers.

### The guest agent

The first agent is shell, on the base initramfs's BusyBox, in `/kw/ctr/`, run over kwtty as root. The pieces it uses
are the ones verified above.

- **`start`** is the container's main process. kwtty's OPEN carries the arguments (entrypoint and command, so no
  shell quoting) and the environment exactly; the spec (user, working directory, hostname, mounts, rlimits) is in
  files of the generated initramfs. It assembles the root (loop devices, erofs, ext4, overlay), mounts the volumes
  and the bind mounts (`kwbox 9p` for host directories) and `tmpfs` mounts into it, fills an empty new volume from
  the image's content at its path (Docker's copy-up), writes `/etc/hosts`, `/etc/hostname` and
  `/etc/resolv.conf`, extracts the archives that were copied in before the start, then
  `exec unshare -m -u -i -p -f /kw/ctr/init "$@"`.
- **`init`** (PID 1 of the new PID namespace until it execs) mounts `proc`, `sysfs`, a `tmpfs` `/dev` with the
  standard device nodes, `devpts`, `/dev/shm` and `mqueue` in the root, moves the root onto `/`
  (`mount --rbind R R; cd R; mount --move . /`), raises `RLIMIT_NOFILE` to 1,048,576, and execs the entrypoint
  under `chroot` in the working directory, as the image's or the request's user. The entrypoint is then PID 1, as
  in Docker. The user is set from inside the new root with the base's BusyBox, copied into the container's `/dev`
  tmpfs (`/dev/.kw/busybox`, so the image needs no shell of its own): `exec.sh` resolves `USER[:GROUP]` or
  `UID[:GID]` against the image's `/etc/passwd` and `/etc/group` as Docker does (exit code 126 and Docker's message
  for an unknown user, 127 for a command not in `PATH`), sets `HOME` from the user, then runs
  `nsenter -F -S UID -G GID -- CMD` under `env -i` with exactly the container's environment. (BusyBox `setpriv`
  lacks `--reuid`.) Supplementary groups are cleared, not set from `/etc/group` (milestone 7).
- **Exec** is `nsenter -t PID -m -u -i -p -r -- /dev/.kw/busybox sh /dev/.kw/exec.sh ...` over a kwtty session of
  its own: the same `exec.sh` as the main process, so the user, working directory and environment follow the same
  rules.
- **Signals.** `docker stop` sends the image's `StopSignal` (SIGTERM by default) to the container's PID 1
  (`kill -SIG PID` over kwtty), waits the timeout, sends SIGKILL, and if the main process still has not ended the
  host powers the machine off. When the main process ends, kwtty reports its exit status (or signal: exit code
  128+N) and the machine is stopped.
- **Network.** The container stays in the machine's network namespace: its `eth0`, its loopback. A port published
  on the host reaches the guest's 127.0.0.1, where a server bound to 0.0.0.0 or 127.0.0.1 accepts it, and a
  container's `/proc/net/tcp` shows its own listeners (Testcontainers' internal port check reads it).
- **Pause** freezes the container's cgroup (`cgroup.freeze`); **top** is `ps` in the namespace.
- **Terminals** (milestone 7). A container or exec with `Tty` runs on a pseudo-terminal of kwtty (no PIPES; see
  architecture.md, vsock and guest programs): the size from `ConsoleSize` (80x24 without one), `TERM=xterm` added
  as Docker adds it unless the environment sets `TERM`. `init` bind-mounts the machine's `/dev/pts` into the root
  (Docker's options there too: `gid=5,mode=620,ptmxmode=666`), so the terminal kwtty opened is the container's
  `/dev/pts/0`; a new devpts instance (the fallback) would not show it. kwtty's session leader is the agent's
  shell, so `exec.sh` runs the program under `setsid -c` when its stdin is a terminal: the program leads a session
  of its own with the terminal as its controlling one, and Ctrl-C reaches it (and not the agent's shell, which
  would otherwise end the session with exit code 4).

What shell cannot do well: supplementary groups and capability sets for the user (`nsenter -S/-G` would set uid and
gid only; Docker also sets the user's groups from the image's `/etc/group` and a default capability set), seccomp
profiles, and anything that needs a long-lived process watching the container (health checks run from the host,
so this is not urgent). Two candidates replace it later, behind the same host interface: crun with an OCI runtime
spec generated on the host (not yet run in the guest), or an agent of our own in C#, built with Native AOT for
linux-arm64 (`eng/build-guest-aot.sh` already cross-builds one; such a program starts in well under a second in the
guest).

### Networking

**Out.** Each sandbox's `NetStack` gives the container `10.0.2.15`, a gateway and DNS, and terminates its TCP and
UDP on host sockets: the container reaches what the host process reaches.

**To the host.** `host.docker.internal`, `gateway.docker.internal`, `host.containers.internal` and
`host.testcontainers.internal` resolve to the gateway, 10.0.2.2, which `HostLoopback` maps to the host's 127.0.0.1,
as Docker Desktop and OrbStack map `host.docker.internal` (Aspire's projects listen on the host's loopback).

**In: published ports.** `-p HOSTIP:HOSTPORT:PORT` is a `PortForward`: a host listener (127.0.0.1 or the given
address; a free port when HOSTPORT is empty or 0, which is how Testcontainers and Aspire publish everything) whose
connections go over vsock to the guest's 127.0.0.1:PORT (kwtty CONNECT). `-p ...:PORT/udp` is a `UdpPortForward`
on the sandbox's `NetStack` (see As built in milestone 9): the guest's server gets the datagrams from the gateway.

**Between containers.** Docker networks are the engine's: a network has an ID, a name, a subnet (172.18.0.0/16 and
on), and members with an IP, a name and aliases. A sandbox's `NetStack` gets a `ContainerNetworkBackend` (an
`INetworkBackend`) that wraps `SocketNetworkBackend`:

- `LookupAsync(name)`: a container name, hostname or alias on one of this container's networks resolves to that
  container's IP; anything else goes to the host's resolver. (The guest's DNS server, 10.0.2.3, asks the backend.)
- `Connect(ip, port)`: an IP of a container on a shared network is connected over vsock to that container's
  sandbox (`ConnectGuestAsync(port)`), which needs no packet routing between machines: `NetStack` terminates the
  TCP connection anyway, since the address is not on its subnet. Other addresses go to host sockets.

So `postgres:5432` from one container reaches PostgreSQL in another with names and aliases, which is what Aspire
(`<resource>.dev.internal`) and Testcontainers (network aliases) use. UDP takes the same route without vsock: the
backend opens a flow into the other container's `NetStack` (milestone 9). What it does not give: the container's own
`eth0` says 10.0.2.15 while inspect says 172.18.0.N, so software that announces its own IP to its peers (Kafka's
advertised listeners left to default, cluster protocols) does not work yet.
`NetStack` with a configurable subnet (DHCP handing out the network IP, ARP answered for the peers) is the next
step, and an Ethernet switch between the stacks the one after.

**As built in milestone 5** (`Networks/NetworkService.cs`, `Networks/ContainerNetworkBackend.cs`):

- **Networks** are the engine's (`ContainerEngine.Networks`, `networks/networks.json` in the store, shared between
  processes like the other stores). `bridge` always exists (172.17.0.0/16, gateway 172.17.0.1, Docker's options of
  the default bridge); `host` and `none` are listed by the daemon and the CLI as Docker lists them, and
  `--network none` isolates a container, but `--network host` and `container:NAME` are refused. A user network
  gets the next free /16 of 172.18 to 172.31, then a /20 of 192.168, or the subnet and gateway asked for (refused
  when it overlaps another network or the NAT's 10.0.2.0/24); `--internal` networks have no way out. Addresses are
  given from .2 up, or as asked (`--ip`, `IPAMConfig.IPv4Address`).
- **A container** joins its networks when it is created (`ContainerSpec.NetworkMode` and `Networks`, from Docker's
  `HostConfig.NetworkMode` and `NetworkingConfig.EndpointsConfig`), and can be connected and disconnected later,
  running or not. Its `eth0` stays 10.0.2.15; its primary network's address is added to `lo` (`ip addr add
  ADDR/32 dev lo`) and its hostname maps to that address in `/etc/hosts`, so a server that binds the address, or
  a program that resolves its own name, sees it.
- **Routes** (`ContainerNetworkBackend`, the `INetworkBackend` of each sandbox's `NetStack`): the gateway of one of
  the container's networks and loopback go to the host's 127.0.0.1; the address of a running container on a
  network both are on is a connection into that container's guest (`ContainerService.ConnectPortAsync`:
  `LinuxMachine.ConnectGuestAsync` when the sandbox is in this process, otherwise the helper's `connect` request,
  which relays the bytes both ways with half-closes); any other address in a network's subnet is unreachable
  (refused at once, not a timeout); everything else goes to host sockets, unless the container is on `none` or
  on internal networks only. UDP to a container on a shared network goes into its guest (milestone 9, below).
- **Names** (the guest's DNS server, 10.0.2.3, asks the backend): the names, aliases and ID prefixes (12
  characters or more) of the running containers on the container's user-defined networks, without regard to case,
  as Docker's embedded DNS answers; on `bridge`, addresses only, as on Docker's default bridge.
  `host.docker.internal` and `gateway.docker.internal` answer 10.0.2.2; other names go to the host's resolver.
- **Not yet:** the network address on `eth0` (above), IPv6, `--network host` and `container:`, `--dns` options,
  and `/etc/hosts` entries for networks connected after the start.

**As built in milestone 9: UDP** (`NetStack.OpenInboundUdp`, `UdpPortForward` in `Nunkernel.Host`;
`Networks/PeerDatagrams.cs`, `ContainerNetworkBackend.OpenUdp`, the helper's `udp` request):

- **Inbound flows.** A `NetStack` takes UDP from the host as well as giving it out: `OpenInboundUdp(source, port,
  events)` is a flow whose datagrams reach the guest's port from `source` (as the guest sees it: the gateway, or an
  address outside 10.0.2.0/24), and the guest's datagrams to that source go back to `events` before any route is
  looked up. It lives with the guest's own flows: idle for 60 s it expires, and the oldest goes beyond 256 flows.
  No relay runs in the guest, so its server sees a real source address and port (TCP, through vsock, sees
  127.0.0.1).
- **Published UDP ports** (`-p [IP:][HOSTPORT:]PORT/udp`, `PortBindings` `"PORT/udp"`, `PublishAllPorts` of an
  image's `EXPOSE PORT/udp`): a host UDP socket per binding (`Sandbox.ForwardUdp`, in whichever process runs the
  machine), and a flow for each client address and port, from 10.0.2.2 and a source port of its own, so answers go
  back to the client that asked. Inspect, `ps`, `port` and the Engine API show `PORT/udp` as Docker does;
  `Container.GetHostPort(port, "udp")` gives the host port.
- **Between containers.** A datagram of the guest to the address of a running container on a shared network
  (`ContainerNetworkBackend.OpenUdp`, given the guest's source port) becomes a flow into that container's
  `NetStack`, from this container's address on the network and the guest's own port: the other guest sees
  `172.18.0.N:PORT` as Docker would show it, and its answers come back on the flow. The other machine is reached as
  TCP reaches it (`ContainerService.OpenPeerUdpAsync`): directly when it runs in this process, otherwise through its
  helper's `udp` request, which carries one datagram per frame (type 3) both ways. A stack reports a flow's events
  under its lock, so both directions are queued (`DatagramQueue`, 256 datagrams, then dropped as a full socket
  buffer drops them) and no thread holding one stack's lock waits for another's. A container that is gone answers
  with ICMP port unreachable; one that does not listen on the port gets the datagrams and drops them.
- **Not yet:** broadcast and multicast between containers, and ICMP errors of the receiving guest (its port
  unreachable) passed back to the sender.

### Volumes, bind mounts, files

- **Named and anonymous volumes** are ext4 images (from the same template, 4 GiB sparse) attached as disks, so
  ownership, permissions, hard links and `fsync` behave (PostgreSQL insists that its data directory belongs to it,
  which 9p cannot give). An image's `VOLUME` paths get anonymous volumes, as in Docker, removed with the container
  by `rm -v`. A volume is in one running sandbox at a time; a second container that mounts a volume in use fails
  (Docker allows it; rare in the targeted uses).
- **Bind mounts** of host directories are 9p (`P9Server`, `kwbox 9p`), with its limits: every file shows uid and
  gid 1000, `chown` is ignored, no hard links, no device files. Windows paths (`C:\src`) are accepted as sources.
- **tmpfs mounts** are tmpfs in the guest.
- **Copying files** (`docker cp`, `PUT/GET /containers/{id}/archive`): into a running or created container, the tar
  stream goes to `tar -x` in the guest over kwtty (the created container's machine is up); reading one is
  `tar -c` there, with the `X-Docker-Container-Path-Stat` header from a `stat` of the path. For an exited
  container a machine is booted without the entrypoint.

**As built in milestone 3** (`Volumes/VolumeService.cs`, `Sandboxes/DataDisk.cs`, `ContainerService`):

- A volume is `volumes/<name>/volume.json` and `volume.img`, the image made at its first use (16 GiB sparse, like
  the container's disk; `volume ls` and `prune` count the bytes it takes on the host, not its length). A new
  volume is emptied and marked by the agent, and the container's init copies what the image has at the mount path
  into it before binding it (Docker's copy-up), once.
- `volume.lock` is held by the machine that has the volume attached: a second container that starts with a volume
  in use fails with `VolumeInUseException`, as `volume rm` of a volume a container (running or not) refers to does.
  A container's exit is recorded only after its machine has synced and let go of its disks, so whoever waits for
  it can start it again or use its volumes at once.
- Anonymous volumes (`-v /path`, `ContainerMount.Volume(null, ...)`) have 64-digit names and go with their
  container on `rm -v` and with `--rm`; named ones stay.
- Copying into a container that is not running is kept in `containers/<id>/archives/` and extracted at its next
  start (or before a copy out of it), the directory made if missing, so a copy between create and start costs no
  machine. Copying out of a stopped container boots a machine (0.3 s, 256 MiB) on its disk.
- Not yet: an image's `VOLUME` paths get no anonymous volumes (they are plain directories of the container's disk);
  copying out of a stopped container sees its own files, not what its volumes and bind mounts hold, and copying
  into a stopped container under a volume's mount point lands below the mount (except into a new volume, which
  copy-up then fills). (The erofs layers planned here came in milestone 8.)

### Logs, events, health

The host keeps each container's stdout and stderr as JSON lines (`{"log","stream","time"}`, Docker's json-file
format) next to its record; `logs` reads them with `follow`, `since`, `until`, `tail` and `timestamps`. The engine
raises Docker's events (container `create`, `start`, `die` with `exitCode`, `stop`, `kill`, `destroy`, `pause`,
`health_status`; network `create`, `connect` and `disconnect` with the `container` attribute, `destroy`; volume and
image events), which `/events` streams with filters. A `HEALTHCHECK` (image or request) runs from the host as an
exec on its interval and sets `State.Health`.

**As built in milestone 7** (`Containers/ContainerHealth.cs`, `ContainerService`):

- **Health checks.** `ContainerSpec.HealthCheck` over the image's `Healthcheck` (Docker's merge: the request's
  fields, the image's for those it leaves unset; `ContainerHealthCheck.None` for `--no-healthcheck`), checked as
  Docker checks it (`CMD`, `CMD-SHELL` in the image's `Shell` or `/bin/sh -c`, `NONE`; durations of 1 ms or more,
  retries not negative). The process that runs the container (the in-process engine, or its helper) runs the check
  as an exec, with the container's user, environment and working directory, first after one interval, then on each
  interval (the start interval in the start period): exit code 0 passes, anything else fails, and a check that takes
  longer than the timeout is killed and fails with exit code -1 and Docker's `Health check exceeded timeout (30s)`.
  The health is Docker's: `starting` from the start (the log of the runs before kept), `healthy` at a pass,
  `unhealthy` once `Retries` checks have failed in a row, failures in the start period not counted while it is
  still starting, the last five checks with their first 4096 bytes of output, and `unhealthy` once the container
  stops. It is in the container's record (`ContainerInfo.Health`), so every engine on the store sees it;
  `Container.WaitUntilHealthyAsync` waits for `healthy`.
- **Restart policies.** `ContainerSpec.RestartPolicy`: `no`, `always`, `on-failure[:N]`, `unless-stopped`, Docker's
  checks and messages (`can't create 'AutoRemove' container with restart policy`; a retry count only with
  `on-failure`). When the main process ends, the process that ran it reads the policy (as it is then, so `docker
  update --restart` applies to a running container) and, if it restarts, records the container as `Restarting`
  (`RestartCount` up by one), waits Docker's delay (100 ms, doubled for each restart in a row up to a minute, from
  100 ms again once a run lasted 10 s) and starts it again in the same process: a helper process stays for the
  restarts and makes them with the kernel it has loaded (milestone 6), and an attachment ends at each end as
  Docker's does (`docker run` returns at the first). A stop, or a kill with SIGKILL or the stop signal, ends the
  restarts until the next start by hand (which sets `RestartCount` to 0); any stop or kill by hand marks the
  container stopped for `unless-stopped`. A stop while it waits to restart calls the restart off. As in Docker, a
  restarting container counts as running for `ps`, `rm` (refused without force), `start` (304) and `prune`, and
  `kill` and `exec` answer `is restarting, wait until the container is running`.
  `ContainerService.StartByRestartPolicyAsync` starts what Docker's daemon starts when it comes up (`always`;
  `unless-stopped` not stopped by hand; `on-failure` after a failure with retries left), and `nunc daemon` calls it
  as it starts (`DockerApiOptions.StartContainersByRestartPolicy`), which brings such containers back after their
  helpers ended with the host. A helper that ends on its own (a crash) is not restarted until then.

### Processes

A guest bug in a machine on a guarded memory ends the whole process (architecture.md, Guarded memory), and the
measurements above show that a process keeps about 85 MiB for every machine it has run. So:

- The library runs sandboxes **in its own process** by default, which suits a program, a test run or the CLI's
  one-shot `run`.
- The daemon runs each sandbox in **a helper process** of its own (`nunc sandbox`, the role of a containerd shim):
  one `LinuxMachine`, the agent's host side, the port forwards, and a small RPC over a Unix socket or named pipe.
  A crash or a leak then stays with one container, the memory of a removed container goes back to the system,
  and sandboxes can outlive a restart of the daemon. It costs a .NET process start (about 0.1 s) per container.

  **As built (milestone 2b).** `ContainerEngineOptions.SandboxHelper` names the program (`nunc __sandbox`; any
  program that calls `ContainerSandboxHelper.RunAsync`). Starting a container launches it with
  `--store DIR --id ID`; it takes `containers/ID/helper.lock`, listens on a Unix socket (`run/ID12.sock` in the
  store, or under the temporary directory when that path is too long; Windows has `AF_UNIX` too), prints `ready`,
  and runs the container in its own engine, recording its own PID as the owner and the socket in the container's
  state. Requests are a JSON line each (`start`, `attach`, `kill`, `stop`, `exec`), answered with JSON lines
  (precompile progress, then the result); `attach` and `exec` then carry Docker's 8-byte-header frames both ways,
  with an exit frame at the end. The starting engine attaches before it asks for the start, so no output is
  missed. Any engine on the store finds the socket in the state, so `stop`, `kill`, `exec`, `attach` and `rm -f`
  work from any process. The helper ignores SIGINT, SIGHUP and SIGQUIT (the terminal's, not its own), stops the
  container on SIGTERM, ends 60 s after starting if nobody asks for the start, and ends with its container (once
  it has answered the stop or kill that ended it, up to 5 s).
- **Tear-down and reuse (milestone 6).** `LinuxMachine.DisposeAsync` takes the machine apart once no thread runs
  its kernel: it clears the static fields of the kernel's generated code (which reached the machine and everything
  it holds), frees the guest's memory and hands the loaded kernel to the next machine of the process
  (architecture.md, Exit, Tear-down). The in-process mode no longer grows by a machine's worth for every container
  it has run, and a container started in a process that has run one before skips loading the kernel: `alpine true`
  five times in one process (`ContainerEngine` in process, the precompiled kernel) took 1.1 s for the first and
  0.7–0.85 s for each of the others from create to exit, and the process grew by 3 MiB a container, where it took
  1.6–2.2 s for each after the first and grew by 115 MiB a container (710 MiB after the fifth). A helper process
  runs one container and ends with it (a restart by hand is a new helper; one by the restart policy stays in the
  helper and takes its kernel), so the daemon's containers gained little from it until the daemon kept its helpers
  (milestone 7, Helpers kept ready, below).
  Measured with machines of `kw.root=base`, 256 MiB, the saved kernel assembly, one after another:

  | | Before | After |
  |---|---|---|
  | Process after the 6th machine | 570 MiB, 107 GiB of address space | 121 MiB, 57 GiB (the runtime's reservations) |
  | Process after the 24th machine | 2,047 MiB (measured with the precompiled image) | 134 MiB |
  | Start and `true`, 2nd machine on | 1.3–1.45 s (0.27–0.39 s with the precompiled image, 1.2 s from the 17th) | 0.18–0.29 s (either) |
- **Helpers kept ready (milestone 7).** `ContainerEngineOptions.WarmSandboxHelpers` (the daemon's
  `--warm-helpers`, 1 by default; 0 for none) keeps that many helper processes ready (`HelperPool`). Such a helper
  is started with `--pool` instead of `--id`: it opens its engine, boots a machine as a container's (256 MiB, a
  scratch disk) and takes it apart, so that the kernel is parsed, loaded and compiled, and the host's code for a
  machine has run, then says `ready` and waits on its standard input. A start writes `bind ID` to one, which takes
  `helper.lock` and the container's socket as a helper of `--id` does and answers `ready` (or `error: ...`, and
  stays ready); everything after is the helper protocol above, so other engines see no difference. When the
  container stops (its restart policy done with it), the helper says `free` and goes back to the pool, collects
  what the container left (a blocking, compacting, aggressive collection: some 10 MiB of garbage a container,
  which the collector would otherwise let pile up, 30 containers taking an idle helper from 63 MiB to 489 MiB of
  anonymous memory; with it, 70–130 MiB) and waits for the next. A start takes the helper that has served the most
  containers, its code the warmest, or starts one at once without the warm-up when none is ready (several
  containers at once); two seconds after a start, if fewer are ready than kept and none has come back meanwhile
  (as a short container's helper does), another is started; past the number kept, the one that has served the
  fewest ends. The helpers talk to the pool only on their standard input and output: they end with the pool's
  process once they have no container, so a container goes on after the daemon ends, and its helper then ends
  with it (a `free` that cannot be written, or the end of the input). A helper's other output goes to standard
  error, which is no longer read once it is ready.

  `docker run --rm alpine:3.21 true` against `nunc daemon`, one after another (4 CPUs, Debug build, precompiled
  kernel):

  | | 1st | 2nd to 6th |
  |---|---|---|
  | A helper per container (`--warm-helpers 0`) | 1.77 s | 1.26–1.50 s |
  | A helper kept ready (`--warm-helpers 1`) | 1.25–1.32 s (a helper that has only warmed up) | 0.74–0.92 s (the same helper each time) |
  | In process (`NUNKERNEL_CONTAINERS_IN_PROCESS=1`, for comparison) | 1.48 s | 0.75–0.85 s |

  A burst of four `docker run -d` at once took 1.74 s, with four helpers (the ready one and three started for it),
  one of which stayed ready afterwards.

### The Docker Engine API daemon

`Nunkernel.Containers.DockerApi`, listening on a Unix socket (`run/docker.sock` in the store), a named pipe on
Windows (`\\.\pipe\nunkernel_engine`) and optionally `tcp://127.0.0.1:PORT`, without TLS. `nunc daemon` runs it in
the foreground; `nunc context` prints the `DOCKER_HOST` line and the `docker context create` command.

- **Versions.** Routes are accepted with and without `/v1.NN`, from 1.44 (what Testcontainers pins) up to the
  version reported; `_ping` (GET and HEAD) answers `API-Version` with the highest
  version implemented, and the `docker` CLI negotiates down to it. `/version` reports `Os: linux`,
  `Arch: arm64`, `ApiVersion`, `MinAPIVersion: 1.44` and a component naming Nunkernel. `/info` reports the store,
  counts, `OSType: linux`, `Architecture: aarch64`, `IndexServerAddress`, CPUs and memory.
- **Wire details.** JSON in either case (clients send `TTY`, `HostIp`); errors as `{"message"}` with Docker's
  statuses (404 for unknown objects, which clients branch on; 409 for a name in use or a running container) and
  Docker's message texts where clients match them (`No such container`, `... is already in progress`).
  Attach and exec start hijack the connection: 101 with `Upgrade: tcp`, then the raw stream, multiplexed with
  8-byte headers unless the container (or the exec) has a TTY. An exec's exit code is set before its stream is
  closed.
- **Endpoints.** What Testcontainers, the `docker` CLI's common commands and Aspire's DCP use:

| Area | Endpoints |
|---|---|
| System | `GET/HEAD /_ping`, `GET /version`, `GET /info`, `GET /events` (stream; filters `type`, `container`, `label`, `event`), `GET /system/df` |
| Images | `GET /images/json`, `GET /images/{name}/json`, `POST /images/create` (`fromImage`, `tag`, `platform`; progress as JSON messages), `DELETE /images/{name}`, `POST /images/{name}/tag`, `POST /images/prune` |
| Containers | `GET /containers/json` (`all`, filters `label` (both forms), `name`, `id`, `network`, `status`), `POST /containers/create` (`name`, `platform`), `GET /containers/{id}/json`, `POST /containers/{id}/start`, `stop` (`t`, `signal`), `restart`, `kill` (`signal`), `pause`, `unpause`, `wait` (`condition`), `rename`, `DELETE /containers/{id}` (`force`, `v`), `GET /containers/{id}/logs`, `POST /containers/{id}/attach`, `PUT/GET/HEAD /containers/{id}/archive`, `GET /containers/{id}/top`, `GET /containers/{id}/stats` (`stream=false`), `POST /containers/{id}/resize`, `POST /containers/prune` |
| Exec | `POST /containers/{id}/exec`, `POST /exec/{id}/start`, `GET /exec/{id}/json`, `POST /exec/{id}/resize` |
| Networks | `GET /networks`, `GET /networks/{id}`, `POST /networks/create`, `POST /networks/{id}/connect`, `disconnect`, `DELETE /networks/{id}`, `POST /networks/prune` |
| Volumes | `GET /volumes`, `GET /volumes/{name}`, `POST /volumes/create`, `DELETE /volumes/{name}`, `POST /volumes/prune` |
| Later | `POST /build` and BuildKit's `/session` and `/grpc`, `GET /images/{name}/get`, `POST /images/load`, `POST /images/{name}/push` |

- **Create.** The body's `Image`, `Cmd`, `Entrypoint`, `Env`, `WorkingDir`, `User`, `Hostname`, `Labels`,
  `ExposedPorts`, `Tty`, `OpenStdin`, `StopSignal`, `Healthcheck`; `HostConfig.PortBindings`, `Binds` and `Mounts`
  (bind, volume, tmpfs), `AutoRemove`, `RestartPolicy`, `ExtraHosts`, `Memory`, `NanoCpus`, `Privileged` (accepted,
  meaningless in a machine of its own), `NetworkMode`; `NetworkingConfig.EndpointsConfig` keyed by network name or
  ID, with `Aliases`. Unknown fields are ignored. Inspect returns Docker's shape with every field clients read
  (`State.Status` one of Docker's six values, RFC 3339 times, `Config`, `Mounts`, `NetworkSettings.Ports` and
  `Networks` with `NetworkID`, `IPAddress`, `Gateway`, `MacAddress`, `Aliases`).
- **Ryuk.** Testcontainers starts `testcontainers/ryuk` with the Docker socket mounted, privileged, and talks to it
  over TCP. The daemon recognises the image and runs the reaper itself, without a sandbox: a container record whose
  port 8080 is a host listener, whose log says `Started`, and which answers `ACK` to each `label=...` line and,
  10 s after its last connection closes, removes the containers, networks, volumes and images with those labels.
  (Running the real Ryuk would need the daemon's socket inside the guest, which a vsock relay could give later.)

**As built in milestone 4** (`DockerApiServer.cs`, `Http/`, the `*Endpoints.cs` files, `Reaper.cs`):

- **An HTTP/1.1 server of its own, not Kestrel.** Docker's clients ask for the upgrade (`Upgrade: tcp`,
  `Connection: Upgrade`) on requests with a body: `POST /exec/{id}/start` carries `{"Detach":false,"Tty":false}`,
  and they need 101 before they read the stream. Kestrel ignores the upgrade of a request with a body
  (`Http1MessageBody`: such a request is not upgradable, `IHttpUpgradeFeature.IsUpgradableRequest` is false), so
  Docker.DotNet's and the CLI's exec would fail on it. The server (about 700 lines, no ASP.NET Core) has keep-alive,
  `Content-Length` and chunked request bodies, `Expect: 100-continue`, chunked streamed responses, hijacking (101
  `UPGRADED`, or 200 and the raw stream for a client that does not ask), the half-close of a hijacked stream (the
  client sees the end of the output and can still send), and a watch for clients that go away during a long
  response (wait, followed logs, events, stats).
- **Versions.** API 1.47 (Docker 27) reported, 1.24 the minimum; any `/vN.NN` prefix is accepted, and the `docker`
  CLI negotiates down to 1.47. `/version` reports `27.5.1-nunkernel`: a Docker version, so that tools comparing
  versions accept it, the one that goes with API 1.47, with Nunkernel's own in `Components`
  (`DockerApiOptions.Version` changes it). `KernelVersion` is the bundled kernel's release, read from its banner
  (`ContainerEngine.KernelRelease`, `7.3.8+` now). `aspire doctor` warns below 28, which needs API 1.48: milestone
  5 moved to API 1.48 and `28.0.4-nunkernel` (below).
- **Containers.** Create maps the body to a `ContainerSpec` (`DockerSpecs.FromCreateBody`): `Image`, `Cmd`,
  `Entrypoint` (`[""]` clears the image's), `Env`, `WorkingDir`, `User`, `Hostname`, `Labels`, `ExposedPorts`,
  `Tty` (a terminal since milestone 7, below), `OpenStdin`, `StopSignal`, `StopTimeout`, `Volumes`
  (anonymous volumes); `HostConfig.PortBindings` (`HostPort: ""` a free port, a range its first port),
  `PublishAllPorts`, `Binds`, `Mounts`, `Tmpfs`, `Memory` (raised to 128 MiB with a warning), `NanoCpus` and
  `CpuCount`, `ExtraHosts`, `AutoRemove`. `Privileged` is ignored (`NetworkMode` and `NetworkingConfig` were
  until milestone 5, `RestartPolicy` and `Healthcheck` until milestone 7). A start gives the clients that attached before it (`docker run` attaches,
  waits, then starts) the output from the first byte: such an attach is listed before its answer goes (since
  milestone 8; before, a start that came right after the answer could miss it, and the client got nothing). `wait` has Docker's three conditions: `removed` (what
  `docker run --rm` uses) waits for the removal and reports the last run's exit code. `archive` HEAD, GET and PUT
  with `X-Docker-Container-Path-Stat` (Go's `FileMode` bits); a PUT to `/` with absolute entry names, as
  Testcontainers sends it, creates the missing parents. `top` is `ps` in the container; `stats` reports the limits
  and zeros (no cgroup figures yet); `pause`, `unpause`, `rename` and `update` answer 501.
- **Images, volumes, networks.** Image list (filters `dangling`, `label`, `reference`, which narrows `RepoTags` as
  Docker does; `Manifests` with `manifests=1`, from which `docker images` takes its sizes), pull with Docker's
  progress messages (the `X-Registry-Auth` credentials for that pull only; an error before any output is a status,
  after it a message in the stream), inspect, history, tag, remove, prune; push, save, load and build answer 501.
  Volumes: all of them, driver `local` only. Networks: `bridge` alone (each machine's own NAT) in milestone 4.
- **Events.** create, start, kill, die (with `exitCode`), stop, restart, destroy, `exec_create`, `exec_start`,
  `exec_die`, volume create and destroy, image pull; the last 512 are kept for `since`.
- **Ryuk** as designed above; its image needs no pull either: image inspect answers for a Ryuk image the store does
  not have, and a pull of it is a no-op.
- **State.** Containers, images and volumes are the store's, and containers run in helper processes, so they
  outlive the daemon (and any `nunc` sees them); execs, events and reapers live in the daemon.
- **Tested** with the `docker` CLI 29 (`version`, `info`, `run` with and without `--rm`, `-d`, `-i`, exit codes,
  `ps`, `logs -f`, `exec` with `-i`, `-e`, `-w`, `-u`, `top`, `cp` both ways, `inspect`, `port`, `stop`, `restart`,
  `kill`, `wait`, `stats`, `volume`, `network ls`, `images`, `tag`, `history`, `rmi`, `events`), the tests of
  `DockerApiTests` (raw requests: the hijacked exec after a body, `docker run --rm`, archives, the reaper) and
  `TestcontainersTests` (Testcontainers 4.17 with its Ryuk: ports, exec, copies, logs, exit codes), and
  Testcontainers' PostgreSQL and Redis modules with Npgsql and StackExchange.Redis (both up in 20 s, most of it
  `initdb`).

**Added in milestone 5:**

- **Networks.** All the network endpoints above: list with Docker's filters (`name`, `id`, `driver`, `type`,
  `scope`, `label`, `dangling`) and `host` and `none` among them, inspect with the containers, create (driver
  `bridge`; IPAM with one IPv4 subnet, gateway; `Internal`, `Attachable`, `Labels`, `Options`; `201` with `Id`),
  connect (`Aliases`, `IPAMConfig.IPv4Address`), disconnect (`Force`), delete by name, ID or prefix, prune
  (`label`, `until`). Container inspect's `NetworkSettings.Networks` has `NetworkID`, `EndpointID`, `IPAddress`,
  `IPPrefixLen`, `Gateway`, `MacAddress` (`02:42:` and the address, as Docker makes it), `Aliases` and `DNSNames`,
  addresses only while the container runs, and the top-level `IPAddress`, `Gateway` and `MacAddress` are the
  bridge's, as in Docker. Statuses as Docker's: 404 for an unknown network, 409 for a name in use or an overlapping
  subnet, 403 for removing `bridge` or a network with running containers ("has active endpoints") and for aliases
  on `bridge`. Events `create`, `connect`, `disconnect` and `destroy` (type `network`, with the container), which
  DCP's `docker events --filter type=network` reads; Ryuk removes labelled networks too.
- **Versions.** API 1.48 and `28.0.4-nunkernel`: `aspire doctor` wants Docker 28 or later. At 1.48 the `docker`
  CLI sends `EndpointsConfig: {"default": {}}` for a container created without `--network`; `default` is read as
  `bridge` (a 404 there would make the CLI pull the image and create again).

**Added in milestone 7:**

- **Terminals.** `Tty` in a create body or an exec gives the process a terminal (see The guest agent), sized from
  `HostConfig.ConsoleSize` (`[height, width]`, which inspect reports back) or the exec's `ConsoleSize` in its create
  or start body. The streams are raw, stdout and stderr one stream. `POST /containers/{id}/resize` and
  `POST /exec/{id}/resize` (`h`, `w`) resize it; an exec's resize waits up to 5 s for the exec to start, as Docker's
  does (the CLI resizes right after the start), and answers Docker's 500 `timeout waiting for exec session ready`
  after that. With a TTY, the end of an attachment's input detaches it rather than closing the container's stdin, and
  the detach keys (`detachKeys` on attach, `DetachKeys` on exec create; `ctrl-p,ctrl-q` by default, Docker's syntax
  and its error for a bad one) end the attachment, which the container survives. Without a TTY the detach keys are
  ignored, as in Docker.
- **Tested** with the `docker` CLI 29 on a pseudo-terminal: `run -it` (the size, `TERM`, a resize of the window,
  Ctrl-C), `attach` and its detach keys, `exec -it` with a resize, and `DockerApiTests` (raw attach, resize, detach
  keys, an exec's `ConsoleSize` and resize).
- **Helpers kept ready** (see Processes, Helpers kept ready): `nunc daemon --warm-helpers N` (1 by default),
  `DockerApiTests` and Testcontainers' tests run their containers that way.
- **Health checks and restart policies** (see Logs, events, health, As built). Create's `Healthcheck` (durations in
  nanoseconds) and `HostConfig.RestartPolicy`; inspect's `Config.Healthcheck`, `State.Health` (`Status`,
  `FailingStreak`, `Log` with `Start`, `End`, `ExitCode`, `Output`), `HostConfig.RestartPolicy`, `RestartCount`, and
  `State.Status` `restarting` with `Running` and `Restarting` true, as Docker reports it; `ps`'s `Up 5 minutes
  (healthy)`, `(health: starting)`, `(unhealthy)`, `Restarting (1) 2 seconds ago` and its `health` filter. Events:
  `health_status: healthy` and `health_status: unhealthy` at each change, and `die` then `start` for each restart
  (the record keeps the health's last changes, numbered, and a run is followed by when it started, so a change or a
  run that comes and goes between two looks is still told, in order). `POST
  /containers/{id}/update` changes the restart policy (`docker update --restart`) and refuses any other change (the
  zeros the CLI sends for the resources it was not given are not changes). Tested with `DockerApiTests` and
  Testcontainers' `UntilContainerIsHealthy`.

### The CLI

`nunc` (`Nunkernel.Containers.Cli`) has Docker's command names and the flags that matter, so that a human types
what they would type for `docker`:

```text
nunc pull IMAGE                      nunc images | rmi | image inspect | image prune
nunc run [-d] [-it] [--rm] [--name N] [-e K=V] [-p [IP:]HOST:PORT[/udp]] [-v SRC:DST[:ro]] [--network N]
         [--network-alias A] [--ip IP] [--entrypoint E] [-w DIR] [-u USER] [--memory M] [--cpus N]
         [--detach-keys K] [--restart P] [--health-cmd C] [--health-interval D] [--health-timeout D]
         [--health-retries N] [--health-start-period D] [--health-start-interval D] [--no-healthcheck] IMAGE [CMD...]
nunc create | start [-ai] | stop | kill | restart | rm | ps | logs [-f] | exec [-it] | attach | inspect | port | cp | top | wait
nunc update --restart P
nunc network create | ls | inspect | connect | disconnect | rm | prune
nunc volume create | ls | inspect | rm | prune
nunc system info | df | prune         nunc daemon [--socket PATH] [--tcp [ADDR:]PORT] [--warm-helpers N] [-D]    nunc context
```

It talks to the daemon over the Engine API when one is running (so the CLI is also a client test of the daemon), and
otherwise runs the engine in its own process: images and inspection work on the store directly, and containers run
in sandbox helper processes, so `run -d` and `start` leave them running and any `nunc` reaches them
(`NUNKERNEL_CONTAINERS_IN_PROCESS=1` keeps a container in the command's own process instead). Options for the machines (`--precompile`,
`--cpu-native`, `--kernel`) are the main CLI's.

With `-t` (`run`, `create`, `exec`) the container gets a terminal the size of the CLI's window. `run -it`, `start -ai`,
`attach` and `exec -it` then put the CLI's terminal in raw mode (`cfmakeraw` on Unix, VT input on Windows), so keys,
Ctrl-C included, go to the container as typed; a change of the window's size (SIGWINCH; polled on Windows) resizes
the container's terminal, and `--detach-keys` (`ctrl-p,ctrl-q` by default) detaches, leaving the container running.
The CLI's terminal is restored when it ends. Docker's `the input device is not a TTY` refuses `-it` when stdin is not
a terminal. On Unix the input is read from file descriptor 0, not `Console.OpenStandardInput()`, which on a terminal
reads lines with .NET's own echo and editing.

## Aspire

What Aspire 13.6 and 17.0 (and the DCP versions they ship) require, from their sources:

- **The runtime is the `docker` executable.** `ASPIRE_CONTAINER_RUNTIME` accepts `docker`, `podman` and `wslc`, and
  DCP runs that name from `PATH`; no path or other runtime can be configured. DCP's health check, every 5 s, is
  `docker --version` (it must say `Docker version X.Y.Z`, 25 or later) and
  `docker network ls --no-trunc --format "{{json .}}"`. `aspire doctor` also reads `docker version -f json` and
  warns below 28. So the real Docker CLI is needed, pointed at the daemon; a look-alike `docker` would have to match
  the CLI's output byte for byte (Podman needed 2,000 lines of its own parser in DCP).
- **What DCP runs.** `docker create` (with `--network name=<network ID>,alias=...`, `--mount`,
  `-p 127.0.0.1::PORT`, `-e`, `--label`, `--entrypoint`), `container inspect`, `container cp` (a tar into the
  created container), `container start`, `stop -t 10`, `rm -v`, `container ls` with label filters,
  `container logs --follow --timestamps`, `network create`/`inspect`/`connect`/`rm`, `volume create`/`inspect`/`rm`,
  `image pull`/`inspect`, `exec`, and two long-running `docker events --filter type=container|network` streams that
  drive its reconciliation. Every one of these is a plain Engine API call, listed above.
- **Networks and names.** One network per app (`aspire-session-network-...`, or `aspire-persistent-network-...` with
  persistent containers); containers join it by network ID with the aliases `<resource>` and
  `<resource>.dev.internal`, which other containers use. Published ports are random ports on the host's
  127.0.0.1, behind DCP's proxies.
- **Persistent containers** (`ContainerLifetime.Persistent`) are found again by name and a `lifecycle-key` label on
  the next run, and their networks and volumes are kept: the daemon keeps containers, networks, volumes and labels
  across its own restarts (a persistent container keeps running as long as the daemon, or its helper process,
  does).
- **The container tunnel** (on by default since 13.3) builds an image with `docker build` from
  `mcr.microsoft.com/azurelinux/base/core:3.0` plus a DCP binary built for the host's architecture, so it can run
  neither without a build nor, on an x64 host, in an arm64 guest. With `ASPIRE_ENABLE_CONTAINER_TUNNEL=false`
  containers reach the host's projects at `host.docker.internal`, which the guest resolves to the host's loopback.
- **Not available:** `AddDockerfile` and anything else that builds (until `docker build` is), SQL Server
  (`AddSqlServer`) and the classic Cosmos DB emulator (amd64 only), publishing (`aspire publish` and `deploy` use
  `buildx`, `push` and `compose`).

**Verified in milestone 5** with Aspire 17.0.1 (the Aspire CLI and the DCP it ships) and the `docker` CLI 29.
`samples/Nunkernel.Containers.AspireCheck` is an AppHost that checks itself: Redis 7 (served over TLS, as Aspire 17
serves it once a developer certificate exists), PostgreSQL 17 with a database, nginx, a process on the host, a
container that pings Redis at `cache.dev.internal` with `redis-cli`, and one that fetches a page from the host
process at `host.docker.internal`; the AppHost then reads and writes Redis, queries PostgreSQL and fetches nginx's
page through DCP's proxies, and reads the two containers' logs through the `docker` CLI.

- Under `aspire run`: all resources running in 12 to 20 s, healthy in 33 to 38 s (most of it `initdb`), every check
  passed, and DCP removed its containers and its network when the AppHost stopped. DCP's own calls (the network
  and `docker create --network name=ID,alias=...`, `container cp`, the two `docker events` streams, followed
  logs, `stop`, `rm -v`) all went through the daemon unchanged.
- `aspire doctor` passes the container runtime check (Docker 28.0.4, API 1.48; 27.5.1 was warned about).
- Persistent containers (`ContainerLifetime.Persistent`): the same container on every run, found by its name and
  `lifecycle-key` label, with its data (a Redis counter went 1, 2, 3), also across a restart of the daemon.
- Running the AppHost's executable directly works too, given DCP's path (`--DcpPublisher:CliPath=`, the Aspire
  CLI's `versions/<version>/dcp/dcp`); `dotnet run` on the AppHost hands over to `aspire run`.

Set-up:

```bash
nunc daemon &                                   # or a service
export DOCKER_HOST=unix://$HOME/.local/share/nunkernel/containers/run/docker.sock   # or `docker context use` (nunc context)
export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
aspire run
```

Verdict: feasible for apps whose containers have linux/arm64 images (PostgreSQL, Redis/Valkey/Garnet, RabbitMQ,
MongoDB, MySQL, Kafka, Azurite, the Service Bus and Event Hubs emulators, Keycloak, Seq, ...). Start-up takes seconds
per container rather than Docker's fraction of a second, and the container tunnel stays off.

## Testcontainers

What Testcontainers for .NET 4.17 (and `main`, 4.18) requires, from its sources and its client's
(`Docker.DotNet.Enhanced`):

- **Finding the daemon.** `DOCKER_HOST` (or `docker.host` in `~/.testcontainers.properties`): `unix://PATH`,
  `npipe://./pipe/NAME` and `tcp://HOST:PORT` all work. Docker contexts are consulted only after
  `/var/run/docker.sock`, and never on Windows, so `DOCKER_HOST` is the reliable way.
- **API.** Version 1.44 pinned (every path is `/v1.44/...`); only `_ping` must answer for discovery; `/version`'s
  `Os` must be present (it is searched for "Windows"). The endpoints are the ones above: image inspect and pull with
  `X-Registry-Auth` always sent, create with `PortBindings` `HostPort: ""` for random ports and `Mounts` (never
  `Binds`), archive PUT after create and before start (absolute entry names; parents created), archive GET with
  `X-Docker-Container-Path-Stat`, start, inspect (polled), logs, attach, exec create/start/inspect, wait, stop,
  delete with `force` and `v`, networks with aliases, volumes, label filters in both forms.
- **Wait strategies.** `UntilInternalTcpPortIsAvailable` execs
  `/bin/sh -c "true && (grep -i ':0*HEX' /proc/net/tcp* || nc -vz -w 1 localhost PORT || /bin/bash -c '</dev/tcp/localhost/PORT')"`
  in the container: it sees its own listeners, since it shares the machine's network. The others are exec exit
  codes (the modules' `pg_isready`, `redis-cli ping`), log lines, HTTP or TCP from the host to the mapped port,
  `State.Health`, and archive reads.
- **Mapped ports.** For a Unix socket or named pipe the host is 127.0.0.1 and the port
  `NetworkSettings.Ports["P/tcp"][0].HostPort`, which must be filled within 15 s of the start: the daemon binds the
  listeners when it starts the container.
- **Ryuk** is emulated by the daemon (above); `TESTCONTAINERS_RYUK_DISABLED=true` also works, and then containers
  of a crashed test run are left behind.
- **Inside a container.** When the tests themselves run in a Docker container (`/.dockerenv`), Testcontainers
  reaches mapped ports at the container network's gateway, which for the daemon is the guest's `10.0.2.2`: set
  `TESTCONTAINERS_HOST_OVERRIDE=127.0.0.1` there (the daemon's published ports are on the host it runs on).
- **Networks** (`NetworkBuilder`, `WithNetwork`, `WithNetworkAliases`): verified in milestone 5; a container is
  created with `EndpointsConfig` naming the network and its aliases, reads its address from
  `NetworkSettings.Networks`, and the network carries the reaper's label.
- **Host ports for containers** (`ExposeHostPortsAsync`) run `testcontainers/sshd` and route containers to it by IP
  on a network named `bridge`: they need the inter-container routing above, and a `bridge` network that exists
  (both are there since milestone 5; not tried yet).
- **Not available:** images without linux/arm64 (Testcontainers.MsSql among the modules),
  `ImageFromDockerfileBuilder` (needs a build), Compose.

Set-up:

```bash
export DOCKER_HOST=unix://$HOME/.local/share/nunkernel/containers/run/docker.sock   # Windows: npipe://./pipe/nunkernel_engine
dotnet test
```

Verdict: feasible, and the better first target: its API surface is smaller than Aspire's, it needs no `docker` CLI,
and its own module tests (PostgreSQL, Redis, RabbitMQ, Kafka, ...) are a ready acceptance suite.

## Public API (sketch)

```csharp
using Nunkernel.Containers;

await using var engine = await ContainerEngine.OpenAsync(new ContainerEngineOptions
{
    // StoreDirectory, KernelPath, Precompile = true, GuestCpu = true,
    // SandboxHelper = SandboxHelperCommand.ForCurrentProcess("__sandbox")   (default: machines in this process)
});

await engine.Images.PullAsync("redis:7-alpine", progress: null);
await engine.Networks.CreateAsync("app");

await using var redis = await engine.Containers.CreateAsync(new ContainerSpec
{
    Image = "redis:7-alpine",
    Name = "cache",
    Environment = { ["REDIS_ARGS"] = "--save ''" },
    Ports = [new PortBinding(ContainerPort: 6379)],             // a free host port on 127.0.0.1
    Mounts = [ContainerMount.Volume("redis-data", "/data")],
    Networks = [new ContainerNetworkAttachment("app", Aliases: ["cache"])],
    MemoryMiB = 512,
});
await redis.StartAsync();
int port = redis.GetHostPort(6379);

ContainerExecResult ping = await redis.ExecAsync(["redis-cli", "ping"]);
await foreach (ContainerLogEntry line in redis.GetLogsAsync(follow: false)) Console.WriteLine(line.Text);
await redis.StopAsync(TimeSpan.FromSeconds(10));
await redis.RemoveAsync(removeVolumes: true);
```

Containers, networks and volumes are also reachable by ID and name (`engine.Containers.Get("cache")`), and the engine
raises events (`engine.Events`). The daemon is a thin translation of the Engine API onto these types, which keeps the
Docker shapes (inspect JSON, filters) in `Nunkernel.Containers.DockerApi` rather than in the library.

## Projects

| Project | Contents | State |
|---|---|---|
| `src/Nunkernel.Containers` | The engine: image references, registry client, store, layer conversion, sandboxes, networks, volumes | health checks and restart policies (7): `ContainerHealthCheck`, `ContainerHealth`, `ContainerRestartPolicy`, `ContainerStatus.Restarting`, `Container.WaitUntilHealthyAsync`/`UpdateRestartPolicyAsync`, `ContainerService.StartByRestartPolicyAsync`, `HealthMonitor`; images (milestone 1): `ContainerEngine`, `ImageService`, `RegistryClient`, `DockerConfigCredentials`; containers (milestone 2): `ContainerService`, `Container`, `ContainerSpec`, `ContainerProcess`, `Sandbox` and the shell agent; helper processes (2b): `ContainerSandboxHelper`, `SandboxHelperCommand`, and kept ready (7): `ContainerEngineOptions.WarmSandboxHelpers`, `HelperPool`, the helper's `--pool`; storage (3): `VolumeService`, `ContainerMount`, `Container.CopyToAsync`/`CopyFromAsync`/`StatPathAsync`, `DataDisk`; networks (5): `NetworkService`, `ContainerNetworkBackend`, `ContainerSpec.NetworkMode`/`Networks`, the helper's `connect`; terminals (7): `ContainerSpec.Tty`/`ConsoleSize`, `TerminalSize`, `ContainerExecOptions.Tty`/`ConsoleSize`, `Container.ResizeAsync`, `ContainerProcess.IsTerminal`/`ResizeAsync`, the helper's `resize` |
| `src/Nunkernel.Containers.Cli` | `nunc`, the Docker-like CLI (System.CommandLine) | images: `pull`, `images`, `rmi`, `tag`, `image ...`; containers: `run [-d]`, `create`, `start [-a]`, `stop`, `kill`, `restart`, `rm`, `ps`, `logs`, `exec`, `attach`, `port`, `wait`, `inspect`, `container ...`, with each container in a helper process (`nunc __sandbox`); storage: `-v`, `--mount`, `--tmpfs`, `volume create`/`ls`/`inspect`/`rm`/`prune`, `cp`; `daemon` (`--warm-helpers`, 7), `context`, `system info`/`df`/`prune`; networks: `network create`/`ls`/`inspect`/`connect`/`disconnect`/`rm`/`prune`, `--network`, `--network-alias`, `--ip`; terminals (7): `-t`, `--detach-keys`, raw mode and window sizes (`ConsoleTerminal`, `TerminalAttachment`); `--restart`, `--health-*`, `--no-healthcheck`, `update --restart`, health in `ps` |
| `src/Nunkernel.Containers.DockerApi` | The Engine API daemon (its own HTTP/1.1 server, no ASP.NET Core) | milestone 4: `DockerApiServer`, `DockerApiOptions`, `DockerShapes` (Docker's JSON for images, containers, volumes; the CLI's `inspect` uses it), `DockerSpecs` (create bodies and `-v` binds to specs), the endpoints, the Ryuk emulation; milestone 5: the network endpoints and events, API 1.48; milestone 7: terminals, the resize endpoints, `DetachKeys`; health and restart policies in create, inspect, `ps` and events, `update`, the start by restart policy (`DockerApiOptions.StartContainersByRestartPolicy`) |
| `tests/Nunkernel.Containers.Test` | Unit tests, and tests that boot sandboxes (skipped without the kernel) | references, credentials, pulls against a registry in memory; containers of an image made from the guest's own BusyBox (layers, whiteouts, users, environment, ports, exec, stop, restart, tmpfs, bind mounts, volumes, copying files), in process and in helper processes reached by other engines, and helpers kept ready (taken, given back, ended with the pool); networks (names, aliases, addresses, the bridge, the gateway, `none`) in process and in helper processes; terminals (sizes, `TERM`, resizes, input, Ctrl-C) in process, in helper processes and over the Engine API; health checks and restart policies (Docker's rules without a machine, then in process, in helper processes, over the Engine API and with Testcontainers); the Engine API with raw requests and with Testcontainers |
| `samples/Nunkernel.Containers.AspireCheck` | An Aspire AppHost that checks itself against the daemon (not in the solution: it needs the Aspire CLI and the `docker` CLI) | milestone 5 |

## Milestones

1. **Images** (done). The registry client (bearer and basic auth, credential helpers, indexes resolved to linux/arm64,
   digests checked), the store, `nunc pull`, `images`, `rmi`, `image inspect`. Test: pull the images of the table
   above; refuse SQL Server with a clear message.
2. **Run** (done). The sandbox (the shell agent, the writable ext4 disk, layers unpacked in the guest for now; see
   The sandbox, As built), `ContainerEngine.Containers` in process, `nunc run` in the foreground with `--rm`, `-e`,
   `--env-file`, `-w`, `-u`, `-h`, `--add-host`, `--entrypoint`, `-p`, `-P`, `-i`, `-m`, `--cpus`, exit codes,
   Docker's signal proxying (Ctrl+C sends SIGINT, a second one SIGKILL; SIGTERM stops), logs in json-file format;
   exec, stop, kill. Tested with alpine, redis (published port, `redis-cli` over it), postgres (initdb, a
   connection, a second start that keeps the database).
   - **2b. The sandbox helper process** (done; brought forward from milestone 6): a container's machine in a
     helper process of its own, reached over a Unix socket by any engine on the store (see Processes, As built):
     `nunc run -d`, `start`, `restart`, `attach`, and `stop`, `kill`, `exec`, `rm -f` from any process. The
     daemon will use the same helper.
3. **Volumes, bind mounts, tmpfs, archives** (done; see Volumes, bind mounts, files, As built): named and
   anonymous volumes as disks with copy-up, host directories and files over 9p (read-only too), tmpfs, `docker cp`
   both ways for created, running and stopped containers, `nunc volume`. The erofs layers planned here moved to
   Later.
4. **The daemon and Testcontainers** (done; see The Docker Engine API daemon, As built): an HTTP/1.1 server of its
   own on a socket, pipe and TCP; the endpoints above but networks; events; Ryuk; `nunc daemon`. Tested with the
   `docker` CLI, Testcontainers' generic container and its PostgreSQL and Redis modules. RabbitMQ and other modules
   are still to be run.
5. **Networks and Aspire** (done; see Networking, As built, and Aspire, Verified). Networks with names, aliases
   and routes between sandboxes; `host.docker.internal`; the `docker` CLI's commands as DCP runs them; API 1.48;
   persistent containers across restarts. Tested with `aspire run` on `samples/Nunkernel.Containers.AspireCheck`
   (Redis, PostgreSQL, nginx, a process on the host, containers reaching each other by name), `aspire doctor`,
   Testcontainers' networks, the `docker` CLI's `network` commands.
6. **Processes** (done; see Processes and architecture.md, Exit, Tear-down). Machine tear-down and kernel reuse in
   `Nunkernel.Host` (the helper process came with 2b): a disposed machine's threads are waited for (an idle CPU of
   an SMP kernel woken), its kernel's static state is cleared, its memory freed, and its loaded kernel goes to the
   next machine. Tested with machines in a row and at once, on one CPU and two, and the containers' suites.
7. **Terminals, health, restarts, warm helpers** (done).
   - **7a. Terminals** (done; see The guest agent, Terminals, the daemon's Added in milestone 7, and The CLI):
     kwtty's pseudo-terminals for containers and execs, sizes and resizes, `TERM`, detach keys, `nunc run -it`,
     `start -ai`, `attach` and `exec -it` in raw mode. Tested in process, through helpers, over the Engine API, and by
     hand with `nunc` and the `docker` CLI on a pseudo-terminal.
   - **7b. Health checks and restart policies** (done; see Logs, events, health, As built, and the daemon's Added in
     milestone 7): `HEALTHCHECK` (image or request) as execs in the process that runs the container,
     `State.Health`, `health_status` events, `ps`'s health; `RestartPolicy` `always`, `on-failure[:N]`,
     `unless-stopped` with Docker's delays, restarts in the helper, `docker update --restart`, the start of such
     containers when the daemon starts.
   - **7c. Warm helpers** (done; see Processes, Helpers kept ready): helper processes kept ready by the daemon,
     with the kernel loaded, that go back for the next container once theirs stops (taking the kernel as the
     in-process mode does): a container's start against the daemon from 1.3–1.8 s to 0.75–0.9 s.
8. **Shared layers** (done; see Images, As built in milestone 8): the erofs writer and reader, layers converted at
   pull (or at the first start) and named by chain ID, one disk of them per machine, the overlay in the guest,
   garbage collection, the unpacked root kept for containers made before. A container's first start with
   `postgres:17-alpine` from 5.2–5.7 s to 1.4–1.5 s, its disk from 342 MB to 15 MB.
9. **UDP** (done; see Networking, As built in milestone 9): inbound flows in `NetStack`, `UdpPortForward` and
   `--forward .../udp`, published UDP ports (`-p .../udp`, the Engine API, `PublishAllPorts`), UDP between
   containers on a network, in process and through helpers. Tested in process, through helpers, over the Engine
   API, and by hand with `nunc` and the `docker` CLI (the receiver sees the sender's network address and port).
10. **Later.** Stats, `NetStack` subnets, anonymous volumes for an image's `VOLUME`s, crun or a
   Native AOT agent, several containers in one machine, `docker build` (BuildKit in a sandbox, or a builder of our own for simple Dockerfiles), image save and
   load, push.

## Risks and open questions

- **Speed.** Guest code is emulated. PostgreSQL's 12 s (3 s with `--cpu-native`) is fine for a test suite that
  starts it once; a suite that starts many containers will feel it. `--cpu-native` (x64 Linux, and Windows as far
  as Wine shows) should be the default where it runs.
- **Memory.** About 95 MiB per sandbox besides the guest's own use, and guest memory sized for the image (1 GiB
  default). Ten containers are a few GiB.
- **Windows hosts.** Everything is managed code and runs there in principle (the named pipe for the daemon, Docker's
  static `docker.exe` for Aspire), but none of it has been run on Windows.
- **Docker's version number.** Decided: `/version` reports a Docker version with Nunkernel's own in `Components`,
  as Podman does with its API: `27.5.1-nunkernel` (API 1.47) in milestone 4, `28.0.4-nunkernel` (API 1.48) since
  milestone 5, which `aspire doctor` accepts. A later API version is worth taking when a client needs it.
- **crun.** Not run yet (see What was checked). If it runs under kwemu it gives Docker's process semantics
  (groups, capabilities, rlimits, seccomp) for free, and the agent shrinks to setting up the root and the mounts.
- **Image coverage.** Anything amd64-only is out of reach; that includes SQL Server, which many .NET developers use
  with both Aspire and Testcontainers.

## Reproducing

The kernel features (as root on Alpine, or on the base shell with `--distro none`):

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --precompile --user root --exec \
  'cat /proc/filesystems; ls -l /proc/self/ns; cat /sys/fs/cgroup/cgroup.controllers;
   unshare -m -u -i -n -p -f --mount-proc sh -c "echo pid=\$\$; hostname ctr; ip link; ps";
   ip link add v0 type veth peer name v1 && ip link add br0 type bridge && echo ok'
```

A container root on the base shell, given the image's layers (`layer0.tar.gz`, ...) in a host directory `img`
(any OCI client fetches them; the prototype used a 60-line Python script against `registry-1.docker.io`):

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --precompile --distro none --mem 1024 --user root \
  --mount img:/img:ro --forward 16379:6379 --exec '
  R=/tmp/ctr/rootfs; mkdir -p /tmp/ctr && mount -t tmpfs -o size=512m tmpfs /tmp/ctr && mkdir -p $R
  for l in /img/layer*.tar.gz; do tar -xzf $l -C $R; done
  mkdir -p $R/proc $R/sys $R/dev $R/tmp; echo "nameserver 10.0.2.3" > $R/etc/resolv.conf
  exec unshare -m -u -i -p -f sh -c "
    mount --make-rprivate /; mount --rbind /dev $R/dev; mount -t proc proc $R/proc
    mount -t sysfs sysfs $R/sys; mount -t tmpfs tmpfs $R/tmp; hostname ctr1
    mount --rbind $R $R; cd $R && mount --move . / && exec chroot . sh -c \"cd /data && exec docker-entrypoint.sh redis-server --protected-mode no\""'
```

Machines in one process: a file-based app with `#:project src/Nunkernel/Nunkernel.csproj` that creates
`LinuxMachine`s with `ExtraCommandLine = "kw.root=base"` and `Precompile = true`, starts them, and runs
`ExecuteAsync` on each (`dotnet run app.cs -c Release`).

Networks and Aspire, with the daemon running and `DOCKER_HOST` set (it prints `[check]` lines and exits with 0):

```bash
docker network create app && docker run -d --name api --network app --network-alias backend nginx:alpine
docker run --rm --network app alpine wget -qO- http://backend/ | head -4
cd samples/Nunkernel.Containers.AspireCheck
ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false aspire run
```

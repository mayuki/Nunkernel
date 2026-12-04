# Nunkernel architecture and design decisions

This document describes the implementation of milestones M0–M6 of the design document
"unkernel.NET — a pure .NET unkernel: design and implementation plan", focusing on where and why it departs from the plan.

## Overview

```text
unkernel.wasm (dist/unkernel.wasm of the npm package)
  │  WasmModule.Parse              … sections, names, custom sections
  ▼
WasmCompiler.Compile               … every function to CIL with Reflection.Emit (about 2.6 s)
  │
  ▼
WasmInstance.Instantiate           … host-allocated memory, imports, table, data
  │
  ▼
KernelHost                         … runs _start on a dedicated thread; WASI and unkernel imports in C#
  │                                   every wasm_switch_to wakes a task thread and parks the caller
  │                                   devices: kwblk (BlockHost), kwvsock (VsockDevice/VsockHost, P9Server), kwnet (NetDevice)
  │                                   guest JIT (JitHost): kwemu's Wasm modules → CompileLinked → the kernel's table
  ▼
LinuxMachine / Nunkernel.Cli       … lifecycle, console, guest programs (kwtty), port forwarding, mounts, distro images
```

## Upstream artifacts

`upstream/manifest.json` pins the npm package `unkernel@0.3.0-261202-b033dc7` (upstream commit `b033dc7`) and its SHA-256.
Nunkernel uses `dist/unkernel.wasm`: the UP `vmlinux32.wasm` (32-bit memory and table, i64 pointers in the code) with these custom sections:

| Custom section | Contents |
|---|---|
| `unkernel.initrd` | The base initramfs (BusyBox) |
| `unkernel.cmdline` | The kernel command line |
| `unkernel.datadisk` | The data disk template (a gzipped kwsparse image) |
| `unkernel.kernel.smp.kwpatch` | The patch to the SMP kernel (unused) |

`Nunkernel.Tools.Inspect` reports 15,328 defined functions, 83 imported functions plus the memory, 368 types, a table of 8,615 elements and 7.0 MB of code.
The code uses the MVP instructions, sign extension, non-trapping float-to-int conversions and bulk memory (`memory.copy` / `memory.fill`).
It uses no SIMD, no atomics, no multi-value functions and no block types given by type index (`target_features` declares multivalue and
reference-types, but the code does not use them). The largest functions belong to kwemu: `.La64.jit.emit.emitOp` (116 KB),
`.La64.decode.exec` (61 KB) and `kw_run` (35 KB).

## Wasm-to-CIL compiler (a departure from the plan)

The design document named WACS as the first candidate (explicitly undecided). The prototype instead uses a dedicated compiler built on Reflection.Emit.

Why:

- Switching tasks with a thread per task requires that **several threads call into the same instance in turn while suspended call frames stay intact**.
  When every Wasm function is a static method and every Wasm call is a CLR call, Wasm frames simply are CLR stack frames, so this holds by construction.
  There is no engine-internal execution stack or context to verify or patch.
- The kernel uses a small set of instructions (above), so the compiler stays small.
- No external dependency, and the performance-critical parts of the generated code (memory bounds checks, indirect calls) are under direct control.

WACS and the other existing compilers were not evaluated. They remain candidates for comparison if performance or maintenance becomes a problem.

### Generated code

- `Wasm.State`: static fields for the linear memory pointer (`byte*`), its size, the bounds (`MemLimit1/2/4/8` = size − access width),
  the globals (`G{n}`), the function table (an `nint[]` of function pointers and an `int[]` of canonical type IDs), passive data and import delegates (`I{n}`).
  Because the state is static, one generated assembly backs exactly one instance (each machine compiles the kernel again).
- `Wasm.F{n}`: the Wasm functions as static methods, 2,048 per class. Method names come from the name section, so stack traces show kernel function names.
- The Wasm operand stack maps onto the CIL evaluation stack. Values are spilled to temporary locals only when a branch must drop extra operands.
- Memory accesses compute `ea = (ulong)(uint)addr + offset`, compare it with `MemLimitN` and trap when out of bounds; nothing wraps around.
- `call_indirect` compares the table entry's type ID and then calls the function pointer with `calli`. Structurally equal function types share an ID.
- Integer division and remainder use CIL `div`/`rem`; the CLR exceptions for division by zero and overflow are treated as traps
  (`rem_s` of INT_MIN by −1 is special-cased to return 0). Float min/max/nearest/trunc, u64-to-f32 conversion (without double rounding) and others
  are implemented in `WasmOps` to match Wasm semantics.
- Unreachable code (after `br` and similar) is not emitted; the polymorphic stack there is skipped rather than validated.
- `memory.grow` succeeds only for 0 pages. The upstream host also gives the kernel a fixed-size memory.

### Known problem: JIT of huge functions

CoreCLR compiles methods with too much IL, too many basic blocks or too many locals with MinOpts instead of optimizing them, and the release runtime
offers no setting to change that. kwemu's instruction loop `kw_run` (107 KB of IL) and its decoder `.La64.decode.exec` (172 KB of IL) fall in this category
and are the main bottleneck for guest code that the guest JIT has not compiled (yet).

## Task switching

Upstream suspends and resumes a Wasm stack per Linux task with JSPI. Nunkernel follows section 7.2 of the design document and gives every task its own CLR thread (`TaskSwitcher`).

- `wasm_switch_to(prev, next, isNew, prevDead)` registers `prev` as parked, wakes `next` and waits. With `isNew` it starts a new thread running
  `ret_from_fork(prev, next)`. When the caller is resumed, it returns the task that switched back to it.
- Exactly one thread holds the right to run (the UP kernel model). Handing it over waits and wakes threads, which also orders memory accesses.
- Dead tasks (`prevDead`) and the parked tasks of a stopped machine unwind only their CLR stacks with `StackDroppedException`
  (upstream's STACK_DROPPED). Generated code has no try/finally, so no kernel code runs during the unwind.
- When a task ID restarts on a fresh stack (`isNew` while parked), the old stack is dropped.
- Task threads reserve 16 MiB of stack (64 MiB for `_start`).

Booting and powering off takes about 70 task threads and 500 to 700 switches.

## Host (Nunkernel.Host)

### WASI

`WasiHost` is a minimal port of upstream `wasi.ts`.

- Arguments `["vmlinux", cmdline]`; the file `initrd` in a read-only preopened directory.
- `fd_write` to 1 is console output. Writes to 2 keep the last 4 KiB, used as the exit reason of a panic.
- `clock_time_get` (realtime from `DateTime.UtcNow`, monotonic from `Stopwatch`), `random_get` (`RandomNumberGenerator`),
  `poll_oneoff` (clock waits; returns early when an IRQ is pending), `sched_yield`, `proc_exit`.
- `proc_exit(253)` is a kernel panic.

### unkernel imports

| Import | Implementation |
|---|---|
| `wasm_switch_to` | `TaskSwitcher.SwitchTo` |
| `wasm_driver_console_size` | The terminal size (rows << 16 \| columns) |
| `wasm_dump_stacktrace` | The CLR stack trace (generated method names = kernel function names) |
| `wasm_snapshot_point` | Returns 0 (no snapshot support) |
| `kw_host_jit_caps` / `kw_host_jit_compile` / `kw_host_jit_free` | The guest JIT: `JitHost` (below) |
| `wasm_driver_block_*` | kwblk: `BlockHost` (below) |
| `wasm_driver_vsock_*` | kwvsock: `VsockDevice` (below) |
| `wasm_driver_net_*` | kwnet: `NetDevice` (below) |
| Other `wasm_driver_*_init` | No device (`-ENODEV`): display, input, sound, camera, serial, USB, Bluetooth, shm, virtio |
| Everything else | Stubs that trap when called (none is called during boot) |

### IRQs and console input

The kernel takes pending IRQs from a 32-bit word at `wasm_host_irqs` (bit 1 console, 2 net, 3 block, 4 sync, 6 vsock).
The UP kernel reads and writes the word non-atomically, so writing it from a host thread could lose updates.
The host keeps its own pending bits instead and copies them into the word when a kernel thread enters the host (`clock_time_get`, `sched_yield`, `poll_oneoff`).
New input wakes a waiting `poll_oneoff` through an `AutoResetEvent`.

Console input is a byte queue; the guest tty echoes and edits lines. The interactive CLI translates keys to terminal sequences
(Enter is `\r`, Backspace is `0x7f`, arrow keys are `ESC [ A` and so on).

### Exit

| Kind | Exit code | Cause |
|---|---|---|
| Power off / halt / restart | 0 / 1 / 2 | The kernel's `proc_exit` |
| Panic | 253 | `proc_exit(253)` |
| Trap | 254 | A trap or exception in generated code |
| Host error | 255 | A switch to an unknown task, returning from `_start` or `ret_from_fork`, ... |
| Stop request | (0 in the CLI) | `LinuxMachine.StopAsync` / Ctrl-] |

Task threads do not necessarily stop at once after a stop (they unwind the next time they call the host), so the linear memory is not freed before the process exits.

## Devices (M5)

The devices follow upstream's host (js/core/block.ts, vsock.ts, tty.ts, net.ts). The kernel calls the device imports on a
kernel thread and they never block; host-side work (file I/O, sockets, the API) runs on other threads and reaches the
kernel only through queues and IRQ bits, as described above.

### Block devices (kwblk)

The kernel describes a request in guest memory (`struct kwblk_req`: device, operation, sector, length, segments) and calls
`wasm_driver_block_submit`. `BlockHost` wraps each segment of guest memory in a `Memory<byte>` (a `MemoryManager` over the
native pointer) and calls the disk's `IBlockDevice` method. A request that completes synchronously returns its status
(0 or −errno) at once; one that completes later returns 1, and on completion its status is written into the request,
the request is queued for `wasm_driver_block_reap` and the block IRQ is raised (the request's pages stay pinned until
the kernel reaps it, like DMA).

`IBlockDevice` (the design document's section 9.2, with `IDisposable`):

| Implementation | Use |
|---|---|
| `FileBlockDevice` | An image file read and written in place with `RandomAccess` (short reads past the end return zeros) |
| `MemoryBlockDevice` | An in-memory disk of 4 KiB blocks, or a copy-on-write overlay over another device (`--snapshot`) |
| `KwsparseImage` | Decodes upstream's sparse format: the data disk template, into memory or into a sparse image file |

Distro images (`DistroImages`) are upstream's erofs file systems labelled `kwroot`, published with each release next to a
`distros.json` (size and SHA-256). They are downloaded once into a cache directory and verified; a sidecar file records
the size, mtime and hash a cached image was checked with. The image is attached read-only as `/dev/wda`; the bundled base
initramfs finds it by label, mounts it as the lower layer of an overlay root and runs its init (the upper layer is the
data disk's `/data/distros/NAME/` when there is one, else memory). The data disk (label `kwdata`, mounted at `/data`)
is created on first use as a 4 GiB sparse file from the template (marked sparse on NTFS).

### vsock (kwvsock) and guest programs (kwtty)

`VsockDevice` is the kernel's end: a packet pipe (`wasm_driver_vsock_send` copies the guest's packet out, packets for the
guest are queued and announced with IRQ 6). `VsockHost` is the host's end of the virtio-vsock protocol (host CID 2, guest
CID 3): connections, listeners, half-close and reset, and credit flow control. The host never sends more than the guest's
`buf_alloc - (tx_cnt - fwd_cnt)` (Linux drops data beyond it), and it gives the guest credit only as the host's reader
consumes data, so a slow reader slows the guest's writer. `VsockConnection` exposes `ReadAsync`/`WriteAsync` and a `Stream`.

The guest's init starts `kwbox tty serve` on vsock port 1022. The kwtty client speaks its framed protocol: OPEN with the
program, its arguments, environment, working directory, user and PIPES; the guest answers OPENED (pid) and then streams
stdout and stderr and finally the exit status (or the killing signal). `LinuxMachine.SpawnAsync` gives a `GuestProcess`
with stdin, stdout and stderr streams; `ExecuteAsync` collects the output (with a timeout that sends SIGKILL). A connect
is retried while the server is not listening yet, so these calls also wait for the guest to finish booting. kwtty's
CONNECT option makes the guest connect to a port on its own loopback and turns the session into a raw byte stream:
`ConnectGuestAsync` and `PortForward` (`--forward`) build on it, without any network device.

### Host directories (9P2000.L over vsock)

`P9Server` is a port of upstream's 9p server: it listens on vsock port 564 and serves each mounted host directory under
a made-up attach name (fs1, fs2, ...). `LinuxMachine.MountAsync` runs `kwbox 9p NAME PATH [ro]` in the guest as root
(through kwtty); the guest connects to the server and mounts 9p with `trans=fd` on that socket, so the guest kernel's 9p
client talks to the server directly (`cache=readahead`, `metatimeout=1000`: host changes show within a second, guest
writes reach the host before they return). The first connection that attaches to an export owns it.

Departures from upstream: each connection is served one request at a time, in order (the host calls are short), so
there is no request window, no Tflush of a running request and no per-request timeout; there are no snapshots; and
.NET gives no inode numbers or hard links, so qid paths are hashes of the path and Tlink answers EPERM.

`HostDirectoryFileSystem` (upstream nodeFs) never follows a symlink on the host: symlinks are listed and read as
links (the guest resolves them in its own tree), opening a final symlink fails with ELOOP, and every directory on a path
must be a real directory (no symlink or other reparse point), checked on each request. Together with the server marking
the fids below a removed or replaced path stale, the guest cannot reach outside the directory through a link it made.
Every file shows uid and gid 1000 (the distro images' user) and chown is ignored; on Windows files and directories get
the execute bits where they have read. A read-only export answers every change with EROFS.

### Network (kwnet)

`NetDevice` is the kernel's end: Ethernet frames from the guest go to an `INetworkDevice`, frames for the guest are queued
and announced with IRQ 2. `NetStack` is a port of upstream's user-mode stack ("slirp-lite", without its tunnel support):

| | |
|---|---|
| 10.0.2.15 | the guest, handed out by the stack's DHCP server |
| 10.0.2.2 | the gateway; answers ARP and ping; with `HostLoopback`, TCP and UDP to it go to the host's 127.0.0.1 |
| 10.0.2.3 | the DNS server: A queries go to the backend's resolver |

TCP connections are terminated in the stack (MSS and window scale options, retransmission with exponential back-off,
zero-window probes, flow control both ways: the guest's window shrinks while the backend has unsent data, and the
backend is paused while too much waits for the guest) and bridged to an `INetworkBackend` connection; UDP datagrams go
through per-flow backend sockets that expire after 60 s idle. `SocketNetworkBackend` uses this machine's sockets and
resolver: the guest reaches what this process can reach. ICMP echo to other hosts, IPv6, IP fragments and inbound
connections are not supported (port forwarding goes through vsock instead).

## Guest JIT (M6)

kwemu, the aarch64 emulator inside the kernel, has a JIT tier: it translates hot blocks of guest code (regions of up
to 16 blocks) into small Wasm modules and asks the host to install each one in a slot of the kernel's function table;
it then enters the block through `call_indirect` instead of interpreting it. The modules import `env.memory` and
`env.table` from the kernel and export `f(x, cpu, irqp, jl) -> i64`. `JitHost` implements the three imports
(contract in upstream src/emu/jitcore.zig, host in js/core/jit.ts):

| Import | Implementation |
|---|---|
| `kw_host_jit_caps` | Available, 32-bit memory, the kernel's table offered as `env.table` (no SIMD, no tail calls: the compiler has neither) |
| `kw_host_jit_compile(ptr, len, slot, flags)` | Copies the module, answers "installed" and queues it for a background compiler thread |
| `kw_host_jit_free(slot)` | Puts the slot's stub back and drops the module (discarding a compile still in progress) |

`WasmCompiler.CompileLinked` compiles a module against the kernel's compiled module: the generated code reads the
kernel's static fields for the memory pointer, its bounds and the function table directly (so the module shares the
kernel's memory and table, and its own `call_indirect`s reach kwemu's helper functions), and it takes its canonical
type IDs from the kernel's `WasmTypeRegistry`, so type checks agree in both directions. Only its globals are its own.
Each module goes into its own collectible assembly with its functions marked `AggressiveOptimization`; its entry
point (`RuntimeMethodHandle.GetFunctionPointer`) replaces the slot's entry in the kernel's `TableFuncs` array.

Two departures from upstream's host:

- **Background compilation.** CoreCLR's JIT compiles these modules at about 0.4 ms per KiB of IL (a 10 KiB module gives
  about 27 KiB of IL and takes about 12 ms), some twenty times slower than a browser's baseline Wasm compiler, and
  neither tier-0 nor full optimization changes that much. Compiling inside `kw_host_jit_compile` would stall the guest,
  so the import only copies the module and answers at once, and up to four background threads compile it and then swap
  the entry point in (a pointer-sized store: a kernel thread entering the slot sees the stub or the code). The contract
  allows this: kwemu's stubs answer "handed back at op 0", so until the code arrives the interpreter runs the block as
  before. A generation per slot discards a result whose slot was freed or recompiled meanwhile.
- **Releasing code.** The only strong reference to a module is the host's record of the slot. A free puts the stub back
  and drops it; the runtime then unloads the collectible assembly once no thread runs its code. That includes a kernel
  task parked in `wasm_switch_to` in the middle of a compiled block (it may have called into the kernel through a
  helper): a method on any thread's stack keeps its collectible assembly loaded, as JSPI's suspended stacks keep a
  Wasm instance alive upstream.

The JIT is on by default, as upstream's (`EnableJit`, CLI `--no-jit`); `-v` prints its counters. Results match the
interpreter's (tests compare the output of floating-point, integer and string workloads with and without the JIT), and
in a long run most released modules are unloaded (238 freed, 216 unloaded in the benchmark below).

## Public API

`LinuxMachine` follows the lifecycle of section 9.1 of the design document (`Created → Starting → Running → Stopping → Stopped`, `Faulted` on failure).

- `LinuxMachine.Create(options)` → `StartAsync()` (compiles and starts; completes once the kernel runs) → `Completion` (the exit result).
- Console: `SendConsoleInput`, `ConsoleText`, `WaitForConsoleOutputAsync(text, timeout)`, `SkipConsoleOutput`, `ResizeConsole`.
- Devices: `DistroImage`, `Disks`, `DataDiskPath`, `EnableVsock`, `Network` options.
- Guest programs: `SpawnAsync`, `ExecuteAsync` (the design document's `ExecuteAsync`), `ConnectGuestAsync`, `ForwardPort`.
- Host directories: `MountAsync` (a `GuestMount` to unmount).
- A stopped machine cannot be restarted; create a new instance.

Departure from the plan: `StartAsync` completes when the kernel starts, not when the guest is ready. The guest programs
API waits for the guest's kwtty server instead, which is up once the guest has booted.

## Verification

- `tests/Nunkernel.Runtime.Test` builds Wasm modules in C# (`WasmModuleBuilder`) and checks integer and float semantics and traps, branches that drop extra operands,
  `br_table`, block parameters, unreachable code, memory bounds checks, bulk memory, data segments, `call_indirect` type checks, imports, globals,
  the start function and instance isolation.
- `tests/Nunkernel.Host.Test` checks that a round robin of tasks never runs two tasks at once, that stopped and re-forked tasks unwind their
  stacks, and fatal errors; the block devices and kwsparse images; the 9p host directory backend (including that symlinks are never followed); the kwblk request protocol (synchronous and asynchronous completion,
  errors); the vsock host against a scripted guest (credit, shutdown, reset, listeners); and the network stack fed with hand-built frames
  (ARP, DHCP, ICMP, DNS, TCP, UDP).
- `tests/Nunkernel.Runtime.Test` also compiles modules linked to a host module: shared memory and table, `call_indirect`
  in both directions, separate globals, and that a released module is unloaded.
- `tests/Nunkernel.Test` boots the kernel and runs `uname -a`, `cat /proc/meminfo`, `echo`, a pipe into awk, Ctrl-C (`$?` = 130) and `poweroff`
  on the console; runs guest programs (output, exit codes, stdin, signals, timeouts, streaming, guest ports); mounts host directories
  read-write and read-only; keeps a file on the data disk
  across boots; reaches a host server through the NAT; boots Alpine from its distro image; and checks that a workload
  computes the same with and without the guest JIT.
  It is skipped when `artifacts/unkernel.wasm` is missing (the Alpine test also when the image cannot be downloaded).

## Performance

Indicative numbers on a 4-core Linux x64 container, .NET 11 runtime, Release build.

| | Nunkernel | Upstream (Node.js 24) |
|---|---|---|
| Compiling the kernel to CIL | about 2.6 s | — |
| Kernel start to `/init` (kernel time) | about 0.65–0.8 s | about 0.05 s |
| From `StartAsync` to the first `ExecuteAsync` result (Alpine, compile included) | about 4.5 s | — |
| Downloading 8 MB from the host through the NAT (`wget` in the guest) | about 0.9 s | — |

Guest workloads in the base shell (seconds of guest time, one run each; this container's timings vary by ±20%):

| Workload | Nunkernel `--no-jit` | Nunkernel | Upstream `--no-jit` | Upstream |
|---|---|---|---|---|
| A 20,000-iteration shell loop (`while [ $i -lt 20000 ]; do i=$((i+1)); done`) | 5.5 | 3.4 | 2.1 | 1.1 |
| `seq 1 300000 \| awk '{s+=$1} END {print s}'` | 57.4 | 19.3 | 13.3 | 4.4 |
| `seq 1 100000 \| sort -r` | 16.2 | 5.1 | 4.0 | 1.7 |
| md5sum of 4 MB | 2.9 | 0.9 | 0.8 | 0.3 |
| gzip of 1.3 MB of text | 16.7 | 8.2 | 2.9 | 1.5 |

The guest JIT makes guest code 1.6 to 3 times faster, about as fast as upstream without its JIT; upstream with its JIT
is still about three times faster. A CPU profile of the awk run shows why: 30% of the time is kwemu's interpreter
`kw_run` itself (blocks not compiled yet, and the dispatch around compiled ones), which CoreCLR runs as unoptimized
MinOpts code (see above), about 40% is compiled guest code, and 10% kwemu's helpers for ops the JIT leaves generic.

## Next steps

Performance:

- Get kwemu's interpreter optimized: split its huge functions (for example one method per switch case) or shrink their
  IL so that the JIT optimizes them, or save the compiled kernel as an assembly with `PersistedAssemblyBuilder` and
  precompile it with crossgen2 (ReadyToRun), which is not subject to the JIT size limits and also removes the 2.6 s
  compile at start-up (M8).
- Smaller IL for the guest JIT's modules (cheaper bounds checks, fewer temporaries), so that they compile sooner.
- SIMD (v128) and tail calls in the compiler, so that the host can offer kwemu's SIMD and chaining capabilities.

Features:

- Host commands (programs of the host that the guest runs, vsock port 1020) and pty sessions (an interactive shell over vsock).
- Disks over HTTP (range requests) and persistent copy-on-write overlays.
- The SMP kernel (shared memory and atomics) and the memory64 kernel.
- Snapshots (`wasm_snapshot_point`).
- Windows x64 / Arm64 testing and CI.

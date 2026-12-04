# Nunkernel architecture and design decisions

This document describes the implementation of the initial prototype (milestones M0–M4 of the design document
"unkernel.NET — a pure .NET unkernel: design and implementation plan"), focusing on where and why it departs from the plan.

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
  ▼
LinuxMachine / Nunkernel.Cli       … lifecycle, console input and output
```

## Upstream artifacts

`upstream/manifest.json` pins the npm package `unkernel@0.3.0-261202-b033dc7` (upstream commit `b033dc7`) and its SHA-256.
Nunkernel uses `dist/unkernel.wasm`: the UP `vmlinux32.wasm` (32-bit memory and table, i64 pointers in the code) with these custom sections:

| Custom section | Contents |
|---|---|
| `unkernel.initrd` | The base initramfs (BusyBox) |
| `unkernel.cmdline` | The kernel command line |
| `unkernel.datadisk` | The data disk template |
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
and are the main bottleneck for guest user space.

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
| `kw_host_jit_caps` / `kw_host_jit_compile` / `kw_host_jit_free` | Guest JIT disabled (0 / −1 / no-op); kwemu interprets |
| `wasm_driver_*_init` | No device (`-ENODEV`) |
| `block_info`, `net_init`, ... | No-device answers |
| Everything else | Stubs that trap when called (none is called during boot) |

### IRQs and console input

The kernel takes pending IRQs from a 32-bit word at `wasm_host_irqs` (console = 1, net = 2, block = 3, sync = 4).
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

## Public API

`LinuxMachine` follows the lifecycle of section 9.1 of the design document (`Created → Starting → Running → Stopping → Stopped`, `Faulted` on failure).

- `LinuxMachine.Create(options)` → `StartAsync()` (compiles and starts; completes once the kernel runs) → `Completion` (the exit result).
- Console: `SendConsoleInput`, `ConsoleText`, `WaitForConsoleOutputAsync(text, timeout)`, `SkipConsoleOutput`, `ResizeConsole`.
- A stopped machine cannot be restarted; create a new instance.

Departure from the plan: `StartAsync` completes when the kernel starts, not when the guest is ready (a shell is up). There is no way to learn
that the guest is ready yet (upstream's guest agent), so callers wait for a prompt or other output.

## Verification

- `tests/Nunkernel.Runtime.Test` builds Wasm modules in C# (`WasmModuleBuilder`) and checks integer and float semantics and traps, branches that drop extra operands,
  `br_table`, block parameters, unreachable code, memory bounds checks, bulk memory, data segments, `call_indirect` type checks, imports, globals,
  the start function and instance isolation.
- `tests/Nunkernel.Host.Test` checks that a round robin of tasks never runs two tasks at once, that stopped and re-forked tasks unwind their stacks, and fatal errors.
- `tests/Nunkernel.Test` boots the kernel and runs `uname -a`, `cat /proc/meminfo`, `echo`, a pipe into awk, Ctrl-C (`$?` = 130) and `poweroff`.
  It is skipped when `artifacts/unkernel.wasm` is missing.

## Performance (prototype)

Indicative numbers on a 4-core Linux x64 container, .NET 11 runtime, Release build.

| | Nunkernel | Upstream (Node.js 24) |
|---|---|---|
| Compiling the kernel to CIL | about 2.6 s | — |
| Kernel start to `/init` (kernel time) | about 0.65–0.8 s | about 0.05 s |
| A 20,000-iteration shell loop (`while [ $i -lt 20000 ]; do i=$((i+1)); done`) | about 6.8–7.7 s | 2.4 s (`--no-jit`), 1.2 s (guest JIT on) |

Guest user space runs in kwemu's interpreter, whose core methods are not optimized (see above); it is about three times slower than upstream without its guest JIT.

## Next steps

Performance:

- Split kwemu's huge functions (for example one method per switch case) or shrink their IL so that the JIT optimizes them.
- Save the compiled kernel as an assembly with `PersistedAssemblyBuilder` and precompile it with crossgen2 (ReadyToRun).
  Ahead-of-time compilation is not subject to the JIT size limits, and it removes the 2.6 s compile at start-up.
- Guest JIT (M6): compile the Wasm modules kwemu generates to CIL at run time and run them on the kernel's memory and table.

Features:

- Block devices (the data disk, distro disks), vsock and command execution (M5).
- A structured command execution API (`ExecuteAsync`) and detecting that the guest is ready.
- The SMP kernel (shared memory and atomics) and the memory64 kernel.
- Snapshots (`wasm_snapshot_point`).
- Windows x64 / Arm64 testing and CI.

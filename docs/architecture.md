# Nunkernel architecture and design decisions

This document describes the implementation of milestones M0–M7 (and the precompiled kernel of M8) of the design document
"unkernel.NET — a pure .NET unkernel: design and implementation plan", focusing on where and why it departs from the plan.

## Overview

```text
unkernel.wasm (kernel/unkernel.wasm: upstream's kernel, built with kernel/patches)
  │  WasmModule.Parse              … sections, names, custom sections
  ▼
WasmCompiler.Compile               … every function to CIL with Reflection.Emit (about 2 s), or
KernelPrecompiler                  … once per kernel: WasmCompiler.Save to an assembly, crossgen2 to native code (ReadyToRun),
  │                                   cached; each start loads the image into a load context of its own (WasmCompiler.Load)
  ▼
WasmInstance.Instantiate           … host-allocated memory, imports, table, data
  │
  ▼
KernelHost                         … runs _start on a dedicated thread; WASI and unkernel imports in C#
  │                                   every wasm_switch_to wakes a task thread and parks the caller
  │                                   devices: kwblk (BlockHost), kwvsock (VsockDevice/VsockHost, P9Server), kwnet (NetDevice),
  │                                   kwshm (ShmDevice), kwvirtio (VirtioHost) with a graphics card (VirtioGpu, VirglRenderer)
  │                                   guest JIT (JitHost): kwemu's Wasm modules → CompileLinked → the kernel's table
  ▼
LinuxMachine / Nunkernel.Cli       … lifecycle, console, guest programs (kwtty), port forwarding, mounts, distro images
```

## Upstream artifacts

`upstream/manifest.json` pins two things, with their SHA-256: the upstream commit the kernel is built from
(`kernel.commit`, `8a09fc1`), and the upstream release whose base initramfs, command line and data disk template the
kernel file carries and whose distro images go with them (`release`: the npm package
`unkernel@0.3.0-261207-8a09fc1`, upstream commit `8a09fc1`, the same).
The repository carries the kernel as `kernel/unkernel.wasm`, with its CIL (see
[The saved kernel assembly](#the-saved-kernel-assembly)). `eng/build-kernel.sh` builds it with upstream's own
`kernel/build.sh` from that commit and the patches in `kernel/patches/`: kwemu's nursery of decoded blocks and its
block table four times larger, its compile threshold 2^18 instructions instead of 2^17, the interpreter's loop kept
apart from its cold paths, an exec TLB of 4,096 sets instead of 256, the next block's table entry read ahead, and
in compiled code one data-TLB lookup for a block's accesses through the same base register
(why: [dotnet-guest-performance.md](dotnet-guest-performance.md)). `kernel/SOURCE.md` says where the GPL source is and how
the file is built. It has the layout of upstream's `dist/unkernel.wasm`: the UP `vmlinux32.wasm` (32-bit memory and
table, i64 pointers in the code) with these custom sections:

| Custom section | Contents |
|---|---|
| `unkernel.initrd` | The base initramfs (BusyBox), the release's |
| `unkernel.cmdline` | The kernel command line, the release's |
| `unkernel.datadisk` | The data disk template (a gzipped kwsparse image), the release's |
| `unkernel.kernel.smp.kwpatch` | The patch to the SMP kernel of the same build (applied for more than one CPU: see Several CPUs) |

The release's bundle has the same four. Its patch fits only the kernel it was made from, so the repository's kernel
carries one of its own: `eng/build-kernel.sh` builds the SMP kernel from the same patched tree, and upstream's
bundler (`kernel/tools/bundle.mjs`) makes the patch from the two. Upstream's own bundle runs as well (`--kernel`;
`eng/fetch-unkernel` downloads the release's).

`Nunkernel.Tools.Inspect` reports 15,398 defined functions, 83 imported functions plus the memory, 369 types, a table of 8,615 elements and 7.0 MB of code.
The code uses the MVP instructions, sign extension, non-trapping float-to-int conversions and bulk memory (`memory.copy` / `memory.fill`).
It uses no SIMD, no atomics, no multi-value functions and no block types given by type index (`target_features` declares multivalue and
reference-types, but the code does not use them). The largest functions belong to kwemu: `.La64.decode.exec` (47 KB),
`.La64.jit.emit.emitOp` (46 KB) and `.La64.jit.vec.emit` (35 KB). In upstream's own build, where the Wasm optimizer
inlines kwemu's single-caller functions, they are `emitOp` (123 KB), `decode.exec` (61 KB) and the interpreter's
`kw_run` (36 KB); see `kernel/SOURCE.md` for the difference.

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
  the globals (`G{n}`), the function table (the address of its first entry, and the `FunctionTable` that owns the memory), passive data and import delegates (`I{n}`).
  Because the state is static, one generated assembly backs exactly one instance (each machine compiles the kernel again).
- `Wasm.F{n}`: the Wasm functions as static methods, 2,048 per class. Method names come from the name section, so stack traces show kernel function names.
- The Wasm operand stack maps onto the CIL evaluation stack. Values are spilled to temporary locals only when a branch must drop extra operands.
- Memory accesses, checked (`WasmCompilerOptions.GuardedMemory` off, the compiler's default): they compute
  `ea = (ulong)(uint)addr + offset`, compare it with `MemLimitN` and trap when out of bounds; nothing wraps around.
- Memory accesses on a guarded memory (below): `base + (nuint)(uint)addr + offset`, with no check. A method that
  accesses memory loads the base from `Wasm.State` into a local once, at its entry.
- The function table (`FunctionTable`) is an array of 16-byte entries on the pinned object heap, aligned to their
  size: a function's entry point and, beside it, its canonical type ID (structurally equal function types share an ID; an empty entry has
  −1). `call_indirect` checks the index against the table's length, which is a constant in the code (the table does
  not grow: the compiler has no `table.grow`), compares the type ID at `table + 16 × index + 8` and calls the pointer
  at `table + 16 × index` with `calli`: three loads and one cache line of the table. The index outside the table,
  an empty entry and a function of another type are told apart only after the fact, by the helper that makes the
  trap.
- Integer division and remainder use CIL `div`/`rem`; the CLR exceptions for division by zero and overflow are treated as traps
  (`rem_s` of INT_MIN by −1 is special-cased to return 0). Float min/max/nearest/trunc, u64-to-f32 conversion (without double rounding) and others
  are implemented in `WasmOps` to match Wasm semantics.
- Unreachable code (after `br` and similar) is not emitted; the polymorphic stack there is skipped rather than validated.
- `memory.grow` succeeds only for 0 pages. The upstream host also gives the kernel a fixed-size memory.
- SIMD (v128, the fixed-width SIMD proposal and relaxed SIMD; the kernel uses none, the guest JIT's modules do):
  a v128 is a `Vector128<byte>` on the evaluation stack and in locals. Most instructions are calls of
  `Vector128`'s own APIs (`i32x4.add` is `Vector128.Add<int>` between two `Vector128.As` reinterpretations,
  `i32x4.extract_lane` `GetElement`, a shuffle `Vector128.Shuffle` of constant indices, the loads and stores
  `ldobj`/`stobj`), which the JIT expands as intrinsics wherever they are; the others (the relaxed ones, extended
  multiplications, pairwise additions, float minimum and maximum and a few more) call the `SimdOps` method named
  after them (`i16x8.q15mulr_sat_s` is `I16x8Q15mulrSatS`, found by name through `SimdInstructions`). The JIT
  inlines nothing into a method that has come close to the locals it tracks (`JitMaxLocalsToTrack`, 1,024; it
  stops at 90%, its own temporaries counted), and kwemu's large modules have that many: there every helper stayed a
  call, and so did the `Vector128` APIs that only call an operator of `Vector128<T>` (`Add`, `Xor`, `ShiftLeft`
  and others), which the JIT expands by inlining them, so the compiler calls the operators (`op_Addition`) instead.
  As calls, helpers and APIs made the crypto workloads up to 7 times slower (see Performance;
  `SimdInstructions.IsDirect` says which instructions are which; `SimdConformanceTests` runs the cases in methods
  with 1,100 more locals too). The process-wide `DOTNET_JitMaxLocalsToTrack` is read only from the environment, not
  from runtimeconfig.json. Immediates are constants in the IL (a lane
  index, the two halves of a `v128.const` or of a shuffle's indices), which the JIT folds. The scalar rotations
  call `BitOperations` for the same reason. Loads and stores form their address as the scalar ones do (through a parameter's address base too); a
  checked 16-byte access compares `ea + 8` with `MemLimit8`. The relaxed instructions take one of the results
  their specification allows, always the same: the strict instruction's, and fused multiply-adds. Every
  instruction is checked against V8's results (`SimdConformanceTests`: 410 functions, one per instruction, lane,
  shuffle, constant and memory offset, on 32 inputs of special values).

### Guarded memory

A bounds check costs more than its compare and branch: the generated code loads the bound and the memory's base from
static fields, and loads them again after every store (a store through the memory pointer could alias them, as far as
the JIT knows), and each check is two more basic blocks of IL (see the size limits below). A browser engine has no
such checks either: it reserves the address space a 32-bit access can reach and lets the hardware fault.

`LinearMemory.TryAllocateGuarded` does the same: it reserves 8 GiB plus a page of address space with no access
(`mmap` with `PROT_NONE`, `VirtualAlloc` with `MEM_RESERVE`) and makes only the memory's size readable and writable.
A 32-bit index plus a 32-bit offset plus the bytes accessed stays inside the reservation, so an unchecked access can
never touch anything else: out of bounds, it faults. A module compiled with `WasmCompilerOptions.GuardedMemory` forms
its addresses that way and can only be instantiated on such a memory (a saved assembly records the mode in a literal
field of `Wasm.State`; `WasmInstance.Instantiate` refuses a memory without guards); modules linked to it
(`CompileLinked`) follow it.

The price is how a bug shows: a fault in generated code is an access violation, which the runtime does not let
managed code catch, so the process ends there ("Fatal error. System.AccessViolationException", with the stack) instead
of the machine ending with a trap. `KernelOptions.GuardedMemory` (on by default; `LinuxMachineOptions.GuardedMemory`,
CLI `--checked-memory` to turn it off) chooses; where the address space cannot be reserved (a 32-bit process, a limit
on the address space) the host falls back to checked accesses by itself. Host functions always go through
`LinearMemory`'s checked accessors, and bulk memory instructions through `WasmOps`, which checks.

With the precompiled kernel the interpreter-only workloads of the table below run 10–30% faster on a guarded memory
(the kernel is the interpreter), and the guest JIT's modules gain more, since their IL shrinks by a third.

On Linux a guarded memory also asks for large pages (`VirtualMemory.PreferLargePages`: `madvise` with
`MADV_HUGEPAGE` over the committed part). The memory holds the guest's RAM and kwemu's own tables (its block table,
the decoded ops, the software TLBs): tens of megabytes that the interpreter reads at scattered addresses, each read a
miss of the host's TLB on 4 KiB pages. Most distributions give 2 MiB pages only to memory that asks (`madvise` in
`/sys/kernel/mm/transparent_hugepage/enabled`; with `always` nothing needs to be asked, with `never` nothing is
given), and the request is advice: a kernel that refuses it leaves the memory as it was. The boot measured in
[dotnet-guest-performance.md](dotnet-guest-performance.md) (Large pages, and the interpreter's loop) is 7% shorter
with it. A touched page then costs 2 MiB instead of 4 KiB: a boot that only runs `sleep` took 172 MiB of the host's
memory instead of 163 MiB (`--mem 2048`), and the SDK benchmark, which fills 1.5 GiB, showed no difference. Where
free memory is fragmented, the kernel may also compact it during a page fault of memory that asked (`madvise` in
`transparent_hugepage/defrag`, the usual setting), which this host did not show. `NUNKERNEL_HUGEPAGES=0` leaves the
request out. Windows has nothing like it for this memory: its large pages must be
reserved and committed in one step, are never paged out and need the privilege to lock memory, and a guarded memory
is committed inside a larger reservation.

### Huge functions: split for the JIT, whole for crossgen2

CoreCLR's JIT compiles methods with too much IL (over 60,000 bytes or 20,000 instructions), too many basic blocks or
too many references to locals with MinOpts instead of optimizing them, and the release runtime offers no setting to
change that. Nine functions of upstream's kernel are past these limits (`ILCost`; compiled for a guarded memory):
kwemu's instruction loop `kw_run` (54 KB of IL, 25,600 instructions) and its decoder `.La64.decode.exec` (85 KB,
43,900), which are where guest code spends its time until the guest JIT has compiled it (and around the compiled
blocks afterwards), the guest JIT's own `emitOp` (174 KB, five times the limit), `emitModule` and `fpFast`, and
`ZSTD_decompressBlock_internal`, `_start`, `dev_ioctl` and `kernel_clone`. Whole, they run as unoptimized code.
The repository's kernel has nine too, but not the same: its instruction loop is a function of its own within the
limits (`.La64.tier.run`, 26 KB; `kernel/patches/0003`, which leaves kwemu's functions as its source has them), and
past them are the decoder (65 KB), `emitOp` (69 KB), the vector emitter `.La64.jit.vec.emit` (53 KB), `emitModule`,
`fpFast` and the same four of Linux.

Where the JIT compiles the kernel (compiled at start-up, or loaded from the saved assembly below), these functions
are compiled in several methods (see Splitting huge functions; `KernelOptions.SplitKernelFunctions`, on by default,
CLI `--no-kernel-split` to compare). 44 regions move out, 16 in the repository's kernel, and every method is within
the limits. With the repository's kernel, whose loop the JIT optimized before, kwemu's interpreter takes 0.88 of
the time (`--no-jit`: awk, a shell loop and a `dd` of 64-byte blocks, 14.4 s against 16.3 s; three rounds in
turns). The measurements that follow were made with upstream's kernel, where the loop is among the nine:

- kwemu's interpreter takes 0.56 ± 0.01 of the time (`--no-jit`: a shell loop 0.60, awk 0.49, a loop of `fork` and
  `exec` 0.56, a `dd` of 64-byte blocks 0.23; four rounds of the three kernels in turns). The precompiled kernel
  takes 0.53.
- With the guest JIT, the base shell's workloads take 0.72 ± 0.01 of the time (four repeats each of a shell loop
  0.81, awk 0.79, sort 0.81 and gzip 0.57; four rounds), where the precompiled kernel takes 0.71: 1.03 of its time.
  Run once each right after the start (the table under Performance), they take 0.83 ± 0.02, the precompiled kernel
  0.75.
- The parts of a split function are compiled optimized at their first call. Left to the tiers, they ran
  instrumented until the runtime got round to optimizing methods of this size in the background: the same
  workloads once each took as long as with whole functions (0.99 ± 0.03), and with four repeats 0.83 ± 0.02, the
  first of them the same or slower (a shell loop 1.05 ± 0.04 first and 0.77 ± 0.03 last). Whole, the JIT compiles
  such a function once, unoptimized, and never again.
- Starting takes as long as before from the saved assembly (2.3 s to the shell's prompt and off again) and 0.25 s
  longer when the kernel is compiled at start-up (3.8 s against 3.55): the estimates of the larger functions, and
  the plan and the liveness of nine, in code that runs for the first time.

Precompiled ahead of time (ReadyToRun), the limits do not apply and the functions stay whole. A split only adds
calls there: a split kernel precompiled ran 10% slower interpreting and 15% slower with the guest JIT than a whole
one (four rounds in turns). Precompiling is still what makes the fastest kernel (M8 of the design document, brought
forward):

- `WasmCompiler.Save` emits the same code into a `PersistedAssemblyBuilder` (.NET 9+) and writes an assembly file. A
  literal field records `WasmCompiler.GetCompilationId` (a SHA-256 of the module and of the compiler's source, see
  below); `WasmCompiler.Load` binds a loaded assembly to its module and refuses one compiled from anything else.
- `KernelPrecompiler` (in `Nunkernel`) runs crossgen2, the SDK's ReadyToRun compiler, on that assembly against the
  running runtime's own assemblies and `Nunkernel.Runtime`, and keeps the image in the cache directory
  (`kernels/kernel-<hash>.dll`, about 28 MB, or 55 MB with bounds checks), named after the compilation ID, the build
  of `Nunkernel.Runtime` (its MVID: the image inlines its helpers), the runtime version, the platform and the
  compiler options. The assembly it compiles has every function whole (`KernelAssembly.SaveAsync` with
  `splitFunctions: false`): the saved kernel assembly below is split for the JIT, and is the input only if it was
  saved whole. It takes about 11 s on 4 cores (2 s to save, 9 s for crossgen2).
- crossgen2 must be of the running runtime's version. It is the `Microsoft.NETCore.App.Crossgen2.<rid>` package: taken
  from the NuGet packages folder when restored there, else downloaded once from nuget.org (15 MB) into the cache
  (`KernelPrecompilerOptions`, `NUNKERNEL_CROSSGEN2` and `NUNKERNEL_NUGET_SOURCE` change where it comes from).
- crossgen2 gets `--codegenopt JitMaxLocalsToTrack=16384`. The JIT tracks (enregisters, analyses) only 1,024 locals of a
  method by default, and once it has added its own temporaries the biggest kernel functions have more: with the default
  the precompiled `kw_run` keeps almost every value on the stack, and the interpreter runs at half the speed.
- crossgen2 also gets `--opt-cross-module:Nunkernel.Runtime`. An image's code may normally inline only code of its own
  assembly (its version bubble), so every use of a `WasmOps` helper (`select`, bit counts, rotations,
  reinterpretations) was a call through an import cell of the image and then through the runtime's stub for the
  helper, in code that is rarely recompiled: the interpreter stays in the image's code for good. With the option
  the compiler inlines the helpers and records their IL, which the runtime checks against the loaded
  `Nunkernel.Runtime` when it prepares a method. Of 23 helpers the image called, 4 are left (the two that make traps,
  `memory.copy` and `memory.fill`); the interpreter's workloads below run 7% faster together, and the image is 1%
  smaller.
- `KernelHost.StartAsync(precompiledKernelPath)` loads the image into a new, non-collectible `AssemblyLoadContext`:
  the generated code keeps its state in static fields, so every instance needs its own copy, and the runtime ignores
  ReadyToRun code in collectible contexts (the whole kernel would be JIT-compiled again, slower than a dynamic
  assembly). Instances started this way stay loaded until the process exits (a kernel compiled at start-up is not
  collectible either); the code pages are mapped from the image and shared. A machine that is taken apart hands its
  assembly back for the next machine, which then loads nothing (see Exit, Tear-down). An image that cannot be loaded
  or bound is reported, and the kernel is compiled at start-up instead.
- `LinuxMachine` does all this when asked (`LinuxMachineOptions.Precompile`, CLI `--precompile`): the first start of
  a kernel builds the image, later ones load it in about 40 ms instead of compiling for 2 s. If the image cannot be
  built (no network for crossgen2, a single-file app, an unsupported platform), the kernel is compiled at start-up.
  It is off by default: the one-time build and download would make the first start slow and depend on nuget.org.

### The saved kernel assembly

The CIL `WasmCompiler.Save` writes depends only on the kernel and on the source of `Nunkernel.Runtime`, not on the
machine, so the repository carries it: `kernel/unkernel.cil.dll`, saved by `eng/update-kernel` (CLI
`--save-assembly`) for a guarded memory. `LinuxMachine` loads it like a precompiled image (`KernelAssembly`) and the
runtime JIT-compiles its methods as it would a dynamic assembly's, without the 2 s of compilation at start-up.
It holds the kernel as the JIT needs it, with the huge functions split, and says so in a literal field
(`SavedAssemblyInfo.SplitFunctions`, `KernelAssembly.IsSplit`): the precompiler does not take such an assembly for
its input, and a machine asked for whole functions (`SplitKernelFunctions = false`) compiles the kernel instead.

The SMP kernel that the kernel file carries as a patch (see Several CPUs) is another module, so it has an assembly
of its own beside the UP kernel's: `kernel/unkernel.smp.cil.dll` (`KernelAssembly.GetSmpPath`; `eng/update-kernel`
saves both, the CLI with `--cpus 2 --save-assembly`). It matters more there: every CPU runs a copy of the kernel,
so without it the kernel is compiled once per CPU at each start, and with it every copy is a load of the one file
in a load context of its own. Booting to the shell's prompt and off again takes 2.6 s on two CPUs where it took
5.0 s, and 4.1 s on four where it took 7.2 s (one CPU on the UP kernel: 2.3 s and 3.8 s; three runs each, 4 cores).

- The compilation ID hashes `WasmCompiler.CompilerSourceHash`, a SHA-256 of `Nunkernel.Runtime`'s C# sources and
  project file computed by its build (an inline MSBuild task, line endings normalized), rather than the assembly's
  MVID, which changes with the Roslyn version, the paths and the line endings of a checkout. Any change to the
  runtime's source therefore makes the saved assembly stale, and the kernel is compiled at start-up as without it;
  nothing can load generated code that calls helpers which have changed.
- `KernelAssembly.Check` reads the ID and the memory kind from the file's metadata (`WasmCompiler.ReadSavedAssemblyInfo`)
  without loading it. With checked memory (`--checked-memory`, or where address space cannot be reserved) the
  guarded assembly does not fit, and the kernel is compiled.
- Only the CIL is carried: native images depend on the runtime version and the platform and stay in the local cache.
- It is saved again for releases and kernel updates, not for every change to the runtime: each version is about the
  size of the kernel, and stays in the history. The integration test `TheRepositorysKernelAssemblyIsCurrent` reports a
  stale one as skipped.
- It is the kernel translated, GPL-2.0 like `unkernel.wasm` (THIRD-PARTY.md).

Tiered compilation stays on. Hot precompiled methods are recompiled at tier 1 like any others (better code for small
methods: statics and calls without indirections); for `kw_run` and the decoder that recompilation switches to MinOpts,
and the runtime then discards it and keeps the precompiled code (`TieredCompilationManager::CompileCodeVersion`). The
measurements agree: `DOTNET_TieredCompilation=0` changes nothing for them, while an image without precompiled code for
these two functions runs the interpreter three times slower.

The repository's kernel keeps kwemu's cold paths out of the interpreter's loop (`kernel/patches/0003`; in upstream's
build the Wasm optimizer inlines them, and the loop with them into `kw_run`). Its loop is `.La64.tier.run`, 26 KB of
IL on a guarded memory against `kw_run`'s 56 KB, and within the JIT's limits: the tier-1 recompilation is kept, and
once the function is hot the interpreter runs from that code, not from the image's. The image's code still runs it
until then, and runs the decoder (65 KB of IL) for good. Until then is the first 9 to 15 s of a boot of the .NET SDK
benchmark, since the runtime pauses tiering while methods are still being called for the first time; for this loop
the image's code is as fast as the tier-1 code.

The repository's apps run without dynamic PGO (`<TieredPGO>false</TieredPGO>` in `Nunkernel.Cli` and the Windows
app; `DOTNET_TieredPGO=1` in the environment turns it on, and a host of its own decides for its process). With it
the runtime compiles a hot precompiled method twice, the first time with instrumentation, and what the JIT then
makes of the loop is no better for it: its listing says "optimized using Synthesized PGO", the code was 24.4 KB
where it was 22.0 KB without (the kernel of the first four patches), and 7% slower, after an instrumented phase
that took 3% of the kernel thread's time in a boot. Without dynamic PGO the boot of the .NET SDK benchmark is 6% shorter, and short workloads in the
base shell lose nothing (dotnet-guest-performance.md, The exec TLB, dynamic PGO and the next block).

## Task switching

Upstream suspends and resumes a Wasm stack per Linux task with JSPI. Nunkernel follows section 7.2 of the design document and gives every task its own CLR thread (`TaskSwitcher`).

- `wasm_switch_to(prev, next, isNew, prevDead)` registers `prev` as parked, wakes `next` and waits. With `isNew` it has a thread run
  `ret_from_fork(prev, next)`. When the caller is resumed, it returns the task that switched back to it.
- Exactly one thread holds the right to run (the UP kernel model). Handing it over waits and wakes threads, which also orders memory accesses.
- Dead tasks (`prevDead`) and the parked tasks of a stopped machine unwind only their CLR stacks with `StackDroppedException`
  (upstream's STACK_DROPPED). Generated code has no try/finally, so no kernel code runs during the unwind.
- When a task ID restarts on a fresh stack (`isNew` while parked), the old stack is dropped.
- Task threads reserve 16 MiB of stack (64 MiB for `_start`).
- The thread of a dead task (or of a dropped stack) does not end: it waits for the next new task, up to 16 of them
  (`TaskSwitcher.MaxIdleThreads`). A loop of `fork` and `exec` otherwise starts a thread per process: a stack to map
  and unmap, and the runtime's set-up for a thread.
- What a thread waits on (`TaskBaton`) is a futex on Linux and a `SemaphoreSlim` elsewhere. A parked task is not
  resumed soon, so the wait does not spin first, as a semaphore does (some hundred `sched_yield` calls each time).
- On Linux the task that hands over first allows the sleeping thread only the processor it is on itself
  (`sched_setaffinity`), then wakes it; the woken thread, once it runs, allows itself its own processors again
  (`KernelOptions.PlaceTasks`, on by default). Left to the scheduler, the woken thread goes to an idle processor: it
  starts running some 12 µs later instead of 1 µs (2 µs with the two system calls), and without the kernel's data
  in its caches. Nothing stays pinned: the scheduler can move whichever task is running, and the next one follows
  it. The runtime gives new threads the process's processors, not their creator's, so the JIT's and the runtime's
  own threads are not affected.

Booting the base shell and powering off takes about 60 tasks on 30 threads and 450 switches. A shell loop that starts
`/bin/true` 1,500 times took 2.7 s with a new thread per task, a semaphore and no placement, and takes 1.2 s now
(upstream: 1.05 s); a pipeline that passes 245 MB through two pipes takes 6.3–6.7 s instead of 8.6 s (upstream:
6.75 s). What is left of a hand-over was measured in that loop: 10 µs from the wake-up until the woken task runs,
and 18 µs to unwind the stack of a dead task, together a tenth of the loop's time.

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
| `wasm_snapshot_point` | A snapshot's consistent point: the host copies the memory there (see Snapshots) |
| `kw_host_jit_caps` / `kw_host_jit_compile` / `kw_host_jit_free` | The guest JIT: `JitHost` (below) |
| `wasm_driver_block_*` | kwblk: `BlockHost` (below) |
| `wasm_driver_vsock_*` | kwvsock: `VsockDevice` (below) |
| `wasm_driver_net_*` | kwnet: `NetDevice` (below) |
| `wasm_driver_shm_*` | kwshm: `ShmDevice` (below; offered with `EnableShm`) |
| `wasm_driver_virtio_*` | kwvirtio: `VirtioHost` (below; its one device is the graphics card of `Gpu`) |
| Other `wasm_driver_*_init` | No device (`-ENODEV`): display, input, sound, camera, serial, USB, Bluetooth |
| Everything else | Stubs that trap when called (none is called during boot) |

### IRQs and console input

The kernel takes pending IRQs from a 32-bit word at `wasm_host_irqs` (bit 1 console, 2 net, 3 block, 4 sync, 6 vsock, 7 shm, 8 snapshot, 10 virtio, 11 drop caches).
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
| Stop request | (0 in the CLI) | `LinuxMachine.StopAsync` / Ctrl-], or a snapshot that stops the machine ("stopped after a snapshot") |

Task threads do not necessarily stop at once after a stop: they unwind the next time they call the host.

### Tear-down

A process that runs machine after machine (a test run, the containers' daemon) kept everything of every machine it had
run: some 85 MiB each, 8 GiB of address space each for the guarded memory, and the kernel's code compiled again for
each (with a precompiled image, by the JIT from the 17th machine on). The generated code keeps its instance's state in static fields of an
assembly that is never unloaded (see The saved kernel assembly), and those fields reach the host through the imports'
delegates, and the host everything else. `KernelHost.TearDownAsync`, which `LinuxMachine.DisposeAsync` calls, takes a
machine apart once nothing can touch it any more:

- **Threads.** `KernelThreads` counts the threads that run the kernel's code: CPU 0's first thread, every CPU's task
  threads (`TaskSwitcher` counts its own from their start until they end, parked and idle ones included) and the
  other CPUs' first threads. The count closes when the kernel exits, after the task switchers have stopped, so no
  thread is started afterwards; the tear-down waits until it is 0. A task's thread unwinds at its next call into
  the host, which the clock makes every few milliseconds. An idle secondary CPU waits in the kernel itself, on a
  word of its own that the kernel does not export, and with its timer's timeout, which may be none: on Linux, where
  such a wait is a futex on the guest's memory, the tear-down reads the address that each of the process's threads
  waits on (`/proc/self/task/ID/syscall`), sets every bit of a word in this machine's memory and wakes it; the
  kernel takes the bits for interrupts and reads the clock, and the thread unwinds there.
- **The rest.** It also waits until no block request is in flight (an asynchronous read writes into guest memory
  from a pool thread), the copies of the kernel for other CPUs are loaded, and kwemu's JIT compilers have ended.
- **Then** it clears every static field of the kernels' generated code (`KernelHost.ReleaseState`: the memory's
  address, the imports, the table, the globals), so the host, the machine and all they reach become garbage,
  kwemu's JIT modules (collectible assemblies) included; hands a kernel loaded from an assembly (the saved one or a
  precompiled image) back to `KernelLoadContext`, whose next load of that file binds the same assembly again
  (`WasmCompiler.Load`, which checks that it is of this kernel; instantiation sets every static field again) instead
  of loading another copy; disposes the guest CPU engine's code; and frees the guest's memory. A kernel compiled at
  start-up is released but not reused (its assembly is not one `WasmCompiler.Load` takes).
- **What stays.** The memory, when the machine has a graphics card or kwshm (their host sides read it from the
  host's threads, through objects the application holds), or when a thread has not unwound within the timeout (10 s;
  reported in the trace). The machine then keeps it, as every machine did before.

None of it is in `Nunkernel.Runtime`, whose source the saved kernel assembly's compilation ID hashes: the host
clears the fields through the compiled module's public types, and binds a fresh `CompiledModule` to the assembly for
each instance. Starting and disposing machines one after another (`kw.root=base`, 256 MiB, `true` run in each, the
saved assembly): the process held 117 MiB after the first and 134 MiB after the 24th, where it held 570 MiB after the
6th before, and each machine after the first started and ran in 0.18 s instead of 1.3–1.45 s, its kernel's code
compiled and tiered up already. Three machines at once take three assemblies, which the next three take again; two
2-CPU machines at once four (an assembly per CPU).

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
Without PIPES the guest runs the program on a pseudo-terminal (forkpty) of the size OPEN carries, with TERM from its
TERM option (`xterm-256color` when absent): `GuestProcessOptions.Terminal` (`GuestTerminal`: columns, rows, `Term`)
asks for that, the program's stdout and stderr then arrive as one stream (the terminal's), Ctrl-C and the other
control characters on stdin become signals as on any terminal, and `GuestProcess.ResizeAsync` sends kwtty's RESIZE
(the program gets SIGWINCH). A terminal has no end of input, so disposing its stdin stream leaves it open, and the
session ends when the program (the session leader) ends.

### Host directories (9P2000.L over vsock)

`P9Server` is a port of upstream's 9p server: it listens on vsock port 564 and serves each mounted host directory under
a made-up attach name (fs1, fs2, ...). `LinuxMachine.MountAsync` runs `kwbox 9p NAME PATH [ro]` in the guest as root
(through kwtty); the guest connects to the server and mounts 9p with `trans=fd` on that socket, so the guest kernel's 9p
client talks to the server directly (`cache=readahead`, `metatimeout=1000`: host changes show within a second, guest
writes reach the host before they return). The first connection that attaches to an export owns it.

Departures from upstream: each connection is served one request at a time, in order (the host calls are short), so
there is no request window, no Tflush of a running request and no per-request timeout; and
.NET gives no inode numbers or hard links, so qid paths are hashes of the path and Tlink answers EPERM.

`HostDirectoryFileSystem` (upstream nodeFs) never follows a symlink on the host: symlinks are listed and read as
links (the guest resolves them in its own tree), opening a final symlink fails with ELOOP, and every directory on a path
must be a real directory (no symlink or other reparse point), checked on each request. Together with the server marking
the fids below a removed or replaced path stale, the guest cannot reach outside the directory through a link it made.
Every file shows uid and gid 1000 (the distro images' user) and chown is ignored; on Windows files and directories get
the execute bits where they have read. A read-only export answers every change with EROFS.

### Host commands (kwcmd over vsock)

The guest's half is upstream's kwcmd, in kwbox: a program whose `argv[0]` is no kwbox tool of its own connects to vsock
port 1020 and sends ARG, ENV and START frames (kwtty's framing: argv, `K=V`, then version, which of stdin, stdout and
stderr are terminals, the size, pid, uid, gid and the working directory). `HostCommandTable` listens on that port from
before the kernel runs, with one session per connection (at most 256 at once): it looks the name up, runs the
handler with a `HostCommandContext` on the thread pool, relays stdout and stderr in DATA and STDERR frames of at most
16 KiB within the guest's credit, asks for stdin one read at a time (STDIN, answered with DATA or EOF), and ends with
EXIT (a code, or a signal kwcmd then dies by) or ERROR for a name it does not have. The connection's end is the
guest process's: it cancels `Aborted` and fails later writes.

The guest finds commands in `/run/kw/bin` (`kwbox cmd sync NAME...`, run as root through kwtty whenever the set of
names changes; kwtty and the login shells put it first on `PATH`) and at paths: links to kwbox in a newc archive
appended to the initramfs at boot (in the base shell's root, or in the kw layer above a distro's root where the layer
has the directory), symlinks into `/run/kw/bin` made at run time otherwise, or kwbox bind-mounted over a file
(`ReplaceExisting`). One shell script run through kwtty does the sync and the paths and reports what each path is,
which the table keeps, with the names, for removals and for snapshots (`VsockSnapshot.Commands`); a restore is given
its commands and makes the guest match them. `SpawnAsync`, `ExecuteAsync` and `ConnectGuestAsync` wait for the first
sync. The design, the protocol and what was verified: [host-commands.md](host-commands.md).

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
TCP connections are not supported (TCP port forwarding goes through vsock instead). UDP comes in on flows the host
opens (`NetStack.OpenInboundUdp`): datagrams reach a port of the guest from a source the host picks (the gateway, or
an address outside the subnet), and the guest's answers to that source come back to the host, not to the backend.
`UdpPortForward` (`LinuxMachine.ForwardUdpPort`, `--forward HOSTPORT:GUESTPORT/udp`) is a host UDP socket that gives
each client a flow of its own, from 10.0.2.2 and a port of its own (20000–59999); the flows expire as the guest's own
do, after 60 s idle, and share their limit (256, the oldest dropped).

### Shared memory (kwshm)

The kernel runs in the direct map, so the pages of a guest shmem file (a memfd, a file in `/dev/shm`) already lie in
the linear memory. kwshm (`drivers/misc/kwshm.c`) exports such a file, or a range of it, by id: a guest program asks
with an ioctl on `/dev/kwshm` (the Wayland relay does for its apps' buffers), the kernel pins the pages and calls
`wasm_driver_shm_attach` with their list, and `ShmDevice` keeps it as an `ShmExport` until `wasm_driver_shm_detach`.
The host then reads and writes the file in place (`Read`, `Write`: runs of consecutive pages are copied as one).
Ids are reused, so an export the kernel withdrew or refreshed is marked released and reads from it fail instead of
reaching another file. The host can also open or create files in `/dev/shm` itself (`OpenAsync`, `CreateAsync`,
`RefreshAsync`, `CloseAsync`): those requests are queued, announced with IRQ 7, taken by a kernel work item
(`wasm_driver_shm_request`) and answered (`wasm_driver_shm_reply`). No import blocks. The device is off by default
(`EnableShm`, CLI `--shm`).

### virtio devices (kwvirtio)

kwvirtio (`drivers/virtio/kwvirtio.c`) is a virtio transport whose registers are host imports. The kernel asks for
the host's devices by number (`wasm_driver_virtio_init`: a device's virtio ID, 0 past the last, so a kernel that is
offered none registers nothing), then for a device's features, config space, status and queues, and from then on
notifies a queue and asks for the interrupt status. `VirtioHost` (upstream js/core/virtio.ts) is the host's side:
split virtqueues that it reads and writes in kernel memory (the kernel runs in the direct map and the transport
offers no VIRTIO_F_ACCESS_PLATFORM, so an address in a ring or a command is an offset into the linear memory),
VIRTIO_F_VERSION_1 and the device's own features, no indirect descriptors, no event index, no packed rings. A device
model (`IVirtioDevice`) answers the config space and serves its queues: it takes the chains the driver made available
(`Virtqueue.Pop`) and gives each back with its answer (`Complete`).

The kernel makes every import on CPU 0, and the rings and the commands are touched only inside the imports. An answer
given during the notification is in the used ring when the import returns. A model that answers from another thread
has its answer kept by the transport, which raises IRQ 10 (one for all devices): the kernel's handler asks for the
interrupt status (`wasm_driver_virtio_interrupt`), and that call writes the kept answers and their used-ring entries
first. So the UP kernel, which has no barriers of its own, never sees a ring change under it. A malformed chain (a
loop, a descriptor outside the table, memory the kernel does not have) stops the device until the driver resets it.

### Graphics card (virtio-gpu)

`VirtioGpu` (upstream js/core/virtio-gpu.ts) is a virtio-gpu device model for the kernel's stock
`drivers/gpu/drm/virtio` driver: `/dev/dri/card0` and `renderD128` in the guest, KMS with one connector on one
scanout. The guest gets it with `Gpu` (`VirtioGpuOptions`: the display's size and DPI, from which the EDID's one mode
and its physical size come; CLI `--gpu`). `SetDisplaySize` tells a running driver of another size (a display event,
which the guest sees as a hotplug).

*2D.* Display info and EDID, resources of 4 bytes a pixel with their backing (guest pages the driver attached, read
in place), SET_SCANOUT, TRANSFER_TO_HOST_2D and RESOURCE_FLUSH; the cursor queue is taken and ignored. The device
offers no capsets, so Mesa in the guest renders in software on dumb buffers. The host keeps a copy (XRGB8888) only of
resources that were scanned out: a transfer copies its rectangle into the copy, `Flushed` announces a frame and
`CopyScanout` reads the copy, so a reader never sees half a transfer. Commands are answered inside the notify import.

*3D.* With `Virgl` (`VirglMode.Preferred` or `Required`; CLI `--gl`) and the native
[virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer), the device offers VIRTIO_GPU_F_VIRGL and the
renderer's capsets, and Mesa's virgl driver in the guest renders through it on the host's OpenGL. The commands map to
virglrenderer's calls as in QEMU's `hw/display/virtio-gpu-virgl.c`: capsets, contexts, 3D resources, transfers to and
from the host, and SUBMIT_3D, a context's stream of GL commands. A 3D resource's backing is given to the renderer in
place (an iovec of the guest's pages), so a transfer copies between the guest's memory and the GPU. There is no
VIRTIO_GPU_F_CONTEXT_INIT (with it the driver attaches a PRIME import made before a file's first 3D use to no
context) and there are no blob resources: the guest's driver is virgl, not Venus, and it maps nothing of the host's.
Dumb buffers stay with the 2D model.

`VirglRenderer` loads the library and drives it from one thread, which owns the GL contexts and makes every call into
it: WGL core profile contexts of the version virglrenderer asks for, all in one share group, on a window that is
never shown. With a renderer the device only takes the commands inside the notify import; they run in order on the
renderer's thread, and their answers go back at the kernel's next interrupt. The answer of a fenced command is its
fence's signal, as in QEMU: it waits until the host's GPU is done with everything before it. Fences are polled
(`virgl_renderer_poll`; virglrenderer's own thread for them needs what Windows has not) after each batch of work,
and while one is pending the thread waits on a GL sync object, a millisecond at a time, so the GPU finishing wakes
it. A 3D resource on the scanout is read back from the GPU at each flush. `ReadResource` reads any flat 3D resource
back, after every command the guest sent before the call: the Wayland compositor's way to a GL app's buffer (see
Wayland desktop).

virglrenderer keeps one state a process, so a process has one renderer and one machine's card holds it at a time (a
second machine gets the 2D card with `Preferred` and none with `Required`; disposing the first machine gives the
renderer back, reset). Its thread and GL contexts live as long as the process.

The native library is not in the repository. `eng/fetch-virglrenderer.ps1` (or `.sh`) downloads the packages pinned in
`eng/virglrenderer.txt` (MSYS2's CLANG64 and CLANGARM64 builds of virglrenderer 1.3.0, libepoxy and winpthreads; they
link the UCRT and need nothing else), checks each SHA-256 and puts the DLLs with their licenses into
`artifacts/virglrenderer/win-x64` and `win-arm64`. `Nunkernel.Host`'s project copies what is there into
`runtimes/<rid>/native` of every output. A process loads its own architecture's library: from the directory
`VirglDirectory` names, else from the one `NUNKERNEL_VIRGLRENDERER` names, from `runtimes/<rid>/native` of the
application directory, from the application directory, or from `artifacts/virglrenderer/<rid>` of the current or the
application directory or one of their parents (`VirtioGpu.FindRenderer` tells which). Where there is none, or the
host has no OpenGL the renderer can use, `Preferred` gives the 2D card and `Required` none; the log says why.

Windows only so far, since the GL contexts are WGL's. On x64 it runs (tried on a Radeon 780M, OpenGL 4.6). On arm64
nothing of it has run: the libraries are fetched and packaged as for x64 and the code has nothing specific to an
architecture, but which OpenGL such a machine offers the renderer (its driver's, or the OpenGL Compatibility Pack's
on Direct3D 12), and whether virglrenderer is content with it, is not known.

### Managed devices (rlcdev)

Character devices of the guest served by C# objects of the host ([managed-devices.md](managed-devices.md) has the
design, the wire protocol and the API): the host names a node, `/dev/NAME` appears, and the file operations a guest
program makes on it (`open`, `read`, `write`, `ioctl`, `poll`, `fsync`, `close`) are answered by a `ManagedDevice`
and the `ManagedDeviceFile`s it opens. The nodes are given at boot (`ManagedDevices` in `LinuxMachineOptions`; they
exist before init runs) or added and removed while the machine runs (`LinuxMachine.ManagedDevices`).

The guest's side is a driver of the kernel Nunkernel carries (`kernel/patches/0007-*`): rlcdev
(`drivers/char/rlcdev.c`), bound to a virtio device of a private ID (`0x524c0001`) on kwvirtio. Each node is a device
of the class `rlcdev` whose node devtmpfs makes with the host's mode and owner; each operation is a request on the
device's request queue that the caller sleeps on, cancelled through a queue of its own when a signal comes; each open
file has a readiness mask that the host sends with its answers and in events, and which `poll`, `select`, `epoll`
and `SIGIO` use without asking it. `ManagedDeviceTransport` is the host's model: it copies each request out of the
ring inside the notification and runs its handler on the thread pool (or inline, for handlers that never block),
whose answer comes back at the kernel's next interrupt. Snapshots of a machine with managed devices are refused.

## Guest JIT (M6)

kwemu, the aarch64 emulator inside the kernel, has a JIT tier: it translates hot blocks of guest code (regions of up
to 16 blocks) into small Wasm modules and asks the host to install each one in a slot of the kernel's function table;
it then enters the block through `call_indirect` instead of interpreting it. The modules import `env.memory` and
`env.table` from the kernel and export `f(x, cpu, irqp, jl) -> i64`. `JitHost` implements the three imports
(contract in upstream src/emu/jitcore.zig, host in js/core/jit.ts):

| Import | Implementation |
|---|---|
| `kw_host_jit_caps` | Available, 32-bit memory, the kernel's table offered as `env.table`, SIMD with fused multiply-adds, tail calls and chaining (module format v1) |
| `kw_host_jit_compile(ptr, len, slot, flags)` | Copies the module, queues it for a background compiler thread and answers 2: "installed, and compiles are costly here", for which kwemu doubles its compile threshold (to 2^19 instructions with the repository's kernel, built with 2^18, and to 2^18 with upstream's own; `NUNKERNEL_JIT_COST` sets another answer, 0 for none) |
| `kw_host_jit_free(slot)` | Puts the slot's stub back and drops the module (discarding a compile still in progress) |

`WasmCompiler.CompileLinked` compiles a module against the kernel's compiled module: the generated code reads the
kernel's static fields for the memory pointer, its bounds and the function table directly (so the module shares the
kernel's memory and table, and its own `call_indirect`s reach kwemu's helper functions; on a guarded memory it checks
no bounds either), and it takes its canonical
type IDs from the kernel's `WasmTypeRegistry`, so type checks agree in both directions. Only its globals are its own.
The modules go into collectible assemblies, sixteen that a compiler thread compiles one after another into each
(`LinkedAssembly`; the runtime gives every collectible assembly heaps, a block of code and memory mappings of its
own, and with an assembly per module a boot of the .NET SDK benchmark had eight times the mappings, 200 MiB more
memory and took 3% longer: dotnet-guest-performance.md, Modules that share an assembly), with their functions
marked `AggressiveOptimization`. An assembly holds the modules of one kernel instance: the copies of the kernel that
several CPUs run are assemblies of one name, and a dynamic assembly binds every reference to an assembly of that
name to the first one it referenced. A module's entry point (`RuntimeMethodHandle.GetFunctionPointer`) replaces the
entry point of the slot's entry in the kernel's
function table (a pointer-sized store; the entry's type stays, and the module's must be the same).

The entry point is taken after the code is compiled (`LinkedModule.Prepare`, then `EntryPoint`). For a method that
has no code yet the runtime answers with the address of a stub of its own, which jumps through a pointer to the code
once there is some; for one that has code, with the code's address. Both are valid for good, but through the stub
every entry into a module, from kwemu's run loop or from a chained module, pays a second indirect jump through a
pointer on another page: entering the code directly made the shell loop of the benchmark 20% faster, awk 15% and
sort 7% (see Performance). For the same reason `Prepare`
compiles the regions split off a function before the function: the JIT turns a call to a method that has code into
a call to the code, and a call to one that has none yet into a call to its stub.

**Chaining.** A block of guest code is short, and branchy code leaves a module after a block or two: in a shell loop
two thirds of the entries into compiled code run one block and leave, and an entry runs 17 guest instructions on
average. Returning to kwemu's run loop for each of those transfers (the block lookup, the checks, a `call_indirect`
back in) took about a third of the guest's time. With the tail-call and chaining capabilities kwemu ends each module
with that fast path itself and a `return_call_indirect` into the next block's slot. `FunctionCompiler` compiles
`return_call` and `return_call_indirect` to CIL tail calls (`tail.` `call`/`calli`, `ret`), which the JIT turns into
a jump when the arguments fit the caller's own argument area, as they do between functions of one signature: the
chained modules share one frame and return to the run loop only when the chain ends. The table's type check stays. A
slot whose code has not arrived from the background compiler still holds its stub, which hands the block back to the
interpreter exactly as it does when the run loop enters it. `EnableJitChaining` (on by default) turns it off;
`JitStatistics.Chained` counts the modules compiled with a chained exit. In the benchmark below it takes another
10–20% off the transfer-heavy workloads.

**SIMD.** Offered SIMD (upstream's cap_simd), kwemu translates the guest's AdvSIMD instructions and its crypto
extensions (AES, SHA1, SHA2, SHA512, PMULL) to Wasm SIMD; without it they go through the interpreter even inside
compiled code. With cap_fma, which promises that the relaxed
multiply-adds are fused, its fused multiply-adds use them too. `JitHost` offers both (`EnableJitSimd`, on by
default; CLI `--no-jit-simd`), and the compiler has every SIMD instruction (see Generated code; the relaxed
multiply-adds are `Vector128.FusedMultiplyAdd`, fused on every processor). kwemu keeps the vector registers in v128
locals that it loads from and stores to the register file, as it does the others; the register homes are for i64
locals only, so these stay locals (their accesses through the register file use its address base, and a vector
store over a scalar register's home keeps that register in a local). Its translations of the crypto instructions
work lane by lane: in OpenSSL's SHA-256, a third of the SIMD instructions are `i32x4.extract_lane`, then shifts,
`replace_lane`, ors and shuffles; the JIT compiles each to one or two instructions (`pextrd`, `pinsrd`, `pshufb` for
a shuffle, whose indices are constants). `JitStatistics.Simd` counts the modules that use SIMD.

**Transfers inside a module.** A region is a state machine: its loop starts with a `br_table` on a local, with a
target per member, and a member that goes on to another one assigns the local a constant and branches to the loop.
Compiled as written, every such hop loads the local and jumps through the table, an indirect jump that the
processor predicts badly (the next member depends on where the guest's code went). `FunctionCompiler` recognizes a
loop whose body is nothing but blocks, the index's `local.get` and the table (`EmitBranchTable`), keeps the labels
of the table's targets with the loop, and compiles a `br` to the loop that follows a constant assigned to the
index local into a branch to that constant's target (`EmitDispatchedBranch`). Only the first dispatch of an entry,
whose member comes from kwemu's state, still uses the table. The shell loop of the benchmark runs 14% faster with
it; the other workloads change within the noise.

**Registers in the register file.** kwemu's code works on the guest's registers in Wasm locals. A module's prologue
loads every register its region uses from the register file (`x`, the first parameter, plus a constant), its exit
stores those the region writes, and around a call of a helper it stores what it has written and loads everything
again. That suits an engine built around Wasm's locals. Here the registers of a region (twenty on average) are
twenty values alive across the whole dispatch loop for a JIT with fourteen machine registers: it keeps most of them
in the frame, so the prologue copies them from the register file to the frame and the exit copies them back, and the
code between loads them from the frame and stores them to it, while an entry runs a block or two of the region's
sixteen. With `registerHomes`, `CompileLinked` gives such a local no local of the method at all
(`FunctionCompiler.PlanHomes`): a `local.get` is a load from the register file and a `local.set` a store to it, and
the loads and stores between the local and the register file, the prologue's and the exit's included, are left out.

- A candidate is an i64 local whose first load is from a never-assigned parameter's address plus a constant, its
  "home" (`local.get p`, `i32.wrap_i64`, `i64.load`, `local.set`), with no other local at that home and no other
  access through the parameter that overlaps it.
- A local that one member of the region uses more than sixteen times keeps its local: the working registers of a
  long straight-line computation (md5's rounds), where a load and a store per use cost more than the entry and the
  exit do. Measured, md5sum takes 36% longer without this limit and the same as before with it, at a small part of
  what the others gain (gzip 19% instead of 22%).
- The change must be nothing that a call or the caller can see. A pass over the function (`CheckHomes`) follows two
  facts per candidate, for the function as written: whether the local holds what its home will hold at this point,
  and whether the home as written holds that too. A `local.get` needs the first; a call (which may read and write
  the whole register file) and every way out of the function need the second; after a call no local holds until it
  is loaded again; where paths join, what holds on each holds, and a branch back to a loop must bring what the loop
  started with. A register that is not written back before some call or exit, or is used after a call without being
  loaded again, keeps its local. So do the registers a region writes when it has one of kwemu's slow paths for a
  floating-point instruction, which writes back only what its helper reads: about a sixth of the candidates.
- What the pass cannot see, the host promises: while a module runs, nothing reads or writes a home but the module's
  own loads and stores of that form and the helpers it calls. kwemu's code keeps to that for the registers it holds
  in locals; it could not hold them otherwise.
- The IL of a load or store through the parameter's address base is larger than a local's (2–4 instructions for
  one), and what was left out makes up for it only in part: 3% more IL over a run's modules. A function that fits
  the JIT's limits must still fit them, so near the limits the candidates that add most keep their locals.
- A store to the register file takes its value from a temporary of that register's own, and a `local.get` of the
  register that follows in the same straight stretch of code reads the temporary: no load, and no wait for a store
  that has only just been issued (kwemu's code often increments a register and uses it as an address at once). A
  stretch ends where other code can come in (a loop's start, an `else`, an `end`) and at a call, which may write
  the register file. It costs no IL (a `ldloc` for a load). A function that uses SIMD keeps one temporary for all
  its stores and loads as before: the JIT's inlined vector code gives its method more locals than the JIT tracks
  (SHA-512's most), and past that number a temporary per register makes the code worse (1–3% more instructions
  with the limit lowered to try it). Measured with `openssl speed` (5 s each, six rounds of both in turns), a
  temporary per register in those functions made SHA-512, SHA-256 and AES-128-CBC 1.5–3% slower (± 1.4–1.8%) and
  SHA-1 and AES-128-GCM 1–3% faster (± 2.7%), ChaCha20 the same: nothing to gain there.

Of the 2,977 register locals in the 157 modules of a run, 2,350 stay in the register file (in 143 modules), and the
methods have a third fewer locals. `EnableJitRegisterHomes` (on by default; CLI `--jit-local-registers`) turns it
off, and `JitStatistics.RegistersInMemory` counts the registers. See Performance for what it gains.

Departures from upstream's host:

- **Background compilation.** Compiling these modules takes about 1.3 ms per KiB of Wasm with the three compiler
  threads of a four-core machine at work beside the kernel's (1.0 ms on one thread alone; a 10 KiB module gives about
  15 KiB of IL and takes about 13 ms), some twenty times slower than a browser's Wasm compilers. Nearly all of it is
  the JIT's own time, which is proportional to the IL (about 1.5 µs per IL instruction, whatever the method's size);
  see Performance for what was done about the rest and what cannot be had. Compiling inside `kw_host_jit_compile` would stall the guest,
  so the import only copies the module and answers at once, and up to four background threads compile it and then swap
  the entry point in (a pointer-sized store: a kernel thread entering the slot sees the stub or the code). The contract
  allows this: kwemu's stubs answer "handed back at op 0", so until the code arrives the interpreter runs the block as
  before. A generation per slot discards a result whose slot was freed or recompiled meanwhile.
- **Releasing code.** The only strong reference to a module is the host's record of the slot. A free puts the stub back
  and drops it; the runtime unloads the module's collectible assembly once all of its modules are released and no
  thread runs their code. That includes a kernel task parked in `wasm_switch_to` in the middle of a compiled block
  (it may have called into the kernel through a helper): a method on any thread's stack keeps its collectible
  assembly loaded, as JSPI's suspended stacks keep a Wasm instance alive upstream.
- **Fitting big modules into the JIT's limits.** A region is one function: its members' code in a `loop` over a
  `br_table`, each member a `loop` of its own, the guest registers in locals. The JIT does not optimize a method past
  60,000 bytes of IL, 20,000 IL instructions, 2,000 basic blocks or 8,000 local references (`ILCost`), and
  `AggressiveOptimization` does not lift that; kwemu's regions go up to 32 KB of Wasm, 17,000 instructions. Compiled
  naively that is up to 120 KB of IL and 25,000 instructions, and such functions had to be split
  (`FunctionSplitOptions`, below), which costs most where it hurts most: the big regions are the hot ones (in a shell
  loop, 40 split modules of 186 took 68% of the time spent in compiled code, 164 ns per entry against 47 ns for
  small ones). So the compiler keeps the IL small first, for the shapes kwemu emits most:
  - no bounds checks on a guarded memory (above): 4–6 instructions per access instead of 13–15, no basic blocks;
  - an integer compare followed by `if` or `br_if` becomes that branch (`blt.un` instead of `clt.un`, `brtrue`; up
    to four instructions become one);
  - a constant followed by a shift (a fifth of kwemu's instructions are constants, a third of those shift amounts)
    becomes the shift's `ldc.i4` operand, already reduced to the operand's width: two instructions instead of five;
  - an address relative to a parameter that is never assigned is computed once: kwemu addresses most of what it
    loads and stores through `cpu` and the pointer to the registers (`local.get`, `i32.wrap_i64`, the access). The
    method keeps base + parameter in a local (`FunctionCompiler.Scan` finds the parameters and marks the accesses), and
    such a load is `ldloc`, `ldc`, `add`, `ldind` instead of eight instructions.

  A region then takes about 1.2 IL instructions per Wasm instruction and 1.5 times its bytes, so that a region of
  the largest size kwemu emits comes to about 17,500 IL instructions, within the limits. In the benchmark below no
  module of 600 is split, where it was 40 of 186. kwemu's own module format v2 (one function
  per strongly connected group of members, `cap_v2`) would not help: a loop over several members stays one function,
  and upstream measured it slower.

### Splitting huge functions

`FunctionCompiler` can compile parts of a function into methods of their own ("regions"):

- A region is a block or loop without parameters, or a sequence of instructions of a body between two points where
  the body's part of the operand stack is empty (statement boundaries, found by tracking the stack height).
- The region method has locals of its own for the Wasm locals the region uses, and its call passes only what is
  live. A backwards pass over the function's structure (`FindLiveness`) finds the locals that are live where each
  region starts and where it leaves for: its end, and the labels its branches go to (a loop's label is live with the
  loop's head, so the pass repeats until those sets hold, once more per level of nested loops at most). A local
  live at the start is an argument, by value. One that the region assigns and that is live afterwards comes back
  through a reference to a copy the caller makes for the call. Whatever else the region uses is the region method's
  alone. The caller's own locals never have their addresses taken, so the JIT keeps them in registers around the
  calls; values on the operand stack below the region stay on the caller's evaluation stack.
- It returns 0 when the region ends, or k when it leaves by a branch to a label outside it (or a return); the caller
  `switch`es on that to take the branch. The values that leave with it, and the region's results, go through
  references to locals of the caller. With locals to give back, a region's exits share one block that stores them.
- One scan of a function before anything is emitted (`FunctionCompiler.Scan`) estimates the IL of every Wasm
  instruction in the units of the JIT's limits. The estimate mirrors the emitter instruction for instruction and skips
  unreachable code as the emitter does (a test compiles kwemu-shaped functions and holds it to within 10% above the
  measured IL, never below; for kwemu's real modules its instruction count is exact). Only a function past 98% of a
  limit (`Threshold`) is planned at all: the planner builds a tree of the function's blocks with the cost of each, and
  the function gives up regions until 88% remains (`Target`). Each region costs a call per entry, so a function that
  fits is left whole and one that does not gives up as little as it can. Of a program's functions (not a linked
  module's) only those are estimated whose code is large enough to reach the threshold: a byte of Wasm comes to
  1/1500 of a limit at most, and nearly all of a kernel's 15,000 functions are far smaller.
- The candidates move out in the order of `FunctionSplitOptions.Order`. `LeavesFirst`, for kwemu's modules: those
  that contain no other candidate, the largest first. kwemu's members are such loops, while the blocks around them
  hold the dispatch, which must stay in the caller so that branches between the members that stay remain jumps.
  `OutsideLoopsFirst` (`FunctionSplitOptions.OutsideLoops`), for the kernel: those inside the fewest loops, the
  largest first, so that a function gives up what it runs once per call, in a few large parts, and keeps its inner
  loops whole.
- A function that is split is compiled optimized at its first call, its regions too
  (`MethodImplAttributes.AggressiveOptimization`; a linked module's methods all are). Whole, the JIT compiled it
  once, without tiers and without optimizing it. Through the tiers, its parts would run instrumented until the
  runtime gets round to optimizing methods of this size in the background, and with an interpreter's loop among
  them that is the slowest code for seconds (see Huge functions for what it cost).
- A block that contains a tail call is never a region: its method would have a frame of its own, and the tail call
  would replace that one, not the function's.
- `CompileLinked` then measures the IL it produced (`ILCost.Measure`, which counts what the JIT's first pass counts)
  and, should a method be past a limit after all, compiles the module again with the limits lowered by the factor
  the estimate was off (`LinkedModule.Attempts`; `JitStatistics.Recompiled` and `Unoptimized` count such modules:
  none in the benchmark).
- `LinkedModule.Prepare` compiles the region methods too, on the background thread.

The nine functions of upstream's kernel past the limits give up 44 regions (`emitOp` 29, the decoder 7, `fpFast`
2, the others one each; in the repository's kernel 16: `emitOp` 4, the decoder 3, `fpFast` and the vector emitter
2 each), none above 0.52 of a limit, and what remains of each is within 0.89. `kw_run` gives up one block of 0.45
that its outer loop runs before the instruction loop (ten arguments by value, three references), and the instruction
loop stays whole. Two things had kept the kernel whole before:

- Leaves first, `kw_run` gave up twenty small blocks out of its inner loops and was still past the limits, like
  three other functions (336 regions in the kernel). Run that way, the interpreter is no faster than whole
  (1.03 ± 0.01 of the time).
- A region used to take every local it used by reference, copy all of them in and store those it assigned back at
  each of its exits. A function that gave up a single region then had those locals in memory everywhere, and with
  the largest regions first, which fits every method, the interpreter ran 12% slower than whole and unoptimized (a
  shell loop of 1.5 million iterations: 347 s against 309).

The JIT is on by default, as upstream's (`EnableJit`, CLI `--no-jit`); `-v` prints its counters. Results match the
interpreter's (tests compare the output of floating-point, integer and string workloads with and without the JIT, and
with the registers in locals), and
in a long run most released modules are unloaded (238 freed, 216 unloaded in the benchmark below).

### Native compilation (a spike)

`--jit-native` (`KernelOptions.EnableJitNative`, `LinuxMachineOptions.EnableJitNative`; off by default) compiles
kwemu's modules straight to x64 machine code instead of to CIL for CoreCLR's JIT: `Nunkernel.Runtime.Native`, a
project of its own so that the compiler source hash of `Nunkernel.Runtime`, and with it the saved kernel assembly,
stays as it is. The question was whether skipping Wasm → CIL → RyuJIT makes the guest faster. The answer of the
spike: it makes compiling more than ten times faster, so that a module is installed inside `kw_host_jit_compile`
itself, but the code runs 7–20% slower than RyuJIT's once warm, and the guest workloads are no faster at any point.

**Entering native code from CoreCLR.** A native module never calls managed code, so it needs no GC transition and no
unwinding through it:

- Every table slot that holds native code holds a trampoline of its own instead (`NativeJit`): a RefEmit method
  `long Enter(long, long, long, long)`, compiled optimized at once, that calls the code through a
  `delegate* unmanaged[SuppressGCTransition]` (`NativeRuntime.Run`, inlined into it) with a 3 KiB frame buffer of its
  own (`NativeRuntime.FrameBuffer`, an inline array, not zeroed) for the native code's locals and spills. Compiled
  kernel code and other modules call the slot like any function. Measured in a prototype, entering native code so
  costs 1.4 ns more than a managed `calli` (3.1 ns against 1.7); a normal P/Invoke transition costs 5–7 ns, a reverse
  P/Invoke into managed code more.
- A `call_indirect` (kwemu's helpers) stores the target and the arguments in the frame's header, saves the locals that
  live in registers and returns to the trampoline with status 1; the trampoline makes the call as managed code and
  resumes the native code through a shared stub (`NativeRuntime.ResumeStub`) at the address the header holds. No
  native frame is on the stack while managed code runs: a GC, an exception and a task switch inside a helper see a
  managed stack only. In return a GC waits until native code returns to its trampoline; kwemu bounds that, since every
  block of a region counts `jl` down and checks `irqp`.
- A `return_call_indirect` checks the table entry as the CIL does, then looks at the slot's record in a table of the
  JIT's own (16 bytes per table entry: the native entry point and the chained entry, or zeros): native code there is
  entered by a jump to its chained entry, which takes its parameters from the frame's header (the frame and the
  callee-saved registers stay); anything else (a stub, a module compiled to CIL) is called by the trampoline (status
  2), so that a chain into CIL code keeps the trampoline's frame until it returns.
- A trap returns status 3 and its kind; the trampoline throws the same `WasmTrapException` as the CIL code.
- Machine code goes into executable chunks that are never freed (a parked kernel task may return into a module that
  was freed); the trampolines, one per slot, stay too. Linux x64 only (the System V calling convention), with SSE4.1,
  SSSE3, POPCNT, LZCNT and BMI1, FMA for the relaxed multiply-adds, and a guarded memory.

**The compiler** (`X64Compiler`) takes one function in one pass over its instructions, after an analysis pass:

- The operand stack is lazy: constants, locals and comparisons become code only where an instruction uses them, so
  most operands are immediates, registers or memory operands of that instruction, and a comparison feeds the `if`,
  `br_if` or `select` after it through the flags (`cmov` for a `select`).
- The eight most used locals (uses weighted by loop depth) live in callee-saved registers for the whole function; a
  parameter that is never assigned and used as an address gets a register for its low half (a "view"). The other
  locals live in the frame.
- The CIL backend's register homes (above), with its check ported (`X64Compiler.Homes`): a register's home in kwemu's
  register file, addressed as `[membase + view + offset]`, is as cheap as a frame slot, so a local that passes the
  check simply lives there and its loads and stores in the prologue, the exits and around calls are left out. The
  locals that get machine registers keep their loads and stores.
- A local in memory (a home or a frame slot) that a `local.set` takes from a scratch register stays cached in it:
  reads take the register, and the store waits until the register is wanted or the code reaches a branch, a label,
  a call or a way out (write-back). Labels that only forward branches reach keep what every branch to them agrees on
  (kwemu's side exits, `if ... br exit end`, are everywhere); a loop's head forgets all. A local that holds a known
  constant is that constant (kwemu builds constants with `mov` and `movk`), so they fold.
- An i64 operation followed by `i64.const 0xFFFFFFFF; i64.and` (kwemu's 32-bit operations) is one 32-bit operation;
  the mask alone is a 32-bit move. The dispatch of a region's loop becomes direct branches after a constant
  transition, as in the CIL backend.
- Floats in xmm registers with Wasm's semantics (NaN and -0 in `min` and `max`, trapping truncations), and the SIMD
  instructions kwemu emits (v128 loads and stores, `load32_zero` and `load64_zero`, `i64x2` lanes and splats,
  shuffles and swizzles with `pshufb`, `i32x4.eq` and `max_u`, `i64x2.add` and `sub`, the bitwise operations, the fused
  `relaxed_madd`). A module with anything else (another SIMD instruction, `i64.trunc_f*_u`, a call type other than
  kwemu's, a table other than table 0) throws `NotSupportedException`, and `JitHost` compiles it to CIL as before.

Of the 485 modules of a recorded run (`NUNKERNEL_JIT_DUMP`), all compile, in 0.6–0.8 ms each on average (0.12 ms per
KiB of Wasm), to 1.5 times their bytes; RyuJIT takes about 1.3 ms per KiB. In a run of the workloads below, the CIL
backend compiled about 395 modules in 2.8–3.3 s of background time (7–8 ms each, at most 67–114 ms); the native one
compiled them in 0.42–0.44 s inside `kw_host_jit_compile` (now `NUNKERNEL_JIT_NATIVE_SYNC=1`; by default native
compiles run on a thread of their own), at most 37 ms, which is its first module: the compiler is itself managed code
that the JIT compiles in tiers.

**Speed.** The base shell's workloads (the table under Performance; seconds of guest time):

| | shell loop | awk | sort | md5sum |
|---|---|---|---|---|
| CIL, first run after the start (two runs) | 0.82–0.84 | 3.33–3.39 | 1.46–1.48 | 0.17–0.19 |
| native, first run after the start (two runs) | 1.05–1.18 | 4.19–4.35 | 1.75–1.80 | 0.17–0.21 |
| CIL, best of three in one session | 0.81 | 3.39 | 1.44 | 0.15 |
| native, best of three in one session | 0.88 | 4.05 | 1.68 | 0.16 |

The native code was up to 50% slower than the CIL at first (awk 5.4 s against 3.8, the shell loop 1.25 against
0.85), and a sampling profile guided what followed. With no
`perf` in the container, a script of a few dozen lines opened a software CPU-clock event per thread of the process
(`perf_event_open`, user space only) and attributed the samples through the runtime's perf map (`DOTNET_PerfMapEnabled`)
and one the native JIT writes of its own code (`NUNKERNEL_JIT_NATIVE_MAP`). What it showed:

- Native code ran 85% of the guest thread's time, the kernel's CIL 6%. Counters in the code
  (`NUNKERNEL_JIT_NATIVE_COUNT`) put 149 million chained entries against 4.5 million entries from managed code and
  0.38 million helper calls in a run of the four workloads: the trampolines and the call protocol cost nothing that
  shows; the chains and the modules' prologues and exits are the work.
- Without register homes every chained entry copied the region's registers from the register file and back. With
  them (single runs): the shell loop 1.25 → 1.09 s, awk 5.42 → 4.98, sort 2.20 → 1.80. Of the 5,960 candidates of
  the 485 recorded modules, 5,580 pass the check and 4,983 stay in memory (the others get machine registers).
- A home or a frame slot loaded right after it was stored (kwemu increments a register and uses it at once) waited
  for the store: caching the stored value took awk 4.59 → 4.20 s, md5sum 0.30 → 0.22, the shell loop 1.13 → 1.03.
- kwemu's 32-bit operations cost an extra zero extension each on md5's dependency chains: fusing the mask took
  md5sum from 0.21 to 0.15–0.16 s, as fast as the CIL.
- What did not show above the runs' spread (±5–10%): write-back in place of writing through, keeping the caches
  over labels, constant stores weighing less when the registers are handed out, nine or ten locals in registers
  instead of eight, other loop weights, a higher weight for the views.

For the same modules, the native code has 12–30% more instructions than RyuJIT's and about as many memory accesses
(compared on the JIT's disassembly, `DOTNET_JitDisasm`, of eight hot modules). The difference is the register
allocator: one set of registers for a whole function against RyuJIT's allocation by live ranges, in functions with 40
to 80 locals and sixteen members. That is the next step if the work goes on: registers per member of a region, with
the locals written back where the member leaves (the write-back cache already does that for scratch registers, for
straight stretches). A compiler that compiles fast and installs at once is also a natural first tier: native code at
once, and the CIL backend in the background for the modules that turn out hot, swapped in as now.

**Tiered: native code first** (`--jit-tiered`, `KernelOptions.EnableJitTiered`). Native compiles run on a thread of
their own (`NUNKERNEL_JIT_NATIVE_SYNC=1` compiles inside `kw_host_jit_compile` instead), so a slot holds its stub for
about a millisecond instead of the CIL compilers' 13–19 ms, and the kernel's thread does not wait. The native code
counts its entries (chained ones too) in a cell of its own; every 10 ms the native JIT's thread sends the modules past
`NUNKERNEL_JIT_PROMOTE` entries (100,000 by default; 0 sends every module) to the CIL compilers, and the CIL code
replaces the native code as the slot's function: kwemu's run loop and the CIL modules enter it. Native modules still
chain to the native code, whose record stays: a chain from native code into managed code is a call from the
trampoline, which keeps its 3 KiB frame until the call returns, and native and CIL modules alternating along one
chain would pile those frames up. On the .NET SDK workload of docs/dotnet-guest-performance.md the tier does not pay
(see "A native first tier" there): what it can take away, the wait for a compiler and the compilers' work, is a few
percent of that boot by now, and native code costs about as much while it runs.

`tests/Nunkernel.Runtime.Native.Test` compiles every module both ways and runs both from the same table slot of a
kernel-like host (see Verification). `NUNKERNEL_JIT_NATIVE_OPTS` turns the optimizations off one by one (`nohomes`,
`noforward`, `nomerge`, `nofuse`, `nodispatch`, `regs=N`) and `-v` prints the native JIT's counters.

## Several CPUs (the SMP kernel)

One CPU is the default, on the UP kernel. `LinuxMachineOptions.Cpus` (`KernelOptions.Cpus`, CLI `--cpus N`,
at most 16) runs the SMP kernel instead: upstream's `CONFIG_SMP` build of the same tree, an instance of the module
per CPU on one shared memory (upstream `.agents/kernel/smp.md`, `js/core/cpu.ts`).

- **The kernel.** The kernel file carries the SMP kernel as a patch to its UP kernel (the custom section
  `unkernel.kernel.smp.kwpatch`, format KWP1): tables that renumber the UP kernel's function, global and type
  indices and its data addresses to the SMP kernel's, so that the two code sections are the same bytes wherever
  they do the same, then a byte difference in the manner of bsdiff. `KernelPatch` applies it (a port of upstream's
  `js/core/kpatch.ts` and `kremap.ts`; 0.14 s) and checks the SHA-256 of the base and of the result against the
  patch's. The repository's file carries the SMP build of its own patched tree (`eng/build-kernel.sh`), with the
  same changes to kwemu; kwemu's state, 32 MiB with them, is allocated per CPU.
  The SMP kernel has 16,573 functions, imports its memory as a shared one, has four more imports
  (`wasm_cpu_count`, `wasm_cpu_start`, `wasm_init_flag`, `wasm_stack_drop`) and exports `kw_secondary_entry`. It is
  another module with another compilation ID, so it has a saved assembly of its own (`kernel/unkernel.smp.cil.dll`:
  see The saved kernel assembly) and a precompiled image of its own; without either it is compiled at start-up, once
  per CPU.
- **Atomics.** The SMP kernel has some 14,000 atomic instructions (the threads proposal, prefix 0xFE): 2,940 loads,
  2,935 16-bit additions (a ticket lock's unlock), the read-modify-writes of `atomic_t` and the bit operations,
  820 compare-exchanges, eight `memory.atomic.wait32` and two `notify`. The compiler emits each as the address of a
  plain access (checked, or unchecked on a guarded memory) and a call of a `WasmOps` helper, which checks the
  alignment (an unaligned atomic access traps) and uses `Interlocked` or `Volatile`. Every access is sequentially
  consistent: a store is an exchange, since a volatile write is no barrier for the reads that follow it, and what
  `Interlocked` lacks (8- and 16-bit additions and logic, exclusive or) is a loop of compare-exchanges.
- **Waits.** `memory.atomic.wait32` and `notify` are futexes on the memory itself on Linux (`AtomicWaiters`): the
  system compares and sleeps as one step, and timeouts have the resolution of its timers, which matters because the
  kernel waits for a lock's holder 100 µs at a time. Elsewhere, and for `wait64`, waiters queue in a table by address
  (a lock per bucket; a notifier looks there only while somebody is counted as waiting, and a waiter is counted
  before it reads the value); there a timeout is rounded up to milliseconds, as CPU 0's idle is on the UP kernel,
  and one below a millisecond is spent yielding. A wait on a memory that is not
  shared traps.
- **An instance per CPU.** The kernel's globals (`current`, the stack pointer, the interrupt flag) are per instance,
  which is how they are per CPU. Generated code keeps globals in static fields, so every CPU has a copy of the
  compiled kernel: a load of a copy of the precompiled image in a load context of its own, or another compile, made
  while CPU 0 boots. A copy of the file (`kernel-….2.dll`, kept in the cache), because the runtime gives an image's
  precompiled code to one module only: a second load of the same file is compiled by the JIT again, the
  interpreter's huge functions unoptimized (three times the code), and Chromium's compositor ran 3–4 times slower
  on such a CPU than on CPU 0. The saved assembly of the SMP kernel is CIL only and has no such code to lose:
  every CPU loads the one file, which the JIT compiles for each, and no copy is written next to it.
  `wasm_cpu_start(cpu, idle)` starts the CPU's first thread
  (`SecondaryCpu`), which checks that the word behind `wasm_init_flag` reads 2 (the start function of an instance
  initialises the data segments unless it does), instantiates the copy on the same memory and enters
  `kw_secondary_entry(idle)`. The kernel asks for the other CPUs after boot, the first time CPU 0 idles for 20 ms
  once init runs (`kw.smp=boot`: in `smp_init()`), and `kwtty serve` listens only once every CPU is online, so a
  guest program sees all of them.
- **Tasks.** Each CPU has a `TaskSwitcher`: a task's stack is a thread that runs that CPU's copy of the code, so a
  task stays on its CPU, as upstream's stays in the thread that holds its JSPI stack (`ARCH_TASKS_STAY_ON_CPU`). The
  kernel moves a task only where its stack holds nothing: it starts the task afresh on the other CPU, and the old
  CPU calls `wasm_stack_drop(task)`, at which the parked thread unwinds and takes the next new task.
- **Interrupts and idling.** Other CPUs set their interrupts for CPU 0 in `wasm_host_irqs` and notify it. So the
  host sets a device's bit there at once, atomically, and notifies too (for the UP kernel, which reads and writes
  the word plainly, bits wait for a kernel thread to pass by), and CPU 0 idles in a wait on that word, which an
  interrupt from another CPU ends as a host event does. A secondary idles in the kernel itself (`wait32` on its
  own word, with its timer's timeout).
- **Devices** stay with CPU 0: the kernel calls every device import there and queues what other CPUs want. A
  secondary's host serves the clocks (CPU 0's), randomness, console and panic output (the console under a lock,
  in the order of the kernel's calls), the yields, the exit, task switches and the guest JIT; any other import
  there is a kernel bug and ends the session.
- **The guest JIT** is per CPU, as upstream's: each CPU's kwemu has its own block cache and compiles into its own
  instance's function table through a `JitHost` of its own. The hosts share the compiler threads
  (`JitHost.CompilerPool`), and `JitStatistics` adds them up.

Measured on a 4-core host with upstream's kernels, one run each: the base shell's rows with the kernel compiled at
start-up, and `dotnet`
10.0.404 on Debian with the SDK mounted and the kernels precompiled (`dotnet new console`,
`dotnet build --disable-build-servers` and `dotnet run --no-build`):

| | 1 CPU (UP kernel) | 2 CPUs | 2 CPUs, the work pinned to one | 4 CPUs |
|---|---|---|---|---|
| Two `seq \| awk` at once | 7.5 s | 3.5 s | | 3.7 s |
| `seq 1 300000 \| awk` (two processes) | 4.5 s | 3.6 s | | 3.6 s |
| awk alone | 3.2 s | 3.6 s | | 3.3 s |
| `dotnet new console` | 50 s | 75 s | 50 s | 83 s |
| `dotnet build` | 171 s | 130 s | 175 s | 153 s |
| `dotnet run --no-build` | 21 s | 32 s | 21 s | 37 s |
| Guest JIT modules compiled (time in the background) | 5,129 (59 s) | 8,342 (98 s) | 4,895 (54 s) | 10,576 (164 s) |

Work that is parallel runs in parallel: two jobs take half the time, and the build, which has two tasks that want a
CPU on average (23% of the samples of the UP kernel's run queue had one, 56% two, 20% more), takes 0.76 of the
time. The SMP kernel itself costs little: pinned to one of its CPUs the whole sequence takes what it takes on the
UP kernel (a single process 10–19% more in the short runs above). What a program that starts and stops pays for
is the JIT per CPU. A task that moves finds none of its code compiled on the other CPU (551 moves in the
sequence), and threads of one process on two CPUs each have theirs compiled: 8,342 modules where the UP kernel
compiled 5,129, of which only 290 were the same bytes on both CPUs (kwemu forms its regions from what each CPU ran),
so nothing the host could share. (Later measurements with the repository's kernel put the loss elsewhere. What
kwemu's CPUs could share among themselves is 3% of a boot of the SDK's commands. What those commands lose on a second
CPU is .NET's tiered compilation: on more than one processor the runtime resumes its background compilation of
optimized code after 100 ms without a new method, which in a slow guest is the middle of a command's startup, and on
one processor, or pinned to one, after 1 s. With `DOTNET_TC_CallCountingDelayMs=3E8` in the guest the commands take
on two CPUs what they take on one: dotnet-guest-performance.md, What two CPUs could share and What the guest adds on
a second CPU.) The compiler threads are not what is short: three per CPU change nothing
(76, 128 and 34 s), and neither does a single one on the UP kernel (52, 175 and 22 s). Four CPUs on four cores
leave the compiler threads no core of their own.

## Snapshots

A running machine is saved and resumed in another machine, in the same process or another (upstream
`js/core/snapshot.ts` and `kernel.ts`; the kernel side is upstream's and was in the kernel already). The kernel parks
every task at a point where all of its state is in memory, so a snapshot is the guest's memory plus a few host values.

- **Taking one.** `KernelHost.SnapshotAsync` (`LinuxMachine.SnapshotAsync`) checks what cannot be in one (a graphics
  card, a kernel without the `kw_resume` export, a disk that is not an `ISnapshotBlockDevice` or cannot be in one
  now) and raises IRQ 8, with IRQ 11 when the machine stops after it (`DropCaches`: the kernel drops its clean page
  cache, which then counts as free). kwparkd parks every task (`arch/wasm/kernel/park.c`: user tasks frozen, kernel
  threads at their park points, on SMP the other CPUs held) and calls `wasm_snapshot_point(result, blocker,
  free_map, free_bits)` on its own thread: result 0 at the consistent point, with a bitmap of the free pages (a bit
  per 4 KiB page), or an error and the name of the task that did not park. At the consistent point the host refuses
  when requests are in flight (block requests not completed or completions not taken, a kwshm request) and answers
  `-EBUSY`, which unparks the kernel, and the snapshot fails with a `SnapshotException` (so do a mount that is being
  mounted, a 9p request not answered yet, and, with a mount, vsock packets queued for the guest: below). Otherwise it
  seals the disks
  (below) and copies the memory in 64 KiB chunks, leaving out the free pages (zero in the copy) and the chunks that
  are zero, then records the monotonic clock, the console size, the console input the guest had not read and the
  devices' host side. Then:
  - without options, it returns 0 and the kernel unparks and runs on;
  - with `Stop`, the host ends the machine ("stopped after a snapshot") and throws `StackDroppedException` out of
    the import, so the thread unwinds without running another instruction of the kernel and no task writes a disk
    after the seal;
  - with `Commit`, the kernel's thread waits at the consistent point while the commit stores the snapshot (on SMP the
    other CPUs stay held), up to `CommitTimeout` (30 s). Done, the machine stops as with `Stop`; failed or timed
    out, the commit's token is cancelled, the snapshot fails with a `SnapshotCommitException` and the kernel runs
    on, so a failed save never loses the machine. The CLI's `{suspend=FILE}` is a commit that writes the file.
- **Resuming one.** `KernelOptions.Restore` (`LinuxMachineOptions.Restore`, CLI `--restore`): before anything runs,
  the host checks the CPUs (as many as the snapshot's: each task is held on its CPU), the disks, the devices and the
  kernel (the `kw_resume` export, and its `linux_banner` against the snapshot's fingerprint). The memory has the
  snapshot's size. After instantiation, which writes the data segments, the snapshot's chunks are copied in and the
  others below `_end` cleared; above `_end` the fresh memory is zero already, so the pages the snapshot does not
  have stay uncommitted. The host then enters `kw_resume` instead of `_start`; on SMP the kernel starts the other
  CPUs with `wasm_cpu_start` as at boot, and they enter `kw_secondary_resume`. The monotonic clock goes on from the
  snapshot's (an offset in `WasiHost`), the unread console input is queued again, the console size is the
  snapshot's when the new machine has none. The kernel does the rest: kwemu forgets its JIT code (`kw_host_reset`)
  and asks the host's capabilities again, so the restored machine may compile with another engine (`--cpu-native`
  or not); kwvsock resets its connections; kwparkd steps the realtime clock and reseeds the random generator
  (`random: crng reseeded due to virtual machine fork`).
- **Devices.** `DeviceSnapshots` keeps what the kernel told a device's host side once and does not tell a restored
  host again: kwvsock's guest CID and largest packet, kwnet's MAC (the network is attached to the restored device),
  kwshm's exports with their pages (the kernel keeps the pages held), and the mounts (below). A device is in the snapshot when it was
  configured, null inside when its driver had not started (it starts after the restore, as at boot); a restore needs
  the same devices configured. The graphics card is refused.
- **Disks** are not copied. `ISnapshotBlockDevice` gives each disk's identity, write generation and stamp
  (`DiskSnapshotState`), which a restore compares (`DiskSnapshots.Mismatch`): a disk written since would not match
  the restored kernel's caches. A writable `FileBlockDevice` keeps a sidecar, `IMAGE.kwsnap` (`{"uid", "gen"}`):
  the first snapshot gives the image a random uid; the first write after the disk is opened or sealed raises the
  generation, and the sidecar is written before the data. So a restore refuses the image after the guest ran on
  past the snapshot and wrote it, after a restore of the snapshot wrote it, after a boot wrote it, and a copy of it
  (no uid). Sealing flushes the image to the device. A read-only image is known by its size and the SHA-256 of its
  first 64 KiB, with its size and modification time as the stamp (another program wrote it). The distro image's
  identity starts with `distro`, so that the CLI finds the image a snapshot was taken with by its path. A
  `MemoryBlockDevice` can be in one only until it is written, its blocks not being saved (an overlay over a
  read-only image that nothing wrote yet). A restore with a missing data disk is refused rather than given a new one.
- **Format.** Upstream's (`KernelSnapshot.WriteTo`): `KWSNAP1\n`, a u32 header length, a JSON header (version,
  fingerprint, CPUs, memory size, free bytes, monotonic clock, console size, input length, chunk count, disks,
  devices, and `host: "nunkernel"`), the unread input, then each kept chunk as a u32 index and its 64 KiB,
  little-endian. Readers ignore header fields they do not know. A snapshot resumes only on the kernel build it came
  from, and the repository's kernel carries Nunkernel's patches, so upstream's snapshots and Nunkernel's do not
  cross in practice.

- **Mounts** survive a restore, as upstream's (`mounts.ts`, `9p.ts`). At the consistent point every 9p session must
  be quiet: its reader has answered every byte the guest sent (`P9Server` counts the bytes of the requests it
  answered against the bytes the vsock connection received), nothing waits in the connection either way, and no vsock
  packet waits for the guest, since the kernel keeps these connections and a packet lost would break the session.
  The snapshot keeps each mount's guest path, directory and read-only flag (`VsockSnapshot.Mounts`), its export name,
  message size and fids (each fid's path and type, how its file was opened, whether the guest removed its path, a
  directory listing being read) and its connection's ports and credit counters. A restore is given the directory for
  each guest path again (`RestoreMounts`, CLI `--mount`) and refuses without; before the kernel runs it takes the
  connection over (`VsockHost.Adopt`) and serves the session on it, its files opened again by path (a file gone, no
  longer a file, or unlinked by the guest while open answers ESTALE), and tells the kernel to keep exactly these
  sockets when kwvsock's restore notifier asks (`wasm_driver_vsock_keep`); it resets every other. A mount the guest
  unmounted by itself is left out. The guest's attribute cache (a second) runs on the restored clock, so a file the
  host changed meanwhile shows as it does without a snapshot: at the next open, or once its attributes are a second
  old.

Departures from upstream: guest programs, port forwards and the guest's TCP connections do not survive a restore.
Network frames, and without a mount vsock packets, queued for the guest do not make a snapshot fail as upstream's
do: the restored machine starts without them, which is a frame lost on the network and nothing on vsock, whose
other connections are reset. Upstream's detachable terminal sessions (`tty.ts`) and the devices
Nunkernel has no host side for (display, input, sound, camera, serial, USB, Bluetooth) are not there either.

Measured on the 4-core container that runs the tests (Release, the precompiled kernel): a snapshot of Alpine with
the network and vsock, 256 MiB, stores 26.6 MiB (209 MiB of free pages left out), parked and copied in 27 ms and
written in 25 ms; the base shell's 22.5 MiB, two CPUs' 34.9 MiB. `--restore` and an `--exec` that reads a file the
guest wrote before the snapshot take 0.73 s, a boot and the same `--exec` 1.6 s.

## .NET in the guest (M7)

The runtime tests of section 12 of the design document all pass. Nothing in the host had to change for them: the
guest's Linux and kwemu (upstream) run CoreCLR as they are, and the host's devices (9p for the programs, the NAT,
vsock for running them and for port forwarding) carry the rest.

The test programs are in `tests/guest` and the solution builds them self-contained for linux-arm64 into
`artifacts/guest` (`Nunkernel.GuestApp`, runtime checks; `Nunkernel.GuestWeb`, an ASP.NET Core app). They run on the
**Debian** distro image, which has what .NET needs (glibc, libstdc++, libgcc_s, OpenSSL); neither image has ICU, so the
programs use invariant globalization. Alpine's base image lacks libstdc++, which the .NET host and CoreCLR link:
linux-musl-arm64 builds run there after `apk add libstdc++` (as root, `--user root`), which the tests do not depend on.

| Test (section 12) | What runs | Result (precompiled kernel, guest JIT on) |
|---|---|---|
| C / BusyBox programs | the base shell, Alpine, Debian | since M4/M5 |
| Native AOT app | `Nunkernel.GuestApp` built with Native AOT (eng/build-guest-aot.sh), 7 MB | every check passes, all of them in about 1 s |
| CoreCLR Hello World | self-contained linux-arm64 app from the 9p mount | 2.2 s in the guest, 3.3 s from the host's command line |
| `Task`, `Thread`, GC, P/Invoke | threads, Monitor, thread-local storage, tasks, channels, collections, finalizers, the large object heap, libc calls with a managed callback, exceptions from faults (null dereference), Reflection.Emit and compiled expressions, Vector128 (AdvSIMD), OpenSSL, memory-mapped files, `Process.Start` | every check passes, all of them in about 9 s |
| `Socket` / async I/O | TCP and UDP over loopback (epoll); `HttpClient` to a server on the host through the NAT | passes |
| ASP.NET Core / Kestrel | a minimal API app; the host requests it through a forwarded port | listening 2.2 s after start, about 12 ms per request once warm; shuts down cleanly |
| .NET SDK | the linux-arm64 SDK from a 9p mount (eng/fetch-guest-sdk.sh): `dotnet new console`, `dotnet build`, `dotnet run` | `--info` 9 s, `new` with restore 1.5 min, `build` 4.5 min, `run` 34 s |

Notes:

- Native AOT needs a cross linker on the host: clang and lld with a sysroot of the target. eng/build-guest-aot.sh builds
  one from Debian's arm64 packages (glibc, libgcc and libcrypt only: .NET brings its own C++ support), resolving the
  current versions from the release's package index and checking each package's SHA-256.
- The SDK run (`dotnet build` compiles with Roslyn in several MSBuild processes) is the heaviest guest workload so far:
  the guest JIT compiled 6,824 modules and split 11,409 regions off huge functions, with no failures. The SDK test is
  explicit (`dotnet test -- --explicit on`) because it takes about seven minutes.
- The SDK test uses 2 GiB of guest memory; the other tests 1 GiB. Large virtual reservations (the GC reserves 256 GiB)
  fit in kwemu's 48-bit user address space.
- In this sandbox, HTTPS from the guest fails certificate checks (the sandbox's proxy re-signs connections); plain HTTP
  through the NAT works.

## Wayland desktop

Linux GUI apps of the guest show on the host as windows of their own, one host window per app window, as with WSLg.
The compositor (`Nunkernel.Wayland`) is platform-independent and has no UI: it hands the windows, their pixels and
their requests to the host's app, which shows them and feeds it input. `Nunkernel.Desktop.Windows` is that app for
Windows (WPF).

```text
guest:  foot, GTK apps ──Wayland──▶ wlandr (the relay)  ──vsock port 1023──▶  host: WaylandCompositor ──▶ host app's windows
                                       │ keeps the fds                              ▲ reads the pixels in place
                                       ├── shm buffers exported through kwshm ──────┤
                                       └── GL apps' buffers named by their ─────────┘ (read back from the host's GPU)
                                           virtio-gpu resource
```

**The guest side** is upstream's: with `kw.wayland=1` on the kernel command line, the guest's init starts wland's relay
(`wlandr --link vsock:2:1023 --buffers kwshm --link-on-demand --external-buffers`, with xwayland-satellite for X11 apps)
listening on `wayland-0`. The relay accepts the apps' connections, keeps their file descriptors and streams everything
else to the host: the Wayland wire messages as they are, the requests that carry a file descriptor with what the host
needs of it (the size of an shm pool, the token of a pipe), and for each surface commit the buffer's pixels. With
`--buffers kwshm` it exports each shm pool through kwshm and sends the export's id instead of the pixels. Where the
guest has a render node (`/dev/dri/renderD128`: the graphics card with 3D, see Devices), the init adds
`--dmabuf virtgpu:/dev/dri/renderD128 --no-fence-wait`: the relay then takes GL apps' dmabufs too, and a commit of one
names the virtio-gpu resource behind it. It does not wait for the buffer's fence before it sends the commit: an app
submits its rendering before it commits, and the kernel hands the host the commands before the commit's bytes.

**The link** (`Nunkernel.Wayland.Link`) is wland's STREAM framing v2: records of a u32 length and a message of
self-delimiting frames (WIRE, CONN_OPEN/CLOSE, FDMSG, HANDLE_OPEN/CLOSE, COMMIT, BUFFER, FEATURE, ...; LZ4 for the
compressed ones). `StreamLinkTransport` runs it over the vsock connection's stream. The relay connects on demand, when
the first app does.

**The compositor** (`WaylandCompositor`, no UI) is the Wayland server for those apps: objects and their ids per
connection, the registry and globals (wl_compositor 6, wl_subcompositor, wl_shm 2, wl_output 4, wl_seat 9,
wl_data_device_manager 3, xdg_wm_base 6, zxdg_decoration_manager_v1, wp_viewporter, wp_fractional_scale_v1,
wp_cursor_shape_v1, and zwp_linux_dmabuf_v1 4 on a link whose GL buffers it can show), surfaces with double-buffered state (buffers, damage, input regions, buffer scale and transform,
viewports, sub-surfaces with their synchronized commits), xdg-shell toplevels and popups (configure sequences,
positioners with flip, slide and resize, popup grabs), the seat (pointer, keyboard with an xkb keymap it generates for
the layout the host's app names, us or jp, cursor images and shapes) and the clipboard between apps (data offers,
transfers through the relay's pipes). A protocol error ends the app's connection after wl_display.error, as on Linux.

- *Single-threaded.* The host's app calls it on one thread (its UI thread); the link's reader only queues messages.
- *One link message per entry point.* Each call (a message from the relay, an input event, a host request) runs in a
  batch: the host answers the apps' requests (maximize, fullscreen, ...) first, then the configures queued meanwhile
  go out, then the events, all in one message; only then does the host hear of changes (window mapped, updated, title
  changed). So the configure that answers a request carries the host's answer, and the host sees a window once all of
  the message that drew it has been handled.
- *Buffers.* A COMMIT names the buffer's kwshm export (bound when the relay opened it as a handle), its offset, stride,
  format and size, and the damaged rectangles. The compositor copies the damage (all of it on a new size) into the
  surface's content (BGRA, kept per surface), then acknowledges the commit (ACK), and the relay releases the buffer to
  the app. Without kwshm the relay sends the pixels (BUFFER, RGBA). `IBufferSource` abstracts where the pixels come
  from; the Windows app's reads `ShmDevice` exports.
- *GL apps' buffers* (linux-dmabuf). The relay says first what it takes (FEATURE frames: how its dmabuf commits
  travel, then the DRM device and the table of formats and modifiers). The compositor offers zwp_linux_dmabuf_v1
  only when it can show such commits: for the virtgpu kind, when the host's app gave it an `IGpuSource`; otherwise
  the global is left out and GL apps fall back to software rendering into shm buffers. Version 4's feedback is the
  relay's table (shipped as a memfd the relay makes) and one tranche on its device; older versions get the formats
  as events. zwp_linux_buffer_params_v1 is checked as the protocol demands (planes, formats, sizes), while the
  planes' fds stay with the relay; for `create`, the compositor names the new wl_buffer itself and tells the relay
  the name (DMABUF_CREATED) before the app's `created` event. A COMMIT of the virtgpu kind names the resource, the
  buffer's size, fourcc, flags and modifier, and the damage: the compositor has the `IGpuSource` read the whole
  picture into the surface's content (top row first whatever `y_invert` says, BGRA premultiplied, opaque for a format
  without alpha) and then goes on as for shm, so only the damage reaches the window. A picture that cannot be read
  shows nothing, is logged once per link, and makes the surface's next commit a whole one.
- *Frames.* Frame callbacks fire when the host's app ticks the compositor (the Windows app ticks with WPF's rendering,
  once per frame while an app waits for one).

**The Windows desktop app** (`Nunkernel.Desktop.Windows`, WPF) boots Debian with the relay, kwshm and the network
(`--cpus N` on the SMP kernel: see Several CPUs; `--cpu-native` for the guest CPU engine in place of kwemu's JIT:
guest-cpu-engine.md) and, where the host can and `--no-gl` does not say otherwise, the
graphics card with 3D (`VirglMode.Required`: without 3D the guest gets no card, and its init starts the relay
without dmabufs, as before). It listens on vsock port 1023 and shows what the compositor maps:

- A toplevel gets a window. An app that lets the host decorate it (xdg-decoration server side: foot, weston's clients)
  gets a normal Windows frame; the others (GTK) draw their own and get a borderless window (WindowChrome) showing their
  window geometry, which they move and resize through requests that start Windows' own move and size loops. Until the
  user resizes or maximizes it, a window takes the size the app draws at; then the app gets the window's size in its
  configures. Maximized, fullscreen, activated and resizing states follow the window's. Two WPF details: a window that
  sizes to its content stays that size when maximized, so maximizing turns that off first; and a borderless window is
  maximized to the work area (WM_GETMINMAXINFO) instead of overhanging the monitor by the frame it does not have.
- A popup (menus, combo boxes, tooltips) gets a borderless window that never takes the focus, placed over its parent
  in device pixels. Positioners are constrained to the monitor's work area; a click outside the grabbing app's windows
  dismisses its popups.
- Input: Windows' keyboard messages become evdev codes (from the scan codes) for the generated keymap; the mouse over a
  window goes to the surface under it, with an implicit grab while a button is down; the wheel gives axis events in
  120ths of a notch. Input methods are off for now.
- Scale: each window tells its surfaces its monitor's DPI scale (per-monitor DPI v2): the fractional scale for apps
  that use it (foot draws at 1.5 for 150%), the preferred buffer scale rounded up for the others, and wl_output's scale,
  rounded up, for GTK 3, which only knows that one: GTK 3 draws at 2 for 150% and the window scales that down, sharper
  than drawing at 1 and scaling up. Logical pixels are WPF's device-independent pixels.
- The pixels go into a `WriteableBitmap` per surface (only the damage is written), shown with an image brush.
- A GL app's picture comes from the graphics card (`VirtioGpuSource`, the app's `IGpuSource`): at each commit the UI
  thread has `VirtioGpu.ReadResource` read the buffer's texture back from the host's GPU, which waits for the
  renderer's thread to have run the commands the app submitted, and then the pixels go the same way as an shm
  buffer's. Simple, and in order with everything else of the commit; the price is a copy of the whole picture from
  the GPU into memory per commit, whatever its damage, and that one app's slow frame holds the UI thread, so every
  window, for as long as the renderer takes.

Verified on Windows 11 at 150% with the Debian image: weston-simple-shm (frame callbacks, shm buffers through kwshm),
foot (server-side frame, typing through the generated keymap, the close button asking the app), gtk3-demo (its own
header bar, the window geometry, menus and nested popups of combo boxes, picking an item, dismissing popups by
clicking elsewhere, maximize and restore, the close button). With the graphics card's 3D: weston-simple-egl (ARGB8888
dmabufs, some 290 frames a second at 375 × 375, half a millisecond of readback each) and Debian's Chromium 156 on
Wayland (ABGR8888 dmabufs with the linear modifier; `chrome://gpu` reports canvas, compositing, rasterization, video
decode, WebGL and WebGPU as hardware accelerated, on `ANGLE (Mesa, virgl (AMD Radeon 780M Graphics), OpenGL ES 3.2)`).
`--control` lets scripts drive the app for such checks (type, click, the wheel, screenshots of each window, the
compositor's and the machine's counters). Not done yet: the Windows clipboard (only between the guest's apps), input
methods (text-input), primary selection, xdg-activation, drag and drop, touch; and the copy of each commit's damage
into the window's bitmap, and before it a GL app's whole picture out of the GPU, which presenting a texture could
avoid.

**Chromium's scrolling, measured.** Chromium 156 scrolling a long page by the wheel, thirty notches a second for ten
seconds (`--control`: `wheel 500 300 120 300 33`, then `-120`), its buffer 1575 × 869 pixels (5.5 MB a commit). A
Windows 11 x64 host with a Radeon 780M, reached over Remote Desktop, the kernel precompiled, two runs each on one day:

| | Commits a second | What limits it |
|---|---|---|
| Software (`--no-gl`), 4 CPUs | 5.7, 5.8 | The guest: Chromium's compositor thread (`VizCompositorThread`) composites on the emulated CPU, busy 9.3 s of the 10 |
| GPU, 4 CPUs | 29.8, 30.4 | The display: per commit the UI thread reads the picture back in 5 ms and then spends 20 ms in `WritePixels`, waiting for WPF's render thread, which draws in software in a Remote Desktop session (render tier 0). The guest's CPUs are two thirds idle; the renderer's thread uses 3% of a core |
| GPU, 1 CPU | 10.9, 12.6 | The guest: its one CPU is busy throughout, shared by the browser's main thread, the compositor thread, the GPU process's main thread and the renderer's compositor |

So on several CPUs Chromium scrolls five times as fast as it did, and what holds it at thirty is no longer the guest
but this session's display path (at 11 commits a second the same `WritePixels` takes 0.4 ms: it is the wait for the
render thread, not the copy). On a console session, where WPF renders on the GPU, the ceiling should be higher; that
was not measured. On one CPU the GPU gains nothing (software rendering was at about 13 commits a second there on
another day): the emulated CPU is what all of Chromium's threads wait for.

## Public API

`LinuxMachine` follows the lifecycle of section 9.1 of the design document (`Created → Starting → Running → Stopping → Stopped`, `Faulted` on failure).

- `LinuxMachine.Create(options)` → `StartAsync()` (compiles the kernel, or loads the precompiled kernel, building it first when it is
  not cached; completes once the kernel runs) → `Completion` (the exit result).
- `Precompile` (default false) and `PrecompilerOptions`; `KernelPrecompiler` for building images ahead (`PrecompileAsync`, `FindCached`).
- `GuardedMemory` (default true; the `GuardedMemory` property tells what the started machine got): see Guarded memory.
- `EnableJit`, `EnableJitChaining` and `EnableJitRegisterHomes` (all default true), `JitCompilerThreads`; `JitStatistics`.
- `PlaceTasks` (default true): see Task switching. `Statistics`: task switches, tasks started and the threads they ran on, idles.
- Console: `SendConsoleInput`, `ConsoleText`, `WaitForConsoleOutputAsync(text, timeout)`, `SkipConsoleOutput`, `ResizeConsole`.
- Devices: `DistroImage`, `Disks`, `DataDiskPath`, `EnableVsock`, `Network` options; `EnableShm` and `Shm` (kwshm);
  `Gpu` (`VirtioGpuOptions`: the display, `Virgl` for 3D) and the `Gpu` property (`VirtioGpu`: `Is3D` and `Renderer`,
  `ScanoutChanged`, `Flushed` and `CopyScanout` for the display's picture, `ReadResource` for a 3D resource's,
  `SetDisplaySize`, `Statistics`; `VirtioGpu.FindRenderer` for the native library).
- `ExtraCommandLine`: parameters appended to the kernel command line (`kw.wayland=1` starts the guest's Wayland relay).
- Guest programs: `SpawnAsync`, `ExecuteAsync` (the design document's `ExecuteAsync`), `ConnectGuestAsync`, `ForwardPort`.
- Host directories: `MountAsync` (a `GuestMount` to unmount).
- Snapshots: `SnapshotAsync(SnapshotOptions)`, `LinuxMachineOptions.Restore` (`KernelSnapshot`: `SaveAsync`,
  `LoadAsync`, `WriteTo`, `ReadFrom`) and `RestoreMounts` (the restored mounts are in `Mounts`); see Snapshots.
- `GuestProcessOptions.User` runs a guest program as another user (CLI `--user`); `GuestProcessOptions.Terminal` on
  a pseudo-terminal (`GuestProcess.IsTerminal`, `ResizeAsync`).
- A stopped machine cannot be restarted; create a new instance. `DisposeAsync` takes the machine apart (see Exit,
  Tear-down; `IsTornDown`), and `LinuxMachine.KernelReuse` counts the compiled kernels loaded, taken again and kept.
  Machines of one kernel file share its parse (once per process and file version).

Departure from the plan: `StartAsync` completes when the kernel starts, not when the guest is ready. The guest programs
API waits for the guest's kwtty server instead, which is up once the guest has booted.

## Verification

- `tests/Nunkernel.Runtime.Test` builds Wasm modules in C# (`WasmModuleBuilder`) and checks integer and float semantics and traps, branches that drop extra operands,
  `br_table`, block parameters, unreachable code, memory bounds checks, bulk memory, data segments, `call_indirect` type checks, imports, globals,
  the start function and instance isolation. The function table: its layout at a fixed address across collections, replacing an
  entry point, and indirect calls (and tail calls) with an index outside the table, into an empty table, to an empty entry and to a
  function of another type, from the module and from a module linked to it. State machines (a loop over a `br_table`): constant and computed transitions against a
  model, a constant outside the table, code at the loop's head that every pass must run, and that the IL has no branch back to the
  table from a constant transition. Compact IL: integer compares fused with `if` and `br_if` in every branch position and shifts
  by constants, against the plain forms. Functions of the shape and size of kwemu's largest regions (`KwemuLikeModule`): the planner's
  estimate against the measured IL, splitting at the limits and compiling again when the estimate was too low; locals declared at first
  use and addresses relative to a parameter (in stores with any straight-line value, in regions, above 2 GiB, not for a parameter
  that is assigned). Registers in the register file: functions compiled with their registers in locals and in
  memory compute the same, results and memory (hand-written ones, and random regions with kwemu's prologue, exit and
  helper calls); a register keeps its local when a member uses it often, when it is not written back before a call
  or on some way out, when it is used after a call without being loaded again or read before it is loaded, when its
  memory is accessed otherwise or is another local's too, and near the JIT's limits; a register read after it was
  written costs one instruction, and is loaded again after an `if`, an `else`, a block that a branch leaves, a loop's
  start and a call; and the planner's estimate changes by exactly what the change emits and leaves out. Tail calls: five million in a row in constant stack space (direct, indirect, between linked
  modules through the host's table, and in a function that is split), the table's type check, operands left below the arguments. Guarded memories: the reservation's layout (from `/proc/self/maps` on Linux), accesses up to the
  last byte and above 2 GiB, saved and linked modules, and split regions; `NUNKERNEL_TEST_GUARDED=1` runs the whole suite on code compiled
  without bounds checks (and `NUNKERNEL_TEST_SPLIT=1` or `seq` with every function split).
- `tests/Nunkernel.Runtime.Native.Test` compiles every module with the native compiler and with the CIL backend,
  installs both in turn in the same table slot of a kernel-like host (a guarded memory, helpers in the table that
  read and write the register file) and enters them through the table: results, memory and traps must agree.
  Random regions shaped like kwemu's (with every optimization and with none; their computed accesses to the
  register file break the promise register homes rest on, so homes are off in both backends there), chains between
  native modules and from native code into CIL code, helper calls around which the registers are written back and
  loaded again, traps in helpers and indirect calls to empty entries and past the table, every integer operation
  (registers, immediates, constants first, masked to 32 bits), comparisons as values, branches and selects, memory
  accesses of every size, f32 and f64 arithmetic, comparisons and conversions (NaNs compared as NaNs), the SIMD
  instructions kwemu emits at unaligned addresses, and the modules the native compiler leaves to the CIL backend.
  `NUNKERNEL_JIT_CORPUS` compiles a directory of modules recorded with `NUNKERNEL_JIT_DUMP`.
- `tests/Nunkernel.Host.Test` checks that a round robin of tasks never runs two tasks at once, that stopped and re-forked tasks unwind their
  stacks, and fatal errors; that the thread of a dead task or of a dropped stack (a re-forked task's, or one the kernel moved to another CPU) runs the next new task, that only so many idle threads
  are kept and that they end when the kernel stops (with the futex and with the semaphore); on Linux, that a resumed task starts on the
  processor of the task that woke it and may use all its processors afterwards; the block devices and kwsparse images; the 9p host directory backend (including that symlinks are never followed); the kwblk request protocol (synchronous and asynchronous completion,
  errors); the vsock host against a scripted guest (credit, shutdown, reset, listeners); and the network stack fed with hand-built frames
  (ARP, DHCP, ICMP, DNS, TCP, UDP); and kernel patches made by hand in upstream's format (differences, copies, seeks, runs across
  controls, renumbered indices and addresses, a bundle's SMP kernel, and damaged or foreign patches refused). The virtio
  transport against a driver written for the tests (`VirtioDriver`: rings in a linear memory): devices by number, the
  config space, queues that need rings inside the memory, an answer during the notification and one from another
  thread at the interrupt, a driver that wants no interrupt, a config change, a reset, and malformed chains. The
  graphics card through that driver: the display info and an EDID that agree, a scanned-out resource showing what was
  transferred (also in other channel orders), errors for what the device does not know, fences, a new display size,
  a reset. And its 3D on this machine's OpenGL, skipped where virglrenderer was not fetched or there is no OpenGL:
  the capsets, a texture's pixels to the GPU and back, another channel order, a context's commands that clear a
  render target with the fenced command answered when the GPU is done, that picture on the scanout read back at a
  flush, a reset, and that one device of a process has the renderer at a time. Snapshots without a kernel: the
  memory copy (free pages and zero chunks left out, a restore clearing what instantiation wrote), the file format
  through a round trip and damaged files refused, a writable image's generations in its sidecar (one per seal,
  stored before the data, another process seeing them), a read-only image known by its content and stamp, an
  in-memory overlay only until written, and the checks of disks and devices against a snapshot; a vsock connection
  kept by a snapshot only while quiet and taken over by another host with its counters, and the connections a
  restored kernel keeps.
- `tests/Nunkernel.Wayland.Test` runs the compositor against a scripted relay (`FakeRelay`: link frames in, the
  events and frames that come back), without a guest: the wire and the link's frames, surfaces, xdg-shell and
  positioners, and for linux-dmabuf that the global is offered only where its buffers can be shown, the feedback
  (the relay's table on its device) and the events of older versions, the protocol errors of
  zwp_linux_buffer_params_v1, a buffer made by `create` named to the relay before its `created` event, and a GPU
  commit showing the picture read from a GPU source.
- `tests/Nunkernel.Runtime.Test` also compiles modules linked to a host module: shared memory and table, `call_indirect`
  in both directions, separate globals, that a released module is unloaded, that the entry point of a prepared module is
  the one the runtime gives for compiled code, and that regions are compiled before the function that calls them. Every module the tests compile is also
  saved as an assembly, loaded and JIT-compiled method by method; some run from the saved assembly, and `Load` must
  refuse assemblies of other modules. The atomic instructions are checked at every width against plain accesses
  (what a read-modify-write returns and leaves, compare-exchanges that store and that do not, unaligned and
  out-of-bounds accesses, waits that find another value, time out, or are woken by a notify of as many as asked,
  a store before a notify that no waiter misses, threads adding to one counter). Splitting is checked by compiling modules whole and split and comparing results
  and traps (branches out of regions with values, `br_table` and `return` from inside, values below a region, float
  values, sequences, both arms of an `if`, calls, a function past the limits split by default), by the parameters
  of the region methods (a value for what is live at the start, a reference for what is assigned and read
  afterwards, also where only a branch out of the region leads to the read, nothing for the rest), and with random
  functions of nested blocks, loops and ifs with branches to the labels around them, in both orders and cut into
  sequences (each rule of the liveness pass left out fails one of these); the whole suite also
  passes with every block and loop, or every few instructions, split off (`NUNKERNEL_TEST_SPLIT=1` or `seq`).
- `tests/Nunkernel.Test` snapshots a booted machine and resumes it: a file in `/tmp`, a background job, the memory
  size and the console's shell there after a stop and a restore through the file format, with the monotonic clock
  going on from the snapshot; a machine that runs on after one and its snapshot resumed next to it; a commit that
  stops the machine, and a failed and a timed-out one that leave it running; the data disk restored twice while
  unwritten and then refused (written since, missing, a copy); another kernel build or other devices refused; two
  CPUs busy at the snapshot resumed on two; and a mount with a file the console's shell holds open and works in,
  restored on its directory (and refused without it, read-only, or with one more), the file reading on, requests both
  ways, another mount next to it, the restored one unmounted, and one the guest unmounted itself left out.
- `tests/Nunkernel.Test` boots the kernel and runs `uname -a`, `cat /proc/meminfo`, `echo`, a pipe into awk, Ctrl-C (`$?` = 130) and `poweroff`
  on the console; runs guest programs (output, exit codes, stdin, signals, timeouts, streaming, guest ports); mounts host directories
  read-write and read-only; keeps a file on the data disk
  across boots; reaches a host server through the NAT; boots Alpine from its distro image; checks that a workload
  computes the same with and without the guest JIT (with modules split), with the kernel precompiled and compiled
  at start-up, and with the kernel's huge functions split and whole; that every method of the split kernel is within
  the JIT's limits; that the saved assembly is split, and the precompiled image whole even when it is given a split
  one; that the SMP kernel's saved assembly boots two CPUs without compiling, and that it is not the UP kernel's
  nor the UP kernel's its (the kernel is compiled then); that the precompiled image calls none of the helpers marked for inlining (read from the image's import cells);
  that the guest JIT computes the same with bounds checks (`GuardedMemory` off), without chaining and with the registers in locals;
  that the bundle's patch gives the SMP kernel (its hash is the patch's), which boots on two CPUs, with and without
  the guest JIT, where several programs at once compute what one computes and both CPUs run them; and that an unusable
  precompiled image, or one for a guarded memory on a checked one, falls back to compiling. A guest that is offered a
  graphics card finds it with the stock driver (`card0`, `renderD128`, the connector's mode from the host's EDID), on
  one CPU and on two, and one that is offered none has no virtio device at all. On Debian it runs the guest .NET programs:
  the CoreCLR runtime checks (with an HTTP request to the host), the Native AOT build when eng/build-guest-aot.sh has
  made it, Kestrel serving the host through a forwarded port, a KMS client (a dumb buffer on the card's connector,
  whose picture and flushed rectangle the host reads), and (explicit) the SDK creating, building and running an
  app. Guest OpenGL has no test that boots a guest (the image has no Mesa until it is installed on a data disk): the
  guest program's `gl` check and the apps above were run by hand.
  It is skipped when the kernel (`kernel/unkernel.wasm`) is missing (the Alpine test also when the image cannot be downloaded).

## Performance

Indicative numbers on a 4-core Linux x64 container, .NET 11 runtime, Release build.

| | Nunkernel `--precompile` | Nunkernel | Upstream (Node.js 24) |
|---|---|---|---|
| Preparing the kernel | 40 ms to load the image (11 s to build it, once) | about 2 s to compile it to CIL | — |
| Kernel start to `/init` (kernel time) | about 0.22 s | about 0.65–0.8 s | about 0.05 s |
| CLI: `--exec 'uname -r'` on Alpine, process start to exit | about 1.2 s | about 5.5 s | — |

Downloading 8 MB from the host through the NAT (`wget` in the guest) takes about 0.9 s (kernel compiled at start-up).

Guest SIMD (Alpine with the `openssl`, `xz` and `zstd` packages; `openssl speed -seconds 10 -bytes 16384 -evp ...`,
warm-up included; one run each; default is the repository's saved kernel assembly JIT-compiled, upstream the npm
package's CLI on Node.js 24.23):

| Workload | `--precompile` | default | default `--no-jit-simd` (3 s) | Upstream | `--precompile` / upstream |
|---|---|---|---|---|---|
| AES-128-GCM | 112 MB/s | 88 MB/s | 1.9 MB/s | 128 MB/s | 0.88 |
| AES-128-CBC (encryption) | 178 MB/s | 170 MB/s | 2.8 MB/s | 170 MB/s | 1.05 |
| SHA-1 | 305 MB/s | 146 MB/s | 2.7 MB/s | 328 MB/s | 0.93 |
| SHA-256 | 182 MB/s | 98 MB/s | 2.6 MB/s | 200 MB/s | 0.91 |
| SHA-512 | 193 MB/s | 157 MB/s | 0.85 MB/s | 317 MB/s | 0.61 |
| ChaCha20 | 403 MB/s | 185 MB/s | 0.99 MB/s | 360 MB/s | 1.12 |
| `zstd -19` of 2.6 MB of text | 8.8 s | 10.4 s | 14.0 s | 9.8 s | 0.90 of the time |
| `xz` of 1.3 MB of text | 4.5 s | 5.4 s | 6.4 s | 5.4 s | 0.82 of the time |
| `md5sum` of 32 MiB (no SIMD) | 0.14 s | 0.17 s | 0.22 s | 0.20 s | |

With the SIMD instructions as helper calls, and the operator APIs as calls (see Generated code), GCM ran at 13 MB/s
and SHA-256 at 12 (3 s runs). What separates the default from `--precompile` in this table is the kernel: its
interpreter, decoder and instruction loop were functions that the JIT compiled with MinOpts (see Huge functions), and
guest code returns to them between compiled blocks and for what kwemu leaves to the interpreter (a quarter of the
samples of SHA-256). With those functions split, as they are by default now, most of it is gone (a later session,
3 s runs, two rounds of the three kernels in turns): ChaCha20 runs at 270 MB/s against the precompiled kernel's 341,
SHA-1 at 214 against 251, SHA-512 at 206 against 222, SHA-256 at 123 against 128, GCM at 85 against 89 and CBC at
151 against 149, where the kernel with whole functions ran them at 131, 107, 131, 73, 59 and 140 MB/s. SHA-512, the one clearly behind upstream with `--precompile`, spends its time in the compiled
module itself (lane-by-lane translations of the SHA-512 instructions in a method of more locals than the JIT tracks;
`DOTNET_JitMaxLocalsToTrack=4000` gains another 4%).

The base shell's workloads of the table below, nine rounds of both in turns (ratio of the times within a round,
median, measured with the SIMD helpers): awk 0.78 of the time (a third of its modules use SIMD), the shell loop
1.04, sort 0.99, md5sum 0.89 and gzip 1.03, the last four within the runs' spread (±16%).

Guest workloads in the base shell (seconds of guest time, `time` in the guest; the three columns with the guest JIT
are medians of four runs taken in turns, Nunkernel's two without it of three; Upstream `--no-jit` is from an earlier
session, medians of three runs or one run; this container's timings vary by ±10% from run to run and drift by as
much within minutes, and between sessions). The default is the kernel that the JIT compiles, its huge functions
split; whole, it took 1.29, 4.8, 2.2, 0.21 and 1.6 s with the guest JIT in the same rounds, and 4.2, 34.9, 11.8,
1.93 and 3.4 s without:

| Workload | `--precompile --no-jit` | `--precompile` | `--no-jit` | default | Upstream `--no-jit` | Upstream |
|---|---|---|---|---|---|---|
| A 20,000-iteration shell loop (`while [ $i -lt 20000 ]; do i=$((i+1)); done`) | 2.7 | 0.93 | 2.7 | 1.10 | 2.9 | 1.25 |
| `seq 1 300000 \| awk '{s+=$1} END {print s}'` | 16.0 | 4.1 | 17.0 | 4.3 | 16.2 | 5.1 |
| `seq 1 100000 \| sort -r \| tail -1` | 5.0 | 1.6 | 5.7 | 1.8 | 5.7 | 2.1 |
| md5sum of 32 MB | 0.94 | 0.16 | 0.97 | 0.17 | 1.14 | 0.23 |
| gzip of 1.3 MB of text | 1.5 | 0.70 | 1.7 | 1.02 | 1.8 | 1.04 |

Guest code with the guest JIT runs faster than upstream's. With the kernel precompiled, the shell loop takes 0.72
of upstream's time, awk 0.80, sort 0.76, md5sum 0.70 and gzip 0.68 (0.77 ± 0.01 together, by the ratios within each
round); by default 0.84, 0.85, 0.85, 0.76 and 0.99 (0.86 ± 0.01 together), where it took 1.03 ± 0.02 with the
kernel's huge functions whole. These short runs include the warm-up, which is
longer here (see compile latency below); with three times as much work each, the shell loop takes 2.5 s against
upstream's 3.3, awk 14.4 against 16.1, sort 6.3 against 7.5 and gzip 2.1 against 3.2 (with the kernel precompiled;
medians of five runs taken in turns in an earlier session, before the last of the changes below). kwemu's
interpreter runs within 6%
of its speed on V8. Before the changes described above the guest JIT's runs took 2.6, 13.1, 4.1, 0.25 and 1.8 s, two
to nearly three times upstream's:

- Guarded memory: 1.3–1.7 times as fast with the guest JIT, 10–30% interpreted. A bounds check cost far more than
  its compare (reloads of static fields, IL size, two basic blocks each).
- Chaining: another 10–20%. An entry into compiled code runs 17 guest instructions on average in the shell loop, and
  two thirds of the entries run a single block, so the way from one module to the next matters as much as the code.
- Smaller IL, so that the big modules are compiled whole: another 15–25% (sort gained nothing). The modules past the
  JIT's limits were the hot ones, and a region method costs its copies of locals at every entry.
- Entering a module at its code instead of through the runtime's stub for the method: the shell loop 20%, awk 15%,
  sort 7%. Sampled in the shell loop, the stubs' jumps had 1.9% of the time and the first instruction of the
  modules, where a processor waits when it has mispredicted the jump to it, 9.0%; afterwards 0.1% and 1.3%.
- Direct branches between the members of a region instead of the dispatch table: the shell loop 14%.
- Task switches that wake the next task's thread on the same processor, without spinning, and threads that are
  reused (see Task switching): awk 11%, sort 6%, gzip 5% (each is a pipeline, whose processes take turns), and
  half the time of a loop of `fork` and `exec`.
- The function table as one array of entries behind an address instead of two arrays (entry points, type IDs): a
  chained exit's lookup went from twelve instructions with six loads (two array references, two lengths, the type,
  the entry point) to eight with three, and from 1.25 to 1.0 ns in a benchmark of nothing but chained exits. In the
  workloads it is worth about 2%, less than the runs vary: four of them with three times the work took 28.5 s
  together before and 27.9 s after (medians of five interleaved runs).
- The guest's registers in kwemu's register file instead of in locals (see Guest JIT): gzip 20% less time, sort
  9–14%, awk 8–13%, the shell loop up to 5%. The six workloads of the table took 8.9 ± 1.4% less together (the old
  code, the new and upstream in turns, eight rounds), those with three times the work 11.5 ± 3.1%. md5sum, whose
  working registers keep their locals, runs as before once it is warm (1.03 ± 0.06 of the time); its 0.2 s in the
  table, most of them warm-up, went from 0.17 to 0.19.
- Reading a register that the same stretch of code has just written from the temporary the store took it from
  instead of from the register file: about 3% (four comparisons of six or eight rounds gave 5.8 ± 1.9%,
  2.5 ± 2.5%, and twice nothing within ± 3–6%), with the shell loop and sort ahead. In the profile below, taken
  before it, such reads were 1.6–2.8% of the time in the modules.
- The kernel's huge functions split where the JIT compiles the kernel, which is the default (see Huge functions;
  the precompiled kernel keeps them whole): half the time interpreted (0.51 ± 0.01 for the table's workloads), and
  with the guest JIT 0.83 ± 0.02 for the table's short runs and 0.72 ± 0.01 with four repeats of each, within 3% of
  the precompiled kernel there (1.027 of its time).

The first of these gains were measured with runs in a fixed order (the old code, then the new, several times). A
later session showed that the place of a run in such a round can be worth several percent either way on this
machine, more than some of the differences: the large ones stand (profiles and counts show them too), the ones of a
few percent are less certain than they read. Since then two builds are compared in rounds whose order rotates, by
the ratio within each round.

Where the time goes was measured by stopping the kernel's thread with ptrace every 0.7 ms and attributing its
instruction pointer to the JIT's listings (`DOTNET_JitDisasm` with code bytes, the perf map for the addresses). The
runtime's own sampling profiler stops a thread at its next safepoint, which in this code is the kernel's clock
function, wherever the time went.

What remains, as far as it is understood:

- Compile latency. kwemu grows a region one member at a time and compiles it again each time (upstream's host
  compiles a module in under a millisecond, synchronously); here each compile takes 10–60 ms in the background, and
  the region runs interpreted meanwhile. It costs less than it looks: with a single compiler thread instead of three
  (`JitCompilerThreads`, CLI `--jit-threads`) the benchmark's workloads take 7% longer together, and with two the
  same as with three, so the compilers keep up. A loop of `fork` and `exec` shows the latency most: 1,500 processes
  take 1.2–1.5 s in its first rounds with the guest JIT and 0.8–0.9 s without it, where upstream's JIT makes the
  loop faster (0.75 s against 0.9–1.0 s). The old code cannot bridge the gap: kwemu frees the slot
  first, and a member's place in the new region's dispatch table need not be its place in the old one.

  Of a compile, the JIT takes 85–90% and the rest is emitting the IL. The emitter's share was halved (a tree of the
  function's blocks was built for every function though only the largest are ever split; every declared local became
  an IL local though a function uses a third of them), which together with 8% fewer IL instructions (the address
  bases) makes compiles 11% shorter in place and 20% in a benchmark of three threads compiling kwemu's modules. The
  JIT's time is its own: sampled, it goes to register allocation (16%), building SSA (15%, most of it adding phi
  arguments, which is quadratic in a block's predecessors, and kwemu's single exit has 150 to 270 of them), value
  numbering and assertion propagation (8% each), redundant branches (6%), and thirty smaller phases. Compiling without
  optimization would take a third of the time and give code slower than kwemu's interpreter. The registers in the
  register file leave a compile as long as it was: the methods have a third fewer locals and 3% more IL, the JIT
  takes 2–4% less, and the emitter's two passes that choose and check the registers add 15–25% to its own time.
- The code of the modules themselves: 92% of awk's time on the processor in the steady state, 98% of the shell
  loop's, 97% of sort's and 78% of a loop of gzip runs (the rest is the kernel's own code: kwemu's helpers for
  exclusive loads, block validation and the instructions it does not translate, and system calls). Sampled by
  instruction, with the registers in the register file and, in the same session, in locals (in parentheses where
  that differs by more than a point):

  | Share of the time in the modules | awk | Shell loop | gzip | sort |
  |---|---|---|---|---|
  | Loads from and stores to the frame | 16% (26%) | 11% (24%) | 8% (25%) | 7% (32%) |
  | Loads from and stores to the register file | 13% (6%) | 14% (5%) | 11% (12%) | 19% (3%) |
  | Arithmetic, logic and `lea` | 20% | 23% (20%) | 20% (15%) | 21% (17%) |
  | Compares, `setcc`, `cmov` and conditional branches | 15% | 16% | 17% (13%) | 14% (12%) |
  | Zero and sign extensions between registers (`i32.wrap_i64` mostly) | 11% | 11% | 14% (10%) | 13% (11%) |
  | Guest memory and kwemu's state | 6% | 6% | 6% | 8% |
  | The soft TLB's entries (a `cmp` with one, an `add` from one) | 6% | 6% | 4% | 6% |
  | Constants | 6% | 5% | 5% | 5% |
  | Copies between registers | 5% | 5% | 7% | 4% |
  | Pushes, pops and the stack pointer at the entry and the exits | 2% | 3% | 5% (3%) | 1% |

  The frame and the register file together went from 29–36% to 19–29%. With the registers in locals the frame was
  where most of them lived (more than half of them were stored there as soon as the prologue had loaded them, 14 of
  23 in awk's hottest module), and the prologue's loads and the exit's stores came on top, 8–9% of the time. What the
  frame holds now are kwemu's temporaries, the Wasm locals in which it computes addresses, TLB entries and flags.
  Each is one local of the method, assigned in hundreds of places and alive in none for long, and the JIT gives such
  a local a slot in the frame instead of a register: 72–94% of the loads from the frame read a slot that the code
  stored within the sixty instructions before, and a method's frame is still 300–900 bytes. Of the loads from the
  register file, a fifth to a half read a register that the code has read or written within sixty instructions. A
  method pushes six registers at its entry as before: it still uses all there are. The soft TLB's compares (a `cmp`
  with memory and a `setcc` each, combined without short-circuit as in the Wasm), the extensions and the constants
  are in kwemu's code as upstream's engine compiles it too. (The profile is from before a register that was just
  written was read from its store's temporary.)

  Why the temporaries are in the frame: few of the fourteen registers do the work. In awk's hottest module (6,500
  instructions) four registers take 4,000 of the 4,600 writes to registers; the others hold, for the whole method,
  the memory's base, the four parameters (`x` and `irqp` are named nine and seven times, at the entry and the
  exits), the parameters' address bases and the guest registers that keep their locals. The JIT weighs a value by
  where it is used, and what is used at a method's entry and exits outweighs what one member of sixteen computes
  and uses three instructions later; a higher limit on the locals it tracks changes nothing. What was tried against
  that is below.

The runtime's stubs on the kernel's side. Where the kernel's own code runs (the interpreter; system calls, `fork`
and `exec` with the guest JIT), samples in the runtime's stubs were 1.6–2.7% of the time, of three kinds:

- Calls of `WasmOps` helpers from the precompiled image, up to 1.5% (one `select` in the interpreter's loop had
  1.4%): gone, the helpers are inlined now (see the precompiled kernel above).
- The stub that every method eligible for tiered compilation is called through (a jump through a pointer, so that
  the runtime can replace the code): 0.9–1.8% in the kernel's functions, in direct calls and in the table's entry
  points alike. Only turning tiered compilation off for the process removes it, and then nothing is recompiled:
  measured (`DOTNET_TieredCompilation=0`), a loop of `fork` and `exec` and small reads and writes ran 6–11% faster,
  directory listings and pipes 7% slower, the interpreter the same. It stays on.
- The helper that returns the address of a class's static fields, which precompiled code calls once per method
  that uses a static field (a global, the memory's base): up to 0.8%. Fields of another assembly are no way around
  it (precompiled code calls a helper per field for those); passing the instance's base to every function would
  be.

Things that were tried and made no difference: a higher limit on the locals the JIT tracks for the guest JIT's
modules, compiling the newest request first instead of the oldest, telling kwemu that compiles are costly (its
compile threshold doubles), and a cheaper clock read (the sampling profiler attributes 5% to the kernel's clock
function, but that is where a kernel thread is first stopped after a slice of guest code, not where it spends time).
For the precompiled kernel: compiling it for the x86-64-v3 instruction set (crossgen2's `--instruction-set`). The
process without dynamic PGO (`DOTNET_TieredPGO=0`, which changes the code of the guest JIT's modules too, though
they are never instrumented) was on this list while the interpreter ran from the image's code: some runs were up to
25% faster, but not when repeated in another order, and gzip was 10% slower. With the loop in tier-1 code it is a
gain, and gzip is no slower: see Huge functions: split for the JIT, whole for crossgen2.
For the registers: loading them per member instead of per region (every member loads what it uses when it is
entered and stores what it wrote when it leaves for another member or the exit) made the workloads 11% slower
together, sort 33%, with 27% more IL; keeping what two members share in locals across a direct transfer between
them, 6% slower. The transfers between members are the frequent case (70% of them are part of a cycle), and for them
kwemu's one load per region is right; what costs is that the registers are locals at all. Leaving only the seldom
used registers in the register file (those with at most four uses in a function and none in a loop of the guest's
code, a quarter of them) gained nothing measurable (2 ± 3%): the gain comes with few locals left. Every register in
the register file, the working registers of a long computation too, made md5sum 36% slower. Taking kwemu's word
for what its helpers read and write instead of checking each call (a sixth more registers, those written in regions
with a slow path for floating point) made no measurable difference.
For the temporaries in the frame: a temporary of its own, per stretch of code, for every local that is assigned
(`stloc` to it, `ldloc`, `stloc` to the local, and reads from it up to the next label) is 11–15% more IL, two
instructions per assignment. Without regard for that, 40 to 55 of a run's modules passed the JIT's limit of 20,000
instructions and were split, and sort took 15–19% and gzip 6–9% longer; applied only where a function stays within
the limits, the temporaries for kwemu's own locals gained nothing measurable (1 ± 3%), and those for all locals
7.6 ± 2.3% in one comparison and 1.6 ± 3.0% in the next. What gains is the part that costs no IL, the registers in
the register file (above). Keeping the first read of a register in such a temporary too, and with that every
register in the register file instead of the limit of sixteen uses, gained nothing (5% more IL, a module split).
Copying the parameters that are hardly read to the frame (a local read through its address with a `volatile.` load,
which the JIT keeps out of registers; `x` and `irqp` then hold no register) made the shell loop 5–8% faster and
gzip 8–10% slower: a store per parameter at every entry and a load at every exit, which weigh more the shorter the
entries are. Limited to the functions that call (where the parameters cannot stay in the registers they arrive
in), it gained nothing. Forming the address bases of `cpu` and `irqp` at each access instead of once at the entry
(94% of the accesses through `cpu` are inside an `if`, and `irqp`'s base is made for about twelve accesses a
function) takes 25 bytes off a module's frame and a sixth off its loads from the frame, for 0.7% more instructions,
and gained nothing: 0.0 ± 0.8% in forty pairs, the shell loop and sort a little faster, md5sum and gzip a little
slower (dotnet-guest-performance.md, Attempts that are not in).
For the JIT's time: keeping all but the most used locals out of registers (their address taken in a block that never
runs: 15% less JIT time at best, within the noise, and no faster code), and routing the branches to a label with many
of them through relay blocks of sixteen each, to shorten the phi lists (no difference). For the code: starting each
module's code at a different offset (every collectible assembly has a code heap of its own, so the code of every
module starts 32 bytes into a 64 KiB boundary and their prologues compete for the same cache sets; a padding method
of varying size compiled first made no measurable difference).

## Next steps

Performance:

- The guest CPU engine (`--cpu-native`, `Nunkernel.GuestCpu`): AArch64 translated straight to the host's machine
  code, in place of kwemu's Wasm modules and of nearly all its interpreter runs. It is there for x64 Linux (and for
  x64 Windows, run under Wine and not yet on a Windows machine; for arm64 hosts a first stage of a back end that
  copies most instructions, run on emulated CPUs and on Windows on Arm), with an engine for every guest CPU, 3 to 4 times as fast as the default on the .NET SDK workload, on Node.js and on
  the shell workloads above, and 7 times on a headless Chromium; [guest-cpu-engine.md](guest-cpu-engine.md) has
  its design, its measurements and what is left
  (the size of its code, an optimizing tier, code shared by the CPUs, other hosts).
- The registers that the modules' long-lived values hold (see the profile): kwemu's temporaries would fit in
  machine registers if the parameters, their address bases and the memory's base did not hold eight of them for a
  whole method. The cheap ways around the JIT's choice were tried and cost elsewhere, and so was not having two of
  those values (the address bases of `cpu` and `irqp` formed where they are used: no gain); what is left is a
  profile for the JIT to weigh by, which methods compiled at full optimization at once do not get.
- The native compiler (see Native compilation): it compiles more than ten times faster than RyuJIT but its code
  runs 7–20% slower, for want of a register allocator by live ranges (registers per member of a region would be the
  first step). As a first tier ahead of the CIL backend it would install code at once and leave the hot modules to
  RyuJIT. It frees no code yet, and runs on x64 Linux only.
- Shorter compiles for the guest JIT. What is left outside the JIT is small: about 0.25 ms per module for its
  dynamic assembly, type and entry point (a `DynamicMethod` would be cheaper to create but has no function pointer
  for `calli`), and the emitter itself (an IL writer of its own in place of `ILGenerator` might halve that, a few
  percent of a compile).
- SIMD: with `--precompile` the crypto workloads run at 0.61–1.12 of upstream's speed, and by default at 0.8–1.0
  of the precompiled kernel's. SHA-512 is the one behind with `--precompile`:
  its module's methods have more locals than the JIT tracks (the guest's vector registers are v128 locals, the
  register homes being for i64 locals only), and its translations work lane by lane. The SIMD instructions that
  still call a helper (`SimdInstructions.IsDirect`) could follow if a workload needs them.
- What the split of the kernel's huge functions still costs. The decoder's dispatch went into a region (the first
  of its `br_table`'s nested blocks that fits, with twenty locals to give back), so a decoded instruction is two
  calls: regions made of the arms, with the dispatch left where it is, would be one. What the precompiled kernel
  still has over the default is the start (no compiling, and nothing to optimize while the first programs run:
  0.75 against 0.83 of the whole kernel's time for the table's short runs) and some 5% for the interpreter.
- Remove old precompiled images from the cache.
- Several CPUs: the guest JIT per CPU makes programs that start and stop slower on two CPUs than on one (see Several
  CPUs). Sharing compiled code between CPUs is kwemu's to do: the host sees different modules. What the host could
  still do: ending the threads of CPUs that wait in the kernel when the session ends (they stay parked until
  the process exits), and waits on Windows by address (`WaitOnAddress`) in place of the table
  (`NUNKERNEL_PORTABLE_WAITS=1` runs the table's waits on Linux too, which is how that path is tested).

Features:

- Pty sessions (an interactive shell over vsock). Host commands: signals, resizes and raw terminals, which need kwcmd
  changes upstream ([host-commands.md](host-commands.md), Protocol extensions); `xdg-open` in the desktop app.
- Managed devices: `mmap` of a shared region, the caller's memory for pointers inside an ioctl's argument, snapshots,
  and a CLI option (the later milestones of [managed-devices.md](managed-devices.md)).
- GUI apps: the Windows clipboard (the relay announces its selection cache), input methods (text-input), primary
  selection, xdg-activation, drag and drop; showing the apps' pixels without copying them.
- GL apps: the readback at each commit is what there is to gain next (see Wayland desktop). In steps: read only the
  commit's damage; read asynchronously (a pixel buffer object, or the renderer's thread delivering the picture) so
  that a slow frame does not hold the UI thread; and present the texture itself, shared with Direct3D, in place of
  the bitmap, which also takes WPF's software rendering in a Remote Desktop session out of the path. The frame
  clock could then follow the display. The graphics card's 3D on arm64 Windows has to be run once, and on other
  hosts it needs GL contexts that are not WGL's (EGL on Linux). The KMS scanout has no window of its own yet (the
  API gives its picture), and the cursor queue is ignored.
- Disks over HTTP (range requests) and persistent copy-on-write overlays.
- The memory64 kernel.
- Guest programs and port forwards across a snapshot's restore (upstream keeps its detachable terminal sessions: see
  Snapshots).
- Windows x64 / Arm64 testing and CI.

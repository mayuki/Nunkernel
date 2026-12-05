# Where .NET in the guest spends its time

Why `dotnet` commands take so long in the guest (Debian image, linux-arm64 SDK 10.0.404 mounted over 9p, precompiled
kernel, guest JIT on, 4-core Linux x64 container, .NET 11 host). In short: **it is emulation, not I/O.** The guest's
processes are on the (single) guest CPU 95–99% of the time; waiting for the host's files is 2–8% once the guest's
page cache is warm. Of the emulated time, two thirds to three quarters is kwemu's interpreter, and in the SDK's commands a third to
four fifths of the guest's work is the .NET JIT compiling methods inside the guest.

## Method

- **Versions.** Nunkernel at 8ed13fc with the unkernel build pinned in `upstream/manifest.json` (0.3.0-261202, kwemu at
  b033dc7). Later commits are not in these numbers; da06536 (the guest's registers stay in kwemu's register file in the
  guest JIT's modules) changes how fast compiled code runs.
- **Guest view.** `/proc/stat` before and after each command (user, system, idle, iowait), and a startup hook
  (`DOTNET_STARTUP_HOOKS`) in every .NET process that prints, at exit, its lifetime, its CPU time and what
  `System.Runtime.JitInfo` and the GC counted.
- **Host view.** `NUNKERNEL_PROFILE=1` (or `=N` for a line every N ms; `HostProfile`) reports how long the kernel's
  thread waited in `poll_oneoff` (the guest has nothing to run: it waits for 9p replies, block requests or timers)
  against how long it ran, what the 9p server and kwblk spent, and how long the guest JIT's modules waited for a
  compiler thread.
- **Host CPU profile.** `perf record -e cpu-clock` with `DOTNET_PerfMapEnabled=1`; the precompiled kernel's methods
  come from crossgen2's perf map (`NUNKERNEL_PERFMAP_DIR=dir` with a fresh `NUNKERNEL_CACHE_DIR`; the image is mapped
  flat, so an address is the map's base + file offset, and RVA = file offset − `.text`'s file offset + its RVA).
  Samples of the kernel's task threads are classified as kwemu's interpreter (`kw_run`, `.La64.decode.*`), the
  guest JIT's modules (`Nunkernel.Linked.*` in the perf map), kwemu's translator and other helpers (`.La64.*`,
  `.Lemu.*`), the rest of the Linux kernel, and the host's runtime and OS.
- The guest kernel has no perf events (`perf_event_open` is ENOSYS), so what the guest's own code does was not
  sampled.

## Startup: `dotnet exec hello.dll`, `dotnet --version`

| Command (warm page cache) | Guest | Native x64 host |
|---|---|---|
| `dotnet exec hello.dll` (framework-dependent console app) | 0.65–0.9 s | 0.04 s |
| `dotnet --version` (the SDK's CLI) | 2.4–2.9 s | |
| `dotnet --list-runtimes` (muxer and hostfxr only) | 0.04 s | |
| `/bin/true` | 0.01–0.02 s | |

- I/O: the same runs with the SDK on an ext4 image (kwblk) and in tmpfs (no I/O at all) take as long as over 9p.
  Over 9p the first run reads 36 MB of the runtime (+0.3–0.5 s), later runs wait 0.02–0.09 s (hello) and
  0.15 s (`--version`: 9p's metadata expires after a second, `metatimeout=1000`, and the SDK's probing walks the
  tree again). The host serves a 9p request in 25–100 µs (a 128 KiB read in 250–400 µs).
- The process is on the CPU for its whole life (`--version`: 2.51 s of CPU in 2.56 s). No GC ran.
- The .NET JIT in the guest: hello compiles 3 methods before `Main` in 64–96 ms (natively 1 method, 2 ms);
  `--version` compiles 87 methods in 0.44–0.50 s, a sixth of its time. With `DOTNET_ReadyToRun=0` hello takes
  5.5 s (694 methods JIT-compiled in 3.9 s): about 5 ms per method in the guest.
- The rest is native code (the host, the runtime's start-up, the loader) and ReadyToRun code run once.
- `DOTNET_TieredPGO=0` changes nothing; `DOTNET_TieredCompilation=0` is slower (hello 1.2 s, `--version` 3.5 s).

Host CPU profile of ten hello runs and five `--version` runs (the kernel's task threads, 29 s):

| | |
|---|---|
| kwemu's interpreter (`kw_run`, decoder) | 74% |
| the guest JIT's modules | 13% |
| kwemu's other helpers (soft TLB, block validation, translation) | 5% |
| the rest of the Linux kernel | 2% |
| host runtime (stubs, libcoreclr) and OS | 6% |

Beside them the guest JIT's compiler threads used 1.2 times the kernel thread's CPU (about 1,700 modules, 21 ms each,
11 ms in the queue on average): start-up code runs a few times and leaves, so most of it is interpreted, and much
of what is compiled is released again before it pays off.

## The SDK: `new`, `restore`, `build`, `run`

A console app in the guest's tmpfs, the SDK over 9p, `--disable-build-servers`:

| Command | Wall | iowait | .NET JIT in the guest (startup hook) |
|---|---|---|---|
| `dotnet new console --no-restore` | 31.0 s | 1.9 s | 1,382 methods, 10.4 s |
| `dotnet restore` | 38.3 s | 1.9 s | 3,067 methods, 16.3 s |
| `dotnet build` (first) | 98.8 s | 2.5 s | MSBuild 2,322 methods 11.7 s; **csc 10,731 methods, 53.4 s of its 67.3 s** |
| `dotnet build` (nothing changed) | 28.0 s | 1.5 s | 1,892 methods, 9.9 s |
| `dotnet run --no-build` | 27.2–28.7 s | 2.0 s | 1,260–1,277 methods, 8.8–10.8 s |
| `dotnet run` (build check, then run) | 70.6 s | 3.9 s | |
| the built app (`dotnet app.dll`) | 1.4 s | 0.1 s | |

The kernel was idle 1.0% of the 325 s run (the host served 31,462 9p requests in 0.9 s); per phase the kernel's
thread spent 59–69% in kwemu's interpreter, 22–25% in the guest JIT's modules, 6–7% in kwemu's helpers, about 1% in
the rest of the Linux kernel and 2% in the host's runtime and OS.

Why the JIT has so much to do although the SDK, Roslyn and the framework are ReadyToRun for linux-arm64:

- csc run by hand on the same program without analyzers JIT-compiles 2,763 methods (11–13 s of 24–30 s). The rest
  of the build's 10,731 come from the analyzers and source generators the SDK passes to every compilation: the
  targeting pack's generators (LibraryImport, ComInterface, JSImport, Regex, System.Text.Json,
  Microsoft.Interop.SourceGeneration) ship as IL only, so every method of theirs that runs is compiled in the guest.
- What remains in ReadyToRun processes is code ReadyToRun cannot hold (generic instantiations across version
  bubbles, lambdas, dynamic methods, stubs) and the tier-1 recompilation of hot methods. Turning tiering off
  (`DOTNET_TieredCompilation=0`) makes csc slower (35 s: fewer methods, but each optimized), `DOTNET_TieredPGO=0`
  and a high `DOTNET_TC_CallCountThreshold` change little.

The same build with the compilation's inputs varied (`dotnet build --no-incremental --disable-build-servers`):

| Variant | Wall | csc |
|---|---|---|
| as created | 105.7–106.5 s | |
| `-p:RunAnalyzers=false` | 104.6 s | still 10,020 methods, 47 s of JIT: the generators run |
| no analyzers and no generators (`@(Analyzer)` removed before `CoreCompile`) | 63.6 s | 3,602 methods, 13.5 s of JIT, 29 s in all |
| `DOTNET_TieredPGO=0` | 101.9 s | |

With build servers (MSBuild node reuse and VBCSCompiler, no `--disable-build-servers`) the first build takes
129–135 s (the servers start as well), a second build with nothing changed 48–62 s; later builds in the same
servers varied (85 s, an incremental build 71 s) and were not explained here. Idle servers cost nothing: in 30 s
with them alive the guest used 0.16 s of CPU, and hello took as long as without them. `dotnet build-server
shutdown` takes 8.7 s.

## The guest JIT under a large code footprint

kwemu releases modules and compiles them again all the time: 10,231 compiled in the 325 s SDK run, 146 s of
compiler time on the host's other cores (2.7 ms in the queue on average, so the compilers keep up). Each new process
starts cold as well. Interpreted code therefore stays two thirds of the time even in a 99 s build.

The number of slots is not what limits it. The kernel has 1,024 (`jitcore.Stub(0..1023)`, generated when the
kernel is built; the function table is fixed at 8,615 entries), but at most 560 modules were live at once. Where
kwemu releases them was traced with the kernel's call stack at each `kw_host_jit_free` (`NUNKERNEL_PROFILE`; the
kernel is CIL, so its functions are frames) and read in its Wasm. Over hello, `--version`, `dotnet new` and a
first build (6,377 modules compiled, 5,978 released):

| Released by | Share | What it is |
|---|---|---|
| `install` → `dropMember` | 64% | kwemu keeps decoded blocks in a ring of 131,072 16-byte entries (2 MiB; the mask 131071 is set by `kw_cpu_setup` in its static `Cpu`). When the ring is full, the oldest blocks are evicted first in, first out, whatever their heat, and every region (module) that has an evicted block as a member is released whole. The run decoded 9.9 times the ring's size; the modules released this way had lived 29 s on average. In a short run that did not fill the ring there were none. |
| `kw_run` | 25% | A region holds blocks of one 4 KiB page of guest code. When another block of that page becomes hot, kw_run looks for the page's region among the 1,024, releases it and builds a new one with the new block. |
| `install` | 6% | Released by `install` itself just before a compile (not analysed further). |
| `kw_run` → `dropMember` | 6% | A block's cache entry no longer matches (its tags differ), and the region it belonged to is released. Half of these modules were compiled again later, byte for byte. |

The ring shares kwemu's table of decoded ops (`Cpu` + 1967880, 458,752 entries of 16 bytes, 7 MiB, fixed by the
layout of its static `Cpu`) with the interpreter's area below it: entries 0 to 327,679 (5 MiB) hold the blocks the
interpreter decodes, filled from `Cpu` + 136 upwards and flushed whole when fewer than 81 entries are left; the ring
above holds the ops of the blocks that belong to compiled regions (`install` copies them there). The border can be
moved for an experiment (`NUNKERNEL_KW_RING=BASE:SIZE`, applied in `kw_host_jit_caps`, which `kw_cpu_setup` calls
while both are empty), but the table cannot grow. csc on a small program and a first build (one run each; csc varies
by about 5% between identical runs):

| Interpreter's area / ring | csc | Modules compiled (csc run) | `dotnet build` | Modules compiled (build run) |
|---|---|---|---|---|
| 5 MiB / 2 MiB (kwemu's) | 27.1–28.7 s | 1,554–1,586 | 220.3 s | 6,352 |
| 5 MiB / 1 MiB | 28.8 s | 1,972 | | |
| 6 MiB / 1 MiB | 26.9 s | 2,009 | 212.3 s | 9,520 |
| 6.5 MiB / 0.5 MiB | 31.4 s | 2,700 | | |
| 3 MiB / 4 MiB | 29.2 s | 1,600 | 225.1 s | 5,162 (969 slots taken at most) |
| 1 MiB / 2 MiB | 34.4 s | 1,552 | | |

The ring's size changes how many modules are compiled but hardly the time: compiling happens on the host's other
cores, and a released region only runs interpreted until it is compiled again. The interpreter's area matters when
it is made much smaller (1 MiB: 20% slower), not when it is made a little larger. Neither split is faster than
kwemu's beyond the noise. The whole JIT tier is worth about 11% on csc (`--no-jit`), which bounds what keeping its
modules longer could gain.

Nothing is released when a process exits: the blocks of exited processes stay in the ring until it evicts them.
8.6% of the compiles repeated a module compiled before, byte for byte. Most rebuilt regions differ in their member
blocks, so this does not show how much of the guest's code was compiled more than once.

Turning the guest JIT off (`--no-jit`) shows how little it gains here: hello 0.71–1.15 s (on: 0.67–0.79 s),
`--version` 2.29–2.69 s (on: 2.49–2.54 s), csc on the small program 30.2 s (on: 26.9 s, 11% faster).

## Inside kwemu's interpreter

`kw_run` is the whole interpreter: one Wasm function (18,673 instructions, 80 locals) and one native method of
58,935 bytes in the precompiled kernel. In the SDK run it takes 64.5% of the kernel thread (perf `cpu-clock`);
compiled modules take 31.9%, and the decoder function kw_run does not inline (`.La64.decode.exec`) 1.5%. Samples
were mapped from the native code to IL with the image's debug info (crossgen2 records statement boundaries), and
from IL to Wasm offsets with a map the compiler can write (`NUNKERNEL_ILMAP`, a diagnostic not committed). Code with
no IL mapping (31% of the samples) was attributed by which op handler reaches it from the dispatch's jump table; 6%
was placed by the nearest mapped code.

kwemu decodes each block of guest (AArch64) code into ops of 16 bytes and runs them in one loop with an 89-way
`br_table`. An op has the opcode in its low byte, register numbers in the next bytes, and an immediate in its second
8 bytes. Op names below were read from the handlers' Wasm.

| Part of kw_run | Share | Notes |
|---|---|---|
| Op handlers | 45.2% | 41.8% in code only one handler reaches, 3.4% in code several share |
| – loads and stores | 24.4% | Every access goes through a software TLB: 1,024 entries of 16 bytes indexed by bits 12–21 of the address, a tag compare that also catches page crossings, the host offset at +8, and `ldSlow`/`stSlow` on a miss. LDR X alone is 8.4%, of which 2.4% is a stall right after its load of guest memory; LDR W 2.4%, STR X 2.1%, LDP 2.6%, STP 2.6%, LDRB 1.5%, STR W 1.0% |
| – arithmetic and moves | 9.8% | ADD imm 2.1%, MOV register 2.0%, MOV imm 1.4% |
| – arithmetic that sets flags | 4.7% | ADDS/SUBS imm (CMP) 2.2%, ADDS/SUBS reg 2.1%; NZCV is computed in full each time and stored |
| – branches that leave the block | 2.7% | CBZ/CBNZ 1.3% |
| Decoding guest code into ops | 24.3% | The decoder inlined into kw_run 19.1%, the miss path that flushes the interpreter's area and starts a decode 2.5%, and the bookkeeping after a decode (code pages, regions) 2.7% |
| Finding the next block | 11.1% | A hash of the PC into a two-way table of 56-byte members, then a tag compare. Two dependent loads miss the host's cache (3.3% each) |
| Op dispatch | 10.4% | Per op: advance the pointer, load the op, store it and one more value to the stack frame, check the opcode's range, and jump through the table |
| Calling compiled modules and returning | 4.5% | `call_indirect` and the exit handling |
| Entering a block | 2.9% | The budget check and the address of the block's ops |
| Choosing and installing modules to compile | 1.4% | |

A quarter of the interpreter goes to decoding guest instructions into ops again. The interpreter's area (5 MiB,
327,680 ops) is flushed whole when it is full. In a first build it was flushed at least 1,534 times (counted only when
a compile happened, so a lower bound), which is at least 500 million ops decoded. This is why shrinking the area to
1 MiB costs 20%, while making it a fifth larger changes little: a build runs more code than a few MiB of ops hold, and
each flush drops the hot blocks with the cold.

The native code keeps much of kw_run's state in its stack frame (2,952 bytes): 27% of its instructions read or write
the frame, and they carry 30% of the samples. With 80 Wasm locals and 16 registers, much of this is unavoidable
whoever compiles the function. A few places store a value and load it back right away.

## Trying changes in kwemu

kwemu can be changed and tried here. Upstream (github.com/pithings/unkernel, public) was built at the pinned commit
b033dc7 with its own `kernel/build.sh`: Zig 0.16.0; clang 22.1.8 from LLVM's release tarball (the same commit as the
release's "Ubuntu clang"); the patched wasm-ld built from LLVM 22.1.8 (`kernel/build.sh toolchain`, about 45 minutes on
4 cores); Binaryen 133; and Linux 7.3.4 fetched by commit from a GitHub mirror (git.kernel.org is not reachable from
here). The kernel's build id matched the npm package's (`#c7a405545d92`: the same kernel tree, kwemu sources, wasm-ld
patches and Zig version), and the module differs only through the compiler's name string and the addresses after it.
A full kernel build takes 4 minutes; relinking it with another kwemu (`KWEMU=lib`) takes 1 to 2. The result was bundled
with the npm bundle's initramfs, command line and data disk template (no SMP patch) and run with `--kernel`;
precompiling it takes 10 s.

Variants, each run on the same boot script (hello, csc three times, `dotnet new`, `restore`, an incremental and a
non-incremental build), interleaved over three sessions (the host's speed drifted by about 10% between them):

| kwemu | Runs | csc | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|
| b033dc7 (the npm package's) | 6 | 24.7 s (21.5–28.6) | 102.0 s (96.9–106.2) | 103.5 s (95.2–116.2) | 382 s (367–403) |
| upstream HEAD a406e9d (16,384-entry data TLBs, the nursery 285K) | 2 | 26.4 s (23.0–31.7) | 106.9 s | 102.0 s | 396 s |
| b033dc7, nursery and block table ×4 | 2 | 22.9 s (21.9–23.7) | 95.3 s (95.0–95.5) | 97.8 s (97.1–98.4) | 364 s (359–369) |
| HEAD, nursery and block table ×4 | 2 | 21.5 s (20.0–23.4) | 91.7 s (89.5–93.8) | 94.4 s (91.9–96.8) | 350 s (345–354) |

"Nursery and block table ×4": `nops` 1,408K (a nursery of 1,280K ops, the ring unchanged), `nsets` 65,536,
`KW_CPU_SIZE` 32 MiB (23 MiB more of static memory in the kernel), and the JIT core's member lists (`State.members`,
block index + 1) widened from 16 to 32 bits, which a table of more than 65,535 blocks needs. The two ×4 rows come from
the third session, where b033dc7 took 24.1 s, 102.6 s, 101.0 s and 375 s (2 of its 6 runs). The last row is faster
beyond the noise: csc 11–13%, the builds 7–10% and the whole boot 7–9% (against that session's b033dc7 and against all
six runs). The nursery and table alone gain 3–7%, which only the incremental build shows outside the range of
b033dc7's runs.

kwemu's counters (`-Dkwemu-stats`, read at exit by `NUNKERNEL_KWSTATS=1` through `kw_debug_stats`, as upstream's host
does; about 32 G guest instructions per boot; b033dc7 over four boots, the others one each):

| | b033dc7 | Nursery and table ×4 | HEAD + nursery and table ×4 |
|---|---|---|---|
| Decodes | 61–63 M | 12.9 M | 13.8 M |
| of which blocks a nursery reset discarded | 34 M | 4.6 M | 5.0 M |
| Nursery resets | 4,243–4,334 | 211 | 234 |
| Modules compiled | 11.6–12.1 K | 21.6 K | 21.3 K |
| Compiled blocks the tenured ring evicted | 45–46 K | 119 K | 120 K |
| Instructions in compiled code | 60.4–60.8% | 67.6% | 67.4% |
| Hand-backs from compiled code | 63–72 M | 87 M | 52 M |
| of which the slot still held its stub | 44 M | 55 M | 50 M |
| Instructions in the tails after an op was handed back | 0.6–0.7 G | 0.9 G | 0.5 G |
| Data-TLB read misses (page walks) | 41–55 M | 64 M | 3.8 M |

A larger nursery and table remove four fifths of the decodes and raise the compiled share from 60% to 67%. Blocks
then keep their compile countdown (the progress lost with replaced table entries falls from 5.7 G to 1.8 G
instructions), so twice as many modules are compiled, and the tenured ring, unchanged, evicts 2.6 times as many
compiled blocks. HEAD's larger data TLBs remove over nine tenths of the read misses and of the hand-backs at an op (33 M
to 2.8 M); with the nursery HEAD has (285K, smaller than b033dc7's) they gain nothing alone. Upstream measured larger
nurseries on V8 and found no gain (`.agents/a64/performance.md`, Rejected designs); on this workload, where decoding is
a quarter of the interpreter, they pay together with the larger data TLBs.

Most hand-backs are not an op handed back. A slot holds a stub until its module arrives, and the stub returns "handed
back before op 0". Upstream's hosts compile inside `kw_host_jit_compile`, so their stubs do not run. Nunkernel returns
from it at once and compiles on background threads, 17–19 ms from the request to the code in its slot (2–3 ms of it in
the queue), and kwemu marks the module's blocks compiled when the call returns. Every pass through one of them in that
window calls the stub and then runs interpreted: 44–55 M calls a boot (63% of the hand-backs on b033dc7, 95% with HEAD's
data TLBs) and 1.3–1.6 G instructions, 4–5% of the boot's (counters added to kwemu for this: `State.last_stub` cleared
in `enter` and read in `jitStats`). Compiling inside the call instead would stop the guest for 15 ms per module, 180 to
350 s a boot.

The ×4 rows were first measured without widening the member lists, and that build is the one to avoid. With 131,072
blocks a 16-bit entry names another block, so `freeSlot` left a freed slot's members above index 65,534 marked compiled
in that slot: 116 M calls a boot went straight into a freed slot's stub and about 75 M more reached one by chaining
(none in the corrected build), hand-backs read 219–275 M (190 M with HEAD's data TLBs), kwemu freed three slots per
compile (60–75 K against 21–23 K) and Nunkernel warned "free of slot N, which holds no compiled block". In the one boot
that counted it, no call reached another module's code, though nothing in kwemu checks for that: the tenured ring
evicts a block, which clears its mark, before the pool's hand comes back to its slot (the hand never found a slot in
use; at most 585 of the 1,024 held a module). Every guest command succeeded, and the timings were within the noise of
the corrected build's (csc 22.9 s, builds 97.8 and 97.3 s; with HEAD 21.4 s, 93.6 and 94.0 s).

## What would help

- Less JIT work in the guest: the analyzers and source generators are the largest single item (removing them takes
  40% off a build; `RunAnalyzers=false` does not drop the generators). Precompiling the targeting pack's generators
  with crossgen2 for linux-arm64 would remove most of it without changing what a build produces. Build servers keep
  MSBuild's and the compiler's JIT-compiled code between builds (a second build 48–62 s against 99–106 s), though
  repeated builds in the same servers were uneven. Running the built app directly (`dotnet app.dll` or its apphost,
  1.4 s) instead of `dotnet run` (27–71 s) skips loading MSBuild to evaluate the project.
- The SDK on a local disk image (ext4 or erofs over kwblk) instead of 9p saves the first run's reads and 0.15 s per
  SDK command; a longer 9p `metatimeout` would save the latter too.
- On the emulator's side (upstream kwemu): a faster interpreter, above all less decoding (a nursery and block table four
  times larger together with upstream's 16,384-entry data TLBs: csc 11–13% and builds 7–10% faster, Trying changes in
  kwemu; or keeping decoded blocks across a flush by evicting part of the area or by heat), keeping compiled modules
  longer (a larger decoded-block ring, or evicting by heat rather than first in, first out, and not releasing a whole
  region for one evicted member; more slots alone would not help while half of them are free), or a lower compile
  latency (each module takes 10–60 ms here against under 1 ms in upstream's V8; 4–5% of the guest's instructions run
  interpreted in blocks whose module has not arrived) would speed up exactly this kind of workload, which runs a large
  amount of code a few times.

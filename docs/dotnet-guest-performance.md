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
data TLBs) and 0.43–0.50 G instructions, 1.5% of the boot's (counters added to kwemu for this: `State.last_stub` cleared
in `enter` and read in `jitStats`; the blocks handed back hold 1.3–1.6 G instructions, but a pass leaves most of them
at a side exit, 10 instructions in on average). Compiling inside the call instead would stop the guest for 15 ms per
module, 180 to 350 s a boot.

The ×4 rows were first measured without widening the member lists, and that build is the one to avoid. With 131,072
blocks a 16-bit entry names another block, so `freeSlot` left a freed slot's members above index 65,534 marked compiled
in that slot: 116 M calls a boot went straight into a freed slot's stub and about 75 M more reached one by chaining
(none in the corrected build), hand-backs read 219–275 M (190 M with HEAD's data TLBs), kwemu freed three slots per
compile (60–75 K against 21–23 K) and Nunkernel warned "free of slot N, which holds no compiled block". In the one boot
that counted it, no call reached another module's code, though nothing in kwemu checks for that: the tenured ring
evicts a block, which clears its mark, before the pool's hand comes back to its slot (the hand never found a slot in
use; at most 585 of the 1,024 held a module). Every guest command succeeded, and the timings were within the noise of
the corrected build's (csc 22.9 s, builds 97.8 and 97.3 s; with HEAD 21.4 s, 93.6 and 94.0 s).

## What a cache of translated code would take

A block's compile countdown and its compiled code belong to its entry in kwemu's block table. Both are lost when the
entry is taken for another block, when the tenured ring evicts the block's ops, and in every new process, whose code
sits at other addresses (and so in other entries). This section counts how much of the interpreter's work is code
whose translation had existed: what a cache of compiled code keyed by the code, not by the table entry, would take.

Stats builds of kwemu got counters for this (`eng/kwemu-cache-study.patch`, against b033dc7; not upstream's): per
table entry, the instructions its block ran outside compiled code and why, and a call to the host at each decode and
each compile (through `kw_host_jit_compile` with a slot no table has, so the kernel's imports stay the same). The host
(`NUNKERNEL_KWCACHE=1`, `KwCacheProfile`) hashes each decoded block's instruction bytes with its offset in the page
("contents") and notes whether those contents were decoded or compiled before: under the same address space and pc
(the same process), at the same physical address (another process that maps the same page), or anywhere.
`NUNKERNEL_KWCACHE_SAVE` and `NUNKERNEL_KWCACHE_LOAD` carry the contents of one boot to the next. The boot is the one
used above (hello three times, csc three times, `dotnet new`, restore, build, build again), run as root so that the
script can mark the end of each command on the kernel's console. kwemu's own counters agree with the added ones
(instructions in total, in compiled code, counting down, after a hand-back).

| | b033dc7 (3 boots) | HEAD + nursery and table ×4 (2 boots) |
|---|---|---|
| Guest instructions | 31.4–31.8 G | 31.6–31.9 G |
| run by the interpreter | 38.9–40.0% | 32.7–32.8% |
| – in blocks counting down to their compile | 94.7–95.2% of those | 94.8–95.0% |
| – in blocks whose module has not arrived (the stub) | 3.5–3.7% | 4.7–4.8% |
| – finishing a pass that compiled code handed back | 1.3–1.8% | 0.3–0.4% |
| – in blocks that will never be compiled | none | none |
| Countdown instructions in blocks whose contents had been compiled before the block was decoded | 54.5–55.6% | 64.2–66.9% |
| – by the same process at the same pc | 19.4–20.2% | 29.9–33.7% |
| – by another process, at the same physical address | 34.5–34.9% | 32.4–33.7% |
| – the same bytes at another physical address | 0.5% | 0.6–0.7% |
| Stub instructions in blocks whose contents had been compiled before that compile | 87% | 88% |
| Both together, of all guest instructions | 21–22% (6.8–7.0 G) | 21–22% (6.8–7.0 G) |
| Countdown instructions past each block's first 131,072, were the countdown never lost within a process | 33.6% | 23.4% |
| – were it kept per contents, across processes | 73.5–73.8% | 68.6–68.9% |
| Countdown instructions in contents the previous boot decoded | 98.2–98.3% | 98.1% |
| – in contents the previous boot compiled | 70.8–70.9% | 78.2% |
| Decodes | 60.6–61.0 M | 12.2–14.9 M |
| – of contents not decoded before in the boot | 1.1% | 4.4–5.3% |
| Blocks compiled (members of modules) | 78–80 K | 122–144 K |
| – with contents never compiled before in the boot | 16% | 13–14% |
| Distinct contents decoded | 652–653 K (9.1 M instructions) | 645–653 K |
| – compiled | 12.7–12.9 K (0.27 M instructions) | 16.9–18.2 K (0.35–0.37 M) |

Almost all interpreted instructions run in blocks that are waiting to be compiled, and over half of those (two thirds
with the larger table) in blocks whose code had been compiled before in the same boot. A cache of compiled blocks
keyed by physical address and checked against the bytes would run them compiled: 21–22% of all guest instructions,
55–68% of what is interpreted now. It needs no hash of the code (the same bytes at another address are 0.5%) and no
file. A third of the countdown is code another process compiled, which no size of table recovers; the larger table
moves instructions out of the interpreter (40% to 33%) but leaves the cache as much to take: it compiles more, and the
ring, unchanged, then drops more compiled blocks (120 K against 46 K a boot), which count down again. The same shows in the compiles: five of six
compiled blocks repeat one compiled before, and in three quarters of the modules every member does.

By command (b033dc7, ranges over the three boots; the last two columns from the two boots that had a previous one):

| Command | Interpreted | Of all instructions: interpreted, and compiled earlier in the boot | … compiled in the previous boot | … decoded in the previous boot |
|---|---|---|---|---|
| hello, first | 66–72% | 2–3% | 47–48% | 66–67% |
| hello, second and third | 60–64% | 24–33% | 49–52% | 60–62% |
| csc, first | 37–39% | 5–6% | 27–28% | 37% |
| csc, second | 37–38% | 16–18% | 27–28% | 37% |
| csc, third | 37–39% | 19–21% | 27–28% | 36–37% |
| `dotnet new` | 37–41% | 17–19% | 25% | 36% |
| restore | 42–43% | 24–25% | 29% | 41% |
| build | 39–40% | 24–25% | 28% | 38% |
| build again | 39–40% | 27–28% | 28% | 38% |

A cache within one boot does nothing for the first run of a program and grows with each later one. Across boots the
code is the same: 98% of the countdown instructions run in contents the previous boot had decoded, although a third
of the distinct contents are new each boot (presumably code the guest's JIT writes, with addresses that differ from
run to run; they carry 2% of the countdown).
What the previous boot compiled covers 71–78% of the countdown, about what an in-boot cache reaches late in the run,
and it is there for the first command.

The code that matters is small. Counting each contents' countdown instructions over a whole boot (b033dc7):

| Contents with more countdown instructions than | Contents | Their code | Countdown instructions in them |
|---|---|---|---|
| 262,144 | 8.6 K | 0.19 M instructions (0.7 MiB) | 81% |
| 131,072 | 13.0 K | 0.27 M (1.0 MiB) | 88% |
| 16,384 | 35.2 K | 0.63 M (2.4 MiB) | 97% |
| 1,024 | 95 K | 1.45 M (5.5 MiB) | 99.6% |
| 0 | 551 K | 6.46 M (24.6 MiB) | 100% |

A cache that fills over boots and holds the 13–35 K hottest contents would leave 3–12% of today's countdown to the
interpreter, which is 33–36% of all guest instructions moved to compiled code.

What that is worth in time was not measured; it would take building the cache. Two readings bound it (the next
section prices them with settings kwemu has, and the first does not hold). By the profile
of the SDK run (Inside kwemu's interpreter), the interpreter takes 64.5% of the kernel thread for 40% of the
instructions and compiled modules 31.9% for 60%, three times the cost per instruction; at those averages a fifth of
the instructions moving over saves a quarter of the emulated time, and a third saves two fifths. By the run without
the JIT tier (`--no-jit`: csc 30.2 s against 26.9 s), compiled code gains 2.5 ns on each of the 62% of csc's
instructions it runs, and at that rate a fifth more saves 4–5% and a third 7%. The instructions in question pay for
decodes and block lookups that hot code does not (96% of the decodes repeat a block the same process had decoded), so
the first reading is closer if the cache also spares the decode, and the second if it does not; the four times larger
table, which removed four fifths of the decodes, gained 3–7%.

## Calibrating the cache: a larger ring, another threshold

Before building a cache, two settings kwemu already has were used to price what it would do: keeping compiled code
longer (the tenured ring of decoded blocks and the pool of module slots, both four times larger: `ten_default` 512K
ops, `npool` 4,096, `KW_CPU_SIZE` 40 MiB) and compiling sooner (`-Dkwemu-jit-threshold=32768`, a quarter of the
default 131,072 instructions). Both came out slower, so the threshold was also raised, up to sixteen times the
default, and the JIT tier turned off. The base is upstream HEAD a406e9d with the nursery and block table ×4 (Trying
changes in kwemu), on Nunkernel at this branch's head, which has da06536 and is faster than the tables above (csc 18 s
against 21.5 s); the boot is the same script. One more variant is the base with every module compiled once more on a
thread of its own and thrown away (`NUNKERNEL_JIT_EXTRA=1`: the compilers' work doubled, the wait for a module
unchanged). Runs of different variants were taken in turns; the host's speed drifted by 5–7% over the day.

| kwemu (HEAD, nursery and table ×4) | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| Base (threshold 2^17) | 5 | 17.9 s (15.1–19.6) | 48.4 s | 26.7 s | 80.4 s (77.2–87.3) | 77.7 s (75.2–82.8) | 292 s (284–304) |
| Ring and slot pool ×4 | 2 | 18.7 s (16.6–21.4) | 50.4 s | 32.6 s | 89.4 s (85.6–93.2) | 90.7 s (86.0–95.4) | 323 s (313–333) |
| Threshold 2^15 | 1 | 27.9 s (26.8–29.9) | 69.7 s | 38.7 s | 115.4 s | 110.9 s | 430 s |
| Both | 1 | 24.8 s (21.0–28.8) | 60.5 s | 37.5 s | 173.3 s | 107.7 s | 467 s |
| Base, every module compiled twice | 2 | 21.6 s (20.0–23.4) | 52.1 s | 31.0 s | 82.0 s (77.9–86.1) | 82.5 s (81.7–83.3) | 317 s (312–322) |
| Threshold 2^18 | 2 | 17.1 s (16.2–18.3) | 42.9 s | 22.2 s | 73.8 s (72.4–75.2) | 75.5 s (72.2–78.9) | 273 s (269–277) |
| Threshold 2^19 | 2 | 16.2 s (14.1–18.7) | 40.9 s | 22.4 s | 72.1 s (65.7–78.5) | 70.5 s (68.4–72.7) | 262 s (257–267) |
| Threshold 2^20 | 2 | 18.8 s (16.8–20.2) | 46.6 s | 26.7 s | 78.4 s (75.5–81.3) | 79.0 s (73.2–84.8) | 294 s (286–303) |
| Threshold 2^21 | 2 | 18.5 s (17.0–20.4) | 48.2 s | 26.2 s | 77.8 s (77.1–78.6) | 80.2 s (78.6–81.8) | 296 s (289–302) |
| No JIT tier (`--no-jit`) | 1 | 20.6 s (18.5–23.4) | 61.3 s | 28.6 s | 85.4 s | 88.4 s | 329 s |

Keeping more code compiled and compiling sooner both cost time: the larger ring 11% over the boot (the builds
11–17%, csc 4%), a quarter of the threshold 47%. Compiling later gains: twice the threshold 7%, four times 10%, and
from eight times on the gain is gone. Against a boot without the JIT tier (one run), all the compiled code takes 11%
off at the default threshold and 20% at four times it.

One boot of each with the counters of the previous section (stats builds, slower: 348, 428, 460 and 328 s):

| | Base | Ring and pool ×4 | Threshold 2^15 | Threshold 2^19 |
|---|---|---|---|---|
| Instructions in compiled code | 67.3% | 74.9% | 55.2% | 57.2% |
| Interpreted in blocks counting down | 9.85 G | 7.74 G | 7.86 G | 13.49 G |
| Interpreted in blocks whose module has not arrived | 0.50 G | 0.36 G | 6.45 G | 0.20 G |
| Modules compiled | 21.4 K | 14.1 K | 96.5 K | 5.6 K |
| The compiler threads' work | 249 s | 169 s | 1,132 s | 63 s |
| A module's wait for a compiler thread: average, longest | 2.1 ms, 0.13 s | 1.3 ms, 0.19 s | 593 ms, 4.6 s | 0.4 ms, 0.03 s |
| From the request to the code in its slot | 13.7 ms | 13.4 ms | 435 ms | 11.5 ms |
| Calls that found the stub | 51 M | 37 M | 658 M | 21 M |
| Compiled blocks the tenured ring evicted | 122 K | 45 K | 592 K | 28 K |
| Modules in their slots: on average, at most | 549, 625 | 2,213, 2,376 | 562, 740 | 513, 564 |
| Compiled blocks at a nursery reset, on average | 3.4 K | 12.1 K | 3.6 K | 3.1 K |
| Decodes | 12.8 M | 16.7 M | 12.8 M | 11.6 M |
| Countdown progress lost with replaced table entries | 1.8 G | 3.3 G | 1.1 G | 1.9 G |
| CPU time of the host process | 598 s | 608 s | 1,441 s | 391 s |
| The runtime's GC pauses | 0.2 s | 0.6 s | 0.8 s | 0.1 s |

**A lower threshold asks for more compiles than the host can deliver.** A quarter of the threshold is 4.5 times the
modules. Each takes 12 ms of a compiler thread whatever the setting, so the three threads are busy for the whole boot
(the process uses 3.1 cores), a module waits 0.6 s for one instead of 2 ms, and its blocks, marked compiled when the
request is made, run interpreted behind the stub meanwhile: 6.5 G instructions, a fifth of the boot's, against 0.5 G.
The ring is no larger, so it evicts five times as many compiled blocks (95% of the modules leave their slot within 10
s, against two thirds). Less runs compiled than before (55% against 67%). At 12 ms a module, three threads deliver 250
modules a second; the base asks for 70 a second on average, in bursts.

**A larger ring does what it was meant to, and the boot is slower.** A third fewer modules are compiled, the ring
evicts a third as many compiled blocks, and the interpreter runs 2.2 G fewer instructions (compiled code 74.9% of the
boot's against 67.3%). A host CPU profile of one boot of each (perf `cpu-clock`, plain builds; the boots took 305 and
339 s) shows where the time went:

| Seconds of CPU | Base | Ring and pool ×4 |
|---|---|---|
| The kernel's thread | 267.6 | 308.7 |
| – kwemu's interpreter (`kw_run`, the decoder) | 140.7 | 136.1 |
| – the guest JIT's modules | 90.4 | 130.7 |
| – kwemu's other code (`tier.Blocks.validate` 17–21 s) | 23.2 | 28.5 |
| – kwemu's translator | 2.5 | 1.7 |
| – the rest of the guest's kernel | 3.2 | 3.7 |
| – the host's runtime and OS | 7.6 | 8.1 |
| The compiler threads | 225.1 | 153.2 |
| Other threads of the host (the finalizer 25 s; the runtime's tiered JIT 7 and 18 s) | 37.9 | 49.9 |

With the instruction counts of the stats boots, compiled code costs 4.2 ns per guest instruction in the base and
5.4 ns with the larger ring, and the interpreter 13.6 and 16.7 ns. The modules run 14% more instructions in 45% more
time; the interpreter runs 21% fewer in 3% less. kwemu's own counters show the same modules entered the same way in
both (20 instructions per entry, 0.8 branches between a module's members per entry, 713 M and 849 M entries from
another module), so the code is not different; there is four times as much of it in its slots. An entry costs 82 ns
in the base and 107 ns with the larger ring: 25 ns more, one or two misses of a cache or a TLB.

**Compiled code is large, and its cost on this host depends on how much of it is in use.** The modules of a boot are
318 MB of native code: 14.5 KB a module for about 130 guest instructions (6 blocks of 21), which is 110 bytes of x64
for each 4-byte guest instruction. 549 modules in their slots are 8 MB of code, 2,213 are 27 MB, against 2 MiB of
second-level cache per core, and each module is a collectible assembly of its own, whose code the runtime places at
the same offset (0x20) of a 64 KiB-aligned block of its own. A program that does only this
(`eng/code-placement-bench.cs`: N methods of 17.6 KB, each a switch over 32 blocks of 80 instructions; a call runs
one block of one method, both chosen at random) measures the cost of a call by how many methods are in use:

| Methods in use | 1 | 8 | 32 | 128 | 512 | 2,048 |
|---|---|---|---|---|---|---|
| A collectible assembly each (Nunkernel's modules; 3 runs) | 23–26 ns | 37–40 ns | 56–65 ns | 105–124 ns | 230–298 ns | 581–693 ns |
| A collectible assembly for every 64 (2 runs) | 22–23 ns | 32–33 ns | 37–43 ns | 100–129 ns | 191–206 ns | 463–527 ns |
| A DynamicMethod each (2 runs) | 23–25 ns | 33–36 ns | 39–40 ns | 88–112 ns | 151–298 ns | 392–592 ns |
| An assembly each that is never unloaded (2 runs) | 22–32 ns | 33–45 ns | 42–48 ns | 88–104 ns | 231–262 ns | 460–495 ns |

The same 80 instructions cost four to five times as much among 128 methods as in one, 7 to 13 times among 512 and 17
to 30 times among 2,048, wherever the code is. Where it is matters with few methods: at 32, an assembly per method
costs 1.3 to 1.7 times more than code the runtime packs (the benchmark's assemblies put their code 128 KiB apart, the
size of one way of the second-level cache of 2 MiB and 16 ways, so the same offsets of all methods share the same sets
and sixteen methods fill them); with more methods the runs differ as much as the placements do. The guest's code has
more locality than a random choice, and its modules pay less than that, but in the same direction. The host is a
virtual machine (4 KiB pages, nested paging; its hardware counters are not available, so cache and TLB misses were not
counted), and a machine with more cache to itself would lose less.

The interpreter does not get faster in step either. What leaves it is its cheapest work, hot blocks that were counting
down again; what stays is decoding and finding blocks, which the larger ring makes worse: its blocks hold entries of
the block table (131,072) for longer, the other blocks replace one another more often (11.3 M decodes into an entry
that held another block against 7.8 M), and they lose twice the countdown progress.

**The compilers' work is not free on other cores.** Compiling every module twice (22 K more compiles, 254–260 s of
CPU on a fourth thread) makes the boot 9% slower (csc 21%, the builds 2–6%), with the same compiled code arriving at
the same time. Collections are not the cause (0.1–0.8 s of pauses a boot).

**A higher threshold is faster, up to four times the default.** At 2^19 a quarter of the modules are compiled (5.6 K),
the compilers work 63 s instead of 249 s, the ring evicts a quarter of the compiled blocks, and 3.0 G fewer
instructions run compiled (57% against 67%); the boot is 10% faster. The modules a lower threshold adds are the
ones that pay least, and each costs 12 ms of a compiler thread and 14 KB of native code that is new to the host's
caches. Past 2^19 the interpreter's extra work outweighs what is saved. Upstream found
the same shape with a slow host (jitcore.zig, `max_cost_shift`: 2^18 beat 2^17 by 7%, 2^19 was worse again) and lets
a host ask for it: a positive result N of `kw_host_jit_compile` multiplies the threshold by 2^(N−1), bounded at 2 in
0.3.0. Nunkernel returned 0 until this measurement and returns 2 since (`NUNKERNEL_JIT_COST=0` gives kwemu's own
threshold back): the kernel of the unkernel build it ships (kwemu b033dc7, its own nursery and table) then compiles
at 2^18:

| unkernel 0.3.0's kernel | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| The host returns 0 (threshold 2^17) | 2 | 20.0 s (18.5–22.8) | 53.3 s | 28.8 s | 90.4 s (84.7–96.1) | 88.0 s | 330 s (321–339) |
| The host returns 2 (2^18) | 2 | 19.4 s (17.9–21.3) | 50.2 s | 29.9 s | 87.6 s (82.6–92.6) | 86.5 s | 316 s (310–322) |
| Later the same day: returns 0 | 2 | 19.8 s (17.5–20.5) | 47.3 s | 28.3 s | 85.0 s (81.9–88.0) | 84.8 s | 310 s (302–318) |
| returns 2 | 2 | 18.8 s (16.7–19.9) | 45.5 s | 26.9 s | 77.6 s (75.5–79.6) | 77.3 s | 286 s (282–291) |
| kwemu b033dc7 built with 2^19, returns 0 | 2 | 18.2 s (16.9–20.1) | 45.7 s | 26.7 s | 80.2 s (79.5–80.9) | 79.9 s | 291 s (291–291) |

Returning 2 is faster in each of the four pairs (by 17, 11, 11 and 36 s: 6% over the boot, the builds 2–3% in the
first session and 9% in the second). 2^19 is no better than 2^18 with this kwemu's own nursery and table: upstream's
bound suits the kernel it ships, and the further 4% of 2^19 above belongs to the larger nursery and table.

A side effect to know: each module's assembly brings memory mappings of its own, and the process holds 53–55 K
mappings at its peak in the base, 65–79 K with 4,096 slots and 92 K with both settings. Linux allows 65,530 by default
(`vm.max_map_count`); past it the runtime ends the process ("Failed to create RW mapping for RX memory"). These boots
ran with the limit raised.

**What this says about the cache.** The larger ring is a small version of what a cache within a boot does: more of the
code that was compiled once stays compiled. It moved a third as much as the cache's 21–22% and cost time, so the first
reading of the previous section (three times the cost per instruction, a quarter of the emulated time) does not hold:
the cost of compiled code is not a constant, and the instructions that move are the interpreter's cheapest. A cache
that compiles the same code again sooner (a countdown kept per contents) runs into the compilers first, as the lower
threshold did. On this host the workload gains from less compiled code, not more: the whole JIT tier takes 11% off the
boot, and a quarter of its modules do better than all of them. What the cache would need in order to pay is what would
pay without it: less native code per guest instruction and a cheaper compile.

## What a module costs: the compilers' time and the modules' size

The calibration ends on "less native code per guest instruction and a cheaper compile". Where both come from was read
from what its base boot left (the perf samples of the 305 s boot, 21.4 K modules) and from one short boot of the shipped
kernel (hello and csc once, 450–470 modules).

**Compile time.** The compiler threads' 225 s of CPU, with the runtime's symbols (Microsoft's symbol server has them by
build id), by the function sampled (no call stacks, so a phase's helpers that several phases share are listed apart):

| Where the compiler threads run | CPU | |
|---|---|---|
| RyuJIT (`libclrjit.so`) | 180.3 s | 80% |
| – SSA and what works on it: value numbering, copy and assertion propagation, redundant branches, CSE, ranges, loops | 77 s | `optReachable` 8.7 s, `AddPhiArgsToSuccessors` 7.8 s, `optVnCopyProp` 7.1 s |
| – importing, morphing, the flow graph, locals, early liveness, tree walks | 54 s | |
| – register allocation and its liveness | 28 s | `doRegisterAllocation` 10.4 s |
| – lowering, code generation, emission | 21 s | |
| The runtime (`libcoreclr.so`) | 19.4 s | `JITInlineTrackingMap::AddInliningDontTakeLock` 6.6 s, the JIT's memory 2.7 s |
| Nunkernel's compiler, Wasm to IL | 8.9 s | Reading the Wasm 2.8 s; Reflection.Emit 0.7 s more |
| Host OS | 8.1 s | |
| libc (`malloc`, `memset`) | 5.5 s | |

The finalizer thread's 25.0 s are the unloading of the modules' assemblies, 1.2 ms a module: 18.7 s in the runtime
(`ExecutableAllocator::ReleaseWorker` 10.7 s) and 5.7 s in the host OS (unmapping and the TLB shootdowns that follow).

The JIT's time grows in proportion to the IL (the short boot, `NUNKERNEL_JIT_DUMP`, which writes each module and a
line of sizes and times): 0.55 ms per KB of IL for modules of 5 to 30 KB of IL and 0.67 ms above. The 22% of the
modules above 30 KB of IL take 59% of it. Smaller methods would not compile faster; less IL would. Wasm to IL takes
2.7 ms a module in the short boot, where the compiler's own code is still unoptimized, and 0.4 ms over a whole boot.

**Size.** By the JIT's own list (`DOTNET_JitDisasmSummary`), a module is 10.3 KB of Wasm, 15.8 KB of IL and 13.2 KB of
native code on average (median 7.7 KB of native code, a tenth above 35 KB, the largest 63 KB). The native code is 0.84
times the IL and 1.28 times the Wasm: the 110 bytes per guest instruction are about 85 bytes of Wasm to begin with,
and what Nunkernel's compiler and RyuJIT add to them is a quarter. A module has 5,100 to 5,500 Wasm instructions:
`i64.const` is a third of its bytes (1,070 a module, 3.5 bytes each), `local.get`, `local.set` and `local.tee`
another third, loads 9% (250 a module). Of its 139 `if`s, 129 have a body that does not fall through: it sets the
guest PC and a reason and ends in a `br` to the module's exit or to its dispatch loop (side exits, slow paths,
hand-backs, transfers to another block of the module). Those bodies are 40% of the module's bytes (34 bytes each; half
are 17 or less, a tenth above 76) and hold 53% of its constants and 7% of its loads.

RyuJIT already moves those bodies out of the way (`DOTNET_JitDisasm`, 111 modules of a boot that runs hello and
`dotnet --version`): the code a block runs straight through comes first, and what is only jumped to from far before
it starts 47% into the method on average. In the part before it, guards are a compare and a forward jump. A tenth of
a module's instructions read or write the stack frame (270 bytes on average, up to 984): values that found no
register. One to five calls are inlined per module (helpers of Nunkernel's runtime); each is recorded in the
runtime's map of inlinings, whose 6.6 s are 3% of the compile in the first half of the boot and in the second.

The runtime maps JIT-compiled code twice, once to write and once to execute (W^X); the release of a module's code
walks the list of all such blocks (`ExecutableAllocator::ReleaseWorker`). With `DOTNET_EnableWriteXorExecute=0` there
is no second mapping, but as many mappings (37–38 K at their peak at 2^18, with or without it) and no gain that
shows: the two boots' commands are within the default's range up to where the host slowed for ten minutes, a default
boot between them included (308 and 318 s, the default 282, 291 and 355 s).

**What follows.**

- How the IL is emitted is not where the compile's time goes: Reflection.Emit and Nunkernel's compiler are 4% of it.
  Four fifths are RyuJIT optimizing, in proportion to the IL, and the runtime offers a method full optimization or
  none (`AggressiveOptimization`, `NoOptimization`), nothing between.
- The compile is a smaller prize than it was. By the calibration's measure (250 s more of compiler CPU cost the guest
  9%), the compilers' work at 2^18 costs about 4% of the boot and at 2^19 2%.
- An assembly per module costs a thread of its own to unload (25 s) and the mappings above, which W^X does not
  explain: 37 K mappings for some 550 live modules and those waiting to be unloaded.
- Nunkernel's share of the code's size is small, and its layout is already the right one. The Wasm is kwemu's; two
  fifths of it are the bodies that leave a block's straight path, and they are out of that path in the native code.

## The repository's own kernel

Since these measurements the repository carries a kernel of its own build instead of the release's
(`kernel/unkernel.wasm`, built by `eng/build-kernel.sh`; `kernel/SOURCE.md`). It is upstream at a406e9d, three days
after 0.3.0 (the same patches to Linux; in kwemu above all the 16,384-entry data TLBs), with two patches to kwemu in
`kernel/patches/`:

- the nursery and the block table four times larger, with the member lists 32 bits wide (Trying changes in kwemu);
- a compile threshold of 2^18 instructions by default, which the host's answer 2 doubles to 2^19 (Calibrating the
  cache).

A third patch came after the measurements of this section (Large pages, and the interpreter's loop).

The base initramfs, the command line and the data disk template are the release's, so the release's distro images
go with it. The cost is memory: kwemu's state grows from 9 to 32 MiB of the kernel's static data, and the guest has
23 MiB less (`MemTotal` 223,480 kB instead of 247,032 kB at the default `--mem 256`).

The same boot script, two rounds interleaved, the host answering 2 in every row:

| Kernel | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| unkernel 0.3.0's (compiles at 2^18) | 2 | 18.4 s (16.6–21.0) | 47.8 s | 26.9 s | 76.7 s (76.7–76.7) | 81.1 s (79.0–83.2) | 291 s (290–292) |
| The repository's: a406e9d with the patches (2^19) | 2 | 18.2 s (15.2–19.7) | 43.3 s | 23.9 s | 68.7 s (67.6–69.8) | 67.9 s (64.5–71.2) | 262 s (253–272) |
| – with `norandmaps` | 2 | 16.7 s (15.0–20.4) | 41.9 s | 23.7 s | 72.1 s (69.2–75.1) | 75.0 s (70.5–79.4) | 266 s (255–278) |
| Upstream's main a day later (329c3e2) with the patches | 2 | 18.1 s (15.9–21.9) | 45.0 s | 23.2 s | 75.2 s (75.0–75.4) | 73.5 s (70.5–76.6) | 275 s (264–286) |
| – with `norandmaps` | 2 | 15.6 s (12.6–18.7) | 43.0 s | 24.7 s | 69.6 s (67.8–71.3) | 72.9 s (69.3–76.6) | 260 s (249–272) |
| unkernel 0.3.0's with `norandmaps` | 2 | 18.1 s (16.7–21.1) | 45.0 s | 25.6 s | 79.6 s (76.2–83.0) | 82.7 s (79.7–85.7) | 291 s (288–294) |

The repository's kernel takes a tenth off the boot (262 s against 291 s; each of its two boots is shorter than each
of the release's): the builds are 10% and 16% faster, `dotnet new` 9% and `restore` 11%; csc is within the range of
its runs. The committed file is that build again with the test change of the first patch, which alters only the
build number in its banner (the hash covers kwemu's test files); booted once through the default path, it took
265 s (csc 16.9 s, `new` 41.3 s, `restore` 24.8 s, the builds 72.6 s and 72.2 s). A second build of it from the same
sources gave the same file.

Two things were tried with it and left out.

**The guest's address-space randomisation.** Upstream turned it off in its base initramfs after 0.3.0 (7fc2d4e:
`/init` writes 0 to `kernel.randomize_va_space` unless `kw.aslr=1`), because kwemu finds decoded and compiled code
again by address: a process whose program and libraries map where an earlier one's did reuses its code. Upstream
measured 9% fewer main-thread cycles over its benchmark on V8 (37% fewer in a loop of shell processes, 17% in a C
build, within 2% for Node and Bun). The release's initramfs, which this kernel carries, leaves it on; the kernel
parameter `norandmaps` turns it off (`randomize_va_space` then reads 0 in the guest). On this workload nothing
holds: csc is faster in each of the three pairs (2–14%), but the builds are 2–10% slower with the release's kernel
and with the repository's, and faster only with upstream's main, which also moves the mmap area for this case
(7c927da); the boots are 291 against 291 s, 266 against 262 s and 260 against 275 s. It stayed on, as Linux has it,
until the kernel moved to the next release, whose initramfs turns it off (below).

**Upstream's main** (329c3e2: more FP, AdvSIMD, CRC32 and SHA3 forms translated inline, direct exits at SVC, code
marks dropped with their pages) is not faster here than a406e9d: 275 s against 262 s with randomisation, 260 s
against 266 s without, in overlapping ranges. The kernel is pinned to a406e9d, the commit the kwemu measurements
above were made on. The patches apply to both unchanged.

**Upstream's release 0.3.0-261207 (8a09fc1).** The kernel is built from it now, with the same release's base
initramfs, command line and data disk template, and the distro images are that release's (the Debian image is the
same file as before). Since a406e9d upstream moved Linux to 7.3.8, brings the other CPUs up after boot instead of
in `smp_init()` (the first time CPU 0 idles for 20 ms once init runs; `kw.smp=boot` as before), has the commits of
329c3e2 above, keeps a fork child's affinity in a cpuset, and its `/init` turns the guest's address-space
randomisation off (`kw.aslr=1` turns it on; Nunkernel's `--append` replaces the bundled command line, so
`--append "console=hvc0 rdinit=/init kw.aslr=1"`). The six patches apply as they are, and the sixth now also leaves
a group open across a CRC32 op translated inline, as across a vector op (Accesses that share a data-TLB lookup);
kwemu's unit tests pass in all six configurations (183 each). Against the kernel before it (a406e9d with the six
patches), the two in alternating order: eight pairs of the loop, awk, sort, md5 and gzip workloads took 5.3 ± 1.5%
less (gzip 12.5% and sort 8.7% less, the others within their noise), and three rounds of the SDK benchmark took
220.3 s (217–222) against 230.7 s (217–248): csc 14.0 s against 15.1 s, the commands 2–5% shorter, all within the
ranges. The randomisation is not where that comes from: with `kw.aslr=1` the eight pairs took 0.1 ± 2.3% longer,
and two rounds of the SDK benchmark 233.0 s (232–234) against 229.0 s (226–232).

## Large pages, and the interpreter's loop

Two changes on the host's side that do not depend on what the guest runs. Both came from the host's profile of the
boot above with the previous section's kernel: `kw_run` has 64.2% of the kernel thread's samples, the guest JIT's modules
23.2%, kwemu's check of a cached block against the guest's code (`Blocks.validate`) 4.8% and the decoder
`.La64.decode.exec` 1.5%.

**Large pages for the guest's memory.** The costliest instruction of `kw_run` is the load of a block-table entry's
PC, with 12.7% of the function's samples: the table has 7.3 MB with the first patch, and an entry is found by a
hash of the PC. The table is part of the guest's memory, like the decoded ops (22.5 MB), the software TLBs and the
guest's RAM. Nunkernel reserves that memory with `mmap` and commits it with `mprotect`, and Linux backs it with
4 KiB pages unless transparent huge pages are given to everything; this host, like most distributions, gives them
to memory that asks (`madvise` in `/sys/kernel/mm/transparent_hugepage/enabled`). A guarded memory now asks
(`madvise` with `MADV_HUGEPAGE`; `NUNKERNEL_HUGEPAGES=0` leaves it out). Four rounds, interleaved, the previous
section's kernel in both rows:

| Guest memory | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| 4 KiB pages (`NUNKERNEL_HUGEPAGES=0`) | 4 | 16.1 s (14.0–19.4) | 38.6 s | 22.5 s | 66.0 s (62.7–71.0) | 67.4 s (64.6–70.1) | 246 s (235–265) |
| Large pages asked for | 4 | 15.2 s (13.6–18.0) | 37.9 s | 21.2 s | 61.3 s (58.0–67.0) | 59.8 s (59.2–60.5) | 229 s (222–238) |

Every boot with large pages is shorter than the one with small pages before it (by 32, 18, 11 and 7 s): 7% over the
boot, 7% and 11% in the builds. (The host itself was faster than when the previous section's table was measured,
where the same kernel with small pages took 262 s; rows compare within a table.) The host process's peak memory in
this benchmark (`--mem 2048`) was 1,550 MiB in a boot with small pages and 1,536–1,597 MiB in eight with large ones,
so no difference shows; a boot that only runs `sleep 4` peaked at 172 MiB against 163 MiB, 80 MiB of it in large
pages.

**What the Wasm optimizer inlines.** unkernel lowers the kernel to a 32-bit memory with Binaryen
(`wasm-opt --memory64-lowering --table64-lowering -O2`), and Binaryen's `-O2` inlines every function that has one
caller, whatever its size. 71 of kwemu's functions (140,604 bytes of Wasm) end inside their callers that way, among
them all that Zig had kept out of the interpreter's loop: the block decoder (`Blocks.decode`, 9,927 bytes with 40
locals), the lookup's miss path, the nursery's reset, the choice and the installation of modules. That is how
`kw_run` comes to 36,361 bytes of Wasm with 80 locals, of which the loop over blocks (`tier.run`, 3,022 bytes, 22
locals) and the loop over ops (`runOps`, 13,362 bytes, 16 locals) are less than half, and to the native method of
Inside kwemu's interpreter (61,698 bytes with a frame of 2,920 bytes in that kernel). Binaryen's
`--no-inline=<pattern>` before `-O2` keeps functions apart; three ways were measured:

- All of kwemu's functions as Zig compiled them, the op loop and the call into compiled code (`jitcore.enter`)
  included: no gain (264 s (258–270) against 263 s (262–264), two rounds, small pages). The op loop's own code is
  far better then, but it is called once per block, with eight parameters and a result returned through memory, and
  a precompiled method that uses the memory starts by calling the helper for its statics' base.
- The cold functions apart, the op loop and `enter` still inlined (by a list of the 69 names): shorter in five of
  six pairs, by 10, 17 and 19 s and longer by 14 s with small pages, by 7 and 15 s with large ones.
- The same in the source, which is the third patch (`kernel/patches/0003`): `runOps` and `enter` are `inline` in
  Zig, and the lowering passes `--no-inline` for kwemu's functions (`.La64.*`, `.Lemu.*`).

With the patch the loop is `.La64.tier.run`: 16,454 bytes of Wasm with 39 locals, and 26,043 bytes of IL where
`kw_run` had 55,825 (`kw_run` itself is a wrapper its callers inline). Four rounds, interleaved, large pages in both
rows:

| Kernel | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| The first two patches | 4 | 14.5 s (13.1–15.9) | 36.0 s | 20.2 s | 57.8 s (56.3–59.3) | 59.4 s (57.4–62.5) | 220 s (218–222) |
| With the third | 4 | 14.8 s (12.3–18.5) | 34.9 s | 18.9 s | 57.0 s (55.9–58.5) | 57.2 s (55.5–58.6) | 215.5 s (212–220) |

That is 2% over the boot (10, 7 and 3 s shorter, 2 s longer), 6% in `restore` and 4% in the rebuild, with csc inside
its range: less than the large pages give, and close to what the host varies by. With the six pairs of the second
variant, eight of ten are shorter, by 7 s on average.

The committed kernel is the second row's file. Booted once through the default path, with large pages, it took
208 s (csc 14.1 s, `new` 30.8 s, `restore` 19.2 s, the builds 55.7 s and 57.5 s), the host process peaking at
1,549 MiB.

The smaller function also changes which code runs. CoreCLR recompiles hot precompiled methods at tier 1; for
`kw_run` that compile exceeds the JIT's limits, falls back to MinOpts and is discarded, so the interpreter stays
in the image's code (architecture.md, Huge functions: split for the JIT, whole for crossgen2). `.La64.tier.run` is within the
limits: in a profile of a boot with both changes, 53.8% of the kernel thread's samples are in its tier-1 code, 0.5%
in the instrumented code before that and 4.4% in the image's. Together with `Blocks.decode` (3.1%) and the lookup's
miss path (1.0%), now functions of their own, that is 62.8%, where `kw_run` had 64.2%; the modules have 23.8%,
`Blocks.validate` 5.1%, `decode.exec` 1.2%.
The boot under the profiler took 106,316 samples against 128,701: a fifth fewer in the interpreter and a seventh
fewer in the compiled modules, which read the guest's memory through the same pages.

## The exec TLB, dynamic PGO and the next block

Three more changes that do not depend on what the guest runs, again from the host's profile of the boot above. With
the previous section's kernel and large pages, `tier.run` has 58.7% of the kernel thread's samples, the modules
23.8%, `Blocks.validate` 5.1% and `Blocks.decode` 3.1%.

**kwemu's exec TLB.** `Blocks.validate` compares a cached block's instruction words with the guest's memory. kwemu
runs a block without that compare while the block's generation is the one its page's exec-TLB entry got when it was
filled; when the entry has been replaced since, the block takes the lookup's miss path and is compared. The exec TLB
has 256 sets of two entries (the data TLBs have 16,384 entries each). One boot each, with counters added to a
`-Dkwemu-stats` build for it:

| | 256 sets | 4,096 sets |
|---|---|---|
| Fills of the exec TLB | 17.6 M | 0.42 M |
| – that replace a valid entry | 17.4 M | 65 K |
| Flushes of all TLBs | 1,822 | 1,828 |
| Lookups on the miss path | 158.3 M | 16.4 M |
| – a block compared with memory and kept | 145.1 M | 3.3 M |
| – a decode | 13.2 M | 13.1 M |

99% of the fills replace an entry that is in use: a build runs code from more pages than 512 entries hold, and the
switches between address spaces, which flush everything, are few. The fourth patch (`kernel/patches/0004`) gives the
exec TLB 4,096 sets. Its table has 256 KiB then, and kwemu walked the whole table in four places (the flush of
everything, the retirement of all generations, the guest's `IC IVAU` for a page that holds decoded code, and a code
page's mark given up); the patch logs the sets in use, as upstream does for the data TLBs, and the walks visit the
logged sets. A JIT in the guest flushes new code line by line, so a page's entries are not searched again while no
block has been compared since they were retired: the walks had 0.7% and 1.1% of the kernel thread's samples in two
profiles without that, and 0.5% in one with it. The table and the log take 248 KiB from the nursery.

**Dynamic PGO in the host.** Since the third patch the interpreter's loop runs from tier-1 code, so how the runtime
gets there counts. With dynamic PGO, the default, a hot precompiled method is compiled again with instrumentation
and then once more. For `tier.run` the JIT reports that last compile as "optimized using Synthesized PGO"
(`DOTNET_JitDisasm`): 24,445 bytes of code, after 34,366 instrumented. Without dynamic PGO (`DOTNET_TieredPGO=0`)
there is one compile, "No PGO data", of 22,029 bytes. One boot each under the profiler, with 4,096 sets:

| Samples of the kernel thread | Dynamic PGO | Without |
|---|---|---|
| All | 102,975 | 95,853 |
| `tier.run`, the image's code | 2.9 K | 4.6 K |
| `tier.run`, tier-1 code | 60.7 K | 56.4 K |
| `tier.run`, instrumented code | 1.1 K | – |
| The runtime and the dynamic loader (`libcoreclr.so`, `ld-linux`) | 2.2 K | 0.1 K |
| Compiled modules | 24.7 K | 23.3 K |

The loop's code is 7% slower with the synthesized profile, and the instrumented phase costs the thread 3%. The
image's code runs the loop for the first 9 s and 14 s of these boots: the runtime pauses tiering while methods are
still being called for the first time (its `TieredCompilationPause` event), which a kernel that boots and starts its
first processes keeps doing. Nothing is lost there, the image's code is as fast as the tier-1 code without a
profile: in the boot without dynamic PGO the first csc ran on it but for its last second and took 12.0 s of user
time, the second and third, on tier-1 code, 11.8 s and 12.6 s (in the profiled boot of the next point 11.0 s, all
of it on the image's code, against 11.2 s and 11.2 s). With dynamic PGO they took 16.5 s, 13.3 s and 13.3 s, the
first with the instrumented phase in it.

Three rounds, interleaved, of the previous section's kernel and one with 4,096 sets (without the fourth patch's last
point), each with dynamic PGO and without:

| Kernel | Dynamic PGO | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|---|
| The first three patches | on | 3 | 16.1 s | 36.2 s | 19.9 s | 59.9 s | 61.3 s | 228.7 s (216–245) |
| 4,096 sets | on | 3 | 14.0 s | 34.1 s | 19.7 s | 56.6 s | 56.1 s | 211.3 s (204–219) |
| The first three patches | off | 3 | 13.7 s | 35.6 s | 19.5 s | 56.7 s | 57.8 s | 213.7 s (207–225) |
| 4,096 sets | off | 3 | 12.7 s | 31.3 s | 18.6 s | 52.7 s | 53.8 s | 198.0 s (193–203) |

The larger exec TLB makes every boot shorter than its neighbour: by 26, 12 and 14 s with dynamic PGO, by 16, 9 and
22 s without (7%). Without dynamic PGO the boots are 36, 9 and 0 s shorter with the old kernel and 26, 6 and 8 s
with the new one (6%); both together, 52, 18 and 22 s (13%). The host process's peak memory does not differ (1,534 to
1,581 MiB over the twelve boots).

`Nunkernel.Cli` and the Windows app are now built without dynamic PGO (`<TieredPGO>false</TieredPGO>` in their
projects). It is a setting of the process, so a host of its own sets it in its own project;
`DOTNET_TieredPGO=1` in the environment turns it on again. An earlier comparison found no difference that held
(architecture.md): the interpreter ran from the image's code then, which dynamic PGO does not touch. Short
workloads in the base shell, where the guest's code is mostly compiled, lose nothing: a shell loop, awk, sort, md5sum
and gzip (those of architecture.md's table with three times the work, each twice per boot; four boots each way,
interleaved, with the kernel of all five patches) take 40.7 s (39.6–41.6) together without dynamic PGO and 42.1 s
(41.6–43.0) with it; awk is 8–9% faster without (10.1 s and 9.7 s against 11.0 s and 10.7 s), the others are
within their ranges.

**The lookup of the next block.** The JIT's listing of the loop's tier-1 code, with the profile's samples at each
instruction (no dynamic PGO, 4,096 sets): the dispatch of an op has 20% of the loop's samples, the handler of
`LDR X` 10%, and the lookup of the next block 17.5%, of which 11.5% are on the two instructions after the first read
of the block table's entry. The table has 7.3 MB, an entry is found by a hash of the pc, and the boot interprets
1.8 G blocks of 16 instructions on average, most of them a few times each. With the fifth patch
(`kernel/patches/0005`) a block notes which block ran after it, and when it runs again the loop reads that block's
table entry and first op before the block's own ops run. Wasm has no prefetch, so these are loads whose values are
dropped. A table entry is 64 bytes for it, on a line of the host's cache; the megabyte comes from the nursery. Three
rounds, interleaved, both kernels without dynamic PGO:

| Kernel | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| With the fourth patch | 3 | 12.7 s (11.7–13.9) | 32.5 s | 18.2 s | 51.7 s (51.2–52.2) | 51.7 s (49.9–53.3) | 195.3 s (192–201) |
| With the fifth | 3 | 11.5 s (10.6–12.1) | 29.8 s | 17.1 s | 48.3 s (47.9–48.7) | 51.1 s (49.5–53.4) | 183.7 s (181–187) |

Each boot is shorter than the one before it, by 9, 6 and 20 s (6%). In a profile the kernel thread has 89,799
samples where it had 95,853, the loop 52.1 K where it had 56.4 K. The two instructions after the lookup's read have
3.6% of the loop's samples, and the instructions after the reads ahead 12.9%: the wait has moved there, where the
processor has the block's own ops to go on with. Compiling a dropped load to a prefetch instruction (`prefetcht0`,
tried in Nunkernel's compiler for guarded memories) changed nothing, 190.7 s (183–195) against 190.0 s (188–194) in
three rounds, and is not in.

The kernel committed at this point has these five patches. Three rounds, interleaved, of the previous section's
state (its kernel, with dynamic PGO) and the repository with them, through the default path:

| State | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| The first three patches, dynamic PGO | 3 | 14.7 s (12.8–17.1) | 34.7 s | 19.9 s | 57.6 s (56.0–60.6) | 57.7 s (55.7–60.9) | 217.0 s (210–225) |
| The five patches, no dynamic PGO | 3 | 11.7 s (11.0–12.4) | 29.8 s | 16.8 s | 49.1 s (45.9–51.0) | 49.2 s (46.2–52.6) | 182.7 s (175–188) |

Every boot is shorter than the one before it, by 41, 25 and 37 s: 16% over the boot, 20% in csc and 15% in the
builds. The host process peaks at 1,552–1,565 MiB, against 1,550–1,570 MiB.

## Attempts that are not in

Eleven more attempts, on the kernel of the five patches after `main` was merged (SIMD in the guest JIT, the
kernel's huge functions split, the SMP kernel; the boot takes what it took, 183.3 s (180–188) in the first table
below): reads two blocks ahead, a larger block table, two CPUs, what two CPUs could share, a dispatch per handler,
dispatch by tail calls, the previous block's note as the lookup, the truncation of addresses, what a module's code
that does not run costs, address bases only where they are used often, and values of which only the lower half is
read (the last two with sixteen modules in an assembly; Modules that share an assembly). None of them is in. Eight
made neither a boot nor the interpreter nor the guest JIT's code faster by more than the runs differ among
themselves; addresses that are not truncated are 6% of a boot that cannot be had safely; and two are measurements
that spared a change. What the second CPU costs the SDK's commands turned out to be the guest's own: .NET's tiered
compilation (What the guest adds on a second CPU).

**Reading two blocks ahead.** After the fifth patch the wait for a table entry sits on the reads ahead (12.9% of
the loop's samples). A read issued one block ahead has the time of one block to arrive: the loop's 52.1 K samples at
499 Hz are 104 s for 1.8 G blocks, 58 ns each. So `chain` was given a second step: it reads the note of the block
it expects next (the block that ran after that one the last time), and then that block's table entry, the first way
of its set and its first op. And for the processor not to wait for such reads at all, Nunkernel's compiler was made,
for the test, to compile a load whose value is dropped to `prefetcht0` on a guarded memory (581 loads of that
kernel, 6 of them in the loop). Three rounds, interleaved:

| Kernel | Dropped loads | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|---|
| The five patches | loads | 3 | 11.7 s (10.8–14.4) | 28.4 s | 17.4 s | 48.2 s | 51.3 s | 183.3 s (180–188) |
| Two blocks ahead | loads | 3 | 11.7 s (10.8–12.5) | 29.2 s | 16.5 s | 49.2 s | 48.9 s | 182.0 s (176–187) |
| Two blocks ahead | `prefetcht0` | 3 | 11.9 s (11.3–12.6) | 30.7 s | 16.4 s | 47.8 s | 48.5 s | 182.0 s (177–186) |
| The five patches | `prefetcht0` | 3 | 11.6 s (10.9–12.5) | 29.0 s | 16.2 s | 47.8 s | 49.2 s | 180.0 s (179–182) |

A profile of the third row shows where the second step stops: the instructions after the reads ahead have 5.9% of
the loop's samples where they had 12.9%, and 4.0% of those are after the read of the expected block's note. That
read needs the expected block's entry, so where a run of blocks is new to the cache each entry is waited for in
turn, as before. The two instructions after the lookup's own read have 4.0% (3.6%). The loop has 49.3 K of the
kernel thread's 88.4 K samples where it had 52.1 K of 89.8 K, which would be 6 s of a boot; the boots say 1 s, with
up to 11 s between the shortest and the longest of a row, and the prefetch instruction alone, which had changed
nothing when it was tried with the fifth patch, does no worse than both together. A note of the block two ahead in
the entry itself would spare the dependent read, but the entry's 64 bytes are full.

**A larger block table.** Of the 12 to 13 M decodes of a boot, 7 M replace another block in the table (most of the
rest decode a block again whose ops a nursery reset discarded). Kernels with the table's 65,536 sets, with twice
and with four times as many (`KW_CPU_SIZE` 41 and 57 MiB instead of 32, the nursery as it is), built with
`-Dkwemu-stats`, one boot each:

| | 65,536 sets | 131,072 sets | 262,144 sets |
|---|---|---|---|
| Decodes | 12.3 M | 9.4 M | 8.0 M |
| – into a way that held another block | 7.0 M | 4.3 M | 2.9 M |
| – of a block whose ops a nursery reset discarded | 5.2 M | 4.8 M | 4.6 M |
| Nursery resets | 227 | 176 | 149 |
| Blocks compiled | 673 K | 545 K | 464 K |
| Instructions run from compiled code | 55.9% | 57.4% | 58.6% |
| Blocks interpreted | 1.78 G | 1.74 G | 1.69 G |

What the table lacks is entries: twice the sets take away 38% of the replacements and a fifth of the compiled
blocks.
Four rounds, interleaved, of the same three kernels without the counters:

| Sets | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| 65,536 | 4 | 11.6 s (10.8–12.4) | 30.4 s | 17.4 s | 49.0 s | 51.1 s | 186.0 s (175–198) |
| 131,072 | 4 | 12.3 s (10.9–14.8) | 30.3 s | 17.2 s | 50.1 s | 49.1 s | 186.5 s (169–201) |
| 262,144 | 4 | 11.5 s (10.7–13.1) | 30.2 s | 17.1 s | 48.7 s | 50.8 s | 184.5 s (173–194) |

Nothing. A decode is cheap by now: `Blocks.decode` had 3.1% of the kernel thread's samples for 13 M decodes, so 3
or 4 M fewer are 1% at most, and the compiles that are saved run on other threads. (With the counters in, which a
decode pays for, the three boots took 226, 217 and 215 s.) More ways in a table of the same size, which kwemu's
JIT would have to follow in the lookup it emits, were not built: they add no entries.

**Two CPUs.** `main` runs the SMP kernel on several CPUs (architecture.md, Several CPUs, measured there with
upstream's kernels). The same benchmark with the repository's kernels, precompiled, two rounds, interleaved, on the
4-core host:

| CPUs | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot | Host's peak memory |
|---|---|---|---|---|---|---|---|---|
| 1 | 2 | 11.5 s (11.1–11.8) | 28.5 s | 16.8 s | 47.4 s | 48.2 s | 178.5 s (178–179) | 1,564–1,586 MiB |
| 2 | 2 | 12.5 s (11.7–14.3) | 30.9 s | 19.0 s | 52.7 s | 53.2 s | 196.5 s (196–197) | 1,731–1,741 MiB |

Every step is slower on two CPUs, the boot by 10%. The SDK's commands are what architecture.md found the SMP
kernel to cost: programs that start, JIT-compile and stop, while each CPU's kwemu decodes and compiles what it runs
for itself. (That is not where the loss comes from: the next two parts.)

**What two CPUs could share.** Each CPU's kwemu decodes and compiles for itself, and architecture.md puts the cost
of a second CPU for programs like these there. A store of decoded blocks and compiled modules for all CPUs is a large
change to kwemu and to the host (below), so what it could yield was measured first. A kernel with counters
(`-Dkwemu-stats`; `NUNKERNEL_KWSTATS=1` prints every CPU's) looks, at each decode and at each pass through a block
that is still counting towards its compile, whether the other CPU's block table holds the same block (the same pc
and the same host address of its page) and whether it is compiled there. One boot of the benchmark each:

| | 1 CPU | 2 CPUs | 2 CPUs, the guest's .NET told of one | 2 CPUs, compiling sooner what the other has compiled |
|---|---|---|---|---|
| Guest instructions | 31.6 G | 42.5 G (13.3 + 29.2) | 31.6 G (3.8 + 27.8) | 43.0 G (13.6 + 29.4) |
| – run from compiled code | 55.9% | 49.4% | 51.7% | 52.9% |
| Decodes | 12.3 M | 24.0 M | 14.4 M | 24.5 M |
| – of a block the other CPU held | | 12.8 M | 5.3 M | 11.8 M |
| Modules compiled | 5,530 | 7,723 | 5,316 | 14,673 |
| Instructions interpreted in a block the other CPU had compiled | | 2.4 G | 1.3 G | 1.2 G |

On two CPUs the guest runs a third more instructions for the same commands, and that is the guest's doing, not
kwemu's: with `DOTNET_PROCESSOR_COUNT=1` in the guest (the number of processors the runtime takes itself to have,
and what `Environment.ProcessorCount` reports) two CPUs run the instructions of one, seven eighths of them on one
CPU. Without the counters, two rounds, interleaved: the boot takes 187.0 s (187–187) on one CPU, 191.5 s (187–196)
on two (2% more in these rounds, 10% in those above) and 180.5 s (177–184) on two with the guest's .NET told of one
(`build` 49.8, 49.6 and 46.1 s). What this workload loses on a second CPU is work the guest adds when it sees two
processors (the next part), and without it two CPUs take what one takes.

What a shared store could take over is the last row. Of the 21.2 G instructions the two CPUs interpreted in blocks
that were counting, 2.4 G (11%: 19% of one CPU's and 8% of the other's) ran while the other CPU had the block
compiled; another two thirds ran in blocks the other CPU had decoded and not compiled, which the store does not
change. At the 2.5 ns that compiled code gains on an interpreted instruction when the decode is not spared (What a
cache of translated code would take; a block is still decoded here) 2.4 G instructions are 6 s of the two kernel
threads, and at the 9.4 ns between the averages of the two (13.6 and 4.2 ns) 23 s: 3% of a boot of 197 s if all of
it fell where the boot waits, 12% at the very most, before what the store itself costs. Of the decodes half repeat a
block the other CPU holds, and 12.8 M decodes are 3% of one kernel thread's time (A larger block table).

Compiling sooner is the cheap form of the same thing, and it loses. In the last column a block that the other CPU
has compiled starts counting at an eighth of the threshold (a build option of kwemu, for the test): 3.5 points more
of the instructions run from compiled code, for twice the compiles. Without the counters, three rounds on two CPUs,
interleaved, the boot takes 206.0 s (198–213) against 198.0 s (195–202) and `build` 58.1 s against 52.8 s. Upstream
found as much with a heat table keyed by host address (a64/performance.md, Rejected designs: more compiled, twice the
compiles, the time equal at best), and a larger ring did the same on one CPU (Calibrating the cache): on this host
more compiled code is not a faster boot.

So the store was not built. It needs three things, and each has its price on every CPU. kwemu's region modules belong
to the CPU that compiled them: each member's position in that CPU's block table and its op number are constants in the
code, which checks them on entry, and a shared module would read them from a list per CPU. The store, live modules by
pc and contents, would lie in the kernel's shared data and be searched at each decode, and a module could be freed only
when no CPU holds it. And the host's native code of a module belongs to one CPU's copy of the kernel: it reads that
copy's function table and memory bounds from static fields, which shared code would have to find per thread.

**What the guest adds on a second CPU.** A sampler in the guest (a shell loop that every 2 s reads each task's name
and CPU time from `/proc/<pid>/task/*/stat`) says whose the third more instructions are. One boot each, two for the
first two columns; the guest's CPU time in the SDK's processes by the last sample of each thread:

| | 1 CPU | 2 CPUs | 2 CPUs, `-m:1` | 2 CPUs, .NET told of one | 2 CPUs, tiering delay 1 s | 1 CPU, tiering delay 100 ms |
|---|---|---|---|---|---|---|
| CPU time of the `dotnet` and `csc` processes | 168–171 s | 250–253 s | 246 s | 175 s | 177 s | 273 s |
| – of their threads `.NET Tiered Compilation Worker` | 0.2–0.3 s | 66–68 s | 66 s | 0.3 s | 0.3 s | 79 s |
| – – in the two `dotnet build` processes | 0.2–0.3 s | 61 s | 60 s | 0.3 s | 0.3 s | 71 s |
| `build`, elapsed | 50–52 s | 51 s | 49 s | 43 s | 45 s | 92 s |
| Whole boot | 185–194 s | 194–199 s | 193 s | 181 s | 182 s | 294 s |

It is .NET's tiered compilation. The runtime compiles a method quickly at first and, when it has been called 30
times, again with optimizations on a background thread. While a program starts it holds this back, and resumes when
no method has been called for the first time for a short while (Microsoft Learn, .NET runtime tiered compilation
events, TieredCompilationPause): 100 ms, and ten times that on a single processor (`TC_CallCountingDelayMs` and
`TC_DelaySingleProcMultiplier` in the runtime's `clrconfigvalues.h`; Microsoft Learn names neither). A guest whose
code runs many times slower than on the machines those 100 ms were chosen for passes 100 ms without a new method long
before a command has started up, and the worker then compiles again what the command has just run: 30 s in each
`dotnet build`, whose other threads take 17–18 s. MSBuild's nodes are not it (`-m:1`). In a process that ends the
optimized code does not pay for itself: no other thread takes less CPU time for it, the compilers that the builds
start, which share the two CPUs with the workers, take 72 s against 65 s, and kwemu compiles 7,723 modules of guest
code where it compiles 4,803 without the workers.

With the delay at 1 s on two CPUs (`DOTNET_TC_CallCountingDelayMs=3E8` in the guest's environment; the value is
hexadecimal) the worker does nothing and the guest runs 32.0 G instructions instead of 42.5 G. Two rounds without the
sampler, interleaved: 184.5 s (184–185), against 194.5 s (192–197) on two CPUs as they are and 182.0 s (182–182) on
one. A second CPU then costs this workload nothing, and gives it nothing: it has little to run in parallel. On one
CPU the runtime's own rule keeps the worker away, and that rule is worth a third of the boot: with the multiplier at
1 the boot takes 294 s against 194 s.

Nothing here is Nunkernel's or kwemu's to change: the clock is right and the guest is slow. A guest clock that runs
slower would move every such threshold at once, and was tried: with the monotonic clock ten times slower (for the
test, the host divided its reading and multiplied the kernel's waits) the boot takes 175–183 s on two CPUs against
194–199 s, which is what the delay gives, and 182 s on one against 185–194 s. But every sleep and timeout in the
guest then takes ten times as long (`dotnet new` idles 5 s more), and the guest's time falls behind the host's, whose
timestamps it sees on every mounted file. That is not in. What is left is the guest's setting, for .NET on several
CPUs.

**A dispatch per handler.** The dispatch of an op, 16% of the loop's samples, is one indirect jump for all ops:
kwemu's `runOps` is a loop around a `br_table` of 89 targets, and Wasm's structured control flow leaves it no other
form (upstream tried a threaded `switch`, which becomes a `br_table` per handler in a loop seven times larger, and
found it much slower; kwemu.md, Rejected designs). CIL has no such limit. For the test, Nunkernel's compiler
recognized the shape, a loop whose head is blocks and plain instructions up to a `br_table`, with a block that the
handlers leave through, followed by plain instructions and the `br` back to the loop, and at each of the 79 `br`s by
which a handler continues it compiled the instructions that advance to the next op, the head's that fetch it and a
`switch` of its own to the table's labels. The loop's IL grows from 26 KB to 59 KB, still within the JIT's limits, and
its tier-1 code from 23,471 to 95,984 bytes, 920 a copy. The JIT's register allocator does not keep the handlers' live
values in the same registers at every copy, so behind a copy's jump three of four targets are a block of its own that
moves them and jumps on to the handler (5,178 such blocks): a copy saves the jump to the shared dispatch and adds one.
Interpreting only (`--no-jit`: a shell loop, awk, sort, md5sum and gzip in the base shell, twice per boot, the kernel
precompiled; three rounds, interleaved) the workloads take 130.3 s (129.5–132.3) where they took 127.5 s
(127.1–127.7): 2% slower, the shell loop 5%. With 10 and with 30 copies, in two rounds, 134.6 s and 132.2 s against
133.0 s (132.0–134.0).

**Dispatch by tail calls.** The other form that gives every handler a jump of its own is one upstream rejected under
V8 (a `return_call_indirect` chain, about 2x slower; kwemu.md, Rejected designs): every op kind is a function of the
five values the ops share (the op's first word, its address, the registers, the CPU and the block's fall-through),
and an op that continues fetches the next op's word and enters the function of its kind by a tail call. Under RyuJIT
the five arrive in the same argument registers at every handler, which is what the copies of the dispatch lacked.
kwemu was built with it as an option, in two forms: the function is taken from a table of 256 by the op's first byte
(81 `return_call_indirect`), or a `switch` over the kind has direct tail calls for arms (a `br_table` in each
function, 6,645 `return_call`). The Wasm tail-call feature goes through wasm-ld and Binaryen's lowering as the build
has them, Nunkernel compiles both instructions already (the guest JIT's modules enter one another by them: `tail.`
before a `calli` or a `call`), crossgen2 precompiles the functions and they reach tier 1; kwemu's unit tests pass
with both forms. Interpreting only (the workloads and rounds of the dispatch per handler), with the table the
workloads take 150.2 s (148.9–150.6) against 130.6 s (130.6–132.6): 15% slower, each of them by 9–16%. In three more
rounds, during which the host's speed moved by an eighth, the table is 12–17% slower round by round and the direct
calls 18–27% (152.8 s and 140.9 s against 125.9 s).

The JIT's listing of the tier-1 code shows what a tail call is here. The registers are as hoped and the functions
small (the 70 that reach tier 1 are 19.7 KB together, the loop is 23.5 KB), but a tail call through Wasm's table is
not a jump. The function of `nop`, which does nothing else, is 20 instructions: the frame pointer pushed and popped,
the memory's base (a static field, which the loop holds in a register), the next op's word, the function's index
from kwemu's table, the function table's address (another static field), the index against the table's length, the
entry's type against the callee's, the entry point, the jump. And the entry point is what `ldftn` gives, a stub that
jumps through a slot to the method's current code (`jmp [rip+…]` at an address that is the same before and after the
method reaches tier 1, as a program of a few lines shows). That is seven loads, two compares and two indirect jumps
per op. The loop's dispatch is as many instructions (19, and the jump from the handler's end) with two loads besides
a spilled copy of the op's address, one compare, and a direct and an indirect jump. With direct calls LLVM makes each
function a loop for runs of its own kind and puts the ops that end a block into the arms: a function is 2.3 KB (67
of them 153 KB), keeps three registers besides the frame pointer and restores them in each arm before the jump
through the callee's slot. What a jump per handler may gain in prediction, which this host has no counters for, is
less than either form adds.

**The previous block's note as the lookup.** Since the fifth patch a block notes which entry of the table ran after
it, for the reads ahead; the lookup still hashes the pc. The note can answer the lookup: an entry that holds the pc
under a generation of the pc's exec-TLB set is the block the lookup finds (a block is only in the set of its pc), so
`run` compared the noted entry first and looked up the others as before. Counted in a boot (a stats build), the note
answers 83.0% of the 1.84 G lookups, half of those in the second way of their set, where it also saves the first
way's compare; in 16.9% it names a block of another pc and in 0.1% one whose generation is retired. It saves no
time. The boot takes 192.3 s (190–194) against 192.7 s (190–198) in three rounds, interleaved, csc 12.2 s against
12.1 s and the builds 51.8 s and 51.4 s against 51.6 s and 51.6 s; interpreting only, the workloads of the dispatch
per handler take 139.5 s (133.8–146.3) against 136.5 s (134.4–141.3), round by round 3.5% and 2.2% more and 0.4%
less. The loop's tier-1 code shows what there was to save: a lookup that hits the first way is 26 instructions, the
two generations and the entry's pc and generation compared, and the hash is four of them, on registers. With the note
it is 24, and where the hash was are the previous block's address read from the frame, its note read from the table,
and the entry's address stored to the frame and read back for each compare (the loop has no register left for it);
the sixth of the lookups the note does not answer run both. What the lookup cost was the wait for the entry, which
the reads ahead took away; what is left of it is as short with the hash as without.

**The truncation of addresses.** The kernel's pointers are 64-bit values and its memory is 32-bit (Binaryen lowers
it), so the address of every load and store is an `i32.wrap_i64`: 360,214 of the kernel's 379,688 wraps, 95%, are
that. In the compiled code a wrap of a sum is a 32-bit add and costs nothing, and a wrap of a value that is in a
register is a `mov` of its lower half to a register: 414 of the 5,476 instructions of the loop's tier-1 code, 8%,
one for every second of its 763 accesses to the kernel's memory.

What they cost was measured by leaving them out, in a build for the test only: an address keeps its upper half, so
one past 4 GiB would reach outside the memory's reservation, and that build cannot ship. The image is 0.92 MB
smaller (27.36 MB), and the loop has 4,801 instructions, 88 moves between 32-bit registers where it had 502, 634
loads from and stores to the frame where it had 762, and a frame of 984 bytes where it had 1,224: a truncated
address is one more value in a register. Interpreting only, the workloads of the dispatch per handler take 136.6 s (131.9–137.3) against 142.0 s
(136.5–145.7) in three rounds, interleaved, and 126.9 s (126.7–127.1) against 130.9 s (129.8–130.9) in three more
on a quieter host: 2.2% to 6.2% less in a round, 3% in the quiet ones. The SDK benchmark's boot takes 180.0 s
(175–185) against 192.0 s (190–195), round by round 10%, 2.6% and 5.8% less, csc 11.6 s against 12.2 s, `new`
29.1 s against 31.5 s, `restore` 16.8 s against 17.8 s and the builds 47.5 s and 47.0 s against 49.2 s and 49.3 s.
So the truncations cost 3% of the interpreter's time and about 6% of a boot, which is what keeping a kernel of
64-bit pointers inside its memory costs here.

Three ways to truncate less often without leaving anything out, each interpreting only:

| | Accesses it covers | Rounds | The workloads together | Round by round |
|---|---|---|---|---|
| A truncated copy of a local, made at each assignment, for the 12,008 locals that are the address of more accesses than they have assignments (20,727 assignments) | 98,633 | 3 | 134.1 s (133.2–134.6) against 130.9 s (129.8–130.9) | 2.6%, 2.8%, 2.4% more |
| The same for the 4,223 locals with four more accesses than assignments (8,571 assignments) | 74,391 | 3 | 134.6 s (134.0–135.7) against 136.3 s (133.6–141.5) | 0.7% more, 4.1% and 1.7% less |
| An address base for a parameter that is never assigned, as the guest JIT's modules have it | 28,348 | 3 | 131.8 s (130.9–136.6) against the same 136.3 s | 2.0% and 6.9% less, 0.2% more |
| | | 5 | 136.1 s (133.6–136.6) against 134.0 s (132.3–137.8) | 1.7% more, 0.5% and 0.9% less, 0.2% and 1.5% more |

Of the kernel's wraps before an access, 169,983 wrap a local that is read there, and a copy at each assignment
covers three fifths of those. It makes the loop slower in every round: its tier-1 code has 65 fewer of the `mov`s
and 122 more loads from and stores to the frame (884), because a copy is a second value to keep for a local whose
own value is still used, and the loop has no register for it. The second and third rows are from a session in
which the unchanged build's runs were 8 s apart; the five rounds that followed for the third show nothing, and the
second was left at that. Loads from and stores to the frame are 14% of the loop's instructions as it is; what was
tried against that earlier is in architecture.md.

**A module's code that does not run.** Two fifths of a module's Wasm are the bodies that leave a block's straight
path (What a module costs), and kwemu could share them among a module's blocks, at the price of a change where a
guest's faults and hand-backs have to be exact. What there is to gain was measured the other way round first: every
module got methods of its own that are never called (stores, one after another), 40% and 100% of the size of its
code (108% in a short run's list of the JIT: 1.19 MB beside the 1.10 MB of 133 modules), compiled before the
module's own code into the same assembly, so that they lie between one module's code and the next. Three rounds,
interleaved:

| Code that never runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot | The compile of a module | The process's memory at its peak |
|---|---|---|---|---|---|---|---|---|
| None | 12.8 s (11.7–13.6) | 33.4 s | 19.2 s | 52.8 s | 53.6 s | 204.3 s (191–216) | 12.2 ms (11.6–12.7) | 1,333–1,336 MiB |
| 40% | 12.4 s (11.2–14.0) | 32.6 s | 18.1 s | 54.7 s | 52.3 s | 200.7 s (195–211) | 13.5 ms (13.3–13.7) | 1,360–1,367 MiB |
| 100% | 13.1 s (12.1–14.1) | 31.9 s | 18.7 s | 49.1 s | 51.5 s | 195.7 s (190–201) | 14.8 ms (14.1–15.3) | 1,376–1,415 MiB |

The host was uneven (the boots of a round: 216, 211 and 190 s, 191, 195 and 196 s, 206, 196 and 201 s), and no row
is slower than the one above it. As much code again beside every module costs a fifth more compile and 40 to 80 MiB
and nothing where the guest runs: the bodies off a block's path were out of the way already. Sharing them would
save a part of the compile, which is 60–65 s of the compiler threads in a boot (5.1–5.3 K modules) and 2% of the
boot by the calibration's measure. That is not worth the change to kwemu's translator, and it was not made.

**Address bases only where they are used often.** A module's function turns a parameter that holds an address (`x`,
the register file; `cpu`; `irqp`) into an address base once, at its entry, when it has two accesses through it or
more, and the base then holds a register or a place in the frame for the whole method (architecture.md, Next steps).
Of the 316,051 loads and stores in the 1,335 functions of a run's modules, 77,135 go through `x`'s base, 48,062
through `cpu`'s (94% of them inside an `if`: the data-TLB lookups and the paths that leave) and 14,890 through
`irqp`'s, which 1,287 functions make for about twelve accesses each. A test build forms `cpu`'s base, `irqp`'s or both
at each access instead. Six rounds of two passes of the loop, awk, sort, md5 and gzip workloads (architecture.md) took
0.6% longer without `cpu`'s base, 0.2% without `irqp`'s and 0.7% without both, with a standard deviation of 4 among
the rounds. Without both, the native code of a module has 0.7% more instructions, a frame of 116 bytes instead of 141,
and 28.3 loads from and 25.3 stores to the frame in 1,000 instructions instead of 33.9 and 29.7. Forty pairs of one
pass, the two builds in alternating order, then took 18.99 s against 19.03 s (0.03% less, standard error 0.84): the
loop 0.6% and sort 2.6% less, md5 3.0% and gzip 4.2% more, none of them twice its standard error. The registers that
the two bases leave go to values that gain no more than the bases cost at their accesses, as when the parameters were
copied to the frame (architecture.md), and less of either.

**Values of which only the lower half is read.** A 64-bit local every read of which is truncated could be truncated
once, where it is assigned. The kernel's functions read 75,855 of their i64 locals in 588,981 places; 179,899 of
those reads are truncated at once, and 169,983 of them are the address of an access. Every read is truncated at
once for 10,917 locals (21,923 reads, 20,772 of them addresses, 13,103 assignments), and only the lower half is
read, following a value through sums, shifts to the left, masks and copies to other locals, for 17,443 (46,181
reads, 26,902 addresses, 24,061 assignments): a sixth of the addresses. A 32-bit local would not do: RyuJIT extends
it to an address at each access with the `mov` that truncates there now. A truncated copy in a 64-bit local saves a
`mov` at each address read and costs one at each assignment, and the locals with more address reads than
assignments are 3,665, with 15,677 address reads and 4,679 assignments, a tenth of the addresses; in the
interpreter's loop they are 5 of 39 locals, with 27 of its 413 address reads and 13 assignments. That is the copy
of The truncation of addresses again, for fewer locals, where it made the loop slower for more of them. It was not
built.

## Modules that share an assembly

What a module costs left one item that was Nunkernel's own choice: every module of the guest JIT was a collectible
assembly of its own, and the runtime gives each such assembly heaps, a block of code and memory mappings of its own
and unloads each one on the finalizer thread. A compiler thread now puts sixteen modules, one after another, into
one assembly (`LinkedAssembly`, `JitHost.ModulesPerAssembly`; `NUNKERNEL_JIT_GROUP=1` gives every module its own
again). A module keeps globals of its own and its slot of the function table, and its code is what the JIT made of
it before. What changes is when the code goes: with its assembly, once all the assembly's modules are released and
no thread runs any of them.

The SDK benchmark on the kernel of the five patches, about 5 K modules a boot: one boot each with 1, 16 and 64
modules in an assembly, then three rounds of 1 and 16, interleaved (190 and 185 s, 196 and 191 s, 196 and 190 s):

| Modules in an assembly | Runs | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot |
|---|---|---|---|---|---|---|---|
| 1 | 3 | 12.0 s (11.2–12.8) | 31.8 s | 18.1 s | 50.2 s | 51.4 s | 194.0 s (190–196) |
| 16 | 3 | 11.6 s (10.8–12.7) | 29.9 s | 17.5 s | 51.1 s | 50.6 s | 188.7 s (185–191) |
| 1 | 1 | 11.4 s (10.8–11.7) | 29.6 s | 17.3 s | 47.5 s | 49.0 s | 185 s |
| 16 | 1 | 11.7 s (11.0–12.0) | 27.9 s | 16.9 s | 48.5 s | 47.9 s | 180 s |
| 64 | 1 | 12.2 s (12.0–12.4) | 29.6 s | 17.1 s | 50.1 s | 51.1 s | 190 s |

| Modules in an assembly | 1 (4 boots) | 16 (4 boots) | 64 (1 boot) |
|---|---|---|---|
| Memory mappings of the process at their peak | 32.5–33.8 K | 3.8–4.1 K | 2.3 K |
| The process's memory at its peak | 1,580–1,586 MiB | 1,362–1,396 MiB | 1,328 MiB |
| CPU time of the finalizer thread | 2.2–2.5 s | 0.0–0.1 s | 0.0 s |
| Released modules whose code is still loaded when the kernel exits | 92–454 | 392–1,007 | 991 |

(The mappings and the finalizer thread were read from `/proc` every 5 s.) In each of the four pairs the boot with
sixteen is 5 or 6 s shorter, 3%; csc, `new` and `restore` are shorter in the rounds' averages and the builds are
within their ranges. The process has an eighth of the mappings, so Linux's limit of 65,530 is far away at any
compile threshold, and peaks 200 MiB lower. The finalizer thread took 0.5 ms to unload a module's assembly here
(1.2 ms among the 21.4 K modules of What a module costs: the release walks a list of all code blocks) and has
next to nothing left to do. Which of these the 3% comes from was not taken apart: fewer mappings to make and
remove, the finalizer's work, less memory touched, or the code of sixteen modules next to one another instead of
each at the start of a 64 KiB block of its own (among 32 methods in use the benchmark of Calibrating the cache
measured 37–43 ns a call against 56–65 ns). More released code is loaded at the end of a boot, and less memory is
in use all the same. Sixty-four in an assembly have fewer mappings still, as much memory and, in the one boot, no
shorter a time than either of the others; sixteen is the default, with which a module that stays installed can hold
back the code of fifteen released ones at most. (These boots ran a build that took the number from the setting and
kept an assembly per compiler thread; what is in keeps one per compiler thread and CPU, and one boot of it with its
default took 180 s with 3.9 K mappings and 1,372 MiB.)

**The compile threshold, again.** A module's assembly was a part of what a compile cost when the threshold was
calibrated, so 2^18, 2^19 and 2^20 were run once more with sixteen modules in an assembly: the repository's kernel
(built with 2^18) and a kernel built with 2^19, each with the host's factor of 2 and without it
(`NUNKERNEL_JIT_COST=0`), which gives 2^19 twice. Three rounds, interleaved:

| Threshold | Kernel built with | csc | `new` | `restore` | `build` | `build --no-incremental` | Whole boot | Memory mappings at their peak |
|---|---|---|---|---|---|---|---|---|
| 2^18 | 2^18, no factor | 10.9 s (9.9–11.9) | 29.2 s | 16.4 s | 45.8 s | 48.4 s | 178.0 s (169–185) | 6.0–6.3 K |
| 2^19 (the default) | 2^18 | 11.6 s (10.5–14.4) | 31.0 s | 16.9 s | 46.4 s | 46.2 s | 182.7 s (169–199) | 3.7–4.0 K |
| 2^19 | 2^19, no factor | 11.5 s (10.7–12.6) | 28.3 s | 16.9 s | 48.7 s | 47.2 s | 181.3 s (174–190) | 3.7–4.0 K |
| 2^20 | 2^19 | 11.6 s (10.8–12.8) | 30.4 s | 17.4 s | 46.9 s | 49.2 s | 183.0 s (175–195) | 2.8–2.9 K |

The four averages are within 5 s of one another and a row's own boots are 16 to 30 s apart: nothing separates the
three thresholds now, where the calibration had 2^19 three points ahead of 2^18 with an assembly per module. The
default stays 2^19, which is as fast with fewer modules to compile and to keep.

**One CPU's modules in an assembly.** On several CPUs every CPU runs a copy of the kernel, an assembly of the same
name as the others, and the compiler threads serve all of them. A dynamic assembly resolves a reference to another
assembly by that assembly's name, and the first assembly it referenced under a name stands for every later one: a
program that makes two dynamic assemblies of one name with a static field each, and a third with a method that reads
each field, gets the first assembly's field from both methods (each its own when the names differ). A module of the
second CPU compiled into an assembly that already held a module of the first ran on the first CPU's copy of the
kernel's table and globals, and the test that runs programs on two CPUs at once printed wrong results. So an
assembly holds the modules of one CPU's host (`LinkedAssembly` refuses a module of another), and a compiler thread
has one open for each CPU.

## Accesses that share a data-TLB lookup

The sixth patch (`kernel/patches/0006`) is for the code kwemu compiles, where the five before it were for its
interpreter and its caches. Every load and store of a compiled block looks its address up in kwemu's data TLB
inline: a dozen instructions of the host with two reads of the TLB's entry, and a branch that hands the access back
to the interpreter on a miss. In a stats build, the compiled code of the SDK benchmark's boot ran 6.05 G accesses in
17.1 G instructions, and 1.57 G of them come after another access of the same block through the same base register,
not written in between, the two within 256 bytes (1.42 G within 64 bytes, 1.64 G within 4,096): the registers a
function saves, the fields of an object.

A group is loads, or stores, of general registers at a base register plus a constant, one after another in a block,
through a base register that nothing writes in between and within 256 bytes; it ends where the interpreter runs an
op, which may change a mapping. The group's first access looks all the group's bytes up, and the ones after it are
at a constant from the host address it found, with no lookup. What that leaves open is a group whose bytes are on
two pages (a frame or an object across a page end), which one lookup cannot answer. Four forms, each against the
kernel of the five patches in pairs of one pass of the loop, awk, sort, md5 and gzip workloads (architecture.md),
the two kernels in alternating order; ± is the standard error of the pairs' differences:

| A group on two pages | Pairs | The five workloads | awk | sort | gzip | loop | md5 |
|---|---|---|---|---|---|---|---|
| goes to the interpreter at its first access | 40 | 7.9 ± 1.1% less | 9.7% less | 8.9% less | 3.6% less | 3.4% less | 0.1% less |
| every access after the first tests what the first found and makes its own lookup if it has to | 40 | 2.1 ± 1.0% less | 1.5% less | 5.9% less | 0.3% more | 3.8% more | 1.5% less |
| the same test, with the interpreter in place of the access's own lookup | 20 | 5.6 ± 0.8% less | 5.5% less | 8.9% less | 4.7% less | 0.1% less | 1.0% more |
| the first access makes its own lookup and the block is left after it (the patch) | 40 | 7.6 ± 0.8% less | 6.8% less | 11.4% less | 6.3% less | 2.7% less | 1.5% more |

(A workload's own standard error is 1.1–1.4 for awk, 1.4–2.1 for sort and 2 to 3 for gzip and the loop; md5 takes 0.45
s and is timed in steps of 0.01 s.) The first form is the simplest, and it cannot ship: such a group stays where it is
for as long as its frame or object does, and a loop over it would leave for the interpreter on every pass (28.1 M
hand-backs in the SDK benchmark's boot against 21.6 M). The second is exact and loses most of the gain. Its modules
are as large as before (8.5 KB of Wasm each), and in the native code every access after the first is a `test` and a
`jg` over its own lookup: the JIT has no profile for a module's method and lays a path that comes back in line, where
it moves a path that leaves the method out of the way, so the hot path takes a branch at every such access that the
unchanged code runs straight through. The third form only measures that: the same test with the interpreter behind it,
and most of the gain is back.

The fourth needs no test. When the group's lookup fails, the first access makes its own (a miss hands it back, as
ever); if that finds its page, the access runs and the block is left by a side exit to the next instruction, as
after a taken branch. The rest of the block is then the block that starts there, which kwemu decodes, counts and
compiles like any other, with groups of its own. So the accesses after the first are reached only with their bytes
found, an access goes back to the interpreter exactly where it would alone, and a group on two pages costs a way
out of the block: 0.07% of the groups' passes in the five workloads (0.42 M of 607 M) and 0.74% in the SDK
benchmark's boot (6.46 M of 873 M, which have 1.54 G accesses after the first, a quarter of all accesses; 21.8 M
hand-backs, as without the patch). A module is 6% smaller (8.0 KB of Wasm, 11.8 KB of IL).

The SDK benchmark does not show the patch: three rounds, interleaved, take 193.7 s (190–200) against 191.7 s
(179–200), csc 12.1 s against 12.0 s. Compiled code runs 54% of that boot's instructions and the interpreter takes
most of its time; the five workloads run 98% of theirs compiled. The patch is for a guest that stays in its
compiled code. The repository's kernel with it, through the default path, against the kernel of the five patches:
eight pairs of the five workloads take 6.7 ± 0.9% less (15.95 s against 17.10 s, less in all eight; awk 6.4%, sort
10.7%, gzip 4.7%, the loop 2.9% and md5 7.3% less).

## Another workload: a browser

A browser is a workload of another kind: JavaScript that V8 compiles inside the guest, then the DOM, style, layout and
painting, in a browser process, a renderer and a GPU process (software). Chromium 156 (Debian's `chromium`, headless)
ran Speedometer at 693a8c6 (its main, version 4.0.0-alpha, with the 20 default suites, Speedometer 3's by name) in the
Debian image on one guest CPU with `--mem 2048`. Chromium is installed (apt over the guest's network) on a data disk
attached with `--snapshot`, so every run starts from the same disk; the Speedometer tree is mounted over 9p and served
on the guest's loopback by a Python script, which adds to `index.html` a script that starts the benchmark once the
page is ready and posts its metrics back (what Speedometer's own end-to-end test reads through WebDriver). The scripts
are in `eng/browser-bench/`: `install.sh` makes the data disk, `run.sh` runs the hosts in turn and `table.py` makes
the table below. A run is one iteration (`iterationCount=1`); the hosts ran in a rotating order, three rounds. The
score is 1000 divided by the geometric mean of the suites' times in ms; Speedometer's own ten iterations would narrow
the spread, and only the ratios are compared. The hosts: Nunkernel at 7a2105e (the repository's kernel, 8a09fc1 with
the six patches); Nunkernel's main at 87d46c3 (the release 0.3.0-261202's kernel, unmodified); upstream's npm CLI
0.3.0-261207-8a09fc1 on Node.js 24.22 with its own kernel (8a09fc1 as released); and the same CLI with the
repository's kernel (`--kernel`).

| Host | Runs | Score | Against the branch | To the page ready | A run, boot included | Host's peak RSS |
|---|---|---|---|---|---|---|
| Nunkernel (this branch) | 3 | 0.132 (0.127–0.138) | 1 | 25.9 s | 387 s | 1,298 MiB |
| Nunkernel's main | 3 | 0.076 (0.073–0.081) | 0.57 | 46.9 s | 666 s | 1,241 MiB |
| Upstream on Node.js, its kernel | 3 | 0.095 (0.091–0.098) | 0.72 | 36.6 s | 526 s | 1,096 MiB |
| Upstream on Node.js, the repository's kernel | 3 | 0.114 (0.112–0.118) | 0.86 | 32.7 s | 452 s | 1,090 MiB |
| Chromium 158 on the container itself (Playwright's x64 build) | 1 | 11.26 | 85 | 0.4 s | 5 s | |

"To the page ready" is from Chromium's start to Speedometer's ready event. Within each round, the ratios of the
scores: the branch against main 1.75 (1.58–1.88), against upstream on Node.js 1.39 (1.34–1.43); the six patches on
Node.js 1.20 (1.14–1.29); the branch against Node.js with the same kernel 1.16 (1.11–1.23), which is the two hosts
alone. By suite, the branch is 1.32 (Charts-chartjs) to 2.10 times (TodoMVC-WebComponents, TodoMVC-React-Redux) as
fast as main, the patches make Node.js 1.07 (TodoMVC-React-Complex-DOM) to 1.39 times (Perf-Dashboard) as fast, and
Nunkernel is 0.99 (TodoMVC-Preact-Complex-DOM) to 1.35 times (TodoMVC-Vue) as fast as Node.js on the same kernel.

What main lacks is everything this branch has since 87d46c3: the kernel's update and its six patches, and on the
host's side twice kwemu's compile threshold, large pages for the guest's memory, the runtime without dynamic PGO and
the shared assemblies. The patches are worth a fifth of the score on V8 too, all twenty suites gaining, so they are
not tied to RyuJIT. The guest's memory is most of the host's here, and Nunkernel's peak is 18% above Node.js's.
Emulated, the browser runs at about an 85th of its speed on the container itself (a 120th on upstream as released).

## A native first tier (a spike)

The repository has a second compiler for kwemu's modules (architecture.md, "Native compilation"): Wasm straight to
x64 in one pass, about 0.8 ms a module on a thread of its own against RyuJIT's 9–12 ms, code 7–20% slower than
RyuJIT's once warm. `--jit-tiered` uses it as a first tier: a module runs as native code a millisecond after kwemu asks
for it, and the modules that turn out hot (by counters in the native code) are compiled to CIL in the background and
replace it. What that could take off this boot is the wait for a compiler (blocks behind a stub run interpreted) and
part of the compilers' work.

The workload here is a script of the same kind as this document's boot (one run each, in turns): `dotnet --version`,
csc on a small program three times, the program, `dotnet new console`, `restore`, a build and a `--no-incremental`
build, and the built app, in the Debian image with the SDK over 9p, `--precompile`, `--mem 2048`, the guest's .NET in
invariant globalization mode (the image has no ICU).

| Configuration | csc (1st, 2nd) | `restore` | `build` | `build --no-incremental` | Whole script |
|---|---|---|---|---|---|
| CIL, round 1 | 12.3 s, 10.8 | 16.4 s | 43.3 s | 43.5 s | 150.6 s |
| native first, all promoted at once, round 1 | 12.8 s, 11.3 | 16.6 s | 44.9 s | 45.1 s | 155.3 s |
| CIL, round 2 | 12.4 s, 11.3 | 16.3 s | 45.1 s | 45.1 s | 154.9 s |
| native first, all promoted at once, round 2 | 12.3 s, 11.3 | 17.8 s | 45.3 s | 45.8 s | 157.3 s |

About 3,000 modules are compiled a run; the CIL compilers work 27–28 s in either configuration (all promoted), the
native compiler 2.3–2.4 s more. The first part of the script alone (`--version`, csc twice, the program), one run of
each:

| Configuration | csc (1st, 2nd) |
|---|---|
| CIL | 12.2 s, 10.6 |
| native code only (`--jit-native`) | 13.7 s, 12.2 |
| native first, promoted at 100,000 entries | 13.1 s, 11.1 |
| native first, all promoted at once | 12.7 s, 11.0 |
| CIL, kwemu's own threshold (2^18, `NUNKERNEL_JIT_COST=0`) | 11.9 s, 11.4 |
| native code only, 2^18 | 13.2 s, 13.6 |
| native first, all promoted at once, 2^18 | 11.8 s, 11.8 |

On the release's kernel before the merge of this branch (threshold 2^17, about 1,950 modules in the first part, a
third of them compiled in csc), the same picture: CIL 18.0–18.4 s for csc, native code only 19.1–20.1 s (1.8 s of it
compiling on the kernel's thread when compiled inside `kw_host_jit_compile`), native first 16.7–19.7 s.

The tier gains nothing here, and native code alone loses 10–15% of csc. By this document's own measures there was
little to gain: at 2^19 the wait for a compiler leaves 0.2 G instructions to the interpreter (0.6% of a boot) and the
compilers' work costs the guest about 2% (Calibrating the cache, What a module costs), while the native code a module
runs before its promotion is slower, and promoting every module compiles each twice. A first tier would pay where the
compile is the bottleneck, as it was at a quarter of the threshold (Calibrating the cache) or on a host with fewer
cores; kwemu lets the host raise its threshold but not lower it, and the repository's kernel has 2^18 built in.

## What would help

- Less JIT work in the guest: the analyzers and source generators are the largest single item (removing them takes
  40% off a build; `RunAnalyzers=false` does not drop the generators). Precompiling the targeting pack's generators
  with crossgen2 for linux-arm64 would remove most of it without changing what a build produces. Build servers keep
  MSBuild's and the compiler's JIT-compiled code between builds (a second build 48–62 s against 99–106 s), though
  repeated builds in the same servers were uneven. Running the built app directly (`dotnet app.dll` or its apphost,
  1.4 s) instead of `dotnet run` (27–71 s) skips loading MSBuild to evaluate the project. On several CPUs
  (`--cpus`), `DOTNET_TC_CallCountingDelayMs=3E8` in the guest's environment: .NET's background compilation of
  optimized code, which the runtime holds back for 100 ms without a new method and for 1 s on one processor, starts
  in the middle of a slow guest's startup and is a quarter of the CPU time of the SDK's commands on two CPUs (5% off
  that boot, which then takes what it takes on one CPU; What the guest adds on a second CPU).
- The SDK on a local disk image (ext4 or erofs over kwblk) instead of 9p saves the first run's reads and 0.15 s per
  SDK command; a longer 9p `metatimeout` would save the latter too.
- On the host's side, whatever the guest runs: large pages for the guest's memory (7% off the boot) and kwemu's
  cold paths kept out of the interpreter's loop, which upstream's build inlines into it (2–3%). Both are in (Large
  pages, and the interpreter's loop), and so are an exec TLB of 4,096 sets (7%), the host without dynamic PGO (6%)
  and the next block's table entry read ahead (6%; The exec TLB, dynamic PGO and the next block). For the code
  kwemu compiles, a block's accesses through the same base register share one data-TLB lookup: 7.6% off workloads
  that stay in their compiled code, and nothing this boot shows, more than half of whose time is the interpreter's
  (Accesses that share a data-TLB lookup). What the interpreter's loop shows in its profile after them is the dispatch of an op, a sixth of the loop and one indirect jump for all ops. A jump
  for each handler makes the loop slower in every form tried: a `switch` after each of them in the CIL (2%), and in
  kwemu handlers that enter one another by tail calls (12–17% through Wasm's function table, more by direct calls).
  Tier-1 code for the loop sooner would give nothing: the image's code, which runs it for the first seconds of a
  boot, is as fast. Nor do reads two blocks ahead, the previous block's note in place of the lookup's hash (it
  answers five lookups of six and saves no time), a block table two or four times larger or a second CPU for this
  workload, and a store of decoded and compiled code shared by the CPUs has 3% of the two-CPU boot to gain. The
  truncation of the kernel's 64-bit addresses to its 32-bit memory costs 6% of a boot and stays: it is what keeps
  the kernel inside its memory, and truncating once for several accesses made the loop slower or changed nothing.
  The size of a module's code that is not run costs nothing either: as much again beside every module changes no
  boot, so sharing the bodies that leave a block's path would save a part of the compile and no more (Attempts that
  are not in).
- On the emulator's side (upstream kwemu): a faster interpreter, above all less decoding, speeds up exactly this
  kind of workload, which runs a large amount of code a few times. A nursery and block table four times larger
  together with upstream's 16,384-entry data TLBs made csc 11–13% and the builds 7–10% faster (Trying changes in
  kwemu), and the repository's kernel is built with them (The repository's own kernel); keeping decoded blocks
  across a flush by evicting part of the area or by heat is what is left to try. Keeping compiled modules longer
  does not help, as things are: a tenured ring and slot pool four times larger compile a third less and run 75% of
  the instructions compiled instead of 67%, and the boot is 11% slower (Calibrating the cache). Nor does compiling
  sooner: a quarter of the threshold is 4.5 times the modules, more than three compiler threads deliver.
- Compiling less: a compile threshold of 2^19 instructions instead of 2^17 makes the boot 10% faster with the larger
  nursery and table (2^18: 7%; 2^20 and more: nothing). kwemu takes the factor from the host, bounded at 2
  (`max_cost_shift`), so Nunkernel returns 2 from `kw_host_jit_compile` (`NUNKERNEL_JIT_COST=0` returns 0 as before):
  that is 2^18 with the release's kernel (6% over the boot in four pairs of runs; 2^19 gains nothing more there) and
  2^19 with the repository's, which is built with 2^18. Together with its nursery and table that takes a tenth off
  the boot against the release's kernel at 2^18 (The repository's own kernel). With sixteen modules in an assembly
  a compile costs less, and boots at 2^18, 2^19 and 2^20 are within their noise of one another; the default stays
  2^19 (Modules that share an assembly).
- A cheaper compile as a first tier (A native first tier): native code a millisecond after kwemu asks, promoted to
  CIL when hot, gains nothing on this boot, where the wait and the compilers' work are a few percent; it is a lever for
  a lower threshold or a host with fewer cores, not for this one.
- On Nunkernel's side, the guest JIT's modules themselves (What a module costs): what is left is small. The compile
  is RyuJIT's time in proportion to the IL, and at 2^18 costs the guest about 4%; the native code is 1.28 times
  kwemu's Wasm and laid out with the exits out of the way. A collectible assembly per module was the part that was
  Nunkernel's choice: 25 s of a thread to unload them, 37 K memory mappings at 2^18 and 53–55 K at 2^17 against
  Linux's default limit of 65,530, and every module's code at the same offsets of blocks of its own, which costs up
  to 1.7 times in a benchmark of calls into a few dozen methods and nothing measurable with hundreds. Sixteen
  modules share an assembly now: 3% off the boot, an eighth of the mappings and 200 MiB less memory at the peak
  (Modules that share an assembly). In a module's code, the address bases of `cpu` and `irqp` formed at each
  access instead of once for the method free two places and gain nothing in forty pairs of runs; truncating a
  value of which only the lower half is read where it is assigned would save a `mov` at a tenth of the addresses,
  which is the copy that made the interpreter's loop slower, and was not built (Attempts that are not in).
- Compiled code that outlives the block-table entry and the process (What a cache of translated code would take): a
  fifth of the guest's instructions are interpreted in blocks whose code had been compiled earlier in the same boot,
  and a third in blocks an earlier boot met. Keyed by the block's physical address, such a cache needs neither a hash
  of the code nor a file; kept across boots it needs both, and holds a few MiB. It is not the next step: by the
  calibration, more code kept compiled does not pay on this host until compiled code is smaller and cheaper to make,
  and a cache that brings code back by compiling it again is bounded by the compilers.

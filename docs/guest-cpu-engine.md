# A guest CPU engine on the host

Whether rewriting kwemu's interpreter, or replacing kwemu with another emulator, could make guest code (.NET,
Node.js, a browser: programs that bring a JIT and a virtual machine of their own) much faster, with effort and
difficulty left out of the question. It follows `dotnet-guest-performance.md` (on the branches
`claude/stoic-feynman-o5ngnw` and `claude/festive-davinci-6ox5zv`, "the performance branch" below), whose
measurements it starts from, and adds three of its own: the same workload on QEMU, a prototype that translates
AArch64 straight to x64 machine code (`eng/a64x`), and a benchmark of code that runs only a few times.

## In short

- **Not a new interpreter.** kwemu's interpreter is already good at what only an interpreter can do, the first
  execution of code: 25 ns per instruction, decoding included, where QEMU's translator takes 700 ns and the
  prototype's 200 ns. What it loses is the second to the fifty-thousandth execution, which it also runs, at 3 ns
  per instruction in a hot loop and 18 ns over a million instructions of code, because a block has to run 2^19
  instructions before it is compiled. A rewritten interpreter might halve those numbers; translated code divides
  them by ten.
- **Not another emulator of the usual kind either.** QEMU 8.2 runs the .NET SDK workload no faster than Nunkernel
  does: 157 s in system mode and 120 s in user mode against 154 s, on the same host and the same guest files. Under
  QEMU's user mode a compiler run (csc) spends 60% of its time in QEMU itself (its translator and helpers) and 37% in
  the code it translated. The workload is cold code on any emulator; what decides is what the first executions cost
  and how soon the fast code is there.
- **What is worth building is a tier that kwemu cannot have: guest code translated straight to the host's machine
  code, on the host's side, at 500 to 800 times less than today's compile cost.** kwemu's JIT can only emit Wasm,
  and here a Wasm module costs 12 ms to turn into machine code (RyuJIT), 92 µs per guest instruction; hence the
  threshold of 2^19 instructions, and hence the interpreter's 58% of the time. The prototype translates AArch64 to
  x64 in one pass at 0.12–0.19 µs per guest instruction (32 MiB of guest code a second, measured on all of
  `libcoreclr.so`), so that code can be translated after about a dozen executions instead of some 50,000.
- **The translated code is also better than what the Wasm path arrives at**, for the same reason: it is made from
  the guest's instructions, not from kwemu's Wasm for them. On integer benchmarks the prototype runs at 1.3–1.7
  times the native x64 time with the guest's memory at a fixed offset and 1.8–2.0 times with a software TLB like
  kwemu's inline; kwemu's compiled code takes 3.5–4.0 times, QEMU's 2.7–3.2 (user mode) and 4.2–4.4 (system
  mode), kwemu's interpreter 14.8. Its blocks are 13–19 bytes of x64 per guest instruction where kwemu's modules
  come to 110.
- **Estimated, not measured:** the SDK workload 2.5 to 4.5 times as fast as now (a boot of 181 s in 40–70 s), code
  that stays hot about twice as fast as kwemu's compiled code, and what is interpreted today 5–15 times as fast.
  The estimate and what it assumes are under [What it could gain](#what-it-could-gain).
- kwemu stays: as the interpreter for first executions, as the fallback for every instruction the translator does
  not have yet, and as the reference to test against. Its contract with the kernel is ten functions
  (`include/kw_emu.h`), and its JIT already has the protocol the new tier needs (a miss or an untranslated
  instruction hands the instruction back to the interpreter), so the tier can come in behind one new host import
  and grow from the integer instructions outwards.

## Where the time goes now, and why

From `dotnet-guest-performance.md` (the SDK benchmark's boot, 31.6 G guest instructions in about 181 s of the
kernel's thread, with the repository's kernel and its patches):

| | Share of the kernel thread | Guest instructions | Each |
|---|---|---|---|
| kwemu's interpreter loop (`tier.run`) | 58% (104 s) | 44% (13.9 G) | 7.5 ns |
| The guest JIT's modules | 26% (47 s) | 56% (17.7 G) | 2.6 ns |
| Checking and decoding blocks (`Blocks.validate`, `Blocks.decode`, the lookup's miss path) | 9% | | |
| The rest of the kernel, the host's runtime and OS | 7% | | |

Almost every interpreted instruction runs in a block that is counting down to its compile, and the countdown is
long because a compile is dear: 12 ms of a compiler thread for a module of about 130 guest instructions, four fifths
of it RyuJIT optimizing, in proportion to the IL. Everything measured about that pointed the same way. A lower
threshold asks for more compiles than three threads deliver; a higher one is faster up to 2^19; a compiler of the
repository's own for kwemu's Wasm (0.8 ms a module) gives code 7–20% slower and no faster a boot; more code kept
compiled makes the boot slower, because the code is large (110 bytes of x64 for a 4-byte guest instruction) and
its cost grows with how much of it is in use. Upstream finds the same under V8: 17 host instructions and 10–12
cycles per guest instruction in compiled modules, a host that is front-end bound on them, a transfer between two
modules at 190 host instructions, and every change that bought fewer transfers with more code lost
(`.agents/kwemu.md` and `.agents/a64/performance.md` in unkernel).

These are not flaws of kwemu's or of Nunkernel's compiler. They follow from where kwemu runs. It is linked into the
kernel, so it is Wasm, and the only code it can make is more Wasm: structured control flow and no jump to an
address, registers that are locals of one function, a memory access that is a dozen instructions of TLB lookup, and
a host that must compile each module as a whole before any of it runs. kwemu was built for a browser, where nothing
else is possible and where the engine compiles a module in a fraction of a millisecond. Nunkernel is not in a
browser. It can make machine code (the performance branch's `Nunkernel.Runtime.Native` does), and it sees the
guest's memory directly. What it has not done so far is use that for the guest's instructions themselves instead of
for kwemu's Wasm translation of them.

## The same workload on QEMU

To see what a mature translator makes of this workload, the same script ran on QEMU 8.2.2 (Ubuntu 24.04's) on the
host of the other measurements (4 cores of a Xeon at 2.3 GHz in a virtual machine, Ubuntu 24.04, .NET 11 host):
`dotnet --version`, csc on a small program three times, the program twice, `dotnet new console`, `restore`, `build`,
`build --no-incremental` and the built app (`eng/a64x/bench/sdk-bench.sh`), with the linux-arm64 SDK 10.0.405 and
the guest's .NET in invariant globalization mode.

- **Nunkernel** at 3a5be5b (the performance branch's head): `--distro debian --mem 2048 --precompile`, the SDK
  mounted over 9p.
- **QEMU user mode**: `qemu-aarch64-static` through binfmt_misc in a chroot of the same Debian root (the release's
  `debian.erofs`, unpacked), pinned to one CPU so that the guest's .NET sees one, as in Nunkernel. The system calls
  are the host kernel's own, and the guest's memory is the host's at a fixed offset.
- **QEMU system mode**: `qemu-system-aarch64 -M virt -cpu neoverse-n1 -accel tcg,thread=single -smp 1 -m 2048`
  booting Debian 13's arm64 cloud image (Linux 6.12) and running the script in a chroot of the same Debian root on a
  second disk, the SDK on a third. Everything is emulated, the kernel too, through QEMU's software MMU.
- **Native**: the linux-x64 SDK of the same version on the host itself (all four cores).

One run each, seconds:

| | `--version` | csc (three runs) | The program | `new` | `restore` | `build` | `build --no-incremental` | The app | Whole script |
|---|---|---|---|---|---|---|---|---|---|
| Nunkernel | 1.70 | 11.8, 10.3, 10.5 | 0.52, 0.51 | 10.6 | 18.1 | 45.2 | 44.8 | 0.35 | 154 |
| Nunkernel `--no-jit` | 1.91 | 14.7, 14.1, 14.5 | 0.72, 0.75 | 12.4 | 20.6 | 57.1 | 56.8 | 0.48 | 194 |
| QEMU, user mode | 1.66 | 8.3, 8.7, 9.3 | 1.03, 1.14 | 8.4 | 15.9 | 33.1 | 31.7 | 0.64 | 120 |
| QEMU, system mode | 2.48 | 12.8, 11.8, 12.3 | 1.31, 1.29 | 10.8 | 15.5 | 42.8 | 44.4 | 0.97 | 157 |
| Native x64 | 0.07 | 0.50–0.59 | 0.03–0.05 | 0.46 | 0.90 | 1.8 | 1.8 | 0.02 | 6.8 |

QEMU is no faster. In system mode, which is the like-for-like comparison (a software MMU, one CPU), the script takes
what it takes in Nunkernel, and a short program takes two to three times as long. User mode, which has no MMU to
emulate and runs system calls natively, is 1.3 times as fast on the SDK's commands and half as fast on a hello world,
since every process starts with an empty translation cache.

Where QEMU's time goes shows why. One csc run under user mode, sampled on the host (`perf record -e cpu-clock`,
9,426 samples at 999 Hz): 60.3% in QEMU's own code (the translator and its helpers; the packaged binary has no
symbols, so not divided further), 37.0% in the code it translated, 2.7% in the host's kernel. Its translated code is
1.1–1.5 times as fast as kwemu's compiled code (below), but it pays for it at every first execution, in every
process. So this workload is slow on QEMU for the reason it is slow on kwemu, seen from the other side: kwemu keeps
code in its cheap, slow tier for too long because its fast tier is dear to make, and QEMU has only a tier that is
dear to make.

## A prototype: AArch64 straight to x64

`eng/a64x` is a translator of AArch64 user code to x64 machine code in C#, about 1,800 lines, written for this
question: what does a guest instruction cost to translate, and how fast is the result. It runs a static,
freestanding AArch64 program whose system calls are `write`, `clock_gettime` and `exit`, on Linux x64.

**How it translates.** One pass over a block, with no intermediate representation and no register allocator:

- A block is the instructions from an entry to the first unconditional transfer (B, BL, BR, BLR, RET, SVC), at most
  64, within one page; a conditional branch is a side exit, and the translation goes on behind it.
- Nine guest registers live in host registers for good (SP, X0, X1, X8, X9, X19, X20, X2, X10; ten with the software
  TLB), the others are operands in the register file (`[r14 + 8-bit displacement]`); RAX, RCX and RDX are scratch.
  In `libcoreclr.so`, `libclrjit.so`, glibc and bash, the nine or ten registers each names most are 75–81% of its
  register operands (a fixed set does a little less: the first two, compiled by clang, prefer X8–X10 for
  temporaries, the other two, by GCC, X0–X3).
- NZCV stays in the host's flags from the instruction that sets it to those that read it. A64's conditions map
  one to one onto x64's once the carry is kept inverted, as a compare leaves it (an ADDS is followed by `cmc`, an
  ANDS by `stc`). An instruction stores the flags (`lahf`, `seto`, a 16-bit store) only where a reader might not
  find them in the host's: the translator looks ahead in the block and up to 24 instructions into its successors.
  Non-flag additions are `lea`, conditional selects `cmov`, so a compare and the branch or select after it are a
  compare and a `jcc` or `cmov`.
- A direct branch is a jump to the target's block, patched in when the block exists (until then to a stub in a
  separate, cold part of the cache). An indirect branch looks its target up in a jump cache inline (65,536 entries).
  A guest call is a host `call` that has pushed the guest's return address, and a RET compares its target with that
  and returns with the host's `ret`, so the host's return predictor predicts the guest's returns; the stack of calls
  is dropped whenever generated code is left, so nothing depends on it.
- The instruction budget is a host register: a block's entry compares it with the block's length and reads the
  interrupt word, and each stretch between two conditional branches is charged with one `lea`. Counts are exact, as
  kwemu's contract has them.
- Memory, two ways: the guest's memory at a fixed offset (`[r15 + address]`, one instruction for most loads and
  stores), or a software TLB inline as kwemu and QEMU's system mode have it (16,384 entries for reads and as many
  for writes, the tag compared with the page of the access's last byte, nine instructions; a pair is one lookup,
  with a slow path for a pair on two pages).

**What it has.** The integer instructions of A64: everything a compiler emits with `-mgeneral-regs-only` except
RBIT, REV16 and CLS. Of the words of `libcoreclr.so`'s code 97.4% are translated and of `libclrjit.so`'s 96.9%
(the rest includes the literal pools). No FP or SIMD, no atomics or exclusives, no system registers, no faults, no
self-modifying code and no second tier: a block ends before such an instruction and the prototype stops there.

**Checked** against Unicorn (QEMU's CPU as a library) in lock-step: after every block both must hold the same 31
registers, SP, NZCV and pc, and at every system call the same memory. That holds over the seven benchmarks below at
reduced sizes (400 million instructions in 50 million blocks) and over two passes of the cold-code program (its
million distinct instructions), each with and without the software TLB. Lock-step leaves generated code after
every block and stores the flags every time; the linked blocks and the flags left in the host's are checked by the
full-size runs, which print the native build's checksums.

### Code that stays hot

`bench/kb.c`: seven integer kernels with no libc (kwemu's own kbench modes mem, fib, sha and interp, and a sieve, a
quicksort and a chained hash table with calls through a pointer), 2.93 G guest instructions, the same binary on
every emulator; the times are the program's own (`clock_gettime` around each kernel), three runs, or as said:

| | All seven | Against native | Per guest instruction |
|---|---|---|---|
| Native x64 (the same source) | 0.59–0.62 s | 1 | |
| a64x, memory at a fixed offset | 0.78–1.00 s | 1.3–1.7 | 0.27–0.34 ns |
| a64x, software TLB | 1.06–1.19 s | 1.8–2.0 | 0.36–0.41 ns |
| QEMU, user mode | 1.60–1.87 s | 2.7–3.2 | 0.55–0.64 ns |
| Nunkernel, kwemu's JIT (the second and the first run of a boot) | 2.09, 2.37 s | 3.5, 4.0 | 0.71, 0.81 ns |
| QEMU, system mode (two runs) | 2.50, 2.61 s | 4.2, 4.4 | 0.85, 0.89 ns |
| Nunkernel `--no-jit`, kwemu's interpreter (one run) | 8.73 s | 14.8 | 2.98 ns |

The host's timings vary by 10–15% between runs, as in the other documents; three variants of the prototype are
inside that and say nothing either way: NZCV taken as dead across calls and returns (0.82–0.87 s), calls and
returns through the jump cache instead of the host's `call` and `ret` (0.88–0.93 s), and the ten registers that
this program names most instead of the fixed nine (0.82–0.85 s).

So where code is hot and compiled, kwemu's JIT through RyuJIT is not far off: a translator like this one is about
twice as fast with the same kind of memory access. That is the smaller half of the gain, and on the SDK's commands
the difference is larger than these loops show: there the modules cost 2.6 ns per instruction, not 0.7, because
entries are short and the code is spread thin.

### Code that runs a few times

`bench/gen-cold.py` writes a program of 40,000 different small functions (integer code with a load or a store and a
branch or two, 1.0 million instructions) called one after another, pass after pass; a pass runs 885,000
instructions. The first pass is what an emulator makes of code it has never seen, the later ones of code that fits
no cache. Milliseconds per pass (three runs of sixteen passes, or as said):

| | Pass 1 | Pass 2 | Pass 4 | Pass 16 | 256 passes |
|---|---|---|---|---|---|
| Native x64 | 1.0–3.6 | 0.5 | 0.4 | 0.4–0.5 | 0.11 s |
| a64x, fixed offset | 168–201 | 17–20 | 4.5–5.9 | 1.16–1.22 | 0.47 s |
| a64x, software TLB | 190–216 | 16–17 | 5.3–5.8 | 1.8–2.0 | 0.47 s |
| Nunkernel, kwemu (the JIT on: no block gets to its threshold) | 22.5 | 19.8 | 17.1 | 16.2 | 4.07 s |
| Nunkernel `--no-jit` | 28.5 | 21.8 | 20.0 | 14.2 | |
| QEMU, user mode | 634–649 | 65–76 | 26–29 | 10.6–14.7 | 3.31 s |
| QEMU, system mode (the first process, then a second) | 762, 38 | 77, 34 | 50, 32 | 33, 32 | |

- **The first execution belongs to the interpreter.** kwemu decodes and runs a million new instructions in 22 ms.
  The prototype needs 170–200 ms, nearly all of it translating (150–185 ns per instruction here; its own code is
  cold too), and QEMU 630–760 ms.
- **Everything after it belongs to translated code.** kwemu goes on at 16 ms a pass, 18 ns per instruction, six
  times what the same interpreter takes in a hot loop: a block's table entry and its ops are cache misses when
  four megabytes of code are in use. This is the regime of the SDK's commands, whose interpreted instructions cost
  7.5 ns. The prototype's code runs the pass in 1.2 ms (2 ms with the software TLB), 2.6 times the native time,
  and about ten times faster than QEMU's, which goes through a hash lookup at every return.
- **They cross at about a dozen passes** (after sixteen the prototype has used 221–251 ms and kwemu 262–279 ms),
  and at 256 the prototype is 8.6 times ahead. So the order of tiers is right as kwemu has it, and what is wrong is
  the threshold: 2^19 instructions is some 50,000 executions of a block of ten.
- **A translation cache that outlives the process pays where code is cold**: QEMU's system mode, which keeps
  translations by physical page, starts the second process at 38 ms where the first took 762.

### The translator itself

Every instruction of a binary translated block after block (`--translate-all`), the last of three or four rounds:

| | Instructions | Time per instruction | Guest code a second | x64 per instruction (blocks + stubs) | Not translated |
|---|---|---|---|---|---|
| `libcoreclr.so`, fixed offset | 1.12 M | 113–119 ns | 32–34 MiB | 19.4 + 7.0 bytes | 2.6% of the words |
| `libcoreclr.so`, software TLB | 1.12 M | 154–167 ns | 23–25 MiB | 34.0 + 15.9 bytes | 2.6% |
| `libclrjit.so`, fixed offset | 0.77 M | 167–207 ns | 18–23 MiB | 16.0 + 5.1 bytes | 3.1% |

The first round of each, with the translator's own code still unoptimized by the host's JIT, takes 210–290 ns per
instruction. For comparison, per guest instruction: kwemu's module compile through RyuJIT 92 µs (12 ms for 130)
and the native Wasm compiler 6 µs (0.8 ms). The translator is plain C# that nobody has tuned (a dictionary lookup
per block and per branch target, a look-ahead per flag setter); it makes no objects per block.

In the benchmarks the blocks are 12.7 (kb) and 14.0 (cold) bytes per guest instruction with the fixed offset and
18–21 with the software TLB; `libcoreclr.so`'s blocks are short (5.4 instructions), so the entry's check weighs
more. kwemu's modules are 85 bytes of Wasm and 110 of x64 per guest instruction.

## What follows for the two questions

**Rewriting kwemu's interpreter.** The interpreter's cost per instruction is 3 ns in a hot loop and 7.5–18 ns
where the code is large, and the difference is mostly waiting for memory: the block table's entry, the block's ops
(16 bytes each for 4 bytes of guest code), the guest's own data through the TLB. A better dispatch was measured and
does not pay in Wasm (a `switch` per handler 2% slower, tail calls 12–27% slower: `dotnet-guest-performance.md`).
Written for the host instead, in C# with pointers or as generated machine code with the registers pinned, an
interpreter would not truncate addresses (6% of a boot) and could dispatch by a jump per handler; a fair guess is
1.5 to 2 times, on the 58%. But it would still be an interpreter of code that runs thousands of times. The
translator above is 7–15 times faster on the same instructions, and its cost per instruction, 0.15 µs, is paid back
within a dozen executions. An interpreter is only needed for the executions before that, and for those kwemu's is
as good as measured anywhere here.

**A new emulator in place of kwemu.** An existing one would not help: QEMU's design measured above is the mature
form of "translate everything on first sight through an intermediate representation", and it is no faster on this
workload. Nor is there a reason to replace kwemu's part that works (the decoder, the reference interpreter, the
MMU and its coherence rules, exact faults). What is worth replacing is its second tier and, in time, its run loop:
by an engine on the host's side that the kernel reaches through kwemu's contract.

## The design

```text
kernel (Wasm → CIL)                               host (C#)
  user_mode_loop()
    └─ kw_run(cpu, regs) ──────────────► dispatcher: is there native code for regs.pc?
         ▲      │                           │ yes                         │ no
         │      │                           ▼                             ▼
         │      │                 native code, blocks linked     kwemu's interpreter (CIL) for this block,
         │      │                 to one another, until           counting; at the threshold:
         │      │                   · a system call, a fault,       translate (0.15 µs an instruction),
         │      │                     an interrupt, the budget      link, run
         │      │                   · an instruction or an
         │      │                     access it hands back ──────► kwemu's interpreter for that instruction
         │      ▼
         └── event (KW_EV_SYSCALL, _FAULT, _INTERRUPT, _BUDGET, ...) with regs exact
```

**The contract is small.** Everything between the kernel and its CPU is in `include/kw_emu.h`: `kw_cpu_init`,
`kw_run`, `kw_set_pgd`, `kw_flush_tlb_all`, `kw_flush_tlb_range`, `kw_clear_reservation`, `kw_set_isa`,
`kw_isa_supported`, `kw_host_reset` and `kw_abi_version`; a register file with a fixed layout (`struct kw_regs`,
in the task's `pt_regs`); seven events; page tables in the Sv48 layout that the CPU walks and never writes. The
kernel does not know how `kw_run` runs code. The repository builds its own kernel with patches to kwemu (the
performance branch), and its compiler knows every kernel function by name, so either a patch or the compiler can
put host code behind these functions.

**Three tiers, two of them kwemu's.**

1. *kwemu's interpreter* runs every block's first executions, as now. Its countdown becomes short: a block is
   translated after some hundreds of instructions (about a dozen passes) instead of 2^19.
2. *The translator* (the prototype's design) makes machine code for the block, on the kernel's thread: at 0.15 µs
   per instruction a block of ten costs 1.5 µs, so nothing waits behind a stub, there is no compiler thread to keep
   up with, and the 6.5 G instructions that ran interpreted behind stubs when the threshold was lowered (Calibrating
   the cache) have no counterpart.
3. *kwemu's reference interpreter* runs any single instruction the translator has no code for: the block's code
   stores its registers and calls for it, as kwemu's modules call `jitGeneric` now. The translator therefore starts
   with the integer instructions and is correct from the first day; what it lacks costs time, not correctness.

An optimizing tier above (regions with their registers allocated, as kwemu's modules are, or kwemu's modules
themselves through RyuJIT for the few blocks that stay hot for seconds) is possible later and is not where this
workload's time is.

**Starting inside kwemu, then around it.** Two ways to put the tier in, in this order:

- *kwemu drives.* `tier.run` stays the loop. Where its block reaches the threshold it calls a new host import with
  the block's pc and host address instead of emitting Wasm, and from then on enters the block's native code as it
  enters a module's slot now. Native code looks loads and stores up in kwemu's own data TLBs inline, as kwemu's
  Wasm does (`tlb_r`, `tlb_w`: a tag and an offset per entry), and a miss hands the instruction back to the
  interpreter, which fills the TLB, raises the fault or sees the store into code. So faults, page-straddling
  accesses and self-modifying code need no new mechanism: the tier is the translator and a patch to kwemu that is
  small beside the Wasm emitter it stands in for.
- *The host drives.* When the translator covers nearly everything that runs, the host's dispatcher takes
  `kw_run` over and calls kwemu only for first executions and for instructions handed back; then the block table,
  the page walker and the TLBs can become the host's own, which is what the next three points need.

**Coherence, by kwemu's rules.** kwemu trusts a block only under the generation of the exec-TLB entry it was
checked against, tracks stores into pages that hold decoded code exactly, and retires generations at flushes,
`kw_set_pgd` and IC IVAU. Native code keeps to the same rules with less checking than a module's "checked entry":

- A jump between two blocks of one page needs no check: whoever runs in the page reached it through a check, and a
  page's code changes only through a store that misses the write TLB (handed back, so native code is left) or an
  IC IVAU (not translated, so also left); either drops the page's blocks.
- A jump to another page is guarded by a compare of the target block's generation with its exec-TLB set's, as
  kwemu's chained exit has it: a few instructions at the site, where a transfer between two modules is 190.
- The jump cache and the stack of guest calls are dropped at every event that retires a generation; all of them
  pass through kwemu's code or leave native code first.

**Memory.** The software TLB inline costs the prototype 1.2 to 1.7 times against a fixed offset (kb and the cold
program's later passes), which the guest's address spaces can also have: the kernel's memory is the host's to map, so
a task's pages can be mapped where `base + guest address` finds them (the guest's RAM as a shared mapping; a view per
address space, filled like a TLB on the host's page faults and emptied by the kernel's flush calls). It is the largest
single step after the translator and the one with the most conditions: a signal or vectored exception handler in
generated code beside CoreCLR's own, `vm.max_map_count` on Linux (65,530 mappings by default, and a 4 KiB mapping each
for pages that are not neighbours in the guest's RAM), `MapViewOfFile3` placeholders on Windows, and a guest address
space of 2^48 bytes where an x64 process has 2^47. It stays optional: the software TLB is the default that works
everywhere.

**A code cache by physical page.** kwemu finds code again by virtual pc and checks it against the page it maps to.
A cache of the host's, keyed by the page of guest RAM and the offset in it, with pc-relative values formed from the
block's entry address instead of constants, serves every process that maps the page and every CPU (the code takes
its CPU's state in a register and holds no address of it). A third of the interpreter's instructions today run in
code that another process had compiled, and on two CPUs a tenth in code the other CPU had (What a cache of
translated code would take; What two CPUs could share). Upstream bounded this idea and rejected it for Wasm, where a
module cannot be shared between threads or kept in a file. Machine code can be both: written to a file by the
content of the page, it makes the first run of a boot as warm as the last one of the boot before, when 98% of what
ran interpreted was code the previous boot had seen, and it could be filled ahead of time for the files of a distro
image.

**The rest of the instruction set.** What the prototype stops at has to come, in the order in which it shows in a
profile of hand-backs: loads, stores and moves of FP and vector registers (kwemu's interpreter has them as ops for
a reason: `memcpy`), TPIDR_EL0, LSE atomics and LDAR/STLR (`lock`-prefixed instructions), exclusives (as a
compare-and-swap, like kwemu and QEMU), scalar FP (SSE2, with kwemu's softfloat for what the host's FP does not
give exactly), then AdvSIMD and the crypto extensions (the work the Wasm path already did once, in
`Vector128` terms). Under upstream's interpreter the instructions it has no op for are 0.1–1.6% of what Node, Bun
and Claude Code run. A call to the reference interpreter from native code would cost on the order of 100 ns (the
registers stored, native code left and entered again: assumed, not measured), so each percent of instructions left
to it adds about 1 ns to the average instruction, which is what the translated code itself costs. Coverage is most
of the work, and the fallback is what lets it be done one instruction at a time, each tested against kwemu's
reference in lock-step as the prototype is against Unicorn.

**Guests that compile their own code.** For .NET, Node.js and a browser, three things follow from the measurements.
Most of what such a guest runs while it starts is not its JIT's output but its JIT: a third to four fifths of the
SDK's commands is RyuJIT compiling inside the guest (`libclrjit.so`, with `libcoreclr.so` and the precompiled
framework around it), ordinary code from files, the same pages in every process, which is what the translator runs
at twice the speed of the modules and what the cache by physical page keeps from one process to the next. The code
such a JIT writes is new in every run and much of it runs a few times (.NET's first tier, V8's baseline code): for
that the cheap translation after a dozen executions is the whole point, where today it never reaches the threshold.
And a JIT's code that does get hot is code like any other, written through one mapping and run through another
(.NET's W^X) or announced with IC IVAU, which kwemu's rules above already cover exactly; what a guest JIT costs
this design is that its pages are dropped and translated again, at 0.15 µs an instruction.

**Other hosts.** The translator's back end is the only part that knows the host's instruction set. On an arm64 host
(Windows on Arm, macOS, Linux) the guest's instructions are the host's: a back end there copies most of them, with
the registers it needs for itself renamed, and rewrites only branches, pc-relative addresses, loads and stores (when
the guest's memory is not at a fixed offset) and system instructions. Such hosts could go further and run the
guest's code on the processor itself under the system's hypervisor interface (Windows Hypervisor Platform,
Hypervisor.framework, KVM), with the kernel still in CIL and each exception a VM exit; that is another project, and
it works only where the hypervisor is offered (not in most containers and virtual machines).

None of this ships native code: the engine writes machine code at run time from C#, as the runtime's own JIT does
and as the native spike did, so the README's "no native DLLs" holds. Where a process may not make code at all, and
for the instructions and hosts without a back end, today's path stays as it is: the kernel does not notice which
tier ran.

## What it could gain

An estimate for the SDK benchmark's boot of `dotnet-guest-performance.md` (31.6 G guest instructions, 9.1 M of them
distinct, 181 s of the kernel's thread now). Measured parts are those of the tables above; the rest is assumption
and said so.

| Part | Now | With the tier | From |
|---|---|---|---|
| Guest instructions in translated code | 47 s for 17.7 G in modules | 19–47 s for all 31.6 G | assumed 0.6–1.5 ns each: between kb's 0.3–0.4 ns and the cold program's 1.3–2.3 ns in its later passes |
| The interpreter | 104 s for 13.9 G | 2 s | each of 9.1 M instructions run about ten times at kwemu's 18–25 ns |
| Translating | 60–65 s of compiler threads beside the kernel's | 1–5 s on it | 9.1 M instructions at 0.12–0.19 µs, up to three times each |
| Instructions without native code yet | | 3 s and up | 0.1% of the instructions at 100 ns: assumes the coverage above is done |
| Checking and decoding blocks | 16 s | 2–3 s | only for what the interpreter runs |
| The kernel, the host's runtime and OS | 12 s | 12 s | unchanged |
| Together | 181 s | 40–70 s | 2.5 to 4.5 times |

What the estimate leans on, most uncertain first: that real code's instructions cost what the two benchmarks
bracket (indirect branches, system calls and short stays in generated code are in neither); that nearly all
instructions get native translations (each percent missing is some 30 s); that translations are not thrown away
much more often than the code changes (kwemu decodes a block 12 M times a boot for 0.65 M distinct ones; translating
that often would cost 20–30 s, which the cache by physical page is for). It counts neither translations kept across
boots nor a tier above the translator.

For other workloads the same numbers say: code that stays hot (the shell loop, awk, sort, gzip, crypto) about twice
as fast as kwemu's compiled code, before any SIMD work; a browser somewhere between that and the SDK's factor,
since a renderer both starts a great deal of code and settles into JIT-compiled loops; start-up of any program much
closer to its steady state than now.

## Steps

Each can be measured before the next, and the first decides whether the estimate holds.

1. **The translator as kwemu's compile tier, for integer code, on x64 Linux.** A patch to kwemu (a host import in
   place of its Wasm emitter, the threshold short, hand-backs by pc), the prototype's translator with kwemu's data
   TLBs inline, entry and exit from CIL as `Nunkernel.Runtime.Native` enters native code, and kwemu's reference
   interpreter for everything else. Lock-step against kwemu's interpreter in the tests. Measure the five shell
   workloads and the SDK benchmark, and count the hand-backs by instruction.
2. **Coverage by that count**: FP and vector moves, atomics, scalar FP, then AdvSIMD, until hand-backs are below a
   tenth of a percent on the SDK's commands and on a browser.
3. **The host's own dispatcher and code cache by physical page**, shared by processes and CPUs; then the cache in a
   file.
4. **The guest's memory at a fixed offset**, where the host allows it.
5. **An arm64 back end**; Windows for both (the calling convention at entry, `VirtualAlloc`, vectored exceptions for
   step 4).
6. **An optimizing tier** only if a profile after the others asks for one.

## What is not known

- How real code behaves: the prototype has run two kinds of synthetic integer code, nothing with a system call
  every few thousand instructions, a signal, a fault, or a JIT writing code as it goes. Step 1 is there to find out.
- The cost of leaving and entering generated code from the kernel's CIL at every `kw_run` (the native spike measured
  3 ns for an entry; how many a boot makes was not counted here).
- How much the guest's own JIT (RyuJIT in the guest, V8) defeats a cache by page content: its code is new at every
  run, at new addresses; it is 2% of the countdown today and translated cheaply, but it also invalidates.
- Whether a signal handler of the engine's own can live beside CoreCLR's on every host; step 4 depends on it and
  nothing else does.
- Windows on Arm and macOS: no measurement here is from an arm64 host.

## Reproducing

- `eng/a64x`: `dotnet build -c Release`, `bench/build.sh` (needs `gcc-aarch64-linux-gnu`), then
  `dotnet bin/Release/net10.0/a64x.dll [--soft-tlb] bench/out/kb.a64` or `... bench/out/cold.a64 16`;
  `--translate-all FILE` for the translator's speed; `--lockstep` with `libunicorn.so.2` on `LD_LIBRARY_PATH`
  (`pip install unicorn` brings one).
- The SDK workload: `bench/sdk-bench.sh /sdk /tmp/w` in the guest (`--mount artifacts/guest-sdk:/sdk:ro`), in a
  chroot of the unpacked Debian image under `qemu-aarch64-static` (binfmt_misc, flags `OCF`), and in the same chroot
  inside `qemu-system-aarch64` (`bench/qemu-system.py`, which expects Debian's `nocloud` arm64 image and ext4 images
  of the Debian root and of the SDK beside it).
- The benchmarks' sources are GPL-2.0-or-later where they come from unkernel (`bench/kb.c`; THIRD-PARTY.md).

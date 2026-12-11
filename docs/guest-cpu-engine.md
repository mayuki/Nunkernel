# A guest CPU engine on the host

Guest code (.NET, Node.js, a browser: programs that bring a JIT and a virtual machine of their own) ran slowly
under kwemu, and tuning kwemu's interpreter, its JIT and the host's compiler for it had not changed that much
(`dotnet-guest-performance.md` on the branches `claude/stoic-feynman-o5ngnw` and `claude/festive-davinci-6ox5zv`,
"the performance branch" below). This document is the study of whether a rewritten interpreter or another emulator
could, with effort and difficulty left out of the question, and the account of what was then built: **an engine
that translates the guest's AArch64 code straight to x64 machine code** (`kernel/cpu`, `--cpu-native`), first on
the host's side with kwemu left in place for what the engine does not run, then a part of the kernel that runs
everything itself (The engine alone, below), and now the only CPU of a kernel that is built without kwemu (A kernel
without kwemu, below). What was built for the way there, and is named in the sections before those two, is gone
again with kwemu: the option `--cpu-native` (the CLI takes and ignores it), the rewriting of a kernel with kwemu
as it is loaded (`KernelCpuHooks`), kwemu's interpreter behind the blocks (`NUNKERNEL_CPU_KWEMU=1`), and on the
host's side kwemu's JIT, which the comparisons are with.

## In short

- **The .NET SDK workload runs four times as fast** as with kwemu's JIT (160–165 s to 37–45 s for the
  benchmark script; a compiler run 10.6 s to 2.4 s; `dotnet build` 48 s to 11 s), and shell workloads 3 to 4
  times (1.7 times where the kernel does most of the work). Against kwemu's interpreter alone it is 10 to 20
  times. On the study's host QEMU's user mode took 120 s for the script, Nunkernel with kwemu 154 s and the x64
  SDK on the host itself 6.8 s; by the same proportion the engine is at about three times QEMU's speed and six
  times the native time (not measured side by side).
- **Node.js and a browser gain as much or more.** A script of Node.js 22 (its start, plain JavaScript, npm,
  OpenSSL through `crypto`, zlib, code compiled and run once, workers) takes 35.5 s with kwemu's JIT and 8 to 10 s
  on the engine. A headless Chromium 156 that loads pages of JavaScript, of DOM, style and layout and of a canvas,
  and takes a screenshot, takes 164 s and 22 s: twelve times for layout and ten for the screenshot, where the most
  code runs. What the programs print is the same on both, down to the checksum of the
  canvas after every drawing step and the bytes of the screenshot.
- **Speedometer** (3.1, one iteration, in Debian's headless Chromium, by the performance branch's scripts) scores
  1.03 on the engine and 0.18 with kwemu's JIT, 5.7 times in each round, and a run takes 58 s for 276 s; on two
  guest CPUs 1.74 and 0.30. A browser's processes take turns on a CPU hundreds of times a second, and a fifth
  of the engine's score is from bringing back, at each turn, what the address space had in use the turn before.
- **Not a new interpreter, and not another emulator of the usual kind.** kwemu's interpreter was already good at
  what only an interpreter can do, and QEMU 8.2 ran the workload no faster than kwemu did. What was missing was a
  tier that kwemu cannot have, because kwemu is Wasm inside the kernel and can only make more Wasm, which costs the
  host 12 ms a module to compile: machine code made from the guest's instructions themselves, in one pass, at a
  quarter of a microsecond an instruction, so that code is translated the first time it is reached.
- **All of the guest's instructions but a few hundred run as machine code** on the SDK workload (165 of
  28.8 G; 1,500 of Node's 15 G, half a million of the browser's 27.7 G): the integer set, the atomics, exclusives,
  floating point of scalars and of vectors, the AdvSIMD instructions and the crypto extensions that a profile of
  the interpreter's work showed for each of the three, each added by that profile.
- **The engine computes what the architecture says**, checked against Unicorn (QEMU's CPU) instruction by
  instruction: tens of millions of random tests with random registers and memory agree in every register, flag,
  FPSR bit and byte of memory. Where x64 and A64 differ (NaNs, the underflow flag) the translated instruction
  notices and leaves that case to kwemu's interpreter.
- **Several guest CPUs** (`--cpus N`, the SMP kernel) have an engine each: the SDK script takes on two CPUs what
  it takes on one (as it does with kwemu's JIT), the browser, with its processes and threads, a sixth less, and
  CoreCLR's runtime checks pass with its threads spread over them.
- **What a change gives is counted, not timed**: on hosts that others share a time varies by more than most
  changes give, so generated code can count the host instructions it runs, a number that is the same in every
  run (Counting host instructions). By it a third of the instructions are the look into the TLB, which is as
  short as it gets, and the guest registers that host registers hold are now chosen for each address space by
  what it runs: a long-lived Node.js process takes 3.5% fewer.
- **Windows on x64** has the same engine, as built: its entry by Windows' calling convention, its memory from
  `VirtualAlloc`, and, in a process with a shadow stack (CET), generated code without calls and returns of its
  own, which costs a tenth on the Node.js script. Those parts were run on Linux, on the Windows build of .NET
  under Wine among other ways, and not yet on a Windows machine (The engine on Windows).
- **An arm64 host** has a back end of its own, to a first stage (An arm64 host): there a guest instruction is
  a host instruction, so what works on registers is copied, what names memory or the pc is rewritten, and NZCV,
  floating point and vectors are the host's own. It was run on an emulated arm64 CPU and as an arm64 process
  under QEMU's user mode, where it computes what the x64 back end computes, in 2 to 4 host instructions a guest
  instruction for x64's 3 to 5 on the harness's kernels and 3.7 for 5.2 on a run of Node.js. On an arm64
  machine it has run on Windows on Arm; nothing was timed there.
- **The same engine with its blocks made as CIL for RyuJIT** (`NUNKERNEL_CPU_BACKEND=il`, and wherever the engine
  makes no machine code of its own: Blocks made as CIL, below) runs hot loops within a tenth or two of the machine
  code, regions of a loop's blocks faster, but a block costs 0.4 ms to make, a hundred times as much: so kwemu
  interprets code first, and hot blocks are compiled in regions in the background. Under the kernel that takes
  twice the machine code's time and two thirds of kwemu's JIT's. AdvSIMD's integer arithmetic is the runtime's
  portable vectors (`Vector128`), as fast as the machine code in vector loops.
- **kwemu's run loop is not called any more** (The engine alone, below). The engine has an interpreter of its
  own behind its blocks, with every instruction of the guest's CPU, and the host makes every event the kernel
  sees: the shell's workloads, Node.js's script and the SDK's script run without one call of kwemu's interpreter,
  on machine code and on CIL, in the time they took or less. Where a process can have neither machine code of
  the engine's nor dynamic methods the engine makes no blocks and interprets everything: at half the speed of
  kwemu's interpreter as it was built, and at about that interpreter's speed since it goes by a decoded form
  (The interpreter on a decoded form, below). What is left of kwemu is its code in the kernel's file, of which
  the flushes of its own TLBs still run.

## The engine as built

```text
kernel (Wasm → CIL)                               the kernel's CPU (kernel/cpu, C#)
  user_mode_loop()
    └─ kw_run(cpu, regs) ──► tier.run, rewritten ─► KernelCpu.Run:    machine code for regs.pc? made if not
         ▲                                            │
         │                                            ▼
         │                                  blocks of machine code, jumping to one another, until
         │                                    · a system call ───────────────► the event, made by the host
         │                                    · the budget does not cover the next block ─► the event, by the host
         │                                    · an access to a page the guest may not access so ─► the event, by the host
         │                                    · an instruction without a translation, or one that hands itself
         │                                      back (a NaN, a conversion that may not fit)
         │                                                                     ─► the engine's interpreter for it, then on
         │                                    · a word that is no instruction, a BRK, an exclusive access that is
         │                                      not aligned, a pc that is no code's ─► the event, by the host
         └── event (KW_EV_SYSCALL, _FAULT, _BUDGET, _ILLEGAL, ...) with regs exact
```

**How it is put in.** (How it was, into a kernel that had kwemu. The kernel has none now and calls the engine by
imports: A kernel without kwemu, below.) The kernel is `unkernel.wasm` as it is. With `--cpu-native`
(`LinuxMachineOptions.EnableGuestCpu`) its Wasm is rewritten before it is compiled (`KernelCpuHooks`, by function
name): kwemu's run loop (`tier.run`) becomes a call to the host, with its own body kept as another function that
the host calls when it wants kwemu to run something; `kw_set_pgd`, `kw_flush_tlb_all` and `kw_flush_tlb_range`
tell the host first. kwemu's JIT is off. Nothing of the kernel is patched or rebuilt, and without the option the
kernel is byte for byte what it was.

**The contract is kwemu's** (`include/kw_emu.h`): the register file where the kernel has it (`struct kw_regs`),
the instruction budget counted down by every instruction, events with the registers at an instruction boundary, page tables
(the Sv48 layout) that the CPU reads and never writes. The host walks them as kwemu does, and where an entry
lacks a bit the access is kwemu's, which raises the fault.

**The translator** (`Translator*.cs`) makes x64 from AArch64 in one pass over a block (the instructions up to the
first unconditional transfer, within a page), with no intermediate representation:

- Nine guest registers live in host registers, the others are operands in the register file. NZCV stays in the
  host's flags from the instruction that sets it to those that read it, and is stored only where a reader may not
  find it there (a look ahead through the page decides).
- Blocks jump straight to one another. Within a page that needs nothing; a jump to another page compares that
  page's slot first (below). A guest call is a host call and a guest return a host return, so the host predicts
  returns; other indirect branches go through a jump cache of 262,144 entries.
- A load or store looks its page up in a software TLB inline (65,536 entries for reads and as many for writes; an
  entry is the page's address and what to add). Accesses through one base register at small offsets, which is most
  of them (a frame, an object), are checked once for their whole range by the first of them, for stores if one
  of them is a store; the others only add (`Translator.Groups.cs`). A miss leaves generated code; the engine fills
  the entry and comes back, or finds that the guest may not make the access and has the host raise the fault.
- A load or store whose bytes lie in two pages has no host address. Such an instruction runs alone, on a window
  of the engine's into which the bytes around the page boundary were copied; what it changed there goes to the two
  pages afterwards, byte by byte (`CpuEngine.Bounce`).
- Floating point and vectors are the host's (AVX2, FMA): the V registers stay in the register file and XMM
  registers carry what an instruction works on. FPSR's cumulative flags are the host's MXCSR's, collected whenever
  generated code is left.

**When is a block's code right?** A block is made from one page of guest memory, and it may run while its virtual
page still is that page and the words it was made from are what the page holds. The first is a slot per virtual
page (2^20 of them, found by the low bits of the page's number) that the kernel's flushes empty and that generated
code compares before it enters a block of another page; the second is checked when the guest announces new code
(IC IVAU, which is translated: it ends its block and the engine checks the page), and when a slot is filled again
after something may have changed the page: a store that came to it by the engine, or a flush of the kernel's that
covered its address, which is how the kernel says that it wrote there itself. (A page whose blocks were compared
and that neither has come to since is what it was, and its slot is filled without the comparison: after a
change of the address space that is nearly every slot.) The check is one comparison of the page with what it held when its blocks were checked last: the engine
keeps a copy of a page whose blocks it has checked twice, and looks at the blocks one by one only when the page
differs from it (a block made from something else than the copy holds ends the copy's say, so that a page that
changes and changes back cannot keep code made in between). A store into a page that has blocks
empties the page's slots: the write TLB never holds a page while a slot of it is filled, so the first such store
leaves generated code, and after it the page is written as any other until its code is entered again, which
fills a slot and checks every block. The SDK script stores into 104,000 pages of code so, and a store costs what
any store costs. A JIT in the guest that writes its code through one mapping and runs it through another, as .NET
does, is covered because both mappings are the same page of memory.

**Exactness.** Whatever the engine runs it runs as the architecture says, and what its blocks cannot they leave
to an interpreter: the engine's own (The engine alone, below), and before that, or with `NUNKERNEL_CPU_KWEMU=1`,
kwemu's:

- An instruction without a translation ends its block; the interpreter runs it (and its neighbours without
  one) and the engine goes on behind it.
- An instruction can hand itself back before it has changed anything: an atomic access that is not aligned,
  floating point when FPCR is not zero (checked once a block), an FP result that is a NaN or the smallest normal
  number (where A64's rules for NaNs and for the underflow flag are not the host's), an access in two pages of
  which the guest may not access one (which of them faults, and what of the access happens before, is the
  interpreter's to say).
- An access to a page that the guest may not access so is a fault that the host raises as kwemu does, with nothing
  of the instruction done.
- Atomics and exclusives for one CPU: an instruction is atomic because nothing runs between its parts, and the
  monitor of LDXR and STXR is the engine's own, closed wherever the kernel clears kwemu's. For several, below.
- Saturating instructions set FPSR.QC themselves.

What is weaker than kwemu, and said in `KernelCpu`: a store into code takes effect when the code's page is
next entered from another page, at the next IC IVAU of it or at a flush of its mapping, not at the next
instruction: as on hardware, which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can
still read (flags that the code sets again before it reads them may be older ones). A slice of 4,096
instructions or more (the kernel's are of 200,000) may end before its budget is used up, by fewer instructions
than a block has: the host makes the event where the next block does not fit, instead of having kwemu run what is
left one instruction at a time; the budget that is left and the count of instructions are exact. An instruction
set option that kwemu has switched off is not switched off in the engine.

**Several CPUs.** An SMP kernel is an instance of the kernel per CPU on one memory, each in threads of its own, and
each CPU has an engine of its own here, with its own code, TLBs and slots (`KernelCpu.Seat`,
`CpuEnginePeers`); nothing of an engine is shared, so nothing in generated code is locked. What changes in the
code of such an engine:

- An atomic instruction is the host's: `lock cmpxchg` for CAS, `lock xadd` for LDADD, `xchg` for SWP, a loop
  around `lock cmpxchg` for the others. A store-exclusive is a compare-and-swap against what its load-exclusive
  read, so it fails when another CPU changed the bytes, but not when they changed and changed back: as in kwemu
  and QEMU.
- x64 orders memory accesses more strictly than A64 asks, but for a store and a later load. So STLR stores by an
  exchange, and DSB and DMB (other than the kinds that order only loads, or only stores) exchange with a word of
  the engine's, which leaves the flags alone; loads need nothing.
- An IC IVAU reaches every CPU, as on hardware: the engine that runs it tells the others the page, and each of
  them checks its own code of that page before it runs another block, because every block starts by reading a
  word that the others set. The same test reads the CPU's word of pending interrupts, as kwemu does at every
  block, so that another CPU's request (a TLB flush, which the kernel has every CPU do for itself) does not wait
  for the end of a slice.
- A store into code by one CPU is not seen by another before the IC IVAU: as on hardware.

**Address spaces that take turns.** The kernel gives the CPU another address space by `kw_set_pgd`, which
flushes everything: a slot or a TLB entry of one address space says nothing in another. But a browser is
processes that take turns, hundreds of times a second (41,000 times in a Speedometer run), and with empty TLBs
and slots at every turn each page touched again was a way out of generated code, a walk of the page tables and,
for a page of code, a comparison of the page with its snapshot: a quarter of that run. So the engine remembers
what each address space (up to 16 of them) had in its TLBs and slots when it left, and brings it back when it
returns (`CpuEngine.SwitchSpace`; the host tells a change of the address space from a flush of everything by the
CPU's `pgd`, which `kw_set_pgd` has stored when its flush arrives).

- Nothing about the mappings is taken on trust. The kernel's `flush_tlb_range`, `flush_tlb_page` and
  `flush_tlb_mm` compare the address space with the CPU's and do nothing when it is another (read in the kernel's
  Wasm): what the kernel changes in an address space that is away, no CPU is told. So every page brought back is
  looked up in the page tables again, as a miss would have looked it up, only without the way out of generated
  code and back. The walk keeps the last table of the 2 MiB regions it has walked since the kernel ran last
  (pages in use are neighbours), which every flush and every return from the kernel empties.
- A page of code comes back without the comparison with its snapshot when the page tables still have the same
  page of memory there and no store has come to it by the engine since all its blocks were compared last. A
  store into it from another address space comes by the engine, because the page is in no write TLB, and ends
  that as it always did; and a block made from the page afterwards, at whatever address, does not vouch for the
  blocks made before (the engine took the page for vouched for as soon as stores came by it again, which a new
  block alone brought about: a test has that case now). A flush of a range reaches the remembered code of every address space, and a flush of everything
  forgets them all: the kernel flushes on the CPU at hand when it writes into another address space's pages
  itself (a debugger's write). What is not noticed at the next turn any more is a page of code that the kernel,
  kwemu's interpreter or another CPU wrote while it stayed mapped, which hardware, too, leaves to the IC IVAU.
- Whether a page that was brought back is used again cannot be seen: that is the point of bringing it back. So
  each one is counted a turn older, and after as many turns as it is given it is not brought back; if it is in
  use it is asked for once more, and that says how it is used. Bringing a page back costs a walk of the page
  tables every turn (50 ns), asking for it a way out of generated code when it is used: four times as much for
  a page of data, a dozen times for a page of code, where it is a jump that leaves and little of what it needs
  is in the host's caches. So a page asked for within that many turns after it was let go is worth bringing
  back, and is given twice as many turns as before (from 2, or 4 for code, to 64); one asked for later, or for
  the first time, is given the few. With 16 turns for every page, as it was first built, a Speedometer run
  brought back 3,400 entries a turn in 4.2 to 5.1 s; now it is 1,950 a turn in 2.9 to 4.5 s, for which 1.1 M
  more TLB entries and 1.0 M more slots are asked for in the run (Leaving generated code, by what it costs,
  below: the run's score does not show the difference).
- A page that may be written comes back with one walk for both of its entries.

Generated code is called as any unmanaged function, with the runtime's transition: it runs for as long as a slice
lasts, and a garbage collection in the host must not wait for every CPU's thread to come back. It is entered
through `vzeroupper`. The host's own code may leave the upper halves of the YMM registers in use (the runtime's
copies and searches do), and generated code has 128-bit instructions in both encodings, with VEX and, for the SHA
extension, which has no other, without: while those halves are in use the CPU pays for every change between the
two. Before that, SHA-256 and SHA-1 in the guest took fifty times as long once some host code had run that left
them so (in Node's script, from its zlib step on), and kwemu's JIT was the faster of the two at hashing.

**What it runs.** All of the integer instructions; LDAR, STLR, LDAPR, CAS, SWP and the LD\<op\> atomics, LDXR
and STXR; loads and stores of B, H, S, D and Q registers in every addressing form; LD1.. LD4 and ST1.. ST4 of
registers and of single elements, LD1R; DC ZVA, the cache cleaning forms, IC IVAU, barriers, MRS and MSR of
TPIDR_EL0, NZCV, FPCR and FPSR, MRS of DCZID_EL0 and CTR_EL0, SVC. Scalar FP: arithmetic, fused multiply-add,
compares and conditional compares, conditional select, the conversions to and from integers (also of a value the
integer cannot hold: the range's end and "invalid", zero for a NaN, made away from the blocks, since a guest's
JIT converts what it has and looks at the result afterwards), SCVTF and UCVTF with a binary point, the rounding
instructions, the moves. AdvSIMD: immediates, DUP, INS, UMOV, SMOV, the logical instructions, add and subtract,
compares, maxima and minima, multiplication (also by an element, and with a sum), absolute differences, the
halving additions, the pairwise forms, saturating add and subtract, shifts by an immediate (also those that add
to the register, round, insert, or narrow with saturation) and by a register, the widening and narrowing
instructions, SQDMULH and SQRDMULH of words, ZIP, UZP, TRN, EXT, TBL of one register to four, CNT, REV, XTN and
the saturating narrows, the reductions of integers.
Vectors of floats: arithmetic, FMLA and FMLS, maxima and minima, comparisons, FABS, FNEG, FSQRT, the rounding
instructions, the conversions to and from integers of 32 bits (of 64: SCVTF and the FCVTs; of 32 also with a
binary point), FCVTL, FCVTN, FMUL, FMLA and FMLS by an element, FADDP of a pair, FMAXV and FMINV. FRINTA and FCVTAS round halves away from zero, for which the host has no mode: the
value is cut off, and one added where what was cut is a half or more, both steps exact. With the host's
extensions: AES (AES-NI), SHA-1 and SHA-256 (SHA-NI), PMULL (PCLMULQDQ). SHA-512 has none on the hosts at hand
and is rotations and sums in the scratch registers; SHA-3's four instructions are shifts of vectors.

Not yet: the pairs of exclusives and CASP, the estimates (FRECPE and kin), CRC32 and CRC32C, TBX, the saturating
instructions of 64-bit elements, MRS of the ID registers and of the counter. The interpreter is called for those
and for what is handed back: 12,000 times in the SDK script (165 instructions), 16,000 times in Node's (1,500),
133,000 times in a Speedometer run (98,000; before FCVTZS with a binary point, FADDP of a pair, SQRDMULH, TBL of
four registers and the saturating narrowing shifts were translated, which that run asked for: 2.0 M times). (Loads and stores in two pages were another 370,000 calls in the
SDK script before the engine ran them, nine in ten a Q register or a pair in the runtime's copying and clearing
of memory; the moves of NZCV, FPSR and FPCR, with which the runtime keeps them around its own work, 4,700.)

### Measured

Two hosts beside the study's, both 4 cores of a Xeon in a virtual machine with .NET 11. The engine was first
measured on one at 2.1 GHz, where kwemu's JIT takes 206 s for the SDK script (154 s on the study's host). The
numbers below are from another at 2.3 GHz, to which the work moved: kwemu's JIT takes 145 to 165 s there, and the
shell workloads two thirds of what they took. The rows of a table are from one session, the runs in turns.

The SDK script of the study (`dotnet --version`, csc on a small program three times, the program twice,
`dotnet new console`, `restore`, `build`, `build --no-incremental`, the built app), `--distro debian --mem 2048
--precompile`, seconds:

| | `--version` | csc (three runs) | The program | `new` | `restore` | `build` | `build --no-incremental` | The app | Whole script |
|---|---|---|---|---|---|---|---|---|---|
| kwemu (JIT) | 1.82 | 11.5, 10.9, 10.6 | 0.56, 0.50 | 10.2 | 18.4 | 48.3 | 46.9 | 0.31 | 160 |
| `--cpu-native` | 1.16 | 3.0, 2.3, 2.5 | 0.21, 0.16 | 2.6 | 4.1 | 10.6 | 11.5 | 0.08 | 38 |
| `--cpu-native --cpus 2` | 1.08 | 3.7, 2.6, 2.8 | 0.25, 0.17 | 2.6 | 4.2 | 10.7 | 9.9 | 0.09 | 38 |

In turns, kwemu's JIT took 160 and 165 s and the engine 42, 38, 45 and 37 s. A run's time varies by a tenth on
these hosts, and the host's own speed by as much within a day (hours before, the same builds of kwemu took 145 to
151 s, and 154 s on two CPUs), so what a change gives is measured by alternating runs of the code before and of
the change:

| Change | Before, s | After, s |
|---|---|---|
| Fewer exits: stores into code pages, faults made by the host, larger TLBs (the host at 2.1 GHz) | 59.1, 53.8, 49.8 | 55.1, 50.4, 48.2 |
| A page's blocks checked by one comparison; 2^20 slots | 53.0, 42.0, 48.4 | 35.4, 38.2, 40.0 |
| A group that stores checked once; an exit goes on with the block it looked up | 37.4, 46.5, 39.9 | 37.7, 41.9, 38.7 |
| A shorter look into the TLB, a group's addend kept; the end of a slice made by the host; the status registers translated | 46.1, 46.3, 46.0, 47.5, 42.3 | 42.7, 38.4, 40.6, 37.5, 42.9 |

(The third is within what the host varies by; so are accesses in two pages run by the engine, the larger jump
cache, registers of the file as memory operands, a page's own table of its blocks and accesses at addresses
known when a block is made, which were not measured so.) With more CPUs the script is no faster, with either: it
is mostly one thread's work, and each CPU's engine translates the code it runs for itself (21 M instructions on
four CPUs for the 10 M on one; 45 s there). One of five runs on two CPUs took 65 s, with 5 s more in the first
`dotnet --version` alone; six more starts of that did not show it again.

The five workloads of `docs/architecture.md` in the base shell, each one's third run, seconds:

| | Shell loop | awk | sort | md5sum of 32 MiB | gzip |
|---|---|---|---|---|---|
| kwemu's interpreter (`--no-jit`) | 1.98 | 11.4 | 4.16 | 0.86 | 2.60 |
| kwemu (JIT) | 0.41 | 2.36 | 0.94 | 0.15 | 0.84 |
| `--cpu-native` | 0.11 | 0.57 | 0.31 | 0.09 | 0.21 |
| `--cpu-native --cpus 2` (an earlier build) | 0.14 | 0.54 | 0.33 | 0.09 | 0.15 |

(On two CPUs the two programs of a pipe run at once.)

What the engine did for the SDK script on one CPU: 28.8 G instructions as machine code and 600 by the
interpreter in 12,000 calls; 1.34 M blocks of 10.5 M instructions translated in 3.7 s (0.35 µs an instruction with
everything around it), into 347 MiB of code and 180 MiB of stubs (35 and 18 bytes a guest instruction; a third
less for C programs); 6.7 M exits from generated code, of them 2.0 M to fill a TLB entry, 1.6 M for an indirect
branch the jump cache did not have, 1.2 M to link a jump, 0.76 M around the 0.38 M accesses in two pages and
0.14 M page faults; 403,000 page slots filled, for 129,000 of which the page's blocks were looked at one by one;
547,000 slices, each ended by the host. (When the engine was first measured: 12.9 M exits, 5.6 M of them TLB
fills, 2.0 M calls of the interpreter, and 1.4 M slot fills that each looked at every block.)

Where the host's time goes then (`perf`, the whole script): 63% in generated code, 18% in the host's managed code
(the engine's own work between blocks, of which looking blocks up is 1.5% and translating about 9%; the kernel in
CIL), 6% the host's kernel, 10% the runtime and its JIT (a quarter of that threads that spin while they wait for
their turn). Within generated code: a quarter is the TLB look-up with what a group adds to an address, a sixth
arrives at blocks (a branch the host mispredicted, code not in its caches: 53 bytes of x64 a guest instruction),
a seventh is the register file, an eighth the guest's memory itself, a sixth the instructions' own arithmetic. Nine
tenths of it is in 8,200 of the 1.3 M blocks, half of it in 1,500. A guest instruction costs 1.0 ns on average
there (1.1 ns on the host at 2.1 GHz, where kwemu and the shell workloads take half as long again: this code waits
for memory more than it computes), three times what it costs in a small hot loop.

### Node.js

Node.js 22.12 (`node-v22.12.0-linux-arm64` from nodejs.org, mounted into the Debian guest; V8 12.4),
`eng/a64x/bench/node/node-bench.sh`: the version, a one-line script, a script of plain JavaScript three times
(calls, maps, a sort, strings and a regular expression, JSON, typed arrays, promises), `npm --version`, `npm ls
-g`, hashes, AES-GCM, an EC key pair with a signature and PBKDF2 over 8 MiB through `crypto`, gzip and brotli,
3,000 functions made from text and run twice with a tokenizer over its own source, and two workers with the main
thread on a shared counter. `--distro debian --mem 2048 --precompile`, seconds:

| | Version | One line | The script (three runs) | `npm --version` | `npm ls -g` | crypto | zlib | Compiling | Workers | Whole |
|---|---|---|---|---|---|---|---|---|---|---|
| kwemu (JIT) | 0.18 | 0.45 | 2.85, 2.07, 2.08 | 1.89 | 11.4 | 1.19 | 7.87 | 3.93 | 1.39 | 35.5 |
| `--cpu-native` | 0.16 | 0.45 | 0.95, 0.52, 0.51 | 0.57 | 3.0 | 0.28 | 1.46 | 0.54 | 0.32 | 8.9 |

Four runs on the engine took 8.2 to 9.9 s (`npm ls` alone 2.5 to 3.5 s: it reads many small files through the
mounted directory). Every step prints the same on both. The engine ran 15.1 G instructions as machine code and
1,500 by the interpreter in 16,000 calls; 225,000 blocks of 2.4 M instructions were translated in 1.0 s; of 1.5 M
exits 0.44 M filled a TLB entry, 0.40 M linked a jump and 0.11 M were indirect branches.

When Node first ran on the engine the script took 9.5 s without the step that lists npm's packages, with 9.8 M
instructions interpreted in 7.7 M calls and 279,000 handed back; three kinds of instruction were nearly all of
it. V8 converts a double to an integer by FCVTZS and looks afterwards whether the result is the range's end
(273,000 hand-backs of such values). OpenSSL uses the SHA-512 instructions when the CPU says it has them, as
kwemu's does (7.3 M calls), and its ChaCha20 and Poly1305 are NEON code with multiplications by an element and
SLI (9.8 M calls for 8 MiB). The parts of the crypto step, and some more of OpenSSL's own machine code, in
milliseconds (`crypto-parts.js`; 8 MiB each for the hashes and ciphers):

| | SHA-256 | SHA-1 | SHA-512 | MD5 | SHA3-256 | AES-256-GCM | ChaCha20-Poly1305 | PBKDF2, 20,000 rounds | RSA-1024 key |
|---|---|---|---|---|---|---|---|---|---|
| kwemu (JIT) | 131 | 60 | 222 | 41 | 55 | 187 | 289 | 148 | 289 |
| `--cpu-native` | 26 | 12 | 38 | 18 | 40 | 33 to 49 | 47 | 19 to 27 | 73 |

(Before `vzeroupper` at the entry of generated code, SHA-256 took 1,338 ms and SHA-1 314 ms in every process after
the zlib step: see above.)

### A browser

Chromium 156 as Debian 13 packages it (`chromium-headless-shell`): the 87 packages it needs beyond those of the
guest's image, unpacked on the host into a directory that the guest mounts (`eng/a64x/bench/browser/fetch.sh`;
nothing is installed in the guest), run with `--headless --no-sandbox --disable-gpu`, so Skia draws in software.
`browser-bench.sh` loads five pages from files, each in a browser started anew, and prints what the page's script
left in the document: a page with one line of script; plain JavaScript (as Node's script, in a page); the DOM,
style and layout (1,500 flex rows, a grid of 1,200 cells, 150 justified paragraphs, a table from markup,
selectors, twenty changes of width each followed by a layout, computed styles); a canvas (400 translucent
circles, gradients, 300 stroked curves, rotated text, scaled images, a blur) whose pixels are hashed after every
step; a screenshot of the layout page at 1280 by 2000 as PNG; and the JavaScript page again. `--mem 3072`,
seconds:

| | One line | JavaScript | DOM and layout | Canvas | Screenshot | JavaScript again | Whole |
|---|---|---|---|---|---|---|---|
| kwemu (JIT) | 4.96 | 9.12 | 65.4 | 6.36 | 69.3 | 8.28 | 164.1 |
| kwemu (JIT), `--cpus 2` | 3.37 | 8.90 | 57.8 | 5.35 | 72.2 | 6.83 | 155.0 |
| `--cpu-native`, before the instructions below | 4.18 | 3.61 | 8.94 | 4.11 | 10.5 | 3.15 | 34.7 |
| `--cpu-native` | 4.49 | 3.14 | 7.24 | 1.78 | 7.87 | 2.44 | 27.2 |
| `--cpu-native --cpus 2` | 4.14 | 2.59 | 5.83 | 1.39 | 5.92 | 2.97 | 23.1 |
| `--cpu-native`, address spaces remembered | 4.10 | 2.62 | 5.56 | 1.38 | 6.51 | 2.13 | 22.5 |
| the same with `--cpus 2` | 4.37 | 2.54 | 5.71 | 1.48 | 5.81 | 1.86 | 22.0 |

(A second run on the engine: 27.1 s. The last two rows are of the engine as it is since it remembers what an
address space had in use, above: the script changes the address space 13,000 times.) The numbers the pages compute, the five checksums of the canvas and the
459,072 bytes of the screenshot are the same in every row. A browser's start is a second faster at most: it is
many processes that each map 200 MB of code and run little of it. The pages that run the most code gain most,
because kwemu compiles what stays hot and interprets the rest, and a layout or a screenshot is a great deal of
code that each runs a few times.

On its first run there the engine left 88 M instructions to the interpreter, in 31 M calls: Skia rasterizes
with vectors of four singles (FADD, FMUL, FMLA, FMIN, the comparisons, UCVTF and SCVTF, FCVTZS), Blink rounds
halves away from zero wherever it places something (FRINTA, FCVTAS) and counts its layout units in 64ths (SCVTF
with a binary point), and the rest was SQADD and SQSUB of 32 bits, SHLL, MLA, UABD, the pairwise widening sums
and ST3 of single bytes. With those translated the engine ran 27.7 G instructions as machine code and 0.5 M by
the interpreter in 357,000 calls (FCVTZS with a binary point, CRC32, FADDP of a pair, FMAXV and FMINV), and
handed 29,000 back (a third of them divisions of two singles, most of the rest stores). 448,000 blocks of 5.4 M
instructions were translated in 2.1 s into 137 MiB of code and 74 MiB of stubs. Of 10.5 M exits from generated
code 5.2 M filled a TLB entry and 2.6 M linked a jump; 2.8 M page slots were filled. The kernel flushed the
mappings 31,000 times: a browser is processes that take turns, and after each turn the TLBs and the slots fill
again.

### Speedometer

The performance branch measured a browser by Speedometer (`dotnet-guest-performance.md`, Another workload: a
browser), and its scripts are here now (`eng/browser-bench`, from df62ee3 of `claude/stoic-feynman-o5ngnw`, with a
host kind `engine` for `--cpu-native`). The method is that document's: Debian's `chromium` (156.0.8078.129, the
whole browser with `--headless`, not the headless shell of the section above) installed by apt on a data disk that
every run attaches with `--snapshot`; the Speedometer tree mounted and served on the guest's loopback by
`sp-run.py`, which starts the benchmark when the page is ready and takes its metrics; one iteration of the twenty
default suites; `--mem 2048`, one guest CPU; the hosts in turns, three rounds. One thing differs. That document
ran Speedometer's main at 693a8c6, a checkout of WebKit's repository, which this work could not read; the tree
here is Speedometer 3.1 as browserbench.org publishes it, the same twenty suites by name, made by running the
benchmark once on the container's own Chromium with `SP_UPSTREAM` (then `sp-run.py` keeps every file the run
asks for). So the scores are not that document's, and only the rows of this table compare:

| Host | Runs | Score | Against kwemu's JIT | To the page ready | A run, boot included | Host's peak RSS |
|---|---|---|---|---|---|---|
| kwemu (JIT) | 3 | 0.178 (0.175–0.186) | 1 | 18.2 s | 278 s | 1,325 MiB |
| `--cpu-native` | 3 | 0.794 (0.751–0.876) | 4.45 | 7.8 s | 72 s | 2,126 MiB |
| kwemu (JIT), `--cpus 2` | 2 | 0.302 (0.297–0.306) | 1.69 | 7.9 s | 163 s | 1,479 MiB |
| `--cpu-native --cpus 2` | 2 | 1.522 (1.465–1.580) | 8.54 | 6.6 s | 44 s | 2,833 MiB |
| Chromium 158 on the container itself (Playwright's x64 build) | 3 | 16.1 (15.9–16.2) | 90 | 0.2 s | 3.6 s | |

The score is 1000 divided by the geometric mean of the suites' times in ms. Within each round the engine's score
is 4.29, 4.31 and 4.72 times kwemu's. By suite it is 3.2 (TodoMVC-Svelte-Complex-DOM) to 6.4 times
(Charts-chartjs) as fast; the three suites with charts, the two news sites and TodoMVC-Lit gain more than five
times. Emulated, the browser runs at a 20th of its speed on the container itself on the engine and at a 90th on
kwemu's JIT. The engine's host takes 0.8 GiB more: a run's code and stubs are 546 MiB, and the TLBs and slots are
tables of fixed size. On two guest CPUs both score nearly twice as much, the engine 4.8 and 5.3 times kwemu's in
the two rounds: the browser's processes run side by side, and change places less often.

What the engine did in a run (on one CPU, as it was for the table above): 41.0 G instructions as machine code
and 2.7 M by the interpreter in 2.0 M calls (FCVTZS with a binary point 0.77 M, FADDP of a pair 0.44 M, SQRDMULH
by an element 0.36 M, TBL of four registers 0.18 M, SQRSHRN 0.09 M: all translated since, which leaves 133,000
calls), 110,000 handed back (divisions of two singles and sums of doubles whose result is a NaN, mostly); 1.1 M blocks of 13.1 M instructions translated in 4.6 s into 352 MiB
of code and 194 MiB of stubs; 19,700 blocks invalidated and 5,000 pages of code stored into, which is V8 writing
its own code. And 36 M exits from generated code, four times as many for an instruction as in the SDK script:
15.2 M to fill a TLB entry, 10.4 M to link a jump, 4.1 M indirect branches, with 12 M page slots filled.

Those exits are what a browser's processes cost. The kernel changed the CPU's address space 41,000 times in the
run (630 times a second; beside that it flushed 540,000 ranges of 1.5 pages on average, which cost little, and
everything 2,800 times), and each change empties the TLBs and the slots: 370 TLB entries and 300 slots are then
filled again, each slot with a walk of the page tables and a comparison of the page of code with its snapshot. A
profile of the host puts 49% of a run in generated code and 46% in the host's managed code, where the SDK script
has 63% and 18%: the comparison of pages alone is 7%, finding blocks and pages by their tables 10%, and with the
walks and the bookkeeping of the TLB about a quarter of the run follows from the switches.

That is what the engine remembers address spaces for (Address spaces that take turns, above). The engine before
and after, in turns:

| | Runs | Score | To the page ready | A run, boot included | Exits from generated code | TLB fills | Slots filled |
|---|---|---|---|---|---|---|---|
| One CPU, before | 3 | 0.854 (0.755–0.915) | 7.3 s | 70 s | 37.3 M | 16.0 M | 12.6 M |
| One CPU, after | 3 | 1.032 (1.005–1.067) | 6.1 s | 56 s | 15.6 M | 5.0 M | 2.2 M |
| Two CPUs, before | 3 | 1.592 (1.502–1.742) | 5.9 s | 41 s | 30.9 M | | |
| Two CPUs, after | 3 | 1.741 (1.632–1.801) | 5.8 s | 38 s | 16.7 M | | |

Within the rounds the score is 1.10 to 1.36 times what it was on one CPU (1.21 on average) and 1.03 to 1.18
times on two (1.09). In a run on one CPU 113 M entries are brought back in 5.1 s.

And the engine as it is now (with the instructions that these runs still left to the interpreter translated, too)
against kwemu's JIT once more, two rounds in turns on one CPU: 1.035 (1.019 and 1.051) for 0.181 (0.179 and
0.183), 5.7 times in both rounds, and a run of 58 s for 276 s. By suite it is 4.6 (TodoMVC-JavaScript-ES5) to 7.6
times (Charts-chartjs, TodoMVC-Svelte-Complex-DOM) as fast. On two CPUs, by the rounds above, 1.74 for 0.30.

### Leaving generated code, by what it costs

A build with a clock at the engine's entry (not in the repository) says what a way out of generated code costs:
the time from when generated code is left to when it is entered again within a run, by the reason it was left
for. The engine as it was before this section's changes, a Speedometer run, the SDK script and the Node.js
script:

| Left to | Speedometer | | SDK | | Node.js | |
|---|---|---|---|---|---|---|
| link a jump | 2.40 M at 1.9 µs | 4.5 s | 0.54 M at 0.7 µs | 0.37 s | 0.23 M at 0.7 µs | 0.16 s |
| follow an indirect branch | 1.01 M at 1.4 µs | 1.4 s | 0.97 M at 0.6 µs | 0.54 s | 0.07 M at 0.7 µs | 0.05 s |
| fill a TLB entry | 6.09 M at 163 ns | 1.0 s | 1.60 M at 236 ns | 0.38 s | 0.37 M at 147 ns | 0.05 s |
| have a block made again in its plain form (a group's range in two pages) | 80,000 at 8 µs | 0.65 s | 47,000 at 8 µs | 0.37 s | 19,000 at 8 µs | 0.14 s |
| hear of new code (IC IVAU) | 0.19 M at 250 ns | 0.05 s | 0.53 M at 590 ns | 0.31 s | 0.06 M at 150 ns | 0.01 s |
| copy an access in two pages | 0.77 M at 160 ns | 0.12 s | 0.37 M at 205 ns | 0.08 s | 0.14 M at 93 ns | 0.01 s |
| Together | of a run of 56 s | 7.7 s | of 44 s | 2.0 s | of 8.8 s | 0.4 s |

(Ways out that end the run are not in it: a block that had to be made, a fault, a system call.) Beside that a
Speedometer run spends 5 s on bringing back what its address spaces had in use. What the counts behind the
table said, and what was done:

- **A jump to code that was not made yet left twice.** The run ended for the block to be made, and the next run
  entered the block without the jump being linked: the jump left again to be linked. Of the SDK script's 1.06 M
  ways out for a link, 0.34 M were such second ones, and of its 1.66 M for an indirect branch, 0.87 M found a
  block that was there and not in the jump cache. Now a block is made inside the run, and the jump that asked
  for it is linked, or the jump cache filled, in the same way out.
- **In the browser most jumps that leave were linked.** Of the 3.2 M ways out for a link in a Speedometer run,
  1.63 M were jumps into another page whose slot was empty after a change of the address space, and 0.46 M
  indirect branches likewise. Each cost 1.3 µs: a walk of the page tables (90 ns: they are not in the host's
  caches then), the page looked up by its address and its memory in a table (320 ns), and the page compared
  with its snapshot (850 ns, 8 KiB of memory that is not there either), then the block looked up and the jump
  written again as it was. Now the slot's own page of before is tried first; the page is not compared when
  nothing can have changed it (When is a block's code right?, above); and a jump that was linked for the page
  that its slot holds again goes on where it leads, with nothing looked up or written. Such a way out takes
  0.6 µs with the clock's own share, where it took 1.0 µs with the first two alone.
- **How long a page is brought back for** is learned page by page (Address spaces that take turns, above).

Before and after in turns, as the hosts allow it to be seen (their runs differ by a tenth):

| | Before | After |
|---|---|---|
| SDK script: ways out of generated code | 6.04 M, 5.83 M | 5.14 M, 4.97 M |
| of them for a link, for an indirect branch | 1.13 M, 1.60 M | 0.75 M, 1.26 M |
| SDK script, s | 37.8, 38.6 | 42.7, 40.4 |
| Node.js script: ways out | 1.34 M | 1.23 M |
| Node.js script, s | 9.07, 9.55 | 8.90, 8.87 |
| Speedometer, score (three rounds) | 1.125 (1.062, 1.213, 1.100) | 1.114 (1.148, 1.115, 1.080) |
| Speedometer: entries brought back, and the time of the changes of address space | 110 to 114 M, 4.2 to 5.1 s | 63 to 64 M, 2.9 to 4.5 s |
| Speedometer: TLB fills, slots filled | 5.0 to 5.3 M, 2.1 to 2.2 M | 6.1 to 6.4 M, 3.0 to 3.2 M |

The counts moved; the times and the score did not, beyond what two runs of one build differ by. By the clock's
account a Speedometer run has a second or two less outside generated code, of fifty. (The SDK script's two runs
after are slower than its two before, step by step without a pattern, with a sixth fewer ways out: that is the
host's doing, as far as can be told.)

**TLB entries that push each other out.** One of the Node.js runs above filled 10.5 M TLB entries where the
others fill 0.26 to 0.9 M: two pages in use by turns whose numbers end in the same 16 bits, so that each took
the other's entry at every access (the run was 0.5 s slower). That is the usual case writ large: in three more
runs, 40 to 58% of the fills took the place of another page's entry, and half of those the place of the page
that had just taken theirs. A TLB of 2^18 entries has a tenth of those conflicts (200,000 fills a run for
300,000 to 640,000), and without large pages on the host the script is 4% slower with it (three runs in turns:
9.6, 9.2, 9.8 s for 8.8, 9.3, 9.3), since its entries are spread over four times as much of the host's memory;
with large pages it is neither faster nor slower. Not changed, then: see What is left.

### Counting host instructions

A change to the translator that gives a few percent cannot be seen in a time on these hosts. `kb`, seven integer
benchmarks without a kernel (`eng/a64x/bench`), takes 1.4 s of nothing but CPU, and in twelve runs each part's
time in the faster half of the runs was 3 to 28% above its best, the slowest run's 32 to 144%. The hosts have
no hardware counters either (`perf stat` says `<not supported>`). So generated code counts for itself
(`NUNKERNEL_CPU_COUNT=1`, `CpuEngineOptions.CountHostInstructions`): the assembler counts the instructions it
writes, and each stretch of a block adds to a counter how many its own code has, by three instructions that are
not counted and leave the host's flags alone. What is written aside for what rarely happens (a miss, a
saturation) is not counted, and an instruction that a taken forward jump skips is. A disassembler's count of
the generated code agrees with the assembler's (`A64X_DUMP`: 7,113 instructions of `kb`'s blocks and the ways in
and out, 8,064 with the counting).

The number is a property of the guest's code and its path: `kb` takes 12,356,389,499 host instructions for its
2,934,488,591, 4.2107 each, in every run. Under the kernel a program's path varies a little with time, and the
number with it: the Node.js script took 4.612, 4.627, 4.636, 4.636 and 4.640 in five runs, so a change of half
a percent shows in two runs each way. `-v` prints it, as does `eng/a64x`; `eng/a64x/bench/count.sh` prints `kb`'s
by part for one checkout or several. By it:

| Host instructions a guest instruction | Software TLB | At a fixed offset (no TLB: `--fixed-offset`) |
|---|---|---|
| `kb`, all | 4.21 | 2.81 |
| mem, fib, sha | 4.18, 4.50, 3.05 | 2.03, 3.82, 2.58 |
| interp, sieve, sort, hash | 5.24, 4.04, 3.65, 4.65 | 3.49, 2.19, 2.34, 3.23 |
| The Node.js script | 4.63 | |
| The SDK script | 5.13 | |
| Speedometer | 4.86 | |

**The look into the TLB, counted.** A third of `kb`'s host instructions are the TLB's (and 0.32 s of its 1.35:
that much a fixed offset is faster, where nothing shares the host). In the Node.js script a guest instruction
makes 0.154 single looks of seven instructions (0.045 for an access with a register offset, 0.071 for one
through a register that the block uses once, 0.008 through SP or the frame pointer, 0.031 for pairs, vectors and
exclusives) and 0.043 checks of a group, nine instructions (half of them through SP or the frame pointer):
1.47 of its 4.63 host instructions. A look is as short as it gets (The hot blocks, below), and the looks that
are left are for pointers that were just loaded: what the count says could still go is small. A group's
addend not stored where no access reads it back made no difference that two runs show, and was dropped; an
entry for the stack's page would save three instructions of 0.02 checks, 1.4%. Without the TLB, by the host's
own page tables, a third of the instructions would go: that is another engine.

**The registers.** What the count did show is the choice of the nine guest registers that host registers hold.
How often a guest instruction refers to each register, by counters in generated code for one run:

| | Most referred to |
|---|---|
| The Node.js script | x2 0.21, x1 0.19, SP 0.17, x0 0.15, x3 0.10, x5 0.10, x4 0.10, x19 0.06, x6 0.06, x20 0.05, x7 0.05, x30 0.04 |
| The SDK script | x8 0.30, SP 0.22, x9 0.17, x0 0.15, x10 0.09, x19 0.07, x30 0.07, x29 0.07, x1 0.06, x11 0.06, x20 0.06, x22 0.05 |

V8's code keeps its values in the argument registers, .NET's in x8 to x11, and the engine's nine (SP, x0, x1,
x8, x9, x19, x20, x2, x10) were chosen on the SDK script. With its own nine the Node.js script takes 4.40 host
instructions for 4.64 (5.1% fewer), the SDK script 5.09 for 5.13 (0.9%), and the SDK script with Node's nine
5.55 (8.1% more). So the choice is made **for each address space** (`CpuEngineOptions.AdaptRegisters`, on under
the kernel; `NUNKERNEL_CPU_ADAPT=0` for one choice as before):

- A register map is a choice of registers with its own ways into generated code and out of it (they load and
  store just those registers). A page's code is made for a map, and again for every other map it runs under:
  blocks enter each other within one map only. A change is made between two runs of generated code, when every
  guest register is in the register file, and empties the slots, so that no block of the map before is entered.
- What an address space's code refers to is taken from the blocks its slices of time end at: slices end after
  so many instructions, so those are the blocks that run, as often as they run. (What the code refers to as it
  is made says something else. A runtime's own code is made once and left, and the code it compiles runs: by
  that count the SDK script was given maps that cost it more instructions than the first.)
- A change costs the address space's code, which is made again as it is reached: 20,000 blocks for a Node.js
  process, 0.1 s, where the better map gives a fortieth of the time after it. So an address space's map is
  looked at when it has run 8 G instructions, then after four times as many, and changed when another would
  hold 5% more of the references (and more for every change before). Looked at after 0.2 G, the Node.js script
  had 3.7% fewer host instructions and twice the blocks to make, 0.9 s for its 9; after 2 G, 1.3% fewer and
  0.35 s more.
- A new address space takes the map that others settled on, once 32 of its blocks are of pages that only
  address spaces with one and the same map have run (a program started again, at other addresses; the pages
  every program runs, a C library's, say nothing). That costs the few blocks made until then.

With that: a Node.js process that runs the script's JavaScript thirty times over (43 G instructions) takes 4.79
host instructions for 4.96, 3.5% fewer, for 52,000 blocks made again in 0.07 s, its map changed at 8 G and at
32 G. The Node.js script itself and the SDK script are as they were: the one's processes are short, and for the
other's the first choice is within a percent of the best, so no map is changed. Nor does a Speedometer run
change by it: with the look after 2 G one address space of the browser changed its map, and the run took 4.848
host instructions for 4.857.

### The hot blocks

What a second pass over the code that stays hot could gain was measured before one was built: a profile's samples
laid on the blocks of the code cache (`NUNKERNEL_CPU_DUMP`), and for one run counters in generated code. Nine
tenths of generated code's time is in 8,200 of the 1.3 M blocks, 4.9 MB of code. Those blocks:

- **are short**: 20 guest instructions on average. Of their instructions 27% are loads, 13% stores, 14%
  conditional branches, 20% arithmetic, 10% moves and 9% compares; one in twenty ends the block (a call, a return,
  a jump). The script's hot code is not loops over arrays: it is calls, and pointers followed.
- **take 4.9 host instructions for a guest instruction** (5.2 before the changes below; the table is of 4.92):

  | Host instructions a guest instruction | For |
  |---|---|
  | 1.7 | The look into the TLB: 0.24 looks a guest instruction, seven instructions each |
  | 0.15 | What a group's check found to add, kept for its other accesses |
  | 0.65 | Moves between host registers and the register file |
  | 0.29 | The budget: its check at a block's start and its count stretch by stretch |
  | 0.21 | NZCV stored where a later reader may not find it in the host's flags, and read back |
  | 0.17 | The jump cache |
  | 1.8 | The guest's own work: its memory accesses (0.47), arithmetic, moves and branches |

- **look into the TLB for half of their loads and stores** (0.24 of 0.40): a pointer that was just loaded is
  another page to ask for, and no access before it has asked. By base register: 22% of the accesses are through
  SP and 5% through the frame pointer, 49% through the other registers that have a host register, 23% through
  registers of the file.

What followed from it:

- **Kept.** The index of the TLB's entry by RORX (one instruction for a copy and a shift), and a group's addend
  left in RCX between two accesses of the group that follow each other: 5.20 to 4.92 host instructions. Then the
  accesses at addresses known when a block is made: 16% of the single accesses' looks are through a register
  whose value the block's own code has just fixed (ADRP and ADD, MOVZ and MOVK: statics, the cells code calls
  through), and there the entry's place and the page to compare are constants, four instructions for seven: 4.88.
- **Tried and not kept.** A group through SP is in the page of the group through SP before it 98 times in 100
  (97 for the frame pointer; for single accesses 93 and 95; through any register 82 for groups and 49 for single
  accesses, 16 through X8, which carries one pointer after another). An entry for that page saves three of a
  check's nine instructions. Its first form took an address at the top of the address space for a page while the
  entry was empty (`eng/a64x --fuzz` found it at once); the exact form, with the limits in memory and zero while
  the entry is empty, came to 4.89 from 4.92 and was dropped.
- **Registers.** The nine guest registers with a host register cover 64% of the hot blocks' references to
  registers, the best nine by that count 66%, eleven 72%. A block's own best nine would cover 91%, but a block
  that borrows a host register stores and loads on its way in and on every way out: about four moves, for a
  register that a block of 20 instructions refers to three times.

So a second pass over a hot block or loop has little to take away here. What costs is one look into the TLB for
every pointer followed and one block's worth of bookkeeping for every 20 instructions, and neither depends on
how well a block is translated.

### Tested

- **Against Unicorn, instruction by instruction** (`eng/a64x --fuzz`): tests of one to eight instructions, random
  words of every class or the words that workloads ran, with random registers (pointers, edge values, the FP
  values that FP has rules for) on random memory, run by the engine and by Unicorn 2.1's `max` CPU; then every
  general register, SP, pc, NZCV, FPSR, every V register and the memory must be equal. Tens of millions of tests
  pass in each mode (flags always stored, or stored where needed). The first runs found encodings that the
  translator took and the architecture does not have, a compare with an immediate taken for a copy of the stack
  pointer, and the conversions' flags; Unicorn's own errors found on the way (LDSMAX and LDSMIN of less than 64
  bits compared without the sign) are left out of the tests.
- **The count and the register maps**: generated code's count of its host instructions is the same in every
  run of a program and leaves its results as they are; a loop over registers that the first map leaves in the
  register file has its map changed by what runs, computes the same and takes fewer host instructions, and a
  second address space that runs the same page at another address takes that map with its first block. The
  unit tests and the random tests against Unicorn also pass with the map looked at every few dozen
  instructions (`NUNKERNEL_CPU_ADAPT=1 NUNKERNEL_CPU_ADAPT_AFTER=20`), and with the count on.
- **Without Unicorn** (`tests/Nunkernel.GuestCpu.Test`): the same random tests replayed against the digests of
  runs that Unicorn agreed with (also as a CPU among several runs them: `--shared`), and small programs for what
  the engine does where it stops: the budget, hand-backs, faults, the monitor, jumps to code not made yet (which
  leave once, for the block and the link together), code that changes (also where the
  page changes and changes back between two looks at it), pages mapped anew, accesses in two pages that are not
  neighbours in memory.
- **Address spaces** (`AddressSpaceTests`): what one had in use comes back with it, and is not asked for again;
  a mapping the kernel changed while its address space was away is followed, for data and for code, and a page
  that is gone faults; code stored into from another address space, or written by the kernel with a flush of its
  range, is compared again, and code made from a page after a store through another mapping does not vouch for
  the page's older code; a page not asked for in many turns is forgotten, one asked for again as soon as it was
  let go is brought back for twice as long each time, and one used now and then is not brought back every turn.
- **Several CPUs** (`SeveralCpusTests`): two engines on one memory in two threads count together with LDADD, with
  a loop of LDXR and STXR, with CAS and with LDSET, and lose nothing; code that one announces is made again by the
  other, also while the other runs it in a loop that never leaves generated code.
- **Under the kernel** (`tests/Nunkernel.Test/GuestCpuTests.cs`): a shell workload against kwemu's interpreter,
  processes on two CPUs against one, and CoreCLR's runtime checks (threads, tasks, GC, exceptions, its JIT, SIMD,
  crypto, files, processes, sockets) on one CPU and on two.
- **Whole programs against kwemu** (by hand, with the scripts of `eng/a64x/bench`): every step of the Node.js
  script prints on the engine what it prints with kwemu's JIT, and so does the browser, whose canvas is hashed
  after each of five drawing steps and whose screenshot is the same file byte for byte: floats in vectors,
  rounding, conversions and blending, as a rasterizer strings them together.
- Lock-step against Unicorn on whole programs (`eng/a64x --lockstep`), as the prototype had it.

### The engine on Windows

The translated code is the same bytes on Windows as on Linux. What differs is around it, all of it in
`CpuEngine`:

- **The entry.** Managed code calls the engine's entry as an unmanaged function. Windows passes its four
  arguments in RCX, RDX, R8 and R9, and has the callee keep RSI, RDI and the vector registers from XMM6, where
  the System V convention passes in RDI, RSI, RDX and RCX and keeps none of those. Generated code holds guest
  registers in RSI and RDI and uses XMM0 to XMM7, so the Windows entry pushes two registers more and saves XMM6
  and XMM7, and the exit puts them back. Generated code calls nothing of the host's, so that is all of the
  convention it meets.
- **Memory** is `VirtualAlloc`'s. Windows counts committed memory against the system's limit whether it is
  touched or not, so the code cache (a gigabyte for each guest CPU) is reserved, and committed four megabytes at
  a time ahead of what is written. Large pages are not asked for: Windows gives them to processes that hold the
  privilege to lock memory.
- **The host's stack.** A guest call is a host call, and its return address is on the host's stack, a megabyte
  deep at most. A Windows thread's stack ends where it was reserved to, so the entry also keeps above a floor
  taken from the thread's own limits (`GetCurrentThreadStackLimits`); guest calls deeper than that start the
  stack of return addresses anew, as they do at the megabyte.
- **Shadow stacks.** Since .NET 9 an app's executable is marked as compatible with CET, and on a CPU that has
  shadow stacks Windows then checks every return of the process against one. A guest call made as a host call is
  only paired with a return when the guest returns where it was called from, and what is left on the stack when
  generated code is left is dropped: each of those would be a return that the shadow stack does not expect. So the
  engine asks for the process's policy (`GetProcessMitigationPolicy`, `ProcessUserShadowStackPolicy`), and where
  shadow stacks are on, generated code has no call and no return of its own: a guest call is a jump, a guest return
  goes through the jump cache as any indirect branch does, and an access that missed the TLB tells the engine which
  one it is in a register, not by a return address. The kernel's log says so when it starts the engine. What that
  costs was measured on Linux, where `NUNKERNEL_CPU_CALLRET=0` asks for the same code: the Node.js script takes
  9.9 s for 8.9 (9.7 to 10.1 in four runs, for 8.4 to 9.3), a tenth more, and its step with the most calls, `npm
  ls`, a fifth more (3.3 to 3.5 s for 2.5 to 2.9). `<CETCompat>false</CETCompat>` in the project of the executable turns shadow stacks off for the
  process, and the engine then pairs calls with returns as on Linux; the CLI's project does not set it, since it
  is the whole process that loses the protection.
- **No unwind data** is registered for generated code (`RtlAddFunctionTable`): a debugger's or a profiler's walk
  of the stack ends there. Nothing of the runtime's walks through it: generated code runs inside an unmanaged
  call, as on Linux, and raises no exception that anything could handle.

**What was run, and where.** Not on a Windows machine. On Linux, two ways.

*On the Windows build of .NET, under Wine* (Wine 9.0, the runtime for win-x64). There the engine is what it is on
Windows: its Windows entry called by the runtime in Windows' convention, its memory from `VirtualAlloc`, the
stack's end from `GetCurrentThreadStackLimits`. The unit tests pass (60: the random tests that Unicorn agreed
with among them, and guest calls nested deeper than a thread's stack of 256 KiB, which fails there with the floor
taken out), and so do the tests under the kernel (the shell workload against kwemu's interpreter, two CPUs,
CoreCLR's runtime checks on one CPU and on two), both with host calls and without. By the CLI, the Node.js script
ran with `--cpu-native`, with host calls and without, and with kwemu's JIT, and prints the same in all three: its
steps with `node` what they print on Linux, several times as fast as with kwemu's JIT there too, and its two
steps with `npm` an error (npm's tree has links, which the mount does not show through Wine's files). The
engine made 75 MiB of code in that run, so its cache was committed in many steps. Wine has no shadow stacks, and
says so when asked for the policy: what a process with one runs was run as code (`NUNKERNEL_CPU_CALLRET=0`, and a
test that no block then holds a call or a return of the host's), not under a shadow stack.

To run that again: the win-x64 build of the .NET runtime unpacked somewhere, and `wine64 <there>/dotnet.exe
Nunkernel.GuestCpu.Test.dll` in the test's output directory (`Nunkernel.Test.dll -class "*GuestCpuTests"` and
`Nunkernel.Cli.dll` likewise, with `NUNKERNEL_CACHE_DIR` set to the cache as Wine names it, `Z:\...`; Ubuntu's Wine
wants `/run/user/<uid>` to exist).

*With Windows' convention on Linux itself.* With `CpuEngineOptions.WindowsAbi` (`NUNKERNEL_CPU_ABI=windows`) the
engine has its Windows entry and exit on any system, entered through a few instructions that turn the caller's
convention into Windows' and that look, when generated code comes back, whether RSI, RDI and XMM6 to XMM15 hold
what they held (with the instruction that puts XMM7 back taken out, the tests that shift bytes by a register fail
on it). That way, and without host calls: the unit tests, 300,000 random tests against Unicorn in each of five
combinations with the modes of the flags and of vectors (Unicorn was not at hand for Windows), the tests under the
kernel, and the Node.js script, which prints what it prints otherwise.

Left for a Windows machine: Windows itself where Wine stood in for it, and a process that has a shadow stack
(that the policy reads as on, and that nothing in generated code then trips it). On one, the same tests say:
`dotnet run --project tests/Nunkernel.GuestCpu.Test -c Release`, `dotnet run --project tests/Nunkernel.Test -c
Release -- -class "*GuestCpuTests"`, and then the CLI with `--cpu-native -v`. The desktop app
(`Nunkernel.Desktop.Windows`) takes `--cpu-native` too: its log says that guest code runs on the engine, and
whether the process has a shadow stack, when the guest is up, and what the engine did when the app closes; the
`counters` of its control pipe have the engine's among them. (Built here, for Windows; not run: it is a WPF
app.)

### Diagnostics

`-v` says what runs the guest's code, once the machine has started and again at the end: `[host] guest code: the
guest CPU engine, x64 code` (or `arm64 code`, or `arm64 code on an emulated CPU (NUNKERNEL_CPU_HOST)`), and without
the engine `kwemu's JIT, compiled to CIL` (or `to machine code`) or `kwemu's interpreter`. It is what runs, not
what was asked for: `--cpu-native` on a host without an engine says kwemu's JIT, under the line that says why.
The desktop app logs the same line, and `LinuxMachine.GuestCodeRunner` is where both have it from. `-v` also
prints the engine's counters at the end. `NUNKERNEL_CPU_UNTRANSLATED=file` writes every instruction word the
interpreter was called for and how often (and `file.handback`: the translated instructions handed back);
`NUNKERNEL_CPU_DUMP=prefix` the generated code and its blocks, for a profiler's samples;
`NUNKERNEL_CPU_MAP`, `NUNKERNEL_CPU_TLB`, `NUNKERNEL_CPU_GROUPS=0`, `NUNKERNEL_CPU_CACHE_MB` and
`NUNKERNEL_CPU_HUGEPAGES=0` try other register maps, TLB sizes, no access groups, another code cache and small
pages; `NUNKERNEL_CPU_COUNT=1` has generated code count its host instructions (Counting host instructions,
above) and `NUNKERNEL_CPU_COUNT=kinds`, on the arm64 back end, also by what they are for, with the accesses that
were not at a multiple of their size (`NUNKERNEL_CPU_ALIGNED=0`: no look assumes that they are),
`NUNKERNEL_CPU_ADAPT=0` leaves every address space the first register map, and `NUNKERNEL_CPU_ADAPT_AFTER`
and `NUNKERNEL_CPU_ADAPT_BLOCKS` say after how many instructions a map is looked at and how many blocks a new
address space waits for; `NUNKERNEL_CPU_ARM64_REGION_KB` and `NUNKERNEL_CPU_ARM64_REACH_KB` give the arm64 back
end's cache smaller regions and its jumps a shorter reach, so that veneers are made without gigabytes of code
(`-v` counts them); `NUNKERNEL_CPU_CALLRET=0` has generated code make no calls of the host's (as where the host has a shadow
stack) and `NUNKERNEL_CPU_ABI=windows` has the engine entered by Windows' convention on another system (The
engine on Windows, above); `NUNKERNEL_CPU_SPACES` how many address spaces are remembered (0: none, the engine as it was),
`NUNKERNEL_CPU_SPACE_FIRST` and `NUNKERNEL_CPU_SPACE_TURNS` for how many turns a page is brought back without
being asked for, at first and at most, and `NUNKERNEL_CPU_SPACE_ENTRIES` how many pages of a kind at most.
`NUNKERNEL_CPU_BACKEND=il` has the engine make its blocks as CIL for the runtime's JIT (Blocks made as CIL, below).

## Where the time went under kwemu, and why

The measurements from here to [The design](#the-design-and-what-became-of-it) are the study's, made before the
engine existed and on the study's host (see Measured above).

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

## The design, and what became of it

The study proposed the tier in steps, starting inside kwemu. What was built differs where measuring showed a
shorter way:

- **The host drives from the start.** The plan was to keep `tier.run` as the loop and have it call the host for
  hot blocks. But `tier.run` asked for less than a block's instructions falls back to its reference interpreter
  with a block look-up per instruction, so an interpreter-first tier would have paid that at every first
  execution. Instead the host takes `kw_run` over and translates a block the first time it is reached: at a
  quarter of a microsecond an instruction, code that runs once costs less translated than counted.
- **No patch to kwemu and no kernel build.** The kernel's Wasm is rewritten by function name when it is loaded.
- **The engine's own TLBs and block table**, not kwemu's: the engine walks the page tables itself and keeps what
  it knows by the kernel's flush calls, so generated code never reads kwemu's state.
- **Code is found by virtual page and page of memory together**, checked against the words it was made from. A
  cache by page content alone, shared by processes that map a file at different addresses (which a guest with
  ASLR always does) and kept in a file across boots, would need position-independent translations; it is not
  built. Translating is cheap enough that the script's 12.8 M instructions cost 5 s.
- **The guest's memory at a fixed offset is not built** and is not planned: a mapping per guest page would need a
  signal handler beside CoreCLR's and far more mappings than `vm.max_map_count` allows by default. Grouping the
  accesses takes the look-up off the critical path for most of them instead.
- **Exclusives are translated**, with the engine's own monitor, not left to kwemu.

The rest of what the study said of the design holds as built: three kinds of execution (machine code, kwemu's
interpreter for single instructions, kwemu for the end of a slice), coherence by a guard on jumps between pages
and by stores into code leaving generated code, coverage grown by the profile of what the interpreter still runs.

**Other hosts.** The translator's back end is the only part that knows the host's instruction set. On an arm64 host
(Windows on Arm, macOS, Linux) the guest's instructions are the host's: a back end there copies most of them, with
the registers it needs for itself renamed, and rewrites only branches, pc-relative addresses, loads and stores and
system instructions (worked out in An arm64 host, below: those are three in five of the instructions that run,
and the look into the TLB stays). That is not built; there the option is ignored and kwemu runs the guest as
before. Windows on x64 needed the other calling convention at the engine's entry, `VirtualAlloc`, and an answer to
shadow stacks: The engine on Windows, above.

None of this ships native code: the engine writes machine code at run time from C#, as the runtime's own JIT does,
so the README's "no native DLLs" holds.

## What was estimated, and what came

The study's estimate for the SDK benchmark was 2.5 to 4.5 times, from a boot of 181 s to 40–70 s on the first
host. Measured: four times, 160–165 s to 37–45 s (on a host where kwemu takes what it took on the study's). Its
parts, estimate and outcome:

| Part | Estimated | Measured |
|---|---|---|
| A guest instruction in translated code | 0.6–1.5 ns | 1.0 ns |
| Translating | 1–5 s, at 0.12–0.19 µs an instruction, up to three times each | 3.7 s, at 0.35 µs with everything around it; 10.5 M instructions for what is perhaps 9 M distinct |
| Instructions without a translation | 0.1%, at 100 ns a call | 600 instructions in 12,000 calls |
| The interpreter for first executions | 2 s | none: code is translated when first reached |

For code that stays hot the estimate was twice the speed of kwemu's compiled code; the shell workloads came to 3
to 4 times, most of it from floating point and vectors as the host's.

## Blocks made as CIL: the same engine on RyuJIT

An experiment (`CpuEngineOptions.Backend = CpuBackend.Il`, `NUNKERNEL_CPU_BACKEND=il`, `eng/a64x --il`): the engine
as it is, with a block made into CIL that the runtime's JIT compiles instead of into x64 by the engine's own
translator. It asks what RyuJIT makes of AArch64 seen directly, without kwemu's Wasm between them (kwemu's JIT goes
AArch64, Wasm, CIL, RyuJIT, for hot code only), and gives the engine to hosts it makes no machine code for.

**How a block is made** (`IlTranslator*.cs`, 3,000 lines; `CpuEngine.Il.cs`). The pages, slots, TLBs, jump cache,
checks of code, the run loop and its ways out are the engine's own; what a block is differs:

- A block is a `DynamicMethod` `int Block(byte* regs, byte* state, long budget)`, entered through the function
  pointer the runtime gives for it (`PrepareMethod`, `GetFunctionPointer`). It returns the reason it left, as the
  machine code's ways out do, with pc and the budget in the register file and the state.
- Blocks go on into each other by explicit tail calls (`tail. calli`) through a cell of 16 bytes: the code, and for
  a jump into another page the id of the page it was linked for, compared with that page's slot. The run loop
  fills a cell where the machine code's jump is patched, and the JIT makes the tail call a jump (`tail.jmp`). An
  indirect branch looks into the jump cache inline.
- Guest registers are locals, loaded where the block first reads one and stored when written (so that no way out
  has registers to store, and a local is free after its last read). NZCV is the operands of what set it, so that
  a compare and the branch on it are a compare and a branch of the host; it is stored as four bits where the
  machine code's look-ahead says something may read it.
- The TLB is looked into inline, with the machine code's entries. A miss leaves the block before the instruction,
  and the engine fills the entry and goes on with a block made from that instruction: a block calls nothing it
  need not, since a call anywhere in a method has the JIT save the callee-saved registers on every entry. A pair
  that the TLB has no entry for at once (one in two pages) looks its halves up apart, off the block's straight
  way, and goes on with the pair where both are there. A store into a page of code whose block to go on with
  would protect the page again runs alone on the engine's window, as an access in two pages does.
- BL and BLR call the target's block (a call, not a tail call) with the return address pushed on a stack in the
  engine's state; a RET to the address on top pops it and returns from the method, so that the host predicts the
  guest's returns, as the machine code's `call` and `ret` have it. The calling block ends at the call and goes on
  into the next instruction's block.
- **Regions.** A region is a method of a block and the blocks of its page that it leads to by direct branches,
  and those they lead to (behind a call too), as far as each is warm (made already, or reached a quarter as often
  as makes a block) and 256 instructions: a branch between them is a branch of the method, with the budget charged
  and NZCV stored where the target may read it, and the registers any of them reads are loaded once at the
  method's entry (after a call, anew). The JIT then allocates registers across the blocks of a loop, and a frame
  is paid per region. A block that jumps to its own start is the smallest region; made the first time, with no
  interpreter before it, a block has no other, since a region of code not known to be hot is all the code it
  leads to, at the JIT's price.
- **Regions as a second tier.** A block made when it is hot (below) is a method of its own, without a region but
  its loop to itself, that counts its entries; entered 8,192 times (`NUNKERNEL_CPU_IL_PROMOTE`) it leaves to ask
  for its region, which the JIT compiles in the background and which then takes the place of its code: the cells
  and the jump cache that lead to the block lead to the region (where the page still has the words the region
  was made of; the old code stays while a frame of it may wait on a call). A region is the code of its blocks
  again, and a block of straight-line code is in the region of every block that leads to it: made with every
  block, in a session of Node.js they were 329 MB of CIL for 105 and the JIT's 117 s for 48 (Large programs,
  below).
- **Calls within a region.** A region takes in the callees of its BLs as it does the targets of branches, and a
  BL whose callee and return address are both its blocks is a branch of the method (X30 set, no host call, the
  registers kept across it); a RET whose target is such a return address branches to it. `kb`'s fib, recursive,
  took 17.7 ms for 29.2 with regions forced; awk 1.14 s for 1.18 (`IL_INLINE_CALLS=0` for comparison).
- **Regions across pages** (`IL_CROSS_PAGE=1`, off): blocks of other pages in a region, as callees and what they
  lead to in their page (`IL_CROSS_MOST`, 32 instructions of them by default). A branch into any block of such a
  region looks first that the block's page is in its slot as the page it was made from, and else goes out by a
  jump, whose way in fills the slot and checks the page; in each other page a block without code stands for the
  region with the words it read there, and when the page is found changed it goes, and the region with it. Every
  step of Node.js prints the same with them, but they made the shell's workloads slower (awk 1.38 to 1.72 s for
  1.12, with the regions' CIL two to three times as long): library functions are in the regions of all their hot
  callers, at the JIT's price, which competes with the guest for the host's cores.
- **Hot code only, compiled in the background** (`CpuEngineOptions.IlHot`, `NUNKERNEL_CPU_IL_HOT`; the kernel's
  host has 256, a64x 0). Code that no block is made for is counted where the engine reaches it; till it has been
  reached so often it is interpreted, a stretch at a time: by the engine itself where it is integer code (The
  engine's own interpreter, below), and from the first instruction that is not by kwemu, for which the engine
  leaves with `CpuExit.Interpret` and the stretch to the next jump. Then the block is made: its CIL is emitted on
  the engine's thread (a few µs), the JIT compiles it on a thread of its own, and the engine takes the code in at
  its next look-up, interpreting the block meanwhile. (The threshold was 128 while every stretch was a way out to
  kwemu and back: 3 µs against the JIT's 0.4 ms.) The JIT has all the cores but one, one to four threads
  (`NUNKERNEL_CPU_IL_THREADS`), and takes first the block that has been reached most while it waited (The first
  tier, below).
- What it has: the integer instructions; loads and stores of every kind, of FP and SIMD registers too; exclusives,
  CAS and LSE atomics, for several CPUs as the machine code has them (`Interlocked`'s compare-and-swaps and swaps,
  a store-exclusive a compare-and-swap against what its load-exclusive read, a load-acquire a volatile load and a
  store-release an exchange: on arm64 LDAR, STLR and LSE's own); of FP and SIMD the moves (FMOV, DUP, INS, UMOV, SMOV, MOVI and its kin, the
  vector logic), FCMP, FCCMP, FCSEL, the conversions between integers and FP values by every rounding, FADD, FSUB,
  FMUL, FDIV, FMADD and its kin, FNMUL, FMAX, FMIN, FMAXNM, FMINNM, FABS, FNEG, FSQRT, FRINT*, FCVT between singles
  and doubles, and the same of vectors (lane-wise, by an element, pairwise, across the lanes, with the scalar
  forms: `IlTranslator.Fp.cs`); AdvSIMD's integer arithmetic (below), its saturating arithmetic and its shifts by a
  register (`IlTranslator.Saturating.cs`: a helper a lane at a time, QC where one saturates); the cryptographic
  extensions (AES, SHA-1, SHA-256, SHA-512, SHA-3's EOR3, RAX1, XAR, BCAX, PMULL, PMUL) and CRC32, by the host's
  instructions where .NET has them (arm64's own, AES-NI and PCLMULQDQ on x64), else in software
  (`IlTranslator.Crypto.cs`; SHA-512 always). CIL sees no MXCSR,
  so FP arithmetic is the host's only where the flags it raises can be had exactly: finite operands and a result
  that is a normal number or an exact zero, inexact by an error-free transformation (TwoSum for a sum, a fused
  multiply-add for the error of a product, the remainder of a quotient or of a square root, Boldo and Muller's
  ErrFma for a fused multiply-add, each while no product is near tiny); NaNs, infinities, overflow, underflow and
  any FPCR but the default are the interpreter's, and so is a vector instruction one of whose lanes is. So are
  the reciprocal estimates and the half-precision instructions.
- **AdvSIMD's integer arithmetic** is the runtime's portable vectors (`System.Runtime.Intrinsics.Vector128`,
  `IlTranslator.Vector.cs`), which the JIT makes SSE and AVX on x64 and AdvSIMD's own on arm64: add, subtract,
  multiply and multiply-accumulate (by an element too), the compares, max and min, absolute differences and their
  sums, halving adds; the pairwise ones (ADDP, UMAXP), those across the lanes (ADDV, UMAXV: halves folded onto
  each other by shuffles, four steps for bytes), the widening and narrowing ones (UADDLP, UADALP, UMULL, UMLAL,
  UABAL, ADDHN, XTN, SHRN, UXTL); shifts by an immediate, rounded, inserting (SRI, SLI) and accumulating; CNT,
  REV, NOT; the permutations (ZIP, UZP, TRN, EXT, TBL, TBX), byte shuffles by tables made when the block is
  (`Vector128.Shuffle`: an index out of range gives zero, as TBL's does); and the scalar forms of the D registers.
  A register is read from the register file and written back to it whole.

**Without x64.** An engine whose blocks are CIL makes no machine code of its own: no code cache, no stubs, its state
from `NativeMemory`, so it needs only a 64-bit runtime that compiles dynamic methods (`CpuEngine.IlSupported`).
UMULH and SMULH are `Math.BigMul`'s there (the host's own on arm64), and among several CPUs every barrier is one
there (x64 keeps the order of loads and of stores by itself, arm64 does not). Where the engine makes no x64 code, `KernelCpu` makes its
blocks as CIL, so `--cpu-native` has an engine on arm64 (Windows on Arm, macOS) too. Run here on .NET for
linux-arm64 under qemu-user (with `DOTNET_TieredCompilation=0` and `DOTNET_EnableWriteXorExecute=0`: with the
runtime's tiering, qemu-user ran stale code of methods that the runtime had patched, and failed in the runtime's own
code): `kb`, regions and not, and the cold-code program print the same checksums as on x64, and 110,000 random
tests against Unicorn (built for arm64 too) agree. Nunkernel itself, the CLI for linux-arm64, boots the base shell
there with `--cpu-native` (in 37 s under the emulation) and runs a shell loop, awk, md5sum, sort and gzip on the
engine's CIL blocks, printing what they print on x64. (What the translator has of FP and SIMD it classifies itself:
the machine code's classification of those instructions depends on the host's AVX2, which arm64 has not.)

**Checked**: `eng/a64x --fuzz` against Unicorn on x64, six million tests (every integer class, NZCV stored where
needed, one instruction alone, and the FP and SIMD words it has with FPSR compared, the FP and vector arithmetic
among them) without a difference, and 110,000 of the FP and SIMD words on arm64; ErrFma's test of inexactness
against exact arithmetic (`BigInteger`) on six million fused multiply-adds of singles and doubles chosen to be
exact half the time and to cancel often, without a difference; `kb` and the cold-code program
print the machine code's checksums, with regions forced (`IL_REGION=256`) too, and `kv` those of the machine code
where it runs, and on arm64 those of x64; the unit tests replay 20,000 random tests of all words and 20,000 of the
FP and SIMD ones against the digests of runs that Unicorn agreed with (`GoldenTests`, `fuzz-il.txt` and
`fuzz-il-vectors.txt`: what a block computes and what it hands back depends on nothing of the host's, so the files
hold on arm64 too), and the engine's other tests pass but
for what the backend leaves out (FP arithmetic it does not make, several CPUs' atomics, the machine code's own
counts, register maps and conventions) and, with regions forced, the one that counts the ways out to link a jump
(none, inside a region); under the kernel the five workloads below print what they print on the machine code, with
the same count of guest instructions.

**Code that stays hot.** `kb` (built here with clang 18), eight runs of each in turns: the least time of each part,
and the median of the ratios within a run. The host's times vary by a third from minutes to minutes:

| | mem | fib | sha | interp | sieve | sort | hash | All seven |
|---|---|---|---|---|---|---|---|---|
| x64 machine code, ms | 27 | 11 | 86 | 244 | 125 | 529 | 192 | 1,254 |
| CIL, a block a method (ratio) | 31 (1.13) | 34 (2.90) | 103 (1.17) | 337 (1.33) | 118 (0.93) | 558 (1.06) | 234 (1.23) | 1,473 (1.15) |
| CIL, regions (`IL_REGION=256`) | 33 (1.14) | 29 (2.45) | 113 (1.34) | 342 (1.35) | 141 (0.92) | 476 (0.90) | 281 (1.25) | 1,427 (1.10) |

- Where code stays in a loop RyuJIT's code is as fast as the engine's, and with regions sort is faster: the JIT
  keeps a loop's registers in host registers across its blocks, and its code for the TLB is the same seven
  instructions.
- What a method cannot have is the machine code's way between blocks, which enters a block by a jump with nine
  guest registers in host registers and nothing to save. A method saves at every entry the callee-saved registers
  it uses, restores them at every exit (a tail call too), reads the registers it uses from the register file, and
  finds its successor through a cell. fib, a call every few instructions, takes three times as long (2.45 with
  regions, which keep a loop with a call in it in one method); interp and hash, calls through pointers and short
  blocks, a third as long again.
- RyuJIT's code is 50 bytes of x64 a guest instruction, two and a half times the machine code's 20.

**Code that runs a few times.** The cold-code program, sixteen passes, milliseconds (the machine code three runs,
CIL one, each block made the first time it is reached):

| | Pass 1 | Pass 2 | Pass 4 | Pass 16 |
|---|---|---|---|---|
| x64 machine code | 363–432 | 31–39 | 8.7–15.8 | 2.2–3.6 |
| CIL | 41,811 | 2,242 | 539 | 16.5 |

- A block costs 0.4 ms to make, 40 µs a guest instruction, of which RyuJIT's part is 38: a hundred times what the
  engine's translator takes (0.3–0.35 µs), and less than half of kwemu's way through Wasm (92 µs). The JIT's time
  follows the CIL: 600 bytes a block, 60 a guest instruction, 0.65 µs a byte, over some 10 µs that a method of
  nothing costs. Regions made the first time (`IL_REGION=256` here) take three times as long: each is much of the
  code its block leads to, again and again.
- With all of it made, a pass takes 16.5 ms for 2.2–3.6: the million instructions are 43 MB of x64, the machine
  code's 23 (and 6 of stubs).

**Vectors.** `kv` (`eng/a64x/bench/kv.c`, clang 18 at `-O3`): strlen and memchr as the C libraries' AdvSIMD
routines have them (CMEQ, SHRN, UMAXV, FMOV and a branch for 16 bytes), a count of bytes (CMEQ, SUB, UADDLP,
UADALP), loops the compiler vectorized (a sum, a max, a saturating add of bytes), a sum of absolute differences
(UABAL) and byte planes zipped and unzipped. Code made already (`--repeat 3`, the third run), the least of three
runs, ms:

| | strlen | memchr | count | auto | sad | zip |
|---|---|---|---|---|---|---|
| x64 machine code | 3.3 | 10.3 | 1.9 | 8.3 | — | 1.7 |
| CIL (ratio) | 3.4 (1.02) | 9.8 (0.95) | 1.6 (0.80) | 11.3 (1.36) | 4.7 | 2.1 (1.22) |

- RyuJIT makes a `Vector128` operation the host's instruction or two, so a vector loop as CIL runs as the machine
  code does. The machine code has no UABAL (the interpreter's under the kernel, so a64x stops at sad).
- What would not do: ADDV and UMAXV as a method of C# over the lanes made memchr nineteen times as slow (295 ms
  the whole run, for 15 on the machine code); halves folded by shuffles are four instructions of the host.
- Of 300,000 random words of the FP and SIMD class, one a test, the machine code runs 257,000 and CIL 241,000
  (200,000 before the vectors' arithmetic, 225,000 before their FP arithmetic and saturation); what is left is
  mostly FP arithmetic whose operands at random overflow, underflow or are NaNs. Fused multiply-adds were made
  only where the product was exact, which real operands rarely are: with ErrFma, of random FMADD words 65 % run
  as code for a few before, of FMLA of doubles 43 % for 4 %.

**Large programs.** Node.js (Node.js, above: `node-bench.sh`, `--distro debian --mem 2048 --precompile`) and the
.NET SDK script (the SDK workload, above; SDK 10.0.405 for linux-arm64), on the host the work moved to last
(seconds; kwemu's JIT as measured above, on another):

| | Node.js | The SDK script |
|---|---|---|
| x64 machine code | 9.5 | 46.3 |
| kwemu (JIT) | 35.5 | 160 |
| CIL as it was: regions made with every block, no cryptographic extensions | 57.2–61.6 | 190 |
| CIL, the cryptographic extensions made | 61.6 | |
| no regions (`IL_REGION=0`) | 40.4 | |
| regions of loops only (`IL_REGION_LOOPS=1`) | 44.5 | |
| regions as a second tier | 42.8 | 160.8 |
| and three threads of the JIT, now the default here | 38.9 | |
| and the engine's own interpreter first, with a threshold of 256 (in turns with the line above, which then took 42.4 to 43.9 and 174.7) | 31.1–31.5 | 154.6 |

- Every step prints the same on CIL as on the machine code. What first left Node.js and the SDK to the
  interpreter was cryptographic: OpenSSL's AES-GCM, SHA-1, SHA-256 and SHA-512 by A64's instructions for them and
  PMULL (1.39 G instructions interpreted in 145 M calls), and DUP of a scalar.
- The rest was the JIT: a large program is mostly code that is warm, not hot, and a block of it waits for the JIT
  while kwemu interprets it (12 M stretches in Node.js, 34 M in the SDK script), going out of compiled code at
  every jump into it (32 M ways out for 0.33 M on the machine code). Made with every block, regions tripled
  the JIT's work. Of loops only they halved it, but awk then lost most of what regions gave; as a second tier
  they cost a twentieth more than none in Node.js and made the shell's workloads faster than before (awk
  1.18 s for 1.37, sort 0.49 for 0.57 in turns), the first compile of each block being cheaper. 2,048 or 32,768
  entries instead of 8,192 made no difference.
- On two CPUs (`--cpus 2`) Node.js took 45.9 s, for 47.0 when the exclusives, CAS, LDAR, STLR and SWP of several
  CPUs were the interpreter's (25 M calls of it); the machine code 11.0 s. Every step prints the same, and the unit
  tests of several CPUs pass on CIL (two CPUs counting together lose nothing).
- What is left is still the JIT: in the SDK script 172,000 methods of 365 MB of CIL took 144 s of its threads,
  200 bytes of CIL a guest instruction (Shorter CIL, below).

**The first tier.** In Node.js (`NUNKERNEL_CPU_TIMES=1`): of 40.9 s in `kw_run`, 22.3 s in blocks, 7.4 s in the
engine around them and 9.8 s in kwemu's interpreter (210 to 290 M instructions in 17 to 23 M calls). Of perf's
samples of the guest's threads: blocks 35 %, kwemu 29 % (its decoder two fifths of that), the translator's helpers
that blocks call 10 %, the engine 7 %, its dictionaries 5.5 %, the CIL emitted 2 %.

- Of the interpreter's calls half were for code that had no block yet (12 M stretches) and half for blocks that
  waited for the JIT (9.5 to 10.7 M: a block was reached 150 times while it waited, 10 to 20 ms in the queue). The
  JIT's queue now gives a thread the block reached most while it waited (each time a way out to kwemu and back), a
  region as much as a block reached 128 times, and drops a compile whose block has gone (`IL_JIT_ORDER=fifo`: in
  order, as before). With three threads the blocks that waited took 6.1 to 7.4 M calls, and kwemu interpreted a
  seventh fewer instructions, but the session took what it took (41.7 s on average for 41.1, five turns of each):
  what kwemu costs is the code it sees the first time and decodes, not the blocks it runs again. With one thread
  (`NUNKERNEL_CPU_IL_THREADS=1`, as on a host of two cores) Node.js took 52.5 and 56.4 s for 62.5 and 67.8 (34 M
  calls of the interpreter for 122 M), and the shell's first round awk 1.52 s for 1.89, the loop 0.56 for 0.78.
- The stretch to a block's first jump was found once and kept in the upper half of its count (the classification
  of its words each time was a percent of the samples); it is found when kwemu is asked for one, which the
  engine's own interpreter has made a twentieth as often.
- A threshold of 32, 64 or 96 instead of 128 made no difference that the turns could tell (32 doubled the JIT's
  work and its queue: 247 ms a compile), nor did the queue in reverse order. kwemu's flushes for the guest's IC
  IVAU were 2,433 in the session: not why it decodes.
- What is left of the first tier is kwemu's interpreter on code it sees the first time, and the engine's ways out
  (6 M to link and 5 M indirect, most of them into code not compiled yet). The first is what the engine's own
  interpreter took (below).

**Shorter CIL.** What a block's CIL is (`IL_SIZES=1`, the shell's workloads): its instructions 53 %, 54 bytes
each; the ways out of TLB misses 17 % (55 bytes each), the pairs' way of their own where the TLB has no entry for
both halves 14 % (277 bytes each), conditional branches' ways out 12.5 % (85 bytes each), budget checks' 2.5 %.

- Ways out shared by a method's sites (each site packing what is its own into a local and branching to the
  method's one way out) made the shell's CIL a tenth shorter (8.05 MB to 7.28) and the TLB-miss ways out half as
  long; the JIT's time did not follow (Node.js 63 and 67 s of it; the cold-code program 28 to 33 s either way, its
  small methods 3 % longer with the shared code): what the JIT costs is mostly a method's, not a byte's of its
  cold code. Not kept, but for a link's way out without the pc, which the engine takes from the site.
- Without the JIT's optimizations a method compiles in half the time (the cold-code program's JIT 29.7 s to 14.6
  with `DOTNET_JITMinOpts=1` for the whole process; `kb`'s code two to three times as slow). A DynamicMethod of
  the translator's module is always optimized; made by a MethodBuilder with NoOptimization (in collectible
  assemblies that reach the translator's helpers by IgnoresAccessChecksTo) the JIT took 19.8 s for 29.7, but a
  type of its own for each method cost 125 µs more (13 s for the program's 106,000), and the program took longer.
  Not kept. (No type is needed: a DynamicMethod made in the module of a dynamic assembly marked for debugging with
  optimizations disabled is compiled without them. The JIT's throughput, below.)
- What made the JIT's work smaller was fewer and smaller methods: regions as a second tier (above).

**The JIT's throughput.** What a method costs the JIT (`IL_JIT_LOG=file`: every compile's bytes of CIL and time; a
slower host than the one above, so the figures compare within a line only): in Node.js 73,000 methods of 2.2 KB of
CIL on average, 1 ms each, of which 0.2 to 0.3 ms are the method's and 0.35 to 0.40 ms each KB's (the cold-code
program: 105 µs and 292 µs a KB, methods of 592 bytes, 278 µs each). A thread of the JIT takes 2.2 MB of CIL a
second, and three threads take three times that to within a tenth. Of the threads' samples (perf, with libclrjit's
symbols from Microsoft's symbol server) 87 % are in the JIT: register allocation 14 %, value numbering 13 %,
morph 12 %, code generation and emission 11.5 %, assertion propagation and range checks 10 %, SSA and liveness
9 %, lowering 7 %, its memory 7 %, the importer 6 %, the flow graph 4 %, copy propagation 3 %, CSE 3 %. No phase
stands out, and a DynamicMethod can turn off none of them but all at once.

- **The pairs' shorter way.** Of Node.js's CIL (`IL_SIZES=1`) the instructions were 50 % (63 bytes each), the ways
  out of TLB misses 21 % (559,000 of 58 bytes), the pairs' way of their own 17 % (102,500 of 268 bytes), the
  conditional branches' ways out 9 %, the budget checks' 2 %. A pair's way of its own made the pair again and
  went on into the next instruction's block (a branch back into the block would be a loop to the JIT, it was
  thought, which would take it for hot); it is now the two lookups only, with one way out for a miss of either,
  and a branch back to the pair: 156.2 MB of CIL became 138.9 (a ninth less) and the JIT's part 69.5, 72.9 and
  72.8 s for 74.0, 73.0 and 77.1 (alternating turns), the session's time the same within what turns differ by;
  `kb` 1588 to 1818 MIPS for 1213 to 1602 with 59 to 65 ms of the JIT for 68 to 74, the shell's workloads the same.
  A block now goes on after such a pair, so the unit tests' digests of how far each block got were recorded again
  (20,000 random instructions against Unicorn: none differs, either way). `IL_SPLIT=2`: as before. Without any
  such way (`IL_SPLIT=0`) the CIL is 123 MB and the JIT's part 66 s, but 70,000 to 200,000 pairs more run alone on
  the engine's window: not that.
- **Without optimizations first** (`NUNKERNEL_CPU_IL_UNOPT=1`; off). A block that counts its entries is made in
  the module of a dynamic assembly marked `DebuggableAttribute(Default | DisableOptimizations)` (set when the
  assembly is defined, before its module is), whose methods the JIT compiles as MinOpts (`DOTNET_JitDisasmSummary`
  says so), and made again optimized when promoted, region or not. Such a compile takes two thirds of an
  optimized one's time here, not half (the method's own part stays), and its code keeps every guest register in
  memory. Node.js with three threads: 53.1 s for 47.6 (the JIT's part 56.8 s for 72.7); promoted after 1,024
  entries instead of 8,192: 48.9 s (the JIT's part 91.6 s, as everything warm is compiled twice). With one thread
  54.2 and 53.7 s for 55.1 and 56.6: where the JIT has one thread only it gives a little, and takes away as soon
  as there is a second.
- **W^X** (`DOTNET_EnableWriteXorExecute=0` in the environment; the runtime reads it at its start, so the app
  cannot set it for itself). The runtime maps the JIT's code a second time to write it; without that Node.js took
  45.6, 45.3 and 46.0 s for 47.4, 48.5 and 48.6, the JIT's part 71.0, 76.1 and 72.5 s for 74.8, 78.3 and 77.5.
  A twentieth, for whoever starts the process.
- **The same code again.** Of 72,999 methods 1,567 were made of the same words at the same address as one before
  (2.1 %, 2.5 % of the CIL; a few hundred blocks are invalidated in the session, and the code never goes all at
  once): nothing for a cache of compiled methods. The same words at another address were 18 % of the methods and
  10 % of the CIL, but a method has its addresses in it.
- **Sooner.** With the queue by what waits most, a threshold of 64 or 32 instead of 128 gave nothing again (47.1,
  and 47.0 and 49.0 s, for 44.2 and 50.1) and 16 took 57.8 s. The guest's address spaces are not randomized
  (`randomize_va_space` is 0), so a program started again finds its blocks: `node -e` once compiles 5,776 blocks,
  four times 10,523.
- Making the CIL is not what waits: 68,700 blocks took the guest's thread 2.9 s (42 µs each), a twenty-fifth of
  the JIT's part.

What is left is the JIT's own speed: each KB of CIL a third of a millisecond of a core, whatever is in it.

**The engine's own interpreter** (`CpuEngine.Interpreter.cs`, 700 lines; `CpuEngineOptions.IlInterpret`, on with
a threshold; `NUNKERNEL_CPU_IL_INTERP=0`: kwemu's alone, as before). kwemu's JIT has its interpreter beside it,
and compiles 1,300 modules where the engine compiled 68,000 methods; the engine's first tier was the same
interpreter, but reached by leaving the engine. In Node.js that was 10.0 s of `kw_run`'s 44.2: 211 M instructions
in 16.8 M calls, 0.6 µs a call for 12.6 instructions, fifty times what they take. Of the stretches 93 % were
integer code throughout (84 % of the instructions): arithmetic with an immediate 24 % of the instructions, with
registers 17 %, branches 20 %, loads and stores 35 %, FP and SIMD with their loads and stores 2.8 %, exclusives
and atomics 0.24 %, SVC and the system instructions 0.1 %. So what has no block's code yet the engine interprets
itself:

- **What it runs**: the integer instructions, branches, loads and stores by every addressing mode (pairs,
  literals, of FP and SIMD registers too), hints, barriers, TPIDR_EL0 and SVC. Straight from the words, by a
  switch on an instruction's class each time, with nothing decoded ahead or kept: what kwemu's interpreter costs
  is decoding code it sees the first time, and code that runs a few times is all the first tier sees; there is
  nothing to drop when code changes. (So it was built. It keeps a decoded form now, which also has nothing to
  drop: The interpreter on a decoded form, below.) It reads and writes the register file and NZCV as blocks leave them at their
  ways out, looks into their TLB and fills it by the run loop's way (`FillTlb`, so a store into a page of code is
  taken as a block's is), and gives a fault, a system call and the budget's end as blocks do, the budget to the
  instruction.
- **What it leaves**: FP and SIMD arithmetic, exclusives and atomics, the other system instructions, an access
  that lies in two pages, and every encoding it does not know for sure. From such an instruction on the stretch
  is kwemu's as before: 1.0 M calls in Node.js for 16.1 M, 0.85 s for 9.0.
- **From stretch to stretch.** A stretch ends where a branch is taken, and the way round the run loop to the next
  (the look-up of a block there, then of its count: two dictionaries) cost as much as the stretch, 0.11 µs each
  (perf: the interpreter 6.8 % of the guest threads' samples, the dictionaries and the loop as much). The counts
  are now an array of each page (`PageCode.Heat`: 16 bits an instruction, and a mark where the page has a block),
  and where a branch leads on in the same page, to code that has no block and is not about to get one, the
  interpreter counts the arrival itself and goes on, after a look for an interrupt and for another CPU's news,
  as a block has at its start. The engine's time around its blocks went from 8.2 and 8.9 s to 7.5 and 8.5 (with
  a threshold of 512, where it interprets twice as much, from 10.2 and 11.0 to 9.4 and 9.7).
- **Node.js**, three sessions of each in turns: 31.1, 31.1 and 31.5 s, for 42.4, 43.9 and 43.3 with kwemu's
  interpreter first and the threshold of then; `kw_run` 27.0 to 27.3 s for 38.6 to 39.9 (the engine 26.0 to 26.3
  for 28.6 to 29.4, kwemu 0.85 for 8.8 to 9.2). The engine interprets 183 M instructions in 24.5 M stretches, 15 ns
  an instruction, and leaves 1.0 M stretches to kwemu from an instruction that is not its own. `npm ls` took 10.8
  to 11.2 s for 14.4 to 16.2, the three benchmarks 5.4 to 5.6 for 8.7 to 8.8, `node -e` 0.82 to 0.88 for 1.29 to
  1.30; every step prints the same.
- **The threshold.** A first tier at a fiftieth of the price lets code wait longer for its block. With 128, 256
  and 512 Node.js took the same (`kw_run` 26.7 and 29.6 s, 28.6 and 30.1, 27.8 and 28.7, in turns; 1,024 a
  tenth more), while the JIT's threads took 62 to 68 s, 53 to 58 and 44 for 63,600 methods, 49,300 and 35,000,
  and a block waited 240 to 280 ms for the JIT, 35 to 70 and 14: the queue had grown with a guest that asks
  sooner. The kernel's host has 256 now, a sixth less of the JIT's work and of the CIL (118 MB for 138) for the
  same time; the shell's workloads took the same with each.
- **The SDK script**, once each: 154.6 s for 174.7; `kw_run` 130.4 s for 166.8, of which kwemu 3.2 s (33 M
  instructions in 1.7 M calls) for 27.2 (380 M in 38.0 M); the engine interprets 401 M instructions in 55.5 M
  stretches itself; the JIT's threads took 125.5 s for 149.7, for 117,900 methods of 274 MB of CIL where they
  were 166,200 of 317 MB. Every step prints the same.
- **The shell's workloads** (four boots of each in turns, four rounds a boot): 11.6 to 11.8 s for 12.8, the first
  round's loop 0.35 s for 0.40, sort 0.54 for 0.63, gzip 0.19 for 0.21, awk the same (its FP).
- **Checked**: `eng/a64x --fuzz` with `FUZZ_OWN=1` has the interpreter run each test, not a block: 9.1 M tests
  on x64 (13.3 M instructions; 2 M of them one instruction alone) and 320,000 on arm64 (qemu-user) without a
  difference from Unicorn. The unit tests run 300,000 tests both ways from the same registers and data
  (`GoldenTests`: what the interpreter runs as far as the block must leave the block's registers and data) and
  the two tiers on small programs (`FirstTierTests`: all interpreted, hot and taken over by a block, calls, the
  budget's end). The kernel's tests of the engine, whose bounds on the interpreted share blocks made as CIL did
  not meet, pass on CIL. As an arm64 process (qemu-user), the base shell's smoke test leaves kwemu 0.13 M
  instructions of 56 M, for 27 M of 89 M.

**Under the kernel.** The five workloads of the base shell (`--distro none`), three rounds in one boot each, every
configuration in the same hour; the third round, and the whole run (boot, the files the workloads use, three
rounds), seconds:

| | Shell loop | awk | sort | md5sum of 32 MiB | gzip of 1.3 MB | Boot and three rounds |
|---|---|---|---|---|---|---|
| `--cpu-native`, x64 machine code | 0.10 | 0.52 | 0.27 | 0.06 | 0.12 | 5.4 |
| `--cpu-native`, CIL: hot blocks in regions, in the background | 0.24 | 1.35 | 0.57 | 0.07 | 0.18 | 11.5 |
| the same without regions (`IL_REGION=0`) | 0.26 | 1.67 | 0.69 | 0.07 | 0.18 | 12.6 |
| every block made the first time (`NUNKERNEL_CPU_IL_HOT=0`) | 0.24 | 1.62 | 0.68 | 0.07 | 0.18 | 16.4 |
| kwemu's JIT | 0.53 | 2.48 | 1.06 | 0.10 | 0.45 | 17.3 |

- The first round: hot blocks in regions 0.73, 1.59, 0.78, 0.11 and 0.43 s; every block made the first time 0.38,
  1.80, 0.99, 0.10 and 0.32; the machine code 0.11, 0.62, 0.29, 0.09 and 0.12; kwemu 0.82, 2.68, 1.15, 0.14 and
  0.52. Made the first time, the session's 12,900 blocks took 5.4 s on the engine's thread; hot, 2,400 regions
  took 2.9 s of the JIT's thread, and kwemu interpreted 450,000 stretches before their code was made.
- On a ninth of the engine's own blocks' price the session takes two thirds of the time, and CIL is faster than
  kwemu's JIT, which sees the same code through Wasm, in every workload and by half in all.
- Where the time goes (`NUNKERNEL_CPU_TIMES=1`, four rounds of the shell loop, awk, sort and gzip in a boot): of
  22.5 s in the engine's `kw_run`, 20.2 s in blocks made as CIL, 0.8 s in the engine around them and 1.35 s in
  kwemu's interpreter (12 M instructions in 1.2 M calls). A block is entered every 16 guest instructions. In
  perf's samples of the forty hottest blocks: arithmetic and the like 28 %, the TLB's look-ups 17 %, stores to
  the register file 16 %, loads and stores of guest memory 10 %, copies between host registers that the JIT makes
  9.5 %, compares and branches 7.5 %, the frame's pushes and pops 6.4 %, loads from the register file 4 %. Guest
  calls as the host's calls are 5 % faster than as jumps (`IL_NOCALLS=1`); longer regions are not faster; two
  threads of the JIT halve the stretches interpreted while code waits, and make the first round faster.
- What was tried against that: the machine code's groups of accesses (one look into the TLB for the accesses of
  a block through one base register, `IL_GROUPS=1`) made no difference that four to six boots of each could
  tell, whether of two accesses or more or of three or more: most are small, and the range's look-up, the flag
  each access tests and the cold code cost about what the look-ups saved do. Registers stored on the ways out
  instead of as written (`IL_WRITEBACK=1`, which now keeps regions and calls: in a region those any of its blocks
  writes are taken as changed throughout) took a fifth longer: a changed register stays live up to every way out,
  the TLB's misses among them, and the JIT spills. The stores' share is mostly the samples' skid from the loads
  and look-ups before them. Kwemu's interpreter is 4.6 % of the samples, the ways out to it and back (the
  engine's loop, the host's, NZCV as four bits) 0.6 %: an interpreter reached without leaving the engine would
  save less than a hundredth of these rounds (of a session with its first rounds it saved a twelfth: The
  engine's own interpreter, above); and a threshold of 64 or 256 instead of 128 changed the session's time by
  nothing measurable.
- Guest registers as arguments (`NUNKERNEL_CPU_IL_ARGS`, a list of registers): SP, X0 and X1 (or X8) after the
  method's three arguments, in the host's registers from block to block, the argument the register within the
  method and stored on every way out. The JIT keeps them in its registers as asked, but the shell's workloads
  took what they take without, and Node.js longer (46 and 52 s, for 37 and 44 without, in turns): every way out
  stores them, every tail call hands them on, and the registers a block reads first are as often others. Off.
- What the engine still leaves to kwemu here: 35 M instructions in 3.5 M calls with regions (FP arithmetic of
  awk's with operands or results it does not make, and code waiting for its region), each call a way out and back
  of some µs. Before the FP and SIMD moves were made (DUP, MOVI, FMOV in musl's string functions) the shell loop
  took 2.3 s as CIL, and before FADD and FMADD awk took 2.4 s more: 600,000 and 11.6 M calls of the interpreter.

**What the JIT makes of a block.** Its listings (`DOTNET_JitDisasm="b_*"` with `DOTNET_JitStdOutFile`; a block's
method is `b_` and its pc) and perf's samples by host instruction (`DOTNET_PerfMapEnabled=1`), for kb's fib and for
the shell's workloads:

- **No profile.** A dynamic method has none ("No PGO data"), and the release JIT takes none from
  `DOTNET_JitSynthesizeCounts`: code off a block's straight way weighs what the straight way does, for the
  registers and for common subexpressions. Only a block that ends in a throw is rare to it, which no way out is.
- **The pair's look-up and its halves'.** The halves' look-ups, off the straight way, begin with the entry the
  pair's own look-up computed, and the JIT made one of the two: the entry and its tag in registers that then live
  across the straight way's branch, with two copies more on it. The first half's look-up now writes the entry's
  place another way (the page's number masked and shifted, for the address shifted and masked), which the JIT does
  not take for the same; the pair's look-up is then six instructions and a compare with the tag in memory.
- **Locals near a call.** A local set in one basic block and read in a later one that holds a call is given a
  register that the method saves: for the return stack's depth that was one push more on every entry, and one for
  padding. The depth is now checked against the limit by a load of its own and loaded again, a native integer, in
  the call's block; what the callee returns has its own local.
- **Nothing across a guest call.** The method's arguments lived across the call in saved registers. After the
  call they are assigned anew, the pointers too: the state's address is a constant of this engine's code, the
  register file's is in the state (`SRegs`, set where the engine enters generated code) and the budget is read
  from it as before. A block with a call had five pushes and two copies at its entry and has one push now.
- **Measured**, thirty runs of each in turns, kb's fib 38 (a call every dozen instructions), milliseconds, the
  least, the first quartile and the median: 625, 659 and 696 before, 601, 617 and 639 after; as one region
  (`IL_REGION=256`) 332, 350 and 365 before and 326, 356 and 366 after, which is nothing. Under the kernel (the
  shell loop, awk, sort and gzip, four rounds a boot, five boots of each in turns; the time in blocks, the least
  and the median): 8,980 and 9,840 ms before, 9,007 and 9,542 after: nothing that these runs can tell. The host's
  noise is 3 to 4 % from run to run, and a first comparison not made in turns had said 8 %.
- **What runs there, counted** (a counter at each site of the generated code, taken out again). A session of the
  four workloads is 16.4 G guest instructions: 9.1 s in blocks made as CIL (0.55 ns each) and 4.75 s in the engine
  with its machine code (0.29). Methods are entered 561 M times, once in 29 instructions; branches within a
  region 1,839 M; calls 332 M, and as many returns; jumps to another page 137 M, within the page 39 M, indirect
  46 M. NZCV is stored as four bits 532 M times (372 M of them at branches within a region, 57 M at jumps, 38 M
  each at calls and returns), and the TLB is looked into 4,784 M times, by 29 % of the instructions.
- **Two bounds.** With flags taken as dead across calls and returns (`AbiFlags`, which the ABI says and the engine
  cannot rely on) 193 M of the 532 M stores are left, and the time in blocks is 1.5 to 3 % less: what NZCV handed
  on as operands instead of bits could give at most. Groups of accesses leave 2,619 M of the 4,784 M look-ups
  (groups of two: 1,910 M) and the time as it was. So the time is not in proportion to the instructions taken
  off the straight way: the look-ups run beside what the block waits for. What that is this host cannot say: it
  has no counters (perf has the task's clock only).
- **By kind of host instruction**, the samples of the eighty hottest blocks: the TLB's look-ups 24 %, stores to the
  register file 14 %, copies between host registers 10 %, guest memory 9.5 %, address arithmetic 7 %, the frame's
  pushes and pops 6 %, arithmetic 6 %, compares 5 %, NZCV as bits 4 %, loads from the register file 3 %, spills
  3 %, the budget 2.6 %. By guest page the samples are twice the machine code's (19,163 for 9,281 at the same
  rate), 1.2 to 3 times on every hot page (awk's evaluator, sort's compare function, musl's malloc and free): no
  one place holds the difference.
- **Tried and taken out.** In a region, registers loaded by need (what a block reads before it writes it, and
  what those it branches to need; after a call four loads in fib's region, for all the region reads): fib as a
  region 334 and 358 ms (the least and the median of twelve in turns) for 331 and 342 with all loaded, and the
  kernel's workloads the same. And registers loaded where a block first reads them, in a region as in a block
  alone, since the listing of a region shows half of what its entry loads spilled to the frame at once (seven of
  fourteen in sort's compare function): fib 405 ms for 337, the kernel's workloads 9,463 ms in blocks for 9,145,
  so the locals of a region pay even where the JIT spills some. Of the 59,547 register writes in the session's
  hot code 6,636 are overwritten before any way out: stores put off to the ways out would save a ninth of them.
- **The host's calls.** On this host a call through a pointer with its return is 1.1 ns, a direct one 0.28, a
  call that ends in a jump through a pointer 0.56 (a loop in C; Enhanced IBRS). In fib a guest call with its
  return costs 3 ns and a jump between blocks 0.44.
- **Not tried**: NZCV as operands on the ways out (the bound above); the state below 2 GB, for addresses without
  a base register in the look-ups; a kind of lazy NZCV for CCMP.
- **Checked**: the unit tests; `eng/a64x --fuzz`, 300,000 tests against Unicorn as blocks, as regions and with
  the engine's interpreter, without a difference; kb's seven checksums as the machine code's with blocks, with
  regions, and with regions without calls taken in; the tests of several CPUs and the kernel's tests of the
  engine on CIL; the shell's workloads with one CPU and two, and Node.js's eleven steps with the output they had.

**What follows.** RyuJIT makes good code of AArch64 seen directly: where code loops it is within a tenth or two of
a translator written for the purpose, and a region of a loop's blocks can be faster. Its price makes it a second
tier, for hot code, compiled in the background, which is how it runs here under the kernel; the first tier is an
interpreter of integer code in the engine itself, with kwemu's behind it for what that leaves. On x64 the engine's own translator is cheaper and its code as good or
better, so CIL is for the hosts it makes no code for: on arm64 this is an engine that runs where only kwemu runs
now, and on x64 it says what such an engine would be. What would make it better there is what goes on in a block,
where nine tenths of the time is; neither the machine code's groups of accesses nor registers stored on the ways
out carried over, nor guest registers as arguments, and regions across pages cost the JIT more than they gave; of
what was tried against the method's own cost only calls within a region paid, a little; and how the CIL is written
changes the JIT's code by an instruction here and a push there (What the JIT makes of a block), a few per cent of
code that is all calls and nothing that the kernel's workloads show. The JIT's throughput is what a large program
waits on.

Diagnostics: `IL_REGION=n` (regions of n instructions at most, made the first time too; 0: none), `IL_NOLOOP=1`,
`IL_NOCALLS=1`, `IL_SPLIT=0` and `IL_WRITEBACK=1` turn off, for comparison, regions, the loops, the calls, the pairs'
halves looked up apart (`IL_SPLIT=2`: on a way of their own, as before), and registers stored as written (stored
on every way out instead); `IL_GROUPS=1` makes
groups of accesses (`IL_GROUP_LEAST=n`, of n accesses at least, three by default);
`NUNKERNEL_CPU_IL_THREADS` the JIT's threads for blocks compiled in the background (by default all the cores but
one, one to four), `IL_JIT_ORDER=fifo` their queue in the order asked for, `NUNKERNEL_CPU_IL_PROMOTE=n` the entries after which a block gets its region (0: regions with
every block, as before), `NUNKERNEL_CPU_IL_UNOPT=1` blocks compiled without the JIT's optimizations until then,
`IL_JIT_LOG=file` the bytes of CIL and the JIT's microseconds of every compile (written at the process's end),
`NUNKERNEL_CPU_IL_INTERP=0` all code without a block's code kwemu's to interpret (none of it the engine's own), `IL_REGION_LOOPS=1` regions of loops only, `NUNKERNEL_CPU_IL_STRETCH=n` the least the interpreter runs of code not made yet (longer stretches
were not faster); `NUNKERNEL_CPU_TIMES=1` times `kw_run`, the engine, its blocks and kwemu's interpreter (`-v`
prints them), and `IL_COUNT=1` has every method count its entries where the machine code counts its host
instructions (`-v` prints the count as theirs). `NUNKERNEL_CPU_KWEMU=1` puts kwemu's interpreter behind the
blocks again, and `NUNKERNEL_CPU_BACKEND=none` has the engine make no blocks (The engine alone).

## The engine alone: kwemu's run loop not called

The engine was built beside kwemu: whatever its blocks did not run, kwemu's interpreter ran, and kwemu made the
events. This is the engine with that part of its own, so that nothing of kwemu's is asked to run guest code: the
first step to a kernel whose CPU is this engine, on the kernel's side, and no emulator of another's making.

**What went to kwemu**, counted by reason in a session of the shell's four workloads (16.4 G guest instructions)
and of Node.js's script (15.2 G), calls of kwemu's run loop:

| | Shell, x64 | Shell, CIL | Node.js, x64 | Node.js, CIL |
|---|---|---|---|---|
| A slice with nothing left at its entry | 296 | 305 | 973 | 1,052 |
| An interrupt waiting at the entry | 8 | 9 | 1,106 | 888 |
| The last instructions of a slice, to end it exactly | 890 | 870 | 1,966 | 1,826 |
| No code at the pc (a page that is not there for it) | 1,823 | 1,823 | 7,481 | 7,460 |
| An instruction without a translation | 0 | 0 | 140 | 0 |
| An instruction handed back | 0 | 0 | 8,355 | 10,273 |
| Code not made yet that the engine's interpreter did not run | – | 32,518 | – | 1,104,973 |

On machine code nearly all of it is events: of Node.js's 15.2 G instructions kwemu interpreted 1,488. Seven in
eight of the instructions handed back are accesses in two pages of which one faults, the others FP whose result
is a NaN. On CIL the first tier's interpreter, which had integer code only, left 20.8 M instructions to kwemu.

**What was built** (`CpuEngine.Interpreter*.cs`, `SoftFloat.cs`; 3,000 lines), from the Arm ARM and from kwemu's
interface (`include/kw_emu.h`), with none of kwemu's code read or copied:

- **The whole instruction set in the engine's interpreter**: ARMv8.0-A at EL0 with FP and AdvSIMD and the
  optional features of the contract (AES, PMULL, SHA-1, SHA-2, SHA-512, SHA-3, CRC32, the LSE atomics). The loop
  that ran integer code for blocks made as CIL is as it was; everything else is one call an instruction
  (`Rare`): system instructions, exclusives of one register and of pairs, acquire and release, CAS and CASP, the
  atomics, the structures of vectors (LD1 to LD4, ST1 to ST4), loads and stores whose bytes lie in two pages,
  scalar FP, and every class of AdvSIMD lane by lane on copies of the registers. An instruction changes nothing
  unless it retires: its pages are found first.
- **The guest's floating point in software** (`SoftFloat`): a number as a sign, an integer and a power of two;
  a result exact in up to 128 bits and one bit for what is below; then rounded as the Arm ARM's `FPRound` does,
  by any of the rounding modes, with FZ, DN and AHP, the underflow that is found before rounding, and the
  cumulative flags. NaNs are made as A64 makes them, whatever the host's are. Managed code has no way to read
  the host's FP flags, so nothing here uses the host's arithmetic for a result.
- **Every back end falls back on it** (`CpuEngineOptions.Complete`, which the kernel's host sets): an instruction
  without a translation, one that hands itself back, an access in two pages that faults, the last instructions
  of a slice that no block fits into (a slice now ends where its budget does, to the instruction). The engine
  comes back with a stop, a system call, a fault (of code too), an illegal instruction, a breakpoint or a
  misaligned access, and the host makes the kernel's event of each as kwemu's contract has them.
- **What the CPU says of itself** is what kwemu's says, read in a guest by a program that tries every MRS of the
  system register space and prints what does not trap: the ID registers that EL0 may read (all zero but
  MIDR_EL1, MPIDR_EL1, ID_AA64PFR0_EL1, ID_AA64DFR0_EL1, ID_AA64ISAR0_EL1 and ID_AA64MMFR0_EL1), CTR_EL0 and
  DCZID_EL0, a counter of a gigahertz that counts the guest's instructions (CNTVCT_EL0: a loop of 600,012
  instructions moves it by as many, on kwemu and on the engine), TPIDRRO_EL0 as zero. The same program has an
  atomic, an acquiring and an exclusive access at an odd address, a BRK and an undefined word: SIGBUS, SIGTRAP
  and SIGILL on both. Its output on the engine is kwemu's, line for line.
- **An engine that makes no blocks** (`CpuBackend.None`, `NUNKERNEL_CPU_BACKEND=none`): the interpreter from one
  page of code to the next, for a process that can have neither the engine's machine code nor dynamic methods.
  Without it such a process would have no CPU once kwemu is gone.

**Checked against Unicorn** (`eng/a64x --fuzz` with `FUZZ_OWN=1`: each test by the interpreter; `FUZZ_ANY=1`:
any random word a test's instruction, not only one that the engine makes code for; `FUZZ_FPCR=1`: FPCR's
rounding mode, FZ, DN and AHP at random; `--fpsr`: FPSR compared):

- Nearly two million tests, of every class and of the FP and SIMD class alone, for one CPU and as one of
  several: no difference in a register, a flag, FPSR or a byte of memory. With the rounding mode deliberately
  ignored, 167 of 50,000 tests differ: the tests do reach what they are meant to.
- A word that the interpreter has for no instruction is then given to Unicorn. It ran 25,000 of a million such
  words, and every one is of an extension that the guest's CPU has not: arithmetic of halves, RDM, FCMA, FHM,
  the dot products, SM3 and SM4, LOR, RCPC2, FlagM, pointer authentication, FRINT32 and its kin, JSCVT (sorted by
  their encodings, none left over). The other way round, a word that the interpreter runs and Unicorn does not,
  would be a difference, and there is none.
- Golden files of such runs are unit tests (`fuzz-own.txt`, `fuzz-own-vectors.txt`: 100,000 tests each).
  `WholeEngineTests` has the events (what EL0 may not run, a BRK, a misaligned exclusive or atomic access, a pc
  that is not aligned or not code, a store in two pages of which one is not there, a slice ended at its budget,
  an interrupt that waits), and the programs of the other tests on each back end against the interpreter alone:
  the same registers, flags, FPSR and data. With the arm64 back end on an emulated CPU the same tests pass.

**Under the kernel**, kwemu's run loop is not called: in a boot and the shell's workloads, with one CPU and two;
in Node.js's script (its eleven steps with the output they had); in the SDK's script (28.8 G instructions); on
machine code and on CIL. `-v` prints the calls by reason, should there be any. Times, once each:

| | With kwemu behind the blocks | The engine alone |
|---|---|---|
| Node.js's script, x64 | 8 to 10 s | 9.1 s |
| Node.js's script, CIL | 35.0 s | 29.1 s |
| The SDK's script, x64 | 46.3 s | 43.3 s |
| The shell's awk and sort, x64 | 0.55 and 0.29 s | 0.57 and 0.29 s |
| The shell's awk and sort, CIL | 1.39 and 0.52 s | 1.28 and 0.54 s |

On CIL the first tier now runs everything of code that is not hot: the 1.1 M ways out to kwemu and back are
what Node.js gains.

**The interpreter alone** (`NUNKERNEL_CPU_BACKEND=none`) runs the shell's four workloads in 157.6 s of `kw_run`
for 16.45 G instructions, 9.6 ns each: the shell loop 3.4 s, awk 23.2, sort 10.1, gzip 2.5, where kwemu's
interpreter alone (`--no-jit`) takes 2.0, 12.7, 4.3 and 1.3. Two thirds of the time is the loop over the words
itself: kwemu decodes a block once into operations and runs those, and this decodes every word every time,
which is right for code that runs a few times and not for a CPU's only tier. A decoded form would be the next
thing for a host that has nothing else. (It has one now: The interpreter on a decoded form, below.)

**What is weaker, or other, than kwemu.** A store into code takes effect as before (The engine as built). CASP of
two 64-bit registers and STXP of two, with several CPUs, are atomic among themselves and not against a plain
store between their compare and their store: the runtime has no instruction for 128 bits. A slice ends exactly
at its budget now, as kwemu's does. A fault's address is some byte of the page that is not there, as the
contract says, and need not be the byte kwemu names.

**A part of the kernel.** The engine stands where kwemu stands in the kernel and reads the kernel's structures:
it is the kernel's, not the host's, and is under the kernel's license (GPL-2.0-or-later, as kwemu and its
contract are). Its sources are in `kernel/cpu`: the engine, and with it what was the host's glue (`KernelCpu`: the
CPU's structure, the page tables' walk, the events; `KernelCpuHooks`: the kernel's functions rewritten to come
here). The host has no reference to its assembly (`Nunkernel.Kernel.Cpu.dll`). It finds the type by name
(`KernelSideCpu` in Nunkernel.Host: already in the process, or in that file beside the application), hands it the
kernel's module before that is compiled, each instance's memory and the one import the rewritten functions call,
and shows what it reports: counters by name (`LinuxMachine.GuestCpuCounters`) and the lines of `-v`
(`GuestCpuReport`), which are the kernel side's own words. Nothing of the engine's types is in the host's.
It is one file with the kernel's own assembly since, and the kernel's functions call it there (One file with the
kernel, below).

### A kernel without kwemu

The engine ran everything, and kwemu was still in the kernel's file: its code, and of the contract what the
linker had put into the kernel's own functions. `kw_cpu_init`, `kw_set_isa`, `kw_isa_supported`,
`kw_clear_reservation`, `kw_host_reset` and `kw_flush_tlb_all` are not functions of that file (they are inside
`kw_cpu_setup`, `kw_resume` and the others that call them), so there was nothing to rewrite by name, and kwemu's
initialization of a CPU's 32 MiB and its flushes went on running, each flush after the engine's. (They cost
nothing that can be measured: a session of process starts and pipes has 3,830 flushes, and its times are the same
with the rewritten functions returning after the engine's flush.) To have no kwemu, the kernel had to be built
without it.

**The kernel's end.** Upstream's build links kwemu into the kernel as a library (`KWEMU=`), and the kernel calls
it by eleven functions: the ten of `include/kw_emu.h` and one for its profiler. `kernel/cpu/kw_emu.c` is those
functions and nothing else, compiled with upstream's header and linked in kwemu's place: each of the contract's
functions is a call of an import of the module `kw_emu` with the same name and arguments (`kw_cpu_init` with two
more: the size of a CPU's block and the version of the contract, which the kernel was built with). `kw_abi_version`
stays a function that returns the header's number, which the kernel compares before it has a CPU and upstream's
bundler reads out of the module, and `kw_debug_last_stop` (which of kwemu's tiers saw the last stop) says none.
`eng/build-kernel.sh` runs upstream's own build of the pinned commit with that library, and needs no Zig for it.
Of upstream one number is changed, by the patch in `kernel/patches`: the size of a CPU's block in the kernel's
memory, which is kwemu's 9 MiB upstream and one page here (the engine keeps its TLBs and its code outside the
kernel's memory, and in the block 144 bytes), so that the guest has 9 MiB more for each CPU: 254,100K of 256 MiB
where it had 244,888K. Binaryen, which lowers the kernel, puts most of the eleven into their callers, so that the kernel's
functions call the imports themselves.

| | With kwemu (and Nunkernel's patches to it) | Without |
|---|---|---|
| `kernel/unkernel.wasm` | 12,924,251 bytes | 12,049,120 bytes |
| The kernel's functions, and their code | 15,505; 7.22 MB | 14,119; 6.43 MB |
| Functions too large for the JIT as one method | 9 | 4 |
| `kernel/unkernel.cil.dll` | 12.1 MiB | 10.9 MiB |
| Imports of the CPU's | `kw_host_jit_caps`, `_compile`, `_free` | the nine of `kw_emu` |
| A CPU's block (`KW_CPU_SIZE`) | 32 MiB | 4 KiB, of which 144 bytes are used |

**The engine's end** (`KernelCpu.Seat.Imports`) is the whole contract:

- `kw_cpu_init` clears the block and leaves the CPU as new: nothing known of any address space, no code, every
  optional part of the instruction set. A kernel built with another version of the contract is refused there.
- `kw_run` is what the rewritten run loop was. `kw_set_pgd` stores the page table's root and takes the address
  space (what the engine knew of the one that leaves is kept, as before); `kw_flush_tlb_all` and
  `kw_flush_tlb_range` drop what they name; `kw_clear_reservation` closes the monitor (which every entry of a run
  closes too).
- `kw_isa_supported` says all eight parts, and `kw_set_isa` leaves out those the kernel does not name (`kw.isa=`
  on its command line): an instruction of a part that is left out is no instruction, in the interpreter and for
  every translator (`CpuEngine.SetIsa`: its classifier is asked before any other, and what was translated goes),
  SHA-512 goes with SHA-256, and `ID_AA64ISAR0_EL1` says of each part what is run. The parts are written into the
  CPU's block, behind the public fields, which is the CPU's own and is in a snapshot of the kernel's memory.
- `kw_host_reset`, which a kernel restored from a snapshot calls in its new instance, makes the CPU as new but for
  those parts, which it reads back from the block: the engine of a restored machine is another process's.

**The host** binds the imports of `kw_emu` to what the kernel's side gives for them, by name, and knows no more
of them than that. `--cpu-engine` chooses how the engine runs the guest's code (below). Nothing is rewritten when the kernel is
loaded, so its saved assembly (`kernel/unkernel.cil.dll`) is what runs: with `--cpu-native` the rewritten kernel
was compiled at every start, a second or two. Without the kernel side's assembly the machine does not start.

**The engine as it is asked for.** `--cpu-engine NAME` (`LinuxMachineOptions.CpuEngine`; the desktop app takes it
too) names what the engine makes of the guest's code: `interpreter`, nothing (its interpreter alone, The engine
alone above); `il`, blocks of hot code as CIL for the runtime's JIT, with the interpreter as the first tier
(Blocks made as CIL); `jit`, blocks as machine code of its own, x64 or arm64, with the interpreter for what has no
translation. Without it the engine is the best the process can have, `jit` on x64 and arm64 under Linux and
Windows, or what `NUNKERNEL_CPU_BACKEND` says (`il`, `none`: the option goes before it). A kind that the process
cannot have gives way to the next, `jit` to `il` and `il` to `interpreter`, and the log says so; `-v` says what runs
(`guest code: the guest CPU engine, x64 code`, `blocks as CIL for the runtime's JIT`, `its interpreter alone`). The
short script of the checks runs the same 773 M instructions each way: all but 42,000 in blocks as x64 code, 4.5 M
in the interpreter before their blocks were made as CIL, and all of them in the interpreter.

**kwemu's code is gone from the repository** with it: the host's `JitHost` (which compiled kwemu's Wasm modules
to CIL) and `Nunkernel.Runtime.Native` (the spike that compiled them to x64), their options and tests; on the
kernel's side `KernelCpuHooks` and every path of `KernelCpu` that called kwemu's run loop; and the six patches to
kwemu in `kernel/patches`. A kernel that has kwemu in it (upstream's own) is refused by the host, which says why.
Of the compiler (`Nunkernel.Runtime`), what was for kwemu's modules alone is gone too: modules linked to another
module's memory and table, locals that mirror memory and address bases. Tail calls, SIMD and dispatch loops, which
are WebAssembly's own or serve any module, stay with their tests.

**Checks.** The script builds the same file twice, byte for byte. (While the script could still build the kernel
with kwemu, it gave the kernel the repository had before but for 172 bytes: the revision of the patched linker in
the banner, which is another in every build of that linker, and what follows from it.) The kernel without
kwemu boots and says of itself what the other said (`/proc/cpuinfo`, the features of its banner line).
The shell's workloads take what they took, on x64 code and on CIL, with one CPU and with two (awk 0.56 to 0.63 s
and 1.27 to 1.38; the same instructions, 16.45 G); `--cpu-engine interpreter` runs them in the interpreter with no block made.
Node.js's script prints the eleven hashes it printed on the kernel with kwemu, in 9.2 s on x64 code and 30.0 s on
CIL, and the SDK's script ends every step with 0 in 37 to 41 s (28.8 G instructions). The kernel's tests pass (58
of 60, two skipped for what is not built here), snapshots among them: a machine restored from a snapshot goes on,
with one CPU and with two. A browser in the guest has been run on it on Windows on Arm, on hardware (not among these checks: the repository's
owner did). A test for each optional part, on every back
end, has the part's instruction run, be no instruction once the part is left out (while one of the same class
that is of no part runs on), and run again; the fuzz beside Unicorn has no difference in 500,000 tests on x64
code, CIL and the interpreter. From the kernel's command line, `kw.isa=-crc32,-lse` takes `crc32` and `atomics`
out of `/proc/cpuinfo`, `ID_AA64ISAR0_EL1` reads 0x100002120 in a guest program, and that program's LDADD, CAS and
SWP are SIGILL where they were SIGBUS for their address, while LDAR, LDXR and STLR are as before; `kw.isa=armv8`
leaves `fp asimd cpuid`.

**One file with the kernel.** The kernel's saved assemblies (`kernel/unkernel.cil.dll`, and the SMP kernel's)
hold the engine: `eng/update-kernel` saves the kernel's CIL as before and then puts the engine's assembly, as the
checkout builds it, into the same file (ILRepack, a tool of that script alone: `.config/dotnet-tools.json`). The
host looks for the kernel side's type in the assembly that CPU 0's kernel is loaded from, and runs guest code by
that one (`-v`: `the guest CPU engine, x64 code, in the kernel's own assembly`; `LinuxMachine.
GuestCpuIsOfTheKernelsAssembly`).

- **Which sources.** The engine carries a hash of its sources (`KernelCpu.SourceHash`, made when it is built),
  which stays with the type where it goes. `Nunkernel.Kernel.Cpu.dll` is still built and laid beside the
  application: where it is of other sources than the engine in the kernel's assembly, somebody is at work on
  `kernel/cpu`. The kernel's assembly calls the engine it holds and no other, so it is left aside then: the
  kernel is compiled when the machine starts and the assembly beside the application runs, with a line in the
  log that says so; `eng/update-kernel` puts the two together again, and the test
  `TheRepositorysKernelAssembliesHoldTheKernelsCpu` is skipped with that advice until then.
- **Precompiled, too.** An image precompiled to native code (`--precompile`) is made of the saved assembly where
  that holds the engine, and so has the engine in it, compiled ahead with the kernel, and the calls between them.
  Until then it was made of the kernel's module again, with every function whole, which crossgen2 compiles best,
  and the saved assembly has the huge ones split; in the fork, pipe and yes loops of the checks the two took the
  same (0.13 and 0.14 s, 0.33 and 0.31, 1.27 and 1.27).
- **Where the two are not one.** A kernel that is compiled when the machine starts (another kernel file, a
  saved assembly that is stale) has no engine in it: the assembly beside the application runs, by imports that
  the host binds, as before. Without either the machine does not start, and says which is missing.
- **An application without the engine's assembly.** `Nunkernel.Kernel.Cpu.dll` beside the application is for
  that case alone. Built with `-p:NunkernelKernelCpuBeside=false`, an application has nothing of the kernel's
  side in it but the kernel's own files (`unkernel.wasm` and its saved assemblies), and runs them as they are:
  one CPU and two, each engine, precompiled or not. What it cannot do is compile a kernel that has no saved
  assembly.
- **The kernel's code calls the engine's.** The saved assemblies are compiled with the imports of `kw_emu` bound
  to a type of the engine's, `Nunkernel.GuestCpu.KwEmu`, whose static methods are the contract's functions by
  name: where an import is a delegate that the host fills in, these are calls of those methods, and once the two
  assemblies are one the calls stay inside it (`kw_emu_run` is `call KwEmu.kw_run`, and the file has no reference
  to another assembly of the engine's). That is a thing of the compiler's, for any module
  (`WasmCompilerOptions.StaticImports`: an import module by a type's static methods; the saved assembly says
  which, loads only when it holds the type, and is instantiated with nothing bound for that module), and of
  `--save-assembly` with `--cpu-in-assembly`, which `eng/update-kernel` gives. An assembly saved so and not put
  together yet does not load, and the kernel is compiled instead.
- **A CPU's engine is its kernel's.** The kernel's state is static fields of its assembly, so each CPU of a
  machine is a load of the assembly, and now of the engine in it: `KwEmu`'s calls go to the seat of that load.
  What the CPUs of a machine share (new code announced to all, the lock of what no instruction of the host's
  makes atomic) is made of the runtime's own types, since one load's types are not another's, and the engines
  find it themselves: the first engine of a machine keeps it for the process under the address of the kernel's
  memory, which all of a machine's instances have and no other machine's, and the others take it from there.
  Each CPU counts and reports for itself: the host adds the counters up, and `-v` has the lines of the CPUs
  after the first as `cpu 1:`, `cpu 2:`.
- **The engine uses the memory of the kernel it is in.** The kernel's compiled code has where its memory is in
  its assembly's state (`Wasm.State`: `Mem`, `MemSize`), and in that assembly the engine takes it from there at
  the kernel's first call (`KernelCpu.Seat.Memory`), as upstream's emulator uses the memory of the module it is
  in. The host tells it nothing. Only the engine beside a kernel compiled at start-up, which is another
  assembly's, is told by the host (`Attach`).
- **The host speaks with it through the kernel.** A kernel's host knows the kernel by its imports and exports,
  as upstream's does, and the engine is a part of the kernel: so what the two have to say goes by exports of
  the kernel, which `kernel/cpu/kw_emu.c` has beside the contract's functions, as text in a page of the kernel's
  memory (`kw_emu_words`). `kw_emu_option`: "name=value", something the machine was asked for ("engine" from
  `--cpu-engine`; "instances", how many instances of the kernel there may come to be), before the kernel runs;
  a value that is none of the name's is refused with why. `kw_emu_text(kind, index)`: a line of a kind, what
  the engine is, what the log should say when it starts, what it did, what it counts ("name=number").
  `kw_emu_close`: the instance runs no more, and the engine lets go of its code. Each is in the kernel a call of
  an import of `kw_emu` (`kw_option`, `kw_text`, `kw_close`), which the engine answers like the contract's. The
  engine is made at the first thing asked of it, by nobody outside the kernel, of what it was told until then.
- **What the host knows of it.** No name of the engine's is in the host. It has a notion of a part of a kernel
  that the kernel's side brings and that answers one of the kernel's import modules (`KernelPart`), and finds
  one by what the kernel's files say: a saved assembly names the type its imports of a module are calls of, and
  that type is the part; else an assembly beside the application (`Nunkernel.Kernel.*.dll`) names the module and
  the type in its metadata (`Nunkernel.ImportProvider`). It speaks with a part by the kernel's exports named
  after the import module (`M_words`, `M_option`, `M_text`, `M_close`), and a kernel that has a part and not
  those exports does not start. What is left that it asks a part's type itself, by name, is what it must know
  before it loads a kernel: whether the process can have the part, and a hash of its sources. For a part beside
  the application it also does what it does for any import of a kernel compiled at start-up: it binds the
  imports' functions and says where the instance's memory is (`Open`). An import module of the kernel that
  neither the host nor a part answers stops the machine before it starts, with the module's name.

Checked: the shell's workload with one CPU and two on each engine, by calls inside the assembly; an assembly
saved for it and not put together is refused, and the kernel compiled; the compiler's tests with one for imports
bound when a module is compiled (209 of 210), the kernel's (62 of 64, two skipped for what is not built here),
the host's (92 of 98), the engine's and the containers'.

### The interpreter on a decoded form

`--cpu-engine interpreter` is all a process has that may make neither machine code nor dynamic methods, and the
interpreter was built as a first tier: every word through a nest of switches every time, 13 ns an instruction
here. In a profile of the short script of the checks (773 M instructions, 10.5 to 11.3 s of `kw_run`) the loop
was 76% of the process: taking the fields out of a word and finding the instruction's form by two or three jumps
were the larger part of it, and the loop's own variables (the pc, the count) lived on the stack, since the loop
called the TLB's fill and the rest of the instruction set.

**The decoded form** (`CpuEngine.Interpreter.Decode.cs`): 16 bytes an instruction, the word it was made from, one
of 144 forms, three registers and an immediate as the form wants it (a branch's offset, a logical immediate's 64
bits, the two shifts that a bit-field instruction is, a condition as the sixteen values of NZCV it holds for).
The forms are those that were met: of the instructions the short script ran, thirty kinds (counted finer than the
forms: by width, by which register is 31) were 79% and a hundred 97%. Register 31 is what each form's
instructions have it as, and the decoder picks the form by it (CMP is not a SUBS that throws its result away, MOV
not an ORR of the zero register); what a form does not cover stays undecoded.

- **Kept true by the page, not by the word.** A decoded instruction says nothing but what its word says: not
  where it is (a branch keeps its offset), nor what this CPU has (the instructions that an ISA option leaves out
  are none of the forms). At first the loop compared the op's word with the code's at every instruction, and
  nothing had to be watched. That was two loads and a compare of the eighteen instructions between one guest
  instruction and the next, and a second stream of memory (the code itself) beside the ops. Now a page's ops are
  the page's (`SourcePage.Ops`), and a page with ops is one that code was made from, as a page with blocks is: it
  is in no entry of the write TLB, a store into it comes by the engine, and the ops are compared with the page
  before the loop runs any of them again (`TrustOps`, `CheckOps`: 1,024 compares). An instruction that the code
  itself stores is still the one that runs next. One that the kernel or another CPU stores is seen where the
  blocks see it, and where hardware has to: at the kernel's flush of the mapping, at IC IVAU. The shell's short
  workload took 4.9 to 5.7 s of `kw_run` after it and 6.1 to 7.1 s before (one host, four runs each).
- **A branch decides nothing but an address.** The interpreter's own conditional branch is one branch of the
  host's for all of the guest's, which the host predicts badly, and what follows it, the jump by the next op's
  form, depends on the same thing. So where a branch stays in its page (and the engine makes no blocks and
  counts no code), the loop works out how far it goes, the branch's offset or one instruction, by arithmetic
  on the condition and goes on there (`jump`): the host has one thing to predict, where it had two. For that the
  loop counts the instructions it may still run, and no longer where the stretch ends, and a page's ops have one
  more op after the last, which says that the page has ended (`Kind.End`). The shell's short workload took 4.6
  to 4.8 s of `kw_run` after it (4.9 to 5.7 s before), and Node.js's script 83.1 s in all (88.9 s).
- **Each form its own jump.** With counters of a real CPU (a Ryzen 7 5825U, Zen 3: `perf stat`) the loop was
  two thirds of the cycles and three quarters of the mispredicted branches, 0.4 of them an instruction of the
  guest's, and taking the conditional branch out (above) took none of them away there: what that CPU predicts
  badly is the one jump by the next op's form, which has two hundred targets. So an engine that makes no blocks
  runs a second loop, `LoopAlone`, in which each of the 70 forms that run most ends in its own jump by the next
  op's form, among those 70 (they are the first of `Kind`, so that each jump's table is short; any other form
  goes by the one jump as before). The jump after an ADD is then predicted by what follows an ADD. There: 338 M
  mispredicted branches before and 238 M after, 25.2 G cycles and 22.1 G, 6.16 s of `kw_run` and 5.07 s (three
  runs each). On the Xeon this was written on, the two loops took the same time. In that loop a branch of
  the guest's is a branch of the host's again, with a jump of its own for each way: not taken, and taken. The
  host predicts which, and then what follows a branch of that form that went that way, where the arithmetic
  above left it one jump to predict both by. On the Xeon: 3.8 to 3.9 s of `kw_run` in the shell's short
  workload against 4.6 to 4.7 s of the one loop, run in turns. The second loop is not
  written by hand: `tests/Nunkernel.GuestCpu.Test/LoopSourceTests.cs` makes
  `CpuEngine.Interpreter.Alone.g.cs` from `Loop` and fails when the file is not what `Loop` makes. With all
  195 forms that go on to a next instruction the method was more than the JIT optimizes (it fell back to
  unoptimized code, three times slower), and with its many ways back the tiers compiled it ten times, so it
  is compiled once, with full optimization. `NUNKERNEL_CPU_OWN_JUMPS=0` runs the one loop, to compare.
- **The loop is where its op is.** The loop went by where the instruction is in the host's memory and worked
  out the op's place from that at every instruction, with what it added to get there, which the host had no
  register for, read from the stack each time. Now the op is where the loop is and the next instruction's is the
  next op; where the instruction is, for its pc or when the loop comes back, is worked out from the op, by the
  few forms that ask (ADR, BL, the loads of literals, a branch that leaves the page). A page's ops are 16 KiB at
  a multiple of 16 KiB, so that a branch stays in its page where the two ops' addresses differ below that. The
  shell's short workload: 3.4 to 3.5 s of `kw_run` (3.8 to 3.9 s before, on the same day).
- **Beside what it was** (the same host and hour, the base's interpreter and this one in turns, once each, before
  the last of these): the shell's four workloads 25.7 s and 20.4 s (106.2 s and 82.8 s of `kw_run` for all four
  rounds), Node.js's script 80.7 s and 71.1 s, the .NET SDK's 265.8 s and 222.3 s, the browser's 336.0 s and
  301.2 s. Node.js's script ran 24 times in a row after that, 71.2 to 79.5 s, every step as it should be.
- **A page that is known at another address.** A page's blocks are those of an address it is mapped at, and a
  new address has none; its ops are the page's, at every address. So where the engine meets a page it has ops
  of at an address (or with a register map) it has not had it at, it compares the ops with the page: the kernel
  may have given the page to other code since (a page of its cache), and no flush says so of an address that
  had no mapping. This was missing when the loop stopped comparing words, and found by reading, for a fault that
  Node.js's script had once in 36 runs (its crypto step ended with 139) and that is not known to be this: in a
  run that counted, no page was met so with other code in it.
- **How many pages.** A page's ops are 16 KiB from when its code is first interpreted, of
  `CpuEngineOptions.DecodedPages` pages at most (`NUNKERNEL_CPU_DECODED_PAGES`): 2,048 where the interpreter is
  the whole engine (32 MiB) and 512 behind blocks. One page more takes the ops of the next page in turn that the
  interpreter has not started in since its turn came last. With the word compared at every instruction the
  number hardly mattered (Node.js's script, code of more than 4,000 pages: 91.8 s of `kw_run` with 512 pages and
  91.3 with 2,048); now a page that loses its ops is entered by the run loop again, and it does: 670,000 pages
  lost theirs with 512 and 34,000 with 2,048, and the script's own total was 91.2 s and 88.9 s; on CIL 46.4 s
  with 64 and 42.7 with 512.
- **A loop that calls nothing** (`CpuEngine.Loop`). The op, a jump by the op's form, the form's few
  instructions, the next. What needs a call the loop comes back for: an op to decode, and an instruction that is
  run from its word (`CpuEngine.One`, the loop of before with one instruction a call): every instruction without
  a form, and every load or store that finds no entry of the TLB, which that fills or finds to be a fault. A form
  is all of its instruction or none of it, so nothing is half done when the loop comes back. In the shell's
  workloads 1.9% of the instructions were run from their words before the last few forms were added (FMOV between
  X and D, EXTR, STP of the zero register, MRS of FPCR: a third of them); what is left is FP and SIMD arithmetic,
  the exclusives, and a long row of rare forms.
- **From page to page.** A stretch ended wherever a branch left its page, every eighteen instructions: back to
  the run loop, the page's look-up, the interpreter's set-up. An engine that makes no blocks now goes on in the
  loop where it has been in the page before and the engine still has that page at that address (the page's id in
  the slot the run loop itself looks at, so that a flush or another address space ends it as it ends the run
  loop's own answer), unless an interrupt or another CPU's announcement waits. The four workloads were 818 M
  calls of the interpreter, and are 1.9 M.

**Measured**, the old interpreter (the commit before) and the new in turns on one host, a Xeon at 2.1 GHz
(seconds as the guest's `time` has them, the fourth round; `kw_run` of the four rounds, 16.45 G instructions):

| | Before | Decoded | |
|---|---|---|---|
| The shell loop | 4.77 | 2.67 | 1.8 |
| awk | 31.80 | 16.09 | 2.0 |
| sort | 13.62 | 5.05 | 2.7 |
| gzip | 3.49 | 1.48 | 2.4 |
| `kw_run`, the four rounds | 218.7 | 104.2 | 2.1 |
| Node.js's script, `kw_run` (14.6 G instructions, its eleven hashes as they were) | 184.6 | 91.8 | 2.0 |
| Node.js's script on CIL, `kw_run` (199 M of 15.0 G instructions interpreted) | 33.8 | 33.2 | |

13.3 ns an instruction became 6.3. kwemu's interpreter cannot be run beside it any more; by the old interpreter's
times on both hosts (The engine alone: 2.0, 12.7, 4.3 and 1.3 s for kwemu's where the old one took 3.4, 23.2,
10.1 and 2.5) the new one takes 5 to 18% less than kwemu's did. On CIL the first tier is a hundredth of the
instructions, and the gain is within what two runs differ by. Blocks as machine code leave the interpreter one
instruction in ten thousand.

On the short script the decoded form alone took `kw_run` from 10.5–11.3 s to 5.8, going on from page to page to
5.1–5.3, and the last forms to 5.0. Two things changed nothing that could be measured: the loop's variables in
registers (the loop apart from everything that calls: 5.6 to 5.8 s), and a jump by the next op's form at the end
of each of the 48 most frequent forms instead of the one jump all share (4.96 to 5.37 s against 5.15 to 5.23),
which is not kept. So the 13 cycles an instruction are not the 25 or so host instructions it takes; a quarter of
the loop's samples are at the jump by the form and the load before it. Whether that is the jump mispredicted or
its operands late from the cache, this host does not say (it counts nothing).

**Checked.** The golden files of the interpreter's tests, recorded with the old interpreter once Unicorn had
agreed, are unchanged and pass. `DecodedFormTests`: 40,000 random tests (instructions of every kind, random
words, the FP and SIMD class) leave the same registers, flags, memory and stops by the decoded forms as from the
words (`DecodedPages` 0), with the default table and with one page for all code; loops that call into another
page and run from a page's end into the next count every instruction and end a slice of 1 or 7 instructions at
its last; a page that is another page now, or has other words, runs as it is once the engine is told; an
instruction that the code writes over one it is about to run is the one the interpreter runs. The fuzz beside
Unicorn has no difference in 1,300,000 tests, a million of them with the forms as they are (the interpreter on
templates, random words and the SIMD class in every mode of FPCR, x64 code, CIL). Under the kernel the tests pass
(61 of 63, two skipped for what is not built here; with two CPUs on the interpreter among them). In the first of
twelve runs of them one test failed; which one was not kept, and it did not fail again. The engine's tests pass
with the arm64 back end on an emulated CPU as well (178 of 179).

### Beside kwemu, every way

The three ways kwemu ran guest code on `main` (78b5834: its interpreter, `--no-jit`; its JIT's modules compiled
to CIL, the default; and to machine code, `--jit-native`) and the engine's three here (`--cpu-engine interpreter`,
`il`, `jit`), once each on one host (a Xeon at 2.1 GHz, four cores), in seconds as the guest counts them: the
shell's loop, awk, sort and gzip (their fourth round, added), Node.js's script, the SDK's script and the
browser's pages (`eng/a64x/bench`; each script's total).

| | Shell | Node.js | .NET SDK | Browser |
|---|---|---|---|---|
| kwemu's interpreter | 29.3 | 99.7 | 282.3 | 303.9 |
| kwemu's JIT, to CIL | 6.6 | 51.0 | 190.0 | 194.7 |
| kwemu's JIT, to machine code | 10.9 | fails | 219.0 | 275.2 |
| The engine's interpreter | 26.9 | 102.3 | 246.5 | 343.9 |
| The engine, blocks as CIL | 3.6 | 40.8 | 143.2 | 150.0 |
| The engine, blocks as machine code | 1.6 | 13.9 | 45.9 | 29.8 |

Node.js's hashes are the same in five rows; with `--jit-native` its first benchmark ends with 1 and the eight
steps after it with 133, which was not looked into. The browser's pages compute the same and its screenshot has
the same digest in all six, and every step of the SDK's script ends with 0.

- **The interpreters** are a match: the engine's is ahead where code is integer code (the SDK 1.15 times, the
  shell 1.09) and behind where much of it is SIMD, crypto or FP, which it runs from the word, a call an
  instruction: Node.js's crypto 5.5 s to 7.7 and zlib 34.4 to 38.9, the browser's canvas 17.0 to 24.6 and js 20.3
  to 28.0 (the browser as a whole 0.88).
- **Blocks as CIL** against kwemu's modules as CIL, both by the runtime's JIT: 1.8 times in the shell, 1.25 to
  1.33 in the three others.
- **Blocks as machine code** against kwemu's default: 4.2 times in the shell, 3.7 in Node.js, 4.1 in the SDK, 6.5
  in the browser (its dom page 73 s to 7.6, the screenshot 79 to 9.0; the SDK's build 55 to 12.6).

One run each: a few percent are not a difference. Speedometer was not among them.

**More forms, and the host's arithmetic for scalar FP.** Beside kwemu's interpreter (Beside kwemu, every way)
this one was behind in Node.js's crypto and zlib and in the browser's canvas and js pages. There 5.5% of the
instructions were run from their words (786 M of 14.6 G in Node.js's script, 2.0 G of 36.0 G in the browser's),
and a profile of the two pages had a tenth of the time in the soft-float, a tenth in SIMD an element at a time,
and 7% in `One`. Two things were done. The forms that were missing among those words are forms now, 207 in all:
MOV of the zero register and MVN, CSEL and its kin with the zero register or an inversion, loads with a sign,
loads of a literal, stores of the zero register by every addressing mode, ADD, SUB and CMP of a register
shifted right, CMN and CCMN, the 32-bit extended forms, MSUB, UMADDL, SMADDL, the high halves of a product,
division, ASRV, RBIT and REV, pairs of W registers, V registers at an offset that is not scaled or is a
register's, and LDAR and STLR of a CPU that is the only one. And scalar FADD, FSUB, FMUL, FDIV, the fused
ones, FCMP and FCCMP, SCVTF, UCVTF and FCVT to an integer go by the host's arithmetic where blocks made as CIL
take it (`IlTranslator.Arith` and its kin: FPCR the default, and the result and FPSR's flags exact, else the
soft-float as before). In the browser's script half of the instructions that were run from their words are
left (1.03 G).

Once each, as above: Node.js's script 102.3 s to 90.4 (zlib 38.9 to 30.3, crypto 7.7 to 6.9), the browser's 343.9
to 337.0 (js 28.0 to 24.5, canvas 24.6 to 21.9; its dom page and the screenshot, three quarters of it, took what
they took: 115 and 142 s), the shell's four 26.9 to 25.2, the SDK's 246.5 and 250.6. So Node.js is a tenth under
kwemu's interpreter now, and the browser still a tenth over it, for a reason that is not in these words: the
dom page and the screenshot were not profiled. What is left of the words is SIMD (MOVI, DUP, INS, the lanes'
arithmetic), the exclusives, system registers, and scalar FP's way out of the loop and back.

The engine's tests and the kernel's pass as before; the fuzz beside Unicorn has no difference in 1,350,000
more tests (the interpreter on templates, random words and the SIMD class, with FPCR's modes at random and
without, and as a CPU among several).

**The browser's dom page, and an op of half the size.** That page is 10.3 G instructions of code in 11,000
pages (44 MB), and takes 10.5 ns an instruction where the shell's workloads take 6.3: 80% of the time is the
loop itself, spread as it is in the shell's (the jump by the form and the loads before it a fifth, the loads'
forms next), and a few percent is everything that is run from words. kwemu's interpreter took 107 s for it and
this one 115. A table of 512 pages, of 4,096 or of 32,768 makes no difference (108 to 110 s; 149 with 64). Ops
padded to 32 bytes took a sixth longer (145 to 150 s where 16 bytes took 123 to 134 on that day), so ops of
8 bytes were tried: the immediates in an array of their own behind a page's ops, and the frequent forms
(branches, ADD, SUB and CMP of an immediate, loads and stores at an offset, pairs) taking theirs from the word,
which the loop has in a register. In turns with the build before, three times each: the dom page 113, 122 and
125 s before and 117, 119 and 130 after; the short script 5.0, 5.1 and 6.8 s before and 5.3, 5.6 and 6.3
after. Nothing gained, and it is not kept. The screenshot of that page is the same code and Skia's: there SIMD
an element at a time and the soft-float of vectors are an eighth of the time.

**Vectors' lanes by the host's.** The integer instructions of three vector registers that the screenshot met
most (ADD, SUB, MUL, the logical ones and the selects, the compares, the maxima and minima) are computed on the
whole register by the runtime's `Vector128`, before the lanes are gone through one by one (`ThreeSameWhole`),
and the lanes of vector FADD, FSUB, FMUL and FDIV by the host's arithmetic where scalar FP takes it. In a
profile of the screenshot the lane-by-lane code of three registers is gone from what shows, and SIMD with its
soft-float is 7% where it was an eighth. In turns with the build before, twice each on a host that was
unsteady that day (the same build's js page took 21 and 30 s): the screenshot 172.6 and 156.3 s before, 155.9
and 148.7 after; the script as a whole 395 and 369 s before, 389 and 369 after, which is no difference that
can be told. The fuzz beside Unicorn has no difference in 1,200,000 tests of the SIMD class and of random
words, and the tests pass.

## What is left

Candidates for later work. By what the profiles above say, in the order of what each could give (for a browser
the second and third come first; the second is the one to leave until the kernel's source can be read beside
it):

1. **The look into the TLB**, a third of generated code's host instructions (Counting host instructions,
   above). One look is seven instructions and cannot be fewer by much, and seven in ten looks are single ones,
   for a pointer that was just loaded. What the count leaves: an entry for the stack's page (1.4% in the
   Node.js script); two more guest registers in host registers, if R14 and R15 were had for it (the register
   file in the engine's state, the budget counted in memory: the two next registers are 0.10 to 0.15
   references a guest instruction, 2 to 3%); and the guest's memory by the host's own page tables, with no TLB
   in generated code at all, which is the third of the instructions and another engine. A second pass over
   hot blocks, as a tier of its own, would not change this: see The hot blocks.
2. **What a change of the address space still costs**, for a browser: in a Speedometer run 15 M ways out of
   generated code are left, 6 M of them TLB fills and 3 M for a slot, and 3 to 4 s go to looking up again what
   is brought back, 50 to 60 ns a page. If the host were told of every call of the kernel's
   three flush functions (they are functions of its Wasm, as those the host is behind already; in the kernel for
   several CPUs they send the flush to the CPUs of the address space's mask, `kw_flush_cpus`, and a CPU that is
   elsewhere is not among them either), what an address space had could be kept as it was, without the walks. It
   would also be trusted as it was: a path in the kernel that changes a mapping and reaches none of the three
   would be a wrong page read or written, where now it is at worst a page looked up for nothing.
3. **Leaving generated code** (Leaving generated code, by what it costs, above: 2 s of the SDK script's 44, 6
   of a Speedometer run's 50 after what was done there). What is left of it, by size:
   - *TLB entries that push each other out*, about half of all fills. A second place for a page's entry, by
     other bits of its number, which generated code would look into where it now leaves (and move the entry
     to the first place, and the entry that was there to its own second place: a few dozen instructions, no
     more on the way that finds the entry at once). What that asks of the engine: every flush and every
     protection of a page of code must find an entry in either place, and no entry may ever lie in a place
     that is neither of its two, or a flush would miss it.
   - *The pages of one turn of an address space*: 370 pages of data and 300 of code are used in a turn of a
     Speedometer run, and 1,950 are brought back for it, since which ones will be used is not known. Brought
     back by the 2 MiB region when the first of a region's pages is asked for, only the regions of the turn
     would be walked.
   - *Blocks made a second time* in their plain form because a group's range lies in two pages (0.4 to 0.65 s
     a run): the range could be looked up page by page in generated code.
   - *IC IVAU* (0.3 s of the SDK script): one way out for every 64 bytes of new code, each of which compares
     the same page.
   - Guest returns after any way out go through the jump cache, because the stack of host return addresses is
     given up there; kept across the ways out that change no mapping, the host would predict them.
4. **Translating** (3.7 s of the 38): the guest's JIT makes its code anew in every process, and the engine after
   it. A cache by content would need translations that do not depend on where the code lies.
5. **Code shared by the CPUs**: every CPU translates what it runs. One cache for all would need its links, its
   slots and its invalidation to be safe between threads.
6. **The instructions still interpreted** (What it runs, above): 12,000 calls in a Speedometer run (CRC32
   first among them), a few hundred in the SDK's and Node's scripts. What is handed back is ten times that in
   Speedometer: FP results that are NaNs, which JavaScript has many of. (The interpreter is the engine's own
   now, reached without leaving the engine: The engine alone.)
7. **Other hosts**: on arm64 what the first stage leaves, and what it gives on an arm64 machine, in time
   (below, An arm64 host). On Windows x64 (The engine on Windows, above): a run on a Windows machine; and, where
   the process has a shadow stack, the host's calls and returns for the guest's all the same, with the shadow
   stack kept in step: wherever the engine drops return addresses from the stack (when generated code is left,
   and at the megabyte), `INCSSP` would drop as many from the shadow stack, and a guest return that goes
   elsewhere leaves both stacks as they are. That is the tenth back, and needs a CPU with shadow stacks to be
   tried on, which the machine of these measurements does not show.

### Where the machine code stands, and what to take up next

A note for after the merge: what the engine's machine code (`--cpu-engine jit`) takes beside the host's own, on
the Xeon of these measurements, and the candidates in the order they look worth taking up. Nothing below is
built.

**Beside the host.** The same programs as x64 binaries on the host itself, once each (a real arm64 machine was
not at hand, so this is the host's own instruction set against the guest's translated):

| | The host's own | The engine's machine code | Times |
|---|---|---|---|
| `kb`, no kernel (`eng/a64x`) | 0.84 s | 1.74 to 1.81 s (1.44 s at a fixed offset, no TLB) | 2.1 |
| Node.js's script, all of it | 2.7 s | 14.1 s | 5.2 |
| its JavaScript, second and third run | 0.17 s | 0.72 to 0.76 s | 4.3 |
| zlib, crypto | 0.65 s, 0.14 s | 2.06 s, 0.45 s | 3.2, 3.3 |
| `npm ls` | 0.81 s | 5.26 s | 6.5 |
| `node --version` | 0.007 s | 0.28 s | 40 |
| The SDK's script | 6.8 s (The same workload on QEMU: four cores) | 45.9 s | 6.7 |

**Where the time is.** Node.js's script, the samples of the threads that run the guest (`perf record -e
cpu-clock`, 51,551 of them): 67% in generated code, 11% the engine's own work (making blocks, looking them up,
the ways in and out, with the dictionaries under it), 9% the guest's kernel (half in the precompiled image,
half compiled by the runtime), 7% the host's kernel (threads handed to each other, pages cleared), 6% the rest.
The runtime's JIT is another tenth of the process, on a thread of its own.

A guest instruction's time grows with the program: 0.40 ns in the shell's workloads, 0.69 ns in Node.js's
script, 0.83 ns in the browser's, 1.45 ns in the SDK's (`kw_run` by the instructions in blocks, so with the
translating and the ways out in it). Generated code is eight times the guest's (the SDK's script: 378 MiB of
code and 194 MiB of stubs for 11.3 M instructions), and what that costs in the host's caches is not measured:
this host has no counters.

**How often code is reached** (Node.js's script, blocks made as CIL with `NUNKERNEL_CPU_IL_HOT` at 0, 2, 4, 16
and 64, which makes a block at so many arrivals): 2.50 M instructions have a block made at the first arrival,
2.12 M at the second, 1.85 M at the fourth, 1.35 M at the sixteenth, 0.98 M at the sixty-fourth. So 46% of what
the machine code translates is reached fewer than 16 times and 61% fewer than 64, and translating is 11 to 12%
of the three large scripts (1.5 s of 14.1, 5.7 s of 45.9, 3.2 s of 29.8), 0.5 µs an instruction, where the
interpreter now takes 5 ns to run one.

**Candidates**, with what each might give on an x64 host:

1. *Code that is cold run by the interpreter, and translated when it is hot*, as blocks made as CIL have it
   (`IlHot`). 3 to 6% of the large scripts, and less memory for code. What it needs beside the count: the way
   from generated code to the interpreter and back must not cost what a way out costs now (0.2 to 0.7 µs:
   Leaving generated code), or a block reached sixteen times is dearer interpreted than translated.
2. *A faster translator*: 0.5 µs an instruction is much for one pass. Twice as fast would be 5% or so. Not
   profiled since the engine was first measured.
3. *Fewer ways out of generated code* (What is left, 2 and 3): the browser's script still has 7.0 M, 3.8 M of
   them TLB fills, and 13 M entries brought back at 14,600 changes of the address space. 5 to 10% there, a few
   percent elsewhere.
4. *Denser generated code*, if the caches are what the large programs wait for. To be measured first, on a
   machine with counters (`perf stat -e instructions:u,cycles:u,branch-misses:u,L1-icache-load-misses:u,
   iTLB-load-misses:u,L1-dcache-load-misses:u,dTLB-load-misses:u` around a run with `--cpu-engine jit`).
5. *The guest's memory by the host's own page tables*, with no TLB in generated code (What is left, 1): a
   fifth of the time of code that computes (`kb`: 1.74 s to 1.44 s). Another engine: mappings kept for every
   address space, faults taken as the host's signals, and each host's own way of both.
6. *An arm64 host* (An arm64 host, below): the one place where the guest's code can come near what a real
   machine gives, by instructions copied and, above that, by the host's hypervisor.

1 to 3 together are 20 to 30% at best, with the engine as it is designed; 5 is the only one that changes what
a guest instruction costs in code that stays hot, and 6 the only one that takes away the cost of translating
between instruction sets. Which to take first depends on what is to be faster: programs that start often
(builds, short commands) gain by 1 and 2, programs that run long by 5.

The interpreter (`--cpu-engine interpreter`) has its own list, shorter: a compare and the conditional branch
after it as one op (3 to 4%, and an op that depends on two words), the check of an op's kind against the
number of kinds (1 to 2%), the look into the TLB (1 to 2%). And one thing not explained: Node.js's script ended
its crypto step with a fault once in some sixty runs (The interpreter on a decoded form); the guest's kernel
logs where such a fault was (`dmesg`: the library and the offset), which is what to look at if it comes again.

## An arm64 host

Built as the engine's second back end, to its first stage. The machine of this document's measurements is not
an arm64 one, so the back end was run there in every way that does not take one, and nothing below is a time:
what was run says that the back end computes what the x64 one computes, and what it is worth is counted in
host instructions. On an arm64 machine it has run on Windows on Arm (What was run, below).

**Copied, rewritten or emulated.** On an arm64 host a guest instruction is a host instruction, and the back end
(`Arm64Translator.cs`) decides, instruction by instruction, which of these it is:

| Kind | Instructions | On an arm64 host |
|---|---|---|
| Copied, registers renamed | Integer arithmetic, logical instructions, shifts, bitfields, CSEL, CCMP, MUL, DIV, CLZ, RBIT; FP, AdvSIMD and crypto between registers; DSB, DMB, ISB | The word itself, with a register field rewritten where that guest register lives in another host register |
| Copied, since the state is the host's | MRS and MSR of NZCV, MRS of FPCR and FPSR | The host's own registers hold the guest's values while generated code runs; entry and exit swap them. An MSR of FPCR or FPSR keeps the bits kwemu keeps: no trap of an FP exception reaches the host |
| Rewritten: memory | Loads and stores in every form, LD1.. LD4 and ST1.. ST4, LDAR, STLR, LDAPR, CAS, SWP, LD\<op\>, DC ZVA | The instruction itself at the host address that the TLB gives; a write-back is an instruction of its own. DC ZVA is four stores of zero (the host's own may clear another size) |
| Rewritten: exclusives | LDXR, STXR | The engine's monitor, as on x64: STXR is a store when the monitor is open on its bytes, and with several CPUs a CASAL against what the LDXR read. The host's own pair would not do: the look into the TLB between the two may make the store fail every time |
| Rewritten: pc | ADR, ADRP, LDR (literal) | Constants |
| Rewritten: transfers | B, BL, B.cond, CBZ, CBNZ, TBZ, TBNZ, BR, BLR, RET | Links, guards by a page's slot, the jump cache, and the host's BL and RET for the guest's, as on x64 |
| Emulated | MRS and MSR of TPIDR_EL0; MRS of DCZID_EL0 and CTR_EL0; the hints | TPIDR_EL0 is the host thread's own, so the guest's is in the engine's state. The two ID registers read as kwemu's CPU, not the host's. Hints are nothing, as in kwemu: a PACIASP copied would sign with the host's keys |
| Out of generated code | SVC, IC IVAU, whatever is not known | As on x64 |

**The copy is the boundary.** Guest code runs in the host's process, so a load copied by mistake would read the
host's memory through the guest's pointer. On x64 every host instruction is one the translator wrote; here an
allow-list keeps the guest in, in three parts. An instruction is copied when the x64 back end has a translation
for it: those are the instructions that kwemu shows the guest, each checked against Unicorn (the x64
translator is asked what it knows, as on a host with every extension, and makes no code). The host's CPU must
have the extension it is of: AES, PMULL, SHA-1, SHA-256, SHA-512, SHA-3, the atomics of LSE and LDAPR are asked
of the operating system (`getauxval(AT_HWCAP)`; on Windows `IsProcessorFeaturePresent`, which tells SHA-3 and
SHA-512 from Windows 11 24H2 on), and an instruction of one the host lacks is the interpreter's. And the
translator must know which of the instruction's fields are general registers (`Fields`): the classes of data
processing, the conversions between FP and general registers, and the moves between a general register and a
vector's element; in every other FP and vector instruction all registers are V registers, which are the host's.

**The host's registers** while generated code runs:

| Host | Holds |
|---|---|
| X0.. X15, X19.. X23, X29 | Twenty-two of the guest's X0.. X30 and SP: each in the host register of its own number where that one is among these, so that most words are copied unchanged. The default set is SP, X0.. X11, X19.. X23, X26, X27, X29 and X30: by the blocks that run, 89% of a Node.js script's references to registers and 86% of the .NET SDK script's. Each address space's set is chosen again by what it runs, as on x64 |
| X16, X17, X24, X30 | The engine's, free between two guest instructions: the look into the TLB uses all four. A guest register that no host register holds is in the engine's state, loaded into one of these before the instruction that names it and stored after. X30 is also what the host's BL sets |
| X25, X26, X27, X28 | The budget, the TLB of stores, the TLB of loads, the engine's state |
| X18 | Never written: Windows on Arm keeps the thread's block there, and macOS reserves it |
| SP | The host's own stack: signals and the runtime's requests to suspend land there, so the guest's SP is a general register |
| V0.. V31, NZCV, FPCR, FPSR | The guest's; the host's FPCR is put back at every exit, and D8 to D15 with the general registers that the caller has the engine keep |

**A load**, with NZCV left alone:

```text
guest:  add x0, x0, x2, lsl #3      host: the same word

guest:  ldr x0, [x1, #16]           host:
        add   x16, x1, #16                the guest's address
        ubfx  x17, x16, #12, #16          the entry's index
        add   x17, x27, x17, lsl #4
        ldp   x24, x17, [x17]             the entry's page, and what to add
        and   x30, x16, #~0xFF8           the address's page, and its three lowest bits
        eor   x24, x24, x30
        cbnz  x24, other                  CBNZ leaves the flags alone
        ldr   x0, [x16, x17]              the addend as the index register

other:  eor   x24, x24, x30               the entry's page again
        add   x30, x16, #7
        and   x30, x30, #~0xFFF           the page of the last byte
        eor   x24, x24, x30
        cbnz  x24, miss
        b     back to the ldr
```

Seven or eight instructions for a load or a store of a general register. An access of two, four or eight bytes
is looked for as one at a multiple of its size, which compiled code's nearly always are: one AND keeps the
address's page and the bits below the size, an entry's word has none of those bits, and so an address elsewhere
takes the branch as a page that is not in the TLB does. Behind the branch the look is made that assumes nothing,
the page of the access's last byte against the entry's, and it goes back to the access when that is the
entry's page after all. On the run of Node.js below that happens 0.4 million times in 1.8 G guest instructions,
six instructions each, for an instruction less in every other such look (`NUNKERNEL_CPU_ALIGNED=0`: every look is
the one that assumes nothing). Sixteen bytes of a vector register, a pair and a vector structure are looked for
with nothing assumed, in line: those are often at a multiple of eight only. A pair, an atomic and a vector
structure take one instruction more, since they have no form with an index register. The engine's own checks
(this one, a guard's, the budget's, the jump cache's) are all made with CBZ, CBNZ and TBNZ, so NZCV stays in the
host's flags from a block's entry to its exit and no instruction stores or restores it: the look-ahead that
decides on x64 where the flags must be saved has nothing to decide here. An access in two pages runs alone on
the engine's window, as on x64.

**Branches reach less far than x64's.** B reaches 128 MiB either way, B.cond, CBZ and CBNZ 1 MiB, TBZ and TBNZ
32 KiB. So what a block's code branches to and rarely runs (the way out when the budget is used up, a miss of
the TLB, a jump whose block is not made yet) lies behind that block's own code, not in a far part of the cache.
A conditional branch of the guest's goes to its target's block where it reaches it, else to a B behind the
block; a link is written as a B over the site's instruction, and the conditional branch that led there is then
pointed at the block itself if it reaches. A jump into another page reads that page's slot and the page it was
linked to from two words behind the block (the slots are 4 MiB of the engine's state, which no offset reaches),
six instructions for x64's three. After code is written or patched the instruction cache is told
(`__clear_cache`; on Windows `FlushInstructionCache`).

**The cache is a gigabyte all the same**, as on x64, in regions of 64 MiB. Each region begins with what its
blocks must reach whatever else is far: the ways out of generated code, once for every register map, and
veneers. A veneer carries a jump on to a block that a B does not reach (a load of the block's address from the
word behind it, and a BR through X16, which is free between two guest instructions); there is one for a target
in a region, whoever jumps there, and a jump takes one only when its block is more than 126 MiB away. A region
that has no room for another has the cache emptied before the next block is made. A block that is gone needs no
room anywhere: the way out that names its pc is written over its own first instructions. (A cache of 128 MiB
was tried first, and counted on x64 with a cache that holds as many instructions, four million: the SDK script
empties it six times and translates 19.4 M instructions for 10.1 M, two seconds more of its 48.)

**A guest call is a host call**, so that the host predicts the guest's returns, as on x64. The host's BL only
sets X30, which is the engine's here (the guest's X30 lives in another register), so the guest's return address
and the address behind the host's BL are pushed on the host's stack before it; a guest RET that finds its
address on top takes the other one off and returns there (`ret` of that register, which the host's predictor
pairs with the BL), and any other goes through the jump cache. The stack of such pairs is given up at every way
out of generated code and when it is a megabyte deep, as on x64, so no pair outlives a change of the mappings.
A miss of the TLB tells the engine which access it is by an address in X30 that an ADR makes, not by a BL: that
would be a call the host never sees return.

**Accesses in groups**, as on x64, and by the same analysis (the x64 translator finds a block's groups for
both): the accesses through one base register at constant offsets, a frame's or an object's. The group's first
access looks the whole range up, for stores if the group has one, and the others have no look. What the group
keeps for them is one of two things, whichever makes its accesses of fewer instructions, which is decided when
the block is made. One is the host address of the range's start (or of what the base register pointed to): each
access is then the guest's instruction with that address for its base and the offset it has from there, and
reads no guest register for its address at all.

```text
guest:  stp x29, x30, [sp, #-48]!   host:
        sub   x16, x12, #48               the range's start (x12 holds the guest's SP)
        ...                               the look for its 40 bytes: seven instructions
        add   x17, x16, x17               the host address of the range's start
        stp   x29, x13, [x17]             (x13 holds the guest's X30)
        sub   x12, x12, #48
guest:  stp x19, x20, [sp, #16]     host: stp x19, x20, [x17, #16]
guest:  str x21, [sp, #32]          host: str x21, [x17, #32]
```

The other is what to add to a guest address, as an access outside a group has it: fewer instructions where the
accesses are at the base register itself, as after a write-back or for a value that is read and stored again.
Either stays in X17 for as long as the instructions between the group's accesses leave that register alone,
which a copied instruction does unless it names two guest registers that no host register holds; only before
an instruction that takes X17, another look first of all, is it stored in the engine's state, and only if an
access of the group is still to come, which then loads it again.
Where the range lies in two pages, or a load's look for the group's stores finds a page that may not be
written, the block goes on in its plain form.

**What it counts.** Host instructions a guest instruction in the blocks' own code (`NUNKERNEL_CPU_COUNT=1`), on
the kernels of `eng/a64x/bench/kb.c`, with the x64 back end beside it:

| Kernel | x64 | arm64 | x64, fixed offset | arm64, fixed offset |
|---|---|---|---|---|
| mem (copies and fills) | 4.14 | 3.53 | 2.07 | 1.87 |
| fib (calls) | 4.50 | 2.83 | 3.82 | 2.63 |
| sha | 3.05 | 1.91 | 2.52 | 1.52 |
| interp (a bytecode loop) | 5.24 | 3.94 | 3.49 | 2.44 |
| hash (lists) | 4.73 | 3.47 | 3.33 | 2.28 |
| sieve | 4.04 | 3.36 | 2.19 | 1.84 |
| sort | 3.65 | 2.68 | 2.33 | 1.64 |

The fixed offset (guest memory at one distance from its addresses, which only the harness has) is the back end
without the look into the TLB: 1.5 to 2.6, where one would be the guest's code itself. With the TLB it is 15 to
37% below x64. Under the kernel, Debian's start and one run of the Node.js benchmark script (1.8 G guest
instructions, the same output) take 3.67 host instructions a guest instruction for x64's 5.24. By what the
instructions are for (`NUNKERNEL_CPU_COUNT=kinds`, which the arm64 back end has: the assembler is told the kind
of what it writes):

| Host instructions a guest instruction | Node.js |
|---|---|
| The guest's own: copied, or the access itself | 1.04 |
| Looks into the TLB | 1.36 |
| Addresses: a base and its offset added, a group's address made, stored and loaded | 0.33 |
| Guest registers that no host register holds: loads and stores of the engine's state | 0.13 |
| The budget | 0.40 |
| Transfers: jumps, guards, the jump cache, what a call pushes and a return compares | 0.41 |
| Emulated | 0.00 |
| | 3.67 |

A look is six or seven instructions, so one guest instruction in five has one, a group's among them. Before the
groups the run took 4.9, with them 4.0; a group's host address, in its register for as long as that is left
alone, took the addresses from 0.51 to 0.33, and the looks at multiples of a size took the looks from 1.50 to
1.36. The plan that this section began as came to 3.5
by the hot blocks' mix; what is between is mostly the single looks, for a pointer that was just loaded, which
no group takes, here as on x64. The budget is charged where a block begins and again behind every conditional
branch inside it, so that the count of guest instructions is exact wherever the block is left.
A guest instruction is 16 to 22 bytes of code on the harness's programs and 33 on that run, with what lies
behind the blocks (x64: 24 to 41 with its stubs).
`-v` also says how often the instruction cache was told of new code: 259 thousand times on that run, once for
every block and every link. What that costs is the host's to say (`-v` gives the time with the count), and is
not measured on an arm64 machine.

**What was run**, and what each run can and cannot show:

- **On an emulated CPU, on x64** (`CpuEngineOptions.HostArchitecture`, `NUNKERNEL_CPU_HOST=arm64`, `eng/a64x
  --host arm64`): generated code runs on Unicorn, which is given the process's memory at its own addresses
  (`Arm64Emulated.cs`), so the engine around it is the one that runs natively. So run: the random tests against
  Unicorn as the reference (more than a million tests, none of which differs; 600,000 of them are this back
  end's golden files of the unit tests), where what is compared is the renaming, the rewritten
  instructions and the state at every exit, since a copied instruction is run by the same emulator on both
  sides; lock-step and whole programs of the harness, which give x64's checksums; the unit tests; and under the
  kernel (`tests/Nunkernel.Test/GuestCpuTests.cs`, as they are), the shell workload against kwemu's interpreter,
  processes on two CPUs against one, and CoreCLR's runtime checks (threads, tasks, GC, exceptions, its JIT,
  SIMD, crypto, files, processes, sockets) on one CPU and on two. An emulated CPU has no caller that
  would miss a register, so every entry gives what the calling convention has a function keep (X19 to X29, D8
  to D15, SP, an FPCR that rounds another way than the guest's) and X18 values that are looked for when
  generated code comes back. With several guest CPUs each engine has an emulator of its own, and they take
  turns of 20,000 instructions, since an emulated atomic instruction is atomic for its own emulator only.
- **As an arm64 Linux process, under QEMU's user mode**: the harness on the arm64 .NET runtime, where generated
  code is entered as a function, the caller's registers must come back, and the instruction cache is flushed.
  The harness's programs give x64's checksums, half a million random tests agree with Unicorn's arm64 build,
  run in the same process, and the unit tests pass, the golden files among them: what was recorded on the
  emulated CPU is what an arm64 process computes. (With tiered
  compilation and more than one host CPU the .NET runtime itself falls over under QEMU's user mode, also in a
  run that only translates and enters no generated code: these runs are with `DOTNET_TieredCompilation=0`.)
- **On Windows on Arm**: it runs there, which is the back end's first run on an arm64 CPU itself (its
  instruction cache, which an emulator may ignore, among what that takes) and of what only Windows has: the
  cache's memory from `VirtualAlloc`, `FlushInstructionCache` after every block and every link, X18 as the
  thread's block. Which workloads ran there, and how fast, is not recorded here.
- **Not run**: Linux on an arm64 machine, where it ran only as a process under QEMU's user mode.

**What the first stage leaves** (in the order of what each should give):

- **The stack page's entry kept from block to block** (the first of What is left), for the accesses through SP
  and the frame pointer that no group takes: a look of four instructions for six, with the entry in the
  engine's state. The addresses that code gives itself (ADRP and its kin), whose look the x64 back end makes
  with constants, give little here: an arm64 instruction compares no constant with memory, so a constant
  address takes one instruction of the look away at most.
- **The budget and the calls**, by the count above: a block with conditional branches inside it is charged
  stretch by stretch, an instruction each after the two at its entry, where a block charged once would have a
  branch out of its middle give the rest back on a way of its own; and three instructions look at the depth of
  the stack before every call, which an entry could look at once for all the calls its budget allows.
- **The instruction cache**, told once for every block and every link (`-v` says how often and for how long):
  what that costs on an arm64 machine is to be measured there before anything is changed.
- **One register for both TLBs**: with an entry for loads and an entry for stores side by side one base
  register would do, and a twenty-third guest register would have a host register (1 to 2% of the references).
- **A host without LSE** (Armv8.0, such as the Cortex-A72): the atomic instructions are the interpreter's there,
  and with several CPUs the exclusives too, whose store needs a compare-and-swap.
- **More that is the host's own**: CRC32, the pairs of exclusives and CASP, the estimates: copied once kwemu's
  rules for each are checked against the host's. They are outside the allow-list today because the x64 back end
  has no translation for them. (What x64 hands back to the interpreter, a NaN first of all, is the host's here
  already: an FP instruction is copied.)
- **macOS**: `MAP_JIT`, `pthread_jit_write_protect_np` around every write, the allow-jit entitlement, and pages
  of 16 KiB.

**Or nothing translated: the host's hypervisor.** With the same instruction set the guest's EL0 code could run
unchanged in a virtual machine: KVM, Hypervisor.framework, or the Windows Hypervisor Platform (on Arm64 from
Windows 11 24H2, build 26100.3915, with a GICv3 configured). It would take a small EL1 shim in the machine that
turns SVC and aborts into exits; the kernel's Wasm memory mapped as the machine's memory (stage 2), with no copy;
and stage-1 tables in Arm's format made from kwemu's Sv48 ones, kept right by the hooks the engine has already
(`kw_set_pgd` and the flushes). Against it:

- The budget cannot be counted exactly. A timer would end the slices, which loosens kwemu's contract.
- Every system call and every fault is an exit of microseconds, and the SDK script has 2.0 M TLB fills alone; the
  tables would have to outlive the turns of address spaces.
- It runs only where it is let: `/dev/kvm` and its permissions, nested virtualization in a cloud's machines,
  macOS's hypervisor entitlement, the Windows feature turned on.

So it would be a tier above the translator where it is available, not one in its place.

## What is not known

- A browser with a window: the measurements are of a headless Chromium that draws in software into memory.
  Compositing through the guest's GPU device, video, WebAssembly and pages from the network were not run; nor
  was Firefox, or a Node.js server under load.
- Why two guest CPUs give the browser a sixth and not more: its processes mostly wait for each other in this
  script, and each CPU's engine translates for itself (788,000 blocks on two CPUs for 448,000 on one).
- What a second, optimizing tier would give where guest code does stay in loops (numeric code, a JIT's own
  compiled loops): the SDK's hot code has none to speak of, and nothing else was profiled so.
- An arm64 host's times: what is measured of the arm64 back end is from emulated CPUs, where instructions can
  be counted and nothing timed. It runs on Windows on Arm, and what it gives there in time is not measured;
  on Linux on an arm64 machine it has not run, and macOS has no back end.
- Windows on x64: the engine's parts for it ran under Wine and on Linux itself, not on Windows, and nothing ran
  under a shadow stack (The engine on Windows).
- Speedometer as the performance branch ran it (its main at 693a8c6): the scores here are of 3.1 as published,
  and one iteration a run; with WebKit's repository at hand the same scripts run that tree. Several iterations
  a run would narrow the spread of a score, which is a tenth here.
- kwemu's interpreter alone (`--no-jit`) on the Node.js and browser workloads: only its JIT was run beside the
  engine there.
- Where the engine's interpreter spends what it still takes, 13 cycles an instruction: the host of these
  measurements has no counters of mispredicted branches or of cache misses (The interpreter on a decoded form).

## Reproducing

- The engine in the kernel: `dotnet run --project src/Nunkernel.Cli -c Release -- -v ...` (`--cpu-engine
  interpreter`, `il` or `jit` for one of its kinds; machine code on x64 or arm64, Linux or Windows). The SDK workload: `eng/a64x/bench/sdk-bench.sh /sdk /tmp/w` in the
  guest (`--distro debian --mem 2048 --mount <linux-arm64 SDK>:/sdk:ro`).
- Node.js: `sh /b/node/node-bench.sh /node` in the guest (`--distro debian --mem 2048 --mount <unpacked
  node-v22-linux-arm64>:/node:ro --mount eng/a64x/bench:/b:ro`).
- The browser: `eng/a64x/bench/browser/fetch.sh INSTALLED OUT` on the host, with the guest's package list (the
  script says how to print it), then `sh /b/browser/browser-bench.sh` in the guest (`--distro debian --mem 3072
  --mount OUT/root:/br:ro --mount eng/a64x/bench:/b:ro`).
- Speedometer: `eng/browser-bench/install.sh` makes the data disk with Debian's Chromium (the guest needs its
  network for that), `SP_UPSTREAM=https://browserbench.org/Speedometer3.1/ SP_CHROMIUM=<a Chromium> python3
  eng/browser-bench/sp-run.py TREE iterationCount=1` on the host makes the tree (and is the row of the host's own
  browser), and `SPEEDOMETER=TREE eng/browser-bench/run.sh kwemu=nunkernel engine=engine` runs the rounds and
  prints the table.
- The tests: `dotnet run --project tests/Nunkernel.GuestCpu.Test`, and `GuestCpuTests` in `tests/Nunkernel.Test`.
- `eng/a64x` (README.md there): `--fuzz N` against Unicorn (`libunicorn.so.2` on `LD_LIBRARY_PATH`; `pip install
  unicorn` brings one), `--lockstep`, `--translate-all FILE` for the translator's speed, and the study's
  benchmarks (`bench/build.sh`, needs `gcc-aarch64-linux-gnu`).
- The arm64 back end without an arm64 machine: `--host arm64` to `eng/a64x`, or `NUNKERNEL_CPU_HOST=arm64` to
  anything that makes an engine (the CLI, the tests), with `libunicorn.so.2` on the library
  path. As an arm64 process: the harness's or the tests' `.dll` on the linux-arm64 .NET runtime under
  `qemu-aarch64-static -L <an arm64 sysroot>`, with `DOTNET_TieredCompilation=0` (eng/a64x/README.md).
- Blocks made as CIL: `--cpu-engine il` (the kernel), `--il` in `eng/a64x`; the interpreter alone:
  `--cpu-engine interpreter`. On arm64
  under qemu-user: `dotnet publish -r linux-arm64 --self-contained` of `eng/a64x` or `src/Nunkernel.Cli`, run by
  `qemu-aarch64 -L /usr/aarch64-linux-gnu` (`libc6-arm64-cross`, `libstdc++6-arm64-cross`; the CLI also needs
  arm64's `libssl3t64` on `LD_LIBRARY_PATH`) with `DOTNET_TieredCompilation=0 DOTNET_EnableWriteXorExecute=0`.
- The study's comparison: the SDK script in a chroot of the unpacked Debian image under `qemu-aarch64-static`
  (binfmt_misc, flags `OCF`), and in the same chroot inside `qemu-system-aarch64` (`bench/qemu-system.py`, which
  expects Debian's `nocloud` arm64 image and ext4 images of the Debian root and of the SDK beside it).
- The benchmarks' sources are GPL-2.0-or-later where they come from unkernel (`bench/kb.c`; THIRD-PARTY.md).

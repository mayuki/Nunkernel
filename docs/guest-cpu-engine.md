# A guest CPU engine on the host

Guest code (.NET, Node.js, a browser: programs that bring a JIT and a virtual machine of their own) ran slowly
under kwemu, and tuning kwemu's interpreter, its JIT and the host's compiler for it had not changed that much
(`dotnet-guest-performance.md` on the branches `claude/stoic-feynman-o5ngnw` and `claude/festive-davinci-6ox5zv`,
"the performance branch" below). This document is the study of whether a rewritten interpreter or another emulator
could, with effort and difficulty left out of the question, and the account of what was then built: **an engine on
the host's side that translates the guest's AArch64 code straight to x64 machine code** (`src/Nunkernel.GuestCpu`,
`--cpu-native`), with kwemu left in place for what the engine does not run.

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
- **kwemu stays**: as the interpreter for the instructions without a translation and for the cases handed back,
  as the maker of every event the kernel sees but system calls and page faults, and as the whole CPU on hosts
  the engine does not cover (it makes x64 code for Linux with AVX2).

## The engine as built

```text
kernel (Wasm → CIL)                               host (C#)
  user_mode_loop()
    └─ kw_run(cpu, regs) ──► tier.run, rewritten ─► GuestCpuHost.Run: machine code for regs.pc? made if not
         ▲                                            │
         │                                            ▼
         │                                  blocks of machine code, jumping to one another, until
         │                                    · a system call ───────────────► the event, made by the host
         │                                    · the budget does not cover the next block ─► the event, by the host
         │                                    · an access to a page the guest may not access so ─► the event, by the host
         │                                    · an instruction without a translation, or one that hands itself
         │                                      back (a NaN, a conversion that may not fit)
         │                                                                     ─► kwemu's interpreter for it, then on
         └── event (KW_EV_SYSCALL, _FAULT, _BUDGET, ...) with regs exact
```

**How it is put in.** The kernel is the repository's `unkernel.wasm` as it is. With `--cpu-native`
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
code compares before it enters a block of another page; the second is checked when a slot is filled again and
when the guest announces new code (IC IVAU, which is translated: it ends its block and the engine checks the
page). The check is one comparison of the page with what it held when its blocks were checked last: the engine
keeps a copy of a page whose blocks it has checked twice, and looks at the blocks one by one only when the page
differs from it (a block made from something else than the copy holds ends the copy's say, so that a page that
changes and changes back cannot keep code made in between). A store into a page that has blocks
empties the page's slots: the write TLB never holds a page while a slot of it is filled, so the first such store
leaves generated code, and after it the page is written as any other until its code is entered again, which
fills a slot and checks every block. The SDK script stores into 104,000 pages of code so, and a store costs what
any store costs. A JIT in the guest that writes its code through one mapping and runs it through another, as .NET
does, is covered because both mappings are the same page of memory.

**Exactness.** Whatever the engine runs it runs as the architecture says, and what it cannot it leaves to kwemu:

- An instruction without a translation ends its block; kwemu's interpreter runs it (and its neighbours without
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

What is weaker than kwemu, and said in `GuestCpuHost`: a store into code takes effect when the code's page is
next entered from another page, at the next IC IVAU of it or at a flush of its mapping, not at the next
instruction: as on hardware, which asks for the IC IVAU. NZCV in an event's registers is what the guest's code can
still read (flags that the code sets again before it reads them may be older ones). A slice of 4,096
instructions or more (the kernel's are of 200,000) may end before its budget is used up, by fewer instructions
than a block has: the host makes the event where the next block does not fit, instead of having kwemu run what is
left one instruction at a time; the budget that is left and the count of instructions are exact. An instruction
set option that kwemu has switched off is not switched off in the engine.

**Several CPUs.** An SMP kernel is an instance of the kernel per CPU on one memory, each in threads of its own, and
each CPU has an engine of its own here, with its own code, TLBs and slots (`GuestCpuHost.Seat`,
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
  page of memory there and no store has come to it by the engine since it was compared last. A store into it
  from another address space comes by the engine, because the page is in no write TLB, and ends that as it
  always did. A flush of a range reaches the remembered code of every address space, and a flush of everything
  forgets them all: the kernel flushes on the CPU at hand when it writes into another address space's pages
  itself (a debugger's write). What is not noticed at the next turn any more is a page of code that the kernel,
  kwemu's interpreter or another CPU wrote while it stayed mapped, which hardware, too, leaves to the IC IVAU.
- Whether a page that was brought back is used again cannot be seen: that is the point of bringing it back. So
  each one is counted a turn older, and a page that has not been asked for in 16 turns is not brought back; if
  it is in use it is asked for once more, and is young again. Without that the lists filled to their limit, and a
  Speedometer run spent 14 s bringing back 4,700 entries a turn. With it: 3,400 a turn in 5 s (45 ns each, most
  of it the page tables' memory), for 21 M ways out of generated code that are not taken.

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
- **Without Unicorn** (`tests/Nunkernel.GuestCpu.Test`): the same random tests replayed against the digests of
  runs that Unicorn agreed with (also as a CPU among several runs them: `--shared`), and small programs for what
  the engine does where it stops: the budget, hand-backs, faults, the monitor, code that changes (also where the
  page changes and changes back between two looks at it), pages mapped anew, accesses in two pages that are not
  neighbours in memory.
- **Address spaces** (`AddressSpaceTests`): what one had in use comes back with it, and is not asked for again;
  a mapping the kernel changed while its address space was away is followed, for data and for code, and a page
  that is gone faults; code stored into from another address space, or written by the kernel with a flush of its
  range, is compared again; a page not asked for in many turns is forgotten.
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

### Diagnostics

`-v` prints the engine's counters at the end. `NUNKERNEL_CPU_UNTRANSLATED=file` writes every instruction word the
interpreter was called for and how often (and `file.handback`: the translated instructions handed back);
`NUNKERNEL_CPU_DUMP=prefix` the generated code and its blocks, for a profiler's samples;
`NUNKERNEL_CPU_MAP`, `NUNKERNEL_CPU_TLB`, `NUNKERNEL_CPU_GROUPS=0`, `NUNKERNEL_CPU_CACHE_MB` and
`NUNKERNEL_CPU_HUGEPAGES=0` try other register maps, TLB sizes, no access groups, another code cache and small
pages; `NUNKERNEL_CPU_SPACES` how many address spaces are remembered (0: none, the engine as it was),
`NUNKERNEL_CPU_SPACE_TURNS` and `NUNKERNEL_CPU_SPACE_ENTRIES` for how many turns a page is brought back without
being asked for, and how many pages of a kind at most.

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
and the look into the TLB stays). Windows on x64 needs the other calling convention at the engine's entry and
`VirtualAlloc`. Neither is built; there the option is ignored and kwemu runs the guest as before.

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

## What is left

Candidates for later work. By what the profiles above say, in the order of what each could give (for a browser
the second and third come first; the second is the one to leave until the kernel's source can be read beside
it):

1. **The look into the TLB**, a third of the hot blocks' host instructions with what is around it (The hot
   blocks, above). One look is seven instructions and cannot be fewer by much; what could still go are looks
   through registers that hold their value from block to block (SP, the frame pointer), if host registers were
   had to keep what was found (R14, by keeping the register file in the engine's state, and R15, by counting the
   budget in memory). A second pass over hot blocks, as a tier of its own, would not change this: see there.
2. **What a change of the address space still costs**, for a browser: in a Speedometer run 14 M ways out of
   generated code are left, 5 M of them TLB fills for pages that were not in use the turn before, and 5 s go to
   looking up again what is brought back, 45 ns a page. If the host were told of every call of the kernel's
   three flush functions (they are functions of its Wasm, as those the host is behind already; in the kernel for
   several CPUs they send the flush to the CPUs of the address space's mask, `kw_flush_cpus`, and a CPU that is
   elsewhere is not among them either), what an address space had could be kept as it was, without the walks. It
   would also be trusted as it was: a path in the kernel that changes a mapping and reaches none of the three
   would be a wrong page read or written, where now it is at worst a page looked up for nothing.
3. **Leaving generated code** (6.7 M times in the SDK script): TLB fills (2.0 M: a walk of the page tables in
   machine code would make one a few dozen instructions, for about 1% of the script's time), indirect branches
   that the jump cache does not have (1.6 M), links (1.2 M). Guest returns after any of these go through the jump
   cache, because the stack of host return addresses is given up at every exit; kept across the exits that change
   no mapping, the host would predict them. In a Speedometer run: 5 M TLB fills, 3 M links, 1 M indirect
   branches, and 0.8 M accesses in two pages, each of which leaves generated code twice (a copy that crosses a
   page could be made in generated code when both pages are in the TLB).
4. **Translating** (3.7 s of the 38): the guest's JIT makes its code anew in every process, and the engine after
   it. A cache by content would need translations that do not depend on where the code lies.
5. **Code shared by the CPUs**: every CPU translates what it runs. One cache for all would need its links, its
   slots and its invalidation to be safe between threads.
6. **The instructions still interpreted** (What it runs, above): 12,000 calls in a Speedometer run (CRC32
   first among them), a few hundred in the SDK's and Node's scripts. What is handed back is ten times that in
   Speedometer: FP results that are NaNs, which JavaScript has many of.
7. **Other hosts**: arm64 (below, An arm64 host; Windows x64: below, The engine on Windows).

## An arm64 host

Not built: a plan, worked out against what the x64 engine measured. Its figures are arithmetic on the x64
engine's measurements (The hot blocks, above), not measurements on an arm64 host, and none of them has been run.

**Copied, rewritten or emulated.** On an arm64 host a guest instruction is a host instruction, and the back end's
work is to decide, instruction by instruction, which of these it is:

| Kind | Instructions | On an arm64 host |
|---|---|---|
| Copied, registers renamed | Integer arithmetic, logical instructions, shifts, bitfields, CSEL, CCMP, MUL, DIV, CLZ, RBIT, CRC32; FP, AdvSIMD and crypto between registers | The word itself, with a register field rewritten where that guest register lives in another host register |
| Copied, once state is swapped | MRS and MSR of NZCV, FPCR and FPSR | The host's own registers hold the guest's values while generated code runs; entry and exit swap them |
| Rewritten: memory | Loads and stores in every form, LD1.. LD4 and ST1.. ST4, LDAR, STLR, LDXR, STXR, CAS, SWP, LD\<op\>, DC ZVA | The base becomes the host address that the TLB gives; a write-back is an instruction of its own |
| Rewritten: pc | ADR, ADRP, LDR (literal) | Constants (what `Follow` knows already) |
| Rewritten: transfers | B, BL, B.cond, CBZ, CBNZ, TBZ, TBNZ, BR, BLR, RET | Links, the jump cache, host calls and returns, as now |
| Emulated | MRS and MSR of TPIDR_EL0; MRS of the counter and of the ID registers; DCZID_EL0 and CTR_EL0 where the host's differ from kwemu's; the PAC and BTI hints | From the register file or the engine's state, or no-ops as kwemu has them |
| Out of generated code | SVC, BRK, UDF, IC IVAU, whatever is not known | As now |

By the hot blocks' mix (27% loads, 13% stores, 14% conditional branches, one in twenty the end of a block),
about two in five of the instructions that run are copied and three in five are rewritten. "Copies most of them"
holds for the kinds that are hardest on x64 (flags, floating point, vectors), not for most of what runs. A load,
with NZCV left alone:

```text
guest:  add x0, x0, x2, lsl #3      host: the same word (X0 and X2 have host registers)

guest:  ldr x0, [x1, #16]           host:
        add   s0, X1, #16                 the guest's address
        ubfx  s1, s0, #12, #16            the entry's index
        add   s1, tlb, s1, lsl #4
        ldp   s2, s1, [s1]                the entry's page, and what to add
        add   s3, s0, #7
        and   s3, s3, #~0xFFF             the page of the last byte
        eor   s2, s2, s3
        cbnz  s2, miss                    CBNZ leaves the flags alone
        ldr   X0, [s0, s1]                the addend as the index register
```

**Why the guest's code cannot simply run.**

- **Addresses.** A guest address is a virtual address of the guest, which the TLB turns into the host's. The
  guest's memory at a fixed offset was not built for x64 (The design, above), and an arm64 host changes none of
  the reasons; macOS's pages of 16 KiB make a mapping per guest page coarser still.
- **The copy is the boundary.** Guest code runs in the host's process, so a load copied by mistake reads the
  host's memory through the guest's pointer. On x64 every host instruction is one the translator wrote; on arm64
  the classifier is what keeps the guest in. It copies by an allow-list: an encoding it does not know, or one of an
  extension that kwemu does not show the guest (SVE, SME, MTE, MOPS), is not copied, even where the host has it.
- **Registers the host keeps.** x18 (Windows on Arm points it at the TEB in user mode, and macOS reserves it), SP
  (signals and the runtime's requests to suspend land on the host's stack, so the guest's SP is a general
  register), the engine's state, the budget, and two or three scratch registers for the TLB. That leaves about 25
  host registers for the guest's 32 (X0..X30 and SP). Nine cover 64% of the hot blocks' references to registers
  and eleven 72%, so 25 cover nearly all; the others are renamed to a scratch register, loaded before the
  instruction and stored after it.
- **Implicit operands.** BL and RET use X30; PACIASP and AUTIASP use X30 and SP, and sign with the host's keys
  where the host has them enabled: a function entered in generated code and left through kwemu's interpreter, or
  the other way round, would authenticate a pointer that was never signed, and the host's process would take the
  fault. So the hint space is not copied wholesale either.
- **The host's state.** An MSR of TPIDR_EL0 copied would overwrite the host thread's pointer (on Linux, glibc's
  and CoreCLR's thread-local storage). The runtime expects FPCR as it left it, so entry and exit swap it.
- **Alignment.** An exclusive or atomic access that is not aligned is an alignment fault in the host (SIGBUS), so
  `RequireAligned` stays.

**What it would take off.** The hot blocks' 4.9 host instructions a guest instruction, item by item:

| Host instructions a guest instruction | x64 (measured) | arm64 (estimated) |
|---|---|---|
| The look into the TLB | 1.7 | 1.7: seven instructions, as above, for seven |
| What a group's check found to add, kept | 0.15 | 0.15 |
| Moves between host registers and the register file | 0.65 | Nearly none |
| The budget | 0.29 | 0.29 |
| NZCV stored where a later reader may not find it in the host's flags, and read back | 0.21 | None: checks by CBZ, CBNZ and TBZ leave the flags alone, so NZCV stays in the host's from a block's entry to its exit, without the look-ahead |
| The jump cache | 0.17 | 0.17 |
| The guest's own work | 1.8 | About 1.1: one instruction for one, three operands, no carry to invert (`cmc`, `stc`), the addend folded into the access |

That comes to about 3.5. Host instructions are not time, and an arm64 host is another core; what the arithmetic
does say is that the look into the TLB, a third of the host's instructions on x64, becomes half of what is left.
So what The hot blocks concluded holds more strongly on arm64: what costs is one look for every pointer followed.

Floating point and vectors change in kind rather than by a count:

- Floating point is the architecture's own: NaNs, the underflow flag, FPCR's modes (FZ, DN, the rounding),
  FRINTA and FCVTAS, the saturating conversions. Nothing is handed back (in a Speedometer run what is handed
  back is ten times the instructions without a translation, NaNs most of it), and FPSR's cumulative flags are the
  host's own.
- V0..V31 live in the host's V0..V31, not in the register file.
- What x64 does not translate yet (the pairs of exclusives and CASP, the estimates, CRC32, TBX, the saturating
  instructions of 64-bit elements) is copied, where the host has the extension.
- With several CPUs the memory model is the guest's: STLR, LDAR and DMB are themselves, with no exchange.
- The first of What is left (keeping what a look found for SP and the frame pointer in host registers from block
  to block) wants registers that x64 does not have. An arm64 host has them.

**What an arm64 host asks for that x64 did not.**

- **The reach of branches.** B reaches 128 MiB either way, B.cond, CBZ and CBNZ 1 MiB, TBZ and TBNZ 32 KiB. The
  code cache is 1 GiB with its cold part from 11/16 of it on (`CpuEngine`), so the stubs of side exits go near
  their blocks (an island every MiB or so), and a link farther than 128 MiB goes through a veneer.
- **The instruction cache.** After a block is written and after a link is patched: DC CVAU, DSB, IC IVAU, DSB,
  ISB (CTR_EL0's IDC and DIC say which of them may go). Windows has `FlushInstructionCache`, macOS
  `sys_icache_invalidate`. A patched B is one aligned word, which another core may run while it changes; and since
  every CPU's engine is its own, only its own thread needs the synchronization.
- **Writable and executable memory.** macOS: `MAP_JIT`, `pthread_jit_write_protect_np` around every write, and the
  allow-jit entitlement. Windows: `VirtualAlloc`, and unwind information for generated code
  (`RtlAddGrowableFunctionTable`) where the host's exception dispatch may walk through it.
- **Exclusives.** A memory access between LDXR and STXR (a look into the TLB is one) may make the STXR fail, and
  then nothing guarantees progress. Either a CAS against what the LDXR read, as on x64, which needs LSE; or the
  host address that the LDXR's look found, kept in a register, so that the STXR only compares the guest's address
  (by CBNZ) and accesses nothing else. A host without LSE (Armv8.0, such as the Cortex-A72) needs the second.
- **Returns.** For the host to predict guest returns by its own BL and RET, the host's X30 is saved around a
  guest call and the guest's X30 lives in another host register.
- **What the host has.** An instruction is copied where kwemu shows the guest its extension and the host has it
  too; otherwise it is emitted as on x64 (SHA-512 by rotations, say) or left to kwemu. .NET 10's
  `System.Runtime.Intrinsics.Arm` has no class for LSE, SHA-3 or SHA-512, so the operating system is asked:
  `IsProcessorFeaturePresent` on Windows (`PF_ARM_V81_ATOMIC_INSTRUCTIONS_AVAILABLE`, and from Windows 11 24H2
  `PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE` and `PF_ARM_SHA512_INSTRUCTIONS_AVAILABLE`), `getauxval(AT_HWCAP)` on
  Linux, `sysctlbyname("hw.optional.arm.FEAT_...")` on macOS.

**How it would be built.**

- **Shared:** what `CpuEngine` does without the host's instruction set (pages and their snapshots, slots,
  `SwitchSpace`, TLB fills, `Bounce`, the peers and IC IVAU), `GuestCpuHost`, `KernelCpuHooks`, kwemu's contract.
- **The back end's side of a boundary to draw:** the stubs of entry and exit, `Probe`, the patching of links
  (`Site`, `PlainSite`), the jump cache, the budget's check, the constants, the code's memory.
- **A translator of its own.** The x64 one decodes and emits in one pass, and an arm64 one would emit something
  else at nearly every case. What can be shared is the analysis: `Follow` and the groups of accesses.
- **Checked as the x64 one is.** `eng/a64x`'s lock-step and fuzzing against Unicorn run on an arm64 host as they
  are, and there the host's CPU is a second reference.
- **In this order:** Linux on arm64 (x18 is free, mmap as now), then Windows on Arm, then macOS (W^X, pages of
  16 KiB).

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

**In order:** the copying back end first, as `CpuEngine`'s second. It will not come near native speed, since the
look into the TLB stays, but its registers, flags and floating point are better than x64's can be. The
hypervisor after it, if at all.

## What is not known

- A browser with a window: the measurements are of a headless Chromium that draws in software into memory.
  Compositing through the guest's GPU device, video, WebAssembly and pages from the network were not run; nor
  was Firefox, or a Node.js server under load.
- Why two guest CPUs give the browser a sixth and not more: its processes mostly wait for each other in this
  script, and each CPU's engine translates for itself (788,000 blocks on two CPUs for 448,000 on one).
- What a second, optimizing tier would give where guest code does stay in loops (numeric code, a JIT's own
  compiled loops): the SDK's hot code has none to speak of, and nothing else was profiled so.
- Windows on Arm and macOS: no measurement here is from an arm64 host, and the figures of An arm64 host are
  arithmetic on the x64 engine's.
- Speedometer as the performance branch ran it (its main at 693a8c6): the scores here are of 3.1 as published,
  and one iteration a run; with WebKit's repository at hand the same scripts run that tree. Several iterations
  a run would narrow the spread of a score, which is a tenth here.
- kwemu's interpreter alone (`--no-jit`) on the Node.js and browser workloads: only its JIT was run beside the
  engine there.

## Reproducing

- The engine in the kernel: `dotnet run --project src/Nunkernel.Cli -c Release -- --cpu-native -v ...` (x64
  Linux; elsewhere the option does nothing). The SDK workload: `eng/a64x/bench/sdk-bench.sh /sdk /tmp/w` in the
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
- The study's comparison: the SDK script in a chroot of the unpacked Debian image under `qemu-aarch64-static`
  (binfmt_misc, flags `OCF`), and in the same chroot inside `qemu-system-aarch64` (`bench/qemu-system.py`, which
  expects Debian's `nocloud` arm64 image and ext4 images of the Debian root and of the SDK beside it).
- The benchmarks' sources are GPL-2.0-or-later where they come from unkernel (`bench/kb.c`; THIRD-PARTY.md).

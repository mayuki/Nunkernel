# a64x: a harness for the guest CPU engine

`src/Nunkernel.GuestCpu` translates AArch64 user code to the host's machine code, x64 or arm64
([docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md)).
This program runs that engine without a kernel: on static, freestanding AArch64 programs whose system calls are
`write`, `clock_gettime` and `exit`, to measure it, and beside Unicorn, to check it. It began as the prototype of
the design and is not part of the solution. Linux only.

```bash
dotnet build -c Release
bench/build.sh                                         # needs gcc-aarch64-linux-gnu; writes bench/out
dotnet bin/Release/net10.0/a64x.dll bench/out/kb.a64                    # seven integer kernels, through the software TLB
dotnet bin/Release/net10.0/a64x.dll --fixed-offset bench/out/kb.a64     # the same with guest memory at a fixed offset
dotnet bin/Release/net10.0/a64x.dll bench/out/cold.a64 16               # 40,000 functions, sixteen passes
bench/count.sh                                                          # kb's host instructions a guest instruction, by part
NUNKERNEL_CPU_COUNT=1 dotnet bin/Release/net10.0/a64x.dll bench/out/kb.a64   # the same count for any run (A64X_DUMP=prefix: the code)
NUNKERNEL_CPU_COUNT=kinds dotnet bin/Release/net10.0/a64x.dll --host arm64 bench/out/kb.a64   # arm64: also by what the instructions are for
dotnet bin/Release/net10.0/a64x.dll --translate-all FILE.so             # the translator's own speed on a real binary
dotnet bin/Release/net10.0/a64x.dll --il bench/out/kb.a64               # the engine with its blocks made as CIL for RyuJIT

export LD_LIBRARY_PATH=...                             # where libunicorn.so.2 is (pip install unicorn: site-packages/unicorn/lib)
dotnet bin/Release/net10.0/a64x.dll --lockstep bench/out/kb.a64 sort 1  # a program beside Unicorn, compared after every block
dotnet bin/Release/net10.0/a64x.dll --fuzz 1000000 --seed 1 --fpsr      # random instructions beside Unicorn
```

`Program.cs` lists the options.

## Random tests against Unicorn

With `NUNKERNEL_CPU_BACKEND=il` the tests below, as `--il` the programs, run the engine with its blocks made as CIL
(docs/guest-cpu-engine.md, Blocks made as CIL); the words drawn are then those that backend has.

`--fuzz N` runs N tests of one to eight instructions: random words that the engine has translations for (or, with
`--words FILE`, the words of a file such as `NUNKERNEL_CPU_UNTRANSLATED` writes), and sequences of accesses as code
makes them of a frame. Each test has random registers and runs on random memory, in the engine and in Unicorn's `max`
CPU; afterwards every register, flag and byte must be the same. What the engine hands back to the interpreter is not
run (the count says how much of a set of words is covered). `--lazy-flags` tests with NZCV stored only where a
reader needs it, `--fpsr` compares FPSR too, `--shared` tests the engine as it is for a CPU among several (locked
atomic instructions, exclusives as a compare-and-swap); `FUZZ_SIMD=1` draws words of the FP and SIMD class only,
`FUZZ_SINGLE=1` one instruction a test, `FUZZ_BRIEF=1` prints a line per kind of difference, `FUZZ_SHOW=word` a
test's registers, `FUZZ_TOP=n` (with `--words`) so many of the words not run as machine code, not 30. With
`FUZZ_OWN=1` has the engine's own interpreter run each test (`CpuEngine.Interpreter.cs`: what every back end falls
back on, and the first tier of blocks made as CIL), not a block. It has every instruction, so `FUZZ_ANY=1` makes
any random word a test's instruction, not only one that the engine makes code for, and `FUZZ_FPCR=1` starts three
tests in four with FPCR's rounding mode, FZ, DN and AHP at random. A word that the interpreter has for no
instruction is given to Unicorn, which should stop at it too: the words it runs all the same are listed at the end
(`FUZZ_TOP=n` of them), to be looked at by hand. They should all be of extensions that the guest's CPU has not and
Unicorn's has (arithmetic of halves, RDM, FCMA, the dot products, SM3 and SM4, LOR, RCPC2, pointer authentication).

The unit tests replay such runs without Unicorn (`tests/Nunkernel.GuestCpu.Test/GoldenTests.cs`), against digests
recorded here. When the set of translated instructions changes, the tests drawn change with it; make the files again,
once the comparison itself is clean:

```bash
G=../../tests/Nunkernel.GuestCpu.Test/Golden
dotnet bin/Release/net10.0/a64x.dll --fuzz 300000 --seed 1001 --fpsr --record $G/fuzz.txt
FUZZ_SIMD=1 dotnet bin/Release/net10.0/a64x.dll --fuzz 300000 --seed 2002 --fpsr --record $G/fuzz-vectors.txt
# blocks made as CIL: fewer tests (each is a method for the JIT), the same files on any host
NUNKERNEL_CPU_BACKEND=il dotnet bin/Release/net10.0/a64x.dll --fuzz 20000 --seed 1001 --fpsr --record $G/fuzz-il.txt
NUNKERNEL_CPU_BACKEND=il FUZZ_SIMD=1 dotnet bin/Release/net10.0/a64x.dll --fuzz 20000 --seed 2002 --fpsr --record $G/fuzz-il-vectors.txt
# the engine's interpreter: any word, FPCR's modes at random (the same files on any host)
export NUNKERNEL_CPU_BACKEND=il FUZZ_OWN=1 FUZZ_ANY=1 FUZZ_FPCR=1
dotnet bin/Release/net10.0/a64x.dll --fuzz 100000 --seed 2001 --fpsr --record $G/fuzz-own.txt
FUZZ_SIMD=1 dotnet bin/Release/net10.0/a64x.dll --fuzz 100000 --seed 2002 --fpsr --record $G/fuzz-own-vectors.txt
```

`gen-programs.py` makes `tests/Nunkernel.GuestCpu.Test/Programs.cs` from `Programs.s` there (needs
`aarch64-linux-gnu-as`).

## The arm64 back end without an arm64 machine

`--host arm64` has the engine make arm64 code on an x64 machine and run it on an emulated CPU: Unicorn again, given
the process's memory at its own addresses (`src/Nunkernel.GuestCpu/Arm64Emulated.cs`). Every option above applies,
at a hundredth of the speed, and `NUNKERNEL_CPU_HOST=arm64` does the same for anything else that makes an engine
(the CLI with `--cpu-native`, the unit tests). The arm64 back end's golden files are recorded so:

```bash
dotnet bin/Release/net10.0/a64x.dll --host arm64 --fuzz 300000 --seed 1001 --fpsr --record $G/fuzz-arm64.txt
FUZZ_SIMD=1 dotnet bin/Release/net10.0/a64x.dll --host arm64 --fuzz 300000 --seed 2002 --fpsr --record $G/fuzz-vectors-arm64.txt
```

An emulated CPU has no caller whose registers must come back. For that the harness runs as an arm64 process
under QEMU's user mode, on the linux-arm64 .NET runtime (the SDK that `eng/fetch-guest-sdk.sh` fetches has one;
`gcc-aarch64-linux-gnu` brings the sysroot; Unicorn's linux-aarch64 wheel the reference emulator):

```bash
export DOTNET_TieredCompilation=0   # with tiering and several host CPUs the runtime itself falls over under QEMU's user mode
Q="qemu-aarch64-static -L /usr/aarch64-linux-gnu -E LD_LIBRARY_PATH=<the arm64 libunicorn.so.2's folder> <linux-arm64 SDK>/dotnet"
$Q bin/Release/net10.0/a64x.dll bench/out/kb.a64 sort 1
$Q bin/Release/net10.0/a64x.dll --fuzz 100000 --seed 11 --fpsr
```

`FUZZ_ALONE=1` runs the tests without the reference (whether the engine gets through them at all), `FUZZ_TRACE=1`
prints each test's words before it runs (for a test that takes the process down).

| File | |
|---|---|
| `Program.cs` | The ELF loader, the three system calls, the options |
| `Lockstep.cs` | Unicorn beside the engine on a program, compared after every block |
| `Fuzz.cs` | Unicorn beside the engine on random tests (the tests themselves: `FuzzCases.cs` of the unit tests) |
| `gen-programs.py` | The unit tests' programs from their assembly source |
| `bench/kb.c` | The integer micro-benchmarks (GPL-2.0-or-later: partly unkernel's `kbench.c`) |
| `bench/kv.c` | The AdvSIMD integer micro-benchmarks (aarch64 only) |
| `bench/gen-cold.py` | Writes the cold-code benchmark |
| `bench/count.sh` | The count of host instructions in generated code for `kb`, for one checkout or several (a measure that is the same every run) |
| `bench/sdk-bench.sh`, `bench/qemu-system.py` | The .NET SDK workload, and the script that ran it under QEMU's system mode |
| `bench/node/` | The Node.js workload (`node-bench.sh` and its scripts; `crypto-parts.js` times the parts of the crypto one) |
| `bench/browser/` | The browser workload: `fetch.sh` gets Debian's headless Chromium for the guest (with `debclosure.py`), `br.sh` starts it there, `browser-bench.sh` loads the pages |

# a64x: AArch64 straight to x64, a prototype

A translator of AArch64 user code to x64 machine code in C#, written to measure what the design of
[docs/guest-cpu-engine.md](../../docs/guest-cpu-engine.md) costs and gains: one pass per block, guest registers in
host registers, NZCV in the host's flags, blocks linked by direct jumps, the guest's calls and returns as the host's.
It is not part of the solution and not a guest CPU for Nunkernel: it runs static, freestanding AArch64 programs whose
system calls are `write`, `clock_gettime` and `exit`, has the integer instructions only, and runs on Linux x64.

```bash
dotnet build -c Release
bench/build.sh                                         # needs gcc-aarch64-linux-gnu; writes bench/out
dotnet bin/Release/net10.0/a64x.dll bench/out/kb.a64                 # seven integer kernels
dotnet bin/Release/net10.0/a64x.dll --soft-tlb bench/out/kb.a64      # the same through an inline software TLB
dotnet bin/Release/net10.0/a64x.dll bench/out/cold.a64 16            # 40,000 functions, sixteen passes
dotnet bin/Release/net10.0/a64x.dll --translate-all FILE.so          # the translator's own speed on a real binary
LD_LIBRARY_PATH=... dotnet bin/Release/net10.0/a64x.dll --lockstep bench/out/kb.a64 sort 1   # against Unicorn
```

`Program.cs` lists the options. `--lockstep` needs `libunicorn.so.2` (`pip install unicorn` brings one, in
`site-packages/unicorn/lib`).

| File | |
|---|---|
| `Translator.cs` | The translation of a block: the scan, the flags, every instruction |
| `Asm.cs` | The x64 encoder |
| `Engine.cs` | Guest memory, the register file, the code cache, the stubs that enter and leave generated code, linking |
| `Program.cs` | The ELF loader, the three system calls, the options |
| `Lockstep.cs` | Unicorn beside the translator, compared after every block |
| `bench/kb.c` | The integer micro-benchmarks (GPL-2.0-or-later: partly unkernel's `kbench.c`) |
| `bench/gen-cold.py` | Writes the cold-code benchmark |
| `bench/sdk-bench.sh`, `bench/qemu-system.py` | The .NET SDK workload, and the script that ran it under QEMU's system mode |

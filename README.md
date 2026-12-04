# Nunkernel

Nunkernel runs the Linux kernel of [unkernel](https://github.com/pithings/unkernel) (WebAssembly) on .NET (CoreCLR) by compiling it to CIL.
The upstream JavaScript host is rewritten in C#, so Linux boots from managed code only: no Node.js, no Wasmtime, no native DLLs.

```text
$ dotnet run --project src/Nunkernel.Cli -c Release
[    0.000000] Linux version 7.3.4+ (unkernel@unkernel) (Ubuntu clang version 22.1.8 ...
[    0.000000] random: crng init done
...
[    0.648435] Run /init as init process
unkernel base shell (base-6db7b6735e907f23): no distro image (no disk labelled kwroot)
base ~ # uname -a
Linux unkernel 7.3.4+ #c7a405545d92 Tue Dec  1 05:18:16 UTC 2026 aarch64 Linux
```

The guest user space is aarch64 BusyBox, executed by kwemu, the aarch64 user-mode emulator linked into the kernel.

## Status

The initial prototype (milestones M0–M4 of the design document) works:

- The whole kernel (15,328 functions, 7 MB of code) is compiled to CIL at start-up (about 2.6 s) and runs on CoreCLR.
- It boots to the BusyBox shell; `uname`, `cat /proc/meminfo`, `echo`, pipes, Ctrl-C and `poweroff` work.
- Interactive console (terminal keys go to the guest tty), scripted input and piped input.
- A public API, `LinuxMachine`: start, stop, console input and output, waiting for output.

Not supported yet: block devices, networking and vsock (M5), kwemu's guest JIT (M6), SMP, the memory64 kernel.
See [docs/architecture.md](docs/architecture.md) for the details.

## Requirements

- .NET 10 SDK or later
- The unkernel kernel (`unkernel.wasm`). It is GPL-2.0, so it is not checked in; a script extracts it from the npm package.

```bash
eng/fetch-unkernel.sh
```

```powershell
eng/fetch-unkernel.ps1
```

The scripts download the version pinned in `upstream/manifest.json`, verify its SHA-256 and place it at `artifacts/unkernel.wasm`.

## Usage

```bash
dotnet run --project src/Nunkernel.Cli -c Release
```

Started from a terminal, the CLI is interactive. `Ctrl-]` quits (`Ctrl-C` goes to the guest).

| Option | Description |
|---|---|
| `--kernel PATH` | The kernel (`unkernel.wasm` or `vmlinux32.wasm`). Default: `artifacts/unkernel.wasm` |
| `--mem MiB` | Guest memory (default 256) |
| `--append "ARGS"` | Kernel command line (default: the bundled one) |
| `--initrd FILE\|none` | The initramfs (default: the bundled one) |
| `--input "TEXT"` | Text to type into the console. `\n` is Enter, `^C` is Ctrl-C, `{N}` waits N seconds |
| `--timeout SECONDS` | Stop after SECONDS (exit code 124) |
| `-v`, `--verbose` | Timings, statistics and host diagnostics |

```bash
dotnet run --project src/Nunkernel.Cli -c Release -- --input '{2}uname -a\ncat /proc/meminfo | head -3\npoweroff\n' --timeout 60
```

The exit codes match the upstream CLI: 0 power off, 1 halt, 2 restart, 124 timeout, 253 panic, 254 trap, 255 host error.

### As a library

```csharp
using Nunkernel;

await using var machine = LinuxMachine.Create(new LinuxMachineOptions
{
    KernelPath = "artifacts/unkernel.wasm",
    MemoryMiB = 256,
});

await machine.StartAsync();
await machine.WaitForConsoleOutputAsync("~ # ", TimeSpan.FromMinutes(1));

machine.SendConsoleInput("uname -a\r");
string output = await machine.WaitForConsoleOutputAsync("~ # ", TimeSpan.FromSeconds(30));
Console.WriteLine(output);

await machine.StopAsync();
```

`WaitForConsoleOutputAsync` waits until the text appears in the output after the read position and returns the output up to it (expect-style automation).

## Layout

| Project | Contents |
|---|---|
| `src/Nunkernel.Runtime` | Wasm parser, Wasm-to-CIL compiler (Reflection.Emit), linear memory, instantiation |
| `src/Nunkernel.Host` | The kernel host: WASI, unkernel imports, task switching, IRQs, console |
| `src/Nunkernel` | The public API (`LinuxMachine`) |
| `src/Nunkernel.Cli` | The console CLI |
| `src/Nunkernel.Tools.Inspect` | Prints the imports, exports and instruction statistics of a Wasm module as JSON |
| `tests/Nunkernel.Runtime.Test` | Compiler unit tests (Wasm modules built in C#) |
| `tests/Nunkernel.Host.Test` | Task switcher unit tests |
| `tests/Nunkernel.Test` | Integration tests that boot the kernel and run shell commands (skipped without the kernel) |
| `upstream/manifest.json` | Version and hashes of the upstream artifacts |
| `eng/` | Scripts that fetch the upstream artifacts |

## Tests

```bash
dotnet test
```

The tests run on Microsoft.Testing.Platform (xUnit v3), selected in `global.json`.

## License

Upstream unkernel, including the Linux kernel, is GPL-2.0. Translating Wasm to CIL mechanically does not make the result independent of that license.
This repository contains neither the kernel binary nor compiled output; the kernel the user fetched is compiled at run time.
Distributing a compiled kernel needs a separate review of the license obligations first.

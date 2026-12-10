# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | The kernel Nunkernel runs: upstream unkernel's kernel, built from source with Nunkernel's changes to kwemu (`patches/`), with the base initramfs, the command line and the data disk template of an upstream release, and the SMP kernel of the same build as a patch. The commits, the release and the SHA-256 are in [../upstream/manifest.json](../upstream/manifest.json) | GPL-2.0-only as a whole |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Nunkernel's compiler (`KernelAssembly.SaveAsync`, for a guarded memory, the functions too large for the JIT split) | GPL-2.0-only |
| `unkernel.smp.cil.dll` | The SMP kernel that `unkernel.wasm` carries as a patch (its custom section `unkernel.kernel.smp.kwpatch`, applied by `KernelPatch`), compiled to CIL the same way | GPL-2.0-only |
| `patches/` | Nunkernel's changes to unkernel's sources, as patches to the pinned commit | GPL-2.0-or-later, as the files of unkernel they change |
| `cpu/` | The kernel's CPU for guest code, in source: Nunkernel's engine, which stands in kwemu's place when a machine asks for it (`--cpu-native`), built as `Nunkernel.Kernel.Cpu.dll` | GPL-2.0-or-later |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## The kernel's CPU (`cpu/`)

kwemu is the kernel's emulator of the guest's CPU, linked into `unkernel.wasm`. `cpu/` is another for the same
place: an engine that answers kwemu's contract with the kernel (`include/kw_emu.h` upstream: `kw_run` and the
flushes; the register file, the events, the page tables) by translating the guest's AArch64 code to the host's
machine code or to CIL, and by an interpreter of its own for the rest
([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md)). It is a part of the kernel, written by Nunkernel's
author from the architecture's description and kwemu's interface, with none of kwemu's code, and is under
GPL-2.0-or-later like kwemu.

It is not in `unkernel.wasm` or in the kernel's saved assemblies yet. It is built from `cpu/` as an assembly of
its own, `Nunkernel.Kernel.Cpu.dll`, which lies beside the application; the kernel is rewritten when it is loaded
so that the contract's functions come to it (`cpu/KernelCpuHooks.cs`), through an import that the host binds
without knowing what is behind it. Making the two one (the kernel's CIL and its CPU's in one assembly, with the
kernel built without kwemu) is what is left to do.

## What is changed, and why

The kernel is upstream's except for kwemu, the aarch64 emulator linked into it, which `patches/` changes in six
ways (each patch says what it does and what was measured):

- `0001`: the nursery of decoded blocks and the block table are four times larger (`KW_CPU_SIZE` grows from 9 to
  32 MiB of the kernel's static memory, so the guest has 23 MiB less), and the JIT core's member lists are 32 bits
  wide, which a table of that size needs.
- `0002`: a block is compiled after 2^18 instructions instead of 2^17 by default. Nunkernel's host asks kwemu to
  double that, so its guests compile at 2^19.
- `0003`: the interpreter's loop is a function without kwemu's cold paths. Upstream lowers the kernel to a 32-bit
  memory with Binaryen's `-O2`, which inlines every function that has one caller, and so puts the block decoder, the
  lookup's miss path and the JIT's bookkeeping into `kw_run`; the patch tells Binaryen to leave kwemu's functions as
  Zig compiled them, and makes the two that belong in the loop (`runOps`, `jitcore.enter`) `inline` in the source.
  The patch changes which functions the code is in, not what it does.
- `0004`: the exec TLB has 4,096 sets instead of 256. A decoded block is trusted while its page's exec-TLB entry is
  the one it was checked under, and a program that runs code from more pages than the TLB holds has its blocks
  checked against the guest's memory again and again. The walks over the table that this would make longer visit
  the sets in use (a log of them, as upstream keeps for the data TLBs). 248 KiB of the nursery go to the table.
- `0005`: every block notes which block ran after it, and when it runs again the interpreter reads that block's
  table entry and first op ahead of time, so that the lookup at the block's end finds them in the host's cache. A
  table entry is 64 bytes for it, a line of the cache, and 1 MiB of the nursery goes to the table.
- `0006`: in the code kwemu compiles, loads (or stores) one after another in a block through the same base register
  share one lookup in the data TLB: the first looks up the bytes of all of them, and the others are at a constant
  from the host address it found. Where those bytes are on two pages, the first access is looked up alone and the
  block is left after it, so every access still goes back to the interpreter exactly where it did before.

The first two are for workloads that run a large amount of code a few times, the .NET SDK above all, on a host where
each of kwemu's compiles is a RyuJIT compile: a boot that creates and builds a .NET project is a tenth shorter than
with the release's kernel ([../docs/dotnet-guest-performance.md](../docs/dotnet-guest-performance.md), The
repository's own kernel). The third is for CoreCLR's compilers, which do better with the smaller function (2% off
the same boot; Large pages, and the interpreter's loop). The fourth and fifth are for the interpreter whatever it
runs on, and were measured with the same boot (7% and 6% off it; The exec TLB, dynamic PGO and the next block). The
sixth is for a guest that stays in its compiled code: a shell loop, awk, sort, md5sum and gzip take 7.6% less time
together, and that boot, most of which is the interpreter's, takes what it took (Accesses that share a data-TLB
lookup). Linux, the base initramfs and everything else are as upstream has them. Upstream's own kernel runs too:
`eng/fetch-unkernel.sh` fetches the release's and `--kernel` takes it.

## Corresponding source

The complete corresponding source of `unkernel.wasm` is:

- **unkernel** at the commit `kernel.commit` of [../upstream/manifest.json](../upstream/manifest.json):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), kwemu
  (`src/`), the patched toolchain (`kernel/patches/llvm`, `kernel/tools`) and the scripts that build the kernel
  (`kernel/build.sh`).
- **Nunkernel's patches** to that commit, [patches/](patches/), applied in the order of their names, and the script
  that builds the file from all of this, [../eng/build-kernel.sh](../eng/build-kernel.sh).
- **Linux** 7.3.8, the stable release from <https://www.kernel.org/>, to which unkernel's patches apply.
- For the base initramfs, the command line and the data disk template, which are taken as they are from
  `dist/unkernel.wasm` of the upstream release `release` of the manifest (the npm package `unkernel`): **unkernel** at
  that release's commit (`release.commit`; the guest tools and the base initramfs are in `guest/`), and **BusyBox**
  1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.wasm` above
together with this repository at the same commit: they are built from `unkernel.wasm` (the SMP kernel is the same
source tree built with `CONFIG_SMP`, carried in the file as a patch) by `src/Nunkernel.Runtime` and
`src/Nunkernel.Host` (`KernelPatch`) with `eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Building

`eng/build-kernel.sh` (Linux) builds `unkernel.wasm` from the above: it fetches unkernel at `kernel.commit`, applies
`patches/*.patch`, runs unkernel's own `kernel/build.sh kernel` and `kernel/build.sh smp` (the UP kernel and the SMP
kernel with kwemu, each lowered to a 32-bit memory and table), and has unkernel's own bundler
(`kernel/tools/bundle.mjs`) put the UP kernel together with the release bundle's base initramfs, command line and
data disk template (the contents of its `unkernel.initrd`, `unkernel.cmdline` and `unkernel.datadisk` custom
sections) and the patch that turns the UP kernel into the SMP one (`unkernel.kernel.smp.kwpatch`); then it records
the file's SHA-256 and the kernel's banner in the manifest. It needs what unkernel's `./setup.sh --check` lists for
a kernel build (Zig 0.16, clang 21 or later with lld and the LLVM tools, cmake, ninja, gcc, make, flex, bison, bc,
m4, perl, python3) and Node.js 24 for the bundler. The first run builds unkernel's patched wasm-ld, about 45 minutes
on 4 cores; a run after that takes a few minutes.

unkernel's kernels are reproducible: the same sources built with the same toolchain give the same file. The
toolchain names itself in the kernel's banner (`kernel.linuxBanner`: the compiler and the linker with their
revisions, the linker's being a commit of the locally patched LLVM tree), so a build with another clang, or with
another build of the patched wasm-ld, differs from the committed file in that string and in what follows from its
length. The committed kernel was built with clang 22.1.8 from LLVM's release binaries, Zig 0.16.0 and Binaryen 133.
The banner's build number is unkernel's hash of the kernel tree, the kwemu sources, the toolchain patches and the Zig
version: it names the patched sources, and is the same in every build of them, the SMP kernel's included (its banner
differs in the word SMP, which is what the bundler checks before it makes the patch).

## Updating

1. For a newer kwemu or Linux: set `kernel.commit` in `upstream/manifest.json`. When a patch no longer applies, apply
   it by hand in a checkout of that commit and export it again (`git format-patch`).
2. For a newer upstream release (the base initramfs and the distro images that go with it): set `release` in the
   manifest (npm version, commit, hashes) and `DistroImages.DefaultReleaseUrl`, and update the versions above and in
   [../THIRD-PARTY.md](../THIRD-PARTY.md).
3. Run `eng/build-kernel.sh`, then `eng/update-kernel.sh` (or `eng/update-kernel.ps1`), which saves
   `unkernel.cil.dll` and `unkernel.smp.cil.dll` again.
4. Commit `kernel/` and `upstream/manifest.json`.

`unkernel.cil.dll` and `unkernel.smp.cil.dll` are tied to the source of `src/Nunkernel.Runtime`: after any change to
it, the files are stale and Nunkernel compiles the kernel at start-up as it would without them (the integration tests
`TheRepositorysKernelAssemblyIsCurrent` and `TheRepositorysSmpKernelAssemblyIsCurrent` report that as skipped). Save
them again with `eng/update-kernel` when they should be current, typically for a release, rather than with every
change: each version stays in the history.

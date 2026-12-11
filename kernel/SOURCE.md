# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | The kernel Nunkernel runs: upstream unkernel's kernel, built from source without kwemu, upstream's emulator of the guest's CPU: the kernel's end of its contract with its CPU (`cpu/kw_emu.c`) is linked in kwemu's place; and with a driver of Nunkernel's own (`patches/`). With the base initramfs, the command line and the data disk template of an upstream release, and the SMP kernel of the same build as a patch. The commits, the release and the SHA-256 are in [../upstream/manifest.json](../upstream/manifest.json) | GPL-2.0-only |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Nunkernel's compiler (`KernelAssembly.SaveAsync`, for a guarded memory, the functions too large for the JIT split), with the kernel's CPU of `cpu/` in the same assembly (`eng/update-kernel`) | GPL-2.0-only (the CPU's part GPL-2.0-or-later) |
| `unkernel.smp.cil.dll` | The SMP kernel that `unkernel.wasm` carries as a patch (its custom section `unkernel.kernel.smp.kwpatch`, applied by `KernelPatch`), compiled to CIL the same way | GPL-2.0-only |
| `cpu/` | The kernel's CPU for guest code, in source: Nunkernel's engine, which runs the guest's code where upstream's kernel has kwemu, built as `Nunkernel.Kernel.Cpu.dll`; and `cpu/kw_emu.c`, by which the kernel calls it | GPL-2.0-or-later |
| `patches/` | Nunkernel's changes to unkernel's sources, as patches to the pinned commit: the size of a CPU's block, and a driver added to Linux (rlcdev) | GPL-2.0-or-later, as the file of unkernel it changes |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## The kernel's CPU (`cpu/`)

Upstream's kernel has its emulator of the guest's CPU, kwemu, linked into it, and calls it by a contract of ten
functions (`include/kw_emu.h` upstream: `kw_cpu_init`, `kw_run`, `kw_set_pgd`, the flushes, `kw_set_isa` and the
others; the register file, the events, the page tables). The repository's kernel has no kwemu. Its CPU is `cpu/`:
an engine that answers the same contract by translating the guest's AArch64 code to the host's machine code or to
CIL, and by an interpreter of its own for everything ([../docs/guest-cpu-engine.md](../docs/guest-cpu-engine.md)).
It is a part of the kernel, written by Nunkernel's author from the architecture's description and kwemu's
interface, with none of kwemu's code, and is under GPL-2.0-or-later like kwemu.

The kernel's Wasm and its CPU meet in `cpu/kw_emu.c`, which is linked into the kernel where upstream links kwemu
(upstream's `KWEMU=`): each function of the contract is there a call of an import of the module `kw_emu`, and the
imports are `cpu/`'s (`KernelCpu`). The kernel's own sources call the same ten functions as upstream's. It also
has what the kernel's host and the kernel's CPU say to each other, as exports of the kernel (`kw_emu_option`,
`kw_emu_text`, `kw_emu_close`, with a page of the kernel's memory for the words): a host knows the kernel by its
imports and exports, and nothing of its CPU.

The CPU is not in `unkernel.wasm`. It is built from `cpu/` as an assembly, `Nunkernel.Kernel.Cpu.dll`, and
`eng/update-kernel` puts that assembly into the kernel's saved ones (`unkernel.cil.dll`, `unkernel.smp.cil.dll`):
the kernel and its CPU are one file there, in which the kernel's code calls its CPU's (the imports of `kw_emu`
are calls of `Nunkernel.GuestCpu.KwEmu`'s methods, compiled so), and the host binds nothing of it. The assembly of its
own still lies beside the application, for a kernel that is compiled when the machine starts and has no saved
assembly to be in.

## What is changed of upstream (`patches/`)

Two things. In the contract's header, `0001` makes a CPU's block (`KW_CPU_SIZE`, which the kernel reserves in its
memory for each CPU) one page where upstream has 9 MiB. kwemu keeps its TLBs, its decoded blocks and its JIT's
tables there; this kernel's CPU keeps its own outside the kernel's memory and uses 144 bytes of the block (the
public fields of `struct kw_cpu`, and the optional parts of the instruction set that the kernel left on, for a
snapshot). The guest has the 9 MiB again, for each CPU.

And `0007` adds a driver to Linux: rlcdev, the guest's side of managed devices
([../docs/managed-devices.md](../docs/managed-devices.md)): character devices that the host names and whose file
operations its C# code answers. It adds a patch to unkernel's Linux series (`kernel/patches/linux/`, after
`kw_defconfig`) with the driver (`drivers/char/rlcdev.c`), its wire format (`include/uapi/linux/virtio_rlcdev.h`)
and `CONFIG_RLCDEV=y`. The device is a virtio device of a private ID on kwvirtio; a host that does not offer it
gets the kernel it had. Linux but that driver, the base initramfs and everything else are as upstream has them.

Until the kernel was built without kwemu, `patches/` held six changes to kwemu itself (a larger nursery and block
table, a later compile threshold, the interpreter's loop apart from its cold paths, a larger exec TLB, the next
block read ahead, shared data-TLB lookups in compiled code). They went with kwemu; the repository's history has
them, and [../docs/dotnet-guest-performance.md](../docs/dotnet-guest-performance.md) what each was measured to
give. Upstream's own kernel, which has kwemu in it, does not run on Nunkernel's host any more: the host serves no
JIT of kwemu's.

## Corresponding source

The complete corresponding source of `unkernel.wasm` is:

- **unkernel** at the commit `kernel.commit` of [../upstream/manifest.json](../upstream/manifest.json):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), the
  contract with the kernel's CPU (`include/kw_emu.h`), the patched toolchain (`kernel/patches/llvm`,
  `kernel/tools`) and the scripts that build the kernel (`kernel/build.sh`). (kwemu, in its `src/`, is no part of
  this kernel.)
- **Nunkernel's patch** to that commit, [patches/](patches/), **the kernel's end of its CPU**,
  [cpu/kw_emu.c](cpu/kw_emu.c), which is linked into it, and the script that builds the file from all of this, [../eng/build-kernel.sh](../eng/build-kernel.sh).
- **Linux** 7.3.8, the stable release from <https://www.kernel.org/>, to which unkernel's patches apply.
- For the base initramfs, the command line and the data disk template, which are taken as they are from
  `dist/unkernel.wasm` of the upstream release `release` of the manifest (the npm package `unkernel`): **unkernel** at
  that release's commit (`release.commit`; the guest tools and the base initramfs are in `guest/`), and **BusyBox**
  1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

The CPU that the kernel calls through `cpu/kw_emu.c` is in source beside it, in [cpu/](cpu/).

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.wasm` above
together with this repository at the same commit: they are built from `unkernel.wasm` (the SMP kernel is the same
source tree built with `CONFIG_SMP`, carried in the file as a patch) by `src/Nunkernel.Runtime` and
`src/Nunkernel.Host` (`KernelPatch`) with `eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Building

`eng/build-kernel.sh` (Linux) builds `unkernel.wasm` from the above: it fetches unkernel at `kernel.commit`, applies
`patches/*.patch`, compiles `cpu/kw_emu.c` for the kernel (once for the UP kernel and once, with the features a shared memory asks
of every object, for the SMP kernel), runs unkernel's own `kernel/build.sh kernel` and `kernel/build.sh smp` with
those objects in kwemu's place (`KWEMU=`, `KWEMU_SMP=`: the UP kernel and the SMP kernel, each lowered to a 32-bit
memory and table), and has unkernel's own bundler (`kernel/tools/bundle.mjs`) put the UP kernel together with the
release bundle's base initramfs, command line and data disk template (the contents of its `unkernel.initrd`,
`unkernel.cmdline` and `unkernel.datadisk` custom sections) and the patch that turns the UP kernel into the SMP one
(`unkernel.kernel.smp.kwpatch`); then it records the file's SHA-256 and the kernel's banner in the manifest. It
needs what unkernel's `./setup.sh --check` lists for a kernel build but Zig (clang 21 or later with lld and the LLVM
tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3) and Node.js for the bundler. The first run
builds unkernel's patched wasm-ld, about 20 minutes on 4 cores; a run after that takes a few minutes.

unkernel's kernels are reproducible: the same sources built with the same toolchain give the same file. The
toolchain names itself in the kernel's banner (`kernel.linuxBanner`: the compiler and the linker with their
revisions, the linker's being a commit of the locally patched LLVM tree), so a build with another clang, or with
another build of the patched wasm-ld, differs from the committed file in that string and in what follows from its
length. The committed kernel was built with clang 22.1.8 from LLVM's release binaries and Binaryen 133.
The banner's build number, which upstream makes of the kernel tree and of kwemu's sources, is made here of
upstream's commit, `patches/`, its Linux patch series, its wasm-ld patches, the compiler's version and
`cpu/kw_emu.c`: it is
another than that of a kernel with kwemu from the same commit, and the same in every build of these sources, the
SMP kernel's included (its banner differs in the word SMP, which is what the bundler checks before it makes the
patch).

## Updating

1. For a newer upstream (Linux, its patches, the contract): set `kernel.commit` in `upstream/manifest.json`. A
   contract of another version (`KW_ABI_VERSION`) is one that `cpu/` must answer first (`KernelCpu.AbiVersion`).
   When the patch of `patches/` no longer applies, apply it by hand in a checkout of that commit and export it
   again (`git format-patch`).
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

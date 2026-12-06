# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | The upstream unkernel kernel: `dist/unkernel.wasm` of the npm package `unkernel` (version and SHA-256 in [../upstream/manifest.json](../upstream/manifest.json)), unmodified | GPL-2.0-only as a whole |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Nunkernel's compiler (`KernelAssembly.SaveAsync`, for a guarded memory, the functions too large for the JIT split) | GPL-2.0-only |
| `unkernel.smp.cil.dll` | The SMP kernel that `unkernel.wasm` carries as a patch (its custom section `unkernel.kernel.smp.kwpatch`, applied by `KernelPatch`), compiled to CIL the same way; here once `eng/update-kernel` has saved it | GPL-2.0-only |
| `COPYING` | The text of the GNU General Public License, version 2 | |

The binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
[../THIRD-PARTY.md](../THIRD-PARTY.md) for what they contain.

## Corresponding source

The complete corresponding source of `unkernel.wasm` is:

- **unkernel** at the commit pinned in [../upstream/manifest.json](../upstream/manifest.json) (`upstreamCommit`):
  <https://github.com/pithings/unkernel>. It holds unkernel's patches to Linux (`kernel/patches/linux`), kwemu
  (`src/emu`), the guest tools and the base initramfs (`guest/`), the patched toolchain (`kernel/patches/llvm`,
  `kernel/tools`) and the scripts that build the kernel file (`setup.sh`).
- **Linux** 7.3.4, the stable release from <https://www.kernel.org/>, to which those patches apply.
- **BusyBox** 1.37.0 as packaged by Alpine Linux (`busybox-static`, pinned in unkernel's `guest/base/pins.sh`):
  <https://busybox.net/> and Alpine's [aports](https://gitlab.alpinelinux.org/alpine/aports/-/tree/master/main/busybox).

The corresponding source of `unkernel.cil.dll` and `unkernel.smp.cil.dll` is the source of `unkernel.wasm` above
together with this repository at the same commit: they are built from `unkernel.wasm` (the SMP kernel is the same
source tree built with `CONFIG_SMP`, carried in the file as a patch) by `src/Nunkernel.Runtime` and
`src/Nunkernel.Host` (`KernelPatch`) with `eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Updating

1. Bump `upstream/manifest.json` to the new upstream release (npm version, commit, hashes) and update the versions
   above and in [../THIRD-PARTY.md](../THIRD-PARTY.md).
2. Run `eng/update-kernel.sh` (or `eng/update-kernel.ps1`): it fetches and verifies `unkernel.wasm` and saves
   `unkernel.cil.dll` and `unkernel.smp.cil.dll` again.
3. Commit `kernel/`.

`unkernel.cil.dll` and `unkernel.smp.cil.dll` are tied to the source of `src/Nunkernel.Runtime`: after any change to
it, the files are stale and Nunkernel compiles the kernel at start-up as it would without them (the integration tests
`TheRepositorysKernelAssemblyIsCurrent` and `TheRepositorysSmpKernelAssemblyIsCurrent` report that as skipped). Save
them again with `eng/update-kernel` when they should be current, typically for a release, rather than with every
change: each version stays in the history.

# The kernel and its source

| File | What | License |
|---|---|---|
| `unkernel.wasm` | The upstream unkernel kernel: `dist/unkernel.wasm` of the npm package `unkernel` (version and SHA-256 in [../upstream/manifest.json](../upstream/manifest.json)), unmodified | GPL-2.0-only as a whole |
| `unkernel.cil.dll` | `unkernel.wasm` compiled to CIL by Nunkernel's compiler (`KernelAssembly.SaveAsync`, for a guarded memory, the functions too large for the JIT split) | GPL-2.0-only |
| `COPYING` | The text of the GNU General Public License, version 2 | |

Both binaries are covered by the GNU General Public License, version 2 ([COPYING](COPYING)). See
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

The corresponding source of `unkernel.cil.dll` is the source of `unkernel.wasm` above together with this repository at
the same commit: `unkernel.cil.dll` is built from `unkernel.wasm` by `src/Nunkernel.Runtime` with
`eng/update-kernel.sh` (or `eng/update-kernel.ps1`).

## Updating

1. Bump `upstream/manifest.json` to the new upstream release (npm version, commit, hashes) and update the versions
   above and in [../THIRD-PARTY.md](../THIRD-PARTY.md).
2. Run `eng/update-kernel.sh` (or `eng/update-kernel.ps1`): it fetches and verifies `unkernel.wasm` and saves
   `unkernel.cil.dll` again.
3. Commit `kernel/`.

`unkernel.cil.dll` is tied to the source of `src/Nunkernel.Runtime`: after any change to it, the file is stale and
Nunkernel compiles the kernel at start-up as it would without it (the integration test
`TheRepositorysKernelAssemblyIsCurrent` reports it as skipped). Save it again with `eng/update-kernel` when it should
be current, typically for a release, rather than with every change: each version stays in the history.

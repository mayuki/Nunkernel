# Licenses and third-party software

Nunkernel's own code is under the MIT license ([LICENSE](LICENSE)). Everything that comes from elsewhere keeps the
license of where it comes from. This file lists what the repository holds that is not only Nunkernel's own, what it
downloads, and under which license each is.

| Where | What | License |
|---|---|---|
| `src/`, `tests/`, `eng/`, `docs/`, the build files | Nunkernel's own code, except as below: the host, the runtime the kernel's CIL runs on, the tools | MIT ([LICENSE](LICENSE)) |
| `src/Nunkernel.Host`, `src/Nunkernel` (the parts listed [below](#ports-of-unkernels-javascript-sdk)) | Ports of upstream unkernel's JavaScript SDK to C# | MIT: Nunkernel's and unkernel's notices ([below](#ports-of-unkernels-javascript-sdk)) |
| `kernel/unkernel.wasm` | The upstream unkernel kernel, built from source without its emulator of the guest's CPU (kwemu), with `kernel/cpu/kw_emu.c` linked in its place | GPL-2.0-only as a whole ([kernel/COPYING](kernel/COPYING)) |
| `kernel/unkernel.cil.dll`, `kernel/unkernel.smp.cil.dll` | `kernel/unkernel.wasm`, and the SMP kernel it carries as a patch, compiled to CIL by Nunkernel's compiler | GPL-2.0-only, as the kernels they are translated from |
| `kernel/patches/` | Nunkernel's changes to unkernel's kwemu and to the step of its build that lowers the kernel, as patches: for a kernel with kwemu (`eng/build-kernel.sh --kwemu`), not for the repository's | GPL-2.0-or-later, as the files of unkernel they change |
| `kernel/cpu/` | The kernel's CPU for guest code: Nunkernel's engine in kwemu's place (docs/guest-cpu-engine.md), built as `Nunkernel.Kernel.Cpu.dll`, and the file by which the kernel calls it (`kw_emu.c`, linked into `kernel/unkernel.wasm`) | GPL-2.0-or-later ([kernel/COPYING](kernel/COPYING)): a part of the kernel, © Mayuki Sawatari |
| `upstream/manifest.json` | The upstream commit and release the kernel is built from, and hashes | Facts about upstream; MIT as the rest |
| `eng/a64x/bench/kb.c` | Micro-benchmarks for the translator prototype; four of its kernels are from upstream unkernel's `test/guest/kbench.c` and one from `test/guest/a64/bench.c` | GPL-2.0-or-later, as the files they come from |

## Ports of unkernel's JavaScript SDK

The host of the kernel is a C# rewrite of the host in upstream unkernel's JavaScript SDK
(<https://github.com/pithings/unkernel>, `js/`), which is MIT-licensed. The ports follow the upstream files named in
their documentation comments:

- `src/Nunkernel.Host/WasiHost.cs` (`js/core/wasi.ts`), `KernelHost.cs` and `KernelTypes.cs` (`js/core/kernel.ts`),
  `JitHost.cs` (`js/core/jit.ts`), `SecondaryCpu.cs` (`js/core/cpu.ts`), `KernelPatch.cs` (`js/core/kpatch.ts`,
  `js/core/kremap.ts`)
- `src/Nunkernel.Host/Devices/`: `BlockHost.cs` (`js/core/block.ts`), `VsockHost.cs`, `VsockDevice.cs`
  (`js/core/vsock.ts`), `P9Server.cs` (`js/core/9p.ts`), `P9FileSystem.cs` (the SDK's `node/nodefs.ts`),
  `KwsparseImage.cs` (upstream's kwsparse format), `ShmDevice.cs` (`js/core/shm.ts`), `VirtioHost.cs`
  (`js/core/virtio.ts`), `VirtioGpu.cs` (`js/core/virtio-gpu.ts`; its 3D commands map to virglrenderer's calls as
  QEMU's `hw/display/virtio-gpu-virgl.c` maps them, with none of QEMU's code)
- `src/Nunkernel.Host/Networking/`: `NetStack.cs`, `INetworkBackend.cs`, `TcpConnection.cs`, `NetDevice.cs`
  (`js/core/net.ts`, `js/core/kernel.ts`), `SocketNetworkBackend.cs` (the SDK's `node/net.ts`)
- `src/Nunkernel/GuestProcess.cs` (`js/core/tty.ts`), `DistroImages.cs` (upstream's distro release layout)
- The CLI's options and exit codes follow upstream's CLI.

These files are under Nunkernel's MIT license and, for what they take from upstream, under unkernel's:

```
MIT License

Copyright (c) 2026 Pooya Parsa <pooya@pi0.io>

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

The host speaks to the kernel's drivers (`arch/wasm`, `drivers/block/kwblk.c`, `drivers/net/kwnet.c`, ...), to kwemu
(`src/emu/jitcore.zig`) and to the guest's tools (`guest/src/kwtty.c`) through the interfaces they define. Those are
GPL upstream; Nunkernel implements the interfaces and copies none of their code. The comments name them as the other
end of each interface.

`kernel/cpu`, the engine that runs the guest's code (docs/guest-cpu-engine.md), is a part of the kernel and not of
its host: it stands where kwemu stands in the kernel, answers kwemu's contract with the kernel (upstream's
`include/kw_emu.h`) and reads the kernel's structures, and it is under the kernel's license, GPL-2.0-or-later
(each of its files says so). The host (MIT) has no reference to its assembly: it finds it by name beside the
application and gives it what a host gives (the kernel's module, memory, an import). The engine's unit tests
(`tests/Nunkernel.GuestCpu.Test`) and its harness (`eng/a64x`) are Nunkernel's own code under MIT, and programs
that are linked with the engine.

The engine's translators, its interpreter of the whole instruction set and its floating-point arithmetic are
written from the architecture's description (the Arm ARM); none of kwemu's code was read for them or copied. What
the guest's CPU says of itself (the values of the ID registers, the counter) is what kwemu's says, found by
running a program in a guest that reads them.

`src/Nunkernel.Wayland` is the other end of the guest's Wayland relay, wlandr from wland
(<https://github.com/pithings/wland>): it implements the link protocol wland documents (`protocol/STREAM.md`, MIT, ©
Pooya Parsa) and the Wayland protocols, and copies no code of wland's compositor or relay (MPL-2.0).

## The kernel (`kernel/`)

`kernel/unkernel.wasm` is upstream unkernel's kernel, built by `eng/build-kernel.sh` from unkernel's source at the
commit pinned in [upstream/manifest.json](upstream/manifest.json), without kwemu (unkernel's emulator of the
guest's CPU, which upstream links into its kernel): `kernel/cpu/kw_emu.c` is linked in its place, and through it
the kernel calls the CPU of `kernel/cpu` ([kernel/SOURCE.md](kernel/SOURCE.md)). It is bundled with
the base initramfs, the command line and the data disk template of the upstream release pinned there (taken as they
are from `dist/unkernel.wasm` of the npm package [`unkernel`](https://www.npmjs.com/package/unkernel)) and, as a
patch to the kernel, the SMP build of the same source. It holds, of what upstream's own THIRD-PARTY.md lists for
its kernel:

- **Linux** 7.3.8, GPL-2.0-only, with unkernel's patches (`kernel/patches/linux`, GPL-2.0-only; `arch/wasm` grew
  from [linux-wasm](https://github.com/joelseverin/linux-wasm) by Joel Severin)
- **`kernel/cpu/kw_emu.c`**, Nunkernel's, GPL-2.0-or-later: the functions of unkernel's contract between the
  kernel and its CPU (`include/kw_emu.h`, GPL-2.0-or-later, whose declarations and constants it is compiled with)
  as calls of imports. (kwemu, unkernel's aarch64 user-mode emulator and its JIT, GPL-2.0-or-later, is in
  upstream's kernel and in one built with `eng/build-kernel.sh --kwemu`, there with Nunkernel's patches of
  `kernel/patches/`; it is not in this file.)
- the base initramfs: **BusyBox** 1.37.0 (Alpine Linux's `busybox-static`), GPL-2.0, and unkernel's own guest tools,
  GPL-2.0-or-later
- the kernel command line and the data disk template

`kernel/unkernel.cil.dll` is that kernel compiled to CIL (a .NET assembly) by Nunkernel's Wasm-to-CIL compiler
(`src/Nunkernel.Runtime`), so that it does not need to be compiled at every start, and `kernel/unkernel.smp.cil.dll`
the SMP kernel the same way. A mechanical translation is still the same work: they are under the kernel's license,
GPL-2.0-only, like `unkernel.wasm`.

Where the corresponding source of all three is, and how to get it, is in [kernel/SOURCE.md](kernel/SOURCE.md).
The GPL-2.0 text is [kernel/COPYING](kernel/COPYING).

Nunkernel's position is that it runs the kernel as a separate program, as an emulator runs a guest: the host talks to
it only through the kernel's import and export interface and contains none of its code, so the host's code stays
under the MIT license.

## Downloaded, not in the repository

These are downloaded by Nunkernel or its scripts and are not distributed by this repository:

- **Distro images** (`DistroImages`, `--distro`): upstream unkernel's Alpine Linux and Debian images, from the upstream
  release. They hold those distributions' packages under their own licenses (Debian's in
  `/usr/share/doc/*/copyright` in the guest), and the files unkernel adds, listed in `/usr/share/licenses/unkernel`
  in the guest.
- **crossgen2** (`--precompile`): the `Microsoft.NETCore.App.Crossgen2` package of .NET, MIT. The precompiled
  kernel images it builds are kept in the local cache; they are translations of the kernel, GPL-2.0-only, as above.
- **The .NET SDK for linux-arm64** (`eng/fetch-guest-sdk.sh`), MIT, and **Debian's arm64 packages** for the Native AOT
  sysroot (`eng/build-guest-aot.sh`), under their own licenses.
- **NuGet packages** of the build and tests (xunit.v3, Apache-2.0, and its dependencies).
- **virglrenderer and what it loads** (`eng/fetch-virglrenderer.ps1`, `.sh`; OpenGL for the guest on Windows):
  [MSYS2](https://www.msys2.org)'s builds, for win-x64 and win-arm64, of
  [virglrenderer](https://gitlab.freedesktop.org/virgl/virglrenderer) (MIT),
  [libepoxy](https://github.com/anholt/libepoxy) (MIT) and mingw-w64's winpthreads (MIT, with parts under a 3-clause
  BSD license), at the versions and SHA-256 pinned in `eng/virglrenderer.txt`. The script keeps each package's license
  text beside its DLL (`artifacts/virglrenderer/<rid>/licenses`). A build copies the DLLs that were fetched into its
  output: whoever passes such an output on passes these libraries on, under their licenses. Nunkernel calls
  virglrenderer through its public C API (`virglrenderer.h`) and contains none of its code.

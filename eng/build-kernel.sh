#!/usr/bin/env bash
# Builds the repository's kernel, kernel/unkernel.wasm, from source: upstream unkernel at the commit pinned in
# upstream/manifest.json (kernel.commit), built by upstream's own kernel/build.sh (the UP kernel and the SMP kernel,
# lowered to a 32-bit memory and table), and bundled by upstream's own bundler with the base initramfs, the command
# line and the data disk template of the pinned upstream release (release.bundle, fetched by
# eng/fetch-unkernel.sh) and the patch that turns the UP kernel into the SMP one, which several CPUs run. It then
# records the file's SHA-256 and the kernel's banner in upstream/manifest.json. Run eng/update-kernel.sh after it
# (kernel/unkernel.cil.dll and unkernel.smp.cil.dll) and commit kernel/ and upstream/manifest.json.
#
#   eng/build-kernel.sh [--kwemu] [WORK]    WORK: where upstream is cloned and built (default: artifacts/kernel-build)
#
# The kernel has no kwemu in it. Upstream links its emulator of the guest's CPU into the kernel; this kernel is
# linked with kernel/cpu/kw_emu.c in its place (upstream's KWEMU=), in which the functions of the kernel's contract
# with its CPU (include/kw_emu.h) are calls of imports, and the imports are the kernel's CPU of kernel/cpu, which is
# no part of the Wasm (docs/guest-cpu-engine.md). Nothing of upstream is changed for it, and neither kwemu nor Zig
# is used.
#
# --kwemu builds the kernel as upstream has it instead, with kwemu and with kernel/patches/*.patch (Nunkernel's
# changes to kwemu) applied: a kernel to compare with, which runs the guest's code by kwemu or, rewritten when it is
# loaded, by kernel/cpu. That build needs Zig 0.16 as well.
#
# Linux only. It needs what upstream's ./setup.sh --check asks of a kernel build: clang >= 21 with clang++, ld.lld
# and the llvm-* tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3, git, curl, and Node.js for
# upstream's bundler.
# Nothing is installed outside WORK. The first run builds upstream's patched wasm-ld (about 45 minutes on 4 cores)
# and fetches Linux and Binaryen into WORK/unkernel/vendor; a run after that takes a few minutes (vendor may be a
# link to another upstream checkout's, to share its toolchain). The same sources with the same toolchain give the
# same kernel (upstream's kernel/build.sh, "Kernels are reproducible").
#
# Environment: UNKERNEL_REPO, where upstream is fetched from (default: the manifest's "upstream"; a local clone
# works); and what upstream's kernel/build.sh reads (JOBS, LINUX_REPO, ..., and ZIG with --kwemu).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
manifest="$root/upstream/manifest.json"
kwemu=0
if [[ "${1:-}" == --kwemu ]]; then kwemu=1; shift; fi
work="$(realpath -m "${1:-$root/artifacts/kernel-build}")"
src="$work/unkernel"
out="$root/kernel/unkernel.wasm"

commit=$(sed -n '/^  "kernel": {/,/^  }/s/.*"commit": "\([0-9a-f]\{40\}\)".*/\1/p' "$manifest")
repo="${UNKERNEL_REPO:-$(sed -n 's/.*"upstream": "\(.*\)".*/\1/p' "$manifest")}"
[[ -n "$commit" && -n "$repo" ]] || { echo "upstream/manifest.json: no kernel.commit (40 hex digits) or upstream" >&2; exit 1; }

# Upstream at the commit, as it is there (vendor/ and zig-out/ are ignored by its .gitignore and stay), then, for
# a kernel with kwemu, Nunkernel's patches to it
if [[ ! -e "$src/.git" ]]; then
  mkdir -p "$src"
  git -C "$src" init -q
fi
if ! git -C "$src" cat-file -e "$commit^{commit}" 2>/dev/null; then
  echo "fetching $repo at $commit"
  git -C "$src" fetch -q --depth 1 "$repo" "$commit"
fi
git -C "$src" -c advice.detachedHead=false checkout -q -f --detach "$commit"
git -C "$src" clean -q -fd -e /vendor
if (( kwemu )); then
  for patch in "$root"/kernel/patches/*.patch; do
    echo "applying ${patch#"$root"/}"
    git -C "$src" apply "$patch"
  done
fi

# Upstream's build applies its series to Linux once and keeps the tree (the branch kw-arm64-user). After a bump
# that changes the series, or with a tree this script did not make, the branch is set aside so that the series is
# applied again: a kernel must not come from another commit's tree.
ksrc="$src/vendor/src/linux-wasm-kernel"
series=$(cd "$src/kernel/patches/linux" && cat series $(cat series) | sha256sum | cut -d' ' -f1)
if [[ -e "$ksrc/.git" ]] && git -C "$ksrc" rev-parse -q --verify kw-arm64-user >/dev/null &&
  [[ "$(git -C "$ksrc" config --get nunkernel.series || true)" != "$series" ]]; then
  echo "the Linux tree in $ksrc was made from another patch series: applying this commit's again"
  git -C "$ksrc" reset -q --hard
  git -C "$ksrc" -c advice.detachedHead=false checkout -q --detach
  git -C "$ksrc" branch -q -M kw-arm64-user kw-arm64-user-old
fi

# The toolchain and the kernel tree when they are missing, then the UP kernel (vmlinux and vmlinux32.wasm) and the
# SMP kernel of the same tree. No base initramfs is built here, so upstream's script makes no bundle
if (( kwemu )); then
  # (kwemu by zig build, and for the SMP kernel with atomics)
  (cd "$src" && kernel/build.sh kernel && kernel/build.sh smp)
else
  # The kernel's end of its CPU in kwemu's place: a library for each kernel (the kernel's link names its
  # libraries twice, which an object by itself does not bear), the SMP kernel's with the features its shared
  # memory asks of every object. The headers are upstream's (the contract, include/kw_emu.h)
  end="$root/kernel/cpu/kw_emu.c"
  cc=(clang --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -Wall -Werror -I "$src/include" -c "$end")
  rm -rf "$work/kw_emu" && mkdir -p "$work/kw_emu/up" "$work/kw_emu/smp"
  "${cc[@]}" -o "$work/kw_emu/up/kw_emu.o"
  "${cc[@]}" -matomics -mbulk-memory -o "$work/kw_emu/smp/kw_emu.o"
  llvm-ar rcsD "$work/kw_emu/up/libkw_emu.a" "$work/kw_emu/up/kw_emu.o"
  llvm-ar rcsD "$work/kw_emu/smp/libkw_emu.a" "$work/kw_emu/smp/kw_emu.o"
  # The build's number in the kernel's banner (#<12 hex digits>, which a snapshot is matched against). Upstream
  # makes it of the kernel tree and of kwemu's sources, which are not in this kernel: here it is made of upstream's
  # commit, the Linux patch series, the wasm-ld patches, the compiler and this file, so that it is another than
  # that of a kernel with kwemu from the same commit, and the same for the same sources
  export KBUILD_BUILD_VERSION="${KBUILD_BUILD_VERSION:-$({
    echo "unkernel $commit"
    echo "series $series"
    cat "$src"/kernel/patches/llvm/*.patch | sha256sum
    clang --version | head -1
    sha256sum < "$end"
  } | sha256sum | cut -c1-12)}"
  (cd "$src" && export KWEMU="$work/kw_emu/up/libkw_emu.a" KWEMU_SMP="$work/kw_emu/smp/libkw_emu.a" &&
    kernel/build.sh kernel && kernel/build.sh smp)
fi
git -C "$ksrc" config nunkernel.series "$series"
vmlinux="$src/vendor/build/kernel/vmlinux32.wasm"
smp="$src/vendor/build/kernel-smp/vmlinux32.wasm"

# The pinned release's bundle, for the parts of it that go with the distro images of that release
bundle="$work/upstream-unkernel.wasm"
want=$(sed -n '/^    "bundle": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
if [[ ! -f "$bundle" ]] || [[ "$(sha256sum "$bundle" | cut -d' ' -f1)" != "$want" ]]; then
  "$root/eng/fetch-unkernel.sh" "$bundle"
fi

# The release bundle's base initramfs, command line and data disk template, out of its custom sections
parts="$work/release-parts"
mkdir -p "$parts"
python3 -I - "$bundle" "$parts" <<'EOF'
import sys

def leb(data, at):
    value = shift = 0
    while True:
        byte = data[at]; at += 1
        value |= (byte & 0x7F) << shift; shift += 7
        if byte < 0x80: return value, at

def custom_sections(data):
    """(name, contents) for each custom section of a module."""
    if data[:8] != b"\0asm\1\0\0\0": sys.exit("not a WebAssembly module")
    at = 8
    while at < len(data):
        kind = data[at]
        size, at = leb(data, at + 1)
        if kind == 0:
            length, name_at = leb(data, at)
            yield data[name_at:name_at + length].decode(), data[name_at + length:at + size]
        at += size

bundle, out = sys.argv[1:3]
found = dict(custom_sections(open(bundle, "rb").read()))
for name in ("initrd", "cmdline", "datadisk"):
    if "unkernel." + name not in found: sys.exit(f"{bundle}: no unkernel.{name} section")
    open(f"{out}/{name}", "wb").write(found["unkernel." + name])
EOF

# Upstream's bundler puts them into the new kernel as they are (the initramfs and the template are gzipped
# already), and adds the patch that turns the UP kernel into the SMP kernel (unkernel.kernel.smp.kwpatch, which
# Nunkernel applies for several CPUs). It refuses kernels that are not the two builds of one tree. The release
# bundle's own patch is left out: it fits only the kernel it was made from.
node "$src/kernel/tools/bundle.mjs" "$vmlinux" "$parts/initrd" -o "$out" --no-gzip --cmdline "$(cat "$parts/cmdline")" \
  --datadisk "$parts/datadisk" --smp "$smp" --smp-patch "$work/up.kwpatch"

sha=$(sha256sum "$out" | cut -d' ' -f1)
banner=$(LC_ALL=C grep -a -o 'Linux version [ -~]*' "$vmlinux" | head -1)
[[ -n "$banner" ]] || { echo "$vmlinux: no Linux banner" >&2; exit 1; }
escaped=$(printf '%s' "$banner" | sed 's/[&|\\]/\\&/g')
sed -i "/^  \"kernel\": {/,/^  }/{s|\"sha256\": \".*\"|\"sha256\": \"$sha\"|;s|\"linuxBanner\": \".*\"|\"linuxBanner\": \"$escaped\"|}" "$manifest"
echo "built ${out#"$root"/}: $(stat -c %s "$out") bytes, SHA-256 $sha"
echo "  $banner"
echo "upstream/manifest.json has both; now run eng/update-kernel.sh (kernel/unkernel.cil.dll, unkernel.smp.cil.dll)"

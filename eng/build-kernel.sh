#!/usr/bin/env bash
# Builds the repository's kernel, kernel/unkernel.wasm, from source: upstream unkernel at the commit pinned in
# upstream/manifest.json (kernel.commit) with kernel/patches/*.patch applied, built by upstream's own
# kernel/build.sh (the UP kernel with kwemu, lowered to a 32-bit memory and table), and bundled with the base
# initramfs, the command line and the data disk template of the pinned upstream release (release.bundle, fetched by
# eng/fetch-unkernel.sh). It then records the file's SHA-256 and the kernel's banner in upstream/manifest.json.
# Run eng/update-kernel.sh after it (kernel/unkernel.cil.dll) and commit kernel/ and upstream/manifest.json.
#
#   eng/build-kernel.sh [WORK]    WORK: where upstream is cloned and built (default: artifacts/kernel-build)
#
# Linux only. It needs what upstream's ./setup.sh --check asks of a kernel build: Zig 0.16, clang >= 21 with
# clang++, ld.lld and the llvm-* tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3, git, curl.
# Nothing is installed outside WORK. The first run builds upstream's patched wasm-ld (about 45 minutes on 4 cores)
# and fetches Linux and Binaryen into WORK/unkernel/vendor; a run after that takes a few minutes (vendor may be a
# link to another upstream checkout's, to share its toolchain). The same sources with the same toolchain give the
# same kernel (upstream's kernel/build.sh, "Kernels are reproducible").
#
# Environment: UNKERNEL_REPO, where upstream is fetched from (default: the manifest's "upstream"; a local clone
# works); and what upstream's kernel/build.sh reads (ZIG, JOBS, LINUX_REPO, ...).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
manifest="$root/upstream/manifest.json"
work="$(realpath -m "${1:-$root/artifacts/kernel-build}")"
src="$work/unkernel"
out="$root/kernel/unkernel.wasm"

commit=$(sed -n '/^  "kernel": {/,/^  }/s/.*"commit": "\([0-9a-f]\{40\}\)".*/\1/p' "$manifest")
repo="${UNKERNEL_REPO:-$(sed -n 's/.*"upstream": "\(.*\)".*/\1/p' "$manifest")}"
[[ -n "$commit" && -n "$repo" ]] || { echo "upstream/manifest.json: no kernel.commit (40 hex digits) or upstream" >&2; exit 1; }

# Upstream at the commit, as it is there (vendor/ and zig-out/ are ignored by its .gitignore and stay), then
# Nunkernel's patches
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
for patch in "$root"/kernel/patches/*.patch; do
  echo "applying ${patch#"$root"/}"
  git -C "$src" apply "$patch"
done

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

# The UP kernel only: the toolchain and the kernel tree when they are missing, kwemu (zig build), vmlinux and
# vmlinux32.wasm. No base initramfs is built here, so upstream's script makes no bundle
(cd "$src" && kernel/build.sh kernel)
git -C "$ksrc" config nunkernel.series "$series"
vmlinux="$src/vendor/build/kernel/vmlinux32.wasm"

# The pinned release's bundle, for the parts of it that go with the distro images of that release
bundle="$work/upstream-unkernel.wasm"
want=$(sed -n '/^    "bundle": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
if [[ ! -f "$bundle" ]] || [[ "$(sha256sum "$bundle" | cut -d' ' -f1)" != "$want" ]]; then
  "$root/eng/fetch-unkernel.sh" "$bundle"
fi

# The new kernel's own sections, then the release bundle's unkernel.initrd, unkernel.cmdline and unkernel.datadisk
# custom sections as they are. The bundle's patch to upstream's SMP kernel is left out: it fits only the kernel it
# was made from, and Nunkernel runs the UP kernel.
python3 -I - "$vmlinux" "$bundle" "$out" <<'EOF'
import sys

def leb(data, at):
    value = shift = 0
    while True:
        byte = data[at]; at += 1
        value |= (byte & 0x7F) << shift; shift += 7
        if byte < 0x80: return value, at

def sections(data):
    """(id, name of a custom section, the section's bytes with its header) for each section of a module."""
    if data[:8] != b"\0asm\1\0\0\0": sys.exit("not a WebAssembly module")
    at = 8
    while at < len(data):
        start, kind = at, data[at]
        size, at = leb(data, at + 1)
        name = None
        if kind == 0:
            length, name_at = leb(data, at)
            name = data[name_at:name_at + length].decode()
        at += size
        yield kind, name, data[start:at]

kernel, bundle, out = sys.argv[1:4]
carried = ("unkernel.initrd", "unkernel.cmdline", "unkernel.datadisk")
parts = [b"\0asm\1\0\0\0"]
parts += [raw for kind, name, raw in sections(open(kernel, "rb").read()) if not (kind == 0 and name.startswith("unkernel."))]
found = {name: raw for kind, name, raw in sections(open(bundle, "rb").read()) if kind == 0 and name in carried}
for name in carried:
    if name not in found: sys.exit(f"{bundle}: no {name} section")
    parts.append(found[name])
open(out, "wb").write(b"".join(parts))
EOF

sha=$(sha256sum "$out" | cut -d' ' -f1)
banner=$(LC_ALL=C grep -a -o 'Linux version [ -~]*' "$vmlinux" | head -1)
[[ -n "$banner" ]] || { echo "$vmlinux: no Linux banner" >&2; exit 1; }
escaped=$(printf '%s' "$banner" | sed 's/[&|\\]/\\&/g')
sed -i "/^  \"kernel\": {/,/^  }/{s|\"sha256\": \".*\"|\"sha256\": \"$sha\"|;s|\"linuxBanner\": \".*\"|\"linuxBanner\": \"$escaped\"|}" "$manifest"
echo "built ${out#"$root"/}: $(stat -c %s "$out") bytes, SHA-256 $sha"
echo "  $banner"
echo "upstream/manifest.json has both; now run eng/update-kernel.sh (kernel/unkernel.cil.dll)"

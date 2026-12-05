#!/usr/bin/env bash
# Publishes tests/guest/Nunkernel.GuestApp with Native AOT for linux-arm64 into artifacts/guest/Nunkernel.GuestApp.Aot.
#
# Cross-compiling needs clang and lld on the host and a sysroot of the target: this script builds one in
# artifacts/sysroot/debian-arm64 from Debian's arm64 packages (glibc and libgcc; .NET brings its own C++ support),
# taking the current versions from the release's package index and checking each package against the index's SHA-256.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
release="${DEBIAN_RELEASE:-trixie}"
mirror="${DEBIAN_MIRROR:-https://deb.debian.org/debian}"
sysroot="$root/artifacts/sysroot/debian-arm64"
packages=(libc6 libc6-dev libgcc-s1 libgcc-14-dev linux-libc-dev libcrypt1 libcrypt-dev)

for tool in clang ld.lld curl xz ar tar sha256sum; do
  command -v "$tool" >/dev/null || { echo "$tool is required" >&2; exit 1; }
done

if [ ! -f "$sysroot/.complete" ]; then
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  echo "fetching the $release arm64 package index"
  curl -fsSL "$mirror/dists/$release/main/binary-arm64/Packages.xz" | xz -d > "$tmp/Packages"
  rm -rf "$sysroot"
  mkdir -p "$sysroot"
  for p in "${packages[@]}"; do
    read -r file sha < <(awk -v p="$p" '
      /^Package: / { name = $2; file = ""; sha = "" }
      name == p && /^Filename: / { file = $2 }
      name == p && /^SHA256: / { sha = $2 }
      name == p && /^$/ && file != "" { print file, sha; exit }' "$tmp/Packages")
    [ -n "${file:-}" ] || { echo "package $p not found in $release" >&2; exit 1; }
    echo "  $p: $file"
    curl -fsSL "$mirror/$file" -o "$tmp/$p.deb"
    echo "$sha  $tmp/$p.deb" | sha256sum -c --quiet -
    (cd "$tmp" && rm -rf deb && mkdir deb && cd deb && ar x "../$p.deb" && tar -xf data.tar.* -C "$sysroot")
  done
  # Merged /usr: the linker scripts name /lib/ld-linux-aarch64.so.1
  [ -e "$sysroot/lib" ] || ln -s usr/lib "$sysroot/lib"
  touch "$sysroot/.complete"
  echo "sysroot ready: artifacts/sysroot/debian-arm64"
fi

out="$root/artifacts/guest/Nunkernel.GuestApp.Aot"
dotnet publish "$root/tests/guest/Nunkernel.GuestApp" -c Release \
  -p:PublishAot=true -p:SysRoot="$sysroot" -p:LinkerFlavor=lld \
  -p:OutputPath="$root/artifacts/obj/Nunkernel.GuestApp.Aot/" -p:IntermediateOutputPath="$root/artifacts/obj/Nunkernel.GuestApp.Aot/obj/" \
  -o "$out"
echo "published artifacts/guest/Nunkernel.GuestApp.Aot"

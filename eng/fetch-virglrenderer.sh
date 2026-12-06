#!/usr/bin/env bash
# Fetches the native libraries guest GL needs on Windows (virglrenderer, libepoxy and winpthreads: the MSYS2 packages
# pinned in eng/virglrenderer.txt) into artifacts/virglrenderer/RID, where the virtio-gpu device looks for them
# (Nunkernel.Cli --gl, the desktop app). Each package is checked against its SHA-256; its licence is kept beside its
# DLL. Usage: eng/fetch-virglrenderer.sh [RID...] (default: win-x64 and win-arm64; the process picks its own).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
rids=" ${*:-win-x64 win-arm64} "
# A tar that reads zstd: Windows' own (bsdtar) under Git Bash, whose GNU tar has no zstd beside it
tar=tar
if [ -x "${SYSTEMROOT:-/c/Windows}/System32/tar.exe" ]; then tar="${SYSTEMROOT:-/c/Windows}/System32/tar.exe"; fi
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
while read -r rid environment file sha256 dll; do
  case "$rid" in '' | '#'*) continue ;; esac
  case "$rids" in *" $rid "*) ;; *) continue ;; esac
  out="$root/artifacts/virglrenderer/$rid"
  mkdir -p "$out" "$tmp/$rid-$dll"
  echo "downloading $file"
  curl -fsSL "https://mirror.msys2.org/mingw/$environment/$file" -o "$tmp/$file"
  echo "$sha256  $tmp/$file" | sha256sum -c --quiet -
  # Relative names: bsdtar takes a drive letter's colon for a remote host
  (cd "$tmp" && "$tar" -xf "$file" -C "$rid-$dll" "$environment/bin/$dll" "$environment/share/licenses")
  cp "$tmp/$rid-$dll/$environment/bin/$dll" "$out/"
  cp -R "$tmp/$rid-$dll/$environment/share/licenses" "$out/"
  echo "saved $out/$dll"
done < "$root/eng/virglrenderer.txt"

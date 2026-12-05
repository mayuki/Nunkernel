#!/usr/bin/env bash
# Fetches the prebuilt upstream unkernel kernel (dist/unkernel.wasm of the npm package pinned in
# upstream/manifest.json) and verifies it. Usage: eng/fetch-unkernel.sh [DEST] (default: kernel/unkernel.wasm).
# The repository already carries it; this is for updating it (eng/update-kernel.sh) or checking it.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dest="${1:-$root/kernel/unkernel.wasm}"
manifest="$root/upstream/manifest.json"
url=$(sed -n 's/.*"url": "\(.*\)".*/\1/p' "$manifest" | head -1)
tgz_sha=$(sed -n '/"tarball"/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
wasm_sha=$(sed -n '/"unkernel.wasm"/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
mkdir -p "$(dirname "$dest")"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
echo "downloading $url"
curl -fsSL "$url" -o "$tmp/unkernel.tgz"
echo "$tgz_sha  $tmp/unkernel.tgz" | sha256sum -c -
tar -xzf "$tmp/unkernel.tgz" -C "$tmp" package/dist/unkernel.wasm
echo "$wasm_sha  $tmp/package/dist/unkernel.wasm" | sha256sum -c -
cp "$tmp/package/dist/unkernel.wasm" "$dest"
echo "saved $dest"

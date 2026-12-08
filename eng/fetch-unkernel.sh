#!/usr/bin/env bash
# Fetches the upstream release's kernel bundle (dist/unkernel.wasm of the npm package pinned in
# upstream/manifest.json, release) and verifies it. Usage: eng/fetch-unkernel.sh [DEST] (default:
# artifacts/upstream/unkernel.wasm). This is upstream's own kernel, not the repository's (kernel/unkernel.wasm, built
# by eng/build-kernel.sh, which takes the base initramfs, the command line and the data disk template from this
# file); --kernel runs it for a comparison.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dest="${1:-$root/artifacts/upstream/unkernel.wasm}"
manifest="$root/upstream/manifest.json"
url=$(sed -n '/"tarball": {/,/}/s/.*"url": "\(.*\)".*/\1/p' "$manifest")
tgz_sha=$(sed -n '/"tarball": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
wasm_path=$(sed -n '/"bundle": {/,/}/s/.*"pathInTarball": "\(.*\)".*/\1/p' "$manifest")
wasm_sha=$(sed -n '/"bundle": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
mkdir -p "$(dirname "$dest")"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
echo "downloading $url"
curl -fsSL "$url" -o "$tmp/unkernel.tgz"
echo "$tgz_sha  $tmp/unkernel.tgz" | sha256sum -c -
tar -xzf "$tmp/unkernel.tgz" -C "$tmp" "$wasm_path"
echo "$wasm_sha  $tmp/$wasm_path" | sha256sum -c -
cp "$tmp/$wasm_path" "$dest"
echo "saved $dest"

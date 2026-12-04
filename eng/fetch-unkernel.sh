#!/usr/bin/env bash
# 上流 unkernel の事前ビルド済みカーネル (npm パッケージの dist/unkernel.wasm) を artifacts/ に取得する。
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
manifest="$root/upstream/manifest.json"
url=$(sed -n 's/.*"url": "\(.*\)".*/\1/p' "$manifest" | head -1)
tgz_sha=$(sed -n '/"tarball"/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
wasm_sha=$(sed -n '/"unkernel.wasm"/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
mkdir -p "$root/artifacts"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
echo "downloading $url"
curl -fsSL "$url" -o "$tmp/unkernel.tgz"
echo "$tgz_sha  $tmp/unkernel.tgz" | sha256sum -c -
tar -xzf "$tmp/unkernel.tgz" -C "$tmp" package/dist/unkernel.wasm
echo "$wasm_sha  $tmp/package/dist/unkernel.wasm" | sha256sum -c -
cp "$tmp/package/dist/unkernel.wasm" "$root/artifacts/unkernel.wasm"
echo "saved artifacts/unkernel.wasm"

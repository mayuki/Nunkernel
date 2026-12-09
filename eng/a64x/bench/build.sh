#!/usr/bin/env bash
# Builds the benchmark guests into bench/out: kb and cold for aarch64 (gcc-aarch64-linux-gnu) and for the x64 host,
# kv (AdvSIMD) for aarch64.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="$here/out"
mkdir -p "$out"
flags="-static -nostdlib -ffreestanding -fno-builtin -mgeneral-regs-only -fno-tree-vectorize -fno-tree-loop-distribute-patterns -fno-stack-protector -no-pie -fno-pic -Wl,--build-id=none"
aarch64-linux-gnu-gcc -O2 $flags -o "$out/kb.a64" "$here/kb.c"
# kv: AdvSIMD wanted, so no -mgeneral-regs-only (the numbers in docs/guest-cpu-engine.md are of clang 18 with the
# same flags and --target=aarch64-linux-gnu -fuse-ld=lld)
aarch64-linux-gnu-gcc -O3 -static -nostdlib -ffreestanding -fno-builtin -fno-stack-protector -no-pie -fno-pic -Wl,--build-id=none -o "$out/kv.a64" "$here/kv.c"
gcc -O2 $flags -o "$out/kb.x64" "$here/kb.c"
python3 "$here/gen-cold.py" "${1:-40000}" > "$out/cold.c"
aarch64-linux-gnu-gcc -O1 -fno-inline $flags -o "$out/cold.a64" "$out/cold.c"   # takes a minute or two
gcc -O1 -fno-inline $flags -o "$out/cold.x64" "$out/cold.c"

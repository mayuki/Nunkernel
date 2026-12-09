#!/usr/bin/env bash
# count.sh [CHECKOUT...]: host instructions a guest instruction in the blocks' own code, for each part of kb.a64 (see
# build.sh), with the software TLB and at a fixed offset, by each checkout's eng/a64x built in Release (default: this
# one). The count is the engine's own (NUNKERNEL_CPU_COUNT=1, docs/guest-cpu-engine.md, Counting host instructions):
# it is the same every run, which no time is on a host that others share, so two checkouts compare by one run each.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
kb="$here/out/kb.a64"
[ -e "$kb" ] || { echo "no $kb: run build.sh" >&2; exit 1; }
[ $# -gt 0 ] || set -- "$(cd "$here/../../.." && pwd)"
parts="mem fib sha interp sieve sort hash"
printf '%-28s %-12s' checkout mode; for p in $parts all; do printf ' %8s' "$p"; done; echo
for checkout in "$@"; do
  dll=$(ls "$checkout"/eng/a64x/bin/Release/net*/a64x.dll 2>/dev/null | head -1)
  [ -n "$dll" ] || { echo "$checkout: eng/a64x is not built (dotnet build eng/a64x -c Release)" >&2; exit 1; }
  for mode in "" "--fixed-offset"; do
    printf '%-28s %-12s' "$(basename "$checkout")" "${mode:-soft TLB}"
    for p in $parts ""; do
      NUNKERNEL_CPU_COUNT=1 dotnet "$dll" $mode "$kb" $p 2>&1 >/dev/null | sed -n 's/.*code: \([0-9.]*\) a guest instruction.*/\1/p' | xargs printf ' %8s'
    done
    echo
  done
done

#!/bin/bash
# run.sh [-r ROUNDS] [-t LIMIT_S] [-q QUERY] NAME=HOST...: the browser benchmark of docs/dotnet-guest-performance.md
# (Another workload: a browser). Speedometer (index.html?QUERY, default iterationCount=1) in headless Chromium on
# Debian in the guest, for each host in turn, ROUNDS rounds (default 3) in a rotating order, LIMIT_S (default 3600)
# for a run; then table.py's table. A HOST is
#   nunkernel[:CHECKOUT]   Nunkernel from a checkout built in Release (default this one), with its own kernel
#   engine[:CHECKOUT]      the same with --cpu-native, for a checkout from when the kernel had kwemu and the CPU
#                          engine was an option (docs/guest-cpu-engine.md); this checkout's CLI has no such option
#   node[:KERNEL]          upstream's npm CLI on Node.js, with the package's kernel or the file KERNEL
# The data disk (DATA, default artifacts/browser-bench/data.img; install.sh makes it) is attached with --snapshot, so
# every run starts from the same disk. The Speedometer tree and this directory are mounted over 9p.
# Environment: SPEEDOMETER, a checkout of https://github.com/WebKit/Speedometer (measured at 693a8c6) or the tree of a
# published one (sp-run.py's SP_UPSTREAM makes it; measured with 3.1), required;
# UNKERNEL_CLI, the package's dist/cli.mjs, for node hosts; NODE (default node); OUT, the logs' directory (default
# artifacts/browser-bench/logs: NAME-rN.log, escapes stripped in NAME-rN.clean.log); DISTRO (default debian, a name
# or an image file, for both hosts); MEM (default 2048); CPUS (default 1).
# NUNKERNEL_OPTIONS: more options for the CLI of nunkernel and engine hosts (-v for the engine's counters).
# Example: run.sh branch=nunkernel main=nunkernel:../nk-main node=node node6=node:kernel/unkernel.wasm
#          run.sh kwemu=nunkernel engine=engine
set -u
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
rounds=3 limit=3600 query=iterationCount=1
while getopts r:t:q: o; do
  case $o in r) rounds=$OPTARG ;; t) limit=$OPTARG ;; q) query=$OPTARG ;; *) exit 2 ;; esac
done
shift $((OPTIND - 1))
if [ $# = 0 ]; then sed -n '2,/^set -u/p' "$0" | sed '$d'; exit 2; fi
: "${SPEEDOMETER:?a checkout of https://github.com/WebKit/Speedometer}"
DATA=${DATA:-$repo/artifacts/browser-bench/data.img}
OUT=${OUT:-$repo/artifacts/browser-bench/logs}
NODE=${NODE:-node} DISTRO=${DISTRO:-debian} MEM=${MEM:-2048} CPUS=${CPUS:-1}
abs() { (cd "$(dirname "$1")" && echo "$(pwd)/$(basename "$1")"); }
if [ ! -e "$DATA" ]; then echo "no data disk $DATA (install.sh makes it)" >&2; exit 1; fi
DATA=$(abs "$DATA") SPEEDOMETER=$(cd "$SPEEDOMETER" && pwd)
[ -e "$DISTRO" ] && DISTRO=$(abs "$DISTRO")
mkdir -p "$OUT"; OUT=$(cd "$OUT" && pwd)

names=() hosts=()
for a in "$@"; do
  name=${a%%=*} host=${a#*=}
  case $host in
    node:*) host=node:$(abs "${host#node:}") ;;
    nunkernel:* | engine:*) host=${host%%:*}:$(cd "${host#*:}" && pwd) ;;
    node | nunkernel | engine) ;;
    *) echo "$a: a host is nunkernel[:CHECKOUT], engine[:CHECKOUT] or node[:KERNEL]" >&2; exit 2 ;;
  esac
  [ "${host%%:*}" = node ] && : "${UNKERNEL_CLI:?the dist/cli.mjs of the npm package unkernel}"
  names+=("$name") hosts+=("$host")
done
[ -n "${UNKERNEL_CLI:-}" ] && UNKERNEL_CLI=$(abs "$UNKERNEL_CLI") && NODE=$(command -v "$NODE")

one() { # NAME HOST TAG
  local log=$OUT/$1-$3.log start=$(date +%s) arg=${2#*:} status
  [ "$arg" = "$2" ] && arg=
  if [ "${2%%:*}" = node ]; then
    local -a ka=()
    [ -n "$arg" ] && ka=(--kernel "$arg")
    # The CLI has no --exec: the command is typed into the distro user's shell once the mounts are there.
    local in="n=0; while { [ ! -e /sp/index.html ] || [ ! -e /bench/sp-run.py ]; } && [ \$n -lt 150 ]; do sleep 0.2;"
    in+=" n=\$((n+1)); done; sudo python3 -I /bench/sp-run.py /sp '$query' $limit; sudo poweroff -f\n"
    (cd "$(dirname "$UNKERNEL_CLI")" && python3 -I "$here/maxrss.py" "$NODE" "$UNKERNEL_CLI" "${ka[@]}" \
      --distro "$DISTRO" --mem "$MEM" --cpus "$CPUS" --data "$DATA" --snapshot \
      --mount "$SPEEDOMETER:/sp:ro" --mount "$here:/bench:ro" --timeout $((limit + 600)) --input "$in") \
      > "$log" 2>&1 < /dev/null
  else
    local -a more=(${NUNKERNEL_OPTIONS:-})
    [ "${2%%:*}" = engine ] && more+=(--cpu-native)
    (cd "${arg:-$repo}" && python3 -I "$here/maxrss.py" dotnet src/Nunkernel.Cli/bin/Release/net10.0/Nunkernel.Cli.dll \
      --distro "$DISTRO" --precompile --mem "$MEM" --cpus "$CPUS" --data "$DATA" --snapshot --user root "${more[@]}" \
      --mount "$SPEEDOMETER:/sp:ro" --mount "$here:/bench:ro" --timeout $((limit + 600)) \
      --exec "python3 -I /bench/sp-run.py /sp '$query' $limit") > "$log" 2>&1 < /dev/null
  fi
  status=$?
  echo "[host] exit $status total $(( $(date +%s) - start ))s" >> "$log"
  sed 's/\x1b\[[^a-zA-Z]*[a-zA-Z]//g; s/\x1b[=>]//g; s/\r//g' "$log" > "${log%.log}.clean.log"
  echo "$1 $3: exit $status, $(grep -a -o 'Score [0-9.]*' "${log%.log}.clean.log" | tail -1)"
}

n=${#names[@]}
for r in $(seq 1 "$rounds"); do
  for j in $(seq 0 $((n - 1))); do
    k=$(( (r - 1 + j) % n ))
    one "${names[$k]}" "${hosts[$k]}" r$r
  done
done
python3 -I "$here/table.py" "$OUT" "${names[@]}"

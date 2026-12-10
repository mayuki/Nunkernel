#!/bin/sh
# The Node.js workload of docs/guest-cpu-engine.md, the same on every emulator: each step prints its exit code, its
# time and a digest of what it printed.
#   node-bench.sh [NODE_ROOT [SCRIPTS]]      defaults: /node (an unpacked node-v*-linux-arm64) and this directory
N=${1:-/node}
J=${2:-$(dirname "$0")}
# Unpacked on Windows, the archive's symbolic links may be empty files (bin/npm is one): then npm would run as an
# empty script, in no time and with no output. A root in /tmp stands in, with the link made here.
if [ ! -s "$N/bin/npm" ]; then
  mkdir -p /tmp/nr/bin
  ln -sf "$N/bin/node" /tmp/nr/bin/node; ln -sfn "$N/lib" /tmp/nr/lib
  ln -sf ../lib/node_modules/npm/bin/npm-cli.js /tmp/nr/bin/npm
  N=/tmp/nr
fi
export PATH=$N/bin:$PATH HOME=/tmp/nh npm_config_update_notifier=false npm_config_fund=false npm_config_audit=false
mkdir -p /tmp/nh; cd /tmp/nh
now() { date +%s%N; }
T0=$(now)
t() {
  l=$1; shift; s=$(now); "$@" >/tmp/nh/out.log 2>&1; rc=$?; e=$(now)
  echo "@@ $l rc=$rc ms=$(( (e - s) / 1000000 )) $(grep -v "^elapsed" /tmp/nh/out.log | tail -c 300 | md5sum | cut -c1-8)"
  [ $rc -ne 0 ] && { head -8 /tmp/nh/out.log; echo ...; tail -4 /tmp/nh/out.log; }
}
t version node --version
t hello node -e 'console.log("hello", [1,2,3].map(x => x * 2).join())'
for i in 1 2 3; do t bench$i node $J/bench.js; done
t npm npm --version
t npmls npm ls -g --depth=0
t crypto node $J/crypto.js
t zlib node $J/zlib.js
t compile node $J/compile.js
t workers node $J/workers.js
echo "@@ total ms=$(( ($(now) - T0) / 1000000 ))"

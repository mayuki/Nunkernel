#!/bin/sh
# The browser workload of docs/guest-cpu-engine.md, the same on every emulator: pages loaded by a headless Chromium
# (br.sh), each step with its exit code, its time and what the page computed (for the screenshot: its size and digest).
#   browser-bench.sh [PAGES]                 default: this directory
B=${1:-$(dirname "$0")}
now() { date +%s%N; }
T0=$(now)
t() {
  l=$1; shift; s=$(now); timeout 900 sh $B/br.sh "$@" >/tmp/br.out 2>/tmp/br.err; rc=$?; e=$(now)
  echo "@@ $l rc=$rc ms=$(( (e - s) / 1000000 )) $(sed -n 's/.*<pre id="o">\(.*\)<\/pre>.*/\1/p' /tmp/br.out | head -c 600)"
}
t hello --dump-dom file://$B/hello.html
t js --dump-dom file://$B/js.html
t dom --dump-dom file://$B/dom.html
t canvas --dump-dom file://$B/canvas.html
s=$(now); timeout 900 sh $B/br.sh --screenshot=/tmp/shot.png --window-size=1280,2000 file://$B/dom.html >/tmp/br.out 2>/tmp/br.err; rc=$?; e=$(now)
echo "@@ shot rc=$rc ms=$(( (e - s) / 1000000 )) $(wc -c < /tmp/shot.png) $(md5sum < /tmp/shot.png | cut -c1-8)"
t js2 --dump-dom file://$B/js.html
echo "@@ total ms=$(( ($(now) - T0) / 1000000 ))"

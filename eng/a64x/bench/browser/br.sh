#!/bin/sh
# br.sh ARGS...: the headless Chromium that fetch.sh unpacked, mounted at /br, with its libraries found there
export LD_LIBRARY_PATH=/br/usr/lib/aarch64-linux-gnu:/br/usr/lib/aarch64-linux-gnu/pulseaudio:/br/usr/lib/chromium
export HOME=/tmp/brh XDG_CACHE_HOME=/tmp/brh/cache XDG_CONFIG_HOME=/tmp/brh/config
mkdir -p /tmp/brh
exec /br/usr/lib/chromium/chromium-headless-shell --no-sandbox --disable-gpu --disable-dev-shm-usage --user-data-dir=/tmp/brh/data \
  --no-first-run --disable-background-networking --disable-component-update --disable-sync --disable-breakpad "$@"

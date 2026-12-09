#!/bin/bash
# install.sh [DATA]: makes the data disk the browser benchmark runs from (default artifacts/browser-bench/data.img).
# Boots Debian on Nunkernel (this checkout, built in Release) with a new data disk, which the CLI creates from the
# kernel's template, and installs Chromium, a font and Python from Debian's archive over the guest's network. The
# root's changes stay in the disk's /data/distros/debian/, which upstream's CLI reads as well. Takes a few minutes.
# DISTRO (default debian) is the distro image, a name or a file; NUNKERNEL_OPTIONS, more options for the CLI
# (--cpu-native makes the installation a third as long).
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
data=${1:-$repo/artifacts/browser-bench/data.img}
if [ -e "$data" ]; then echo "$data exists" >&2; exit 1; fi
mkdir -p "$(dirname "$data")"
data=$(cd "$(dirname "$data")" && pwd)/$(basename "$data")
cd "$repo"
dotnet src/Nunkernel.Cli/bin/Release/net10.0/Nunkernel.Cli.dll --distro "${DISTRO:-debian}" --mem 2048 --data "$data" \
  --user root --timeout 5400 ${NUNKERNEL_OPTIONS:-} --exec 'export DEBIAN_FRONTEND=noninteractive
apt-get update && apt-get install -y --no-install-recommends chromium fonts-dejavu-core python3 &&
chromium --version && python3 --version && sync'

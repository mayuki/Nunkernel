#!/bin/sh
# Debian's headless Chromium for the guest, without installing anything in it: the packages that
# chromium-headless-shell needs beyond those of the guest's image are downloaded, checked against the archive's
# index, and unpacked into a directory to mount at /br.
#   fetch.sh INSTALLED OUT
# INSTALLED: the guest's packages, as  dpkg-query -W -f='PKG ${Package} ${Version} ${Status}\n'  prints them there.
# Needs curl, xz, dpkg-deb and python3. 150 MB to download, 520 MB unpacked (in OUT/root).
set -e
installed=$1; out=$2
here=$(dirname "$0")
mirror=${DEBIAN_MIRROR:-https://deb.debian.org/debian}
mkdir -p "$out/index" "$out/debs" "$out/root"
curl -sS -L -o "$out/index/Release" "$mirror/dists/trixie/Release"
curl -sS -L -o "$out/index/Packages.xz" "$mirror/dists/trixie/main/binary-arm64/Packages.xz"
want=$(awk '$3 == "main/binary-arm64/Packages.xz" && length($1) == 64 { print $1 }' "$out/index/Release")
echo "$want  $out/index/Packages.xz" | sha256sum -c --quiet -
python3 -I "$here/debclosure.py" "$out/index/Packages.xz" "$installed" chromium-headless-shell > "$out/index/need.txt"
while read -r name version file sha size installed_size; do
  f=$out/debs/$(basename "$file")
  [ -s "$f" ] || curl -sS -L --retry 3 -o "$f" "$mirror/$file"
  echo "$sha  $f" | sha256sum -c --quiet -
  dpkg-deb -x "$f" "$out/root"
done < "$out/index/need.txt"
echo "$(wc -l < "$out/index/need.txt") packages in $out/root"

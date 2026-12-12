#!/usr/bin/env bash
# Publishes a CLI as a single self-contained file for one RID and archives it for a release (README.md, Releases).
#
#   eng/publish-binary.sh TOOL RID VERSION [OUTPUT]
#
#   eng/publish-binary.sh rulidot linux-x64 0.1.0 artifacts/binaries
#   eng/publish-binary.sh rulic win-arm64 0.1.0 artifacts/binaries
#
# TOOL is rulidot (src/Rulidot.Cli) or rulic (src/Rulidot.Containers.Cli). Writes OUTPUT/TOOL-VERSION-RID.tar.gz
# (OUTPUT/TOOL-VERSION-RID.zip for Windows) with the executable, the licenses (LICENSE, THIRD-PARTY.md, and COPYING:
# the GPL of the kernel in it) and where the kernel's source is (SOURCE.md). OUTPUT defaults to artifacts/binaries.
set -euo pipefail

if [[ $# -lt 3 ]]; then
  echo "usage: $0 rulidot|rulic RID VERSION [OUTPUT]" >&2
  exit 2
fi
tool="$1" rid="$2" version="$3"
root="$(cd "$(dirname "$0")/.." && pwd)"
output="${4:-$root/artifacts/binaries}"

case "$tool" in
  rulidot) project="$root/src/Rulidot.Cli/Rulidot.Cli.csproj" executable="Rulidot.Cli" ;;
  rulic) project="$root/src/Rulidot.Containers.Cli/Rulidot.Containers.Cli.csproj" executable="rulic" ;;
  *) echo "unknown tool: $tool (rulidot or rulic)" >&2; exit 2 ;;
esac
suffix=""
[[ "$rid" == win-* ]] && suffix=".exe"

mkdir -p "$output"
output="$(cd "$output" && pwd)"
name="$tool-$version-$rid"
work="$output/.work/$name"
rm -rf "$work"
mkdir -p "$work/publish" "$work/$name"

# The symbols in the assemblies (DebugType=embedded), so that a stack trace of the single file has its lines
dotnet publish "$project" -c Release -r "$rid" -o "$work/publish" \
  -p:RulidotSingleFile=true -p:Version="$version" -p:DebugType=embedded

cp "$work/publish/$executable$suffix" "$work/$name/$tool$suffix"
cp "$root/LICENSE" "$root/THIRD-PARTY.md" "$root/kernel/COPYING" "$root/kernel/SOURCE.md" "$work/$name/"

cd "$work/$name"
if [[ "$rid" == win-* ]]; then
  archive="$output/$name.zip"
  rm -f "$archive"
  if command -v zip > /dev/null; then
    zip -q -9 "$archive" *
  elif command -v 7z > /dev/null; then
    7z a -tzip -mx=9 "$archive" * > /dev/null
  else
    pwsh -NoProfile -Command "Compress-Archive -Path * -DestinationPath '$archive' -CompressionLevel Optimal"
  fi
else
  archive="$output/$name.tar.gz"
  tar -czf "$archive" *
fi
cd "$root"
rm -rf "$work"
rmdir "$output/.work" 2> /dev/null || true
ls -l "$archive"

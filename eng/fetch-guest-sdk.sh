#!/usr/bin/env bash
# Fetches the latest .NET SDK for linux-arm64 (the guest's architecture) into artifacts/guest-sdk, for the guest SDK
# test (tests/Nunkernel.Test, GuestSdkTests) and for trying the SDK in the guest:
#   Nunkernel.Cli --distro debian --mem 2048 --mount artifacts/guest-sdk:/sdk:ro --exec '/sdk/dotnet --info'
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
channel="${DOTNET_CHANNEL:-10.0}"
out="$root/artifacts/guest-sdk"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

curl -fsSL "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json" -o "$tmp/releases.json"
read -r version url hash < <(python3 -I - "$tmp/releases.json" <<'PY'
import json, sys
release = json.load(open(sys.argv[1]))["releases"][0]
sdk = release["sdk"]
file = next(f for f in sdk["files"] if f["rid"] == "linux-arm64" and f["name"].endswith(".tar.gz"))
print(sdk["version"], file["url"], file["hash"])
PY
)
if [ -f "$out/.version" ] && [ "$(cat "$out/.version")" = "$version" ]; then
  echo "artifacts/guest-sdk already holds SDK $version"
  exit 0
fi
echo "downloading the .NET SDK $version for linux-arm64"
curl -fsSL "$url" -o "$tmp/sdk.tar.gz"
echo "$hash  $tmp/sdk.tar.gz" | sha512sum -c --quiet -
rm -rf "$out"
mkdir -p "$out"
tar -xzf "$tmp/sdk.tar.gz" -C "$out"
echo "$version" > "$out/.version"
echo "saved artifacts/guest-sdk (SDK $version)"

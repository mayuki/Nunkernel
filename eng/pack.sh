#!/usr/bin/env bash
# Packs Rulidot's NuGet packages (README.md, Packages) into a directory.
#
#   eng/pack.sh [OUTPUT] [MSBUILD ARGS...]
#
#   eng/pack.sh artifacts/packages -p:Version=0.1.0
#   eng/pack.sh artifacts/packages -p:Version=0.1.0 -p:RulidotToolReadyToRun=true
#
# OUTPUT defaults to artifacts/packages. The projects are packed one by one: the solution has a Windows-only project
# (src/Rulidot.Desktop.Windows) that is not packed and does not build elsewhere.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$root/artifacts/packages}"
[[ $# -gt 0 ]] && shift
mkdir -p "$output"
output="$(cd "$output" && pwd)"

projects=(
  Rulidot.Runtime
  Rulidot.Host
  Rulidot.Kernel
  Rulidot
  Rulidot.Containers
  Rulidot.Containers.DockerApi
  Rulidot.Cli
  Rulidot.Containers.Cli
)

for project in "${projects[@]}"; do
  echo "::group::pack $project" >&2
  dotnet pack "$root/src/$project/$project.csproj" -c Release -o "$output" "$@"
  echo "::endgroup::" >&2
done

ls -l "$output"

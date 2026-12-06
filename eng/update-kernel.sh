#!/usr/bin/env bash
# Updates the repository's kernel: kernel/unkernel.wasm (the upstream kernel pinned in upstream/manifest.json,
# fetched again only when its hash differs), kernel/unkernel.cil.dll (that kernel compiled to CIL by this
# checkout's Nunkernel.Runtime, for a guarded memory) and kernel/unkernel.smp.cil.dll (the same for the SMP kernel
# that the kernel file carries as a patch, which several CPUs run). Run it after bumping upstream/manifest.json, or
# when Nunkernel.Runtime has changed and the saved assemblies should be current again (the integration tests
# TheRepositorysKernelAssemblyIsCurrent and TheRepositorysSmpKernelAssemblyIsCurrent report stale ones). Commit the
# files with kernel/SOURCE.md.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
wasm="$root/kernel/unkernel.wasm"
want=$(sed -n '/"unkernel.wasm"/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$root/upstream/manifest.json")
if [[ ! -f "$wasm" ]] || [[ "$(sha256sum "$wasm" | cut -d' ' -f1)" != "$want" ]]; then
  "$root/eng/fetch-unkernel.sh" "$wasm"
fi
# On the oldest runtime the project supports (.NET 10): the assembly references the System.Private.CoreLib it is
# saved on, and one saved on a newer runtime would not load on an older one
DOTNET_ROLL_FORWARD=Major dotnet run --project "$root/src/Nunkernel.Cli" -c Release -- --kernel "$wasm" --save-assembly "$root/kernel/unkernel.cil.dll"
DOTNET_ROLL_FORWARD=Major dotnet run --project "$root/src/Nunkernel.Cli" -c Release --no-build -- --kernel "$wasm" --cpus 2 --save-assembly "$root/kernel/unkernel.smp.cil.dll"

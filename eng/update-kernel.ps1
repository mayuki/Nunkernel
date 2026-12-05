# Updates the repository's kernel: kernel/unkernel.wasm (the upstream kernel pinned in upstream/manifest.json,
# fetched again only when its hash differs) and kernel/unkernel.cil.dll (that kernel compiled to CIL by this
# checkout's Nunkernel.Runtime, for a guarded memory). Run it after bumping upstream/manifest.json, or when
# Nunkernel.Runtime has changed and the saved assembly should be current again (the integration test
# TheRepositorysKernelAssemblyIsCurrent reports a stale one). Commit both files with kernel/SOURCE.md.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$wasm = Join-Path $root 'kernel/unkernel.wasm'
$manifest = Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json
$want = $manifest.artifacts.'unkernel.wasm'.sha256
if (-not (Test-Path $wasm) -or (Get-FileHash $wasm -Algorithm SHA256).Hash.ToLowerInvariant() -ne $want) {
    & (Join-Path $PSScriptRoot 'fetch-unkernel.ps1') $wasm
}
# On the oldest runtime the project supports (.NET 10): the assembly references the System.Private.CoreLib it is
# saved on, and one saved on a newer runtime would not load on an older one
$env:DOTNET_ROLL_FORWARD = 'Major'
try {
    dotnet run --project (Join-Path $root 'src/Nunkernel.Cli') -c Release -- --kernel $wasm --save-assembly (Join-Path $root 'kernel/unkernel.cil.dll')
    if ($LASTEXITCODE -ne 0) { throw "saving the kernel assembly failed ($LASTEXITCODE)" }
}
finally {
    Remove-Item Env:DOTNET_ROLL_FORWARD
}

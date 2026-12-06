# Saves kernel/unkernel.cil.dll again: the repository's kernel (kernel/unkernel.wasm, built by eng/build-kernel.sh)
# compiled to CIL by this checkout's Nunkernel.Runtime, for a guarded memory. Run it after eng/build-kernel.sh, or
# when Nunkernel.Runtime has changed and the saved assembly should be current again (the integration test
# TheRepositorysKernelAssemblyIsCurrent reports a stale one). It refuses a kernel file that is not the one
# upstream/manifest.json names (kernel.sha256). Commit kernel/ and upstream/manifest.json together.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$wasm = Join-Path $root 'kernel/unkernel.wasm'
$manifest = Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json
$want = $manifest.kernel.sha256
$have = (Get-FileHash $wasm -Algorithm SHA256).Hash.ToLowerInvariant()
if ($have -ne $want) {
    throw "kernel/unkernel.wasm ($have) is not the kernel upstream/manifest.json names ($want): build it with eng/build-kernel.sh (on Linux), which records its hash, or restore the file"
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

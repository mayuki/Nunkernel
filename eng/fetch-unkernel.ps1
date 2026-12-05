# Fetches the prebuilt upstream unkernel kernel (dist/unkernel.wasm of the npm package pinned in
# upstream/manifest.json) and verifies it. Usage: eng/fetch-unkernel.ps1 [DEST] (default: kernel/unkernel.wasm).
# The repository already carries it; this is for updating it (eng/update-kernel.ps1) or checking it.
param([string]$Destination)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) { $Destination = Join-Path $root 'kernel/unkernel.wasm' }
$manifest = Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $tgz = Join-Path $tmp 'unkernel.tgz'
    Write-Host "downloading $($manifest.tarball.url)"
    Invoke-WebRequest -Uri $manifest.tarball.url -OutFile $tgz
    if ((Get-FileHash $tgz -Algorithm SHA256).Hash.ToLowerInvariant() -ne $manifest.tarball.sha256) { throw 'tarball hash mismatch' }
    tar -xzf $tgz -C $tmp package/dist/unkernel.wasm
    $wasm = Join-Path $tmp 'package/dist/unkernel.wasm'
    if ((Get-FileHash $wasm -Algorithm SHA256).Hash.ToLowerInvariant() -ne $manifest.artifacts.'unkernel.wasm'.sha256) { throw 'unkernel.wasm hash mismatch' }
    Copy-Item $wasm $Destination -Force
    Write-Host "saved $Destination"
}
finally {
    Remove-Item -Recurse -Force $tmp
}

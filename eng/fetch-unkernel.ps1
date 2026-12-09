# Fetches the upstream release's kernel bundle (dist/unkernel.wasm of the npm package pinned in
# upstream/manifest.json, release) and verifies it. Usage: eng/fetch-unkernel.ps1 [DEST] (default:
# artifacts/upstream/unkernel.wasm). This is upstream's own kernel, not the repository's (kernel/unkernel.wasm, built
# by eng/build-kernel.sh, which takes the base initramfs, the command line and the data disk template from this
# file); --kernel runs it for a comparison.
param([string]$Destination)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) { $Destination = Join-Path $root 'artifacts/upstream/unkernel.wasm' }
$release = (Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json).release
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $tgz = Join-Path $tmp 'unkernel.tgz'
    Write-Host "downloading $($release.tarball.url)"
    Invoke-WebRequest -Uri $release.tarball.url -OutFile $tgz
    if ((Get-FileHash $tgz -Algorithm SHA256).Hash.ToLowerInvariant() -ne $release.tarball.sha256) { throw 'tarball hash mismatch' }
    $path = $release.bundle.pathInTarball
    tar -xzf $tgz -C $tmp $path
    $wasm = Join-Path $tmp $path
    if ((Get-FileHash $wasm -Algorithm SHA256).Hash.ToLowerInvariant() -ne $release.bundle.sha256) { throw 'unkernel.wasm hash mismatch' }
    Copy-Item $wasm $Destination -Force
    Write-Host "saved $Destination"
}
finally {
    Remove-Item -Recurse -Force $tmp
}

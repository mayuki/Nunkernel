# Fetches the prebuilt upstream unkernel kernel (dist/unkernel.wasm of the npm package) into artifacts/.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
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
    Copy-Item $wasm (Join-Path $artifacts 'unkernel.wasm') -Force
    Write-Host 'saved artifacts/unkernel.wasm'
}
finally {
    Remove-Item -Recurse -Force $tmp
}

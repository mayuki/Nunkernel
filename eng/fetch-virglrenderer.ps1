# Fetches the native libraries guest GL needs on Windows (virglrenderer, libepoxy and winpthreads: the MSYS2 packages
# pinned in eng/virglrenderer.txt) into artifacts/virglrenderer/RID, where the virtio-gpu device looks for them
# (Nunkernel.Cli --gl, the desktop app). Each package is checked against its SHA-256; its licence is kept beside its
# DLL. Usage: eng/fetch-virglrenderer.ps1 [RID...] (default: win-x64 and win-arm64; the process picks its own).
param([string[]]$Rids = @('win-x64', 'win-arm64'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
# Windows' own tar (bsdtar), which reads zstd
$tar = Join-Path $env:SystemRoot 'System32/tar.exe'
if (-not (Test-Path $tar)) { $tar = 'tar' }
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    foreach ($line in Get-Content (Join-Path $PSScriptRoot 'virglrenderer.txt')) {
        if ($line -match '^\s*(#|$)') { continue }
        $rid, $environment, $file, $sha256, $dll = $line -split '\s+'
        if ($Rids -notcontains $rid) { continue }
        $out = Join-Path $root "artifacts/virglrenderer/$rid"
        New-Item -ItemType Directory -Force -Path $out | Out-Null
        $package = Join-Path $tmp $file
        Write-Host "downloading $file"
        Invoke-WebRequest -Uri "https://mirror.msys2.org/mingw/$environment/$file" -OutFile $package
        if ((Get-FileHash $package -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sha256) { throw "$file hash mismatch" }
        $extracted = Join-Path $tmp "$rid-$dll"
        New-Item -ItemType Directory -Path $extracted | Out-Null
        & $tar -xf $package -C $extracted "$environment/bin/$dll" "$environment/share/licenses"
        if ($LASTEXITCODE -ne 0) { throw "cannot extract $file (a tar that reads zstd is needed)" }
        Copy-Item (Join-Path $extracted "$environment/bin/$dll") $out -Force
        Copy-Item (Join-Path $extracted "$environment/share/licenses") $out -Recurse -Force
        Write-Host "saved $(Join-Path $out $dll)"
    }
}
finally {
    Remove-Item -Recurse -Force $tmp
}

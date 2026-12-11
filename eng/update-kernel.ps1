# Saves kernel/unkernel.cil.dll and kernel/unkernel.smp.cil.dll again: the repository's kernel (kernel/unkernel.wasm,
# built by eng/build-kernel.sh) and the SMP kernel that file carries as a patch, which several CPUs run, each
# compiled to CIL by this checkout's Nunkernel.Runtime, for a guarded memory, and with the kernel's CPU for guest
# code (kernel/cpu, as this checkout builds it) put into the same assembly: the kernel and its CPU are one file.
# Run it after eng/build-kernel.sh, or when Nunkernel.Runtime or kernel/cpu has changed and the saved assemblies
# should be current again (the integration tests TheRepositorysKernelAssemblyIsCurrent,
# TheRepositorysSmpKernelAssemblyIsCurrent and TheRepositorysKernelAssembliesHoldTheKernelsCpu report stale ones). It refuses
# a kernel file that is not the one upstream/manifest.json names (kernel.sha256). Commit kernel/ and
# upstream/manifest.json together.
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
    dotnet run --project (Join-Path $root 'src/Nunkernel.Cli') -c Release -- --kernel $wasm --save-assembly (Join-Path $root 'kernel/unkernel.cil.dll') --cpu-in-assembly
    if ($LASTEXITCODE -ne 0) { throw "saving the kernel assembly failed ($LASTEXITCODE)" }
    dotnet run --project (Join-Path $root 'src/Nunkernel.Cli') -c Release --no-build -- --kernel $wasm --cpus 2 --save-assembly (Join-Path $root 'kernel/unkernel.smp.cil.dll') --cpu-in-assembly
    if ($LASTEXITCODE -ne 0) { throw "saving the SMP kernel's assembly failed ($LASTEXITCODE)" }
    # The kernel's CPU for guest code (kernel/cpu, as the build above laid it beside the application) into each:
    # the kernel and its CPU are one file (ILRepack, a tool of the build alone: .config/dotnet-tools.json)
    $bin = Join-Path $root 'src/Nunkernel.Cli/bin/Release/net10.0'
    $last = (dotnet --list-runtimes | Where-Object { $_ -like 'Microsoft.NETCore.App *' } | Select-Object -Last 1) -split ' '
    $runtime = Join-Path $last[2].Trim('[', ']') $last[1]
    Push-Location $root
    try {
        dotnet tool restore
        foreach ($assembly in 'kernel/unkernel.cil.dll', 'kernel/unkernel.smp.cil.dll') {
            $path = Join-Path $root $assembly
            dotnet tool run ilrepack "/out:$path.one" "/lib:$runtime" "/lib:$bin" $path (Join-Path $bin 'Nunkernel.Kernel.Cpu.dll') | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "putting the kernel's CPU into $assembly failed ($LASTEXITCODE)" }
            Move-Item -Force "$path.one" $path
        }
    }
    finally { Pop-Location }
}
finally {
    Remove-Item Env:DOTNET_ROLL_FORWARD
}

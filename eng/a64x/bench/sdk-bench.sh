#!/bin/sh
# The .NET SDK workload of docs/guest-cpu-engine.md, the same on every emulator: each step prints its time.
#   sdk-bench.sh [DOTNET_ROOT [WORKDIR]]     defaults: /sdk (a linux-arm64 SDK) and /tmp/w (best a tmpfs; it is
#                                            removed and made again)
D=${1:-/sdk}
W=${2:-/tmp/w}
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=0 DOTNET_CLI_HOME=$W/home HOME=$W/home
export DOTNET_ROOT=$D PATH=$D:$PATH
unset XDG_RUNTIME_DIR   # a login session's directory is not there in a chroot, and NuGet's named mutex wants it
rm -rf $W; mkdir -p $W/home $W/c; cd $W
V=$(ls $D/sdk | head -1)
R=$(ls $D/packs/Microsoft.NETCore.App.Ref | head -1)
REF=$D/packs/Microsoft.NETCore.App.Ref/$R/ref/net10.0
RT=$(ls $D/shared/Microsoft.NETCore.App | head -1)
now() { date +%s%N; }
T0=$(now)
t() {
  l=$1; shift; s=$(now); "$@" >$W/out.log 2>&1; rc=$?; e=$(now)
  echo "@@ $l rc=$rc ms=$(( (e - s) / 1000000 ))"
  [ $rc -ne 0 ] && { head -12 $W/out.log; echo ...; tail -4 $W/out.log; }
}
cat > c/hello.cs <<'CS'
using System;
using System.Linq;
class P { static void Main(string[] a) { var xs = Enumerable.Range(1, 1000).Select(x => (long)x * x).Where(x => x % 3 == 0).ToArray(); Console.WriteLine($"hello {xs.Sum()} {string.Join(",", xs.Take(3))}"); } }
CS
cat > c/hello.runtimeconfig.json <<JSON
{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"$RT"}}}
JSON
t true /bin/true
t version dotnet --version
for i in 1 2 3; do
  t csc$i dotnet exec $D/sdk/$V/Roslyn/bincore/csc.dll -nologo -out:c/hello.dll -r:$REF/System.Runtime.dll -r:$REF/System.Console.dll -r:$REF/System.Linq.dll c/hello.cs
done
t hello dotnet exec --runtimeconfig c/hello.runtimeconfig.json c/hello.dll
t hello2 dotnet exec --runtimeconfig c/hello.runtimeconfig.json c/hello.dll
t new dotnet new console -o app --no-restore
t restore dotnet restore app --disable-build-servers
t build dotnet build app --no-restore --disable-build-servers
t rebuild dotnet build app --no-restore --no-incremental --disable-build-servers
t app dotnet app/bin/Debug/net10.0/app.dll
echo "@@ total ms=$(( ($(now) - T0) / 1000000 ))"

#!/usr/bin/env bash
# Rebuilds OniFramework.Library/harmony3/OniFramework.Harmony3.dll
# from the pinned Lib.Harmony 3.0.0-rc.4 nupkg. Harmony 3 is bundled RENAMED because the game loads
# its own 0Harmony 2.4.2.0 first and an assembly with the same simple name would bind to it.
# Steps: download the nupkg, check its md5, take lib/net48/0Harmony.dll (the game's 2.4.2 is the
# net48 build too), set the assembly and module name to OniFramework.Harmony3 with Cecil, check the
# output md5. A version change changes all three md5s together.
# Program.cs also patches MethodBodyGenerator.Generate so on Mono a body
# with exception handlers uses DynamicMethodDefinition.Generate() like Harmony 2.4.2 (see Program.cs header).
# OUT_MD5 is the patched dll; the unpatched rename was f000a735.
set -euo pipefail
VER=3.0.0-rc.4
NUPKG_MD5=5208e556878c2ef0398c25bc44e42939
NET48_MD5=a45a99cf18a205c2bfc48496ce20d803
OUT_MD5=07d86587d0751950c84be9de201ab22e
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
curl -sSLo "$work/h.nupkg" "https://api.nuget.org/v3-flatcontainer/lib.harmony/$VER/lib.harmony.$VER.nupkg"
echo "$NUPKG_MD5  $work/h.nupkg" | md5sum -c --quiet
mkdir "$work/x" && (cd "$work/x" && unzip -q ../h.nupkg lib/net48/0Harmony.dll LICENSE)
echo "$NET48_MD5  $work/x/lib/net48/0Harmony.dll" | md5sum -c --quiet
# Built from a copy: the repo Directory.Build.props sets EnableDefaultCompileItems=false (CS5001 in place).
mkdir "$work/src" && cp "$here/Program.cs" "$here/rename.csproj" "$work/src/"
dotnet build "$work/src/rename.csproj" -c Release -v q -nologo -o "$work/tool" >/dev/null
dotnet "$work/tool/rename.dll" "$work/x/lib/net48/0Harmony.dll" "$work/OniFramework.Harmony3.dll" OniFramework.Harmony3
echo "$OUT_MD5  $work/OniFramework.Harmony3.dll" | md5sum -c --quiet
cp "$work/OniFramework.Harmony3.dll" "$repo/OniFramework.Library/harmony3/"
cp "$work/x/LICENSE" "$repo/OniFramework.Library/harmony3/LICENSE.Harmony"
echo "OniFramework.Harmony3.dll $VER md5 $OUT_MD5"

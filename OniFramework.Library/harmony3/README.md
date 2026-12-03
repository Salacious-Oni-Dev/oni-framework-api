# OniFramework.Harmony3.dll

Harmony 3.0.0-rc.4 (Lib.Harmony, (c) 2017 Andreas Pardeike, MIT, see LICENSE.Harmony), the net48
build, with its assembly renamed from `0Harmony` to `OniFramework.Harmony3` and one IL fix (below).
It is the patch table's engine. The game's own 0Harmony 2.4.2.0
stays loaded and keeps serving every Harmony 2 mod; both engines share Harmony's patch state
(HarmonySharedState, internal version 102), so a method patched by both runs both sets of patches.

ONE FIX: rc.4 MethodBodyGenerator.Generate sends any replacement whose body has exception
handlers (every finalizer) to a Cecil-generated in-memory assembly. An exception unwinding through that frame
on Unity Mono hangs Unity's stack-trace parser (ExtractLineAndPath).
On Mono the fix routes those bodies to DynamicMethodDefinition.Generate(), as Harmony 2.4.2 does for every body;
details in tools/harmony3-rename/Program.cs.

Pinned: nupkg md5 5208e556, net48 0Harmony.dll md5 a45a99cf, this file md5 07d86587 (unpatched rename: f000a735).
Rebuild with tools/harmony3-rename/rename.sh; it checks all three.
Mods never reference this assembly: they keep the game's HarmonyLib attributes and call PatchTable.

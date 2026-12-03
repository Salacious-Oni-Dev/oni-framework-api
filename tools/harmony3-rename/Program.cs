// usage: rename <in.dll> <out.dll> <NewSimpleName>
// Renames the assembly, then applies ONE IL fix to HarmonyLib.MethodBodyGenerator.Generate. Harmony 3.0.0-rc.4
// sends every replacement whose body has exception handlers (every finalizer) to GenerateAssembly ->
// DMDCecilGenerator: a real method in an in-memory assembly "DMDASM.<hash>.Cecil". When an exception unwinds
// through that frame on Unity Mono, Unity's stack-trace parser (ExtractLineAndPath) spins forever.
// Harmony 2.4.2 (the game's 0Harmony) always calls DynamicMethodDefinition.Generate(), whose rule (the same
// code in rc.4) gives a DynamicMethod on Unity Mono.
// The fix: on Mono, a body with handlers no longer forces GenerateAssembly. Before:
//     ldloc.0; get_ExceptionHandlers; get_Count; brtrue ASM
// After:
//     ldloc.0; get_ExceptionHandlers; get_Count; brfalse NEXT; call AccessTools.get_IsMonoRuntime; brfalse ASM; NEXT: ...
// Every other route (DMDType switch, calli rule, non-Mono runtimes) is unchanged. The sequence must match exactly once.
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
var a = AssemblyDefinition.ReadAssembly(args[0]);
a.Name.Name = args[2];
a.MainModule.Name = args[2] + ".dll";
a.Name.PublicKey = Array.Empty<byte>(); a.Name.HasPublicKey = false;

var mbg = a.MainModule.GetType("HarmonyLib.MethodBodyGenerator") ?? throw new Exception("MethodBodyGenerator not found");
var gen = mbg.Methods.Single(m => m.Name == "Generate");
var isMono = a.MainModule.GetType("HarmonyLib.AccessTools").Methods.Single(m => m.Name == "get_IsMonoRuntime");
gen.Body.SimplifyMacros();
var ins = gen.Body.Instructions;
var hits = Enumerable.Range(0, ins.Count - 4).Where(i =>
    ins[i].OpCode == OpCodes.Ldloc && ins[i].Operand is VariableDefinition { Index: 0 } &&
    ins[i + 1].Operand is MethodReference { Name: "get_ExceptionHandlers" } &&
    ins[i + 2].Operand is MethodReference { Name: "get_Count" } &&
    ins[i + 3].OpCode == OpCodes.Brtrue).ToList();
if (hits.Count != 1) throw new Exception($"handler check matched {hits.Count} times, expected 1");
var br = ins[hits[0] + 3];
var asm = (Instruction)br.Operand;
var next = ins[hits[0] + 4];
var il = gen.Body.GetILProcessor();
br.OpCode = OpCodes.Brfalse; br.Operand = next;
var call = il.Create(OpCodes.Call, isMono);
il.InsertAfter(br, call);
il.InsertAfter(call, il.Create(OpCodes.Brfalse, asm));
gen.Body.OptimizeMacros();

a.Write(args[1]);
Console.WriteLine($"{a.Name.FullName}; MethodBodyGenerator.Generate: Mono + handlers -> DynamicMethodDefinition.Generate()");

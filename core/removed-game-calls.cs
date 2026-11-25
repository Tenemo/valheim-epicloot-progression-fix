using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mono.Cecil;

namespace EpicLootProgressionFix
{
    // A mod built against an older game can call a game member this game no longer has, and its method then throws whenever
    // it runs. A workaround applies while the mod's method still makes that call, whatever the mod's version, by giving
    // every caller of that method a replacement instead.
    internal static class RemovedGameCalls
    {
        private static readonly Dictionary<MethodBase, MethodInfo> Replacements = new Dictionary<MethodBase, MethodInfo>();

        // Whether the named method in the mod's assembly calls a member that matches.
        internal static bool Calls(Assembly assembly, string type, string method, Func<MethodReference, bool> call)
        {
            using (var definition = AssemblyDefinition.ReadAssembly(assembly.Location))
            {
                var body = definition.MainModule.GetType(type)?.Methods.FirstOrDefault(candidate => candidate.Name == method && candidate.HasBody)?.Body;
                return body != null && body.Instructions.Any(instruction => instruction.Operand is MethodReference reference && call(reference));
            }
        }

        // Patches every method in the mod's assembly that calls the broken method to call the replacement instead.
        internal static int Replace(IntegrationPatches patches, MethodInfo broken, MethodInfo replacement)
        {
            var module = broken.Module;
            var callers = new List<MethodBase>();
            using (var definition = AssemblyDefinition.ReadAssembly(broken.DeclaringType.Assembly.Location))
                foreach (var type in definition.MainModule.GetTypes())
                    foreach (var method in type.Methods)
                        if (method.HasBody && method.Body.Instructions.Any(instruction => instruction.Operand is MethodReference reference &&
                            reference.MetadataToken.ToInt32() == broken.MetadataToken))
                            callers.Add(module.ResolveMethod(method.MetadataToken.ToInt32()));
            if (callers.Count == 0) throw new MissingMethodException(broken.DeclaringType.Name + "." + broken.Name + " has no callers to repair.");
            Replacements[broken] = replacement;
            foreach (var caller in callers) patches.Patch(caller, transpiler: new HarmonyMethod(typeof(RemovedGameCalls), nameof(CallReplacement)));
            return callers.Count;
        }

        private static IEnumerable<CodeInstruction> CallReplacement(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>();
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                code.Add(instruction);
                if (!(instruction.operand is MethodInfo called) || !Replacements.TryGetValue(called, out var replacement)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
                // A replacement that can't name the mod's private return type returns it as an object.
                if (replacement.ReturnType != called.ReturnType) code.Add(new CodeInstruction(OpCodes.Castclass, called.ReturnType));
                replaced++;
            }
            if (replaced == 0) throw new InvalidOperationException(__originalMethod.DeclaringType.Name + "." + __originalMethod.Name + " no longer calls the method it repairs.");
            return code;
        }
    }
}

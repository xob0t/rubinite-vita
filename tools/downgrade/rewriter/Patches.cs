using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Game methods that call RubCompat rules: the frame methods timed (RUB_PROF), Resources loads timed.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // Under the build switch RUB_PROF=1 (common.BUILD_SWITCHES, a code switch), every FrameEvent (the game's play
    // objects' return a bool, which stays on the stack under Exit's call) and every void Update,
    // LateUpdate and FixedUpdate of the game's classes runs between RubCompat Prof.Enter and Prof.Exit (its
    // id, "Class.Method" name, the start): the start goes in a new local, and the Exit call goes before each ret,
    // where branches to the ret now land (BeforeRets; compat/Prof.cs). Off, nothing changes.
    static readonly HashSet<string> ProfiledMethods = new HashSet<string>
    {
        "FrameEvent", "Update", "LateUpdate", "FixedUpdate",
        // memperf: what Rubinite's frame runs through below its few Updates (GamePlayCore.Update -> PlayerCore.Process,
        // LevelManager.Process, the bosses' behaviour trees' Process; FrameCallbackHub's Hub*Update), so a RUB_PROF
        // report says which part of the console's Update phase is whose.
        "Process", "Process_LateUpdate", "HubUpdate", "HubLateUpdate", "HubFixedUpdate",
    };

    static int profiledCount;

    static int ProfileFrameMethods(ModuleDefinition module)
    {
        MethodReference enter = CompatMethod(module, "Prof", "Enter");
        MethodReference exit = CompatMethod(module, "Prof", "Exit");
        int count = 0;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods)
            {
                // A coroutine's step: its iterator's MoveNext (the class the compiler makes, <Name>d__N, nested in the
                // game's), named as Type.Name(); what Unity's coroutine step (Update.ScriptRunDelayedDynamicFrameRate,
                // compat/Phases.cs) spends its time on. The value MoveNext returns stays on the stack under Exit's call.
                bool coroutine = method.Name == "MoveNext" && type.IsNested && type.Name.StartsWith("<") &&
                                 type.Interfaces.Any(i => i.InterfaceType.FullName == "System.Collections.IEnumerator");
                if (!method.HasBody || method.IsStatic || (method.Parameters.Count != 0 && !ProfiledMethods.Contains(method.Name)) ||
                    !(coroutine || ProfiledMethods.Contains(method.Name) && (method.ReturnType.FullName == "System.Void" || method.Name == "FrameEvent")))
                    continue;
                var start = new VariableDefinition(module.TypeSystem.Int64);
                method.Body.Variables.Add(start);
                method.Body.InitLocals = true;
                string name = coroutine ? type.DeclaringType.Name + "." + type.Name.Substring(1, type.Name.IndexOf('>') - 1) + "()"
                                        : type.Name + "." + method.Name;
                int id = profiledCount++;  // Prof's index for it, over every assembly the rewriter writes
                BeforeRets(method, () => new[]
                {
                    Instruction.Create(OpCodes.Ldc_I4, id),
                    Instruction.Create(OpCodes.Ldstr, name),
                    Instruction.Create(OpCodes.Ldloc, start),
                    Instruction.Create(OpCodes.Call, exit),
                });
                Prepend(method, Instruction.Create(OpCodes.Call, enter), Instruction.Create(OpCodes.Stloc, start));
                count++;
            }
        return count;
    }

    // Every Resources.Load and Resources.LoadAll call in the game's code goes to RubCompat LoadTimer's method of the
    // same name and parameters (generic ones with the same type argument), which times it (compat/LoadTimer.cs).
    static int RouteResourceLoads(ModuleDefinition module)
    {
        TypeDefinition timer = compat["RubCompat.LoadTimer"];
        int count = 0;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction call in method.Body.Instructions)
                {
                    var called = call.Operand as MethodReference;
                    if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) || called == null ||
                        called.DeclaringType.FullName != "UnityEngine.Resources" || (called.Name != "Load" && called.Name != "LoadAll"))
                        continue;
                    var generic = called as GenericInstanceMethod;
                    MethodReference element = generic != null ? generic.ElementMethod : called;
                    MethodDefinition target = timer.Methods.FirstOrDefault(m =>
                        m.Name == element.Name && m.Parameters.Count == element.Parameters.Count &&
                        m.HasGenericParameters == element.HasGenericParameters &&
                        m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(element.Parameters.Select(p => p.ParameterType.FullName)));
                    if (target == null) continue;
                    MethodReference replacement = module.ImportReference(target);
                    if (generic != null)
                    {
                        var instance = new GenericInstanceMethod(replacement);
                        foreach (TypeReference argument in generic.GenericArguments) instance.GenericArguments.Add(argument);
                        replacement = instance;
                    }
                    call.OpCode = OpCodes.Call;
                    call.Operand = replacement;
                    count++;
                }
        return count;
    }
}

using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The fights' frame under fight load on the PS Vita, round 4 (perf4; docs/performance.md, "Round 4"). Each pass only
// routes the game's code to RubCompat (compat/FrameCosts.cs, compat/Perf4.cs), whose flags decide.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // The game counts a few short windows in physics steps (0.016 s each at the levels' fixed step): the perfect dodge
    // (DashAction's perfectDashFrameCount, PlayerCore.CheckHurtPerfectDodgeTime's 4 WaitForFixedUpdate, BeastThrowRock's
    // hitPlayerFrame, AimingAction's aimingExitFrameCount), the grab counters (GrabProjectile's checkingFrame,
    // GrabAttackCollider's 4 WaitForFixedUpdate), PerfectDodgeAction's 20 steering steps, AimingAction's enter count and
    // HighSpeedTrigger's frame counter. With a longer step (-rub-fixed-step auto|<hz>) each would last longer in game
    // time. Their "+1 a step" becomes "+RubCompat.FrameCosts.StepTicks()": the step's length in 0.016 s units, carried
    // over between steps (1 at the game's step, so nothing changes unless the step does).
    static readonly string[][] StepCounters =
    {
        new[] { "DashAction", "FixedUpdate", "perfectDashFrameCount" },
        new[] { "AimingAction", "FixedUpdate", "aimingExitFrameCount" },
        new[] { "AimingAction", "FixedUpdate", "aimingEnterFrameCount" },
        new[] { "BeastThrowRock", "FixedUpdate", "hitPlayerFrame" },
        new[] { "GrabProjectile", "FixedUpdate", "checkingFrame" },
        new[] { "HighSpeedTrigger", "FixedUpdate", "frameCounter" },
        new[] { "PerfectDodgeAction", "FixedProcess", "frameCounter" },
    };

    // iterators whose loop counter counts WaitForFixedUpdate steps: (declaring type, iterator method name)
    static readonly string[][] StepLoops =
    {
        new[] { "PlayerCore", "CheckHurtPerfectDodgeTime" },
        new[] { "GrabAttackCollider", null },
    };

    static int ScaleStepCounters(ModuleDefinition module)
    {
        MethodReference ticks = null;
        int count = 0;
        foreach (string[] c in StepCounters)
        {
            TypeDefinition type = module.GetType(c[0]);
            if (type == null) continue;
            MethodDefinition method = type.Methods.FirstOrDefault(m => m.Name == c[1] && !m.HasParameters && m.HasBody);
            if (method == null) continue;
            int n = ReplaceIncrements(method, f => f.Name == c[2], ref ticks, module);
            Count("step counter " + c[0] + "." + c[2], n);
            count += n;
        }
        foreach (string[] l in StepLoops)
        {
            TypeDefinition type = module.GetType(l[0]);
            if (type == null) continue;
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                // compiler-made iterator: <Name>d__N with MoveNext
                if (!nested.Name.StartsWith("<") || !nested.Name.Contains(">d__")) continue;
                if (l[1] != null && !nested.Name.StartsWith("<" + l[1] + ">")) continue;
                MethodDefinition move = nested.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.HasBody);
                if (move == null) continue;
                bool waitsForSteps = move.Body.Instructions.Any(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference &&
                                                                     ((MethodReference)i.Operand).DeclaringType.FullName == "UnityEngine.WaitForFixedUpdate");
                if (!waitsForSteps) continue;
                // the loop counter: a hoisted local named <i>5__N
                int n = ReplaceIncrements(move, f => f.Name.StartsWith("<i>5__"), ref ticks, module);
                Count("step loop " + l[0] + "." + nested.Name, n);
                count += n;
            }
        }
        return count;
    }

    // "ldc.i4.1; add; stfld <int field>" (the field's ++) with a field the filter takes: the 1 becomes StepTicks()
    static int ReplaceIncrements(MethodDefinition method, System.Func<FieldReference, bool> take, ref MethodReference ticks, ModuleDefinition module)
    {
        int n = 0;
        var ins = method.Body.Instructions;
        for (int i = 0; i + 2 < ins.Count; i++)
        {
            Instruction one = ins[i];
            if (one.OpCode != OpCodes.Ldc_I4_1 || ins[i + 1].OpCode != OpCodes.Add) continue;
            Instruction store = ins[i + 2];
            // "x++" on a field can also keep the value with a dup before the stfld
            if (store.OpCode == OpCodes.Dup && i + 3 < ins.Count) store = ins[i + 3];
            var field = store.Operand as FieldReference;
            if (store.OpCode != OpCodes.Stfld || field == null || field.FieldType.FullName != "System.Int32" || !take(field)) continue;
            one.OpCode = OpCodes.Call;
            one.Operand = ticks ?? (ticks = CompatMethod(module, "FrameCosts", "StepTicks"));
            n++;
        }
        return n;
    }

    // The game's own Switch cuts that IsSwitchRuntime (false) compiled out of the PC build, put back behind RubCompat
    // flags (compat/Perf4.cs, class SwitchCuts; all off unless given):
    //   SwitchFocusBarThrottle.Attach(item, ring) returns null on PC: it becomes "if (SwitchCuts.FocusThrottle()) add a
    //   SwitchFocusBarThrottle to item's GameObject with item and ring set, and return it" (the rest of the class, its
    //   LateUpdate, TakeOver and Evaluate, is intact).
    //   SwitchAnimatorIdleSleep.LateUpdate and PlagueRootMaskCameraThrottle.LateUpdate are empty on PC: they call
    //   SwitchCuts.IdleSleep / MaskThrottle with the component's own fields.
    static int RestoreSwitchCuts(ModuleDefinition module)
    {
        int count = 0;
        TypeDefinition throttle = module.GetType("SwitchFocusBarThrottle");
        MethodDefinition attach = throttle == null ? null : throttle.Methods.FirstOrDefault(m => m.Name == "Attach" && m.IsStatic && m.Parameters.Count == 2);
        MethodReference getGameObject = FindCalled(module, "UnityEngine.GameObject UnityEngine.Component::get_gameObject()");
        // GameObject.AddComponent<SwitchFocusBarThrottle>(), made from any AddComponent<T>() the game calls
        MethodReference addComponent = null;
        MethodReference anyAdd = FindCalledGeneric(module, "UnityEngine.GameObject", "AddComponent");
        if (anyAdd != null && throttle != null)
        {
            var made = new GenericInstanceMethod(((GenericInstanceMethod)anyAdd).ElementMethod);
            made.GenericArguments.Add(throttle);
            addComponent = made;
        }
        if (attach != null && getGameObject != null && addComponent != null)
        {
            FieldDefinition item = throttle.Fields.Single(f => f.Name == "item"), ring = throttle.Fields.Single(f => f.Name == "ring");
            Instruction add = Instruction.Create(OpCodes.Ldarg_0);
            NewBody(attach,
                Instruction.Create(OpCodes.Call, CompatMethod(module, "SwitchCuts", "FocusThrottle")),
                Instruction.Create(OpCodes.Brtrue, add),
                Instruction.Create(OpCodes.Ldnull),
                Instruction.Create(OpCodes.Ret),
                add,
                Instruction.Create(OpCodes.Callvirt, getGameObject),
                Instruction.Create(OpCodes.Callvirt, addComponent),
                Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Stfld, item),
                Instruction.Create(OpCodes.Dup),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Stfld, ring),
                Instruction.Create(OpCodes.Ret));
            Count("switch cut SwitchFocusBarThrottle.Attach", 1);
            count++;
        }
        else if (throttle != null)
            Count("switch cut SwitchFocusBarThrottle.Attach NOT FOUND (attach " + (attach != null) + ", get_gameObject " + (getGameObject != null) +
                  ", AddComponent<T> " + (addComponent != null) + ")", 0);

        TypeDefinition sleep = module.GetType("SwitchAnimatorIdleSleep");
        MethodDefinition sleepLate = sleep == null ? null : sleep.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && !m.HasParameters && m.HasBody);
        if (sleepLate != null)
        {
            System.Func<string, FieldDefinition> F = n => sleep.Fields.Single(f => f.Name == n);
            NewBody(sleepLate,
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, F("animator")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, F("idleHash")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, F("layer")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, F("enabledFrame")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, F("holdAwake")),
                Instruction.Create(OpCodes.Ldsfld, F("globalEnabled")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, F("sleeping")),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "SwitchCuts", "IdleSleep")),
                Instruction.Create(OpCodes.Ret));
            Count("switch cut SwitchAnimatorIdleSleep.LateUpdate", 1);
            count++;
        }

        TypeDefinition masks = module.GetType("PlagueRootMaskCameraThrottle");
        MethodDefinition masksLate = masks == null ? null : masks.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && !m.HasParameters && m.HasBody);
        if (masksLate != null)
        {
            NewBody(masksLate,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, masks.Fields.Single(f => f.Name == "maskCameras")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, masks.Fields.Single(f => f.Name == "switchUpdateInterval")),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "SwitchCuts", "MaskThrottle")),
                Instruction.Create(OpCodes.Ret));
            Count("switch cut PlagueRootMaskCameraThrottle.LateUpdate", 1);
            count++;
        }
        return count;
    }

    // Combustion_Debuff's ParticleSystem.isPlaying / particleCount (its Clear() runs every frame nobody burns) go through
    // RubCompat.Perf4.BurnPlaying / BurnCount (-rub-burn-idle): no particle job sync while the particle's object is off.
    static int RouteBurnParticles(ModuleDefinition module)
    {
        TypeDefinition burn = module.GetType("Combustion_Debuff");
        if (burn == null) return 0;
        Count("type Combustion_Debuff", 1);
        MethodReference playing = null, count = null;
        int n = 0;
        foreach (MethodDefinition method in burn.Methods.Where(m => m.HasBody))
            foreach (Instruction i in method.Body.Instructions)
            {
                var called = i.Operand as MethodReference;
                if (called == null || (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) || called.DeclaringType.FullName != "UnityEngine.ParticleSystem") continue;
                if (called.Name == "get_isPlaying")
                {
                    i.OpCode = OpCodes.Call;
                    i.Operand = playing ?? (playing = CompatMethod(module, "Perf4", "BurnPlaying"));
                    n++;
                }
                else if (called.Name == "get_particleCount")
                {
                    i.OpCode = OpCodes.Call;
                    i.Operand = count ?? (count = CompatMethod(module, "Perf4", "BurnCount"));
                    n++;
                }
            }
        return n;
    }

    // ObjectPooler.Init(string) builds every pool at once (275-739 objects a level): its loop bound pool.maximumCount goes
    // through RubCompat.Perf4.PoolFirst and its poolDictionary.Add through Perf4.PoolAdd, which with -rub-pool-spread <ms>
    // make one object a pool now and the rest in the next frames (compat/Perf4.cs).
    static int SpreadPoolInit(ModuleDefinition module)
    {
        TypeDefinition pooler = module.GetType("ObjectPooler");
        if (pooler == null) return 0;
        Count("type ObjectPooler", 1);
        MethodDefinition init = pooler.Methods.FirstOrDefault(m => m.Name == "Init" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String");
        if (init == null) return 0;
        int n = 0;
        var ins = init.Body.Instructions;
        for (int i = 0; i < ins.Count; i++)
        {
            Instruction x = ins[i];
            var field = x.Operand as FieldReference;
            if (x.OpCode == OpCodes.Ldfld && field != null && field.Name == "maximumCount" && i + 1 < ins.Count &&
                (ins[i + 1].OpCode == OpCodes.Blt || ins[i + 1].OpCode == OpCodes.Blt_S))
            {
                init.Body.GetILProcessor().InsertAfter(x, Instruction.Create(OpCodes.Call, CompatMethod(module, "Perf4", "PoolFirst")));
                n++;
                continue;
            }
            var called = x.Operand as MethodReference;
            if ((x.OpCode == OpCodes.Callvirt || x.OpCode == OpCodes.Call) && called != null && called.Name == "Add" &&
                called.DeclaringType.Name.StartsWith("Dictionary"))
            {
                x.OpCode = OpCodes.Call;
                x.Operand = CompatMethod(module, "Perf4", "PoolAdd");
                n++;
            }
        }
        return n;
    }

    // InControl's UnityKeyboardProvider.KeyMapping.IsPressed starts with "if (RubCompat.Perf4.NoKeyboard()) return false;"
    // (-rub-no-keyboard: the PS Vita has no keyboard; every keyboard binding asks Input.GetKey each frame).
    static int NoKeyboardReads(ModuleDefinition module)
    {
        TypeDefinition provider = module.GetType("InControl.UnityKeyboardProvider");
        if (provider == null) return 0;
        Count("type InControl.UnityKeyboardProvider", 1);
        TypeDefinition mapping = provider.NestedTypes.FirstOrDefault(t => t.Name == "KeyMapping");
        MethodDefinition get = mapping == null ? null : mapping.Methods.FirstOrDefault(m => m.Name == "get_IsPressed" && m.HasBody);
        if (get == null) return 0;
        Instruction first = get.Body.Instructions[0];
        Prepend(get,
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Perf4", "NoKeyboard")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // ColliderTrigger.Update starts with "if (RubCompat.Perf4.SkipTrigger(this)) return;" (-rub-hazard-every n: the static
    // hazards' triggers check every nth frame).
    static int ThrottleHazardTriggers(ModuleDefinition module)
    {
        TypeDefinition trigger = module.GetType("ColliderTrigger");
        if (trigger == null) return 0;
        Count("type ColliderTrigger", 1);
        MethodDefinition update = trigger.Methods.FirstOrDefault(m => m.Name == "Update" && !m.HasParameters && m.HasBody);
        if (update == null) return 0;
        Instruction first = update.Body.Instructions[0];
        Prepend(update,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Perf4", "SkipTrigger")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // FocusItem (-rub-focus-lite): in Update, the wall check's "% 1" divisor comes from Perf4.FocusWallEvery(); in
    // SetDistanceWarningArrowAngle, Transform.set_rotation / set_localPosition go through Perf4.SetRotationIfChanged /
    // SetLocalPositionIfChanged (same arguments: the transform and the value).
    static int LighterFocusItems(ModuleDefinition module)
    {
        TypeDefinition focus = module.GetType("FocusItem");
        if (focus == null) return 0;
        Count("type FocusItem", 1);
        int n = 0;
        MethodDefinition update = focus.Methods.FirstOrDefault(m => m.Name == "Update" && !m.HasParameters && m.HasBody);
        if (update != null)
        {
            var ins = update.Body.Instructions;
            for (int i = 0; i + 1 < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Ldc_I4_1 && ins[i + 1].OpCode == OpCodes.Rem)
                {
                    ins[i].OpCode = OpCodes.Call;
                    ins[i].Operand = CompatMethod(module, "Perf4", "FocusWallEvery");
                    n++;
                }
        }
        MethodDefinition arrow = focus.Methods.FirstOrDefault(m => m.Name == "SetDistanceWarningArrowAngle" && m.HasBody);
        if (arrow != null)
            foreach (Instruction x in arrow.Body.Instructions)
            {
                var called = x.Operand as MethodReference;
                if (called == null || x.OpCode != OpCodes.Callvirt || called.DeclaringType.FullName != "UnityEngine.Transform") continue;
                string to = called.Name == "set_rotation" ? "SetRotationIfChanged" : called.Name == "set_localPosition" ? "SetLocalPositionIfChanged" : null;
                if (to == null) continue;
                x.OpCode = OpCodes.Call;
                x.Operand = CompatMethod(module, "Perf4", to);
                n++;
            }
        return n;
    }

    // CanvasIdleDisabler.LateUpdate's GetComponentInChildren<Graphic>(bool) goes through RubCompat.Perf4.CanvasGraphic
    // (-rub-canvas-cache): the same stack (the component, the bool), the same Graphic-or-null result.
    static int CachedCanvasGraphic(ModuleDefinition module)
    {
        TypeDefinition disabler = module.GetType("CanvasIdleDisabler");
        if (disabler == null) return 0;
        Count("type CanvasIdleDisabler", 1);
        int n = 0;
        foreach (MethodDefinition method in disabler.Methods.Where(m => m.HasBody && (m.Name == "LateUpdate" || m.Name == "RubHubLateUpdate")))
            foreach (Instruction x in method.Body.Instructions)
            {
                var called = x.Operand as GenericInstanceMethod;
                if (called == null || called.Name != "GetComponentInChildren" || called.Parameters.Count != 1 ||
                    called.GenericArguments.Count != 1 || called.GenericArguments[0].FullName != "UnityEngine.UI.Graphic")
                    continue;
                x.OpCode = OpCodes.Call;
                x.Operand = CompatMethod(module, "Perf4", "CanvasGraphic");
                n++;
            }
        return n;
    }

    // a generic method the module already calls somewhere (its GenericInstanceMethod), by declaring type and name
    static MethodReference FindCalledGeneric(ModuleDefinition module, string declaringType, string name)
    {
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction i in method.Body.Instructions)
                {
                    var called = i.Operand as GenericInstanceMethod;
                    if (called != null && called.Name == name && called.DeclaringType.FullName == declaringType && called.GenericArguments.Count == 1 &&
                        !called.ElementMethod.HasParameters)
                        return called;
                }
            }
        return null;
    }

    // a method body replaced by these instructions (no locals, no handlers)
    static void NewBody(MethodDefinition method, params Instruction[] instructions)
    {
        MethodBody body = method.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.InitLocals = false;
        foreach (Instruction i in instructions) body.Instructions.Add(i);
    }

    // a method the module already calls somewhere (so its reference is imported), by Cecil's full name
    static MethodReference FindCalled(ModuleDefinition module, string fullName)
    {
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction i in method.Body.Instructions)
                {
                    var called = i.Operand as MethodReference;
                    if (called != null && (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && called.FullName == fullName) return called;
                }
            }
        return null;
    }
}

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
}

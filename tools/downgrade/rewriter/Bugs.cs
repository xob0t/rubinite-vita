using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// rubinite-bugs: fixes for the bugs the Vita3K playtests found (work/HANDOFF.md, 'bugs:' lines). Each pass routes the
// game's code to RubCompat (compat/Bugs.cs).
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // Root motion (compat/Bugs.cs, RootMotion): Unity 2018.2 gives the game's Avatar-less Animators none, so
    // (1) every read of Animator.velocity (Actor.OnRebindAnimatorVelocity, GuardianWeapon ShootAttack2) calls
    //     RubCompat.RootMotion.Velocity(animator), which evaluates the clips' root curves where Unity has nothing;
    // (2) AnimationMotionRebind gets "void LateUpdate() { if (RubCompat.RootMotion.Drive(this)) OnAnimatorMove(); }":
    //     Unity never calls its OnAnimatorMove for these Animators, LateUpdate runs right after them.
    static int RouteRootMotion(ModuleDefinition module)
    {
        int count = 0;
        MethodReference velocity = null;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction call in method.Body.Instructions)
                {
                    var called = call.Operand as MethodReference;
                    if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) || called == null || called.Name != "get_velocity" ||
                        called.DeclaringType.FullName != "UnityEngine.Animator")
                        continue;
                    call.OpCode = OpCodes.Call;
                    call.Operand = velocity ?? (velocity = CompatMethod(module, "RootMotion", "Velocity"));
                    count++;
                }
        TypeDefinition rebind = module.GetType("AnimationMotionRebind");
        if (rebind == null) return count;
        Count("type AnimationMotionRebind", 1);
        MethodDefinition move = rebind.Methods.Single(m => m.Name == "OnAnimatorMove" && !m.HasParameters && !m.IsStatic);
        if (rebind.Methods.Any(m => m.Name == "LateUpdate")) throw new System.Exception("AnimationMotionRebind already has a LateUpdate");
        var late = new MethodDefinition("LateUpdate", MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        ILProcessor il = late.Body.GetILProcessor();
        Instruction ret = il.Create(OpCodes.Ret);
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, CompatMethod(module, "RootMotion", "Drive")));
        il.Append(il.Create(OpCodes.Brfalse_S, ret));
        il.Append(il.Create(OpCodes.Ldarg_0));
        il.Append(il.Create(OpCodes.Call, move));
        il.Append(ret);
        rebind.Methods.Add(late);
        return count + 1;
    }
}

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

    // Root motion at the physics step (bugs (4), compat/Bugs.cs RootMotion.SetVelocity): Actor.OnRebindAnimatorVelocity
    // turns the root velocity into real time (x 1/Time.timeScale, x 1000 at timeScale 0) in frame K's animation step,
    // the bodies get it in frame K+1's Update, and frame K+2's physics moves them by it in game time. A hit's slow
    // motion (timeScale 0.02) that ends in between gives one step 50 times the clip's speed; at the PS Vita's 20 fps
    // (and Vita3K's 5-10) the frames are long enough for that to carry a boss through the arena's walls.
    // (1) Actor.OnRebindAnimatorVelocity calls RubCompat.RootMotion.ActorSet(this) before it returns (the timeScale
    //     it divided by);
    // (2) RigidbodyTopdown.Process's velocity write (the sum with animationVelocity) and the three
    //     "rigidbody.linearVelocity = actor.velocity" writes go through RubCompat.RootMotion.SetVelocity, which notes
    //     the root motion part; RubCompat.RootMotionPhysics rescales it to the timeScale of the step that moves it.
    static int RouteRootMotionPhysics(ModuleDefinition module)
    {
        TypeDefinition actor = module.GetType("Actor");
        if (actor == null) return 0;
        int count = 0;
        MethodDefinition rebind = actor.Methods.Single(m => m.Name == "OnRebindAnimatorVelocity" && !m.HasParameters);
        MethodReference actorSet = CompatMethod(module, "RootMotion", "ActorSet");
        ILProcessor il = rebind.Body.GetILProcessor();
        foreach (Instruction ret in rebind.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
        {
            // ret -> ldarg.0; call ActorSet; ret (branches to the ret now land on the ldarg.0)
            Instruction call = il.Create(OpCodes.Call, actorSet);
            Instruction newRet = il.Create(OpCodes.Ret);
            ret.OpCode = OpCodes.Ldarg_0;
            ret.Operand = null;
            il.InsertAfter(ret, call);
            il.InsertAfter(call, newRet);
            count++;
        }
        Count("Actor.OnRebindAnimatorVelocity ActorSet", count);
        MethodReference setTopdown = CompatMethod(module, "RootMotion", "SetVelocity");
        MethodReference setDirect = CompatMethod(module, "RootMotion", "SetVelocityOfActor");
        int topdown = 0, direct = 0;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                var list = method.Body.Instructions;
                for (int i = 1; i < list.Count; i++)
                {
                    var called = list[i].Operand as MethodReference;
                    if ((list[i].OpCode != OpCodes.Call && list[i].OpCode != OpCodes.Callvirt) || called == null ||
                        (called.Name != "set_linearVelocity" && called.Name != "set_velocity") || (called.DeclaringType.FullName != "UnityEngine.Rigidbody2D" && called.DeclaringType.FullName != "RubCompat.UnityEngine_Rigidbody2D"))
                        continue;
                    var before = list[i - 1].Operand as MethodReference;
                    if (type.FullName == "RigidbodyTopdown" && method.Name == "Process" && before != null && before.Name == "op_Addition")
                    {
                        // [rb, v] -> [rb, v, this.animationVelocity, this.actor] -> SetVelocity(rb, v, animation, actor)
                        FieldDefinition animation = type.Fields.Single(f => f.Name == "animationVelocity");
                        FieldDefinition owner = type.Fields.Single(f => f.Name == "actor");
                        ILProcessor p = method.Body.GetILProcessor();
                        Instruction at = list[i];
                        p.InsertBefore(at, p.Create(OpCodes.Ldarg_0));
                        p.InsertBefore(at, p.Create(OpCodes.Ldfld, animation));
                        p.InsertBefore(at, p.Create(OpCodes.Ldarg_0));
                        p.InsertBefore(at, p.Create(OpCodes.Ldfld, owner));
                        at.OpCode = OpCodes.Call;
                        at.Operand = setTopdown;
                        topdown++;
                        i += 4;
                    }
                    else if (before != null && before.Name == "get_velocity" && before.DeclaringType.FullName == "Actor")
                    {
                        // [rb, actor] get_velocity [rb, v] -> dup the actor first: [rb, actor, v] -> SetVelocityOfActor(rb, actor, v)
                        ILProcessor p = method.Body.GetILProcessor();
                        p.InsertBefore(list[i - 1], p.Create(OpCodes.Dup));
                        i++;
                        list[i].OpCode = OpCodes.Call;
                        list[i].Operand = setDirect;
                        direct++;
                    }
                }
            }
        if (topdown != 1)
            throw new System.Exception("RigidbodyTopdown.Process: " + topdown + " root motion velocity writes, expected 1; its calls: " + string.Join(", ",
                module.GetType("RigidbodyTopdown").Methods.Single(m => m.Name == "Process").Body.Instructions
                    .Where(x => x.Operand is MethodReference).Select(x => ((MethodReference)x.Operand).DeclaringType.Name + "." + ((MethodReference)x.Operand).Name)));
        Count("RigidbodyTopdown.Process SetVelocity", topdown);
        Count("rigidbody.velocity = actor.velocity", direct);
        return count + topdown + direct;
    }

    // Knockback friction at low frame rates (timing, compat/Bugs.cs RootMotion.FrictionStep): RigidbodyTopdown.Process
    // decays its force velocity (hits, recoil, knockback) by forceVelocity -= forceVelocity * friction * Time.deltaTime
    // once a frame. With friction 16, a frame over 1/16 s reverses the force and one over 1/8 s makes it grow (x -2.9 at
    // Vita3K's 0.244 s frames, x -4.3 at a 0.333 s stall): a slash's 6 u/s recoil reached 734 u/s in a few frames and the
    // player moved 21 units in one (timing's PlagueRoot fight smoke). Its Time.deltaTime read goes through
    // RubCompat.RootMotion.FrictionStep(friction), which caps it at 1 / friction: the force stops at zero instead.
    static int RouteForceFriction(ModuleDefinition module)
    {
        TypeDefinition topdown = module.GetType("RigidbodyTopdown");
        if (topdown == null) return 0;
        MethodDefinition process = topdown.Methods.Single(m => m.Name == "Process" && !m.HasParameters);
        FieldDefinition friction = topdown.Fields.Single(f => f.Name == "friction");
        MethodReference step = CompatMethod(module, "RootMotion", "FrictionStep");
        ILProcessor il = process.Body.GetILProcessor();
        var reads = process.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference &&
            ((MethodReference)i.Operand).Name == "get_deltaTime" && ((MethodReference)i.Operand).DeclaringType.Name.EndsWith("Time")).ToList();
        if (reads.Count != 1)
            throw new System.Exception("RigidbodyTopdown.Process: " + reads.Count + " Time.deltaTime reads, expected 1 (the friction's)");
        // call get_deltaTime -> ldarg.0; ldfld friction; call FrictionStep(float)
        Instruction read = reads[0];
        il.InsertBefore(read, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(read, il.Create(OpCodes.Ldfld, friction));
        read.Operand = step;
        Count("RigidbodyTopdown.Process FrictionStep", 1);
        return 1;
    }

    // Timeline root offsets (compat/Bugs.cs TimelineRoot, Unity6.cs): the AnimationOffsetPlayable stand-ins are
    // pass-through AnimationMixerPlayables, and Timeline's AnimationOutputWeightProcessor.FindMixers takes every
    // AnimationMixerPlayable for a mixer whose weight sum it writes into its parent each frame: a stand-in under a clip
    // (weight 1 inside) then held that clip's weight in the track at 1, and every clip of a track played at once. Its
    // GetPlayableType calls go to RubCompat.TimelineRoot.PlayableType, which names the stand-ins as no mixer (Unity 6's
    // own offset playable isn't one), so the processor walks through them as it does there.
    static int TimelineStandInsNotMixers(ModuleDefinition module)
    {
        TypeDefinition processor = module.GetType("UnityEngine.Timeline.AnimationOutputWeightProcessor");
        if (processor == null) return 0;
        int count = 0;
        MethodReference replacement = null;
        foreach (MethodDefinition method in processor.Methods.Where(m => m.Name == "FindMixers" && m.HasBody && m.Parameters.Count == 3))
            foreach (Instruction call in method.Body.Instructions)
            {
                var called = call.Operand as MethodReference;
                if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) || called == null || called.Name != "GetPlayableType" ||
                    called.DeclaringType.FullName != "UnityEngine.Playables.Playable")
                    continue;
                call.OpCode = OpCodes.Call;
                call.Operand = replacement ?? (replacement = CompatMethod(module, "TimelineRoot", "PlayableType"));
                count++;
            }
        if (count != 1) throw new System.Exception("AnimationOutputWeightProcessor.FindMixers: " + count + " GetPlayableType calls, expected 1");
        return count;
    }
}

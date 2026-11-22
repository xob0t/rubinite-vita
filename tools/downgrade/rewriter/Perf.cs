using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The PS Vita's frame-rate rules (docs/performance.md): post-processing off, BlendModes without grabs, Camera.main
// cached, the Switch's render texture sizes. Each pass only routes the game's code to RubCompat, whose flags decide.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // PPv2's PostProcessLayer.OnEnable and OnDisable start with "if (RubCompat.PostFx.LayerEnabling(this)) return;"
    // (LayerDisabling in OnDisable): with -rub-postfx off the layer is turned off before it makes anything (compat/PostFx.cs).
    static int SkipPostProcessLayers(ModuleDefinition module)
    {
        TypeDefinition layer = module.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        if (layer == null) return 0;
        Count("type UnityEngine.Rendering.PostProcessing.PostProcessLayer", 1);
        int count = 0;
        foreach (var pair in new[] { new[] { "OnEnable", "LayerEnabling" }, new[] { "OnDisable", "LayerDisabling" } })
        {
            MethodDefinition method = layer.Methods.Single(m => m.Name == pair[0] && !m.HasParameters);
            Instruction first = method.Body.Instructions[0];
            Prepend(method,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PostFx", pair[1])),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ret));
            count++;
        }
        return count;
    }

    // BlendModes.BlendMaterials.GetMaterial(ObjectType, RenderMode, BlendMode) starts with
    // "var m = RubCompat.BlendModesVita.Replace(objectType, renderMode, blendMode); if (m != null) return m;"
    // (the enums are int32 on the stack): the effects' materials without a GrabPass (compat/BlendModesVita.cs).
    static int ReplaceBlendMaterials(ModuleDefinition module)
    {
        TypeDefinition materials = module.GetType("BlendModes.BlendMaterials");
        if (materials == null) return 0;
        Count("type BlendModes.BlendMaterials", 1);
        MethodDefinition method = materials.Methods.Single(m => m.Name == "GetMaterial" && m.Parameters.Count == 3);
        Instruction first = method.Body.Instructions[0];
        Instruction keep = Instruction.Create(OpCodes.Pop);
        Prepend(method,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Ldarg_2),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "BlendModesVita", "Replace")),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Brfalse, keep),
            Instruction.Create(OpCodes.Ret),
            keep);
        return 1;
    }

    // Every call of UnityEngine.Camera.get_main goes to RubCompat.FrameCosts.MainCamera, once a frame (compat/FrameCosts.cs).
    static int CacheCameraMain(ModuleDefinition module)
    {
        MethodReference cached = null;
        int count = 0;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction call in method.Body.Instructions)
                {
                    var called = call.Operand as MethodReference;
                    if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) || called == null || called.Name != "get_main" ||
                        called.DeclaringType.FullName != "UnityEngine.Camera")
                        continue;
                    call.OpCode = OpCodes.Call;
                    call.Operand = cached ?? (cached = CompatMethod(module, "FrameCosts", "MainCamera"));
                    count++;
                }
        return count;
    }

    // TimeScaleManager.Update's fixed step, 0.016 s (62.5 Hz) set every frame in the levels (times the time scale in slow
    // motion), comes from RubCompat.FrameCosts.FixedStep (compat/FrameCosts.cs, -rub-fixed-step).
    static int RouteFixedStep(ModuleDefinition module)
    {
        TypeDefinition manager = module.GetType("TimeScaleManager");
        if (manager == null) return 0;
        Count("type TimeScaleManager", 1);
        MethodReference step = CompatMethod(module, "FrameCosts", "FixedStep");
        int count = 0;
        foreach (Instruction load in manager.Methods.Single(m => m.Name == "Update").Body.Instructions)
        {
            if (load.OpCode != OpCodes.Ldc_R4 || (float)load.Operand != 0.016f) continue;
            load.OpCode = OpCodes.Call;
            load.Operand = step;
            count++;
        }
        return count;
    }

    // CullSpriteRenddereByCamera.Update starts with "if (RubCompat.FrameCosts.UnityCulls(this)) return;": with
    // -rub-cull-sprites unity the script turns itself off on its first Update and leaves its sprite to Unity's own
    // culling (compat/FrameCosts.cs; memperf).
    static int RouteSpriteCulling(ModuleDefinition module)
    {
        TypeDefinition culler = module.GetType("CullSpriteRenddereByCamera");
        if (culler == null) return 0;
        Count("type CullSpriteRenddereByCamera", 1);
        MethodDefinition update = culler.Methods.Single(m => m.Name == "Update" && !m.HasParameters);
        Instruction first = update.Body.Instructions[0];
        Prepend(update,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "FrameCosts", "UnityCulls")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // RenderTextureResizeWithScreen's reads of its static IsSwitchRuntime call RubCompat.FrameCosts.SwitchSizes instead:
    // the Switch's mask sizes (half the screen) on the PS Vita (compat/FrameCosts.cs).
    static int SwitchRenderTextureSizes(ModuleDefinition module)
    {
        TypeDefinition resizer = module.GetType("RenderTextureResizeWithScreen");
        if (resizer == null) return 0;
        Count("type RenderTextureResizeWithScreen", 1);
        MethodReference sizes = CompatMethod(module, "FrameCosts", "SwitchSizes");
        int count = 0;
        foreach (MethodDefinition method in resizer.Methods.Where(m => m.HasBody))
            foreach (Instruction load in method.Body.Instructions)
            {
                var field = load.Operand as FieldReference;
                if (load.OpCode != OpCodes.Ldsfld || field == null || field.Name != "IsSwitchRuntime") continue;
                load.OpCode = OpCodes.Call;
                load.Operand = sizes;
                count++;
            }
        // ApplySize's scale, "GetExtraScale(EffectiveExtraScale)", goes through RubCompat.FrameCosts.MaskScale(scale, rt):
        // the masks perf_rules makes half size stay at half where a resizer would make them the screen's (-rub-rt-half).
        MethodDefinition apply = resizer.Methods.Single(m => m.Name == "ApplySize");
        FieldReference rt = resizer.Fields.Single(f => f.Name == "rt");
        MethodReference mask = CompatMethod(module, "FrameCosts", "MaskScale");
        foreach (Instruction call in apply.Body.Instructions.ToList())
        {
            var called = call.Operand as MethodReference;
            if (call.OpCode != OpCodes.Call || called == null || called.Name != "GetExtraScale") continue;
            ILProcessor il = apply.Body.GetILProcessor();
            Instruction after = Instruction.Create(OpCodes.Call, mask);
            il.InsertAfter(call, after);
            il.InsertBefore(after, Instruction.Create(OpCodes.Ldarg_0));
            il.InsertBefore(after, Instruction.Create(OpCodes.Ldfld, rt));
            count++;
        }
        return count;
    }

    // memperf: USprite.UpdateMeshAndUV computes its quad's UVs as Sprite.rect / texture size. The rect is in the image's
    // own pixels, and the PS Vita stores many textures at another size (and repacked, tools/builder/repack.py), so its
    // reads of Sprite.get_rect there call RubCompat.FrameCosts.StoredRect, the rect in the stored texture's texels
    // (compat/FrameCosts.cs, -rub-usprite-uv). Its vertices (rect / pixels per unit, elsewhere) keep the rect.
    static int StoredSpriteRects(ModuleDefinition module)
    {
        TypeDefinition usprite = module.GetType("USprite");
        if (usprite == null) return 0;
        Count("type USprite", 1);
        MethodDefinition method = usprite.Methods.Single(m => m.Name == "UpdateMeshAndUV" && !m.HasParameters);
        MethodReference stored = null;
        int count = 0;
        foreach (Instruction call in method.Body.Instructions)
        {
            var called = call.Operand as MethodReference;
            if ((call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) || called == null || called.Name != "get_rect" ||
                called.DeclaringType.FullName != "UnityEngine.Sprite")
                continue;
            call.OpCode = OpCodes.Call;
            call.Operand = stored ?? (stored = CompatMethod(module, "FrameCosts", "StoredRect"));
            count++;
        }
        return count;
    }

    // memperf: UniTask's PlayerLoopRunner.RunCore starts with "if (RubCompat.FrameCosts.SkipIdleUniTask() && tail == 0 &&
    // waitQueue.Count == 0) return;": an idle runner skips its three locks (compat/FrameCosts.cs, -rub-unitask-idle).
    // Items are added from the main thread (AddAction) between runs, so the unlocked read sees them; one added from
    // another thread runs a frame later at worst.
    static int SkipIdleUniTaskRunners(ModuleDefinition module)
    {
        TypeDefinition runner = module.GetType("Cysharp.Threading.Tasks.Internal.PlayerLoopRunner");
        if (runner == null) return 0;
        Count("type Cysharp.Threading.Tasks.Internal.PlayerLoopRunner", 1);
        MethodDefinition run = runner.Methods.Single(m => m.Name == "RunCore" && !m.HasParameters);
        FieldDefinition tail = runner.Fields.Single(f => f.Name == "tail");
        FieldDefinition queue = runner.Fields.Single(f => f.Name == "waitQueue");
        TypeDefinition queueType = queue.FieldType.Resolve();
        var count = new MethodReference("get_Count", module.TypeSystem.Int32, queue.FieldType) { HasThis = true };
        if (queueType.Methods.All(m => m.Name != "get_Count")) return 0;
        Instruction first = run.Body.Instructions[0];
        Prepend(run,
            Instruction.Create(OpCodes.Call, CompatMethod(module, "FrameCosts", "SkipIdleUniTask")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, tail),
            Instruction.Create(OpCodes.Brtrue, first),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, queue),
            Instruction.Create(OpCodes.Callvirt, count),
            Instruction.Create(OpCodes.Brtrue, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // memperf: SwitchLightMaskCameraThrottle.LateUpdate starts with "if (RubCompat.FrameCosts.LightMaskThrottled(
    // this.lightCamera)) return;": with -rub-lightmask-every n the light mask camera draws every nth frame while the main
    // camera is still (compat/FrameCosts.cs).
    static int RouteLightMaskThrottle(ModuleDefinition module)
    {
        TypeDefinition throttle = module.GetType("SwitchLightMaskCameraThrottle");
        if (throttle == null) return 0;
        Count("type SwitchLightMaskCameraThrottle", 1);
        MethodDefinition late = throttle.Methods.Single(m => m.Name == "LateUpdate" && !m.HasParameters);
        FieldDefinition camera = throttle.Fields.Single(f => f.Name == "lightCamera");
        Instruction first = late.Body.Instructions[0];
        Prepend(late,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, camera),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "FrameCosts", "LightMaskThrottled")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // memperf, under the build switch RUB_UPDATE_HUB=1: the frame methods of the game's many-instance classes go through
    // RubCompat.UpdateHub (compat/FrameCosts.cs) instead of one engine call each. Each listed Update/LateUpdate is renamed
    // RubHubUpdate/RubHubLateUpdate (Unity finds frame methods by name, so it no longer calls it), and the class's
    // OnEnable starts with "UpdateHub.Add(this, new Action(this.RubHubUpdate), kind)" and its OnDisable with
    // "UpdateHub.Remove(this, kind)" (made if the class has none). A class is left as it is when a base class of the
    // game's has one of those methods (a new one would hide it from Unity), it has a DefaultExecutionOrder, or the method
    // is virtual.
    static readonly string[][] HubbedFrameMethods =
    {
        new[] { "_2dxFX_GrassFX", "Update" }, new[] { "BrokenExplosion", "Update" }, new[] { "ColliderTrigger", "Update" },
        new[] { "AroundPoint", "Update" }, new[] { "BezierPoint", "Update" }, new[] { "NestlingLavas", "Update" },
        new[] { "VariableString", "Update" }, new[] { "VariableInt", "Update" }, new[] { "VariableBool", "Update" },
        // perf4: not ParallaxObject: the game runs its LateUpdate at execution order 10800 (after the camera moves; its
        // MonoScript's m_ExecutionOrder, exec_order.py), which a hub at order 0 would lose (perf3 found it); the only one of
        // these classes with an order
        new[] { "BlendModes.BlendModeEffect", "LateUpdate" },
        new[] { "CanvasIdleDisabler", "LateUpdate" },
    };

    static int HubManyUpdates(ModuleDefinition module)
    {
        int count = 0;
        foreach (string[] pair in HubbedFrameMethods)
        {
            TypeDefinition type = module.GetType(pair[0]);
            if (type == null) continue;
            string frame = pair[1];
            MethodDefinition method = type.Methods.SingleOrDefault(m => m.Name == frame && !m.HasParameters && !m.IsStatic);
            string why = null;
            if (method == null || !method.HasBody || method.ReturnType.FullName != "System.Void") why = "no " + frame;
            else if (method.IsVirtual) why = frame + " is virtual";
            else if (type.HasGenericParameters) why = "generic";
            else if (type.CustomAttributes.Any(a => a.AttributeType.Name == "DefaultExecutionOrder")) why = "DefaultExecutionOrder";
            for (TypeReference b = type.BaseType; why == null && b != null; )
            {
                TypeDefinition based = b.Resolve();
                if (based == null || based.FullName.StartsWith("UnityEngine.")) break;
                if (based.Methods.Any(m => !m.HasParameters && (m.Name == frame || m.Name == "OnEnable" || m.Name == "OnDisable")))
                    why = "base " + based.Name + " has frame or enable methods";
                b = based.BaseType;
            }
            if (why != null)
            {
                Console.WriteLine("  HubManyUpdates: " + type.FullName + " left as it is (" + why + ")");
                continue;
            }
            method.Name = "RubHub" + frame;
            int kind = frame == "Update" ? 0 : 1;
            // System.Action as RubCompat (built against the target's class library) has it: Add's second parameter.
            TypeDefinition action = compat["RubCompat.UpdateHub"].Methods.Single(m => m.Name == "Add").Parameters[1].ParameterType.Resolve();
            MethodReference ctor = module.ImportReference(action.Methods.Single(m => m.IsConstructor && m.Parameters.Count == 2));
            Prepend(EnableMethod(module, type, "OnEnable"),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldftn, method),
                Instruction.Create(OpCodes.Newobj, ctor),
                Instruction.Create(OpCodes.Ldc_I4, kind),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "UpdateHub", "Add")));
            Prepend(EnableMethod(module, type, "OnDisable"),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldc_I4, kind),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "UpdateHub", "Remove")));
            count++;
        }
        return count;
    }

    // The type's parameterless OnEnable/OnDisable, made (private, empty) when it has none.
    static MethodDefinition EnableMethod(ModuleDefinition module, TypeDefinition type, string name)
    {
        MethodDefinition method = type.Methods.SingleOrDefault(m => m.Name == name && !m.HasParameters && !m.IsStatic);
        if (method != null) return method;
        method = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.HideBySig, module.TypeSystem.Void);
        method.Body.GetILProcessor().Emit(OpCodes.Ret);
        type.Methods.Add(method);
        return method;
    }
}

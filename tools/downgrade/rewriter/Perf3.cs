using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The fights' frame on the PS Vita, round 3 (perf3; docs/performance.md, "Round 3"). Each pass only routes the game's
// code to RubCompat.Perf3 (compat/Perf3.cs), whose flags decide.
// Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // BlendModes.BlendModeEffect.LateUpdate (34 in BeastLevel, 40 in EyesTreeLevel, 0.43 ms a frame in Beast's RUB_PROF)
    // checks each frame whether its sprite is fully transparent (GetPropertyBlock, two GetColor) to skip drawing it. It
    // starts with "if (RubCompat.Perf3.SkipBlendCheck(this)) return;": with -rub-blend-check-every n (4 on the PS Vita)
    // each effect checks every nth frame, staggered. Runs before HubManyUpdates (RUB_UPDATE_HUB renames LateUpdate).
    static int ThrottleBlendChecks(ModuleDefinition module)
    {
        TypeDefinition effect = module.GetType("BlendModes.BlendModeEffect");
        if (effect == null) return 0;
        Count("type BlendModes.BlendModeEffect", 1);
        MethodDefinition late = effect.Methods.Single(m => (m.Name == "LateUpdate" || m.Name == "RubHubLateUpdate") && !m.HasParameters && !m.IsStatic);
        Instruction first = late.Body.Instructions[0];
        Prepend(late,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Perf3", "SkipBlendCheck")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }
}

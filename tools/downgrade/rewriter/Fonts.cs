using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// fonts: the full CJK TextMeshPro fonts load with the languages that need them (tools/downgrade/font_rules.py,
// compat/Fonts.cs). Part of the assembly rewriter; see DowngradeAssemblies.cs.
partial class DowngradeAssemblies
{
    // I2 Localization's LocalizationManager.SetLanguageAndCode(name, code, remember, force) starts with
    // "RubCompat.Fonts.Language(ref name, ref code, TMPro.TMP_Settings.fallbackFontAssets)": every language change (the
    // options menu's, I2's startup language) puts the full fonts the language needs in TextMeshPro's global fallback
    // list; in an English-only build (the PS Vita's) it makes the language English.
    static int RouteFontLanguage(ModuleDefinition module)
    {
        TypeDefinition manager = module.GetType("I2.Loc.LocalizationManager");
        if (manager == null) return 0;
        Count("type I2.Loc.LocalizationManager", 1);
        MethodDefinition set = manager.Methods.Single(m => m.Name == "SetLanguageAndCode" && m.Parameters.Count == 4 && m.IsStatic);
        // TMP_Settings.get_fallbackFontAssets as this module would reference it: List<TMP_FontAsset>, with the List and
        // TMP_FontAsset references the module has (I2's TextMeshPro targets use both).
        TypeReference fontAsset = module.GetTypeReferences().Single(t => t.FullName == "TMPro.TMP_FontAsset");
        TypeReference list = module.GetTypeReferences().Single(t => t.FullName == "System.Collections.Generic.List`1");
        var settings = new TypeReference("TMPro", "TMP_Settings", module, fontAsset.Scope);
        var listOfFonts = new GenericInstanceType(list);
        listOfFonts.GenericArguments.Add(fontAsset);
        var getter = new MethodReference("get_fallbackFontAssets", listOfFonts, settings);
        Prepend(set,
            Instruction.Create(OpCodes.Ldarga_S, set.Parameters[0]),
            Instruction.Create(OpCodes.Ldarga_S, set.Parameters[1]),
            Instruction.Create(OpCodes.Call, getter),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Fonts", "Language")));
        return 1;
    }

    // The options menu's GameSettingPaper.ChangeLanguage() starts with "if (RubCompat.Fonts.LanguageLocked()) return;":
    // in an English-only build (the PS Vita's) the language button does nothing; elsewhere it cycles as before.
    static int LockLanguageMenu(ModuleDefinition module)
    {
        TypeDefinition paper = module.GetType("GameSettingPaper");
        if (paper == null) return 0;
        Count("type GameSettingPaper", 1);
        MethodDefinition change = paper.Methods.Single(m => m.Name == "ChangeLanguage" && m.Parameters.Count == 0 && !m.IsStatic);
        Instruction first = change.Body.Instructions[0];
        Prepend(change,
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Fonts", "LanguageLocked")),
            Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // TextMeshPro's TMP_Text.DoMissingGlyphCallback(unicode, stringIndex, fontAsset) starts with
    // "RubCompat.Fonts.Missing(unicode, this, TMP_Settings.fallbackFontAssets)": a character no loaded font has loads the
    // full font that has it, if any.
    static int RouteMissingGlyphs(ModuleDefinition module)
    {
        TypeDefinition text = module.GetType("TMPro.TMP_Text");
        TypeDefinition settings = module.GetType("TMPro.TMP_Settings");
        if (text == null || settings == null) return 0;
        Count("type TMPro.TMP_Text", 1);
        MethodDefinition missing = text.Methods.Single(m => m.Name == "DoMissingGlyphCallback" && m.Parameters.Count == 3);
        MethodDefinition getter = settings.Methods.Single(m => m.Name == "get_fallbackFontAssets");
        Prepend(missing,
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, getter),
            Instruction.Create(OpCodes.Call, CompatMethod(module, "Fonts", "Missing")));
        return 1;
    }
}

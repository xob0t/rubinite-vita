using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

// BlendModes (the game's Photoshop-style blend modes, BlendModes.BlendModeEffect, 1,554 in the build's scenes) without grabbing
// the screen on the PS Vita (docs/performance.md). Each effect's material is a GrabPass shader: the GPU stops drawing,
// copies the whole screen into a texture and starts again, once per sprite drawn (an unnamed GrabPass). The fights
// have 6 to 46 of them on at a time, nearly all of them Overlay lights ("light", "GlobalLight"): Beast 32, Guardian
// 22, Ghost 6, Eyes Tree 40, Plague Root 11, the hub's corridors 20-30.
// The game's own Switch port draws its lights without a grab (SwitchFullScreenLightMode, SwitchGrabParticleShare,
// SwitchUiHardLightNoGrab: their code is left out of the PC build, their shaders and settings are in it), with the
// shaders this uses. The rewriter (rewriter/Perf.cs, ReplaceBlendMaterials) has BlendMaterials.GetMaterial call
// Replace first; a material it returns is the effect's, null leaves the game's:
//   Overlay, SoftLight, HardLight and the other light modes: BlendModes/ParticleDefault/Overlay2xMultiply, the
//     screen times 2 x (0.5 + gain alpha (colour - 0.5)): Overlay where the screen is dark, as the Switch's lights
//     (gains 0.9 above mid grey, 1 below; SoftLight 0.6 and 0.6)
//   Multiply and the other darkening modes: RubVita/BlendMultiply (perf_rules.py), the screen times the colour
//   Screen, Lighten, ColorDodge, LighterColor: RubVita/BlendScreen; LinearDodge: BlendModes/ParticleDefault/LinearDodgeAdditive
//   UI graphics' Overlay, SoftLight and HardLight: BlendModes/UIDefault/HardLightNoGrab (the Switch's poison frame)
//   Difference, Exclusion, Subtract, Divide (3 in the game), meshes, UI's other modes, Normal: the game's
//   -rub-blend nograb|game        nograb: the replacements (PS Vita default); game: the GrabPass shaders
//   -rub-blend-gains <b> <d>      Overlay's gains above and below mid grey (default 0.9 1)
// Each replacement made logs a RUB_BLEND line.
// Normal on a particle system, on every platform and with either -rub-blend (bugs (5)): the game asks for
// Shader.Find("Legacy Shaders/Particles/Additive"), Unity 6's name of the built-in Particles/Additive (fileID 200).
// Unity 2018.2's unity_builtin_extra names that shader "Particles/Additive", so the find came back null and
// new Material(null) threw ArgumentNullException (shader) at every EyesTreeLevel load
// (Scene_Particle_DustInAir_Particle_Main, the game's only Normal blend effect), and the effect's OnEnable stopped
// there. Replace gives the effect the same built-in shader under its 2018.2 name.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class BlendModesVita
    {
        // BlendModes' enums, by value.
        static readonly string[] ObjectTypes = { "Unknown", "UIDefault", "UIDefaultFont", "SpriteDefault", "MeshDefault", "ParticleDefault" };
        static readonly string[] RenderModes = { "Grab", "UnifiedGrab", "Framebuffer" };
        static readonly string[] Modes =
        {
            "Normal", "Darken", "Multiply", "ColorBurn", "LinearBurn", "DarkerColor", "Lighten", "Screen", "ColorDodge",
            "LinearDodge", "LighterColor", "Overlay", "SoftLight", "HardLight", "VividLight", "LinearLight", "PinLight",
            "HardMix", "Difference", "Exclusion", "Subtract", "Divide",
        };
        const int UIDefault = 1, UIDefaultFont = 2, SpriteDefault = 3, ParticleDefault = 5;
        const string Overlay2x = "BlendModes/ParticleDefault/Overlay2xMultiply";

        static bool on;
        static float brighten = 0.9f, darken = 1f;
        static readonly Dictionary<int, Material> cached = new Dictionary<int, Material>();
        static readonly HashSet<int> logged = new HashSet<int>();

        static bool installed;

        // From Diag.Install, or from the first call the rewritten code makes (the first scene's objects start before Diag).
        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            on = RubFlags.Value(args, "-rub-blend", "nograb", "game") == "nograb";
            brighten = RubFlags.NumberAt(args, "-rub-blend-gains", 1, brighten);
            darken = RubFlags.NumberAt(args, "-rub-blend-gains", 2, darken);
            Debug.Log("RUB_BLEND " + (on ? "nograb, Overlay gains " + brighten.ToString(CultureInfo.InvariantCulture) + " " +
                                           darken.ToString(CultureInfo.InvariantCulture) : "game"));
        }

        // The shader (and Overlay2xMultiply's gains) for a mode, or null for the game's.
        static string ShaderFor(int objectType, int mode, out float up, out float down)
        {
            up = brighten;
            down = darken;
            string name = Modes[mode];
            bool light = name == "Overlay" || name == "SoftLight" || name == "HardLight" || name == "VividLight" || name == "LinearLight" ||
                         name == "PinLight" || name == "HardMix";
            if (objectType == UIDefault || objectType == UIDefaultFont)
                return objectType == UIDefault && (name == "Overlay" || name == "SoftLight" || name == "HardLight") ? "BlendModes/UIDefault/HardLightNoGrab" : null;
            if (objectType != SpriteDefault && objectType != ParticleDefault) return null;  // meshes may have no vertex colours
            if (light)
            {
                if (name == "SoftLight") up = down = 0.6f;
                else if (name != "Overlay") up = down = 1f;
                return Overlay2x;
            }
            switch (name)
            {
                case "Darken":
                case "Multiply":
                case "ColorBurn":
                case "LinearBurn":
                case "DarkerColor":
                    return "RubVita/BlendMultiply";
                case "Lighten":
                case "Screen":
                case "ColorDodge":
                case "LighterColor":
                    return "RubVita/BlendScreen";
                case "LinearDodge":
                    return "BlendModes/ParticleDefault/LinearDodgeAdditive";
            }
            return null;  // Normal (the game's Sprites/Default), Difference, Exclusion, Subtract, Divide
        }

        // BlendMaterials.GetMaterial's start (ObjectType, RenderMode, BlendMode): a material without a grab, or null for
        // the game's. Sprites and UI share one per mode, as the game's do; meshes and particles get one each, which
        // the game's GetSharedMaterial gives their texture and tint and keeps.
        public static Material Replace(int objectType, int renderMode, int blendMode)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (blendMode == 0 && objectType == ParticleDefault) return NormalParticles();
            if (!on || blendMode <= 0 || blendMode >= Modes.Length || objectType < 0 || objectType >= ObjectTypes.Length) return null;
            float up, down;
            string shaderName = ShaderFor(objectType, blendMode, out up, out down);
            if (shaderName == null) return null;
            bool shared = objectType != ParticleDefault;
            int key = objectType * 64 + blendMode;
            Material material;
            if (shared && cached.TryGetValue(key, out material) && material != null) return material;
            Shader shader = Shader.Find(shaderName);
            if (logged.Add(key))
                Debug.Log("RUB_BLEND " + ObjectTypes[objectType] + "/" + Modes[blendMode] + "/" + RenderModes[Mathf.Clamp(renderMode, 0, 2)] + " -> " +
                          (shader == null ? shaderName + " MISSING, the game's" : shaderName));
            if (shader == null) return null;
            material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave, name = "RubVita " + Modes[blendMode] };
            if (shaderName == Overlay2x)
            {
                material.SetFloat("_BrightenGain", up);
                material.SetFloat("_DarkenGain", down);
            }
            if (shared) cached[key] = material;
            return material;
        }

        // The game's Normal particle material (BlendMaterials.GetMaterial: new Material(Shader.Find("Legacy Shaders/Particles/Additive"))
        // with HideAndDontSave), on the shader's 2018.2 name; null (the game's own code) when the Unity 6 name resolves.
        static Material NormalParticles()
        {
            if (Shader.Find("Legacy Shaders/Particles/Additive") != null) return null;
            Shader shader = Shader.Find("Particles/Additive");
            if (logged.Add(ParticleDefault * 64))
                Debug.Log("RUB_BLEND ParticleDefault/Normal -> " + (shader == null ? "Particles/Additive MISSING, the game's" : "Particles/Additive (2018.2's name of Legacy Shaders/Particles/Additive)"));
            if (shader == null) return null;
            return new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }
    }
}

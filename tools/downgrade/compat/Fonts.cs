using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

// fonts: the full Chinese/Japanese (Cubic_11_1) and Korean (fusion-pixel) TextMeshPro fonts load only for the
// languages that need them (tools/downgrade/font_rules.py; docs/performance.md, Memory). The scenes reference
// cut-down copies of the two that hold what the other languages draw; Assets/Resources/RubFonts has the game's
// fonts and fonts.txt (which language needs which full font, and the characters only each full font has).
// - Language: first thing in I2 Localization's LocalizationManager.SetLanguageAndCode (rewriter/Fonts.cs), so on
//   every language change, the options menu's and I2's startup language (the saved one, else the system's): the full
//   fonts the language needs are loaded from Resources and added to TextMeshPro's global fallback list
//   (TMP_Settings.fallbackFontAssets), which TextMeshPro searches after a text's own font and its fallbacks. A
//   character outside the cut fonts is in no other font, so the full font draws it, with the same glyph as the game.
//   They stay loaded until the player quits: a language switched away from keeps its fonts until a restart, and
//   TextMeshPro caches each character it found in them in the texts' font assets, which unloading would break.
// - Missing: first thing in TMP_Text.DoMissingGlyphCallback, for a character no loaded font has (it draws as a box
//   this once). When a full font has it, that font is loaded and the text redrawn on the next canvas update;
//   otherwise it is logged once (RUB_FONTS missing).
// - -rub-language <code>: sets I2's language (LocalizationManager.CurrentLanguageCode) when RubCompat starts (after the
//   first scene loads), as the options menu does; I2 saves it as the menu's choice (PlayerPrefs "I2 Language").
// - English only (fonts.txt's "english <code> <name>" line; the PS Vita build, RUB_FONTS_ENGLISH=on in font_rules.py):
//   the fonts hold only what English draws, so Language makes every language change English: I2's startup language
//   (the saved choice, else the system's: Russian on the console), the options menu and -rub-language. The options
//   menu's language button does nothing (LanguageLocked, first in GameSettingPaper.ChangeLanguage; rewriter
//   LockLanguageMenu). Without the line (other platforms) nothing changes.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Fonts
    {
        const string Data = "RubFonts/fonts";
        const int MaxReported = 40;

        sealed class Full
        {
            public string Path, Name;
            public int[] Only = new int[0];  // ranges, first and last, sorted
            public UnityEngine.Object Asset;
            public bool Failed;

            public bool Has(int unicode)
            {
                int lo = 0, hi = Only.Length / 2 - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    if (unicode < Only[2 * mid]) hi = mid - 1;
                    else if (unicode > Only[2 * mid + 1]) lo = mid + 1;
                    else return true;
                }
                return false;
            }
        }

        static List<Full> fulls;
        static Dictionary<string, string[]> needs;
        static string englishCode, englishName;  // fonts.txt's english line: the only language there is
        static readonly HashSet<int> reported = new HashSet<int>();
        static readonly List<Behaviour> redraw = new List<Behaviour>();
        static bool redrawHooked;

        // -rub-language <code> (Diag.Install).
        internal static void Install(string[] args)
        {
            string code = RubFlags.Value(args, "-rub-language");
            if (code == null) return;
            Type manager = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                if ((manager = assembly.GetType("I2.Loc.LocalizationManager")) != null) break;
            PropertyInfo property = manager != null ? manager.GetProperty("CurrentLanguageCode", BindingFlags.Public | BindingFlags.Static) : null;
            if (property == null)
            {
                Debug.Log("RUB_FONTS -rub-language " + code + ": no I2 LocalizationManager.CurrentLanguageCode");
                return;
            }
            Debug.Log("RUB_FONTS -rub-language " + code + " (was " + property.GetValue(null, null) + ")");
            property.SetValue(null, code, null);
        }

        // I2's SetLanguageAndCode(name, code, ...): English only, the language made English; else the full fonts this
        // language needs, into TextMeshPro's fallbacks.
        public static void Language(ref string name, ref string code, IList fallbacks)
        {
            try
            {
                if (!Read()) return;
                if (englishCode != null)
                {
                    if (code != englishCode || name != englishName)
                        Debug.Log("RUB_FONTS language " + name + " (" + code + ") -> " + englishName + " (" + englishCode + "): English only");
                    else
                        Debug.Log("RUB_FONTS language " + code + ": English only");
                    name = englishName;
                    code = englishCode;
                    return;
                }
                string[] paths = null;
                bool known = code != null && needs.TryGetValue(code, out paths);
                if (!known) paths = fulls.ConvertAll(f => f.Path).ToArray();  // a language fonts.txt doesn't list: all of them
                var loaded = new List<string>();
                foreach (Full full in fulls)
                    if (Array.IndexOf(paths, full.Path) >= 0 && Load(full, fallbacks)) loaded.Add(full.Path);
                Debug.Log("RUB_FONTS language " + code + (known ? "" : " (not in fonts.txt)") + ": " +
                          (paths.Length == 0 ? "the cut fonts" : "full " + string.Join(", ", paths)) +
                          (loaded.Count > 0 ? "; loaded " + string.Join(", ", loaded.ToArray()) : "") + "; " + Loaded() + " in the fallbacks");
            }
            catch (Exception e)
            {
                Debug.Log("RUB_FONTS language " + code + " failed: " + e);
            }
        }

        // GameSettingPaper.ChangeLanguage: true (the button does nothing) when the build is English only.
        public static bool LanguageLocked()
        {
            try
            {
                return Read() && englishCode != null;
            }
            catch (Exception e)
            {
                Debug.Log("RUB_FONTS LanguageLocked failed: " + e);
                return false;
            }
        }

        // TMP_Text.DoMissingGlyphCallback(unicode, ...): text has a character no font it searched has.
        public static void Missing(int unicode, Behaviour text, IList fallbacks)
        {
            try
            {
                if (!Read()) return;
                Full full = fulls.Find(f => f.Has(unicode));
                if (full != null && full.Asset == null && !full.Failed)
                {
                    Load(full, fallbacks);
                    Debug.Log("RUB_FONTS U+" + unicode.ToString("X4") + " in " + Name(text) + ": loaded " + full.Path + "; " + Loaded() + " in the fallbacks");
                    if (full.Asset != null && text != null)
                    {
                        redraw.Add(text);
                        if (!redrawHooked)
                        {
                            redrawHooked = true;
                            Canvas.willRenderCanvases += Redraw;
                        }
                    }
                    return;
                }
                if (reported.Count < MaxReported && reported.Add(unicode))
                    Debug.Log("RUB_FONTS missing U+" + unicode.ToString("X4") + " in " + Name(text) +
                              (full != null ? " (in " + full.Name + ", " + (full.Failed ? "which failed to load" : "loaded") + ")" : " (in no font)"));
            }
            catch (Exception e)
            {
                Debug.Log("RUB_FONTS missing U+" + unicode.ToString("X4") + " failed: " + e);
            }
        }

        // The texts that drew a box before their font loaded, redrawn (Graphic.SetAllDirty) outside the canvas rebuild
        // that found it, where a text can't register for another.
        static void Redraw()
        {
            if (redraw.Count == 0) return;
            Behaviour[] texts = redraw.ToArray();
            redraw.Clear();
            foreach (Behaviour text in texts)
                if (text != null) text.SendMessage("SetAllDirty", SendMessageOptions.DontRequireReceiver);
        }

        static bool Load(Full full, IList fallbacks)
        {
            if (full.Asset == null && !full.Failed)
            {
                full.Asset = Resources.Load(full.Path);
                full.Failed = full.Asset == null;
                if (full.Failed) Debug.Log("RUB_FONTS " + full.Path + " not in Resources");
            }
            if (full.Asset == null || fallbacks == null || fallbacks.Contains(full.Asset)) return false;
            // In fonts.txt's order: after the full fonts before it, before the game's own fallbacks (none in this game).
            int at = 0;
            foreach (Full other in fulls)
            {
                if (other == full) break;
                if (other.Asset != null && fallbacks.Contains(other.Asset)) at = fallbacks.IndexOf(other.Asset) + 1;
            }
            fallbacks.Insert(at, full.Asset);
            return true;
        }

        static string Loaded()
        {
            int n = 0;
            foreach (Full full in fulls) if (full.Asset != null) n++;
            return n + " of " + fulls.Count + " full fonts";
        }

        static string Name(Behaviour text)
        {
            return text == null ? "?" : text.name;
        }

        // fonts.txt: "full <path> <font>", "only <path> <ranges>", "lang <code> <name> <paths,>", "english <code> <name>".
        // False (said once) without it.
        static bool Read()
        {
            if (fulls != null) return needs != null;
            fulls = new List<Full>();
            TextAsset data = Resources.Load<TextAsset>(Data);
            if (data == null)
            {
                Debug.Log("RUB_FONTS no " + Data + " in Resources: the game's fonts as they are");
                return false;
            }
            needs = new Dictionary<string, string[]>();
            foreach (string raw in data.text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                string[] fields = line.Split('\t');
                if (fields[0] == "full" && fields.Length >= 3)
                    fulls.Add(new Full { Path = fields[1], Name = fields[2] });
                else if (fields[0] == "only" && fields.Length >= 3)
                {
                    Full full = fulls.Find(f => f.Path == fields[1]);
                    if (full != null) full.Only = Ranges(fields[2]);
                }
                else if (fields[0] == "lang" && fields.Length >= 3)
                    needs[fields[1]] = fields.Length > 3 && fields[3].Length > 0 ? fields[3].Split(',') : new string[0];
                else if (fields[0] == "english" && fields.Length >= 3)
                {
                    englishCode = fields[1];
                    englishName = fields[2];
                }
            }
            return true;
        }

        static int[] Ranges(string text)
        {
            var values = new List<int>();
            foreach (string part in text.Split(','))
            {
                if (part.Length == 0) continue;
                int dash = part.IndexOf('-');
                values.Add(int.Parse(dash < 0 ? part : part.Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                values.Add(int.Parse(dash < 0 ? part : part.Substring(dash + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            return values.ToArray();
        }
    }
}

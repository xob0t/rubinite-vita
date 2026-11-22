using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// The PS Vita's low-quality preset (perf6; docs/performance.md, "Round 6: the low preset").
// The fights are bound by the main thread, and its rendering part is per camera and per renderer (cull, sort, command
// building: about 20 us a renderer, 0.7 ms a camera on the console), so the preset draws less: fewer cameras, fewer
// renderers, fewer particles. It changes the picture, never what the game does: actors, attacks, hazards and their
// telegraphs, hit effects and the HUD stay; decoration goes.
// No MonoBehaviour of its own (a code module works on any data build): scene loads through SceneManager.sceneLoaded,
// the rest through Application.onBeforeRender (after LateUpdate, before the cameras).
//
//   -rub-low on|off|<parts>   the preset: 'on' is the PS Vita's set (LowDefault below), 'off' nothing, or parts
//                            joined by ',':
//     grass                  2DxFX GrassFX sprites (Beast 176, EyesTree 134+32) off, their _2dxFX_GrassFX scripts too.
//     light-flat, light-off  LightMaskCamera off (a camera that culls and sorts 30-135 light masks into LightingMap
//                            every frame or two) and the renderers only it draws. flat: the level's darkness LUT
//                            (AmplifyColor_Dark's effect, folded into the main camera) gets a constant mask instead
//                            (-rub-low-flat <0-1>, the share of the LUT; default 0.5), a flat tint; off: no darkness
//                            pass at all (the main camera draws straight to the screen).
//     glow                   the lights' glow sprites in the world (BlendModeEffect or a BlendModes shader, named
//                            light/glow/fade) off, with their BlendModeEffect scripts.
//     ambient                ambient particle systems (dust, clouds, floating light motes, ambient smoke: by name,
//                            AmbientParticle below) stopped and hidden.
//     particles              every other particle system: at most half its particles (-rub-low-share), half the
//                            emission rate, no noise, collision, trail or light module.
//   -rub-one-camera on|flat  the one-camera parts (light-off or light-flat, ui, aim, masks), alone or with -rub-low's:
//     ui                     UICamera off; the Main Camera draws its layer (5: FocusItem rings, world-space HUD canvases;
//                            the HUD's root canvases are Screen Space - Overlay and need no camera).
//     aim                    the aiming's MaskCamera and AmplifyColor (grey LUT outside the aim) kept off; aiming works.
//     masks                  PlagueRoot's ShadowInWater/ShadowInPlatform mask cameras off with the shadows drawn from them;
//                            PoisonGroundMaskCamera (the poison ground, a hazard) every 6th frame.
//   -rub-low-report          log what each part found, by key ('Name@SortingLayer/Shader', RUB_LOW found), at each scan,
//                            and the camera rig, root canvases and UI-layer renderers.
// Also an -rub-ab switch (MultiRun's 'low'): low=off/on, low=off/grass,light-off, ... Each change reverts what the
// preset did and applies the new set, so either set costs the same scan.
// Scans: 1, 3, 6 and 12 s after a scene loads (pooled objects, inactive ones too: the pools fill at the fight scene's
// start), over the loaded scenes and DontDestroyOnLoad's (the player, the HUD): 40 ms on Windows, several hundred on
// Vita3K, so not during the fight. Between them, every 2 s, only the cameras and what the game turned back on.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Low
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        // one camera: the main camera alone draws the world and the HUD (the user's ask, 2026-11-22)
        const string OneCamera = "light-off,ui,aim,masks", OneCameraFlat = "light-flat,ui,aim,masks";
        const string LowDefault = OneCamera + ",grass,glow,ambient,particles";

        static bool installed, hooked, report;
        static string partsText = "off";
        static bool grass, glow, ambient, particles, ui, aim, maskCams;
        static string light = "game";  // game | flat | off
        static float flat = 0.5f, share = 0.5f;
        static GameObject anchor;      // DontDestroyOnLoad's scene

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            report = RubFlags.Has(args, "-rub-low-report");
            flat = Mathf.Clamp01(RubFlags.Number(args, "-rub-low-flat", 0.5f));
            share = Mathf.Clamp(RubFlags.Number(args, "-rub-low-share", 0.5f), 0.05f, 1f);
            string value = RubFlags.Value(args, "-rub-low", "off", "off");
            // -rub-one-camera on|flat|off: the one-camera parts, alone or added to -rub-low's
            string one = RubFlags.Value(args, "-rub-one-camera");
            if (one == "on" || one == "flat")
            {
                string cams = one == "on" ? "one-camera" : "one-camera-flat";
                value = value == "off" || value == "game" ? cams : value + "," + cams;
            }
            if (!Parse(value))
            {
                Debug.Log("RUB_LOW refused: -rub-low on|off|<parts> (one-camera, one-camera-flat, light-flat, light-off, ui, aim, masks, grass, glow, ambient, particles), not '" + value + "'");
                Parse("off");
            }
            Debug.Log("RUB_LOW preset " + Describe() + (report ? ", report on" : ""));
            if (partsText != "off" || report) Hook();
        }

        static void Hook()
        {
            if (hooked) return;
            hooked = true;
            anchor = new GameObject("RubLow");
            Object.DontDestroyOnLoad(anchor);
            SceneManager.sceneLoaded += (scene, mode) => Loaded(scene);
            Application.onBeforeRender += Tick;
            Schedule(Time.realtimeSinceStartup + 1f);
        }

        static string Describe()
        {
            return partsText == "off" ? "off" : partsText + " (particles share " + share.ToString("0.##", Inv) + (light == "flat" ? ", flat mask " + flat.ToString("0.##", Inv) : "") + ")";
        }

        static bool Parse(string value)
        {
            bool g = false, w = false, a = false, p = false, u = false, m = false, k = false;
            string l = "game";
            string text = value == "on" ? LowDefault : value.Replace('_', '-');  // one_camera: the runner's A/B values take no '-'
            text = text.Replace("one-camera-flat", OneCameraFlat).Replace("one-camera", OneCamera);
            if (text != "off" && text != "game")
                foreach (string part in text.Split(','))
                    switch (part)
                    {
                        case "grass": g = true; break;
                        case "glow": w = true; break;
                        case "ambient": a = true; break;
                        case "particles": p = true; break;
                        case "light-flat": l = "flat"; break;
                        case "light-off": l = "off"; break;
                        case "ui": u = true; break;
                        case "aim": m = true; break;
                        case "masks": k = true; break;
                        default: return false;
                    }
            grass = g; glow = w; ambient = a; particles = p; light = l; ui = u; aim = m; maskCams = k;
            partsText = text == "game" ? "off" : value;
            return true;
        }

        // ---- -rub-ab low=<a>/<b> ----

        internal static bool AbSet(string value)
        {
            string had = partsText;
            RevertAll();
            if (!Parse(value))
            {
                Parse(had);
                ScanAll("ab");
                return false;
            }
            if (partsText != "off") Hook();
            ScanAll("ab");
            return true;
        }

        internal static string AbRead()
        {
            return partsText;
        }

        // ---- scans ----

        static readonly List<float> due = new List<float>();
        static float nextPeriodic;

        static void Schedule(float at)
        {
            due.Add(at);
        }

        static void Loaded(Scene scene)
        {
            if (scene.name == "SceneTransition") return;
            float now = Time.realtimeSinceStartup;
            Schedule(now + 1f);
            Schedule(now + 3f);
            Schedule(now + 6f);
            Schedule(now + 12f);
        }

        static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            bool scan = false;
            for (int i = due.Count - 1; i >= 0; i--)
                if (now >= due[i])
                {
                    due.RemoveAt(i);
                    scan = true;
                }
            if (scan) ScanAll(null);
            else if (now >= nextPeriodic)
            {
                // the game's own switches between the load's scans: cameras made or turned on, what it re-enabled
                nextPeriodic = now + 2f;
                if (light != "game" || ui || aim || maskCams) ScanCameras();
                Reassert();
            }
            if (offCameras.Count > 0 || uiFolds.Count > 0 || poisonCameras.Count > 0) KeepCameras();
        }

        static readonly List<Renderer> renderers = new List<Renderer>();
        static readonly List<ParticleSystem> systems = new List<ParticleSystem>();
        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();
        static readonly Dictionary<string, Dictionary<string, int>> found = new Dictionary<string, Dictionary<string, int>>();

        static readonly Dictionary<string, string> samples = new Dictionary<string, string>();

        static void Found(string part, Component c)
        {
            if (!report) return;
            Renderer r = c as Renderer ?? c.GetComponent<Renderer>();
            string key = r != null ? Perf3.Key(r) : c.name;
            if (!samples.ContainsKey(part + key)) samples[part + key] = Hierarchy.Path(c.transform, 3) + (c.gameObject.activeInHierarchy ? "" : "(inactive)");
            Dictionary<string, int> keys;
            if (!found.TryGetValue(part, out keys)) found[part] = keys = new Dictionary<string, int>();
            int n;
            keys.TryGetValue(key, out n);
            keys[key] = n + 1;
        }

        static void ScanAll(string why)
        {
            float t0 = Time.realtimeSinceStartup;
            int before = Changed();
            found.Clear();
            ScanCameras();
            Reassert();
            for (int i = 0; i < SceneManager.sceneCount; i++) ScanScene(SceneManager.GetSceneAt(i));
            if (anchor != null) ScanScene(anchor.scene);
            int after = Changed();
            if (why != null || after != before || report)
            {
                var line = new StringBuilder("RUB_LOW scan ").Append(why ?? "load").Append(' ').Append(partsText).Append(": ")
                    .Append(offRenderers.Count).Append(" renderers off, ").Append(offBehaviours.Count).Append(" scripts off, ")
                    .Append(cut.Count).Append(" systems cut, ").Append(stopped.Count).Append(" stopped, ")
                    .Append(offCameras.Count + uiFolds.Count).Append(" cameras off (").Append(uiFolds.Count).Append(" UI into the main), ").Append(masks.Count).Append(" masks flat (")
                    .Append(((Time.realtimeSinceStartup - t0) * 1000f).ToString("F1", Inv)).Append(" ms)");
                Debug.Log(line.ToString());
            }
            if (!report) return;
            ReportRig();
            foreach (KeyValuePair<string, Dictionary<string, int>> part in found)
            {
                var pairs = new List<KeyValuePair<string, int>>(part.Value);
                pairs.Sort((a, b) => b.Value.CompareTo(a.Value));
                var line = new StringBuilder("RUB_LOW found ").Append(part.Key).Append(' ').Append(pairs.Count).Append(" keys:");
                for (int i = 0; i < pairs.Count && i < 40; i++)
                {
                    string sample;
                    samples.TryGetValue(part.Key + pairs[i].Key, out sample);
                    line.Append(' ').Append(pairs[i].Key).Append('=').Append(pairs[i].Value).Append('[').Append(sample).Append(']');
                }
                Debug.Log(line.ToString());
            }
        }

        // what the game turned back on since: off again (a renderer it toggles, a system it plays)
        static void Reassert()
        {
            foreach (Renderer r in offRenderers) if (r != null && r.enabled) r.enabled = false;
            foreach (Behaviour b in offBehaviours) if (b != null && b.enabled) b.enabled = false;
            foreach (Stopped s in stopped)
                if (s.renderer != null && s.renderer.enabled) s.renderer.enabled = false;
        }

        // -rub-low-report: the cameras (on or off), the root canvases by render mode and camera, the UI layer's renderers
        static void ReportRig()
        {
            var line = new StringBuilder("RUB_LOW cameras:");
            foreach (Camera c in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (c == null || !c.gameObject.scene.IsValid()) continue;
                line.Append(' ').Append(Hierarchy.Path(c.transform, 2)).Append('[').Append(c.enabled && c.gameObject.activeInHierarchy ? "on" : "off")
                    .Append(" d=").Append(c.depth.ToString("0.#", Inv)).Append(" m=0x").Append(c.cullingMask.ToString("x"))
                    .Append(c.orthographic ? " o=" + c.orthographicSize.ToString("0.##", Inv) : " persp")
                    .Append(" at=").Append(c.transform.position.x.ToString("0.#", Inv)).Append(',').Append(c.transform.position.y.ToString("0.#", Inv))
                    .Append(c.targetTexture != null ? " rt=" + c.targetTexture.name : "").Append(" clear=").Append(c.clearFlags).Append(']');
            }
            Debug.Log(line.ToString());
            line = new StringBuilder("RUB_LOW canvases:");
            foreach (Canvas c in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (c == null || !c.gameObject.scene.IsValid() || !c.isRootCanvas) continue;
                line.Append(' ').Append(Hierarchy.Path(c.transform, 2)).Append('[').Append(c.enabled && c.gameObject.activeInHierarchy ? "on" : "off")
                    .Append(' ').Append(c.renderMode).Append(c.worldCamera != null ? " cam=" + c.worldCamera.name : "")
                    .Append(" layer=").Append(c.sortingLayerName).Append(" order=").Append(c.sortingOrder).Append(" plane=").Append(c.planeDistance.ToString("0.##", Inv))
                    .Append(" go=").Append(c.gameObject.layer).Append(']');
            }
            Debug.Log(line.ToString());
            line = new StringBuilder("RUB_LOW ui-layer renderers:");
            int n = 0;
            foreach (Renderer r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r == null || !r.gameObject.scene.IsValid() || r.gameObject.layer != 5) continue;
                if (++n > 40) break;
                line.Append(' ').Append(Hierarchy.Path(r.transform, 4)).Append('[').Append(r.GetType().Name).Append(r.enabled && r.gameObject.activeInHierarchy ? " on" : " off")
                    .Append(" canvas=").Append(r.GetComponentInParent<Canvas>() != null ? "y" : "n").Append(']');
            }
            Debug.Log(line.ToString());
        }

        static int Changed()
        {
            return offRenderers.Count + offBehaviours.Count + cut.Count + stopped.Count + masks.Count;
        }

        static void ScanScene(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (grass || glow || maskTargets.Count > 0 || report)
                {
                    root.GetComponentsInChildren(true, renderers);
                    foreach (Renderer r in renderers) Renderer_(r);
                    renderers.Clear();
                }
                if (ambient || particles || report)
                {
                    root.GetComponentsInChildren(true, systems);
                    foreach (ParticleSystem ps in systems) System_(ps);
                    systems.Clear();
                }
            }
        }

        // ---- renderers: grass, the light masks, the glows ----

        static readonly List<Renderer> offRenderers = new List<Renderer>();
        static readonly HashSet<int> offIds = new HashSet<int>();
        static readonly List<Behaviour> offBehaviours = new List<Behaviour>();
        static readonly HashSet<int> offBehaviourIds = new HashSet<int>();
        static int lightOnlyLayers;  // layers LightMaskCamera draws and the main camera doesn't

        static void Renderer_(Renderer r)
        {
            if (r == null || offIds.Contains(r.GetInstanceID())) return;
            Material m = r.sharedMaterial;
            string shader = m != null && m.shader != null ? m.shader.name : "";
            if (shader == "2DxFX/Standard/GrassFX")
            {
                Found("grass", r);
                if (grass)
                {
                    Off(r);
                    OffScripts(r.gameObject, "_2dxFX_GrassFX");
                }
                return;
            }
            if (lightOnlyLayers != 0 && (lightOnlyLayers & (1 << r.gameObject.layer)) != 0)
            {
                Found("light", r);  // with LightMaskCamera off nothing draws them: left as they are
                return;
            }
            if (maskTargets.Count > 0 && m != null && m.HasProperty("_MaskTex") && maskTargets.Contains(m.GetTexture("_MaskTex")))
            {
                Found("masks", r);
                Off(r);  // a shadow drawn from a mask that no longer updates
                return;
            }
            if (IsGlow(r, shader))
            {
                Found("glow", r);
                if (glow)
                {
                    Off(r);
                    OffScripts(r.gameObject, "BlendModeEffect");
                }
            }
        }

        // A light's glow: a sprite with a blend mode (BlendModeEffect, a BlendModes shader) or the plain glow textures,
        // named as a light. Not under a Canvas (the HUD), not a particle system (attacks' flashes).
        static bool IsGlow(Renderer r, string shader)
        {
            string name = r.name;
            // render's static sprite meshes of glows (Nestling's 211 candle glows: RubStatic_Light)
            if (r is MeshRenderer && name.StartsWith("RubStatic_") && !Contains(name, "mask"))
                return Contains(name, "light") || Contains(name, "glow") || Contains(name, "fade");
            if (!(r is SpriteRenderer) || r.gameObject.layer == 5) return false;
            bool named = Contains(name, "light") || Contains(name, "glow") || Contains(name, "fade_circle") || Contains(name, "FadeCircle");
            if (!named || Contains(name, "mask")) return false;  // masks: the scene transition's (TransitionObj/MaskCamera), the lights'
            for (Transform t = r.transform.parent; t != null; t = t.parent)
                if (t.GetComponent<Camera>() != null) return false;  // drawn by a camera of its own (the transition's)
            if (shader.StartsWith("BlendModes/")) return true;
            if (Has(r.gameObject, "BlendModeEffect")) return true;
            var sr = (SpriteRenderer)r;
            string sprite = sr.sprite != null ? sr.sprite.name : "";
            return Contains(sprite, "light_fade") || Contains(sprite, "fade_circle") || Contains(sprite, "light_mask");
        }

        static bool Contains(string text, string part)
        {
            return text.IndexOf(part, System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool Has(GameObject go, string typeName)
        {
            go.GetComponents(behaviours);
            bool has = false;
            foreach (MonoBehaviour b in behaviours)
                if (b != null && b.GetType().Name == typeName) has = true;
            behaviours.Clear();
            return has;
        }

        static void Off(Renderer r)
        {
            if (!r.enabled) return;  // the game's own off: leave it to the game
            r.enabled = false;
            offRenderers.Add(r);
            offIds.Add(r.GetInstanceID());
        }

        static void OffScripts(GameObject go, string typeName)
        {
            go.GetComponents(behaviours);
            foreach (MonoBehaviour b in behaviours)
            {
                if (b == null || !b.enabled || b.GetType().Name != typeName || offBehaviourIds.Contains(b.GetInstanceID())) continue;
                b.enabled = false;
                offBehaviours.Add(b);
                offBehaviourIds.Add(b.GetInstanceID());
            }
            behaviours.Clear();
        }

        // ---- the light mask camera and the darkness pass ----

        static readonly List<Camera> offCameras = new List<Camera>();     // kept off each frame
        static readonly List<Camera> poisonCameras = new List<Camera>();  // drawn every PoisonEvery-th frame
        const int PoisonEvery = 6;
        static readonly List<Texture> maskTargets = new List<Texture>();  // the off mask cameras' textures
        sealed class UiFold
        {
            internal Camera ui, main;
            internal int added;  // the layers the main camera got
        }
        static readonly List<UiFold> uiFolds = new List<UiFold>();

        static void KeepOff(Camera c)
        {
            if (!offCameras.Contains(c)) offCameras.Add(c);
            if (c.enabled) c.enabled = false;
        }
        sealed class Mask
        {
            internal Behaviour effect;
            internal Texture texture;
        }
        static readonly List<Mask> masks = new List<Mask>();
        static Texture2D flatTexture;

        static void ScanCameras()
        {
            Camera main = FrameCosts.MainCamera();
            foreach (Camera c in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (c == null || !c.gameObject.scene.IsValid()) continue;  // prefabs, not in a scene
                string parent = c.transform.parent != null ? c.transform.parent.name : "";
                if (c.name == "LightMaskCamera")
                {
                    if (main != null) lightOnlyLayers |= c.cullingMask & ~main.cullingMask;
                    if (light != "game") KeepOff(c);
                }
                else if (c.name == "UICamera" && ui && c.targetTexture == null && c.transform.parent != null)
                {
                    // the HUD's camera: a child of the main camera with its view (same place and size), drawing layer 5 (the
                    // FocusItem rings, the world-space canvases, the knife count) after the darkness pass; the main camera
                    // draws that layer itself (its sorting layer UI sorts on top), the UI camera stays off. The HUD's root
                    // canvases are Screen Space - Overlay and need no camera.
                    Camera owner = c.transform.parent.GetComponent<Camera>();
                    if (owner == null || owner.targetTexture != null || uiFolds.Exists(f => f.ui == c)) continue;
                    var fold = new UiFold { ui = c, main = owner, added = c.cullingMask & ~owner.cullingMask };
                    owner.cullingMask |= fold.added;
                    uiFolds.Add(fold);
                    if (c.enabled) c.enabled = false;
                }
                else if (aim && (c.name == "MaskCamera" || c.name == "AmplifyColor") && parent.StartsWith("AimingEffectCore"))
                    KeepOff(c);  // the aiming's grey LUT and its mask: only while she aims (AimingEffectGate); aiming itself stays
                else if (maskCams && (c.name == "ShadowInWaterMaskCamera" || c.name == "ShadowInPlatformMaskCamera"))
                {
                    KeepOff(c);  // PlagueRoot's water and platform shadows: decoration, their renderers go too
                    if (c.targetTexture != null && !maskTargets.Contains(c.targetTexture)) maskTargets.Add(c.targetTexture);
                }
                else if (maskCams && c.name == "PoisonGroundMaskCamera")
                {
                    if (!poisonCameras.Contains(c)) poisonCameras.Add(c);  // the poison ground is a hazard: kept, at 1/6 of the frames
                }
                else if (c.name == "AmplifyColor_Dark" && light != "game")
                {
                    MonoBehaviour effect = null;
                    c.GetComponents(behaviours);
                    foreach (MonoBehaviour b in behaviours)
                        if (b != null && b.GetType().Name == "AmplifyColorEffect") effect = b;
                    behaviours.Clear();
                    if (effect == null) continue;
                    if (light == "off")
                    {
                        if (effect.enabled && !offBehaviourIds.Contains(effect.GetInstanceID()))
                        {
                            effect.enabled = false;
                            offBehaviours.Add(effect);
                            offBehaviourIds.Add(effect.GetInstanceID());
                        }
                        // the dark camera itself, when not folded into the main camera (-rub-dark-fold off)
                        if (c.enabled) KeepOff(c);
                    }
                    else if (light == "flat" && !masks.Exists(x => x.effect == effect))
                    {
                        var field = effect.GetType().GetField("MaskTexture");
                        if (field == null) continue;
                        if (flatTexture == null)
                        {
                            flatTexture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                            var grey = new Color(flat, flat, flat, flat);
                            var pixels = new Color[16];
                            for (int i = 0; i < 16; i++) pixels[i] = grey;
                            flatTexture.SetPixels(pixels);
                            flatTexture.Apply(false, true);
                            flatTexture.name = "RubLowFlatMask";
                        }
                        masks.Add(new Mask { effect = effect, texture = field.GetValue(effect) as Texture });
                        field.SetValue(effect, flatTexture);
                    }
                }
            }
            // with no darkness pass the main camera's fold is a plain copy: off too
            if (light == "off" && main != null)
            {
                var fold = main.GetComponent<DarkFold>();
                if (fold != null && fold.enabled && !offBehaviourIds.Contains(fold.GetInstanceID()))
                {
                    fold.enabled = false;
                    offBehaviours.Add(fold);
                    offBehaviourIds.Add(fold.GetInstanceID());
                }
            }
        }

        // the game turns its cameras on in LateUpdate (SwitchLightMaskCameraThrottle, FrameCosts' throttle, AimingEffectGate),
        // and a camera's culling mask is the game's to change: put both back before drawing
        static void KeepCameras()
        {
            for (int i = offCameras.Count - 1; i >= 0; i--)
            {
                Camera c = offCameras[i];
                if (c == null) offCameras.RemoveAt(i);
                else if (c.enabled) c.enabled = false;
            }
            for (int i = uiFolds.Count - 1; i >= 0; i--)
            {
                UiFold f = uiFolds[i];
                if (f.ui == null || f.main == null) { uiFolds.RemoveAt(i); continue; }
                if (f.ui.enabled) f.ui.enabled = false;
                if ((f.main.cullingMask & f.added) != f.added) f.main.cullingMask |= f.added;
            }
            bool draw = Time.frameCount % PoisonEvery == 0;
            for (int i = poisonCameras.Count - 1; i >= 0; i--)
            {
                Camera c = poisonCameras[i];
                if (c == null) poisonCameras.RemoveAt(i);
                else if (c.enabled != draw && c.gameObject.activeInHierarchy) c.enabled = draw;
            }
        }

        // ---- particle systems ----

        sealed class Cut
        {
            internal ParticleSystem ps;
            internal int max;
            internal float rate, distance;
            internal bool noise, collision, trails, lights;
        }
        static readonly List<Cut> cut = new List<Cut>();
        static readonly HashSet<int> cutIds = new HashSet<int>();
        sealed class Stopped
        {
            internal ParticleSystem ps;
            internal bool playing;
            internal Renderer renderer;
        }
        static readonly List<Stopped> stopped = new List<Stopped>();
        static readonly HashSet<int> stoppedIds = new HashSet<int>();

        // ambient by name: the levels' Scene_Particle_* (DustInAir, Smoke_Round), clouds, the floating light motes; never
        // a pooled or spawned effect (ObjectpoolPoint/BloodFireOnGround(Clone)/LightParticle_ is a burning hazard's)
        static bool AmbientParticle(ParticleSystem ps)
        {
            string name = ps.name;
            bool named = name.StartsWith("Scene_Particle") || Contains(name, "DustInAir") || Contains(name, "Cloud_Particle") ||
                         name.StartsWith("LightParticle") || name.StartsWith("LigjtParticle") || Contains(name, "Ambient");
            if (!named) return false;
            for (Transform t = ps.transform; t != null; t = t.parent)
                if (t.name.EndsWith("(Clone)") || t.name.StartsWith("Objectpool") || Contains(t.name, "Fire")) return false;  // a burning hazard's
            return true;
        }

        static void System_(ParticleSystem ps)
        {
            if (ps == null) return;
            int id = ps.GetInstanceID();
            if (cutIds.Contains(id) || stoppedIds.Contains(id)) return;
            if (ps.gameObject.layer == 5) return;  // the HUD's
            for (Transform t = ps.transform; t != null; t = t.parent)
                if (t.GetComponent<Canvas>() != null) return;
            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            if (AmbientParticle(ps))
            {
                Found("ambient", ps);
                if (!ambient) return;
                var s = new Stopped { ps = ps, playing = ps.isPlaying, renderer = renderer != null && renderer.enabled ? renderer : null };
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (s.renderer != null) s.renderer.enabled = false;
                stopped.Add(s);
                stoppedIds.Add(id);
                return;
            }
            Found("particles", ps);
            if (!particles) return;
            ParticleSystem.MainModule main = ps.main;
            ParticleSystem.EmissionModule emission = ps.emission;
            ParticleSystem.NoiseModule noise = ps.noise;
            ParticleSystem.CollisionModule collision = ps.collision;
            ParticleSystem.TrailModule trails = ps.trails;
            ParticleSystem.LightsModule lights = ps.lights;
            var c = new Cut
            {
                ps = ps, max = main.maxParticles, rate = emission.rateOverTimeMultiplier, distance = emission.rateOverDistanceMultiplier,
                noise = noise.enabled, collision = collision.enabled, trails = trails.enabled, lights = lights.enabled
            };
            main.maxParticles = Mathf.Max(1, Mathf.CeilToInt(c.max * share));
            emission.rateOverTimeMultiplier = c.rate * share;
            emission.rateOverDistanceMultiplier = c.distance * share;
            if (c.noise) noise.enabled = false;
            if (c.collision) collision.enabled = false;
            if (c.trails) trails.enabled = false;
            if (c.lights) lights.enabled = false;
            cut.Add(c);
            cutIds.Add(id);
        }

        // ---- back to the game's ----

        static void RevertAll()
        {
            foreach (Renderer r in offRenderers) if (r != null) r.enabled = true;
            offRenderers.Clear();
            offIds.Clear();
            foreach (Behaviour b in offBehaviours) if (b != null) b.enabled = true;
            offBehaviours.Clear();
            offBehaviourIds.Clear();
            foreach (Camera c in offCameras) if (c != null) c.enabled = true;  // the game's scripts take them over again next LateUpdate
            offCameras.Clear();
            foreach (Camera c in poisonCameras) if (c != null) c.enabled = true;
            poisonCameras.Clear();
            maskTargets.Clear();
            foreach (UiFold f in uiFolds)
            {
                if (f.main != null) f.main.cullingMask &= ~f.added;
                if (f.ui != null) f.ui.enabled = true;
            }
            uiFolds.Clear();
            foreach (Mask m in masks)
            {
                if (m.effect == null) continue;
                var field = m.effect.GetType().GetField("MaskTexture");
                if (field != null) field.SetValue(m.effect, m.texture);
            }
            masks.Clear();
            foreach (Cut c in cut)
            {
                if (c.ps == null) continue;
                ParticleSystem.MainModule main = c.ps.main;
                main.maxParticles = c.max;
                ParticleSystem.EmissionModule emission = c.ps.emission;
                emission.rateOverTimeMultiplier = c.rate;
                emission.rateOverDistanceMultiplier = c.distance;
                if (c.noise) { ParticleSystem.NoiseModule m = c.ps.noise; m.enabled = true; }
                if (c.collision) { ParticleSystem.CollisionModule m = c.ps.collision; m.enabled = true; }
                if (c.trails) { ParticleSystem.TrailModule m = c.ps.trails; m.enabled = true; }
                if (c.lights) { ParticleSystem.LightsModule m = c.ps.lights; m.enabled = true; }
            }
            cut.Clear();
            cutIds.Clear();
            foreach (Stopped s in stopped)
            {
                if (s.ps == null) continue;
                if (s.renderer != null) s.renderer.enabled = true;
                if (s.playing && s.ps.gameObject.activeInHierarchy) s.ps.Play(false);
            }
            stopped.Clear();
            stoppedIds.Clear();
        }
    }
}

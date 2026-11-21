using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;

// The fights' frame on the PS Vita, round 3 (perf3 agent; docs/performance.md, "Round 3").
// No MonoBehaviour of its own (so a code module works on any data build): scene loads through SceneManager.sceneLoaded,
// later work through Application.onBeforeRender, once a frame.
//
// Cuts (each its flag; the PS Vita's default first):
//   -rub-fire baked|game     (baked on the PS Vita) The candle and ground flames' shader graph (Shader Graphs/Fire) computes three octaves of
//                            integer-hash noise per pixel (~200 instructions); the game's Switch build swapped it for
//                            its twin Shader Graphs/Fire_BakedNoise, one lookup in FireNoise_Baked (FireBakedNoiseRenderers,
//                            FireFXController.GetBakedNoiseMaterial; compiled out of the PC build). With baked, every
//                            renderer with a Fire material gets a baked twin of that material (its values, the template
//                            Resources/FireBakedNoiseTemplate's noise texture) as its scene loads and 2 s later. NestlingLevel:
//                            211 candle flames, all on screen in the fight.
//   -rub-grass-merge on|off  2DxFX GrassFX sprites (BeastLevel's 103 on the Far sorting layer and 16 leaves, EyesTreeLevel's
//                            134 Far and 32 Background ones) drawn as one mesh per run: within a sorting layer other than
//                            Default (the actors'), grass sprites with the same camera layer, material, texture and parallax
//                            parent that follow each other in drawing order with no other renderer (on or off) between them.
//                            The mesh takes the run's first order, so it sorts against the rest exactly as its members did;
//                            under a ParallaxObject it is that object's child and moves with it. 2 s after the scene loads
//                            (after render's grass share at 1 s); SortOrderSetter (its order is the static grass's height),
//                            CullSpriteRenddereByCamera (off on the PS Vita) and SetAllChildsCullSR may be on them. A few
//                            members are checked a frame (all every 8 frames): one that changed (on, active, moved, sprite,
//                            colour, order, material) goes back to being a sprite and its run's mesh is rebuilt without it.
//   -rub-blend-check-every n  BlendModes' effects (34 in BeastLevel, 40 in EyesTreeLevel) check every frame in LateUpdate
//                            whether their sprite is fully transparent, to skip drawing it (a property block copy and
//                            two colour reads each; 0.43 ms a frame in Beast). With n (4 on the PS Vita, 1 elsewhere) each
//                            checks every nth frame, staggered: a light that fades out is skipped up to n-1 frames later,
//                            one that fades in from 0 drawn up to n-1 frames later, at an alpha near 0 (rewriter
//                            ThrottleBlendChecks).
//   -rub-max-step <s>        Time.maximumDeltaTime (an experiment: fewer physics steps in a slow frame; game time slows
//                            below 1/s fps).
//   -rub-caustics off|game   Shader Graphs/WaterCaustic renderers off (the Switch build's choice, PlagueRootCausticDisable);
//                            off on the PS Vita. MasterLevel's full-screen caustic: Vita3K 88 -> 19 ms, same picture.
// Probes (off unless given):
//   -rub-combustion <m>      nosub|rect|noshape|off: Combustion_Debuff's fire particle without its sub-emitters, on a
//                            rectangle shape, without a shape, or never on; burn: the player kept on fire (Normal).
//   -rub-canvases <s>        Every <s> seconds a RUB_PERF3 canvases line: root canvases that draw, mode, order, graphics on.
//                            -rub-hide also matches root canvases, key 'Canvas:<name>@<render mode>'.
//   -rub-particles <s>       Every <s> seconds a RUB_PERF3 particles line: loaded/active/playing systems, their particles, the
//                            top 12 by count, each Combustion_Debuff's value, particle state and bound sprite.
//   -rub-hide <regex>        Renderers whose key matches are turned off 2 s and 5 s after each scene load, then every 10 s:
//                            to price a layer of the picture on the GPU (a GPU-bound frame gets faster by its cost). The key
//                            is RUB_COVER's: the name without digits, spaces as _, '@' sorting layer, '/' shader, e.g.
//                            'Light@Background/Sprites/Default'; render's static meshes are 'RubStatic_<first name>@...'.
//                            Logs RUB_PERF3 hide lines with what it turned off. Regex without spaces ('|' for several).
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Perf3
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static bool installed;
        internal static bool bakedFire, grassMerge, causticsOff;
        static int blendEvery = 1, blendCalls;
        static Regex hide;
        static int particleEvery, canvasEvery;
        static float nextCanvases = float.MaxValue;
        static float nextParticles = float.MaxValue;

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            // baked on the PS Vita: NestlingLevel's burning fight 252 -> 52 ms, before the fight 46 -> 39 ms (console, 15:08 build, idle)
            bakedFire = RubFlags.Value(args, "-rub-fire", "baked", "game") == "baked";
            causticsOff = RubFlags.Value(args, "-rub-caustics", "off", "game") == "off";  // off on the PS Vita (the Switch's choice)
            grassMerge = RubFlags.Value(args, "-rub-grass-merge", "off", "off") == "on";
            blendEvery = Mathf.Max(1, RubFlags.Int(args, "-rub-blend-check-every", RubFlags.Vita ? 4 : 1));
            string hidePattern = RubFlags.Value(args, "-rub-hide");
            if (hidePattern != null) hide = new Regex(hidePattern);
            particleEvery = RubFlags.Int(args, "-rub-particles", 0);
            Particles.mode = RubFlags.Value(args, "-rub-combustion", "game", "game");
            canvasEvery = RubFlags.Int(args, "-rub-canvases", 0);
            // -rub-max-step <s>: Time.maximumDeltaTime (the project's 0.333 lets a 45 ms frame run ~3 physics steps at the
            // levels' 0.016 fixed step, which makes the frame longer still); off unless given
            float maxStep = RubFlags.Number(args, "-rub-max-step", 0f);
            if (maxStep > 0f)
            {
                Time.maximumDeltaTime = maxStep;
                Debug.Log("RUB_PERF3 maximum delta time " + maxStep.ToString("F3", Inv) + " s");
            }
            if (canvasEvery > 0) nextCanvases = canvasEvery;
            Debug.Log("RUB_PERF3 fire " + (bakedFire ? "baked" : "game") + ", grass " + (grassMerge ? "merged" : "game") + ", caustics " + (causticsOff ? "off" : "game") +
                      ", blend checks every " + blendEvery + " frames" + (hide != null ? ", hiding '" + hidePattern + "'" : ""));
            if (particleEvery > 0) nextParticles = particleEvery;
            if (!bakedFire && !grassMerge && !causticsOff && hide == null && particleEvery <= 0 && canvasEvery <= 0 && Particles.mode == "game") return;
            SceneManager.sceneUnloaded += scene => GrassMerge.Unloaded(scene);
            SceneManager.sceneLoaded += SceneLoaded;
            Application.onBeforeRender += Tick;
        }

        sealed class Pending
        {
            internal Scene scene;
            internal float at;
            internal bool fire, hide, grass, caustics;
            internal int tries;
        }

        static readonly List<Pending> pending = new List<Pending>();
        static float nextHide = float.MaxValue;

        static void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (bakedFire) FireScene(scene, "load");
            float now = Time.realtimeSinceStartup;
            pending.Add(new Pending { scene = scene, at = now + 2f, fire = bakedFire, hide = hide != null, grass = grassMerge && scene.name != "SceneTransition", caustics = causticsOff });
            if (causticsOff) pending.Add(new Pending { scene = scene, at = now + 6f, caustics = true });
            if (hide != null) pending.Add(new Pending { scene = scene, at = now + 5f, hide = true });
            if (hide != null) nextHide = now + 15f;
        }

        static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                Pending p = pending[i];
                if (now < p.at) continue;
                pending.RemoveAt(i);
                if (!p.scene.isLoaded) continue;
                if (p.fire) { FireScene(p.scene, "+2s"); FireCombustion(); }
                if (p.caustics) HideCaustics(p.scene);
                // render's grass share (Render.cs, a second after the load in scaled time) must have run first: the runs
                // need one material; on a slow start it hasn't, so look again 2 s later (5 times at most)
                if (p.grass && !GrassMerge.Scene(p.scene, p.tries >= 4) && p.tries < 4)
                    pending.Add(new Pending { scene = p.scene, at = now + 2f, grass = true, tries = p.tries + 1 });
                if (p.hide) HideScene(p.scene, false);
            }
            if (grassMerge) GrassMerge.Check();
            if (Particles.mode != "game" && Time.frameCount % 30 == 0) Particles.Apply();
            if (particleEvery > 0 && now >= nextParticles)
            {
                nextParticles = now + particleEvery;
                Particles.Report();
            }
            if (hide != null && now >= nextHide)
            {
                nextHide = now + 10f;
                for (int s = 0; s < SceneManager.sceneCount; s++) HideScene(SceneManager.GetSceneAt(s), true);
                HideLoose();
                Canvases.Hide(hide);
            }
            if (canvasEvery > 0 && now >= nextCanvases)
            {
                nextCanvases = now + canvasEvery;
                Canvases.Report();
            }
        }

        // ---- -rub-blend-check-every (rewriter ThrottleBlendChecks) ----

        // Whether this BlendModeEffect skips its transparency check this frame: each effect checks on the frames where
        // (its order of first call + frame) % n is 0, so a frame's checks are spread evenly.
        static readonly Dictionary<int, int> blendSlots = new Dictionary<int, int>();
        static int blendFrame = -1, blendFrameMod;

        public static bool SkipBlendCheck(MonoBehaviour effect)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (blendEvery <= 1) return false;
            int frame = Time.frameCount;
            if (frame != blendFrame)
            {
                blendFrame = frame;
                blendFrameMod = frame % blendEvery;
            }
            int id = effect.GetInstanceID(), slot;
            if (!blendSlots.TryGetValue(id, out slot))
            {
                slot = blendCalls++ % blendEvery;
                blendSlots[id] = slot;
                return false;  // its first check as the game would
            }
            return slot != blendFrameMod;
        }

        // ---- -rub-fire baked ----

        static bool fireTried;
        static Shader bakedShader;
        static Texture noise;
        static readonly Dictionary<Material, Material> twins = new Dictionary<Material, Material>();
        static readonly List<Renderer> renderers = new List<Renderer>();

        static bool FireReady()
        {
            if (fireTried) return bakedShader != null;
            fireTried = true;
            var template = Resources.Load<Material>("FireBakedNoiseTemplate");
            if (template != null)
            {
                bakedShader = template.shader;
                if (template.HasProperty("_NoiseTex")) noise = template.GetTexture("_NoiseTex");
            }
            if (bakedShader == null || !bakedShader.isSupported || noise == null)
            {
                Debug.Log("RUB_PERF3 fire: no baked twin (template " + (template != null) + ", shader " +
                          (bakedShader != null ? bakedShader.name + " supported " + bakedShader.isSupported : "none") + ", noise " + (noise != null) + "): flames left as they are");
                bakedShader = null;
                bakedFire = false;
                return false;
            }
            Debug.Log("RUB_PERF3 fire: baked twin " + bakedShader.name + ", noise " + noise.name + " " + noise.width + "x" + noise.height);
            return true;
        }

        internal static Material Twin(Material source)
        {
            if (source == null || source.shader == null || source.shader.name != "Shader Graphs/Fire") return null;
            Material twin;
            if (twins.TryGetValue(source, out twin) && twin != null) return twin;
            twin = new Material(source) { name = source.name + " (baked)" };
            int queue = source.renderQueue;
            twin.shader = bakedShader;
            twin.renderQueue = queue;
            twin.SetTexture("_NoiseTex", noise);
            twins[source] = twin;
            return twin;
        }

        static void FireScene(Scene scene, string when)
        {
            if (!scene.isLoaded || !FireReady()) return;
            int swapped = 0, seen = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(true, renderers);
                foreach (Renderer r in renderers)
                {
                    // render's static meshes: their members are off and must keep their material (a change dissolves the
                    // group); the mesh itself is swapped
                    if (r is SpriteRenderer && !r.enabled && r.gameObject.activeInHierarchy && when != "load") continue;
                    Material[] materials = r.sharedMaterials;
                    bool changed = false;
                    for (int k = 0; k < materials.Length; k++)
                    {
                        Material twin = Twin(materials[k]);
                        if (twin == null) continue;
                        seen++;
                        materials[k] = twin;
                        changed = true;
                    }
                    if (!changed) continue;
                    r.sharedMaterials = materials;
                    swapped++;
                }
            }
            renderers.Clear();
            if (seen > 0) Debug.Log("RUB_PERF3 " + scene.name + " (" + when + "): " + swapped + " renderers' flames baked (" + twins.Count + " twin materials)");
        }

        // The burning debuff (Combustion_Debuff, on the player in GamePlayCore and on bosses) puts Shader Graphs/Fire on its
        // particles (fire_Normal/Blood/Witch) and on a full-screen overlay sprite (screenFX_Normal/Blood/Witch) when a
        // character burns: its material fields get baked twins, and so do the renderers that already hold them. The
        // DontDestroyOnLoad scene (GamePlayCore) is baked too, once.
        static bool ddolBaked;
        static readonly string[] combustionMaterials = { "fire_Normal", "fire_Blood", "fire_Witch", "screenFX_Normal", "screenFX_Blood", "screenFX_Witch" };

        static void FireCombustion()
        {
            if (!bakedFire || !FireReady() || !Particles.Find()) return;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            System.Type type = Particles.combustion;
            int fields = 0, rends = 0, found = 0;
            foreach (Object o in Resources.FindObjectsOfTypeAll(type))
            {
                var c = o as MonoBehaviour;
                if (c == null || !c.gameObject.scene.IsValid()) continue;
                found++;
                if (!ddolBaked && c.gameObject.scene.name == "DontDestroyOnLoad")
                {
                    ddolBaked = true;
                    FireScene(c.gameObject.scene, "ddol");
                }
                foreach (string name in combustionMaterials)
                {
                    FieldInfo f = type.GetField(name, all);
                    Material m = f != null ? f.GetValue(c) as Material : null;
                    Material twin = Twin(m);
                    if (twin == null) continue;
                    f.SetValue(c, twin);
                    fields++;
                }
                FieldInfo pf = type.GetField("particle", all), sf = type.GetField("screenFX_SP", all);
                var ps = pf != null ? pf.GetValue(c) as ParticleSystem : null;
                var sr = sf != null ? sf.GetValue(c) as SpriteRenderer : null;
                Renderer[] held = { ps != null ? ps.GetComponent<ParticleSystemRenderer>() : null, sr };
                foreach (Renderer r in held)
                {
                    if (r == null) continue;
                    Material twin = Twin(r.sharedMaterial);
                    if (twin == null) continue;
                    r.sharedMaterial = twin;
                    rends++;
                }
            }
            if (fields + rends > 0) Debug.Log("RUB_PERF3 fire: " + found + " Combustion_Debuff, " + fields + " material fields and " + rends + " renderers baked");
        }

        // ---- -rub-caustics off ----
        // Shader Graphs/WaterCaustic (MasterLevel's caustic sprite, PlagueRoot's water) is a per-pixel noise graph; the game's
        // Switch build hid every sprite with it (PlagueRootCausticDisable, hideOnSwitch). Off: those renderers are turned off,
        // on or off, 2 s and 6 s after a scene loads.
        static void HideCaustics(Scene scene)
        {
            if (!scene.isLoaded) return;
            int n = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(true, renderers);
                foreach (Renderer r in renderers)
                {
                    Material m = r.sharedMaterial;
                    if (!r.enabled || m == null || m.shader == null || m.shader.name != "Shader Graphs/WaterCaustic") continue;
                    r.enabled = false;
                    n++;
                }
            }
            renderers.Clear();
            if (n > 0) Debug.Log("RUB_PERF3 " + scene.name + ": " + n + " caustic renderers off");
        }

        // ---- -rub-hide ----

        static readonly StringBuilder key = new StringBuilder();

        internal static string Key(Renderer r)
        {
            key.Length = 0;
            foreach (char c in r.name)
                if (!char.IsDigit(c)) key.Append(c == ' ' ? '_' : c);
            key.Append('@').Append(r.sortingLayerName).Append('/');
            Material m = r.sharedMaterial;
            key.Append(m == null || m.shader == null ? "none" : m.shader.name.Replace(' ', '_'));
            return key.ToString();
        }

        // the active renderers of every scene, DontDestroyOnLoad's too (GamePlayCore: the player, its debuffs, the UI)
        static void HideLoose()
        {
            var counts = new Dictionary<string, int>();
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>())
            {
                if (!r.enabled) continue;
                string k = Key(r);
                if (!hide.IsMatch(k)) continue;
                r.enabled = false;
                int n;
                counts.TryGetValue(k, out n);
                counts[k] = n + 1;
            }
            if (counts.Count == 0) return;
            var line = new StringBuilder("RUB_PERF3 hide (all scenes):");
            foreach (KeyValuePair<string, int> p in counts) line.Append(' ').Append(p.Key).Append('=').Append(p.Value);
            Debug.Log(line.ToString());
        }

        static void HideScene(Scene scene, bool quiet)
        {
            if (!scene.isLoaded) return;
            var counts = new Dictionary<string, int>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                root.GetComponentsInChildren(false, renderers);
                foreach (Renderer r in renderers)
                {
                    if (!r.enabled) continue;
                    string k = Key(r);
                    if (!hide.IsMatch(k)) continue;
                    r.enabled = false;
                    int n;
                    counts.TryGetValue(k, out n);
                    counts[k] = n + 1;
                }
            }
            renderers.Clear();
            if (counts.Count == 0 || quiet && counts.Count == 0) return;
            var line = new StringBuilder("RUB_PERF3 hide ").Append(scene.name).Append(':');
            foreach (KeyValuePair<string, int> p in counts) line.Append(' ').Append(p.Key).Append('=').Append(p.Value);
            Debug.Log(line.ToString());
        }
    }
    // Root canvases: -rub-canvases <s> lists the enabled ones (render mode, order, graphics on); -rub-hide also turns off root
    // canvases whose key 'Canvas:<name without digits, spaces as _>@<mode>' matches (e.g. 'Canvas:BossUI@ScreenSpaceOverlay').
    static class Canvases
    {
        static readonly List<UnityEngine.UI.Graphic> graphics = new List<UnityEngine.UI.Graphic>();

        static string Key(Canvas c)
        {
            var k = new StringBuilder("Canvas:");
            foreach (char ch in c.name)
                if (!char.IsDigit(ch)) k.Append(ch == ' ' ? '_' : ch);
            return k.Append('@').Append(c.renderMode).ToString();
        }

        internal static void Hide(Regex hide)
        {
            var line = new StringBuilder();
            foreach (Canvas c in Object.FindObjectsOfType<Canvas>())
            {
                if (!c.isRootCanvas || !c.enabled) continue;
                string k = Key(c);
                if (!hide.IsMatch(k)) continue;
                c.enabled = false;
                line.Append(' ').Append(k);
            }
            if (line.Length > 0) Debug.Log("RUB_PERF3 hide canvases:" + line);
        }

        internal static void Report()
        {
            var line = new StringBuilder("RUB_PERF3 canvases t=").Append(Time.realtimeSinceStartup.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)).Append(':');
            int n = 0;
            foreach (Canvas c in Object.FindObjectsOfType<Canvas>())
            {
                if (!c.isRootCanvas || !c.enabled) continue;
                c.GetComponentsInChildren(false, graphics);
                int on = 0;
                foreach (UnityEngine.UI.Graphic g in graphics) if (g.enabled && g.canvasRenderer != null && !g.canvasRenderer.cull) on++;
                graphics.Clear();
                if (on == 0) continue;
                n++;
                line.Append(' ').Append(Key(c)).Append(" order=").Append(c.sortingOrder).Append(" graphics=").Append(on);
                if (c.renderMode != RenderMode.ScreenSpaceOverlay && c.worldCamera != null) line.Append(" cam=").Append(c.worldCamera.name.Replace(' ', '_'));
                line.Append(';');
            }
            Debug.Log(line.Append(" (").Append(n).Append(" drawing)").ToString());
        }
    }

    // -rub-particles <seconds>: every so many seconds, the particle systems that are loaded (on or off), alive and playing,
    // their particles, the top ones by count, and each Combustion_Debuff's state (read by reflection).
    static class Particles
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        internal static System.Type combustion;
        static bool combustionTried;
        static readonly BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        internal static string mode = "game";
        static readonly HashSet<int> applied = new HashSet<int>();

        // -rub-combustion <mode> (probe): what the Combustion_Debuff's fire particle runs with. nosub: its sub-emitters module
        // off; rect: its shape a Rectangle instead of the burning sprite; noshape: its shape module off; off: the particle's
        // object kept off (no fire drawn). Checked every 30 frames.
        internal static void Apply()
        {
            if (!Find()) return;
            FieldInfo particle = combustion.GetField("particle", All);
            foreach (Object o in Object.FindObjectsOfType(combustion))
            {
                var ps = particle.GetValue(o) as ParticleSystem;
                if (ps == null) continue;
                bool first = applied.Add(ps.GetInstanceID());
                var shape = ps.shape;
                var subs = ps.subEmitters;
                switch (mode)
                {
                    case "nosub": if (subs.enabled) subs.enabled = false; break;
                    case "rect": if (shape.shapeType != ParticleSystemShapeType.Rectangle) shape.shapeType = ParticleSystemShapeType.Rectangle; break;
                    case "noshape": if (shape.enabled) shape.enabled = false; break;
                    case "off": if (ps.gameObject.activeSelf) ps.gameObject.SetActive(false); break;
                    case "burn":  // keep the PLAYER on fire (a look/cost probe for the burning overlay): AddCombusion(30, Normal)
                        var c = (MonoBehaviour)o;
                        if (!c.isActiveAndEnabled || c.transform.parent == null || c.transform.parent.parent == null || c.transform.parent.parent.name != "Player") break;
                        MethodInfo add = combustion.GetMethod("AddCombusion", All);
                        if (add == null) break;
                        System.Type fire = add.GetParameters()[1].ParameterType;
                        add.Invoke(c, new object[] { 30f, System.Enum.ToObject(fire, 0) });
                        break;
                }
                if (first) Debug.Log("RUB_PERF3 combustion " + mode + ": " + Path(((MonoBehaviour)o).transform));
            }
        }

        internal static bool Find()
        {
            if (!combustionTried)
            {
                combustionTried = true;
                combustion = System.Type.GetType("Combustion_Debuff, Recovered.Rubinite") ?? System.Type.GetType("Combustion_Debuff, Assembly-CSharp");
            }
            return combustion != null;
        }

        static string Path(Transform t)
        {
            string p = t.name;
            for (int i = 0; i < 3 && t.parent != null; i++) { t = t.parent; p = t.name + "/" + p; }
            return p;
        }

        internal static void Report()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ParticleSystem[] all = Resources.FindObjectsOfTypeAll<ParticleSystem>();
            int loaded = 0, alive = 0, playing = 0, emitting = 0, particles = 0, subs = 0;
            var top = new List<ParticleSystem>();
            foreach (ParticleSystem ps in all)
            {
                if (ps == null || !ps.gameObject.scene.IsValid()) continue;  // prefabs/assets
                loaded++;
                if (!ps.gameObject.activeInHierarchy) continue;
                alive++;
                if (ps.isPlaying) playing++;
                if (ps.isEmitting) emitting++;
                int n = ps.particleCount;
                particles += n;
                if (ps.subEmitters.enabled) subs += ps.subEmitters.subEmittersCount;
                if (n > 0) top.Add(ps);
            }
            top.Sort((a, b) => b.particleCount.CompareTo(a.particleCount));
            var line = new StringBuilder("RUB_PERF3 particles t=").Append(Time.realtimeSinceStartup.ToString("F0", Inv))
                .Append(" systems=").Append(loaded).Append(" active=").Append(alive).Append(" playing=").Append(playing)
                .Append(" emitting=").Append(emitting).Append(" particles=").Append(particles).Append(" subemitters=").Append(subs).Append(':');
            for (int i = 0; i < top.Count && i < 12; i++)
            {
                ParticleSystem ps = top[i];
                var shape = ps.shape;
                line.Append(" [").Append(Path(ps.transform)).Append(' ').Append(ps.particleCount).Append('/').Append(ps.main.maxParticles)
                    .Append(ps.isPlaying ? " play" : "").Append(ps.isEmitting ? " emit" : "")
                    .Append(" shape=").Append(shape.enabled ? shape.shapeType.ToString() : "off")
                    .Append(" layer=").Append(ps.gameObject.layer).Append(']');
            }
            Combustion(line);
            line.Append(" (").Append(watch.Elapsed.TotalMilliseconds.ToString("F1", Inv)).Append(" ms)");
            Debug.Log(line.ToString());
        }

        static void Combustion(StringBuilder line)
        {
            if (!Find()) { line.Append(" combustion=no type"); return; }
            FieldInfo value = combustion.GetField("combustionValue", All), particle = combustion.GetField("particle", All), user = combustion.GetField("userSR", All);
            foreach (Object o in Object.FindObjectsOfType(combustion))
            {
                var c = (MonoBehaviour)o;
                line.Append(" {").Append(Path(c.transform));
                if (value != null) line.Append(" value=").Append(((float)value.GetValue(c)).ToString("F1", Inv));
                var ps = particle != null ? particle.GetValue(c) as ParticleSystem : null;
                if (ps != null)
                {
                    var shape = ps.shape;
                    line.Append(" ps ").Append(ps.gameObject.activeInHierarchy ? "on" : "off").Append(ps.isPlaying ? " play" : "").Append(' ').Append(ps.particleCount)
                        .Append(" shape=").Append(shape.shapeType);
                    SpriteRenderer bound = shape.spriteRenderer;
                    if (bound != null && bound.sprite != null)
                    {
                        Sprite sp = bound.sprite;
                        line.Append(" bound=").Append(sp.name).Append(" tris=").Append(sp.triangles.Length / 3).Append(" verts=").Append(sp.vertices.Length);
                    }
                    Texture t = shape.texture;
                    if (t != null) line.Append(" tex=").Append(t.name);
                    if (bound != null && bound.sprite != null)
                    {
                        Bounds b = bound.sprite.bounds;
                        line.Append(" size=").Append(b.size.x.ToString("F2", Inv)).Append('x').Append(b.size.y.ToString("F2", Inv));
                    }
                    var subs = ps.subEmitters;
                    for (int k = 0; k < subs.subEmittersCount; k++)
                    {
                        ParticleSystem sub = subs.GetSubEmitterSystem(k);
                        if (sub != null) line.Append(" sub").Append(k).Append('=').Append(sub.name).Append(sub.gameObject.activeInHierarchy ? " on " : " off ").Append(sub.particleCount).Append(sub.isPlaying ? " play" : "");
                    }
                }
                var sr = user != null ? user.GetValue(c) as SpriteRenderer : null;
                if (sr != null) line.Append(" user=").Append(sr.sprite != null ? sr.sprite.name : "null");
                line.Append('}');
            }
        }
    }

    // -rub-grass-merge
    static class GrassMerge
    {
        static readonly HashSet<string> Allowed = new HashSet<string> { "_2dxFX_GrassFX", "SortOrderSetter", "CullSpriteRenddereByCamera", "SetAllChildsCullSR" };

        sealed class Member
        {
            internal Group group;
            internal SpriteRenderer renderer;
            internal GameObject go;
            internal Transform transform;
            internal Sprite sprite;
            internal Color color;
            internal int order;
            internal Material material;
            internal Matrix4x4 local;  // relative to the group's anchor (world when none)
        }

        sealed class Group
        {
            internal Scene scene;
            internal Transform anchor;
            internal GameObject mesh;
            internal readonly List<Member> members = new List<Member>();
        }

        static readonly List<Group> groups = new List<Group>();
        static readonly List<Member> members = new List<Member>();
        static readonly HashSet<int> refused = new HashSet<int>();
        static int checkIndex, logged;
        static bool dirty;

        internal static void Unloaded(Scene scene)
        {
            groups.RemoveAll(g => g.scene == scene);
            members.RemoveAll(m => m.group == null || m.group.scene == scene);
            checkIndex = 0;
        }

        // A renderer's place in its sorting layer: order, then z (back to front).
        struct Entry
        {
            internal Renderer renderer;
            internal int order;
            internal float z;
            internal bool candidate;
            internal Transform anchor;
            internal string key;
        }

        static readonly List<Renderer> all = new List<Renderer>();
        static readonly List<Component> components = new List<Component>();

        // Nothing on t or above it but the allowed scripts; the nearest ParallaxObject above t (not on it) is the anchor.
        // cache: 0 something else, 1 allowed only, 2 a ParallaxObject (and otherwise allowed).
        static bool Static(Transform t, Dictionary<Transform, int> cache, out Transform anchor)
        {
            anchor = null;
            bool first = true;
            for (Transform x = t; x != null; x = x.parent, first = false)
            {
                int state;
                if (!cache.TryGetValue(x, out state))
                {
                    state = x is RectTransform ? 0 : 1;
                    if (state == 1)
                    {
                        components.Clear();
                        x.GetComponents(components);
                        foreach (Component c in components)
                        {
                            if (c == null || c is Transform || c is SpriteRenderer || c is Collider2D) continue;
                            var mb = c as MonoBehaviour;
                            string name = mb == null ? null : mb.GetType().Name;
                            if (name != null && Allowed.Contains(name)) continue;
                            if (name == "ParallaxObject")
                            {
                                state = 2;
                                continue;
                            }
                            state = 0;
                            break;
                        }
                    }
                    cache[x] = state;
                }
                if (state == 0) return false;
                if (state == 2)
                {
                    if (first) return false;  // the sprite itself moves
                    if (anchor == null) anchor = x;
                }
            }
            return true;
        }

        // false when the scene's grass doesn't share its materials yet (render's -rub-grass-share hasn't run): nothing done
        internal static bool Scene(Scene scene, bool last)
        {
            var cache = new Dictionary<Transform, int>();
            var layers = new Dictionary<int, List<Entry>>();
            int candidates = 0;
            // every renderer of every loaded scene, on or off: any of them may sort between two grass sprites
            for (int s = 0; s < SceneManager.sceneCount; s++)
            {
                Scene sc = SceneManager.GetSceneAt(s);
                if (!sc.isLoaded) continue;
                foreach (GameObject root in sc.GetRootGameObjects())
                {
                    root.GetComponentsInChildren(true, all);
                    foreach (Renderer r in all)
                    {
                        var e = new Entry { renderer = r, order = r.sortingOrder, z = r.transform.position.z };
                        var sr = r as SpriteRenderer;
                        if (sc == scene && sr != null && r.enabled && r.gameObject.activeInHierarchy && sr.sprite != null && sr.drawMode == SpriteDrawMode.Simple &&
                            sr.maskInteraction == SpriteMaskInteraction.None && r.sortingLayerName != "Default" && !refused.Contains(r.GetInstanceID()) &&
                            r.sharedMaterials.Length == 1 && r.sharedMaterial != null && r.sharedMaterial.shader != null &&
                            r.sharedMaterial.shader.name == "2DxFX/Standard/GrassFX" && r.GetComponent("_2dxFX_GrassFX") != null)
                        {
                            Transform anchor;
                            if (Static(r.transform, cache, out anchor))
                            {
                                e.candidate = true;
                                e.anchor = anchor;
                                Texture tex = sr.sprite.texture;
                                e.key = r.gameObject.layer + "/" + r.sharedMaterial.GetInstanceID() + "/" + (tex == null ? 0 : tex.GetInstanceID()) + "/" +
                                        (anchor == null ? 0 : anchor.GetInstanceID());
                                candidates++;
                            }
                        }
                        List<Entry> list;
                        if (!layers.TryGetValue(r.sortingLayerID, out list)) layers[r.sortingLayerID] = list = new List<Entry>();
                        list.Add(e);
                    }
                }
            }
            all.Clear();
            if (candidates == 0) return true;
            var materials = new HashSet<string>();
            foreach (List<Entry> l in layers.Values)
                foreach (Entry e in l)
                    if (e.candidate) materials.Add(e.key);
            if (materials.Count * 2 > candidates && !last) return false;
            int merged = 0, meshes = 0;
            var run = new List<Entry>();
            foreach (List<Entry> list in layers.Values)
            {
                // drawing order: order, then back to front (an orthographic camera looking along +z)
                list.Sort((a, b) => a.order != b.order ? a.order.CompareTo(b.order) : b.z.CompareTo(a.z));
                // an order shared with a renderer that isn't a candidate: Unity's tie-break there is not ours to keep
                var foreignOrders = new HashSet<int>();
                foreach (Entry e in list)
                    if (!e.candidate) foreignOrders.Add(e.order);
                run.Clear();
                foreach (Entry e in list)
                {
                    bool usable = e.candidate && !foreignOrders.Contains(e.order);
                    if (usable && run.Count > 0 && run[0].key == e.key)
                    {
                        run.Add(e);
                        continue;
                    }
                    if (run.Count >= 3)
                    {
                        Build(scene, run);
                        merged += run.Count;
                        meshes++;
                    }
                    run.Clear();
                    if (usable) run.Add(e);
                }
                if (run.Count >= 3)
                {
                    Build(scene, run);
                    merged += run.Count;
                    meshes++;
                }
            }
            Debug.Log("RUB_PERF3 " + scene.name + ": grass " + merged + " of " + candidates + " sprites drawn as " + meshes + " meshes");
            return true;
        }

        static readonly List<Vector3> vertexList = new List<Vector3>();
        static readonly List<Vector2> uvList = new List<Vector2>();
        static readonly List<Color32> colorList = new List<Color32>();
        static readonly List<int> triangleList = new List<int>();
        static MaterialPropertyBlock block;

        static void Build(Scene scene, List<Entry> run)
        {
            var group = new Group { scene = scene, anchor = run[0].anchor };
            foreach (Entry e in run)
            {
                var sr = (SpriteRenderer)e.renderer;
                var m = new Member
                {
                    group = group, renderer = sr, go = sr.gameObject, transform = sr.transform, sprite = sr.sprite, color = sr.color,
                    order = sr.sortingOrder, material = sr.sharedMaterial,
                };
                m.local = Relative(m.transform, group.anchor);
                group.members.Add(m);
            }
            SpriteRenderer first = group.members[0].renderer;
            var go = new GameObject("RubGrass " + first.name);
            SceneManager.MoveGameObjectToScene(go, scene);
            if (group.anchor != null) go.transform.SetParent(group.anchor, false);
            go.layer = first.gameObject.layer;
            go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = first.sharedMaterial;
            mr.sortingLayerID = first.sortingLayerID;
            mr.sortingOrder = first.sortingOrder;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            if (block == null) block = new MaterialPropertyBlock();
            block.Clear();
            if (first.sprite.texture != null) block.SetTexture("_MainTex", first.sprite.texture);
            block.SetColor("_RendererColor", Color.white);
            block.SetVector("_Flip", new Vector4(1f, 1f, 1f, 1f));
            mr.SetPropertyBlock(block);
            group.mesh = go;
            Rebuild(group);
            foreach (Member m in group.members)
            {
                m.renderer.enabled = false;
                m.transform.hasChanged = false;
                members.Add(m);
            }
            groups.Add(group);
        }

        static Matrix4x4 Relative(Transform t, Transform anchor)
        {
            return anchor == null ? t.localToWorldMatrix : anchor.worldToLocalMatrix * t.localToWorldMatrix;
        }

        static bool Near(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(a[i] - b[i]) > 1e-4f) return false;
            return true;
        }

        static void Rebuild(Group group)
        {
            vertexList.Clear();
            uvList.Clear();
            colorList.Clear();
            triangleList.Clear();
            foreach (Member mem in group.members)
            {
                Sprite sprite = mem.sprite;
                Vector2[] v = sprite.vertices, uv = sprite.uv;
                ushort[] tris = sprite.triangles;
                Matrix4x4 m = mem.local;
                float fx = mem.renderer.flipX ? -1f : 1f, fy = mem.renderer.flipY ? -1f : 1f;
                Color32 color = mem.color;
                int baseIndex = vertexList.Count;
                for (int k = 0; k < v.Length; k++)
                {
                    vertexList.Add(m.MultiplyPoint3x4(new Vector3(v[k].x * fx, v[k].y * fy, 0f)));
                    uvList.Add(uv[k]);
                    colorList.Add(color);
                }
                // the winding of a mirrored sprite reversed, for shaders that cull back faces
                bool mirrored = m.determinant * fx * fy < 0f;
                for (int k = 0; k + 2 < tris.Length; k += 3)
                {
                    triangleList.Add(baseIndex + tris[k]);
                    triangleList.Add(baseIndex + (mirrored ? tris[k + 2] : tris[k + 1]));
                    triangleList.Add(baseIndex + (mirrored ? tris[k + 1] : tris[k + 2]));
                }
            }
            var filter = group.mesh.GetComponent<MeshFilter>();
            Mesh mesh = filter.sharedMesh;
            if (mesh == null) filter.sharedMesh = mesh = new Mesh { name = "RubGrass" };
            mesh.Clear();
            if (vertexList.Count > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(vertexList);
            mesh.SetUVs(0, uvList);
            mesh.SetColors(colorList);
            mesh.SetTriangles(triangleList, 0);
            mesh.RecalculateBounds();
        }

        // A few members a frame, all of them every 8 frames.
        internal static void Check()
        {
            int count = members.Count;
            if (count == 0) return;
            int n = Mathf.Min(count, Mathf.CeilToInt(count / 8f));
            for (int i = 0; i < n; i++)
            {
                if (checkIndex >= members.Count) checkIndex = 0;
                Member m = members[checkIndex++];
                if (m.group == null) continue;
                if (m.group.mesh == null)
                {
                    Drop(m, null);  // the mesh went with its scene
                    continue;
                }
                string why = null;
                if (m.renderer == null) why = "destroyed";
                else if (m.renderer.enabled) why = "turned on";
                else if (!m.go.activeInHierarchy) why = "deactivated";
                else if (m.group.anchor == null ? m.transform.hasChanged : !Near(Relative(m.transform, m.group.anchor), m.local)) why = "moved";
                else if (m.renderer.sprite != m.sprite) why = "sprite";
                else if (m.renderer.color != m.color) why = "colour";
                else if (m.renderer.sortingOrder != m.order) why = "order";
                else if (m.renderer.sharedMaterial != m.material) why = "material";
                if (why != null) Drop(m, why);
            }
            if (dirty)
            {
                members.RemoveAll(x => x.group == null);
                dirty = false;
            }
        }

        // The member is a sprite again (drawn when the game has it on and active, as before); its group's mesh is
        // rebuilt without it, or removed with the last member.
        static void Drop(Member m, string why)
        {
            Group group = m.group;
            m.group = null;
            dirty = true;
            group.members.Remove(m);
            if (m.renderer != null)
            {
                refused.Add(m.renderer.GetInstanceID());
                m.renderer.enabled = true;
            }
            if (group.mesh != null)
            {
                if (group.members.Count == 0)
                {
                    var filter = group.mesh.GetComponent<MeshFilter>();
                    if (filter != null && filter.sharedMesh != null) Object.Destroy(filter.sharedMesh);
                    Object.Destroy(group.mesh);
                    groups.Remove(group);
                }
                else Rebuild(group);
            }
            if (why != null && logged++ < 40)
                Debug.Log("RUB_PERF3 grass sprite back (" + why + "): " + (m.renderer != null ? Render.Path(m.renderer.transform) : "?") + ", its mesh now " + group.members.Count);
        }
    }
}

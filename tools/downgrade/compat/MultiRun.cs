using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// infra2: more fight measurement per boot (docs/performance.md, "Measurement protocol"; tools/console/runner.py).
// A console run spends ~100 s booting and loading for ~110 s of fight; these two flags put more fight in one boot.
// (FrameCosts.cs already has a class Bench for -rub-bench, hence the name.) Off unless given; nothing else changes.
//
//   -rub-scenes A,B,C [fight s] [cap s]
//       one boot, several fights: from the title (as -rub-scene: a new game through ApplicationCore.LoadLevel) load A,
//       let the fight bot (-rub-autoplay) fight until it has [fight s] seconds of fight frames (default 120) or [cap s]
//       seconds passed since the load was asked for (default 300), print the scene's line, load B, and so on; after the
//       last scene the run's totals (RUB_FRAMES run/fight, why=scenes-done) and the player quits. Without -rub-autoplay
//       every frame after the load counts. Don't give -rub-scene or -rub-quit-after with it (-rub-quit-after only as a
//       safety cap far beyond the sequence's).
//       Lines: 'RUB_SCENES load <scene> i=<n>/<count>', 'RUB_SCENES mem <scene> at=load|load+10s|end ...' (free memory,
//       the managed heap, the loaded textures and meshes: a scene that leaks shows in the next one's numbers; repeat a
//       scene, A,B,A, and compare its two load+10s lines); from the second scene on, Resources.UnloadUnusedAssets and a GC as each
//       scene loads, before its fight (-rub-scenes-clean off: not), 'RUB_FRAMES scene <scene> i=<n> (fight-<s>s|cap-<s>s) frames= ... over33%=' (the
//       fight frames, the same fields as RUB_FRAMES fight), and 'RUB_SCENES done'.
//   -rub-ab <change>=<a>/<b>[+<change>=<a>/<b>...] [every] [s]
//       in-session A/B: from the first fight frame of each scene, alternate set A and set B every s seconds (default 20) in
//       the order A B B A A B B A ... (a slow drift cancels), so both run the same fight, boss phases and heat. A set's
//       first second after a switch isn't counted (-rub-ab-settle <s>, default 1). Only changes that can switch at run
//       time (the Switches table below); any other is refused with a RUB_AB refused line and the A/B doesn't run.
//       A value 'game' is the value the change had when the A/B started.
//       Lines: 'RUB_AB set ...' at each switch, 'RUB_AB engaged ...' once the change reads back as set (polled every
//       0.5 s), 'RUB_FRAMES ab scene=<s> seg=<n> set=A|B <change>=<v> engaged=0|1 (<s>s) frames= ...' per segment (fight
//       frames only) and 'RUB_FRAMES ab-total scene=<s> set=A|B <change>=<v> segs=<n> (sofar) frames= ...' after each
//       segment (the last one per set is the total; a run cut short keeps its numbers). Set A is put back at each scene's
//       end. Example: -rub-ab gpu-mhz=222/166 every 20; -rub-ab fixed-step=game/30+max-step=game/0.1 every 30.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public class MultiRun : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // ---- the run-time switches -rub-ab takes (runner.py reads the names from the Switch(...) lines) ----
        sealed class Switch
        {
            internal readonly string name, what;
            internal readonly Func<string, bool> apply;  // false: a value it doesn't take
            internal readonly Func<string> read;         // the value it has now, in the change's own words
            internal readonly Func<string, string, bool> same;  // the read-back value is the one set
            internal Switch(string name, string what, Func<string, bool> apply, Func<string> read, Func<string, string, bool> same = null)
            {
                this.name = name;
                this.what = what;
                this.apply = apply;
                this.read = read;
                this.same = same ?? ((want, have) => want == have);
            }
        }

        static FieldInfo Field(string type, string name)
        {
            Type t = typeof(MultiRun).Assembly.GetType("RubCompat." + type);
            return t != null ? t.GetField(name, Statics) : null;
        }

        static bool SetField(FieldInfo field, object value)
        {
            if (field == null) return false;
            field.SetValue(null, value);
            return true;
        }

        static string ReadField(FieldInfo field)
        {
            object value = field != null ? field.GetValue(null) : null;
            if (value is float) return ((float)value).ToString("0.####", Inv);
            if (value is bool) return (bool)value ? "1" : "0";
            return value != null ? Convert.ToString(value, Inv) : "missing";
        }

        static bool Number(string text, out float value)
        {
            return float.TryParse(text, NumberStyles.Float, Inv, out value);
        }

        static bool Whole(string text, out int value)
        {
            return int.TryParse(text, NumberStyles.Integer, Inv, out value);
        }

        static bool Close(string want, string have)
        {
            float a, b;
            return Number(want, out a) && Number(have, out b) && Mathf.Abs(a - b) <= 0.0005f * Mathf.Max(1f, Mathf.Abs(a));
        }

        // Clock.Describe: "arm/gpu/bus/xbar" in MHz (null off the PS Vita or without the plugin).
        static string ClockPart(int part)
        {
            string clocks = Clock.Describe();
            string[] parts = clocks != null ? clocks.Split('/') : new string[0];
            return part < parts.Length ? parts[part] : "unknown";
        }

        static readonly FieldInfo FixedStepField = Field("FrameCosts", "fixedStep"), AutoStepField = Field("FrameCosts", "autoStep");
        static readonly FieldInfo LightMaskField = Field("FrameCosts", "lightMaskEvery");
        static readonly FieldInfo CacheMainField = Field("FrameCosts", "cacheMain"), UniTaskField = Field("FrameCosts", "skipIdleUniTask");
        static readonly FieldInfo BlendEveryField = Field("Perf3", "blendEvery"), BlendSlotsField = Field("Perf3", "blendSlots"), BlendCallsField = Field("Perf3", "blendCalls");

        static readonly Switch[] Switches =
        {
            Switch_("gpu-mhz", "the GPU core clock kept (Clock.cs)",
                v => { int mhz; if (!Whole(v, out mhz)) return false; Clock.SetGpu(mhz); return true; }, () => ClockPart(1)),
            Switch_("cpu-mhz", "the ARM clock, exactly, at most 444 (Clock.cs)",
                v => { int mhz; return Whole(v, out mhz) && Clock.Change("cpumhz", v); }, () => ClockPart(0)),
            Switch_("xbar-mhz", "the GPU crossbar clock kept, 0 stops keeping (Clock.cs)",
                v => { int mhz; return Whole(v, out mhz) && Clock.Change("xbarmhz", v); }, () => ClockPart(3)),
            Switch_("max-step", "Time.maximumDeltaTime (Perf3's -rub-max-step)",
                v => { float s; if (!Number(v, out s) || s <= 0f) return false; Time.maximumDeltaTime = s; return true; },
                () => Time.maximumDeltaTime.ToString("0.####", Inv), Close),
            // TimeScaleManager writes FrameCosts.FixedStep() into Time.fixedDeltaTime every frame (rewriter RouteFixedStep):
            // the read-back is Time.fixedDeltaTime, so engaged means the game took it (at time scale 1; polled).
            Switch_("fixed-step", "FrameCosts' fixed step: game (0.016 s), <hz>, auto (perf4's FrameCosts only)",
                v =>
                {
                    float hz;
                    if (v == "auto") return AutoStepField != null && SetField(AutoStepField, true);
                    float step = v == "0.016" ? 0.016f : Number(v, out hz) && hz >= 10f && hz <= 120f ? 1f / hz : -1f;
                    if (step < 0f || !SetField(FixedStepField, step)) return false;
                    if (AutoStepField != null) SetField(AutoStepField, false);
                    return true;
                },
                () => AutoStepField != null && (bool)AutoStepField.GetValue(null) ? "auto:" + Time.fixedDeltaTime.ToString("0.####", Inv)
                    : (1f / Time.fixedDeltaTime).ToString("0.#", Inv),
                (want, have) => want == "auto" ? have.StartsWith("auto:")
                    : want == "0.016" ? Close("62.5", have) : Close(want, have) || Mathf.Abs(float.Parse(want, Inv) - float.Parse(have, Inv)) < 0.15f),
            Switch_("blend-check-every", "Perf3's BlendModes transparency check every n frames",
                v =>
                {
                    int n;
                    if (!Whole(v, out n) || n < 1 || !SetField(BlendEveryField, n)) return false;
                    var slots = BlendSlotsField != null ? BlendSlotsField.GetValue(null) as Dictionary<int, int> : null;
                    if (slots != null) slots.Clear();  // re-staggered for the new n
                    SetField(BlendCallsField, 0);
                    return true;
                }, () => ReadField(BlendEveryField)),
            Switch_("lightmask-every", "FrameCosts' light mask camera every n frames while the camera is still",
                v => { int n; return Whole(v, out n) && n >= 1 && SetField(LightMaskField, n); }, () => ReadField(LightMaskField)),
            Switch_("camera-main", "FrameCosts' Camera.main: cached|game",
                v => (v == "cached" || v == "game") && SetField(CacheMainField, v == "cached"),
                () => ReadField(CacheMainField) == "1" ? "cached" : "game"),
            Switch_("unitask-idle", "FrameCosts' UniTask idle runners: skip|run",
                v => (v == "skip" || v == "run") && SetField(UniTaskField, v == "skip"),
                () => ReadField(UniTaskField) == "1" ? "skip" : "run"),
            Switch_("static-check", "Render's static sprites checked every n frames",
                v => { int n; if (!Whole(v, out n) || n < 1) return false; Render.staticCheck = n; return true; },
                () => Render.staticCheck.ToString(Inv)),
            Switch_("physics-mt", "Physics2D.jobOptions.useMultithreading: on|off (Threads.cs' -rub-physics-mt)",
                v =>
                {
                    if (v != "on" && v != "off") return false;
                    PhysicsJobOptions2D options = Physics2D.jobOptions;
                    options.useMultithreading = v == "on";
                    Physics2D.jobOptions = options;
                    return true;
                }, () => Physics2D.jobOptions.useMultithreading ? "on" : "off"),
            Switch_("physics-iter", "Physics2D velocity,position iterations: v,p (perf4's -rub-physics-iter)",
                v =>
                {
                    string[] parts = v.Split(',');
                    int vel, pos;
                    if (parts.Length != 2 || !Whole(parts[0], out vel) || !Whole(parts[1], out pos) || vel < 1 || pos < 1) return false;
                    Physics2D.velocityIterations = vel;
                    Physics2D.positionIterations = pos;
                    return true;
                }, () => Physics2D.velocityIterations.ToString(Inv) + "," + Physics2D.positionIterations.ToString(Inv)),
            // perf5: renderers off by key for set B (Render.cs' Perf5; '.' for the key's '/')
            Switch_("hide", "renderers whose 'Name@SortingLayer/Shader' key matches the regex off (none: all back on; perf5)",
                v => Perf5.SetHide(v), () => Perf5.ReadHide()),
            Switch_("resolution", "the back buffer's size: game or <w>x<h> (Screen.SetResolution; perf5)",
                v => Perf5.SetResolution(v), () => Perf5.ReadResolution()),
            Switch_("mask-scale", "the screen masks' size cap (LightingMap or -rub-mask-scale's names): game or a share of the screen (perf5)",
                v => Perf5.SetMaskScale(v), () => Perf5.ReadMaskScale()),
            // perf4 (compat/Perf4.cs AbSet/AbRead): the game's Switch Animator cuts and the idle burning debuff's particle reads
            Switch_("focus-throttle", "the game's Switch focus-ring throttle, SwitchFocusBarThrottle.Enabled: on/off (perf4)",
                v => Perf4.AbSet("focus-throttle", v), () => Perf4.AbRead("focus-throttle")),
            Switch_("idle-sleep", "the game's Switch TreeRoot idle sleep, SwitchAnimatorIdleSleep.GlobalEnabled: on/off (perf4)",
                v => Perf4.AbSet("idle-sleep", v), () => Perf4.AbRead("idle-sleep")),
            Switch_("no-keyboard", "InControl's keyboard mappings read as not pressed, no Input.GetKey: on/off (perf4's -rub-no-keyboard)",
                v => Perf4.AbSet("no-keyboard", v), () => Perf4.AbRead("no-keyboard")),
            Switch_("hazard-every", "static hazards' ColliderTrigger Overlap every nth frame: 1-8 (perf4's -rub-hazard-every)",
                v => Perf4.AbSet("hazard-every", v), () => Perf4.AbRead("hazard-every")),
            Switch_("focus-lite", "FocusItem: wall check every 4th frame, transform writes only on change: on/off (perf4's -rub-focus-lite)",
                v => Perf4.AbSet("focus-lite", v), () => Perf4.AbRead("focus-lite")),
            Switch_("canvas-cache", "CanvasIdleDisabler remembers the active graphic it found instead of walking the canvas each frame: on/off (perf4's -rub-canvas-cache)",
                v => Perf4.AbSet("canvas-cache", v), () => Perf4.AbRead("canvas-cache")),
            Switch_("cine-late", "CinemachineBrain once a frame in LateUpdate, not also after every physics step: on/off (perf4's -rub-cine-late)",
                v => Perf4.AbSet("cine-late", v), () => Perf4.AbRead("cine-late")),
            Switch_("anim-half", "cosmetic Animators at half rate, world ones not while off screen: on/off (perf4's -rub-anim-half)",
                v => Perf4.AbSet("anim-half", v), () => Perf4.AbRead("anim-half")),
            Switch_("burn-idle", "no particle reads in the idle burning debuff: on/off (perf4's -rub-burn-idle)",
                v => Perf4.AbSet("burn-idle", v), () => Perf4.AbRead("burn-idle")),
            // perf6 (compat/Low.cs): the low preset's parts, 'off', 'on' or parts joined by ',' (grass,light-off,glow,ambient,particles)
            Switch_("low", "the PS Vita low preset: off, on or its parts joined by ',' (perf6's -rub-low)",
                v => Low.AbSet(v), () => Low.AbRead()),
            Switch_("vsync-count", "QualitySettings.vSyncCount: 0, 1 or 2 (the game's HalfVSync is 2; refused with -rub-no-vsync)",
                v => { int n; if (!Whole(v, out n) || n < 0 || n > 2) return false; QualitySettings.vSyncCount = n; return true; },
                () => QualitySettings.vSyncCount.ToString(Inv)),
        };

        static Switch Switch_(string name, string what, Func<string, bool> apply, Func<string> read, Func<string, string, bool> same = null)
        {
            return new Switch(name, what, apply, read, same);
        }

        // Not switchable, and why (the refusal says): they act once, at a scene load or on objects they change for good.
        const string NotSwitchable = "fire caustics grass-merge hide combustion (Perf3: at scene loads, one way); rt-sizes rt-half (render " +
            "textures sized when made); cull-sprites (turns scripts off for good); animator-cull gc-scene (at scene loads); static-sprites " +
            "grass-share dark-fold layout-filter animator-half (Render: one way); physics-prune physics-interp ui-split (perf4: one way); " +
            "rt, fonts, repack and the other build-time choices";

        // ---- frame-time histograms, as Autoplay.cs' FrameStats (same bins and fields, for the same parsers) ----
        sealed class Histogram
        {
            const int Fine = 1000, Coarse = 190;
            readonly int[] bins = new int[Fine + Coarse + 1];
            internal int frames, over1, over2, over3;
            internal double sum;
            internal float worst;
            internal readonly GameSpeed.Window speed = new GameSpeed.Window();  // timing: speed= on RUB_FRAMES

            internal void Add(float ms)
            {
                speed.Add();
                int bin = ms < 100f ? (int)(ms * 10f) : ms < 2000f ? Fine + (int)((ms - 100f) / 10f) : Fine + Coarse;
                bins[Mathf.Max(0, bin)]++;
                frames++;
                sum += ms;
                if (ms > worst) worst = ms;
                if (ms > 20.8f) over1++;
                if (ms > 37.5f) over2++;
                if (ms > 54.2f) over3++;
            }

            internal void Merge(Histogram other)
            {
                for (int i = 0; i < bins.Length; i++) bins[i] += other.bins[i];
                frames += other.frames;
                sum += other.sum;
                worst = Mathf.Max(worst, other.worst);
                over1 += other.over1;
                over2 += other.over2;
                over3 += other.over3;
                speed.Merge(other.speed);
            }

            float Percentile(float q)
            {
                if (frames == 0) return 0f;
                int rank = Mathf.Max(1, Mathf.CeilToInt(q * frames)), seen = 0;
                for (int i = 0; i < bins.Length; i++)
                {
                    seen += bins[i];
                    if (seen < rank) continue;
                    float edge = i < Fine ? (i + 1) * 0.1f : i < Fine + Coarse ? 100f + (i - Fine + 1) * 10f : worst;
                    return Mathf.Min(edge, worst);
                }
                return worst;
            }

            internal void Report(StringBuilder line)
            {
                line.Append(" frames=").Append(frames).Append(" s=").Append((sum / 1000.0).ToString("F1", Inv));
                if (frames == 0) return;
                line.Append(" fps=").Append((frames / (sum / 1000.0)).ToString("F1", Inv)).Append(" ms=").Append((sum / frames).ToString("F2", Inv))
                    .Append(" p50=").Append(Percentile(0.5f).ToString("F1", Inv)).Append(" p95=").Append(Percentile(0.95f).ToString("F1", Inv))
                    .Append(" p99=").Append(Percentile(0.99f).ToString("F1", Inv)).Append(" over16=").Append(over1).Append(" over33=").Append(over2)
                    .Append(" over50=").Append(over3).Append(" worst=").Append(worst.ToString("F1", Inv))
                    .Append(" over16%=").Append((100.0 * over1 / frames).ToString("F1", Inv))
                    .Append(" over33%=").Append((100.0 * over2 / frames).ToString("F1", Inv));
                speed.Append(line);
            }
        }

        // ---- state ----
        static string[] scenes;          // -rub-scenes, or null
        static float fightSeconds = 120f, capSeconds = 300f, abEvery = 20f, abSettle = 1f;
        static bool autoplay, clean = true;
        static readonly List<Switch> abSwitches = new List<Switch>();
        static readonly List<string[]> abValues = new List<string[]>();  // per switch: { a, b }
        static bool abOn;

        int index = -1;                  // the -rub-scenes entry running (or asked for)
        float askedAt, loadedAt = -1f, lastFrameAt = -1f, started;
        string current;                  // the scene being measured (-rub-scenes' entry, or -rub-ab's active scene)
        bool waitingForLoad, cleaning, finished;
        Histogram sceneHist = new Histogram();
        double sceneFightMs;

        // -rub-ab per scene
        bool abStarted;
        int seg, setNow;                 // seg: 1-based segment; setNow 0 = A, 1 = B
        float segStart, settleUntil, nextPoll;
        bool engaged;
        Histogram segHist = new Histogram();
        readonly Histogram[] setTotal = { new Histogram(), new Histogram() };
        readonly int[] setSegs = new int[2];

        static readonly MethodInfo LoadLevel = typeof(Diag).GetMethod("GameLoadLevel", Statics);
        static readonly MethodInfo TitleLoaded = typeof(Diag).GetMethod("TitleLoaded", Statics);

        // From Diag.Install.
        internal static void Install(string[] args)
        {
            string list = RubFlags.Value(args, "-rub-scenes");
            bool ab = RubFlags.Has(args, "-rub-ab");
            if (list == null && !ab) return;
            autoplay = Autoplay.Requested;
            if (list != null)
            {
                scenes = list.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                clean = RubFlags.Value(args, "-rub-scenes-clean", "on", "on") != "off";
                fightSeconds = RubFlags.NumberAt(args, "-rub-scenes", 2, 120f);
                capSeconds = RubFlags.NumberAt(args, "-rub-scenes", 3, 300f);
                if (RubFlags.Has(args, "-rub-scene")) Debug.Log("RUB_SCENES -rub-scene given too: both load scenes; leave -rub-scene out");
                Debug.Log("RUB_SCENES " + scenes.Length + " scenes: " + string.Join(",", scenes) + ", each until " + fightSeconds.ToString("F0", Inv) +
                          " s of " + (autoplay ? "fight" : "all") + " frames or " + capSeconds.ToString("F0", Inv) + " s");
            }
            if (ab) abOn = ParseAb(args);
            if (scenes == null && !abOn) return;
            var go = new GameObject("RubMultiRun");
            DontDestroyOnLoad(go);
            go.AddComponent<MultiRun>();
        }

        static bool ParseAb(string[] args)
        {
            string spec = RubFlags.Value(args, "-rub-ab");
            string word2 = RubFlags.Word(args, "-rub-ab", 2);
            abEvery = word2 == "every" ? RubFlags.NumberAt(args, "-rub-ab", 3, 20f) : RubFlags.NumberAt(args, "-rub-ab", 2, 20f);
            abSettle = Mathf.Max(0f, RubFlags.Number(args, "-rub-ab-settle", 1f));
            if (spec == null || spec.StartsWith("-rub-") || abEvery < 2f * abSettle + 1f)
            {
                Debug.Log("RUB_AB refused: -rub-ab <change>=<a>/<b>[+...] [every] <s> (s >= 1 + twice the settle), not '" + spec + "' every " + abEvery);
                return false;
            }
            foreach (string part in spec.Split('+'))
            {
                int eq = part.IndexOf('='), slash = part.IndexOf('/');
                string name = eq > 0 ? part.Substring(0, eq) : part;
                if (name.StartsWith("-rub-")) name = name.Substring(5);
                Switch found = null;
                foreach (Switch s in Switches) if (s.name == name) found = s;
                if (found == null || eq < 0 || slash < eq)
                {
                    var names = new StringBuilder();
                    foreach (Switch s in Switches) names.Append(names.Length > 0 ? " " : "").Append(s.name);
                    Debug.Log("RUB_AB refused " + part + ": " + (found == null ? "not switchable at run time" : "not <change>=<a>/<b>") +
                              ". Switchable: " + names + ". Not: " + NotSwitchable);
                    return false;
                }
                if (name == "vsync-count" && RubFlags.Has(args, "-rub-no-vsync"))
                {
                    Debug.Log("RUB_AB refused " + part + ": -rub-no-vsync sets vSyncCount 0 every frame");
                    return false;
                }
                abSwitches.Add(found);
                abValues.Add(new[] { part.Substring(eq + 1, slash - eq - 1), part.Substring(slash + 1) });
            }
            Debug.Log("RUB_AB " + spec + " every " + abEvery.ToString("F0", Inv) + " s (settle " + abSettle.ToString("F1", Inv) + " s), order A B B A");
            return true;
        }

        void Start()
        {
            started = Time.realtimeSinceStartup;
            SceneManager.sceneLoaded += Loaded;
        }

        void OnDestroy()
        {
            SceneManager.sceneLoaded -= Loaded;
        }

        // The game loads its levels additively (over GameStartup, behind SceneTransition): a level is any scene but those two
        // and the title.
        void Loaded(Scene scene, LoadSceneMode mode)
        {
            if (scene.name == "SceneTransition" || scene.name == "TitleMenu" || scene.name == "GameStartup") return;
            if (scenes != null)
            {
                if (!waitingForLoad || scene.name != scenes[index]) return;
                waitingForLoad = false;
                BeginScene(scene.name);
                Memory("load");
                memoryAt = Time.realtimeSinceStartup + 10f;  // and once the load has settled (the old level's unload, the GC)
                // From the second scene on, what the earlier ones left (Vita3K, 21 Nov: BeastLevel's second load had 26 MB
                // less LPDDR free and 38 more textures than its first) is unloaded before the fight: -rub-scenes-clean off
                // leaves it to the game.
                if (index > 0 && clean)
                {
                    cleaning = true;
                    StartCoroutine(CleanScene(scene.name));
                }
            }
            else if (scene.name != current)
            {
                if (abStarted) EndAb();
                BeginScene(scene.name);
            }
        }

        IEnumerator CleanScene(string scene)
        {
            try
            {
                yield return Resources.UnloadUnusedAssets();
                Gc.CleanScene();
                Debug.Log("RUB_SCENES clean " + scene + ": UnloadUnusedAssets + GC.Collect");
            }
            finally
            {
                lastFrameAt = Time.realtimeSinceStartup;
                cleaning = false;
            }
        }

        void BeginScene(string name)
        {
            current = name;
            loadedAt = Time.realtimeSinceStartup;
            sceneHist = new Histogram();
            sceneFightMs = 0;
            abStarted = false;
            seg = 0;
            setTotal[0] = new Histogram();
            setTotal[1] = new Histogram();
            setSegs[0] = setSegs[1] = 0;
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup;
            float ms = lastFrameAt >= 0f ? (now - lastFrameAt) * 1000f : Time.unscaledDeltaTime * 1000f;
            lastFrameAt = now;
            if (finished) return;
            if (scenes != null && index < 0)
            {
                // the first scene: from the title, as Diag's -rub-scene (2 s after the title is up, or after 150 s anyway)
                bool title = TitleLoaded != null && (bool)TitleLoaded.Invoke(null, null);
                if (!title) titleSince = -1f;
                else if (titleSince < 0f) titleSince = now;
                if (title && now - titleSince >= 2f || now - started >= 150f) Next(now);
                return;
            }
            if (waitingForLoad && now - askedAt > capSeconds)
            {
                Debug.Log("RUB_SCENES load-timeout " + scenes[index] + " after " + capSeconds.ToString("F0", Inv) + " s");
                Next(now);
                return;
            }
            if (current == null || loadedAt < 0f || waitingForLoad || cleaning) return;
            if (memoryAt > 0f && now >= memoryAt)
            {
                memoryAt = -1f;
                Memory("load+10s");
            }
            bool fight = !autoplay || Autoplay.InFight;
            if (fight)
            {
                sceneHist.Add(ms);
                sceneFightMs += ms;
            }
            if (abOn) StepAb(now, ms, fight);
            if (scenes != null && (sceneFightMs >= fightSeconds * 1000.0 || now - askedAt >= capSeconds))
            {
                string why = sceneFightMs >= fightSeconds * 1000.0 ? "fight-" + fightSeconds.ToString("F0", Inv) + "s" : "cap-" + capSeconds.ToString("F0", Inv) + "s";
                if (abOn && abStarted) EndAb();
                var line = new StringBuilder("RUB_FRAMES scene ").Append(current).Append(" i=").Append(index + 1).Append(" (").Append(why).Append(")");
                sceneHist.Report(line);
                Debug.Log(line.ToString());
                Memory("end");
                Next(now);
            }
        }

        float titleSince = -1f, memoryAt = -1f;

        void Next(float now)
        {
            index++;
            current = null;
            loadedAt = -1f;
            if (index >= scenes.Length)
            {
                finished = true;
                Debug.Log("RUB_SCENES done " + scenes.Length + " scenes in " + (now - started).ToString("F0", Inv) + " s");
                FrameStats.Final("scenes-done");
                ProbeFiles.Flush(3000);
                Application.Quit();
                return;
            }
            askedAt = now;
            waitingForLoad = true;
            Debug.Log("RUB_SCENES load " + scenes[index] + " i=" + (index + 1) + "/" + scenes.Length + " from " + SceneManager.GetActiveScene().name +
                      " at " + now.ToString("F1", Inv) + " s");
            bool viaGame = LoadLevel != null && (bool)LoadLevel.Invoke(null, new object[] { scenes[index] });
            if (!viaGame) SceneManager.LoadScene(scenes[index]);
        }

        // ---- -rub-ab ----
        void StepAb(float now, float ms, bool fight)
        {
            if (!abStarted)
            {
                if (!fight) return;
                abStarted = true;
                for (int i = 0; i < abSwitches.Count; i++)
                    if (abValues[i][0] == "game" || abValues[i][1] == "game")
                    {
                        string had = abSwitches[i].read();
                        if (abValues[i][0] == "game") abValues[i][0] = had;
                        if (abValues[i][1] == "game") abValues[i][1] = had;
                    }
                StartSegment(now, 0);
                return;
            }
            if (now >= nextPoll && !engaged)
            {
                nextPoll = now + 0.5f;
                engaged = Engaged(true);
            }
            if (fight && now >= settleUntil) segHist.Add(ms);
            if (now - segStart >= abEvery)
            {
                EndSegment();
                // A B B A A B B A: segment n (1-based) is B when n % 4 is 2 or 3
                StartSegment(now, (seg + 1) % 4 == 2 || (seg + 1) % 4 == 3 ? 1 : 0);
            }
        }

        bool Engaged(bool log)
        {
            var have = new StringBuilder();
            bool all = true;
            for (int i = 0; i < abSwitches.Count; i++)
            {
                string value = abSwitches[i].read();
                bool same;
                try { same = abSwitches[i].same(abValues[i][setNow], value); }
                catch (Exception) { same = false; }
                all &= same;
                have.Append(' ').Append(abSwitches[i].name).Append('=').Append(value);
            }
            if (all && log) Debug.Log("RUB_AB engaged seg=" + seg + " set=" + "AB"[setNow] + have);
            return all;
        }

        void StartSegment(float now, int set)
        {
            seg++;
            setNow = set;
            segStart = now;
            settleUntil = now + abSettle;
            nextPoll = now + 0.25f;
            engaged = false;
            segHist = new Histogram();
            var line = new StringBuilder("RUB_AB set scene=").Append(current).Append(" seg=").Append(seg).Append(" set=").Append("AB"[set]);
            for (int i = 0; i < abSwitches.Count; i++)
            {
                bool ok;
                try { ok = abSwitches[i].apply(abValues[i][set]); }
                catch (Exception e) { ok = false; Debug.Log("RUB_AB " + abSwitches[i].name + " failed: " + e.GetType().Name + " " + e.Message); }
                line.Append(' ').Append(abSwitches[i].name).Append('=').Append(abValues[i][set]).Append(ok ? "" : ":not-taken");
            }
            Debug.Log(line.Append(" at=").Append(now.ToString("F1", Inv)).ToString());
        }

        string Changes(int set)
        {
            var text = new StringBuilder();
            for (int i = 0; i < abSwitches.Count; i++) text.Append(' ').Append(abSwitches[i].name).Append('=').Append(abValues[i][set]);
            return text.ToString();
        }

        void EndSegment()
        {
            if (!engaged) engaged = Engaged(false);
            if (!engaged) Debug.Log("RUB_AB not-engaged seg=" + seg + " set=" + "AB"[setNow] + " wanted" + Changes(setNow));
            var line = new StringBuilder("RUB_FRAMES ab scene=").Append(current).Append(" seg=").Append(seg).Append(" set=").Append("AB"[setNow])
                .Append(Changes(setNow)).Append(" engaged=").Append(engaged ? 1 : 0).Append(" (").Append(abEvery.ToString("F0", Inv)).Append("s)");
            segHist.Report(line);
            Debug.Log(line.ToString());
            if (engaged)
            {
                setTotal[setNow].Merge(segHist);
                setSegs[setNow]++;
            }
            for (int set = 0; set < 2; set++)
            {
                var total = new StringBuilder("RUB_FRAMES ab-total scene=").Append(current).Append(" set=").Append("AB"[set]).Append(Changes(set))
                    .Append(" segs=").Append(setSegs[set]).Append(" (sofar)");
                setTotal[set].Report(total);
                Debug.Log(total.ToString());
            }
        }

        // The scene's last segment (if it ran half its length) and set A back for whatever comes next.
        void EndAb()
        {
            if (Time.realtimeSinceStartup - segStart >= abEvery * 0.5f) EndSegment();
            if (setNow != 0) StartSegmentQuiet();
            abStarted = false;
        }

        void StartSegmentQuiet()
        {
            for (int i = 0; i < abSwitches.Count; i++)
                try { abSwitches[i].apply(abValues[i][0]); }
                catch (Exception) { }
            setNow = 0;
            Debug.Log("RUB_AB set A back after scene " + current);
        }

        // ---- memory at each scene's load and end (a leak shows in the next scene's at=load) ----
        static MethodInfo[] freeMemory;
        static readonly string[] FreeNames = { "LPDDR", "CDRAM", "PHYSCONT" };

        void Memory(string at)
        {
            if (freeMemory == null)
            {
                freeMemory = new MethodInfo[FreeNames.Length];
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type diagnostics = assembly.GetType("UnityEngine.PSVita.Diagnostics", false);
                    if (diagnostics == null) continue;
                    for (int i = 0; i < FreeNames.Length; i++)
                        freeMemory[i] = diagnostics.GetMethod("GetFreeMemory" + FreeNames[i], BindingFlags.Static | BindingFlags.Public);
                }
            }
            var line = new StringBuilder("RUB_SCENES mem ").Append(current).Append(" at=").Append(at);
            for (int i = 0; i < FreeNames.Length; i++)
                if (freeMemory[i] != null)
                    line.Append(" free").Append(FreeNames[i]).Append("MB=").Append((Convert.ToInt64(freeMemory[i].Invoke(null, null)) / 1048576.0).ToString("F1", Inv));
            line.Append(" monoMB=").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("F1", Inv))
                .Append(" textures=").Append(Resources.FindObjectsOfTypeAll<Texture>().Length)
                .Append(" meshes=").Append(Resources.FindObjectsOfTypeAll<Mesh>().Length)
                .Append(" scenes=").Append(SceneManager.sceneCount);
            Debug.Log(line.ToString());
        }
    }
}

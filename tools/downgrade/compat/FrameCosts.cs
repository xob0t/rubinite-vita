using UnityEngine;
using UnityEngine.SceneManagement;

// Per-frame costs the downgrade adds or the PC build leaves in (docs/performance.md).
//
// Camera.main: Unity 6 keeps the main camera cached; 2018.2 looks for it by tag on every call (Unity cached it from
// 2020.2 on), and the game, written for Unity 6, calls it freely: CullSpriteRenddereByCamera (258 of them on in
// BeastLevel, each Update), ParallaxObject (twice an Update, 6-28 per level), CameraSizeSetFromMain and others, 54 call
// sites in the game's (51) and its plugins' code. The rewriter (rewriter/Perf.cs, CacheCameraMain) has them call
// MainCamera, which asks Unity once a frame and again only when the camera it had is gone.
//   -rub-camera-main cached|game   cached: once a frame (PS Vita default); game: Camera.main every call
//
// The render textures' sizes: RenderTextureResizeWithScreen keeps the game's masks at the screen's size, and on the
// Switch (its IsSwitchRuntime, a static field the PC build leaves false) at the sizes its settings give the Switch:
// AimingMask, CharacterMask and CamMask_MemoryTransition at half the screen, whatever the graphics quality. The
// rewriter (SwitchRenderTextureSizes) has it read SwitchSizes instead of the field.
//   -rub-rt-sizes switch|game      switch: the Switch's sizes (PS Vita default); game: the PC's
// And the masks the project stage makes half size on the PS Vita (perf_rules.VITA_RT_HALF: LightingMap, the slice
// effect's light mask, the character, aiming and memory-transition masks) stay at most half the screen where a resizer
// would make them the screen's size (ApplySize's scale goes through MaskScale; rewriter SwitchRenderTextureSizes).
//   -rub-rt-half on|off            on: those masks at most half the screen (PS Vita default); off: the resizers' sizes
//
// The garbage collector, held on the PS Vita (Gc.cs), collects at the game's scene loads too: every room, fight and
// cutscene change is a scene load behind a fade (SceneTransition).
//   -rub-gc-scene on|off           on: Gc.LevelStart as each scene loads (PS Vita default)
//
// The fixed step: the levels' TimeScaleManager sets Time.fixedDeltaTime to 0.016 s every frame (62.5 Hz; the game's
// TimeManager has 0.02), so at 60 fps every 24th frame runs FixedUpdate and the physics twice. The rewriter
// (RouteFixedStep) has it read FixedStep, which -rub-fixed-step 60 makes 1/60 s: one step a frame at 60 fps.
//   -rub-fixed-step game|60        game: 0.016 s (the default, until measured); 60: 1/60 s
// perf4: under fight load the console's frames are 35-70 ms, so the 0.016 s step runs 2.5-4.4 physics steps (and as many
// FixedUpdates) a frame, the frame gets longer, and so on. -rub-fixed-step <hz> takes 1/hz s (30: one step a 33 ms
// frame); auto follows the frame: the step is the frame time's moving average (1/8 of each new frame), between 0.016 s
// and 1/30 s, so a slow fight runs about one step a frame and the game's time still keeps pace. The game counts a few
// windows in steps (the perfect dodge's 4+4, aiming's exit), which then last up to twice as long in real time.
//   -rub-fixed-step game|60|<hz>|auto   (auto on the PS Vita; there, unless -rub-max-step is given, Time.maximumDeltaTime
//                                        is 0.1 s with auto: a 100 ms hitch catches up 3 steps at most, not 20)
//
// Sprite culling (memperf): CullSpriteRenddereByCamera (258 on in BeastLevel, 2-48 in the other fights) turns its sprite
// on or off by the main camera's view in an Update of its own, every frame. Unity culls renderers outside each
// camera's view itself, for about a microsecond each, without a script call; the rewriter (RouteSpriteCulling) has
// the script ask UnityCulls first, which with "unity" turns the script off for good and leaves its sprite on.
//   -rub-cull-sprites unity|game   unity: Unity's culling only (PS Vita default); game: the scripts
//
// Animators' culling (memperf, an experiment, off by default): with "on", each scene load sets the Animators that
// always animate (cullingMode AlwaysAnimate) to CullUpdateTransforms, so those whose renderers are all off screen
// still run their state machines and events but write no sprites or transforms. A clip that turns its own renderer
// on wouldn't, while the renderer is off: look for missing effects.
//   -rub-animator-cull off|on
//
// UniTask's idle runners (memperf): UniTask puts a runner and a yield queue into each of 16 player loop timings, and
// the game uses one of them (Update; WaitForFixedUpdate is LastFixedUpdate). Each runner's Run takes three locks
// every frame even with nothing to run: on the console's -rub-phases each runner is 0.16 ms a frame, 2.5 ms over all.
// The rewriter (SkipIdleUniTaskRunners) has PlayerLoopRunner.RunCore return at once when SkipIdleUniTask says to and
// it has no item and none waiting (what it would do anyway, without the locks).
//   -rub-unitask-idle skip|run     skip: the early return (PS Vita default); run: UniTask's own
//
// The light mask camera (memperf): every fight's LightMaskCamera draws the lights' masks
// into LightingMap each frame, a camera of its own (about 0.7 ms on the console with nothing to draw, Butcher's figure)
// for a mask that changes only when the lights or the camera move. The game's Switch build drew it every second frame
// (SwitchLightMaskCameraThrottle, compiled out of the PC build, whose LateUpdate now only turns the camera on). The
// rewriter (RouteLightMaskThrottle) has that LateUpdate ask LightMaskThrottled first, which with -rub-lightmask-every
// n draws the mask on every nth frame and on each frame the main camera moved or zoomed (no offset to make up for a
// move: the Switch's shader had one); between, LightingMap keeps the last mask. Lights that flicker or move change at
// 60/n Hz.
//   -rub-lightmask-every 1|n       n: every nth frame while the main camera is still (PS Vita default 2, elsewhere 1)
//
// The console's cost model (memperf): the game's Update scripts take 75 times their Windows time on the console, the
// engine's own steps 8-23 times. -rub-bench <s> measures, s seconds into the first level after the start (default 20),
// what a few kinds of call cost there and logs RUB_BENCH lines: an empty lock (Monitor enter and exit), an engine call
// (Transform.position), a managed virtual call, a delegate call, a Stopwatch read; then 200 empty MonoBehaviour
// Updates on for 10 s and off for 10 s (Unity's call into a script each, the dispatch that Update.ScriptRunBehaviourUpdate
// pays per script), the mean frame time of each window.
//   -rub-bench [s]
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class FrameCosts
    {
        static bool cacheMain, switchSizes, halfMasks, unityCulls, animatorCull, skipIdleUniTask;
        static readonly string[] HalfMasks =
        {
            "LightingMap", "CharacterMask", "AimingMask", "AimingMask_MissionFailed", "CamMask_MemoryTransition", "SliceScreenLightMaskTexture",
        };
        static readonly System.Collections.Generic.Dictionary<int, bool> halfById = new System.Collections.Generic.Dictionary<int, bool>();
        static float fixedStep = 0.016f;
        static bool autoStep;  // perf4: -rub-fixed-step auto
        static float frameAverage = 0.016f;
        static int stepFrame = -1;
        static Camera main;
        static int mainFrame = -1;

        static bool installed;

        // From Diag.Install, or from the first call the rewritten code makes (the first scene's objects start before Diag).
        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            cacheMain = RubFlags.Value(args, "-rub-camera-main", "cached", "game") == "cached";
            switchSizes = RubFlags.Value(args, "-rub-rt-sizes", "switch", "game") == "switch";
            halfMasks = RubFlags.Value(args, "-rub-rt-half", "on", "off") == "on";
            unityCulls = RubFlags.Value(args, "-rub-cull-sprites", "unity", "game") == "unity";
            animatorCull = RubFlags.Value(args, "-rub-animator-cull", "off", "off") == "on";
            skipIdleUniTask = RubFlags.Value(args, "-rub-unitask-idle", "skip", "run") == "skip";
            // perf3: 2 on the PS Vita (Beast's fight 28.0 -> 24.5 ms on the console, run111; Vita3K picture the same)
            lightMaskEvery = Mathf.Max(1, RubFlags.Int(args, "-rub-lightmask-every", RubFlags.Vita ? 2 : 1));
            if (lightMaskEvery > 1) Debug.Log("RUB_FRAME light mask camera every " + lightMaskEvery + " frames while the main camera is still");
            bool gcScene = RubFlags.Value(args, "-rub-gc-scene", "on", "off") == "on";
            // perf4: auto on the PS Vita (console, bot fighting, perf4-30fps-v6: Physics2DFixedUpdate 16.7 -> 6.7 ms in
            // PlagueRoot, -2 to -2.5 ms in EyesTree, Nestling, Ghost, Beast; Unity's clock stays real time), the game's step elsewhere
            string step = RubFlags.Value(args, "-rub-fixed-step", "auto", "game");
            float hz;
            if (step == "auto") autoStep = true;
            else if (step != null && step != "game" && float.TryParse(step, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hz) && hz >= 10f && hz <= 120f)
                fixedStep = 1f / hz;
            if (autoStep && RubFlags.Vita && RubFlags.Value(args, "-rub-max-step") == null) Time.maximumDeltaTime = 0.1f;
            float bench = System.Array.IndexOf(args, "-rub-bench") < 0 ? -1 : RubFlags.Number(args, "-rub-bench", 20f);
            SceneManager.sceneLoaded += (scene, mode) =>
            {
                if (bench >= 0 && scene.buildIndex > 1 && scene.name != "SceneTransition" && !Bench.started)
                {
                    Bench.started = true;
                    var go = new GameObject("RubBench");
                    Object.DontDestroyOnLoad(go);
                    go.AddComponent<Bench>().after = bench;
                }
                main = null;
                mainFrame = -1;
                if (gcScene) Gc.LevelStart();
                if (animatorCull) CullAnimators(scene.name);
            };
            Debug.Log("RUB_FRAME camera.main " + (cacheMain ? "cached" : "game") + ", render texture sizes " + (switchSizes ? "switch" : "game") + (halfMasks ? " (masks at most half)" : "") +
                      ", gc at scene loads " + (gcScene ? "on" : "off") + ", sprite culling " + (unityCulls ? "unity" : "game") +
                      ", animator culling " + (animatorCull ? "on" : "off") + ", unitask idle runners " + (skipIdleUniTask ? "skip" : "run") + ", fixed step " + (autoStep ? "auto" : fixedStep.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)));
        }

        // Camera.main, asked once a frame: again in the same frame only when the camera it had was destroyed.
        public static Camera MainCamera()
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!cacheMain) return Camera.main;
            int frame = Time.frameCount;
            if (frame != mainFrame || main == null)
            {
                main = Camera.main;
                mainFrame = frame;
            }
            return main;
        }

        // TimeScaleManager's fixed step at time scale 1: the game's 0.016 s, or one 60 fps frame's.
        public static float FixedStep()
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!autoStep) return fixedStep;
            int frame = Time.frameCount;
            if (frame != stepFrame)
            {
                stepFrame = frame;
                float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);  // a load's hitch doesn't count
                frameAverage += (dt - frameAverage) * 0.125f;
            }
            return Mathf.Clamp(frameAverage, 0.016f, 1f / 30f);
        }

        // perf4: what one physics step adds to the game's step counters (rewriter ScaleStepCounters): the step's length at
        // time scale 1 in 0.016 s units, the fraction carried to the next step; 1 at the game's own step. Every counter
        // in the same step (same Time.fixedTime) gets the same number.
        static float tickTime = -1f, tickCarry;
        static int stepTicks = 1;

        public static int StepTicks()
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!autoStep && fixedStep == 0.016f) return 1;
            float ft = Time.fixedTime;
            if (ft != tickTime)
            {
                tickTime = ft;
                tickCarry += (autoStep ? Mathf.Clamp(frameAverage, 0.016f, 1f / 30f) : fixedStep) / 0.016f;
                stepTicks = Mathf.Max(1, (int)tickCarry);
                tickCarry = Mathf.Max(0f, tickCarry - stepTicks);
            }
            return stepTicks;
        }

        // CullSpriteRenddereByCamera.Update: true (return at once) when Unity culls its sprite; the script is turned off.
        public static bool UnityCulls(Behaviour culler)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!unityCulls) return false;
            // The script sets its renderer's enabled every frame, whatever the scene saved: on, for Unity to cull.
            var sprite = culler.GetComponent<SpriteRenderer>();
            if (sprite != null) sprite.enabled = true;
            culler.enabled = false;
            return true;
        }

        static void CullAnimators(string scene)
        {
            int changed = 0, all = 0;
            foreach (Animator animator in Object.FindObjectsOfType<Animator>())
            {
                all++;
                if (animator.cullingMode != AnimatorCullingMode.AlwaysAnimate) continue;
                animator.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
                changed++;
            }
            Debug.Log("RUB_FRAME " + scene + ": " + changed + " of " + all + " active Animators set to CullUpdateTransforms");
        }

        // RenderTextureResizeWithScreen.ApplySize's scale of the screen for rt: at most 0.5 for HalfMasks with -rub-rt-half on.
        // By instance id: a texture's name is a new string on each read.
        public static float MaskScale(float scale, RenderTexture rt)
        {
            if (!installed) Install(ProbeFiles.Args);
            scale = Perf5.MaskScale(scale, rt);  // perf5: -rub-mask-scale
            if (!halfMasks || rt == null || scale <= 0.5f) return scale;
            int id = rt.GetInstanceID();
            bool half;
            if (!halfById.TryGetValue(id, out half)) halfById[id] = half = System.Array.IndexOf(HalfMasks, rt.name) >= 0;
            return half ? 0.5f : scale;
        }

        // UniTask PlayerLoopRunner.RunCore's first question (rewriter SkipIdleUniTaskRunners): true lets an idle runner return.
        public static bool SkipIdleUniTask()
        {
            if (!installed) Install(ProbeFiles.Args);
            return skipIdleUniTask;
        }

        // SwitchLightMaskCameraThrottle.LateUpdate's first question (rewriter RouteLightMaskThrottle): true when this
        // decides whether its camera draws this frame (the script's own LateUpdate is skipped), false to let the script be.
        static int lightMaskEvery, lightMaskSkipped;
        static Vector3 lightMaskPosition;
        static float lightMaskSize;
        static int lightMaskFrame = -1;

        public static bool LightMaskThrottled(Camera lightCamera)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (lightMaskEvery <= 1 || lightCamera == null) return false;
            Camera camera = MainCamera();
            bool moved = true;
            if (camera != null)
            {
                Vector3 position = camera.transform.position;
                float size = camera.orthographicSize;
                moved = position != lightMaskPosition || size != lightMaskSize;
                lightMaskPosition = position;
                lightMaskSize = size;
            }
            int frame = Time.frameCount;
            bool draw = moved || lightMaskFrame < 0 || frame - lightMaskFrame >= lightMaskEvery || frame < lightMaskFrame;
            if (draw) lightMaskFrame = frame;
            else lightMaskSkipped++;
            if (lightCamera.enabled != draw) lightCamera.enabled = draw;
            return true;
        }

        // RenderTextureResizeWithScreen.IsSwitchRuntime.
        public static bool SwitchSizes()
        {
            if (!installed) Install(ProbeFiles.Args);
            return switchSizes;
        }

        // memperf: USprite's Sprite.rect for its UVs (rewriter StoredSpriteRects): the sprite's rect in the texels of the
        // texture as stored, which the PS Vita build makes smaller or repacks (tools/builder/repack.py), from the sprite's
        // own UVs: each axis is an affine map from the mesh's vertices (units from the pivot) to UVs, evaluated at the
        // rect's edges. Once per sprite. -rub-usprite-uv game: Sprite.rect, as the game reads it.
        static readonly System.Collections.Generic.Dictionary<int, Rect> storedRects = new System.Collections.Generic.Dictionary<int, Rect>();
        static int uspriteUv = -1;

        public static Rect StoredRect(Sprite sprite)
        {
            Rect rect = sprite.rect;  // a null sprite throws here, as the game's call would
            if (uspriteUv < 0) uspriteUv = RubFlags.Value(ProbeFiles.Args, "-rub-usprite-uv", "stored", "stored") == "game" ? 0 : 1;
            if (uspriteUv == 0) return rect;
            int id = sprite.GetInstanceID();
            Rect stored;
            if (storedRects.TryGetValue(id, out stored)) return stored;
            stored = rect;
            Texture texture = sprite.texture;
            Vector2[] v = sprite.vertices, uv = sprite.uv;
            if (texture != null && v != null && uv != null && v.Length == uv.Length && v.Length >= 2)
            {
                int x0 = 0, x1 = 0, y0 = 0, y1 = 0;
                for (int i = 1; i < v.Length; i++)
                {
                    if (v[i].x < v[x0].x) x0 = i;
                    if (v[i].x > v[x1].x) x1 = i;
                    if (v[i].y < v[y0].y) y0 = i;
                    if (v[i].y > v[y1].y) y1 = i;
                }
                float ppu = sprite.pixelsPerUnit;
                Vector2 pivot = sprite.pivot;  // in the rect's pixels
                float dx = v[x1].x - v[x0].x, dy = v[y1].y - v[y0].y;
                if (dx > 1e-6f && dy > 1e-6f && ppu > 0)
                {
                    float ax = (uv[x1].x - uv[x0].x) / dx, bx = uv[x0].x - ax * v[x0].x;
                    float ay = (uv[y1].y - uv[y0].y) / dy, by = uv[y0].y - ay * v[y0].y;
                    float left = (ax * (-pivot.x / ppu) + bx) * texture.width, right = (ax * ((rect.width - pivot.x) / ppu) + bx) * texture.width;
                    float bottom = (ay * (-pivot.y / ppu) + by) * texture.height, top = (ay * ((rect.height - pivot.y) / ppu) + by) * texture.height;
                    stored = Rect.MinMaxRect(left, bottom, right, top);
                }
            }
            storedRects[id] = stored;
            return stored;
        }
    }

    // -rub-bench (FrameCosts.Install): the console's cost of a few kinds of call, and of Unity's call into an Update.
    public sealed class Bench : MonoBehaviour
    {
        internal static bool started;
        internal float after = 20f;
        float start = -1f, windowStart;
        int phase, frames;
        double frameSum;
        GameObject[] empties;
        static readonly object gate = new object();
        static int counter;

        sealed class Empty : MonoBehaviour
        {
            void Update() { }
        }

        class Callee
        {
            public virtual int Call(int x) { return x + 1; }
        }

        void Update()
        {
            if (start < 0) start = Time.realtimeSinceStartup;
            float now = Time.realtimeSinceStartup;
            if (phase == 0)
            {
                if (now - start < after) return;
                Measure();
                empties = new GameObject[200];
                for (int i = 0; i < empties.Length; i++)
                {
                    empties[i] = new GameObject("RubBenchEmpty");
                    empties[i].transform.SetParent(transform);
                    empties[i].AddComponent<Empty>();
                    empties[i].SetActive(false);
                }
                phase = 1;
                windowStart = now;
                return;
            }
            if (phase > 4) return;
            frames++;
            frameSum += Time.unscaledDeltaTime;
            if (now - windowStart < 10f) return;
            // Windows: 1 off, 2 on, 3 off, 4 on.
            Debug.Log("RUB_BENCH window " + phase + " (" + (phase % 2 == 0 ? "200 empty Updates on" : "off") + "): " +
                      (frameSum * 1000.0 / Mathf.Max(1, frames)).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " ms a frame over " + frames + " frames");
            phase++;
            frames = 0;
            frameSum = 0;
            windowStart = now;
            bool on = phase % 2 == 0 && phase <= 4;
            foreach (GameObject go in empties) go.SetActive(on);
        }

        static void Measure()
        {
            const int N = 20000;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            double perTick = 1e9 / System.Diagnostics.Stopwatch.Frequency;
            var line = new System.Text.StringBuilder("RUB_BENCH ns per call:");
            System.Func<string, System.Action, int> time = (name, body) =>
            {
                long t0 = clock.ElapsedTicks;
                body();
                line.Append(' ').Append(name).Append('=').Append(((clock.ElapsedTicks - t0) * perTick / N).ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
                return 0;
            };
            Transform t = Camera.main != null ? Camera.main.transform : null;
            var callee = new Callee();
            System.Func<int, int> f = x => x + 1;
            int sink = 0;
            time("loop", () => { for (int i = 0; i < N; i++) sink += i; });
            time("lock", () => { for (int i = 0; i < N; i++) { lock (gate) { counter++; } } });
            time("virtual", () => { for (int i = 0; i < N; i++) sink = callee.Call(sink); });
            time("delegate", () => { for (int i = 0; i < N; i++) sink = f(sink); });
            time("stopwatch", () => { for (int i = 0; i < N; i++) sink += (int)clock.ElapsedTicks; });
            if (t != null)
            {
                time("transform.position", () => { for (int i = 0; i < N; i++) sink += (int)t.position.x; });
                time("Time.deltaTime", () => { for (int i = 0; i < N; i++) sink += (int)Time.deltaTime; });
                time("unityObject==null", () => { for (int i = 0; i < N; i++) sink += t == null ? 1 : 0; });
                time("GetComponent<Camera>", () => { for (int i = 0; i < N; i++) sink += t.GetComponent<Camera>() != null ? 1 : 0; });
            }
            // cpu (docs/performance.md, Locks and GetComponent): what a lock's and a typeof's parts cost on the console.
            // lockNested: a lock already held (no inflate/deflate: two thread-id reads); lockElided: compat/Locks.cs's
            // path; typeof: Reflection::GetTypeObject's pthread_rwlock; the rest for the counted engine calls.
            time("lockNested", () => { lock (gate) { for (int i = 0; i < N; i++) { lock (gate) { counter++; } } } });
            time("lockElided", () => { for (int i = 0; i < N; i++) { bool taken = false; try { Locks.Enter(gate, ref taken); counter++; } finally { if (taken) System.Threading.Monitor.Exit(gate); } } });
            time("typeof", () => { for (int i = 0; i < N; i++) sink += TypeOf<Camera>() == null ? 1 : 0; });
            time("Thread.CurrentThread", () => { for (int i = 0; i < N; i++) sink += System.Threading.Thread.CurrentThread.ManagedThreadId; });
            if (t != null)
            {
                System.Type cameraType = typeof(Camera);
                time("GetComponent(Type)", () => { for (int i = 0; i < N; i++) sink += t.GetComponent(cameraType) != null ? 1 : 0; });
                time("GetComponentInChildren<Camera>", () => { for (int i = 0; i < N; i++) sink += t.GetComponentInChildren<Camera>() != null ? 1 : 0; });
                time("gameObject", () => { for (int i = 0; i < N; i++) sink += t.gameObject != null ? 1 : 0; });
                time("Input.GetKey(string)", () => { for (int i = 0; i < N; i++) sink += Input.GetKey("joystick 1 button 0") ? 1 : 0; });
                bool axis = true;
                try { Input.GetAxisRaw("joystick 1 analog 0"); } catch (System.Exception) { axis = false; }
                if (axis) time("Input.GetAxisRaw(string)", () => { for (int i = 0; i < N; i++) sink += (int)Input.GetAxisRaw("joystick 1 analog 0"); });
                // the slow ones: N/100 calls, ns per call
                System.Func<string, System.Action, int> slow = (name, body) =>
                {
                    long t0 = clock.ElapsedTicks;
                    body();
                    line.Append(' ').Append(name).Append('=').Append(((clock.ElapsedTicks - t0) * perTick / (N / 100)).ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
                    return 0;
                };
                slow("Camera.main", () => { for (int i = 0; i < N / 100; i++) sink += Camera.main != null ? 1 : 0; });
                slow("FindObjectOfType<Camera>", () => { for (int i = 0; i < N / 100; i++) sink += Object.FindObjectOfType<Camera>() != null ? 1 : 0; });
            }
            // cpu end
            Debug.Log(line.Append(" (sink ").Append(sink & 1).Append(')').ToString());
        }

        // cpu: typeof(T) as generic code does it (GetComponent<T>), not folded by the compiler.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static System.Type TypeOf<T>() { return typeof(T); }
    }

    // RUB_UPDATE_HUB=1 builds (memperf; rewriter HubManyUpdates): the Updates and LateUpdates of the game's classes with
    // many instances (Beast's 175 _2dxFX_GrassFX and 57 BrokenExplosion, Nestling's 90 ColliderTrigger, the Variable*
    // texts, BlendModeEffect, ParallaxObject...) are renamed RubHubUpdate / RubHubLateUpdate, so Unity no longer calls
    // each one; their OnEnable adds them here and their OnDisable takes them out, and one hub object calls them all from
    // its own Update and LateUpdate (managed calls, no engine dispatch each). As Unity does, a script is called only
    // while enabled and active, and not in the frame it was enabled (its Start runs first, at the next frame's Update
    // phase); an exception in one is logged and the rest still run.
    public sealed class UpdateHub : MonoBehaviour
    {
        sealed class Entry
        {
            internal System.Action call;
            internal int frame;
            internal bool removed;
        }

        static readonly System.Collections.Generic.List<Entry>[] lists =
        {
            new System.Collections.Generic.List<Entry>(), new System.Collections.Generic.List<Entry>(),
        };
        static readonly System.Collections.Generic.Dictionary<int, Entry>[] byOwner =
        {
            new System.Collections.Generic.Dictionary<int, Entry>(), new System.Collections.Generic.Dictionary<int, Entry>(),
        };
        static readonly bool[] dirty = new bool[2];
        static readonly System.Predicate<Entry> Removed = e => e.removed;
        static UpdateHub hub;

        // kind 0: Update, 1: LateUpdate.
        public static void Add(MonoBehaviour owner, System.Action call, int kind)
        {
            if (hub == null)
            {
                var go = new GameObject("RubUpdateHub");
                DontDestroyOnLoad(go);
                hub = go.AddComponent<UpdateHub>();
                Debug.Log("RUB_FRAME update hub on (RUB_UPDATE_HUB=1)");
            }
            int id = owner.GetInstanceID();
            Entry old;
            if (byOwner[kind].TryGetValue(id, out old))
            {
                old.removed = true;
                dirty[kind] = true;
            }
            var entry = new Entry { call = call, frame = Time.frameCount };
            byOwner[kind][id] = entry;
            lists[kind].Add(entry);
        }

        public static void Remove(MonoBehaviour owner, int kind)
        {
            Entry entry;
            int id = owner.GetInstanceID();
            if (!byOwner[kind].TryGetValue(id, out entry)) return;
            entry.removed = true;
            byOwner[kind].Remove(id);
            dirty[kind] = true;
        }

        static void Run(int kind)
        {
            System.Collections.Generic.List<Entry> list = lists[kind];
            int frame = Time.frameCount, count = list.Count;  // what is added while they run waits for the next frame
            for (int i = 0; i < count; i++)
            {
                Entry entry = list[i];
                if (entry.removed || entry.frame >= frame) continue;
                try
                {
                    entry.call();
                }
                catch (System.Exception e)
                {
                    Debug.LogException(e);
                }
            }
            if (dirty[kind])
            {
                list.RemoveAll(Removed);
                dirty[kind] = false;
            }
        }

        void Update() { Run(0); }

        void LateUpdate() { Run(1); }
    }
}

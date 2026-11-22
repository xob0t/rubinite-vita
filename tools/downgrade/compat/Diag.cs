using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// RubCompat's start (Install: every module's defaults and flags) and the measurement probe, which is off
// unless a -rub-* flag is given (on the PS Vita, in ux0:data/rub/args.txt; see ProbeFiles). Each of
// Diag's own flags has a line in Help. Heartbeats go to the player log as "HEARTBEAT key=value ...", for
// tools to read.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public class Diag : MonoBehaviour
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        // The PS Vita's free memory readers (none on other players): name -> UnityEngine.PSVita.Diagnostics method.
        static readonly KeyValuePair<string, MethodInfo>[] FreeMemory = FindFreeMemory();

        static KeyValuePair<string, MethodInfo>[] FindFreeMemory()
        {
            Type diagnostics = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEngine.PSVita.Diagnostics", false)).FirstOrDefault(t => t != null);
            if (diagnostics == null) return new KeyValuePair<string, MethodInfo>[0];
            return new[] { "LPDDR", "CDRAM", "PHYSCONT" }
                .Select(n => new KeyValuePair<string, MethodInfo>("free" + n, diagnostics.GetMethod("GetFreeMemory" + n, BindingFlags.Static | BindingFlags.Public)))
                .Where(p => p.Value != null).ToArray();
        }
        const string Help =
            "-rub-scene <name>       load this scene (a build scene's name) from the title as a new game, through the game's\n" +
            "                         ApplicationCore.LoadLevel (from where the game is if there is no title after 150 s)\n" +
            "-rub-heartbeat <s>      every s seconds, log frame times, GC and memory, visible renderers and lights\n" +
            "-rub-quit-after <s>     quit s seconds after the probe starts\n" +
            "-rub-shot <s> <path>    save a screenshot s seconds after the last scene load\n" +
            "-rub-shots <s> <prefix> [after]  a screenshot every s seconds, <prefix>-<seconds>.png, from after seconds on (default 0),\n" +
            "                         for what a run shows over time (each takes ~0.6 s on the PS Vita)\n" +
            "-rub-no-vsync           vSyncCount 0 and no frame cap, for unsynchronized frame times\n" +
            "-rub-visible-top        with -rub-heartbeat, the visible renderers by name and sorting layer (RUB_VISIBLE), and\n" +
            "                         the screen they cover by name, layer and shader (RUB_COVER; cover= is the sum)\n" +
            "-rub-input-log          each joystick button Unity reports pressed or released (RUB_INPUT)\n" +
            "-rub-directors          with -rub-heartbeat, each PlayableDirector's state, time and asset, and each scene's root objects (RUB_DIRECTORS)\n" +
            "-rub-textures <s>       s seconds after each scene load, the loaded textures' estimated memory by format and the largest (RUB_TEXTURES)\n" +
            "-rub-textures <s> all   the same, and every texture by name, size and format (RUB_TEXTURES_ALL; tools/assess/memory_budget.py --compare)\n" +
            "-rub-exceptions         UniTask's unobserved exceptions with the method that threw and the stack (RUB_EXCEPTION)\n" +
            "-rub-mute               no sound (AudioListener.volume 0, kept there), for test runs on a PC in use\n" +
            "-rub-language <code>    set the game's language (an I2 code: en-US, zh-TW, zh-CN, ja, ko, ru...) as the options menu does (Fonts.cs)\n" +
            "-rub-stall-dump <s>     crash the player when a frame has taken s seconds, for a core dump with the main thread's stack\n" +
            "-rub-stall-after <t>    with -rub-stall-dump, only frames that start t seconds or more after startup (skips earlier stalls)\n" +
            "-rub-stall-from render  with -rub-stall-dump, time from just before the engine renders (Application.onBeforeRender), not\n" +
            "                         from Diag's Update: a dump some ms later samples the rendering, not the next frame's scripts\n" +
            "-rub-find <regex> <s>   s seconds after each scene load, log every renderer (active or not) whose hierarchy path matches\n" +
            "                         the regex: active, enabled, isVisible, bounds, mesh, materials and shaders (RUB_FIND), for\n" +
            "                         what looks missing in play\n" +
            "-rub-watch <regex> <s>  every s seconds (default 1), log every active transform whose hierarchy path matches: world\n" +
            "                         and local position, lossy scale, a camera's fov/size, a canvas's mode and scale, a\n" +
            "                         director's time (RUB_WATCH), for cameras and cutscenes that go wrong over time";

        static string[] args;
        static string sceneToLoad;
        static float heartbeat, quitAfter = -1f, shotAfter = -1f;
        static string shotPath, shotsPrefix;
        static float shotsEvery = -1f, lastShots, shotsAfter;
        static bool noVsync, mute, visibleTop, inputLog, directors;
        static System.Text.RegularExpressions.Regex findPattern;
        static float findAfter = -1f;
        static System.Text.RegularExpressions.Regex watchPattern;
        static float watchEvery = 1f, lastWatch;
        static float texturesAfter = -1f;
        static bool texturesLogged, watchExceptions;
        static float stallDump = -1f, stallAfter;
        static volatile float frameStartTime;  // realtimeSinceStartup at frameStartTicks
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        static long frameStartTicks;

        float started, lastBeat, lastLoad, worst;
        int frames, collections;
        long allocated;
        double frameSum;
        bool shotTaken, sceneRequested, found;

        // RubCompat's start: every module's defaults (the PS Vita's among them) and flags, then the probe's
        // own. Each module on its own: one that throws (a flag it can't read) is logged and the rest go on.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            args = ProbeFiles.Args;
            Guard("Clock", Clock.Install);
            Guard("Gc", Gc.Install);  // the garbage collector held for safe points (Gc.cs; PS Vita default)
            Guard("Phases", Phases.Install);  // -rub-phases: the player loop's steps timed (Phases.cs)
            Guard("SpriteBench", SpriteBench.Install);  // -rub-sprite-bench: what a sprite costs (SpriteBench.cs)
            // The frame-rate rules (docs/performance.md). Each also installs itself on its first use, as the first
            // scene's objects start before this.
            Guard("PostFx", PostFx.Install);  // -rub-postfx, -rub-hdr, -rub-vignette (PostFx.cs)
            Guard("BlendModesVita", BlendModesVita.Install);  // -rub-blend, -rub-blend-gains (BlendModesVita.cs)
            Guard("FrameCosts", FrameCosts.Install);  // -rub-camera-main, -rub-rt-sizes, -rub-gc-scene (FrameCosts.cs)
            Guard("Fonts", Fonts.Install);  // fonts: -rub-language <code> (Fonts.cs)
            Guard("MainMem", MainMem.Install);  // mainmem: PHYCONT pool, heap sorting, GC divisor; -rub-memory, -rub-memory-watch (MainMem.cs)
            Guard("Locks", Locks.Install);  // cpu: -rub-locks elide|game, the main thread's singleton locks (Locks.cs)
            Guard("Render", Render.Install);  // render: -rub-static-sprites, -rub-grass-share, -rub-layout-filter, -rub-dark-fold, -rub-render-census (Render.cs)
            Guard("Threads", Threads.Install);  // render: -rub-threads, -rub-physics-mt (Threads.cs)
            Guard("Perf3", Perf3.Install);  // perf3: -rub-fire, -rub-grass-merge, -rub-hide, probes (Perf3.cs)
            Guard("Perf4", Perf4.Install);  // perf4: -rub-physics-prune, -rub-physics-iter, -rub-physics-mt-jobs, probes (Perf4.cs); after Threads
            Guard("Low", Low.Install);  // perf6: -rub-low, the PS Vita low-quality preset (Low.cs); after Render, Perf3, Perf4
            Guard("Bugs", Bugs.Install);  // rubinite-bugs: -rub-root-motion, playtest probes (Bugs.cs)
            Guard("Autoplay", Autoplay.Install);  // rubinite-autoplay: -rub-autoplay, -rub-god (Autoplay.cs)
            Guard("MultiRun", MultiRun.Install);  // infra2: -rub-scenes, -rub-ab (MultiRun.cs)
            // -rub-load-priority low|belownormal|normal|high: the main thread's time per frame for finishing
            // asynchronous loads (Application.backgroundLoadingPriority; an experiment, the game's own unless given).
            Guard("LoadPriority", a =>
            {
                string priority = RubFlags.Value(a, "-rub-load-priority");
                if (priority == null) return;
                Application.backgroundLoadingPriority = priority == "low" ? ThreadPriority.Low : priority == "belownormal" ? ThreadPriority.BelowNormal
                    : priority == "high" ? ThreadPriority.High : ThreadPriority.Normal;
                Debug.Log("RUB_DIAG backgroundLoadingPriority " + Application.backgroundLoadingPriority);
            });
            // Who ends the player, with the stack of the call: a quit the logs would otherwise not explain.
            Application.quitting += () => Debug.Log("RUB_QUIT at " + Time.realtimeSinceStartup.ToString("F2", Inv) + " s, frame " +
                                                    Time.frameCount + "\n" + Environment.StackTrace);
            AppDomain.CurrentDomain.UnhandledException += (sender, e) => Debug.Log("RUB_UNHANDLED " + e.ExceptionObject);
            if (!args.Any(a => a.StartsWith("-rub-"))) return;
            sceneToLoad = RubFlags.Value(args, "-rub-scene");
            heartbeat = RubFlags.Number(args, "-rub-heartbeat", 0f);
            quitAfter = RubFlags.Number(args, "-rub-quit-after", -1f);
            shotAfter = RubFlags.Number(args, "-rub-shot", -1f);
            shotPath = RubFlags.Word(args, "-rub-shot", 2);
            shotsEvery = RubFlags.Number(args, "-rub-shots", -1f);
            shotsPrefix = RubFlags.Word(args, "-rub-shots", 2);
            shotsAfter = RubFlags.NumberAt(args, "-rub-shots", 3, 0f);
            noVsync = RubFlags.Has(args, "-rub-no-vsync");
            visibleTop = RubFlags.Has(args, "-rub-visible-top");
            inputLog = RubFlags.Has(args, "-rub-input-log");
            directors = RubFlags.Has(args, "-rub-directors");
            watchExceptions = RubFlags.Has(args, "-rub-exceptions");
            if (watchExceptions) WatchExceptions();
            texturesAfter = RubFlags.Number(args, "-rub-textures", -1f);
            mute = RubFlags.Has(args, "-rub-mute");
            if (mute) AudioListener.volume = 0f;
            string find = RubFlags.Value(args, "-rub-find");
            if (find != null)
            {
                findPattern = new System.Text.RegularExpressions.Regex(find);
                findAfter = RubFlags.NumberAt(args, "-rub-find", 2, 5f);
            }
            string watch = RubFlags.Value(args, "-rub-watch");
            if (watch != null)
            {
                watchPattern = new System.Text.RegularExpressions.Regex(watch);
                watchEvery = RubFlags.NumberAt(args, "-rub-watch", 2, 1f);
            }
            stallDump = RubFlags.Number(args, "-rub-stall-dump", -1f);
            stallAfter = RubFlags.Number(args, "-rub-stall-after", 0f);
            if (stallDump > 0f) new System.Threading.Thread(WatchForStall) { IsBackground = true, Name = "RubStallWatch" }.Start();
            stallFromRender = RubFlags.Value(args, "-rub-stall-from") == "render";
            if (stallFromRender) Application.onBeforeRender += MarkFrameStart;
            nativeStall = RubFlags.Number(args, "-rub-native-stall", -1f);
            if (nativeStall > 0f && RubFlags.Vita) Application.onBeforeRender += NativeWatchFrame;
            if (RubFlags.Has(args, "-rub-help")) Debug.Log("RUB_DIAG flags:\n" + Help);
            var probe = new GameObject("RubDiag");
            DontDestroyOnLoad(probe);
            probe.AddComponent<Diag>();
        }

        internal static void Guard(string module, Action install)
        {
            try
            {
                install();
            }
            catch (Exception exception)
            {
                Debug.LogError("RUB_INSTALL_FAIL " + module + ": " + exception);
            }
        }

        static void Guard(string module, Action<string[]> install)
        {
            Guard(module, () => install(args));
        }

        // -rub-stall-dump: a frame that never ends in the logs (the PS Vita's 40-60 s frames after a
        // scene load) can't say what it spends its time on, and the console has no sampling profiler.
        // Crashing the player mid-frame leaves a core dump with every thread's stack, the main
        // thread's among them (vita.py crashes --pull --thread main).
        // -rub-native-stall <s> (bugs (5); with -rub-stall-after <t>): RubClock's native watchdog crashes the process when no
        // frame has rendered for s seconds, armed once t seconds have passed since startup. It runs on a native thread, so it
        // fires even when every managed thread has stopped (Ghost's console freeze stopped the managed -rub-stall-dump).
        static float nativeStall = -1f;
        static bool nativeArmed;
        [System.Runtime.InteropServices.DllImport("RubClock")] static extern int RubWatchFrame();
        [System.Runtime.InteropServices.DllImport("RubClock")] static extern int RubWatchStart(int ms);

        static void NativeWatchFrame()
        {
            RubWatchFrame();
            if (nativeArmed || Time.realtimeSinceStartup < stallAfter) return;
            nativeArmed = true;
            Debug.Log("RUB_STALL native watchdog armed: " + nativeStall + " s without a frame crashes for a dump (" + RubWatchStart((int)(nativeStall * 1000f)) + ")");
        }

        static void WatchForStall()
        {
            while (true)
            {
                System.Threading.Thread.Sleep(Math.Max(10, Math.Min(250, (int)(stallDump * 250f))));  // a quarter of the limit: short stalls too
                long started = System.Threading.Interlocked.Read(ref frameStartTicks);
                if (started == 0) continue;
                double seconds = (clock.ElapsedTicks - started) / (double)System.Diagnostics.Stopwatch.Frequency;
                if (seconds < stallDump || frameStartTime < stallAfter) continue;
                // Not Debug.Log: a hung main thread may hold a lock Unity's logging needs (bugs (5): the dump never came).
                ProbeFiles.Direct("RUB_STALL_DUMP a frame has taken " + seconds.ToString("F1") + " s: crashing for a dump");
                ProbeFiles.Flush(3000);  // the queued lines, before the crash loses them
                System.Runtime.InteropServices.Marshal.WriteInt32(new IntPtr(16), 0);  // unmapped: a data abort
                Environment.FailFast("RubCompat stall dump");
            }
        }

        void Start()
        {
            started = lastBeat = lastLoad = Time.realtimeSinceStartup;
            collections = GC.CollectionCount(0);
            allocated = Gc.Allocated();
            SceneManager.sceneLoaded += (scene, mode) =>
            {
                lastLoad = Time.realtimeSinceStartup;
                shotTaken = false;
                found = false;
                texturesLogged = false;
                Debug.Log("RUB_DIAG scene loaded " + scene.name + " (" + mode + ") at " + lastLoad.ToString("F2", Inv) + " s");
            };
            Debug.Log("RUB_DIAG started: " + string.Join(" ", args.Where(a => a.StartsWith("-rub-")).ToArray()));
        }

        static float lastUpdateAt = -1f;
        static Diag probe;

        // A screenshot of the frame as shown (-rub-shot, -rub-pad-press's shot, -rub-ab). On the PS Vita
        // ScreenCapture writes nothing (and vitacompanion's screenshot can run out of memory), so there the
        // frame is read back at its end and saved as a PNG (960x544 RGB, about 1.5 MB while it is made).
        internal static void Shot(string path)
        {
            if (Application.platform != RuntimePlatform.PSP2 || probe == null) ScreenCapture.CaptureScreenshot(path);
            else probe.StartCoroutine(SaveFrame(path));
        }

        static System.Collections.IEnumerator SaveFrame(string path)
        {
            yield return new WaitForEndOfFrame();
            var picture = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
            try
            {
                picture.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0, false);
                picture.Apply(false);
                System.IO.File.WriteAllBytes(path, picture.EncodeToPNG());
            }
            catch (Exception exception)
            {
                Debug.Log("RUB_DIAG screenshot " + path + " failed: " + exception.Message);
            }
            Destroy(picture);
        }

        void Awake()
        {
            probe = this;
        }

        static bool stallFromRender;

        static void MarkFrameStart()
        {
            frameStartTime = Time.realtimeSinceStartup;
            System.Threading.Interlocked.Exchange(ref frameStartTicks, clock.ElapsedTicks);
        }

        void FixedUpdate()
        {
            GameSpeed.Step();
        }

        void Update()
        {
            if (!stallFromRender) MarkFrameStart();
            GameSpeed.Frame();  // timing: game time against the process clock (GameSpeed.cs)
            if (mute) AudioListener.volume = 0f;  // the game sets it from its sound settings
            if (noVsync)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }
            float now = Time.realtimeSinceStartup;
            if (inputLog) LogInput();
            // From the title, as a new game's save slot starts a level (the level loader expects a scene it knows, and
            // a save): -rub-scene waits for TitleMenu, up to 150 s, then loads from wherever the game is.
            // (memperf: the scene's name, a new string on each read, only while a load is pending: it was 46 B a frame)
            if (sceneToLoad != null && !sceneRequested && now - lastLoad >= 2f &&
                !(sceneToLoad != "TitleMenu" && !TitleLoaded() && now - started < 150f))
            {
                sceneRequested = true;
                Debug.Log("RUB_DIAG loading " + sceneToLoad + " from " + SceneManager.GetActiveScene().name);
                if (!GameLoadLevel(sceneToLoad)) SceneManager.LoadScene(sceneToLoad);
            }
            // By the wall clock: Time.unscaledDeltaTime is clamped to maximumDeltaTime (-rub-physics-cap).
            float delta = lastUpdateAt >= 0f ? (now - lastUpdateAt) * 1000f : Time.unscaledDeltaTime * 1000f;
            lastUpdateAt = now;
            frames++;
            frameSum += delta;
            if (delta > worst) worst = delta;
            FrameStats.Add(delta);  // rubinite-autoplay: frame-time histograms (Autoplay.cs)
            if (heartbeat > 0f && now - lastBeat >= heartbeat) Beat(now);
            if (shotsEvery > 0f && shotsPrefix != null && now - started >= shotsAfter && now - lastShots >= shotsEvery)
            {
                lastShots = now;
                string path = shotsPrefix + "-" + ((int)(now - started)).ToString("D4") + ".png";
                Shot(path);
                Debug.Log("RUB_DIAG screenshot " + path);
            }
            if (shotAfter >= 0f && !shotTaken && shotPath != null && now - lastLoad >= shotAfter)
            {
                shotTaken = true;
                Shot(shotPath);
                Debug.Log("RUB_DIAG screenshot " + shotPath);
            }
            // The game sets a log handler of its own once ApplicationCore starts: wrap that one too.
            if (watchExceptions && !(Debug.unityLogger.logHandler is ExceptionLogHandler))
            {
                Debug.unityLogger.logHandler = new ExceptionLogHandler(Debug.unityLogger.logHandler);
                Debug.Log("RUB_EXCEPTION log handler wrapped again");
            }
            if (texturesAfter >= 0f && !texturesLogged && now - lastLoad >= texturesAfter)
            {
                texturesLogged = true;
                LogTextures();
            }
            if (findPattern != null && !found && now - lastLoad >= findAfter)
            {
                found = true;
                FindRenderers();
            }
            if (watchPattern != null && now - lastWatch >= watchEvery)
            {
                lastWatch = now;
                WatchTransforms();
            }
            if (quitAfter >= 0f && now - started >= quitAfter)
            {
                Debug.Log("RUB_DIAG quitting");
                FrameStats.Final("quit-after");  // rubinite-autoplay: RUB_FRAMES run/fight totals
                Application.Quit();
            }
        }

        // -rub-watch (playtest 1): the active transforms whose hierarchy path matches, with what moves a camera or a
        // canvas over a cutscene, and the selected UI object with its graphic's material and colour.
        static void WatchTransforms()
        {
            var line = new StringBuilder();
            int count = 0;
            foreach (Transform t in UnityEngine.Object.FindObjectsOfType<Transform>())
            {
                string path = Hierarchy.Full(t);
                if (!watchPattern.IsMatch(path)) continue;
                if (++count > 40) break;
                line.Length = 0;
                line.Append("RUB_WATCH ").Append(path).Append(" pos=").Append(t.position.ToString("F2"))
                    .Append(" local=").Append(t.localPosition.ToString("F2")).Append(" scale=").Append(t.lossyScale.ToString("F4"));
                var camera = t.GetComponent<Camera>();
                if (camera != null)
                    line.Append(" cam=").Append(camera.enabled ? 1 : 0).Append(camera.orthographic ? " ortho=" + camera.orthographicSize.ToString("F2") : " fov=" + camera.fieldOfView.ToString("F2"))
                        .Append(" depth=").Append(camera.depth.ToString("F0")).Append(" mask=").Append(camera.cullingMask);
                var canvas = t.GetComponent<Canvas>();
                if (canvas != null)
                    line.Append(" canvas=").Append(canvas.renderMode).Append(" sf=").Append(canvas.scaleFactor.ToString("F3"))
                        .Append(" cam=").Append(canvas.worldCamera == null ? "none" : canvas.worldCamera.name);
                var director = t.GetComponent<UnityEngine.Playables.PlayableDirector>();
                if (director != null)
                    line.Append(" director=").Append(director.state).Append(" t=").Append(director.time.ToString("F2"));
                Debug.Log(line.ToString());
            }
            var events = UnityEngine.EventSystems.EventSystem.current;
            GameObject selected = events == null ? null : events.currentSelectedGameObject;
            if (selected != null)
            {
                var graphic = selected.GetComponent<UnityEngine.UI.Graphic>();
                Debug.Log("RUB_WATCH selected " + Hierarchy.Full(selected.transform) + (graphic == null ? "" :
                    " material=" + (graphic.material == null ? "none" : graphic.material.name + "/" + (graphic.material.shader == null ? "none" : graphic.material.shader.name)
                    + " kw=" + string.Join(",", graphic.material.shaderKeywords)) + " color=" + graphic.color.ToString("F2") +
                    " crColor=" + graphic.canvasRenderer.GetColor().ToString("F2")));
            }
        }

        // -rub-find: the renderers whose hierarchy path matches, whatever their state.
        static void FindRenderers()
        {
            int count = 0;
            foreach (Renderer renderer in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (!renderer.gameObject.scene.IsValid()) continue;  // assets and prefabs
                string path = Hierarchy.Full(renderer.transform);
                if (!findPattern.IsMatch(path)) continue;
                count++;
                var line = new StringBuilder("RUB_FIND ").Append(path).Append(" [").Append(renderer.gameObject.scene.name).Append("]")
                    .Append(" active=").Append(renderer.gameObject.activeInHierarchy ? 1 : 0)
                    .Append(" enabled=").Append(renderer.enabled ? 1 : 0)
                    .Append(" visible=").Append(renderer.isVisible ? 1 : 0)
                    .Append(" layer=").Append(renderer.gameObject.layer)
                    .Append(" bounds=").Append(renderer.bounds.center.ToString("F2")).Append(renderer.bounds.size.ToString("F2"));
                var spriteRenderer = renderer as SpriteRenderer;
                if (spriteRenderer != null)
                {
                    Sprite sprite = spriteRenderer.sprite;
                    line.Append(" sprite=").Append(sprite == null ? "none" : sprite.name + "@" + (sprite.texture == null ? "?" : sprite.texture.name) +
                        sprite.rect.ToString("F0") + " verts=" + sprite.vertices.Length)
                        .Append(" draw=").Append(spriteRenderer.drawMode).Append(" size=").Append(spriteRenderer.size.ToString("F1"))
                        .Append(" scale=").Append(renderer.transform.lossyScale.ToString("F2"));
                }
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter != null)
                {
                    Mesh mesh = filter.sharedMesh;
                    line.Append(" mesh=").Append(mesh == null ? "none" : mesh.name + "(" + mesh.vertexCount + "v," + mesh.subMeshCount + "sub)");
                }
                foreach (Material material in renderer.sharedMaterials)
                    line.Append(" mat=").Append(material == null ? "none" : material.name + "/" + (material.shader == null ? "none" : material.shader.name)
                        + "/q" + material.renderQueue + (material.HasProperty("_Color") ? "/" + material.color.ToString("F2") : ""));
                Debug.Log(line.ToString());
            }
            Debug.Log("RUB_FIND " + count + " renderers match " + findPattern);
        }

        // -rub-input-log: each joystick button Unity reports pressed or released (KeyCode.JoystickButton0-19:
        // Unity's own numbering), as RUB_INPUT lines.
        static void LogInput()
        {
            Pad.LogAxes();  // input: the axes and the mouse too (Input.cs)
            for (int i = 0; i < 20; i++)
            {
                var key = (KeyCode)((int)KeyCode.JoystickButton0 + i);
                if (Input.GetKeyDown(key)) Debug.Log("RUB_INPUT down " + key);
                if (Input.GetKeyUp(key)) Debug.Log("RUB_INPUT up " + key);
            }
        }

        // The share of the screen a world-space box covers, clipped to the screen (1: all of it).
        static float ScreenShare(Camera view, Bounds bounds)
        {
            Vector3 a = view.WorldToScreenPoint(bounds.min), b = view.WorldToScreenPoint(bounds.max);
            float width = Mathf.Min(Mathf.Max(a.x, b.x), Screen.width) - Mathf.Max(Mathf.Min(a.x, b.x), 0f);
            float height = Mathf.Min(Mathf.Max(a.y, b.y), Screen.height) - Mathf.Max(Mathf.Min(a.y, b.y), 0f);
            return width <= 0f || height <= 0f ? 0f : width * height / ((float)Screen.width * Screen.height);
        }

        // -rub-exceptions: UniTask's unobserved exceptions (the game's async code; UniTask logs them with an empty stack on
        // the PS Vita) logged here instead, with the method that threw (TargetSite), the stack IL2CPP has and the inner
        // exceptions (RUB_EXCEPTION). UniTask is found by name: RubCompat doesn't reference it.
        static void WatchExceptions()
        {
            Debug.unityLogger.logHandler = new ExceptionLogHandler(Debug.unityLogger.logHandler);
            Type scheduler = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Cysharp.Threading.Tasks.UniTaskScheduler", false)).FirstOrDefault(t => t != null);
            EventInfo unobserved = scheduler == null ? null : scheduler.GetEvent("UnobservedTaskException", BindingFlags.Static | BindingFlags.Public);
            if (unobserved == null)
            {
                Debug.Log("RUB_EXCEPTION UniTaskScheduler.UnobservedTaskException not found");
                return;
            }
            Action<Exception> handler = LogException;
            unobserved.AddEventHandler(null, handler);
            Debug.Log("RUB_EXCEPTION watching UniTask's unobserved exceptions");
        }

        // The log handler, wrapped: the exceptions that reach it (Debug.LogException, and those Unity logs from a
        // script's message, if it routes them here) are logged with their throw site and the object they came from.
        sealed class ExceptionLogHandler : ILogHandler
        {
            readonly ILogHandler inner;
            public ExceptionLogHandler(ILogHandler inner) { this.inner = inner; }

            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
            {
                inner.LogFormat(logType, context, format, args);
            }

            public void LogException(Exception exception, UnityEngine.Object context)
            {
                try
                {
                    Debug.Log("RUB_EXCEPTION from " + (context == null ? "no object" : context.GetType().Name + " '" + context.name + "'"));
                    Diag.LogException(exception);
                }
                catch (Exception) { }
                inner.LogException(exception, context);
            }
        }

        static void LogException(Exception e)
        {
            var text = new StringBuilder("RUB_EXCEPTION");
            for (int depth = 0; e != null && depth < 4; depth++, e = e.InnerException)
            {
                MethodBase site = null;
                try { site = e.TargetSite; } catch (Exception) { }
                text.Append(depth == 0 ? " " : "\n  inner ").Append(e.GetType().Name).Append(": ").Append(e.Message)
                    .Append(" at ").Append(site == null ? "?" : (site.DeclaringType == null ? "" : site.DeclaringType.FullName + ".") + site.Name)
                    .Append("\n").Append(e.StackTrace);
            }
            Debug.Log(text.ToString());
        }

        // -rub-textures <s>: s seconds after each scene load, the loaded textures' memory (RUB_TEXTURES), estimated from
        // their size, format and mips, by kind and format, and the largest by name: what fills the PS Vita's video memory.
        static void LogTextures()
        {
            var rows = new List<KeyValuePair<string, long>>();
            var byKind = new Dictionary<string, long>();
            long total = 0;
            foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                long bytes;
                string kind;
                var rt = t as RenderTexture;
                var t2 = t as Texture2D;
                if (rt != null)
                {
                    int color = rt.format == RenderTextureFormat.ARGB32 ? 4 : rt.format == RenderTextureFormat.ARGBHalf ? 8 : rt.format == RenderTextureFormat.R8 ? 1 : 2;
                    bytes = (long)rt.width * rt.height * (color + (rt.depth > 0 ? 4 : 0)) * Math.Max(1, rt.antiAliasing);
                    kind = "RT_" + rt.format;
                    if (!rt.IsCreated()) kind += "_uncreated";  // memperf: an asset not drawn into yet holds no video memory
                }
                else if (t2 != null)
                {
                    double bpp;
                    switch (t2.format)
                    {
                        case TextureFormat.Alpha8: bpp = 1; break;
                        case TextureFormat.DXT1: bpp = 0.5; break;
                        case TextureFormat.DXT5: bpp = 1; break;
                        case TextureFormat.RGB24: case TextureFormat.RGBA32: case TextureFormat.ARGB32: bpp = 4; break;
                        default: bpp = 2; break;
                    }
                    bytes = (long)(t2.width * (double)t2.height * bpp * (t2.mipmapCount > 1 ? 4.0 / 3.0 : 1.0));
                    kind = t2.format.ToString();
                }
                else
                {
                    bytes = (long)t.width * t.height * 4;
                    kind = t.GetType().Name;
                }
                total += bytes;
                long sum;
                byKind.TryGetValue(kind, out sum);
                byKind[kind] = sum + bytes;
                rows.Add(new KeyValuePair<string, long>(t.name.Replace(' ', '_') + ":" + t.width + "x" + t.height + ":" + kind, bytes));
            }
            Debug.Log("RUB_TEXTURES " + rows.Count + " textures " + (total / 1048576.0).ToString("F1", Inv) + " MB; " +
                      string.Join(" ", byKind.OrderByDescending(p => p.Value).Select(p => p.Key + "=" + (p.Value / 1048576.0).ToString("F1", Inv)).ToArray()));
            Debug.Log("RUB_TEXTURES_TOP " + string.Join(" ", rows.OrderByDescending(p => p.Value).Take(30)
                .Select(p => p.Key + "=" + (p.Value / 1048576.0).ToString("F2", Inv)).ToArray()));
            if (RubFlags.Word(args, "-rub-textures", 2) == "all")  // memperf: every texture, 100 a line
            {
                string[] all = rows.OrderByDescending(p => p.Value).Select(p => p.Key + "=" + (p.Value / 1048576.0).ToString("F3", Inv)).ToArray();
                for (int i = 0; i < all.Length; i += 100)
                    Debug.Log("RUB_TEXTURES_ALL " + string.Join(" ", all.Skip(i).Take(100).ToArray()));
            }
        }

        // The title is loaded additively over GameStartup, which stays the active scene.
        // The game's LevelLoader ignores a Load while one is running (its isLoading), and the title's load runs on for
        // seconds after the scene itself has loaded.
        static bool TitleLoaded()
        {
            if (!SceneManager.GetSceneByName("TitleMenu").isLoaded) return false;
            if (levelLoaderType == null)
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if ((levelLoaderType = assembly.GetType("LevelLoader")) != null) break;
            if (levelLoaderType == null) return true;
            UnityEngine.Object loader = UnityEngine.Object.FindObjectOfType(levelLoaderType);
            PropertyInfo loading = levelLoaderType.GetProperty("isLoading");
            return loader == null || loading == null || !(bool)loading.GetValue(loader, null);
        }

        static Type levelLoaderType;

        // -rub-scene: the game's own ApplicationCore.LoadLevel(name), by reflection, as its doors and menus load a level:
        // it sets the game play state and makes GamePlayCore (the player) first. A bare SceneManager.LoadScene of a
        // fight from GameStartup left no GamePlayCore: LevelManager.SetUp and every frame's LevelCamControl,
        // BloodDustDisplay, PlayerUI, FocusItem and boss conditions threw NREs that the game never has. False when the
        // game has no such method (the caller loads the scene itself).
        static bool GameLoadLevel(string scene)
        {
            try
            {
                Type core = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if ((core = assembly.GetType("ApplicationCore")) != null) break;
                if (core == null) return false;
                PropertyInfo instance = null;
                for (Type t = core; t != null && instance == null; t = t.BaseType)
                    instance = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                MethodInfo load = core.GetMethods().FirstOrDefault(m => m.Name == "LoadLevel" && m.GetParameters().Length > 0 &&
                    m.GetParameters()[0].ParameterType == typeof(string));
                if (instance == null || load == null) return false;
                object target = instance.GetValue(null, null);
                // A new game first, as the title's empty save slot does (DataSaver.CreateNewGameData and its backup).
                MethodInfo newGame = core.GetMethod("SetNewGame", Type.EmptyTypes);
                if (newGame != null && TitleLoaded())
                {
                    newGame.Invoke(target, null);
                    Debug.Log("RUB_DIAG new game data written");
                }
                ParameterInfo[] parameters = load.GetParameters();
                var values = new object[parameters.Length];
                values[0] = scene;
                for (int i = 1; i < parameters.Length; i++)
                {
                    values[i] = parameters[i].DefaultValue != DBNull.Value && parameters[i].DefaultValue != Missing.Value ? parameters[i].DefaultValue
                        : parameters[i].ParameterType.IsValueType ? Activator.CreateInstance(parameters[i].ParameterType) : null;
                    if (values[i] != null && parameters[i].ParameterType.IsEnum && values[i].GetType() != parameters[i].ParameterType)
                        values[i] = Enum.ToObject(parameters[i].ParameterType, values[i]);
                }
                load.Invoke(target, values);
                Debug.Log("RUB_DIAG " + scene + " through the game's ApplicationCore.LoadLevel");
                return true;
            }
            catch (Exception e)
            {
                Debug.Log("RUB_DIAG ApplicationCore.LoadLevel(" + scene + ") failed, loading the scene itself: " + e);
                return false;
            }
        }

        // -rub-directors: each PlayableDirector (Timeline) with its state, time, length and asset, and the scenes and
        // their root objects (active of all), for a run that stops somewhere a timeline should take it on.
        static void LogDirectors()
        {
            var line = new StringBuilder("RUB_DIRECTORS");
            foreach (UnityEngine.Playables.PlayableDirector d in Resources.FindObjectsOfTypeAll<UnityEngine.Playables.PlayableDirector>())
            {
                if (!d.gameObject.scene.IsValid()) continue;
                line.Append(' ').Append(d.name.Replace(' ', '_')).Append('{').Append(d.gameObject.activeInHierarchy && d.enabled ? "on" : "off")
                    .Append(',').Append(d.state).Append(',').Append(d.time.ToString("F1", Inv)).Append('/').Append(d.duration.ToString("F1", Inv))
                    .Append(',').Append(d.playableAsset == null ? "none" : d.playableAsset.name.Replace(' ', '_')).Append('}');
            }
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                GameObject[] roots = scene.GetRootGameObjects();
                line.Append(" scene:").Append(scene.name).Append('=').Append(roots.Count(r => r.activeSelf)).Append('/').Append(roots.Length);
            }
            Debug.Log(line.ToString());
        }

        void Beat(float now)
        {
            int gc = GC.CollectionCount(0);
            int visible = 0, renderers = 0, lit = 0;
            var lights = new Dictionary<LightType, int>();
            foreach (Light light in FindObjectsOfType<Light>())
            {
                if (!light.enabled || light.intensity <= 0f || !light.gameObject.activeInHierarchy) continue;
                lit++;
                int count;
                lights.TryGetValue(light.type, out count);
                lights[light.type] = count + 1;
            }
            var visibleByName = visibleTop ? new Dictionary<string, int>() : null;
            var coverByName = visibleTop ? new Dictionary<string, float>() : null;
            // Screen coverage: the visible renderers' screen areas (their bounds, clipped to the screen) over
            // the screen's, summed: how many times the GPU fills the screen with them, its fill-rate load.
            Camera view = Camera.main ?? (Camera.allCamerasCount > 0 ? Camera.allCameras[0] : null);
            float cover = 0f;
            foreach (Renderer renderer in FindObjectsOfType<Renderer>())
            {
                if (!renderer.enabled) continue;
                renderers++;
                if (!renderer.isVisible) continue;
                visible++;
                float area = view == null ? 0f : ScreenShare(view, renderer.bounds);
                cover += area;
                if (coverByName != null && area > 0f)
                {
                    Material material = renderer.sharedMaterial;
                    string coverKey = new string(renderer.name.Where(c => !char.IsDigit(c)).ToArray()).Replace(' ', '_') + "@" +
                                      renderer.sortingLayerName + "/" + (material == null || material.shader == null ? "none" : material.shader.name.Replace(' ', '_'));
                    float sum;
                    coverByName.TryGetValue(coverKey, out sum);
                    coverByName[coverKey] = sum + area;
                }
                if (visibleByName == null) continue;
                // By name, digits dropped ("Enemy12" and "Enemy3" together), with the sorting layer.
                string key = new string(renderer.name.Where(c => !char.IsDigit(c)).ToArray()).Replace(' ', '_') + "@" + renderer.sortingLayerName;
                int n;
                visibleByName.TryGetValue(key, out n);
                visibleByName[key] = n + 1;
            }
            var line = new StringBuilder("HEARTBEAT");
            line.Append(" t=").Append((now - started).ToString("F1", Inv));
            line.Append(" scene=").Append(SceneManager.GetActiveScene().name.Replace(' ', '_'));
            line.Append(" fps=").Append((frames / (now - lastBeat)).ToString("F1", Inv));
            line.Append(" ms=").Append((frameSum / Math.Max(frames, 1)).ToString("F2", Inv));
            line.Append(" worst=").Append(worst.ToString("F1", Inv));
            FrameStats.Beat(line);  // rubinite-autoplay: p50/p95/p99, over16/33/50 of this window (Autoplay.cs)
            GameSpeed.Beat(line);  // timing: speed= game s per real s at time scale 1, and the clocks (GameSpeed.cs)
            line.Append(" cover=").Append(cover.ToString("F2", Inv));
            line.Append(" gc=").Append(gc - collections);
            line.Append(" heapMB=").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("F1", Inv));
            // Allocated per second, the heartbeat's own lines among it (some KB; on the PS Vita, Gc.Allocated).
            long nowAllocated = Gc.Allocated();
            line.Append(" allocKBs=").Append(((nowAllocated - allocated) / 1024.0 / (now - lastBeat)).ToString("F0", Inv));
            // The PS Vita's free memory (UnityEngine.PSVita.Diagnostics, kept by link.xml; read by reflection, as
            // RubCompat is built for Windows too): main memory, video memory (CDRAM) and physically contiguous.
            foreach (KeyValuePair<string, MethodInfo> free in FreeMemory)
                line.Append(' ').Append(free.Key).Append("MB=").Append((Convert.ToInt64(free.Value.Invoke(null, null)) / 1048576.0).ToString("F1", Inv));
            line.Append(" renderers=").Append(renderers).Append(" visible=").Append(visible);
            // The sources Unity's audio update goes through each frame (AudioManager::Update): all, enabled, playing.
            int sources = 0, enabledSources = 0, playing = 0;
            foreach (AudioSource source in FindObjectsOfType<AudioSource>())
            {
                sources++;
                if (!source.enabled) continue;
                enabledSources++;
                if (source.isPlaying) playing++;
            }
            line.Append(" audioSources=").Append(sources).Append('/').Append(enabledSources).Append('/').Append(playing);
            line.Append(" lights=").Append(lit);
            foreach (KeyValuePair<LightType, int> pair in lights) line.Append(' ').Append(pair.Key).Append('=').Append(pair.Value);
            Debug.Log(line.ToString());
            if (directors) LogDirectors();
            if (visibleByName != null)
                Debug.Log("RUB_VISIBLE " + string.Join(" ", visibleByName.OrderByDescending(p => p.Value).Take(16).Select(p => p.Key + "=" + p.Value).ToArray()));
            if (coverByName != null)
                Debug.Log("RUB_COVER " + string.Join(" ", coverByName.OrderByDescending(p => p.Value).Take(16)
                    .Select(p => p.Key + "=" + p.Value.ToString("F2", Inv)).ToArray()));
            string profile = Prof.Report(frames);  // a RUB_PROF=1 build's timings (compat/Prof.cs)
            if (profile != null) Debug.Log(profile);
            string phases = Phases.Report(frames);  // -rub-phases (compat/Phases.cs)
            if (phases != null) Debug.Log(phases);
            lastBeat = now;
            frames = 0;
            frameSum = 0;
            worst = 0f;
            collections = gc;
            allocated = Gc.Allocated();
        }
    }

}

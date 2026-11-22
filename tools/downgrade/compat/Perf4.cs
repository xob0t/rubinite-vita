using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;

// The fights' frame under fight load on the PS Vita, round 4 (perf4 agent; docs/performance.md, "Round 4").
// No MonoBehaviour of its own (so a code module works on any data build): scene loads through SceneManager.sceneLoaded,
// later work through Application.onBeforeRender, once a frame.
//
// 2D physics in a fight is 2.5-13 ms a frame on the console (PlagueRoot 13), and it feeds on itself: the levels'
// fixed step is 0.016 s, so a 40-70 ms frame runs 2.5-4.4 steps. The game's own code asks the physics only through
// queries (Collider2D.Overlap with a layer mask, Physics2D.Raycast/CircleCast/BoxCast with masks or the default
// layers), which don't read the layer collision matrix; contacts matter only for the bodies' collision response and the
// few trigger/collision callbacks (OnTrigger*2D / OnCollision*2D on 6 game scripts, AmplifyColorVolume2D, Cinemachine's
// trigger action and impulse source, FMOD's EventHandler). It never calls IsTouching or GetContacts.
//
// Cuts (each its flag; off until the console has measured them):
//   -rub-fps game|30|30t|60  The frame rate the PS Vita build holds, whatever the save's frame-rate mode (the game's
//                            DataSaver.ApplyFrameRateMode sets vSyncCount 1 for VSync, 2 for its HalfVSync, or 0 and a
//                            targetFrameRate). 30: vSyncCount 2 (the game's HalfVSync, every second vblank); 30t:
//                            vSyncCount 0 and targetFrameRate 30 (in case the player ignores vSyncCount 2); 60: vSyncCount
//                            1. Checked every frame, so the game's own apply (options, loads) is undone at once. Logs
//                            RUB_PERF4 fps lines when it sets them. The first target is a steady 30 in every fight.
//   -rub-ui-split on|off     Each UGUI graphic dirty on more than -rub-ui-split-share percent (30) of the frames of a 3 s window (an animated HP bar,
//                            icon or counter) gets a Canvas of its own (a nested canvas, its sorting inherited, and a
//                            GraphicRaycaster when its root canvas has one), so its rebuilds no longer rebuild its
//                            root canvas's whole batch. One more draw call each. At most 24 alive at a time, never a root canvas, a
//                            graphic with a Canvas already, or one under a layout group. Logs RUB_PERF4 ui split lines.
//   -rub-physics-prune on|off   The layer collision matrix cut to the layer pairs whose contacts anything uses: a pair
//                            stays when one side has a solid (non-trigger) collider on a dynamic body (or a kinematic one
//                            with full kinematic contacts) and the other a solid collider, or when either side has a
//                            collider whose GameObject or Rigidbody2D's GameObject has a callback receiver (a component
//                            with OnTrigger*2D or OnCollision*2D) or is used by an effector. Every other pair the matrix
//                            allows only makes trigger contacts nobody reads (Box2D keeps a contact for each overlapping
//                            trigger pair, every step). Looked at over every collider loaded (scenes, inactive ones and
//                            prefabs in memory) 1 s and 4 s after each scene load, then every 10 s; a pair once needed is
//                            put back. Pairs the game itself turns off stay off. Logs RUB_PERF4 prune lines.
//   -rub-physics-interp off|game  off: no Rigidbody2D interpolates (PlagueRoot's 22 segments, the player), so
//                            PreUpdate.Physics2DUpdate (0.6-1.4 ms a frame in the fights) has no poses to blend. With
//                            -rub-fixed-step auto the step is about a frame, so a body moves once a frame anyway; at the
//                            game's step a body would move twice on every 24th frame at 60 fps. Same timer as the prune.
//   -rub-physics-iter v,p    Physics2D.velocityIterations, positionIterations (the game's 8,3): the solver's cost per
//                            contact.
//   -rub-physics-mt-jobs n   With -rub-physics-mt on (Threads.cs): the job options' per-job counts set to n (Unity's
//                            defaults split only large worlds), so a fight's few hundred contacts reach both workers.
//   -rub-burn-idle on|off    Combustion_Debuff (the burning debuff, on the player and the bosses) calls Clear() every frame
//                            nobody burns, and Clear reads its ParticleSystem's isPlaying and particleCount, which sync
//                            the particle jobs; on Vita3K that is 17.8-22.8 ms of EyesTree's 25-32 ms of scripts a frame
//                            (RUB_PROF, bot fighting), and perf3 saw 186 ms there in Nestling's collapse, blocked time. With
//                            on, while the particle's GameObject is inactive (the state Clear leaves it in) those two
//                            read "not playing, no particles" without touching the system (rewriter RouteBurnParticles).
//   -rub-pool-spread <ms>    ObjectPooler.Init builds every pool of the level at once as a fight scene starts (275-739 objects:
//                            Beast 417, PlagueRoot 739, Ghost 626), one frame of seconds on the console (Beast: ~3.7 s
//                            between its pool's load and 'ObjectPooler init', at the boss's appear cutscene). With a
//                            budget, Init makes one object per pool (rewriter SpreadPoolInit) and the rest are made in the
//                            next frames, at most <ms> of each frame, into the same queues; a spawn that finds its queue
//                            empty meanwhile instantiates on the spot, as the game already does. 0/off: the game's.
//   -rub-no-keyboard on|off  InControl's keyboard: each KeyMapping.IsPressed is an Input.GetKey or two, asked by every keyboard
//                            binding of the game's 105 actions (6 action sets) every frame (console RUB_PROF under the bot:
//                            InControlManager.Update ~1 ms + PlayerActionSet.Update ~0.7 ms in every scene). The PS Vita has no
//                            keyboard (its pad is the port's own device, rewriter VitaPadDevice): with on, IsPressed is false
//                            without asking Input (rewriter NoKeyboardReads). Input.anyKey is left alone.
//   -rub-hazard-every n      The static hazards' ColliderTrigger (driven by a CombustionTrigger or a NestlingLava: Nestling's 90,
//                            4.0 ms a frame on the console) run their Collider2D.Overlap on every nth frame, staggered; burning
//                            builds up over time anyway. Attack triggers keep every frame (rewriter ThrottleHazardTriggers).
//   -rub-focus-lite on|off   FocusItem.Update (each focus target: 6 in EyesTree's fight, 1.9 ms a frame on the console) raycasts for
//                            walls on "(frameCount + wallCheckPhase) % 1", every frame (the phase is the Switch build's stagger,
//                            its interval compiled to 1 here), and its SetDistanceWarningArrowAngle writes a rotation and a
//                            local position every frame. With on, the wall check runs every 4th frame (staggered by the phase)
//                            and the two transform writes only when the value changes (rewriter LighterFocusItems).
//   -rub-canvas-cache on|off CanvasIdleDisabler.LateUpdate (2-5 canvases, 0.17-0.45 ms a frame on the console) asks
//                            GetComponentInChildren<Graphic>(false) over its whole canvas every frame, to turn the canvas
//                            off while nothing in it is active. With on, the graphic it found is remembered: while that one
//                            is still active in the hierarchy the answer is the same without the walk; otherwise it walks
//                            again (rewriter CachedCanvasGraphic). Same result every frame.
//   -rub-cine-late on|off    The game's CinemachineBrains use SmartUpdate: besides LateUpdate they update after every physics
//                            step (AfterPhysics, 0.6 ms a frame in Ghost's fight on the console). With on, 1 s and 5 s after
//                            each scene load the brains in memory get m_UpdateMethod LateUpdate (once a frame), the game's
//                            value back when off.
//                            The player's body interpolates; with the auto step a body moves about once a frame anyway.
//   -rub-anim-half on|off    Cosmetic Animators (HUD and focus icons, decoration; not the player's, an enemy's, one with a
//                            Collider2D below it or one a Timeline drives) at half rate by hand, and world ones not updated
//                            while off screen (class AnimDiet below). A visual cut: the user accepts those (2026-11-22).
// The game's own Switch cuts (IsSwitchRuntime false compiled them out of the PC build; rewriter RestoreSwitchCuts puts
// them back, class SwitchCuts below decides):
//   -rub-focus-throttle on|off  (on on the PS Vita) SwitchFocusBarThrottle: each focus item's ring Animator (9 in EyesTree's fight) turned off
//                            and evaluated by hand only when the ring's state or fill (1/64 steps, at most every 2nd
//                            frame) changes; the game's FocusItem already defers its alpha writes to it.
//   -rub-idle-sleep on|off   (on on the PS Vita) SwitchAnimatorIdleSleep (EyesTree's 176 TreeRoot parts): a part's Animator off while it rests
//                            in its 0-length idle pose; TreeRootLine wakes them before they move.
//   -rub-mask-throttle off|switch|n  PlagueRootMaskCameraThrottle (PlagueRoot's 3 fixed mask cameras): every 5th frame
//                            (switch, the scene's value) or every nth, and not while their content (PoisonWater) is gone.
// Probes (off unless given):
//   -rub-physics-report <s>  Every s seconds a RUB_PERF4 physics line: physics steps per frame since the last line,
//                            bodies (dynamic, kinematic, static, awake, continuous, interpolated), active colliders by type
//                            (triggers, static ones, the ones moved by their transform between two frames while static),
//                            contacts (trigger and solid pairs) and the top layer pairs and objects by contacts.
//   -rub-ui-dirty <s>        Every s seconds a RUB_PERF4 ui line: what UGUI rebuilt a frame (its graphic and layout queues,
//                            read just before CanvasUpdateRegistry's own Canvas.willRenderCanvases handler drains them),
//                            by root canvas and the top elements by the share of frames they were dirty. A UGUI Graphic an
//                            Animator animates is set all dirty on every frame the Animator writes it, and any dirty
//                            graphic makes its canvas rebuild its whole batch (PlayerUpdateCanvases, 2.1-3.4 ms a frame
//                            in every fight).
//   -rub-animators <s>       Every s seconds a RUB_PERF4 animators line: enabled Animators (visible, culling mode, update
//                            mode, by controller) and playing PlayableDirectors.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Perf4
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static bool installed, prune, noInterp, burnIdle;
        static float poolBudgetMs;
        internal static bool noKeyboard;
        internal static int hazardEvery = 1;
        internal static bool focusLite;
        internal static bool canvasCache;
        internal static bool cineLate, cineManaged;
        static bool animDietInstalled;
        static string fpsMode = "game";
        static int fpsSets;
        internal static bool uiSplit;
        internal static float uiShare = 0.3f;
        static float uiEvery, nextUi = float.MaxValue;
        static float physicsEvery, animEvery, nextPhysics = float.MaxValue, nextAnim = float.MaxValue, nextPrune = float.MaxValue;
        static float lastFixedTime = -1f;
        static readonly int[] steps = new int[8];

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            prune = RubFlags.Value(args, "-rub-physics-prune", "off", "off") == "on";
            fpsMode = RubFlags.Value(args, "-rub-fps", "game", "game");
            if (fpsMode != "30" && fpsMode != "30t" && fpsMode != "60") fpsMode = "game";
            uiSplit = RubFlags.Value(args, "-rub-ui-split", "off", "off") == "on";
            uiEvery = RubFlags.Number(args, "-rub-ui-dirty", 0f);
            noInterp = RubFlags.Value(args, "-rub-physics-interp", "game", "game") == "off";
            burnIdle = RubFlags.Value(args, "-rub-burn-idle", "off", "off") == "on";
            poolBudgetMs = RubFlags.Number(args, "-rub-pool-spread", 0f);
            noKeyboard = RubFlags.Value(args, "-rub-no-keyboard", "off", "off") == "on";
            hazardEvery = Mathf.Max(1, RubFlags.Int(args, "-rub-hazard-every", 1));
            focusLite = RubFlags.Value(args, "-rub-focus-lite", "off", "off") == "on";
            canvasCache = RubFlags.Value(args, "-rub-canvas-cache", "off", "off") == "on";
            cineLate = RubFlags.Value(args, "-rub-cine-late", "off", "off") == "on";
            cineManaged = cineLate;
            AnimDiet.on = RubFlags.Value(args, "-rub-anim-half", "off", "off") == "on";
            if (AnimDiet.on)
            {
                animDietInstalled = true;
                AnimDiet.Install();
            }
            SceneManager.sceneLoaded += (scene, mode) =>
            {
                if (!cineManaged) return;
                nextCine = Time.realtimeSinceStartup + 1f;
                cineSecond = Time.realtimeSinceStartup + 5f;
            };
            uiShare = Mathf.Clamp(RubFlags.Number(args, "-rub-ui-split-share", 30f), 1f, 100f) / 100f;
            if (uiSplit || uiEvery > 0f) Ui.Install();
            physicsEvery = RubFlags.Number(args, "-rub-physics-report", 0f);
            animEvery = RubFlags.Number(args, "-rub-animators", 0f);
            string iter = RubFlags.Value(args, "-rub-physics-iter");
            if (iter != null)
            {
                string[] vp = iter.Split(',');
                int v, p;
                if (vp.Length == 2 && int.TryParse(vp[0], NumberStyles.Integer, Inv, out v) && int.TryParse(vp[1], NumberStyles.Integer, Inv, out p))
                {
                    Physics2D.velocityIterations = Mathf.Max(1, v);
                    Physics2D.positionIterations = Mathf.Max(1, p);
                }
            }
            int jobs = RubFlags.Int(args, "-rub-physics-mt-jobs", 0);
            if (jobs > 0) Jobs(jobs);
            Debug.Log("RUB_PERF4 physics prune " + (prune ? "on" : "off") + ", interpolation " + (noInterp ? "off" : "game") + ", burn idle " + (burnIdle ? "on" : "off") +
                      ", pool spread " + (poolBudgetMs > 0f ? poolBudgetMs.ToString("F0", Inv) + " ms" : "off") +
                      ", no keyboard " + (noKeyboard ? "on" : "off") + ", hazard triggers every " + hazardEvery + ", focus lite " + (focusLite ? "on" : "off") + ", canvas cache " + (canvasCache ? "on" : "off") + ", cinemachine late " + (cineLate ? "on" : "off") + ", anim half " + (AnimDiet.on ? "on" : "off") + ", iterations " + Physics2D.velocityIterations + "," + Physics2D.positionIterations +
                      ", multithreading " + Physics2D.jobOptions.useMultithreading + (jobs > 0 ? " (" + jobs + " a job)" : "") +
                      ", fixed step " + Time.fixedDeltaTime.ToString("F4", Inv) + ", maximum delta " + Time.maximumDeltaTime.ToString("F3", Inv) +
                      ", queriesHitTriggers " + Physics2D.queriesHitTriggers + ", autoSyncTransforms " + Physics2D.autoSyncTransforms + ", callbacksOnDisable " + Physics2D.callbacksOnDisable);
            if (fpsMode != "game") HoldFrameRate();
            if (!prune && !noInterp && fpsMode == "game" && poolBudgetMs <= 0f && !cineManaged && !AnimDiet.on && physicsEvery <= 0f && animEvery <= 0f && !uiSplit && uiEvery <= 0f) return;
            if (uiEvery > 0f) nextUi = uiEvery;
            if (physicsEvery > 0f) nextPhysics = physicsEvery;
            if (animEvery > 0f) nextAnim = animEvery;
            SceneManager.sceneLoaded += SceneLoaded;
            Application.onBeforeRender += Tick;
        }

        static void Jobs(int n)
        {
            PhysicsJobOptions2D o = Physics2D.jobOptions;
            o.interpolationPosesPerJob = n;
            o.newContactsPerJob = n;
            o.collideContactsPerJob = n;
            o.clearFlagsPerJob = n;
            o.clearBodyForcesPerJob = n;
            o.syncDiscreteFixturesPerJob = n;
            o.syncContinuousFixturesPerJob = n;
            o.findNearestContactsPerJob = n;
            o.updateTriggerContactsPerJob = n;
            o.islandSolverBodiesPerJob = n;
            o.islandSolverContactsPerJob = n;
            o.islandSolverCostThreshold = n;
            Physics2D.jobOptions = o;
        }

        static readonly List<float> pruneAt = new List<float>();

        static void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!prune && !noInterp) return;
            float now = Time.realtimeSinceStartup;
            pruneAt.Add(now + 1f);
            pruneAt.Add(now + 4f);
            nextPrune = now + 14f;
        }

        static int movedFrame = -1;

        // ---- -rub-ab run-time switches (compat/MultiRun.cs lists them): focus-throttle, idle-sleep, burn-idle ----

        static System.Type FindType(string name)
        {
            foreach (Assembly a in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                System.Type t = a.GetType(name);
                if (t != null) return t;
            }
            return null;
        }

        static PropertyInfo GameStatic(string type, string property)
        {
            System.Type t = FindType(type);
            return t == null ? null : t.GetProperty(property, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        }

        // focus-throttle: the game's SwitchFocusBarThrottle.Enabled (each throttle takes its ring over or releases it in its
        // LateUpdate; throttles are attached as focus items start, so on works only where they were attached: -rub-focus-throttle on,
        // the PS Vita default). idle-sleep: SwitchAnimatorIdleSleep.GlobalEnabled (off wakes every sleeping part) and ours.
        // burn-idle: Perf4's flag, read on every call.
        public static bool AbSet(string name, string value)
        {
            if (!installed) Install(ProbeFiles.Args);
            int every;
            if (name == "hazard-every")
            {
                if (!int.TryParse(value, NumberStyles.Integer, Inv, out every) || every < 1 || every > 8) return false;
                hazardEvery = every;
                return true;
            }
            if (value != "on" && value != "off") return false;
            bool on = value == "on";
            PropertyInfo p;
            switch (name)
            {
                case "focus-throttle":
                    p = GameStatic("SwitchFocusBarThrottle", "Enabled");
                    if (p == null) return false;
                    p.SetValue(null, on, null);
                    SwitchCuts.focusThrottle = on;
                    return true;
                case "idle-sleep":
                    p = GameStatic("SwitchAnimatorIdleSleep", "GlobalEnabled");
                    if (p == null) return false;
                    SwitchCuts.idleSleep = on;
                    p.SetValue(null, on, null);
                    return true;
                case "burn-idle":
                    burnIdle = on;
                    return true;
                case "no-keyboard":
                    noKeyboard = on;
                    return true;
                case "focus-lite":
                    focusLite = on;
                    return true;
                case "canvas-cache":
                    canvasCache = on;
                    return true;
                case "anim-half":
                    if (on && !animDietInstalled)
                    {
                        animDietInstalled = true;
                        AnimDiet.Install();
                        Application.onBeforeRender -= Tick;
                        Application.onBeforeRender += Tick;
                    }
                    if (!on && AnimDiet.on) AnimDiet.Release();
                    AnimDiet.on = on;
                    return true;
                case "cine-late":
                    cineLate = on;
                    if (!cineManaged)
                    {
                        cineManaged = true;
                        Application.onBeforeRender -= Tick;  // registered once, whatever Install did
                        Application.onBeforeRender += Tick;
                    }
                    CineApply();
                    return true;
            }
            return false;
        }

        public static string AbRead(string name)
        {
            if (!installed) Install(ProbeFiles.Args);
            PropertyInfo p;
            switch (name)
            {
                case "focus-throttle":
                    p = GameStatic("SwitchFocusBarThrottle", "Enabled");
                    return p != null && (bool)p.GetValue(null, null) && SwitchCuts.focusThrottle ? "on" : "off";
                case "idle-sleep":
                    p = GameStatic("SwitchAnimatorIdleSleep", "GlobalEnabled");
                    return p != null && (bool)p.GetValue(null, null) && SwitchCuts.idleSleep ? "on" : "off";
                case "burn-idle":
                    return burnIdle ? "on" : "off";
                case "no-keyboard":
                    return noKeyboard ? "on" : "off";
                case "focus-lite":
                    return focusLite ? "on" : "off";
                case "canvas-cache":
                    return canvasCache ? "on" : "off";
                case "cine-late":
                    return cineLate ? "on" : "off";
                case "anim-half":
                    return AnimDiet.on ? "on" : "off";
                case "hazard-every":
                    return hazardEvery.ToString(Inv);
            }
            return "?";
        }

        // -rub-burn-idle (rewriter RouteBurnParticles): Combustion_Debuff's ParticleSystem.isPlaying / particleCount
        public static bool BurnPlaying(ParticleSystem ps)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (burnIdle && ps != null && !ps.gameObject.activeInHierarchy) return false;
            return ps.isPlaying;
        }

        public static int BurnCount(ParticleSystem ps)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (burnIdle && ps != null && !ps.gameObject.activeInHierarchy) return 0;
            return ps.particleCount;
        }

        // -rub-fps: put the wanted vSyncCount / targetFrameRate back whenever anything else set them
        static void HoldFrameRate()
        {
            int vsync = fpsMode == "30" ? 2 : fpsMode == "60" ? 1 : 0;
            int target = fpsMode == "30t" ? 30 : -1;
            if (QualitySettings.vSyncCount == vsync && Application.targetFrameRate == target) return;
            int was = QualitySettings.vSyncCount, wasTarget = Application.targetFrameRate;
            QualitySettings.vSyncCount = vsync;
            Application.targetFrameRate = target;
            if (fpsSets++ < 20)
                Debug.Log("RUB_PERF4 fps " + fpsMode + ": vSyncCount " + was + " -> " + QualitySettings.vSyncCount + ", targetFrameRate " + wasTarget + " -> " + Application.targetFrameRate);
        }

        // ---- -rub-no-keyboard (rewriter NoKeyboardReads): true = InControl's KeyMapping.IsPressed returns false at once ----
        public static bool NoKeyboard()
        {
            if (!installed) Install(ProbeFiles.Args);
            return noKeyboard;
        }

        // ---- -rub-hazard-every (rewriter ThrottleHazardTriggers): true = this ColliderTrigger skips its Overlap this frame ----
        static readonly Dictionary<int, int> hazardSlot = new Dictionary<int, int>();  // instance id -> slot, -1 = not a hazard
        static readonly List<MonoBehaviour> owners = new List<MonoBehaviour>();
        static int hazardCount;

        public static bool SkipTrigger(MonoBehaviour trigger)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (hazardEvery <= 1) return false;
            int id = trigger.GetInstanceID(), slot;
            if (!hazardSlot.TryGetValue(id, out slot))
            {
                slot = IsHazard(trigger) ? hazardCount++ % hazardEvery : -1;
                hazardSlot[id] = slot;
            }
            return slot >= 0 && (Time.frameCount + slot) % hazardEvery != 0;
        }

        // a ColliderTrigger that a CombustionTrigger or NestlingLava on its object or a parent drives
        static bool IsHazard(MonoBehaviour trigger)
        {
            trigger.GetComponentsInParent(true, owners);
            bool hazard = false;
            foreach (MonoBehaviour b in owners)
            {
                if (b == null) continue;
                string n = b.GetType().Name;
                if (n == "CombustionTrigger" || n == "NestlingLava")
                {
                    hazard = true;
                    break;
                }
            }
            owners.Clear();
            return hazard;
        }

        // ---- -rub-focus-lite (rewriter LighterFocusItems) ----
        // FocusItem.Update's wall-check interval (the game's 1)
        public static int FocusWallEvery()
        {
            if (!installed) Install(ProbeFiles.Args);
            return focusLite ? 4 : 1;
        }

        // FocusItem.SetDistanceWarningArrowAngle's two transform writes, skipped when the value is the same
        public static void SetRotationIfChanged(Transform t, Quaternion q)
        {
            if (focusLite && t.rotation == q) return;
            t.rotation = q;
        }

        public static void SetLocalPositionIfChanged(Transform t, Vector3 v)
        {
            if (focusLite && t.localPosition == v) return;
            t.localPosition = v;
        }

        // ---- -rub-canvas-cache (rewriter CachedCanvasGraphic): CanvasIdleDisabler's GetComponentInChildren<Graphic>(false) ----
        static readonly Dictionary<int, UnityEngine.UI.Graphic> canvasGraphic = new Dictionary<int, UnityEngine.UI.Graphic>();

        public static UnityEngine.UI.Graphic CanvasGraphic(Component self, bool includeInactive)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!canvasCache || includeInactive) return self.GetComponentInChildren<UnityEngine.UI.Graphic>(includeInactive);
            int id = self.GetInstanceID();
            UnityEngine.UI.Graphic g;
            if (canvasGraphic.TryGetValue(id, out g) && g != null && g.gameObject.activeInHierarchy && g.transform.IsChildOf(self.transform)) return g;
            g = self.GetComponentInChildren<UnityEngine.UI.Graphic>(false);
            canvasGraphic[id] = g;
            return g;
        }

        // ---- -rub-pool-spread (rewriter SpreadPoolInit) ----

        sealed class PoolJob
        {
            internal Dictionary<GameObject, Queue<GameObject>> pools;
            internal GameObject prefab;
            internal Queue<GameObject> queue;
            internal Transform parent;
            internal int rest;
        }

        static readonly List<PoolJob> poolJobs = new List<PoolJob>();
        static int poolWanted, poolMade, poolFrames;
        static float poolStart;

        // ObjectPooler.Init's loop bound (pool.maximumCount): the count wanted, and how many Init makes now
        public static int PoolFirst(int wanted)
        {
            if (!installed) Install(ProbeFiles.Args);
            poolWanted = wanted;
            return poolBudgetMs > 0f && wanted > 1 ? 1 : wanted;
        }

        // ObjectPooler.Init's poolDictionary.Add(pool.prefab, queue): added, and the rest of the pool queued for the next frames
        public static void PoolAdd(Dictionary<GameObject, Queue<GameObject>> pools, GameObject prefab, Queue<GameObject> queue)
        {
            pools.Add(prefab, queue);
            int rest = poolWanted - queue.Count;
            if (poolBudgetMs <= 0f || rest <= 0 || prefab == null) return;
            GameObject first = queue.Count > 0 ? queue.Peek() : null;
            if (poolJobs.Count == 0)
            {
                poolStart = Time.realtimeSinceStartup;
                poolMade = poolFrames = 0;
            }
            poolJobs.Add(new PoolJob { pools = pools, prefab = prefab, queue = queue, parent = first != null ? first.transform.parent : null, rest = rest });
        }

        static void PoolTick()
        {
            if (poolJobs.Count == 0) return;
            poolFrames++;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (poolJobs.Count > 0 && watch.Elapsed.TotalMilliseconds < poolBudgetMs)
            {
                PoolJob job = poolJobs[0];
                Queue<GameObject> current;
                // gone: the scene changed or the pooler built its pools again (DestroyAllObject, a new Init)
                if (job.rest <= 0 || job.prefab == null || !job.pools.TryGetValue(job.prefab, out current) || current != job.queue)
                {
                    poolJobs.RemoveAt(0);
                    continue;
                }
                GameObject made = Object.Instantiate(job.prefab);
                if (job.parent != null) made.transform.parent = job.parent;
                made.SetActive(false);
                job.queue.Enqueue(made);
                job.rest--;
                poolMade++;
            }
            if (poolJobs.Count == 0)
                Debug.Log("RUB_PERF4 pool spread: " + poolMade + " objects made over " + poolFrames + " frames, " +
                          (Time.realtimeSinceStartup - poolStart).ToString("F1", Inv) + " s");
        }

        // ---- -rub-cine-late ----
        static FieldInfo brainMethod;
        static System.Type brainType;
        static bool brainLooked;
        static float nextCine, cineSecond;
        static readonly Dictionary<int, object> brainOriginal = new Dictionary<int, object>();

        static void CineApply()
        {
            if (!brainLooked)
            {
                brainLooked = true;
                brainType = FindType("Cinemachine.CinemachineBrain");
                brainMethod = brainType == null ? null : brainType.GetField("m_UpdateMethod", BindingFlags.Instance | BindingFlags.Public);
                if (brainMethod == null) Debug.Log("RUB_PERF4 cinemachine late: no CinemachineBrain.m_UpdateMethod");
            }
            if (brainMethod == null) return;
            object late = System.Enum.ToObject(brainMethod.FieldType, 1);  // UpdateMethod.LateUpdate
            int changed = 0;
            foreach (Object o in Object.FindObjectsOfType(brainType))
            {
                int id = o.GetInstanceID();
                object current = brainMethod.GetValue(o);
                if (!brainOriginal.ContainsKey(id)) brainOriginal[id] = current;
                object want = cineLate ? late : brainOriginal[id];
                if (current.Equals(want)) continue;
                brainMethod.SetValue(o, want);
                changed++;
            }
            if (changed > 0) Debug.Log("RUB_PERF4 cinemachine " + (cineLate ? "late" : "game") + ": " + changed + " brains");
        }

        static void Tick()
        {
            if (AnimDiet.on) AnimDiet.Tick();
            // 1 s and 5 s after each scene load only: Object.FindObjectsOfType walks every object (34,864 in PlagueRoot), and
            // every 2 s it cost 1-8 ms a frame on average (perf4-30-all-v13's PostLateUpdate.PlayerSendFrameStarted, where
            // Application.onBeforeRender runs)
            if (cineManaged && nextCine > 0f && Time.realtimeSinceStartup >= nextCine)
            {
                nextCine = cineSecond;
                cineSecond = 0f;
                CineApply();
            }
            if (poolBudgetMs > 0f) PoolTick();
            if (fpsMode != "game") HoldFrameRate();
            float now = Time.realtimeSinceStartup;
            // physics steps this frame (Time.fixedTime moves by a fixed step per step)
            float ft = Time.fixedTime;
            if (lastFixedTime >= 0f && Time.fixedDeltaTime > 0f)
            {
                int n = Mathf.RoundToInt((ft - lastFixedTime) / Time.fixedDeltaTime);
                steps[Mathf.Clamp(n, 0, steps.Length - 1)]++;
            }
            lastFixedTime = ft;
            if (prune || noInterp)
            {
                bool due = now >= nextPrune;
                for (int i = pruneAt.Count - 1; i >= 0; i--)
                    if (now >= pruneAt[i])
                    {
                        pruneAt.RemoveAt(i);
                        due = true;
                    }
                if (due)
                {
                    if (now >= nextPrune) nextPrune = now + 10f;
                    if (prune) Prune();
                    if (noInterp) NoInterpolation();
                }
            }
            if (Time.frameCount == movedFrame) StaticMoved();
            if (now >= nextPhysics)
            {
                nextPhysics = now + physicsEvery;
                PhysicsReport();
                movedFrame = Time.frameCount + 1;
            }
            if (now >= nextUi)
            {
                nextUi = now + uiEvery;
                Ui.Report();
            }
            if (uiSplit) Ui.SplitTick(now);
            if (now >= nextAnim)
            {
                nextAnim = now + animEvery;
                AnimatorReport();
            }
        }

        // ---- receivers: components Unity sends 2D trigger or collision messages to ----

        static readonly Dictionary<System.Type, bool> receiverTypes = new Dictionary<System.Type, bool>();
        static readonly string[] messages = { "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D", "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D" };
        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();

        static bool IsReceiverType(System.Type type)
        {
            bool r;
            if (receiverTypes.TryGetValue(type, out r)) return r;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (System.Type t = type; t != null && t != typeof(MonoBehaviour) && !r; t = t.BaseType)
                foreach (string m in messages)
                    if (t.GetMethod(m, all) != null)
                    {
                        r = true;
                        break;
                    }
            receiverTypes[type] = r;
            return r;
        }

        static bool HasReceiver(GameObject go)
        {
            go.GetComponents(behaviours);
            foreach (MonoBehaviour b in behaviours)
                if (b != null && IsReceiverType(b.GetType())) return true;
            return false;
        }

        static readonly Dictionary<int, bool> receiverCache = new Dictionary<int, bool>();

        static bool Receives(Collider2D c)
        {
            int id = c.GetInstanceID();
            bool r;
            if (receiverCache.TryGetValue(id, out r)) return r;
            r = c.usedByEffector || HasReceiver(c.gameObject);
            if (!r)
            {
                Rigidbody2D body = Body(c);
                if (body != null && body.gameObject != c.gameObject) r = HasReceiver(body.gameObject);
            }
            receiverCache[id] = r;
            return r;
        }

        // the collider's body: attachedRigidbody is null on inactive objects (and GetComponentInParent skips them), so walk up
        static Rigidbody2D Body(Collider2D c)
        {
            if (c.attachedRigidbody != null) return c.attachedRigidbody;
            for (Transform t = c.transform; t != null; t = t.parent)
            {
                var b = t.GetComponent<Rigidbody2D>();
                if (b != null) return b;
            }
            return null;
        }

        // ---- -rub-physics-prune ----

        static readonly bool[,] needed = new bool[32, 32];        // pairs found needed once: never cut again
        static readonly bool[,] cut = new bool[32, 32];           // pairs this cut turned off
        static readonly bool[,] gameOff = new bool[32, 32];       // pairs off before the first look
        static bool matrixRead;

        static void Prune()
        {
            if (!matrixRead)
            {
                matrixRead = true;
                for (int a = 0; a < 32; a++)
                    for (int b = 0; b < 32; b++)
                        gameOff[a, b] = Physics2D.GetIgnoreLayerCollision(a, b);
            }
            uint any = 0, solid = 0, dynSolid = 0, recv = 0;
            int colliders = 0;
            foreach (Collider2D c in Resources.FindObjectsOfTypeAll<Collider2D>())
            {
                if (c == null) continue;
                colliders++;
                uint bit = 1u << c.gameObject.layer;
                any |= bit;
                if (Receives(c)) recv |= bit;
                if (c.isTrigger) continue;
                solid |= bit;
                Rigidbody2D body = Body(c);
                if (body != null && (body.bodyType == RigidbodyType2D.Dynamic || body.bodyType == RigidbodyType2D.Kinematic && body.useFullKinematicContacts)) dynSolid |= bit;
            }
            var line = new StringBuilder();
            int cutNow = 0, back = 0, kept = 0;
            for (int a = 0; a < 32; a++)
                for (int b = a; b < 32; b++)
                {
                    uint ba = 1u << a, bb = 1u << b;
                    if ((any & ba) == 0 || (any & bb) == 0) continue;
                    bool need = (dynSolid & ba) != 0 && (solid & bb) != 0 || (solid & ba) != 0 && (dynSolid & bb) != 0 || (recv & ba) != 0 || (recv & bb) != 0;
                    if (need) needed[a, b] = needed[b, a] = true;
                    if (needed[a, b])
                    {
                        if (cut[a, b])
                        {
                            cut[a, b] = cut[b, a] = false;
                            Physics2D.IgnoreLayerCollision(a, b, false);
                            back++;
                            line.Append(" +").Append(Name(a)).Append('/').Append(Name(b));
                        }
                        else if (!gameOff[a, b]) kept++;
                        continue;
                    }
                    if (cut[a, b] || gameOff[a, b] || Physics2D.GetIgnoreLayerCollision(a, b)) continue;
                    Physics2D.IgnoreLayerCollision(a, b, true);
                    cut[a, b] = cut[b, a] = true;
                    cutNow++;
                    line.Append(" -").Append(Name(a)).Append('/').Append(Name(b));
                }
            if (cutNow + back > 0)
                Debug.Log("RUB_PERF4 prune: " + colliders + " colliders, " + cutNow + " layer pairs cut, " + back + " put back, " + kept + " kept:" + line);
        }

        // -rub-physics-interp off: every loaded Rigidbody2D (inactive ones and the DontDestroyOnLoad player too)
        static int interpOff;

        static void NoInterpolation()
        {
            int n = 0;
            foreach (Rigidbody2D b in Resources.FindObjectsOfTypeAll<Rigidbody2D>())
            {
                if (b == null || !b.gameObject.scene.IsValid() || b.interpolation == RigidbodyInterpolation2D.None) continue;
                b.interpolation = RigidbodyInterpolation2D.None;
                n++;
            }
            interpOff += n;
            if (n > 0) Debug.Log("RUB_PERF4 interpolation off on " + n + " bodies (" + interpOff + " in all)");
        }

        static string Name(int layer)
        {
            string n = LayerMask.LayerToName(layer);
            return string.IsNullOrEmpty(n) ? layer.ToString(Inv) : n.Replace(' ', '_');
        }

        static string Key(Component c)
        {
            var k = new StringBuilder();
            foreach (char ch in c.name)
                if (!char.IsDigit(ch)) k.Append(ch == ' ' ? '_' : ch);
            return k.Append('@').Append(Name(c.gameObject.layer)).ToString();
        }

        // ---- -rub-physics-report ----

        static readonly Collider2D[] touching = new Collider2D[64];
        static readonly List<Collider2D> statics = new List<Collider2D>();
        static readonly List<Vector3> staticPos = new List<Vector3>();
        static readonly List<Quaternion> staticRot = new List<Quaternion>();

        static void Top(StringBuilder line, Dictionary<string, int> counts, int n)
        {
            var list = new List<KeyValuePair<string, int>>(counts);
            list.Sort((x, y) => y.Value.CompareTo(x.Value));
            for (int i = 0; i < list.Count && i < n; i++) line.Append(' ').Append(list[i].Key).Append('=').Append(list[i].Value);
        }

        static void PhysicsReport()
        {
            var line = new StringBuilder("RUB_PERF4 physics steps/frame");
            for (int i = 0; i < steps.Length; i++)
            {
                line.Append(i == 0 ? " " : ",").Append(steps[i]);
                steps[i] = 0;
            }
            int dyn = 0, kin = 0, stat = 0, awake = 0, cont = 0, interp = 0, fullKin = 0, noSleep = 0;
            foreach (Rigidbody2D b in Object.FindObjectsOfType<Rigidbody2D>())
            {
                if (!b.simulated) continue;
                if (b.bodyType == RigidbodyType2D.Dynamic) dyn++;
                else if (b.bodyType == RigidbodyType2D.Kinematic) kin++;
                else stat++;
                if (b.IsAwake()) awake++;
                if (b.collisionDetectionMode == CollisionDetectionMode2D.Continuous) cont++;
                if (b.interpolation != RigidbodyInterpolation2D.None) interp++;
                if (b.useFullKinematicContacts) fullKin++;
                if (b.sleepMode == RigidbodySleepMode2D.NeverSleep) noSleep++;
            }
            line.Append(" | bodies dyn=").Append(dyn).Append(" kin=").Append(kin).Append(" static=").Append(stat).Append(" awake=").Append(awake)
                .Append(" continuous=").Append(cont).Append(" interp=").Append(interp).Append(" fullKin=").Append(fullKin).Append(" neverSleep=").Append(noSleep);
            var types = new Dictionary<string, int>();
            var pairs = new Dictionary<string, int>();
            var objects = new Dictionary<string, int>();
            int colliders = 0, triggers = 0, staticColliders = 0, trigContacts = 0, solidContacts = 0, recvColliders = 0, points = 0;
            statics.Clear();
            staticPos.Clear();
            staticRot.Clear();
            foreach (Collider2D c in Object.FindObjectsOfType<Collider2D>())
            {
                if (!c.isActiveAndEnabled) continue;
                colliders++;
                string t = c.GetType().Name.Replace("Collider2D", "");
                int n;
                types.TryGetValue(t, out n);
                types[t] = n + 1;
                if (c.isTrigger) triggers++;
                if (Receives(c)) recvColliders++;
                var poly = c as PolygonCollider2D;
                if (poly != null) points += poly.GetTotalPointCount();
                var edge = c as EdgeCollider2D;
                if (edge != null) points += edge.pointCount;
                var comp = c as CompositeCollider2D;
                if (comp != null) points += comp.pointCount;
                Rigidbody2D body = c.attachedRigidbody;
                if (body == null) staticColliders++;
                // for the next frame's look: a static collider that moves, or a body's collider that moves against its
                // body (an animated or flipped child), has its shape rebuilt
                statics.Add(c);
                staticPos.Add(Pose(c, body));
                staticRot.Add(c.transform.rotation);
                int k = c.GetContacts(touching);
                for (int i = 0; i < k; i++)
                {
                    Collider2D o = touching[i];
                    if (o == null || o.GetInstanceID() < c.GetInstanceID()) continue;  // each pair once
                    bool trig = c.isTrigger || o.isTrigger;
                    if (trig) trigContacts++;
                    else solidContacts++;
                    int la = c.gameObject.layer, lb = o.gameObject.layer;
                    string pk = (trig ? "t:" : "s:") + Name(Mathf.Min(la, lb)) + "/" + Name(Mathf.Max(la, lb)) + (Receives(c) || Receives(o) ? "(r)" : "");
                    pairs.TryGetValue(pk, out n);
                    pairs[pk] = n + 1;
                    string ka = Key(c), kb = Key(o);
                    objects.TryGetValue(ka, out n);
                    objects[ka] = n + 1;
                    objects.TryGetValue(kb, out n);
                    objects[kb] = n + 1;
                }
            }
            line.Append(" | colliders ").Append(colliders).Append(" triggers=").Append(triggers).Append(" static=").Append(staticColliders).Append(" receivers=").Append(recvColliders)
                .Append(" points=").Append(points).Append(':');
            Top(line, types, 8);
            line.Append(" | contacts trigger=").Append(trigContacts).Append(" solid=").Append(solidContacts).Append(" pairs:");
            Top(line, pairs, 12);
            line.Append(" | objects:");
            Top(line, objects, 10);
            Debug.Log(line.ToString());
        }

        // a static collider's position, or a body's collider's position and scale against its body
        static Vector3 Pose(Collider2D c, Rigidbody2D body)
        {
            Transform t = c.transform;
            if (body == null) return t.position;
            if (body.transform == t) return Vector3.zero;
            Vector3 p = body.transform.InverseTransformPoint(t.position);
            Vector3 s = t.lossyScale;
            return new Vector3(p.x + 1000f * s.x, p.y + 1000f * s.y, 0f);
        }

        // the colliders whose shape Unity rebuilds because they moved since the last frame: static ones (no Rigidbody2D)
        // that moved, and a body's colliders that moved or scaled against the body
        static void StaticMoved()
        {
            int moved = 0, movedOnBody = 0;
            var names = new Dictionary<string, int>();
            for (int i = 0; i < statics.Count; i++)
            {
                Collider2D c = statics[i];
                if (c == null || !c.isActiveAndEnabled) continue;
                Rigidbody2D body = c.attachedRigidbody;
                Vector3 pose = Pose(c, body);
                bool still = (pose - staticPos[i]).sqrMagnitude < 1e-10f && (body != null || c.transform.rotation == staticRot[i]);
                if (still) continue;
                if (body == null) moved++;
                else movedOnBody++;
                string k = (body == null ? "s:" : "b:") + Key(c);
                int n;
                names.TryGetValue(k, out n);
                names[k] = n + 1;
            }
            statics.Clear();
            var line = new StringBuilder("RUB_PERF4 physics colliders rebuilt in a frame: static ").Append(moved).Append(", on a body ").Append(movedOnBody).Append(':');
            Top(line, names, 12);
            Debug.Log(line.ToString());
        }

        // ---- -rub-animators ----

        static readonly List<Renderer> rends = new List<Renderer>();

        static void AnimatorReport()
        {
            int on = 0, visible = 0, always = 0, cullUpd = 0, cullAll = 0, physics = 0, unscaled = 0, playables = 0;
            var controllers = new Dictionary<string, int>();
            var unseen = new Dictionary<string, int>();
            foreach (Animator a in Object.FindObjectsOfType<Animator>())
            {
                if (!a.isActiveAndEnabled) continue;
                on++;
                if (a.cullingMode == AnimatorCullingMode.AlwaysAnimate) always++;
                else if (a.cullingMode == AnimatorCullingMode.CullUpdateTransforms) cullUpd++;
                else cullAll++;
                if (a.updateMode == AnimatorUpdateMode.AnimatePhysics) physics++;
                else if (a.updateMode == AnimatorUpdateMode.UnscaledTime) unscaled++;
                if (a.playableGraph.IsValid()) playables++;
                a.GetComponentsInChildren(false, rends);
                bool seen = false;
                foreach (Renderer r in rends)
                    if (r.enabled && r.isVisible)
                    {
                        seen = true;
                        break;
                    }
                if (seen) visible++;
                string k = a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name.Replace(' ', '_') : "none";
                int n;
                controllers.TryGetValue(k, out n);
                controllers[k] = n + 1;
                if (!seen)
                {
                    unseen.TryGetValue(k, out n);
                    unseen[k] = n + 1;
                }
            }
            rends.Clear();
            var line = new StringBuilder("RUB_PERF4 animators on=").Append(on).Append(" visible=").Append(visible).Append(" always=").Append(always)
                .Append(" cullTransforms=").Append(cullUpd).Append(" cullAll=").Append(cullAll).Append(" animatePhysics=").Append(physics).Append(" unscaled=").Append(unscaled)
                .Append(" graphs=").Append(playables).Append(" idleSlept=").Append(SwitchCuts.Slept).Append(" | controllers:");
            Top(line, controllers, 12);
            line.Append(" | unseen:");
            Top(line, unseen, 8);
            int playing = 0;
            var assets = new Dictionary<string, int>();
            foreach (PlayableDirector d in Object.FindObjectsOfType<PlayableDirector>())
            {
                if (!d.isActiveAndEnabled || d.state != PlayState.Playing) continue;
                playing++;
                string k = (d.playableAsset != null ? d.playableAsset.name.Replace(' ', '_') : "none") + "@" + d.timeUpdateMode;
                int n;
                assets.TryGetValue(k, out n);
                assets[k] = n + 1;
            }
            line.Append(" | directors playing=").Append(playing).Append(':');
            Top(line, assets, 8);
            Debug.Log(line.ToString());
        }
    }

    // -rub-ui-dirty, -rub-ui-split (Perf4)
    static class Ui
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static System.Collections.IList graphicQueue, layoutQueue;
        static bool ok;
        static int frames, graphicsSum, layoutsSum, windowFrames, splits;
        static float nextSplit = float.MaxValue;
        static readonly List<Canvas> split = new List<Canvas>();

        sealed class Seen
        {
            internal Component element;  // the Graphic, or the layout root's RectTransform
            internal bool layout;
            internal int frames, window;
        }

        static readonly Dictionary<int, Seen> seen = new Dictionary<int, Seen>();

        internal static void Install()
        {
            const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                var registry = UnityEngine.UI.CanvasUpdateRegistry.instance;  // made now, so its handler is subscribed
                System.Type t = typeof(UnityEngine.UI.CanvasUpdateRegistry);
                object g = t.GetField("m_GraphicRebuildQueue", inst).GetValue(registry), l = t.GetField("m_LayoutRebuildQueue", inst).GetValue(registry);
                graphicQueue = g.GetType().GetField("m_List", inst).GetValue(g) as System.Collections.IList;
                layoutQueue = l.GetType().GetField("m_List", inst).GetValue(l) as System.Collections.IList;
                FieldInfo ev = typeof(Canvas).GetField("willRenderCanvases", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                var existing = ev != null ? ev.GetValue(null) as Canvas.WillRenderCanvases : null;
                if (ev == null || existing == null || graphicQueue == null || layoutQueue == null)
                {
                    Debug.Log("RUB_PERF4 ui: no hook (event field " + (ev != null) + ", handlers " + (existing != null) + ", queues " + (graphicQueue != null) + "): ui probe and split off");
                    return;
                }
                ev.SetValue(null, (Canvas.WillRenderCanvases)System.Delegate.Combine(new Canvas.WillRenderCanvases(Sample), existing));
                ok = true;
                nextSplit = Time.realtimeSinceStartup + 3f;
                Debug.Log("RUB_PERF4 ui: sampling UGUI's rebuild queues" + (Perf4.uiSplit ? ", splitting graphics dirty on most frames" : ""));
            }
            catch (System.Exception e)
            {
                Debug.Log("RUB_PERF4 ui: " + e.GetType().Name + " " + e.Message + ": ui probe and split off");
            }
        }

        static void Count(System.Collections.IList queue, bool layout)
        {
            for (int i = 0; i < queue.Count; i++)
            {
                var e = queue[i] as UnityEngine.UI.ICanvasElement;
                if (e == null) continue;
                Component c = layout ? (Component)e.transform : e as Component;
                if (c == null) continue;
                int id = c.GetInstanceID();
                Seen s;
                if (!seen.TryGetValue(id, out s))
                {
                    s = new Seen { element = c, layout = layout };
                    seen[id] = s;
                }
                s.frames++;
                s.window++;
            }
        }

        static void Sample()
        {
            if (!ok) return;
            frames++;
            windowFrames++;
            graphicsSum += graphicQueue.Count;
            layoutsSum += layoutQueue.Count;
            Count(graphicQueue, false);
            Count(layoutQueue, true);
        }

        static string Name(Component c)
        {
            var k = new StringBuilder();
            Transform t = c.transform;
            if (t.parent != null) k.Append(t.parent.name.Replace(' ', '_')).Append('/');
            k.Append(t.name.Replace(' ', '_'));
            Canvas root = c.GetComponentInParent<Canvas>();
            if (root != null) root = root.rootCanvas;
            k.Append('@').Append(root != null ? root.name.Replace(' ', '_') : "none");
            return k.ToString();
        }

        internal static void Report()
        {
            if (!ok || frames == 0) return;
            var line = new StringBuilder("RUB_PERF4 ui frames=").Append(frames)
                .Append(" graphics/frame=").Append(((float)graphicsSum / frames).ToString("F1", Inv))
                .Append(" layouts/frame=").Append(((float)layoutsSum / frames).ToString("F1", Inv));
            var byCanvas = new Dictionary<string, int>();
            var list = new List<Seen>();
            foreach (KeyValuePair<int, Seen> p in seen)
            {
                if (p.Value.element == null || p.Value.frames == 0) continue;
                list.Add(p.Value);
                Canvas root = p.Value.element.GetComponentInParent<Canvas>();
                string cn = root != null ? root.rootCanvas.name.Replace(' ', '_') : "none";
                int n;
                byCanvas.TryGetValue(cn, out n);
                byCanvas[cn] = n + p.Value.frames;
            }
            line.Append(" | dirty element-frames by canvas:");
            var cl = new List<KeyValuePair<string, int>>(byCanvas);
            cl.Sort((x, y) => y.Value.CompareTo(x.Value));
            for (int i = 0; i < cl.Count && i < 8; i++) line.Append(' ').Append(cl[i].Key).Append('=').Append(cl[i].Value);
            list.Sort((x, y) => y.frames.CompareTo(x.frames));
            line.Append(" | top (% of frames):");
            for (int i = 0; i < list.Count && i < 14; i++)
            {
                Seen e = list[i];
                line.Append(' ').Append(e.layout ? "L:" : "").Append(Name(e.element)).Append('=').Append((100 * e.frames / frames).ToString(Inv));
                Animator a = e.element.GetComponentInParent<Animator>();
                if (a != null && a.isActiveAndEnabled) line.Append("(anim)");
            }
            Debug.Log(line.ToString());
            frames = graphicsSum = layoutsSum = 0;
            var dead = new List<int>();
            foreach (KeyValuePair<int, Seen> p in seen)
            {
                if (p.Value.element == null) dead.Add(p.Key);
                p.Value.frames = 0;
            }
            foreach (int id in dead) seen.Remove(id);
        }

        // -rub-ui-split: every 3 s, the graphics dirty on more than -rub-ui-split-share of the window's frames get a nested Canvas
        internal static void SplitTick(float now)
        {
            if (!ok || now < nextSplit) return;
            nextSplit = now + 3f;
            int window = windowFrames;
            windowFrames = 0;
            StringBuilder line = null;
            // the cap counts live splits only: a destroyed canvas (a title logo, a scene's UI) frees its place
            for (int i = split.Count - 1; i >= 0; i--)
                if (split[i] == null) split.RemoveAt(i);
            foreach (KeyValuePair<int, Seen> p in seen)
            {
                Seen e = p.Value;
                int w = e.window;
                e.window = 0;
                if (window < 30 || e.layout || e.element == null || w <= window * Perf4.uiShare || split.Count >= 24) continue;
                var g = e.element as UnityEngine.UI.Graphic;
                if (g == null || g.GetComponent<Canvas>() != null || g.canvas == null) continue;
                Transform parent = g.transform.parent;
                if (parent != null && parent.GetComponent<UnityEngine.UI.LayoutGroup>() != null) continue;
                Canvas root = g.canvas.rootCanvas;
                var nested = g.gameObject.AddComponent<Canvas>();
                if (nested == null) continue;
                nested.overrideSorting = false;
                if (root != null && root.GetComponent<UnityEngine.UI.GraphicRaycaster>() != null) g.gameObject.AddComponent<UnityEngine.UI.GraphicRaycaster>();
                splits++;
                split.Add(nested);
                if (line == null) line = new StringBuilder("RUB_PERF4 ui split:");
                line.Append(' ').Append(Name(g)).Append('=').Append((100 * w / window).ToString(Inv)).Append('%');
            }
            if (line != null) Debug.Log(line.Append(" (").Append(split.Count).Append(" live, ").Append(splits).Append(" in all)").ToString());
        }
    }

    // The game's own Switch cuts, compiled out of the PC build (IsSwitchRuntime false), put back by the rewriter
    // (rewriter/Perf4.cs RestoreSwitchCuts) behind these flags (compat side; Perf4.Install reads them).
    public static class SwitchCuts
    {
        static bool installed;
        internal static bool focusThrottle, idleSleep;
        static int maskEvery;  // 0: off; -1: each component's own switchUpdateInterval (the Switch's); n: every n frames
        static int slept;

        static void Install()
        {
            if (installed) return;
            installed = true;
            string[] args = ProbeFiles.Args;
            // on on the PS Vita (console, perf4-30fps-v6: with them EyesTree's Director animation 7.0 -> 4.7 ms a frame at 60 fps,
            // the frame 54.3 -> 48.6 ms; the game's own Switch behaviour; Vita3K pictures the same), off elsewhere
            focusThrottle = RubFlags.Value(args, "-rub-focus-throttle", "on", "off") == "on";
            idleSleep = RubFlags.Value(args, "-rub-idle-sleep", "on", "off") == "on";
            string m = RubFlags.Value(args, "-rub-mask-throttle", "off", "off");
            int n;
            maskEvery = m == "switch" ? -1 : int.TryParse(m, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && n >= 1 ? n : 0;
            Debug.Log("RUB_PERF4 switch cuts: focus throttle " + (focusThrottle ? "on" : "off") + ", idle sleep " + (idleSleep ? "on" : "off") +
                      ", mask throttle " + (maskEvery == 0 ? "off" : maskEvery < 0 ? "switch" : maskEvery.ToString(CultureInfo.InvariantCulture)));
        }

        internal static int Slept { get { return slept; } }

        // SwitchFocusBarThrottle.Attach: whether to attach the Switch's focus-ring throttle (the ring Animator evaluated by hand
        // only when its state or fill changes).
        public static bool FocusThrottle()
        {
            Install();
            return focusThrottle;
        }

        // SwitchAnimatorIdleSleep.LateUpdate (EyesTree's 176 TreeRoot parts): the Animator turned off while it rests in its
        // static idle pose (idleStateName, a 0-length clip) and isn't in a transition; TreeRootLine wakes the parts before
        // they move (Wake(hold: true)), and OnEnable/Wake turn the Animator back on. Its state is kept while off.
        public static void IdleSleep(Animator a, int idleHash, int layer, int enabledFrame, bool holdAwake, bool globalEnabled, ref bool sleeping)
        {
            if (!installed) Install();
            if (!idleSleep || sleeping || holdAwake || !globalEnabled || a == null || !a.isActiveAndEnabled) return;
            if (Time.frameCount - enabledFrame < 2 || a.IsInTransition(layer)) return;
            AnimatorStateInfo state = a.GetCurrentAnimatorStateInfo(layer);
            if (state.shortNameHash != idleHash && state.fullPathHash != idleHash) return;
            a.keepAnimatorControllerStateOnDisable = true;
            a.enabled = false;
            sleeping = true;
            slept++;
        }

        // PlagueRootMaskCameraThrottle.LateUpdate (PlagueRoot: 3 fixed mask cameras into render textures, every 5th frame on the
        // Switch): a camera draws on every nth frame (staggered), on the first frame its content (the PoisonWater objects
        // under contentRoot, when set) is there, once more when it goes (so its texture is cleared), and when its target
        // texture changes; without content it doesn't draw.
        sealed class MaskSet
        {
            internal Camera[] cameras;
            internal Transform[] roots;
            internal string[] prefixes;
            internal int[] childCounts;
            internal List<GameObject>[] content;
            internal bool[] had;
            internal RenderTexture[] targets;
            internal int[] widths, heights;
            internal bool logged;
        }

        static readonly Dictionary<int, MaskSet> masks = new Dictionary<int, MaskSet>();

        static MaskSet Read(System.Collections.IList entries)
        {
            int n = entries == null ? 0 : entries.Count;
            var set = new MaskSet
            {
                cameras = new Camera[n], roots = new Transform[n], prefixes = new string[n], childCounts = new int[n], content = new List<GameObject>[n],
                had = new bool[n], targets = new RenderTexture[n], widths = new int[n], heights = new int[n],
            };
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int i = 0; i < n; i++)
            {
                object e = entries[i];
                if (e == null) continue;
                System.Type t = e.GetType();
                FieldInfo cam = t.GetField("camera", all), root = t.GetField("contentRoot", all), prefix = t.GetField("contentNamePrefix", all);
                set.cameras[i] = cam != null ? cam.GetValue(e) as Camera : null;
                set.roots[i] = root != null ? root.GetValue(e) as Transform : null;
                set.prefixes[i] = prefix != null ? prefix.GetValue(e) as string : null;
                set.childCounts[i] = -1;
                set.content[i] = new List<GameObject>();
                set.had[i] = true;
            }
            return set;
        }

        static bool HasContent(MaskSet set, int i)
        {
            Transform root = set.roots[i];
            string prefix = set.prefixes[i];
            if (root == null || string.IsNullOrEmpty(prefix)) return true;
            List<GameObject> list = set.content[i];
            if (root.childCount != set.childCounts[i])
            {
                set.childCounts[i] = root.childCount;
                list.Clear();
                for (int k = 0; k < root.childCount; k++)
                {
                    GameObject go = root.GetChild(k).gameObject;
                    if (go.name.StartsWith(prefix, System.StringComparison.Ordinal)) list.Add(go);
                }
            }
            for (int k = 0; k < list.Count; k++)
                if (list[k] != null && list[k].activeSelf) return true;
            return false;
        }

        public static void MaskThrottle(MonoBehaviour self, System.Collections.IList entries, int interval)
        {
            if (!installed) Install();
            if (maskEvery == 0 || self == null) return;
            int id = self.GetInstanceID();
            MaskSet set;
            if (!masks.TryGetValue(id, out set))
            {
                set = Read(entries);
                masks[id] = set;
            }
            int every = Mathf.Max(1, maskEvery < 0 ? interval : maskEvery);
            if (!set.logged)
            {
                set.logged = true;
                var line = new StringBuilder("RUB_PERF4 mask throttle ").Append(self.gameObject.scene.name).Append(": every ").Append(every).Append(" frames:");
                for (int i = 0; i < set.cameras.Length; i++)
                    line.Append(' ').Append(set.cameras[i] != null ? set.cameras[i].name.Replace(' ', '_') : "none").Append(string.IsNullOrEmpty(set.prefixes[i]) ? "" : "(" + set.prefixes[i] + ")");
                Debug.Log(line.ToString());
            }
            int frame = Time.frameCount;
            for (int i = 0; i < set.cameras.Length; i++)
            {
                Camera cam = set.cameras[i];
                if (cam == null) continue;
                RenderTexture t = cam.targetTexture;
                bool changed = t != set.targets[i] || t != null && (t.width != set.widths[i] || t.height != set.heights[i]);
                if (changed)
                {
                    set.targets[i] = t;
                    set.widths[i] = t != null ? t.width : 0;
                    set.heights[i] = t != null ? t.height : 0;
                }
                bool content = HasContent(set, i), due;
                if (!content)
                {
                    due = set.had[i] || changed;
                    set.had[i] = false;
                }
                else
                {
                    due = !set.had[i] || changed || (frame + i) % every == 0;
                    set.had[i] = true;
                }
                if (cam.enabled != due) cam.enabled = due;
            }
        }
    }

    // -rub-anim-half on|off (Perf4): cosmetic Animators at half rate, and world ones not updated while off screen.
    // Cosmetic: under a Canvas with no Collider2D below it (HUD, focus icons), or in the world with no Collider2D below it,
    // not part of the player (PlayerCore) or an enemy (EnemyCoreBase) and not bound to a Timeline. Left alone: Animators
    // that are off already (the game's own throttles) or carry a Switch half-rate/idle-sleep component. A taken Animator is
    // turned off (its state kept) and updated by hand on every other frame with the two frames' time, as the game's Switch
    // build did (SwitchAnimatorHalfRate); a world one whose renderers are all off screen isn't updated (its time is kept, at
    // most 0.25 s). Its animation events still fire, up to a frame late. Looked for 2 s and 6 s after each scene load and
    // every 15 s (FindObjectsOfType<Animator> walks a native type's list only).
    static class AnimDiet
    {
        internal static bool on;
        sealed class Taken
        {
            internal Animator animator;
            internal Renderer[] renderers;
            internal bool ui;
            internal float time;
            internal int slot;
        }

        static readonly List<Taken> taken = new List<Taken>();
        static readonly Dictionary<int, bool> classified = new Dictionary<int, bool>();  // id -> taken
        static readonly HashSet<int> timelineBound = new HashSet<int>();
        static float nextScan = float.MaxValue, scanSecond;
        static int slots, keptGameplay, keptCollider, keptTimeline, keptOther;
        static readonly List<Component> parts = new List<Component>();

        internal static void Install()
        {
            SceneManager.sceneLoaded += (scene, mode) =>
            {
                float now = Time.realtimeSinceStartup;
                nextScan = now + 2f;
                scanSecond = now + 6f;
            };
            nextScan = Time.realtimeSinceStartup + 2f;
        }

        static bool IsGameplay(Transform t)
        {
            for (; t != null; t = t.parent)
            {
                t.GetComponents(parts);
                foreach (Component c in parts)
                {
                    if (c == null) continue;
                    for (System.Type ty = c.GetType(); ty != null && ty != typeof(MonoBehaviour); ty = ty.BaseType)
                        if (ty.Name == "EnemyCoreBase" || ty.Name == "PlayerCore")
                        {
                            parts.Clear();
                            return true;
                        }
                }
            }
            parts.Clear();
            return false;
        }

        static void FindTimelineBound()
        {
            timelineBound.Clear();
            foreach (UnityEngine.Playables.PlayableDirector d in Object.FindObjectsOfType<UnityEngine.Playables.PlayableDirector>())
            {
                if (d == null || d.playableAsset == null) continue;
                foreach (UnityEngine.Playables.PlayableBinding b in d.playableAsset.outputs)
                {
                    Object bound = b.sourceObject != null ? d.GetGenericBinding(b.sourceObject) : null;
                    var a = bound as Animator;
                    var go = bound as GameObject;
                    if (a == null && go != null) a = go.GetComponent<Animator>();
                    if (a != null) timelineBound.Add(a.GetInstanceID());
                }
            }
        }

        static void Scan()
        {
            FindTimelineBound();
            int added = 0;
            foreach (Animator a in Object.FindObjectsOfType<Animator>())
            {
                int id = a.GetInstanceID();
                if (classified.ContainsKey(id)) continue;
                if (!a.enabled) continue;  // off already: the game's own throttles; looked at again next scan
                bool take = false;
                bool ui = a.GetComponentInParent<Canvas>() != null;
                if (a.runtimeAnimatorController == null || a.updateMode == AnimatorUpdateMode.AnimatePhysics) keptOther++;
                else if (a.GetComponentInChildren<Collider2D>(true) != null) keptCollider++;
                else if (timelineBound.Contains(id)) keptTimeline++;
                else if (!ui && IsGameplay(a.transform)) keptGameplay++;
                else if (HasSwitchComponent(a.gameObject)) keptOther++;
                else take = true;
                classified[id] = take;
                if (!take) continue;
                a.keepAnimatorControllerStateOnDisable = true;
                a.enabled = false;
                taken.Add(new Taken { animator = a, renderers = ui ? null : a.GetComponentsInChildren<Renderer>(true), ui = ui, slot = slots++ & 1 });
                added++;
            }
            if (added > 0)
                Debug.Log("RUB_PERF4 anim half: " + added + " more taken, " + taken.Count + " in all; kept: gameplay " + keptGameplay + ", colliders " + keptCollider +
                          ", timeline " + keptTimeline + ", other " + keptOther);
        }

        static bool HasSwitchComponent(GameObject go)
        {
            go.GetComponents(parts);
            bool has = false;
            foreach (Component c in parts)
                if (c != null && (c.GetType().Name == "SwitchAnimatorHalfRate" || c.GetType().Name == "SwitchAnimatorIdleSleep" || c.GetType().Name == "SwitchFocusBarThrottle"))
                    has = true;
            parts.Clear();
            return has;
        }

        internal static void Release()
        {
            foreach (Taken t in taken)
                if (t.animator != null) t.animator.enabled = true;
            taken.Clear();
            classified.Clear();
        }

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextScan)
            {
                nextScan = scanSecond > now ? scanSecond : now + 15f;
                scanSecond = 0f;
                Scan();
            }
            int parity = Time.frameCount & 1;
            for (int i = taken.Count - 1; i >= 0; i--)
            {
                Taken t = taken[i];
                Animator a = t.animator;
                if (a == null)
                {
                    taken.RemoveAt(i);
                    continue;
                }
                if (a.enabled) a.enabled = false;  // the game turned it on again
                if (!a.gameObject.activeInHierarchy)
                {
                    t.time = 0f;
                    continue;
                }
                t.time += a.updateMode == AnimatorUpdateMode.UnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime;
                if (t.slot != parity) continue;
                if (!t.ui && !Visible(t.renderers))
                {
                    if (t.time > 0.25f) t.time = 0.25f;
                    continue;
                }
                a.Update(t.time);
                t.time = 0f;
            }
        }

        static bool Visible(Renderer[] renderers)
        {
            if (renderers == null || renderers.Length == 0) return true;
            foreach (Renderer r in renderers)
                if (r != null && r.enabled && r.isVisible) return true;
            return false;
        }
    }
}

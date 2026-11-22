using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// rubinite-autoplay: a scripted player for repeatable fight load and gameplay checks (docs/performance.md, "Fight
// load"). Part of RubCompat; see Compat2018.cs.
//
// -rub-autoplay [fight|walk|tutorial]  the bot presses the pad: the native device InControl.RubVitaInputDevice
//                         (rewriter/Input.cs) reads its buttons and sticks through Key/LeftStick/RightStick here
//                         (rewriter/Autoplay.cs), so the game sees ordinary presses through InControl and its
//                         PlayerActions; nothing in the game's code changes. The real pad still works on the PS Vita
//                         (the bot's presses are added to it).
//   fight (default): in a level, walks to what starts the fight, then fights the target (LevelManager.boss, else the
//                         nearest live enemy; KingCore's puppet QueenCore before the king, EyesTree's kernel while
//                         it's out, PlagueRootCore's snakes), steering around walls:
//                         attack combos (Square), dodges every 2-4 s (Cross), aims (R held) and shoots (Circle),
//                         critical strikes (L) after aiming, heals (D-pad up) under 55 % HP. The game has no jump.
//                         Cutscenes and dialogue: Cross and Square (Triangle while talking) every 0.7 s.
//   walk: the player walks left and right (2.5 s each way, a little up or down every other leg), for the hub.
//   tutorial: TutorialLevel's own objectives: talks to the master when his dialogue is waiting (Triangle), walks into
//                         the training area, and does each lesson as the game asks (lesson 1: attacks and dodges;
//                         2: the Focus pop-ups paged with R, Focus with R held, Critical with L, then against the
//                         attacking dummy; 3: perfect dodges, the dash timed on the dummy's attack; 4: a healing
//                         bottle; 5: the dummy beaten); then to the passage the tutorial opens, through the next
//                         scenes, to the hub (NamelessChurch), where it stops. No -rub-god (the tutorial turns death
//                         off itself). Lines 'RUB_AUTOPLAY tutorial lesson <n> ... done'.
// -rub-autoplay-win       fights to win: no -rub-god (ignored with this), dodges what is about to hit (an attack
//                         trigger or projectile in reach, and the game's own perfect-dodge window after a hit), builds
//                         Focus marks and spends them with critical strikes in reach, heals under 50 %. Implies
//                         -rub-autoplay (fight unless a pattern is given). The tutorial pattern dodges the same way.
// -rub-autoplay monkey   the smoke test's player: seeded random pad input, no fight plan, so nothing to stall on.
//                         Before the fight it walks (and dashes) to what starts it, as fight does. Then: the stick
//                         held a random way for 0.15-0.7 s (about half of the spans toward what starts
//                         the fight or the nearest enemy, so a fight starts at all), Focus (R) held in a quarter of
//                         them, attack (Square) about 8 a second, dash/dodge (Cross) 4, Critical (L) 2, shoot (Circle)
//                         1, Triangle and heal now and then; the game has no jump. Turns -rub-smoke on.
// -rub-smoke [secs]       the bounds watchdog (also with monkey; secs: how long the fight runs, default 90). It arms
//                         when the first fight starts: the arena is the union of the scene's CinemachineConfiner (and
//                         Confiner2D) shapes plus 4 units (else 40 units around where the player and enemies are).
//                         Then every frame, the player, the level boss and the EnemyManager's enemies: outside the
//                         arena, or (the player only: enemies teleport by design, Ghost to its puppets, Witch,
//                         Guardian) moved further in the frame than -rub-smoke-speed (default 60 units/s) allows
//                         for its real (unscaled) time plus 3 units, is 'RUB_SMOKE FAIL' with the actor,
//                         position, velocity (x 1/timeScale in hit-stops by the game's design), Animator clips and
//                         state, root motion, timeScale and deltaTime, and the
//                         app quits. So does an exception or RUB_NRE once armed, and a fight that never starts in
//                         secs + 150 s. 'RUB_SMOKE PASS' after secs of fight. tools/console/smoke.sh runs several.
// -rub-autoplay-walk-in   fight and monkey walk to the fight's sensor instead of the default warp: once the level's
//                         walk-in cutscene hands her back, the player is put inside the sensor that starts the
//                         fight ('RUB_AUTOPLAY warp <from> -> <to> <sensor>'), so the boss's cutscene and the fight
//                         start within seconds; cutscenes are skipped the game's way (Start held over 1 s). The first
//                         Fight line says how long after the scene load it came.
// -rub-autoplay-seed <n>  the schedule's seed (default 1): same seed, same sequence of decisions.
// -rub-god                so a long run stays in the fight (checked 10 times a second, by reflection): the level's own
//                         'can die' switch is off (LevelManager.enableDead's GameObject, which the game turns off in
//                         its tutorial: no death by HP, poison water or fire; fire's direct hits, which need it, don't
//                         land, the burning debuff still does), the player's HP
//                         goes back to full when it falls under 45 % (PlayerCore.HP), and the boss's back to 40 % of
//                         its fight-start HP when under 20 % (EnemyCoreBase.HP: the bot can kill Beast in ~110 s).
//                         Nothing else changes (hits, knockback, hurt animations, fire, the boss's phases all happen).
//                         Each refill is counted in the RUB_AUTOPLAY lines (god, bossfloor).
// Lines: 'RUB_AUTOPLAY' at start, at each phase change (wait, cutscene, explore, fight, walk, tutorial, hub), every 5 s
// with the events since the last line, player HP/max/state/position, the target's type, name, HP and distance;
// 'RUB_AUTOPLAY stuck' when the fight's HP (the level boss's, else the target's) hasn't changed for 20 s, again every
// 20 s, with the player's body and the camera; 'RUB_AUTOPLAY win' when the level's boss dies.
// FrameStats (below, called from Diag): frame-time percentiles and frames over budget for each heartbeat, and run and
// fight totals ('RUB_FRAMES') at quit; 'fight' frames are those while the bot is fighting a live target (with walk,
// while it walks).
namespace RubCompat
{
    // Early in the frame: the bot sees this frame's physics (a hit's perfect-dodge window opens in FixedUpdate) and its
    // presses reach InControl's update in the same frame.
    [DefaultExecutionOrder(-30000)]
    public class Autoplay : MonoBehaviour
    {
        // Unity's PS Vita buttons as the native device reads them (KeyCode.JoystickButton0 + n).
        const int Cross = 0, Circle = 1, Square = 2, Triangle = 3, L = 4, R = 5, Start = 7, Up = 8;
        const int JoystickButton0 = 330;
        static readonly string[] EventNames = { "attack", "dash", "dodge", "aim", "shoot", "crit", "heal", "move", "skip", "god", "bossfloor", "talk", "perfect", "threat" };
        const int EvAttack = 0, EvDash = 1, EvDodge = 2, EvAim = 3, EvShoot = 4, EvCrit = 5, EvHeal = 6, EvMove = 7, EvSkip = 8, EvGod = 9, EvBossFloor = 10,
            EvTalk = 11, EvPerfect = 12, EvThreat = 13;

        // -rub-autoplay given: the native device on any player (compat/Input.cs; InControl can set up before Install).
        static int requested = -1;

        internal static bool Requested
        {
            get
            {
                if (requested < 0) requested = RubFlags.Has(ProbeFiles.Args, "-rub-autoplay") || RubFlags.Has(ProbeFiles.Args, "-rub-autoplay-win") ? 1 : 0;
                return requested == 1;
            }
        }

        enum Mode { Fight, Walk, Tutorial, Monkey }

        internal static bool InFight;    // fighting a live target now (FrameStats' fight frames)
        static bool active, god, win, careful, smoke, warpOn;
        static float smokeSecs = 90f, smokeSpeed = 60f;
        static Mode mode;
        static int buttons;              // the bot's buttons this frame, bit n = JoystickButton0 + n
        static Vector2 stick;
        static Autoplay bot;

        internal static void Install()
        {
            string[] args = ProbeFiles.Args;
            if (!Requested) return;
            string pattern = RubFlags.Optional(args, "-rub-autoplay") ?? "fight";
            mode = pattern == "walk" ? Mode.Walk : pattern == "tutorial" ? Mode.Tutorial : pattern == "monkey" ? Mode.Monkey : Mode.Fight;
            smoke = mode == Mode.Monkey || RubFlags.Has(args, "-rub-smoke");
            string secs = RubFlags.Optional(args, "-rub-smoke");
            float parsed;
            if (secs != null && float.TryParse(secs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed)) smokeSecs = parsed;
            smokeSpeed = RubFlags.Number(args, "-rub-smoke-speed", 60f);
            if (smoke) Application.logMessageReceived += SmokeLog;
            win = RubFlags.Has(args, "-rub-autoplay-win") || pattern == "win";
            warpOn = (mode == Mode.Fight || mode == Mode.Monkey) && !RubFlags.Has(args, "-rub-autoplay-walk-in");
            careful = win || mode == Mode.Tutorial;
            bool godAsked = RubFlags.Has(args, "-rub-god");
            god = godAsked && !win && mode != Mode.Tutorial;
            int seed = RubFlags.Int(args, "-rub-autoplay-seed", 1);
            active = true;
            var go = new GameObject("RubAutoplay");
            DontDestroyOnLoad(go);
            bot = go.AddComponent<Autoplay>();
            bot.rng = new System.Random(seed);
            Debug.Log("RUB_AUTOPLAY start pattern=" + mode.ToString().ToLowerInvariant() + " win=" + (win ? 1 : 0) + " seed=" + seed + " god=" + (god ? 1 : 0) +
                      (smoke ? " smoke=" + smokeSecs + "s speed=" + smokeSpeed : "") + " warp=" + (warpOn ? 1 : 0) +
                      (godAsked && !god ? " (-rub-god ignored: " + (win ? "-rub-autoplay-win" : "tutorial") + ")" : "") +
                      (pattern != "fight" && pattern != "walk" && pattern != "tutorial" && pattern != "win" && pattern != "monkey" ? " (unknown pattern '" + pattern + "': fight)" : ""));
        }

        // The native device's reads (rewriter/Autoplay.cs puts these in RubVitaInputDevice.Update): the bot's state added
        // to the real pad's. Off the PS Vita the real sticks aren't read (their axes may not exist there).
        public static bool Key(KeyCode key)
        {
            if (active)
            {
                int n = (int)key - JoystickButton0;
                if (n >= 0 && n < 16 && (buttons & (1 << n)) != 0) return true;
            }
            return UnityEngine.Input.GetKey(key);
        }

        public static Vector2 LeftStick()
        {
            if (!active) return Pad.LeftStick();
            if (stick.sqrMagnitude > 0f || !RubFlags.Vita) return stick;
            return Pad.LeftStick();
        }

        public static Vector2 RightStick()
        {
            if (!active) return Pad.RightStick();
            return RubFlags.Vita ? Pad.RightStick() : Vector2.zero;
        }

        // ---- the game's objects, by reflection (RubCompat doesn't reference the game) ----

        sealed class Member
        {
            readonly FieldInfo field;
            readonly PropertyInfo property;

            Member(FieldInfo field, PropertyInfo property)
            {
                this.field = field;
                this.property = property;
            }

            internal static Member Find(Type type, string name)
            {
                if (type == null) return null;
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                for (Type t = type; t != null; t = t.BaseType)
                {
                    PropertyInfo p = t.GetProperty(name, flags | BindingFlags.DeclaredOnly);
                    if (p != null && p.GetIndexParameters().Length == 0) return new Member(null, p);
                    FieldInfo f = t.GetField(name, flags | BindingFlags.DeclaredOnly);
                    if (f != null) return new Member(f, null);
                }
                return null;
            }

            internal object Get(object target)
            {
                return property != null ? property.GetValue(target, null) : field.GetValue(target);
            }

            internal void Set(object target, object value)
            {
                if (property != null) property.SetValue(target, value, null);
                else field.SetValue(target, value);
            }
        }

        static Type FindType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name, false);
                if (type != null) return type;
            }
            return null;
        }

        // A member of whatever object it's given (the type found from the object, cached per type and name).
        static readonly Dictionary<string, Member> byType = new Dictionary<string, Member>();

        static object Get(object target, string name)
        {
            if (target == null || (target is UnityEngine.Object && (UnityEngine.Object)target == null)) return null;
            Type type = target.GetType();
            string key = type.FullName + "." + name;
            Member member;
            if (!byType.TryGetValue(key, out member))
            {
                member = Member.Find(type, name);
                byType[key] = member;
            }
            return member == null ? null : member.Get(target);
        }

        static bool typesFound;
        static Member gpInstance, gpPlayer, gpLevel, gpCutScene, gpMovement, gpPlot;
        static Member lmBoss, lmEnemyManager, lmAppear, lmEnableDead, lmEnableDash, emEnemies;
        static Member plHP, plAttr, plState, plBottles, plChecking, plCrit, attrMaxHP, attrAddCrit;
        static Member enHP, enDead, enFocus, fiCount, fiFill, fiAddCrit, critMax;
        static Type tutorialType, projectileType, attackTriggerType;
        static readonly Dictionary<Type, Member> centers = new Dictionary<Type, Member>();

        static void FindTypes()
        {
            typesFound = true;
            Type gamePlay = FindType("GamePlayCore"), level = FindType("LevelManager"), enemies = FindType("EnemyManager");
            Type player = FindType("PlayerCore"), attr = FindType("PlayerAttr"), enemy = FindType("EnemyCoreBase");
            gpInstance = Member.Find(gamePlay, "Instance");
            gpPlayer = Member.Find(gamePlay, "player");
            gpLevel = Member.Find(gamePlay, "levelManager");
            gpCutScene = Member.Find(gamePlay, "isCutSceneMode");
            gpMovement = Member.Find(gamePlay, "enablePlayerMovement");
            gpPlot = Member.Find(gamePlay, "enablePlotControl");
            lmBoss = Member.Find(level, "boss");
            lmEnemyManager = Member.Find(level, "enemyManager");
            lmAppear = Member.Find(level, "bossAppearPoint");
            lmEnableDead = Member.Find(level, "enableDead");
            lmEnableDash = Member.Find(level, "enableDash");
            emEnemies = Member.Find(enemies, "enemies");
            plHP = Member.Find(player, "HP");
            plAttr = Member.Find(player, "Attr");
            plState = Member.Find(player, "state");
            plBottles = Member.Find(player, "HPBottleCount");
            plChecking = Member.Find(player, "isPerfectDodgeChecking");
            plCrit = Member.Find(player, "criticalStrikeAction");
            critMax = Member.Find(FindType("CriticalStrikeAction"), "maxDistance");
            attrMaxHP = Member.Find(attr, "maxHP");
            attrAddCrit = Member.Find(attr, "addCriticalStrikeDistance");
            enHP = Member.Find(enemy, "HP");
            enDead = Member.Find(enemy, "isDead");
            enFocus = Member.Find(enemy, "focusItem");
            Type focus = FindType("FocusItem");
            fiCount = Member.Find(focus, "currentFocusCount");
            fiFill = Member.Find(focus, "focusFillAmount");
            fiAddCrit = Member.Find(focus, "addCriticalStrikeDistance");
            tutorialType = FindType("TutorialSystem");
            projectileType = FindType("TutorialPerfectDodgeProjectile");
            attackTriggerType = FindType("AttackTrigger");
            if (gpInstance == null || gpPlayer == null || plHP == null || enHP == null)
                Debug.Log("RUB_AUTOPLAY game types missing: GamePlayCore " + (gamePlay != null) + " PlayerCore " + (player != null) + " EnemyCoreBase " + (enemy != null));
        }

        static Transform Center(Component c)
        {
            Member member;
            Type type = c.GetType();
            if (!centers.TryGetValue(type, out member))
            {
                member = Member.Find(type, "center");
                centers[type] = member;
            }
            var t = member == null ? null : member.Get(c) as Transform;
            return t != null ? t : c.transform;
        }

        static float F(object value, float fallback)
        {
            return value == null ? fallback : Convert.ToSingle(value);
        }

        static bool Active(object o)
        {
            var go = o as GameObject;
            if (go == null && o is Component && (Component)o != null) go = ((Component)o).gameObject;
            return go != null && go.activeInHierarchy;
        }

        // ---- the bot ----

        enum Phase { Wait, Cutscene, Explore, Fight, Walk, Tutorial, Hub }
        enum Move { Combo, Dodge, Aim, Reposition, Critical }
        const string HubScene = "NamelessChurch";

        System.Random rng;
        Phase phase = Phase.Wait;
        float now, started, nextRead, nextLine = 5f, nextDetach, phaseSince;
        readonly int[] events = new int[EventNames.Length];
        readonly int[] totals = new int[EventNames.Length];
        readonly int[] tapFrames = new int[12], coolFrames = new int[12];
        readonly float[] tapUntil = new float[12];
        readonly bool[] hold = new bool[12];

        // read at 10 Hz
        Component player, target, boss;
        object level;
        Transform playerCenter, targetCenter, appearPoint, bossPlace;
        float playerHP, playerMax = 1f, targetHP, targetStartHP = -1f, targetFill, critRange = 3.5f;
        int bottles, targetMarks;
        object playerState;
        string stateName = "", lastStateName = "", sceneName = "";
        bool cutscene, canMove, levelNoPlayer, plotWalk;
        string targetName = "none";

        // the schedule
        Move move;
        float approachMin = float.MaxValue, approachAt;
        float moveEnd, nextDodge, nextHeal, nextDash, nextSkip, nextAttackTap, dodgeUntil, nextCrit, nextPage, lastPerfectAt = -10f;
        Vector2 moveDir, dodgeDir, approach;
        bool approachSteered;
        int comboTaps;
        bool aimShot, dodgeTapped, critTapped;

        float Range(float a, float b)
        {
            return a + (float)rng.NextDouble() * (b - a);
        }

        bool Tap(int button, int ev)
        {
            if (tapFrames[button] > 0 || coolFrames[button] > 0 || now < tapUntil[button]) return false;
            tapFrames[button] = 2;  // held at least 2 frames and 0.06 s, so a slow frame can't swallow it
            tapUntil[button] = now + 0.06f;
            if (ev >= 0) events[ev]++;
            return true;
        }

        string T()
        {
            return (now - started).ToString("F1") + " s";
        }

        void Update()
        {
            now = Time.unscaledTime;
            if (started == 0f) started = now;
            if (now >= nextDetach && now - started < 120f)
            {
                nextDetach = now + 2f;
                DetachOldBots();
            }
            if (now >= nextRead)
            {
                nextRead = now + 0.1f;
                Read();
            }
            for (int b = 0; b < hold.Length; b++) hold[b] = false;
            stick = Vector2.zero;
            Phase next = NextPhase();
            if (next != phase)
            {
                Debug.Log("RUB_AUTOPLAY phase " + phase + " -> " + next + " at " + T() + " scene=" + sceneName +
                          (next == Phase.Fight ? " target=" + targetName + " hp=" + targetHP.ToString("F0") : "") +
                          (next == Phase.Fight && !firstFightLogged ? " first fight " + (now - sceneSince).ToString("F1") + " s after the scene load" : ""));
                if (next == Phase.Fight) firstFightLogged = true;
                if (next == Phase.Hub) Debug.Log("RUB_AUTOPLAY tutorial reached the hub (" + HubScene + ") at " + T());
                phase = next;
                phaseSince = now;
                moveEnd = 0f;
                nextDodge = now + Range(2f, 4f);
            }
            InFight = phase == Phase.Fight || phase == Phase.Walk || (phase == Phase.Tutorial && lesson >= 0);  // walk: the walking frames count as the 'fight' total
            if (warpOn) SkipCutscene();
            if (mode == Mode.Monkey)
            {
                if (player != null || levelNoPlayer) Monkey();
            }
            else switch (phase)
            {
                case Phase.Cutscene:
                    if (now >= nextSkip && now - phaseSince > 1f)
                    {
                        nextSkip = now + 0.7f;
                        // talking: Cross (Enter) and Triangle (Interact) both turn the page; else Cross and Square
                        Tap(events[EvSkip] % 2 == 0 ? Cross : stateName == "Interact" ? Triangle : Square, EvSkip);
                    }
                    break;
                case Phase.Explore: stick = steer; break;
                case Phase.Fight: Fight(); break;
                case Phase.Walk: Walk(); break;
                case Phase.Tutorial: Tutorial(); break;
            }
            int mask = 0;
            for (int b = 0; b < hold.Length; b++)
            {
                bool tapping = tapFrames[b] > 0 || now < tapUntil[b];
                if (hold[b] || tapping) mask |= 1 << b;
                if (tapFrames[b] > 0)
                {
                    tapFrames[b]--;
                    if (tapFrames[b] == 0) coolFrames[b] = 3;
                }
                else if (coolFrames[b] > 0 && now >= tapUntil[b]) coolFrames[b]--;
            }
            buttons = mask;
            if (now - started >= nextLine)
            {
                nextLine += 5f;
                Line();
            }
        }

        Phase NextPhase()
        {
            if (player == null) return levelNoPlayer ? Phase.Cutscene : Phase.Wait;
            if (mode == Mode.Tutorial && sceneName == HubScene) return Phase.Hub;
            if (mode == Mode.Tutorial && lesson >= 0) return Phase.Tutorial;  // the lessons' pop-ups stop her moving: still paged here
            if (cutscene || !canMove || stateName == "Interact") return Phase.Cutscene;
            if (mode == Mode.Walk) return Phase.Walk;
            if (mode == Mode.Tutorial && tutorial != null && !tutorialEnded) return Phase.Tutorial;
            return target != null ? Phase.Fight : Phase.Explore;
        }

        void Read()
        {
            if (!typesFound) FindTypes();
            string scene = SceneManager.GetActiveScene().name;
            if (scene != sceneName)
            {
                sceneName = scene;
                sceneSince = now;
                firstFightLogged = false;
                triggersLogged = false;  // the next scene's sensors (a -rub-scenes sequence: round 1 kept the first
                sensors.Clear();         // scene's, and walked Ghost into a wall instead of to its sensor)
                nextExploreLog = 0f;
                warped.Clear();
                plotWaitLogged = false;
                tutorial = null;
                nextTutorialScan = 0f;
                tutorialEnded = tutorialEndLogged = false;
            }
            player = null;
            target = null;
            boss = null;
            level = null;
            levelNoPlayer = false;
            plotWalk = false;
            try
            {
                object gamePlay = gpInstance == null ? null : gpInstance.Get(null);
                var unityGamePlay = gamePlay as UnityEngine.Object;
                if (gamePlay == null || unityGamePlay == null) return;
                player = gpPlayer.Get(gamePlay) as Component;
                level = gpLevel.Get(gamePlay);
                if (player == null || !player.gameObject.activeInHierarchy || level as UnityEngine.Object == null)
                {
                    // a level whose cutscene has the player hidden: pressed through like any cutscene
                    levelNoPlayer = player != null && level as UnityEngine.Object != null && Equals(gpCutScene == null ? null : gpCutScene.Get(gamePlay), true);
                    player = null;
                    return;
                }
                playerCenter = Center(player);
                playerHP = F(plHP.Get(player), 0f);
                object attr = plAttr == null ? null : plAttr.Get(player);
                playerMax = attr == null || attrMaxHP == null ? Mathf.Max(playerMax, playerHP) : Mathf.Max(1f, F(attrMaxHP.Get(attr), 1f));
                playerState = plState == null ? null : plState.Get(player);
                stateName = playerState == null ? "" : playerState.ToString();
                if (stateName == "PerfectDashing" && lastStateName != stateName)
                {
                    events[EvPerfect]++;
                    lastPerfectAt = now;
                }
                lastStateName = stateName;
                bottles = plBottles == null ? 0 : (int)F(plBottles.Get(player), 0f);
                cutscene = gpCutScene != null && Equals(gpCutScene.Get(gamePlay), true);
                canMove = gpMovement == null || Equals(gpMovement.Get(gamePlay), true);
                plotWalk = gpPlot != null && Equals(gpPlot.Get(gamePlay), true);
                bool dead = stateName == "Dead";
                if (dead) canMove = false;
                if (god && !dead && playerHP < 0.45f * playerMax)  // at or under 0 too: with enableDead off HP goes negative (Witch: -590)
                {
                    plHP.Set(player, playerMax);
                    events[EvGod]++;
                    playerHP = playerMax;
                }
                if (dead && phase != Phase.Cutscene && now >= nextDeathLog)
                {
                    nextDeathLog = now + 10f;
                    Debug.Log("RUB_AUTOPLAY player dead at " + T() + (god ? " (god: one hit over the 45 % floor, or a kill that skips HP)" : "") + " scene=" + sceneName);
                }
                if (god && lmEnableDead != null)
                {
                    var canDie = lmEnableDead.Get(level) as GameObject;
                    if (canDie != null && canDie.activeSelf)
                    {
                        canDie.SetActive(false);
                        Debug.Log("RUB_AUTOPLAY god: LevelManager.enableDead off in " + sceneName);
                    }
                }
                appearPoint = lmAppear == null ? null : lmAppear.Get(level) as Transform;
                boss = lmBoss == null ? null : lmBoss.Get(level) as Component;
                bossPlace = boss == null ? null : boss.transform;
                if (mode == Mode.Tutorial) ReadTutorial();
                target = tutorialTarget != null ? tutorialTarget : PickTarget(level);
                if (target == null && now >= nextExploreLog && (mode != Mode.Tutorial || tutorial == null || tutorialEnded)) LogNoTarget(level);
                approachSteered = false;
                if (tutorialGoal.HasValue && !cutscene && canMove) SteerTo(tutorialGoal.Value, master);  // the master or the dummy, whatever else is about
                else if (target == null && mode != Mode.Walk && !cutscene && canMove)
                {
                    Vector2 goal;
                    if (ExploreGoal(out goal)) SteerTo(goal, null);
                    else Sweep();
                    Warp();
                }
                if (target != null) ReadTarget(attr);
                ReadBoss();
                Stuck();
            }
            catch (Exception e)
            {
                player = null;
                Debug.Log("RUB_AUTOPLAY read failed: " + e.GetType().Name + " " + e.Message);
            }
        }

        float nextDeathLog;

        void ReadTarget(object attr)
        {
            targetCenter = Center(target);
            // a body of segments (PlagueRootBodyManager.bodies: each segment's own hurt trigger takes the hits, the
            // manager's transform stays put): the nearest active segment
            var bodies = Get(target, "bodies") as IList;
            if (bodies != null)
            {
                float best = float.MaxValue;
                foreach (object o in bodies)
                {
                    var segment = o as Component;
                    if (segment == null || !segment.gameObject.activeInHierarchy) continue;
                    float d = (segment.transform.position - playerCenter.position).sqrMagnitude;
                    if (d < best)
                    {
                        best = d;
                        targetCenter = segment.transform;
                    }
                }
            }
            float hp = F(enHP.Get(target), 0f);
            int id = target.GetInstanceID();
            if (!startHPs.TryGetValue(id, out targetStartHP))
            {
                targetStartHP = hp;
                startHPs[id] = hp;
            }
            if (god && target == boss && hp < 0.2f * targetStartHP && hp > 0f)  // the level's boss only, not its adds
            {
                hp = 0.4f * targetStartHP;
                enHP.Set(target, hp);
                events[EvBossFloor]++;
                lastTargetHP = hp;
            }
            if (target != lastTarget)
            {
                lastTarget = target;
                lastDamageAt = now;
                rangeTime = 0f;
            }
            else if (hp < lastTargetHP - 0.01f)
            {
                damage += lastTargetHP - hp;
                damaged[id] = true;
                lastDamageAt = now;
                rangeTime = 0f;
            }
            lastTargetHP = hp;
            if (bossFell) lastDamageAt = now;  // the king's HP falls when his puppet or arms are hit
            // A target the bot hits for 8 s without any damage (PlagueRoot's core, a boss's untouchable phase), or that
            // took none for 15 s (the bot can't get to it: KingCore up the stage): another one, by distance, for 15 s
            // (120 s if it never took any). The tutorial's dummy is the lesson's, whatever it takes.
            if (tutorialTarget == null && (rangeTime > 8f || now - lastDamageAt > 15f))
            {
                float away = damaged.ContainsKey(id) || target == boss ? 15f : 120f;  // the level boss: back to it soon
                blacklist[id] = now + away;
                Debug.Log("RUB_AUTOPLAY target " + target.GetType().Name + "/" + target.name + " took no damage in " + (rangeTime > 8f ? "8 s in reach" : "15 s") +
                          " (dist " + (targetCenter.position - playerCenter.position).magnitude.ToString("F1") + "): another for " + away + " s");
                rangeTime = 0f;
                lastDamageAt = now;
            }
            targetHP = hp;
            targetName = target.name;
            object focus = enFocus == null ? null : enFocus.Get(target);
            bool hasFocus = focus as UnityEngine.Object != null;
            targetMarks = hasFocus && fiCount != null ? (int)F(fiCount.Get(focus), 0f) : 0;
            targetFill = hasFocus && fiFill != null ? F(fiFill.Get(focus), 0f) : 0f;
            object crit = plCrit == null ? null : plCrit.Get(player);
            critRange = (crit == null || critMax == null ? 3.5f : F(critMax.Get(crit), 3.5f)) + (attr == null || attrAddCrit == null ? 0f : F(attrAddCrit.Get(attr), 0f)) +
                        (hasFocus && fiAddCrit != null ? F(fiAddCrit.Get(focus), 0f) : 0f);
            // far away: the way there around walls and roots (EyesTree's ground roots stood between her and the tree)
            float distance = (targetCenter.position - playerCenter.position).magnitude;
            if (distance > 2.5f && !cutscene && canMove)
            {
                SteerTo(targetCenter.position, target);
                approach = steer;
                approachSteered = true;
            }
        }

        // The level boss's HP: its fall counts as damage to whatever the bot hits; 'win' when it dies.
        Component lastBoss;
        float lastBossHP;
        bool bossFell, bossWon, bossWasAlive;

        void ReadBoss()
        {
            bossFell = false;
            if (boss == null)
            {
                lastBoss = null;
                return;
            }
            float hp = F(enHP.Get(boss), 0f);
            if (boss != lastBoss)
            {
                lastBoss = boss;
                lastBossHP = hp;
                bossWon = false;
                bossWasAlive = Alive(boss);
                return;
            }
            if (hp < lastBossHP - 0.01f)
            {
                bossFell = true;
                if (target != boss && target != null && lastTargetHP > 0f && Mathf.Abs(lastTargetHP - targetHP) < 0.01f) damage += lastBossHP - hp;
                lastDamageAt = now;
            }
            lastBossHP = hp;
            // dead, not just gone for a while (Ghost's vanishing): HP at 0 or isDead, after the bot fought it
            bool alive = Alive(boss), died = hp <= 0f || enDead != null && Equals(enDead.Get(boss), true);
            bool fell = bossWasAlive && !alive && died;
            bossWasAlive = alive;
            if (fell && !bossWon)
            {
                bossWon = true;
                Debug.Log("RUB_AUTOPLAY win: " + boss.GetType().Name + "/" + boss.name + " dead (hp " + hp.ToString("F1") + ") at " + T() + " player=" +
                          playerHP.ToString("F0") + "/" + playerMax.ToString("F0") + " god=" + (god ? 1 : 0) + " scene=" + sceneName);
            }
        }

        // 'stuck': the fight's HP (the level boss's while it lives, else the target's) and the target's unchanged for 20 s.
        Component stuckObject;
        float stuckHP, stuckOther, stuckSince, nextStuck;

        void Stuck()
        {
            Component watched = Alive(boss) ? boss : target;
            if (phase != Phase.Fight || watched == null)
            {
                stuckObject = null;
                return;
            }
            float hp = F(enHP.Get(watched), 0f);
            float other = target != null && target != watched ? F(enHP.Get(target), 0f) : 0f;  // a part's HP (PlagueRoot's snakes) counts too
            if (watched != stuckObject || Mathf.Abs(hp - stuckHP) > 0.01f || Mathf.Abs(other - stuckOther) > 0.01f)
            {
                stuckObject = watched;
                stuckHP = hp;
                stuckOther = other;
                stuckSince = now;
                nextStuck = now + 20f;
                return;
            }
            if (now < nextStuck) return;
            nextStuck = now + 20f;
            var line = new StringBuilder("RUB_AUTOPLAY stuck: ");
            line.Append(watched.GetType().Name).Append('/').Append(watched.name).Append(" hp=").Append(hp.ToString("F1")).Append(" unchanged for ")
                .Append((now - stuckSince).ToString("F0")).Append(" s at ").Append(T()).Append("; target=")
                .Append(target == null ? "none" : target.GetType().Name + "/" + target.name).Append(" dist=")
                .Append(target == null ? "-" : (targetCenter.position - playerCenter.position).magnitude.ToString("F1"))
                .Append(" player=").Append(player.transform.position.ToString("F2")).Append(" center=").Append(playerCenter.position.ToString("F2"))
                .Append(" state=").Append(stateName).Append(" hp=").Append(playerHP.ToString("F0"));
            var body = player.GetComponent<Rigidbody2D>();
            if (body != null)
                line.Append(" rb=").Append(body.position.ToString("F2")).Append(" vel=").Append(body.velocity.ToString("F1")).Append(" sim=").Append(body.simulated)
                    .Append(' ').Append(body.bodyType).Append(" cons=").Append(body.constraints);
            Camera cam = Camera.main;
            if (cam != null) line.Append(" cam=").Append(cam.transform.position.ToString("F1"));
            line.Append(" steer=").Append(steer.ToString("F2"));
            if (target != null && targetCenter != null) line.Append(" blockedBy=").Append(Blocker(playerCenter.position, targetCenter.position, target));
            line.Append(" scene=").Append(sceneName);
            Debug.Log(line.ToString());
        }

        // autoplay (3): the first solid collider (not hers, not the goal's, no trigger) on the straight line to a point
        readonly RaycastHit2D[] blockHits = new RaycastHit2D[16];

        string Blocker(Vector2 from, Vector2 to, Component goalObject)
        {
            Vector2 d = to - from;
            int n = Physics2D.RaycastNonAlloc(from, d.normalized, blockHits, d.magnitude);
            for (int i = 0; i < n; i++)
            {
                Collider2D c = blockHits[i].collider;
                if (c == null || c.isTrigger || c.transform.IsChildOf(player.transform)) continue;
                Rigidbody2D body = c.attachedRigidbody;
                if (body != null && body.transform.IsChildOf(player.transform)) continue;
                if (goalObject != null && (c.transform.IsChildOf(goalObject.transform) || body != null && body.transform.IsChildOf(goalObject.transform))) continue;
                return Hierarchy.Full(c.transform).Replace(' ', '_') + "@" + blockHits[i].point.ToString("F1").Replace(" ", "");
            }
            return "none";
        }

        bool Alive(Component enemy)
        {
            if (enemy == null || !enemy.gameObject.activeInHierarchy) return false;
            if (enDead != null && Equals(enDead.Get(enemy), true)) return false;
            return F(enHP.Get(enemy), 1f) > 0f;
        }

        // Why there's no target (every 10 s while exploring): the level's boss, its enemies, the appear point.
        float nextExploreLog;
        bool triggersLogged;
        readonly List<Collider2D> sensors = new List<Collider2D>();

        void LogNoTarget(object level)
        {
            nextExploreLog = now + 10f;
            object manager = lmEnemyManager == null ? null : lmEnemyManager.Get(level);
            var list = manager == null || emEnemies == null ? null : emEnemies.Get(manager) as IList;
            var line = new StringBuilder("RUB_AUTOPLAY no target: boss=");
            if (boss == null) line.Append("none");
            else line.Append(boss.GetType().Name).Append('/').Append(boss.name).Append(" active=").Append(boss.gameObject.activeInHierarchy)
                .Append(" dead=").Append(enDead == null ? null : enDead.Get(boss)).Append(" hp=").Append(enHP.Get(boss)).Append(" at ").Append(boss.transform.position.ToString("F1"));
            line.Append(" enemies=").Append(list == null ? -1 : list.Count);
            if (list != null)
                for (int i = 0; i < list.Count && i < 6; i++)
                {
                    var e = list[i] as Component;
                    if (e != null) line.Append(' ').Append(e.GetType().Name).Append(e.gameObject.activeInHierarchy ? "+" : "-").Append(e.transform.position.ToString("F1"));
                }
            line.Append(" appear=").Append(appearPoint == null ? "none" : appearPoint.position.ToString("F1"));
            line.Append(" player=").Append(player.transform.position.ToString("F1"));
            Debug.Log(line.ToString());
            if (triggersLogged) return;
            triggersLogged = true;
            foreach (Collider2D c in FindObjectsOfType<Collider2D>())
            {
                if (!c.isTrigger) continue;
                string kinds = "";
                foreach (MonoBehaviour b in c.GetComponents<MonoBehaviour>())
                    if (b != null) kinds += b.GetType().Name + ",";
                if (kinds.Length == 0 || kinds.Contains("HurtTrigger") || kinds.Contains("AttackTrigger")) continue;
                bool sensor = kinds.Contains("PlayerSensor");
                if (sensor) sensors.Add(c);
                Debug.Log("RUB_AUTOPLAY trigger " + Hierarchy.Full(c.transform) + " at " + c.bounds.center.ToString("F1") + " size " + c.bounds.size.ToString("F1") +
                          " layer " + c.gameObject.layer + " [" + kinds + "]" + (sensor ? " (a goal)" : ""));
            }
        }

        // The target: the level's boss (KingCore: his puppet QueenCore first, whose hits drain his HP; he stays up the
        // stage); else (dead, inactive, or no damage lately) the nearest live enemy of the EnemyManager; else of every
        // active EnemyCoreBase in the scenes (scanned at most every 2 s); else the boss.
        readonly Dictionary<int, float> blacklist = new Dictionary<int, float>();
        readonly Dictionary<int, float> startHPs = new Dictionary<int, float>();
        readonly Dictionary<int, bool> damaged = new Dictionary<int, bool>();
        UnityEngine.Object[] scanned = new UnityEngine.Object[0];
        float nextScan, lastTargetHP, lastDamageAt, rangeTime, damage;
        Component lastTarget;
        static Type enemyType;
        // Fought before the boss while they're out: KingCore's puppet (its hits drain his HP; he stays up the stage),
        // EyesTree's kernel (the eye it pushes out while its body takes nothing).
        static readonly string[] Proxies = { "queen", "eyeKernal" };
        // Bosses never hit themselves: PlagueRootCore (5 HP) loses one per PlagueRootBodyManager (a snake) killed.
        static readonly string[] Indirect = { "PlagueRootCore" };
        static readonly string[] PartLinks = { "user", "king" };

        // The boss's parts: live enemies whose user/king is the boss (PlagueRoot's snakes, the king's arms).
        Component NearestPart(Component of, bool anyway = false)
        {
            Component best = null;
            float bestDistance = float.MaxValue;
            Vector3 from = player.transform.position;
            foreach (UnityEngine.Object o in scanned)
            {
                var enemy = o as Component;
                if (enemy == null || enemy == of || !(anyway ? Alive(enemy) : Usable(enemy))) continue;
                bool part = false;
                foreach (string link in PartLinks)
                    if (Get(enemy, link) as Component == of) part = true;
                if (!part) continue;
                float d = (enemy.transform.position - from).sqrMagnitude;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = enemy;
                }
            }
            return best;
        }

        void ScanEnemies()
        {
            if (now < nextScan) return;
            nextScan = now + 2f;
            if (enemyType == null) enemyType = FindType("EnemyCoreBase");
            if (enemyType != null) scanned = FindObjectsOfType(enemyType);
        }

        bool Usable(Component enemy)
        {
            float until;
            return Alive(enemy) && !(blacklist.TryGetValue(enemy.GetInstanceID(), out until) && now < until);
        }

        Component Nearest(IList list, Component best, ref float bestDistance)
        {
            Vector3 from = player.transform.position;
            for (int i = 0; i < list.Count; i++)
            {
                var enemy = list[i] as Component;
                if (!Usable(enemy)) continue;
                float d = (enemy.transform.position - from).sqrMagnitude;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = enemy;
                }
            }
            return best;
        }

        Component PickTarget(object level)
        {
            if (boss != null)
                foreach (string name in Proxies)
                {
                    var proxy = Get(boss, name) as Component;
                    if (Usable(proxy) && Alive(boss)) return proxy;
                }
            bool indirect = boss != null && Array.IndexOf(Indirect, boss.GetType().Name) >= 0;
            if (Alive(boss) && indirect)  // a boss hit only through its parts: them, slow or not (EyesTree's roots are
            {                              // parts too, but take nothing: only for these bosses)
                ScanEnemies();
                Component part = NearestPart(boss) ?? NearestPart(boss, true);
                if (part != null) return part;
            }
            if (Usable(boss) && !indirect) return boss;
            object manager = lmEnemyManager == null ? null : lmEnemyManager.Get(level);
            var list = manager == null || emEnemies == null ? null : emEnemies.Get(manager) as IList;
            float bestDistance = float.MaxValue;
            Component best = list == null ? null : Nearest(list, null, ref bestDistance);
            if (best != null) return best;
            if (Alive(boss) || now - phaseSince > 5f || phase == Phase.Fight)
            {
                ScanEnemies();
                best = Nearest(scanned, null, ref bestDistance);
                if (best != null) return best;
            }
            return Alive(boss) ? boss : null;
        }

        Vector2 ToTarget(out float distance)
        {
            Vector2 d = targetCenter == null ? Vector2.zero : (Vector2)(targetCenter.position - playerCenter.position);
            distance = d.magnitude;
            return distance > 0.001f ? d / distance : Vector2.right;
        }

        // No live target yet: walk to what starts the fight. Goals in order: the level's player sensors (ColliderTrigger +
        // PlayerSensorCondition: what plays the boss's cutscene), each until she's inside it; then the boss's own place
        // (inactive until its cutscene); then LevelManager.bossAppearPoint; then right and left sweeps. Walls: the
        // direction nearest the goal that a 1.2-unit ray from her feet finds free (non-trigger 2D colliders not hers).
        readonly RaycastHit2D[] hits = new RaycastHit2D[8];
        Vector2 steer, lastPos;
        float lastProgress, wanderUntil, lastSteerCall;
        int side = 1;
        string goalName = "";

        bool ExploreGoal(out Vector2 goal)
        {
            Vector2 at = player.transform.position;
            goalSensor = null;
            for (int i = 0; i < sensors.Count; i++)
            {
                Collider2D c = sensors[i];
                if (c == null || !c.isActiveAndEnabled) continue;
                if (c.OverlapPoint(at) || c.bounds.Contains(new Vector3(at.x, at.y, c.bounds.center.z))) continue;  // inside: next
                goal = c.bounds.center;
                goalSensor = c;
                SetGoal("sensor " + (c.transform.parent == null ? "" : c.transform.parent.name + "/") + c.name);
                return true;
            }
            if (bossPlace != null && ((Vector2)bossPlace.position - at).magnitude > 2f)
            {
                goal = bossPlace.position;
                SetGoal("boss place " + bossPlace.name);
                return true;
            }
            if (appearPoint != null && ((Vector2)appearPoint.position - at).magnitude > 2f)
            {
                goal = appearPoint.position;
                SetGoal("bossAppearPoint");
                return true;
            }
            goal = at;
            SetGoal("sweep");
            return false;
        }

        // Fight load (fight, monkey; not with -rub-autoplay-walk-in): once the walk-in cutscene hands her back, straight
        // into the sensor that starts the fight (Ghost's KnightAppearCutscene, Queen's, PlagueRoot's), at a spot in it
        // no solid collider covers: the walk took minutes of console time (Ghost: 60 % of a run, or forever).
        Collider2D goalSensor;
        readonly List<int> warped = new List<int>();
        float sceneSince;
        bool firstFightLogged;

        void Warp()
        {
            if (!warpOn || goalSensor == null || phase != Phase.Explore || now - phaseSince < 0.5f || cutscene || !canMove) return;
            int id = goalSensor.GetInstanceID();
            if (warped.Contains(id)) return;
            warped.Add(id);
            Vector2 from = player.transform.position;
            Bounds b = goalSensor.bounds;
            Vector2 to = b.center;
            bool found = false;
            // the centre, then towards her along the line, then a grid over the sensor
            for (int k = 0; k <= 10 && !found; k++)
            {
                Vector2 p = Vector2.Lerp(b.center, from, k * 0.08f);
                if (goalSensor.OverlapPoint(p) && Clear(p)) { to = p; found = true; }
            }
            for (int i = 1; i < 6 && !found; i++)
                for (int j = 1; j < 6 && !found; j++)
                {
                    var p = new Vector2(b.min.x + b.size.x * i / 6f, b.min.y + b.size.y * j / 6f);
                    if (goalSensor.OverlapPoint(p) && Clear(p)) { to = p; found = true; }
                }
            var body = player.GetComponent<Rigidbody2D>();
            if (body != null) body.position = to;
            player.transform.position = new Vector3(to.x, to.y, player.transform.position.z);
            Debug.Log("RUB_AUTOPLAY warp " + from.ToString("F1") + " -> " + to.ToString("F1") + " " + Hierarchy.Full(goalSensor.transform) +
                      (found ? "" : " (no clear spot: its centre)") + " at " + T() + ", " + (now - sceneSince).ToString("F1") + " s after the scene load");
        }

        // No solid collider (not hers, not a trigger) within 0.35 units of p.
        bool Clear(Vector2 p)
        {
            foreach (Collider2D c in Physics2D.OverlapCircleAll(p, 0.35f))
            {
                if (c == null || c.isTrigger || c.transform.IsChildOf(player.transform)) continue;
                if (c.attachedRigidbody != null && c.attachedRigidbody.transform.IsChildOf(player.transform)) continue;
                return false;
            }
            return true;
        }

        // Fight load also skips cutscenes the game's own way (SkipCheck: Option, Start on the PS Vita, held over 1 s
        // after a release): Start held 1.3 s, released 0.3 s, while the game is in cutscene mode. A pause menu
        // that opens anyway outside a cutscene is closed with Circle (Back).
        static Member mcInstance, mcCurrent;
        float skipCycleStart = -1f, nextMenuClose;
        bool skipGaveUp, plotWaitLogged;

        // autoplay (3): a playing director owns a cutscene stand-in (IDummyPlayer: DummyPlayer), on or off. 40 s at most
        // per cutscene, then the skip anyway.
        float standInWaitFrom = -1f, nextStandInCheck;
        bool standInLogged, standInWas, skipStartLogged;

        // the playing directors, their time, and their stand-ins (on/off)
        string Directors()
        {
            var line = new StringBuilder("directors:");
            foreach (var director in FindObjectsOfType<UnityEngine.Playables.PlayableDirector>())
            {
                if (director.state != UnityEngine.Playables.PlayState.Playing) continue;
                line.Append(' ').Append(director.name.Replace(' ', '_')).Append('@').Append(director.time.ToString("F2"));
                foreach (MonoBehaviour c in director.GetComponentsInChildren<MonoBehaviour>(true))
                    if (c != null && IsStandIn(c.GetType())) line.Append(c.gameObject.activeInHierarchy ? "+" : "-").Append(c.name.Replace(' ', '_'));
            }
            return line.ToString();
        }

        static bool IsStandIn(Type type)
        {
            for (; type != null && type != typeof(MonoBehaviour); type = type.BaseType)
                if (type.Name == "IDummyPlayer") return true;
            return false;
        }

        bool StandInPending()
        {
            if (standInWaitFrom < 0f) standInWaitFrom = now;
            if (now - standInWaitFrom > 40f) return false;
            if (now < nextStandInCheck) return standInWas;
            nextStandInCheck = now + 0.1f;
            string pending = null;
            foreach (var director in FindObjectsOfType<UnityEngine.Playables.PlayableDirector>())
            {
                if (director.state != UnityEngine.Playables.PlayState.Playing) continue;
                foreach (MonoBehaviour c in director.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (c == null || !IsStandIn(c.GetType())) continue;
                    if (pending == null) pending = director.name + "/" + c.name + (c.gameObject.activeInHierarchy ? " (on)" : " (off)") + " t=" + director.time.ToString("F2");
                }
            }
            if (pending != null && !standInLogged)
            {
                standInLogged = true;
                Debug.Log("RUB_AUTOPLAY cutscene skip off: a stand-in moves her, " + pending + " at " + T() + " scene=" + sceneName);
            }
            standInWas = pending != null;
            return standInWas;
        }
        int skips;

        void SkipCutscene()
        {
            bool inCutscene = cutscene || levelNoPlayer;
            if (mcInstance == null)
            {
                Type menuCore = FindType("MenuCore");
                mcInstance = Member.Find(menuCore, "Instance");
                mcCurrent = Member.Find(menuCore, "currentMenu");
            }
            object core = mcInstance == null ? null : mcInstance.Get(null);
            var menu = core == null || mcCurrent == null ? null : mcCurrent.Get(core) as UnityEngine.Object;
            if (inCutscene)
            {
                // not while a dialogue (any menu) is open: the skip force-ends it (SkipCheck.EndDialogueSystemInMenuStack)
                // and Cult's priest cutscene then ran 61-112 s instead of 22; the Cross presses page dialogues
                if (menu != null)
                {
                    skipCycleStart = -1f;
                    return;
                }
                // autoplay (3): not while she walks to the cutscene's stand-in (GamePlayCore.enablePlotControl: DummyPlayer
                // holds the director at speed 0 until she's on its start). A skip then jumps the director to its end with
                // the stand-in's Animator still inactive, so DummyPlayer.OnDisable puts her on the stand-in's START: Master's
                // appear cutscene left her at the foot of the stairs, outside the arena (0 % in reach on the console).
                if (plotWalk)
                {
                    skipCycleStart = -1f;
                    if (!plotWaitLogged) Debug.Log("RUB_AUTOPLAY cutscene skip waits for the plot walk at " + T() + " scene=" + sceneName);
                    plotWaitLogged = true;
                    return;
                }
                // ... nor a cutscene that moves her with a stand-in at all: it plays out. Skipped, she ended outside the
                // arena in both such fights (Vita3K, 33f6bfc): Master's appear cutscene (skipped 1.4 s in, before its
                // stand-in's ActivationTrack clip at 3.17 s) left her at the foot of the stairs behind BattleWallCollider;
                // PlagueRoot's opening (skipped after the plot walk, the stand-in on) left her off the central platform.
                if (StandInPending())
                {
                    skipCycleStart = -1f;
                    return;
                }
                if (skipCycleStart < 0f)
                {
                    skipCycleStart = now;
                    if (!skipStartLogged) Debug.Log("RUB_AUTOPLAY cutscene skip starts at " + T() + " " + Directors() + " scene=" + sceneName);
                    skipStartLogged = true;
                }
                // a cutscene the skip doesn't end in 8 s (Cult's PritestAppearOpeningCutScene ran 112 s under it,
                // 24 s without): plain presses for the rest of it
                if (now - skipCycleStart > 8f)
                {
                    if (!skipGaveUp) Debug.Log("RUB_AUTOPLAY cutscene skip gave up after 8 s at " + T() + " scene=" + sceneName);
                    skipGaveUp = true;
                    return;
                }
                float t = Mathf.Repeat(now - skipCycleStart, 1.6f);
                if (t < 1.3f) hold[Start] = true;
                else if (t - 1.3f < Time.unscaledDeltaTime * 1.5f)
                {
                    skips++;
                    if (skips <= 40) Debug.Log("RUB_AUTOPLAY cutscene skip released at " + T() + " " + Directors() + " pending=" + standInWas + " scene=" + sceneName);
                }
                return;
            }
            skipCycleStart = -1f;
            skipGaveUp = false;
            standInWaitFrom = -1f;
            standInLogged = standInWas = skipStartLogged = false;
            nextStandInCheck = 0f;
            if (player == null || now < nextMenuClose) return;
            if (menu != null && menu.GetType().Name == "Option")  // the pause menu (MenuCore opens it on a Start press outside cutscenes)
            {
                nextMenuClose = now + 1f;
                Tap(Circle, -1);
                Debug.Log("RUB_AUTOPLAY closed the pause menu " + menu.name + " (a Start press as a cutscene ended) at " + T());
            }
        }

        void SetGoal(string name)
        {
            if (name == goalName) return;
            goalName = name;
            Debug.Log("RUB_AUTOPLAY " + (phase == Phase.Tutorial ? "tutorial" : "explore") + " goal " + name + " at " + T() + ", player " + player.transform.position.ToString("F1"));
        }

        bool Free(Vector2 from, Vector2 dir, float length, Component goalObject)
        {
            int n = Physics2D.RaycastNonAlloc(from, dir, hits, length);
            for (int i = 0; i < n; i++)
            {
                Collider2D c = hits[i].collider;
                if (c == null || c.isTrigger || c.transform.IsChildOf(player.transform)) continue;
                Rigidbody2D body = c.attachedRigidbody;
                if (body != null && body.transform.IsChildOf(player.transform)) continue;
                if (goalObject != null && (c.transform.IsChildOf(goalObject.transform) || body != null && body.transform.IsChildOf(goalObject.transform))) continue;
                return false;
            }
            return true;
        }

        void Sweep()
        {
            float t = now - phaseSince;
            steer = new Vector2(Mathf.Repeat(t, 6f) < 3f ? 1f : -1f, Mathf.Repeat(t, 12f) < 6f ? 0.3f : -0.3f).normalized;
        }

        // At 10 Hz from Read: the steering direction toward the goal (goalObject's own colliders don't count as walls).
        void SteerTo(Vector2 goal, Component goalObject)
        {
            Vector2 at = player.transform.position;
            if (now - lastSteerCall > 0.5f)  // not steering lately (fighting in place): progress counts from now
            {
                lastPos = at;
                lastProgress = now;
            }
            lastSteerCall = now;
            if ((at - lastPos).magnitude > 0.5f)
            {
                lastPos = at;
                lastProgress = now;
            }
            if (now - lastProgress > 2.5f)  // stuck: wander a random way for a while, other side next time
            {
                float angle = Range(0f, Mathf.PI * 2f);
                steer = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                wanderUntil = now + 1.5f;
                lastProgress = now;
                side = -side;
            }
            if (now < wanderUntil) return;
            Vector2 desired = (goal - at).normalized;
            float length = Mathf.Min(1.2f, (goal - at).magnitude);
            for (int k = 0; k <= 8; k++)
            {
                foreach (int sign in new[] { side, -side })
                {
                    float angle = sign * k * 22.5f * Mathf.Deg2Rad;
                    var dir = new Vector2(desired.x * Mathf.Cos(angle) - desired.y * Mathf.Sin(angle), desired.x * Mathf.Sin(angle) + desired.y * Mathf.Cos(angle));
                    if (!Free(at, dir, length, goalObject)) continue;
                    if (k > 0) side = sign;  // keep following the wall this way
                    steer = dir;
                    return;
                }
            }
            steer = -desired;
        }

        void Walk()
        {
            float t = now - phaseSince;
            if (SpeedRef.On)  // timing: -rub-speedtest, straight runs measured against the player's movement data
            {
                stick = SpeedRef.Stick(player, t);
                return;
            }
            int leg = (int)(t / 2.5f);
            float y = leg % 2 == 1 ? (leg % 4 == 1 ? 0.4f : -0.4f) : 0f;
            stick = new Vector2(leg % 2 == 0 ? 1f : -1f, y).normalized;
            if (Mathf.Repeat(t, 2.5f) < Time.unscaledDeltaTime) events[EvMove]++;
        }

        // ---- dodging what is about to hit (-rub-autoplay-win, tutorial) ----
        // The game's perfect dodge (PlayerCore.CheckHurtPerfectDodgeTime): a hit that can be perfect-dodged waits 4 fixed
        // steps, and a dash started up to 8 fixed steps before it, or within those 4, turns it into PerfectDashing. So:
        // dash when an enemy attack trigger (or projectile, by its velocity) is within half a unit of her now or a frame
        // from now, and at once when the game has a hit waiting (isPerfectDodgeChecking).
        readonly List<Collider2D> threats = new List<Collider2D>();
        readonly Dictionary<int, float> threatSince = new Dictionary<int, float>();
        float nextThreatScan, lastThreatDodge = -10f;
        Component threatsOf;

        void ScanThreats()
        {
            nextThreatScan = now + 0.3f;
            threats.Clear();
            if (attackTriggerType == null) return;
            // the active ones (projectiles), and the target's and boss's own, inactive ones too (their swings)
            foreach (UnityEngine.Object o in FindObjectsOfType(attackTriggerType)) AddThreat(o as Component);
            foreach (Component owner in new[] { target, boss })
                if (owner != null)
                    foreach (Component c in owner.GetComponentsInChildren(attackTriggerType, true)) AddThreat(c);
            threatsOf = target;
        }

        void AddThreat(Component trigger)
        {
            if (trigger == null) return;
            object team = Get(trigger, "userTeam");
            if (team != null && team.ToString() == "Player") return;
            foreach (Collider2D c in trigger.GetComponents<Collider2D>())
                if (!threats.Contains(c)) threats.Add(c);
        }

        static bool Near(Bounds b, Vector2 p, float margin)
        {
            Vector3 q = new Vector3(p.x, p.y, b.center.z);
            return b.SqrDistance(q) <= margin * margin;
        }

        bool Threat(out Vector2 from)
        {
            from = Vector2.zero;
            if (now >= nextThreatScan || threatsOf != target) ScanThreats();
            Vector2 p = playerCenter.position;
            float look = Mathf.Clamp(Time.deltaTime * 1.5f, 0.08f, 0.25f);
            bool found = false;
            for (int i = 0; i < threats.Count; i++)
            {
                Collider2D c = threats[i];
                if (c == null) continue;
                int id = c.GetInstanceID();
                if (!c.enabled || !c.gameObject.activeInHierarchy)
                {
                    threatSince.Remove(id);
                    continue;
                }
                float since;
                if (!threatSince.TryGetValue(id, out since)) threatSince[id] = since = now;
                Rigidbody2D body = c.attachedRigidbody;
                Vector2 v = body != null ? body.velocity : Vector2.zero;
                bool moving = v.sqrMagnitude > 1f;
                // a trigger that has been on for over a second and doesn't move is contact damage: not a strike
                if (now - since > 1f && !moving) continue;
                Bounds b = c.bounds;
                if (Near(b, p, 0.5f) || moving && Near(b, p - v * look, 0.5f))
                {
                    from = b.center;
                    found = true;
                    break;
                }
            }
            return found;
        }

        bool CanDash()
        {
            return stateName == "Idle" || stateName == "Aiming" || stateName == "Attack" || stateName == "UseHPBottle" || stateName == "Shoot";
        }

        // True while it dodges this frame (the stick is the dodge's).
        bool Dodge(Vector2 toTarget)
        {
            if (now < dodgeUntil)
            {
                stick = dodgeDir;
                return true;
            }
            if (now - lastThreatDodge < 0.45f || !CanDash()) return false;
            bool waiting = plChecking != null && Equals(plChecking.Get(player), true);
            Vector2 from;
            if (!Threat(out from) && !waiting) return false;
            Vector2 away = waiting ? -toTarget : ((Vector2)playerCenter.position - from).normalized;
            if (away.sqrMagnitude < 0.01f) away = -toTarget;
            Vector2 across = new Vector2(-away.y, away.x) * (rng.NextDouble() < 0.5 ? 1f : -1f);
            dodgeDir = (across + away * 0.5f).normalized;
            stick = dodgeDir;
            if (Tap(Cross, EvThreat))
            {
                lastThreatDodge = now;
                dodgeUntil = now + 0.15f;
                dodgeTapped = true;
            }
            return true;
        }

        void Fight()
        {
            float distance;
            Vector2 toTarget = ToTarget(out distance);
            if (careful && Dodge(toTarget)) return;
            // Heal first when low (the game gates it on bottles; a -rub-scene new game may have none).
            if (playerHP < (careful ? 0.5f : 0.55f) * playerMax && bottles > 0 && now >= nextHeal)
            {
                if (Tap(Up, EvHeal)) nextHeal = now + 6f;
                return;
            }
            // Marks in reach: spent at once (careful), right after a perfect dodge best.
            if (careful && targetMarks > 0 && distance < critRange - 0.3f && now >= nextCrit && (targetMarks >= 2 || now - lastPerfectAt < 2f || move != Move.Aim))
            {
                stick = toTarget * 0.75f;
                if (Tap(L, EvCrit)) nextCrit = now + 1f;
                return;
            }
            // A dodge every 2-4 s whatever the move (not careful: that one dodges what comes): across the boss's line,
            // away, or through it (the stick held that way from just before the press to 0.2 s after it).
            if (now < dodgeUntil)
            {
                stick = dodgeDir;
                if (!dodgeTapped && now >= dodgeUntil - 0.2f && Tap(Cross, EvDodge)) dodgeTapped = true;
                return;
            }
            if (!careful && now >= nextDodge && move != Move.Aim)
            {
                double r = rng.NextDouble();
                Vector2 side = new Vector2(-toTarget.y, toTarget.x) * (rng.NextDouble() < 0.5 ? 1f : -1f);
                dodgeDir = r < 0.5 ? side : r < 0.75 ? -toTarget : toTarget;
                if (distance > FarAway) dodgeDir = approachSteered ? approach : toTarget;  // autoplay (3): far, dodges close in
                dodgeUntil = now + 0.3f;
                dodgeTapped = false;
                nextDodge = now + Range(2f, 4f);
                stick = dodgeDir;
                return;
            }
            if (now >= moveEnd) NextMove(distance);
            // autoplay (3): out of reach, whatever the move (but a guarded target's Focus): back in with a Combo, which walks
            // and dashes there. Standing to Aim or wandering 7+ units off kept PlagueRoot's snake in reach ~55 % of the fight.
            if (!careful && distance > FarAway && move != Move.Combo && !(move == Move.Aim && Active(Get(target, "shield")))) StartMove(Move.Combo);
            Vector2 toward = approachSteered ? approach : toTarget;
            switch (move)
            {
                case Move.Combo:
                    // Walking in until 1.5 units; a big target's body can stop her further out (EyesTree at 2.3):
                    // no closer for 0.8 s within 4 units counts as in reach.
                    if (distance < approachMin - 0.2f)
                    {
                        approachMin = distance;
                        approachAt = now;
                    }
                    bool blocked = distance < 4f && now - approachAt > 0.8f;
                    if (distance > 1.5f && !blocked)
                    {
                        stick = toward;
                        if (distance > 6f && now >= nextDash && Tap(Cross, EvDash)) nextDash = now + (distance > FarAway ? 0.8f : 1.2f);
                    }
                    else
                    {
                        rangeTime += Time.unscaledDeltaTime;
                        stick = toTarget * 0.75f;  // face it (the game aims attacks along a stick over 0.5 after the dead zone), moving slowly
                        if (comboTaps > 0 && now >= nextAttackTap && Tap(Square, EvAttack))
                        {
                            comboTaps--;
                            nextAttackTap = now + Range(0.14f, 0.24f);
                        }
                        if (comboTaps == 0 && now >= nextAttackTap + 0.3f) comboTaps = 3 + rng.Next(3);
                    }
                    break;
                case Move.Aim:
                    hold[R] = true;
                    stick = toTarget;
                    if (!aimShot && moveEnd - now < 0.5f)
                    {
                        aimShot = true;
                        Tap(Circle, EvShoot);
                    }
                    break;
                case Move.Reposition:
                    stick = moveDir;
                    break;
                case Move.Critical:
                    if (distance > critRange - 0.4f && Active(Get(target, "shield")))  // guarded: the marks need it in reach
                    {
                        stick = toward;
                        break;
                    }
                    stick = toTarget * 0.75f;
                    if (!critTapped && Tap(L, EvCrit)) critTapped = true;
                    break;
                case Move.Dodge:
                    break;
            }
        }

        void NextMove(float distance)
        {
            Move previous = move;
            double r = rng.NextDouble();
            // A raised shield (NestlingCore.shield: only a marked Critical moves it, into the hurt walls): Focus and
            // Critical in turn while it's up. Not 'no damage lately' in general: at Vita3K's 8 fps combos miss for
            // seconds, and that starved the attacks everywhere (PlagueRoot, Witch).
            bool guarded = !careful && Active(Get(target, "shield"));
            if (previous == Move.Aim) move = careful && (targetMarks == 0 || distance > critRange) ? Move.Combo : Move.Critical;  // the marks aiming gave, spent
            else if (guarded) move = Move.Aim;
            else if (careful) move = targetMarks == 0 && r < 0.45 ? Move.Aim : r < 0.9 ? Move.Combo : Move.Reposition;
            else if (r < 0.55) move = Move.Combo;
            else if (r < 0.72) move = Move.Aim;
            else if (r < 0.88) move = Move.Reposition;
            else move = Move.Critical;
            if (!careful && !guarded && distance > FarAway) move = Move.Combo;  // autoplay (3): out of reach, closing in first
            StartMove(move);
        }

        const float FarAway = 6.5f;  // autoplay (3): out of reach for the bot's moves (the runner's fight check: 10)

        void StartMove(Move next)
        {
            move = next;
            bool guarded = !careful && target != null && Active(Get(target, "shield"));
            switch (move)
            {
                case Move.Combo:
                    moveEnd = now + Range(1.2f, 2.6f);
                    approachMin = float.MaxValue;
                    approachAt = now;
                    comboTaps = 3 + rng.Next(3);
                    break;
                case Move.Aim:
                    moveEnd = now + (guarded ? Range(1.6f, 2.6f) : Range(0.9f, 1.6f));
                    aimShot = guarded || careful && rng.NextDouble() < 0.5;  // careful: shoots half the time (the shot drops the marks' aim)
                    events[EvAim]++;
                    break;
                case Move.Reposition:
                    float angle = Range(0f, Mathf.PI * 2f);
                    moveDir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    moveEnd = now + Range(0.6f, 1.4f);
                    events[EvMove]++;
                    break;
                case Move.Critical:
                    moveEnd = now + (guarded ? 0.9f : 0.4f);
                    critTapped = false;
                    break;
            }
        }

        // ---- -rub-autoplay tutorial: TutorialLevel's TutorialSystem, read at 10 Hz ----
        // A lesson is on while one of its teaching-step panels is (TutorialMovement, TutorialFocus, ... each shows its
        // current step's panel and hides it when done); between lessons the master's DialogueItem shows when he has
        // the next one (TutorialWaitMasterDialogue), and the lesson starts once she's within 8 units of the dummy
        // (TutorialWaitPlayerEnterArea). When TutorialFinish ends, the system goes away and the plain Explore walks
        // to the passage's sensor (the witch's cutscene).
        static readonly string[] LessonArrays = { "movementTeachingSteps", "focusTeachingSteps", "perfectDodgeTeachingSteps", "useHPBottleSteps", "defeatDummyTeachingSteps", "finishSteps" };
        static readonly string[] LessonNames = { "Movement", "Focus", "PerfectDodge", "HPBottle", "DefeatDummy", "Finish" };
        Component tutorial, tutorialTarget, dummy, master, projectile;
        float nextTutorialScan, masterGap;
        int lesson = -1, lessonStep = -1, lastLesson = -1, lastLessonStep = -1;
        bool tutorialEnded, tutorialEndLogged, dummyAttackDodged;
        Vector2? tutorialGoal;
        Vector2 masterPoint;
        string tutorialDoing = "", lastDoing = "";

        void ReadTutorial()
        {
            lesson = -1;
            lessonStep = -1;
            tutorialTarget = null;
            tutorialGoal = null;
            dummy = master = projectile = null;
            tutorialDoing = "";
            if (tutorialType == null) return;
            if (tutorial == null && now >= nextTutorialScan)
            {
                nextTutorialScan = now + 2f;
                tutorial = FindObjectOfType(tutorialType) as Component;
            }
            if (tutorial == null || !tutorial.gameObject.activeInHierarchy)
            {
                // TutorialFinish turns the system off once the witch's area is open: the plain Explore from here
                if (tutorial != null)
                {
                    tutorialEnded = true;
                    if (!tutorialEndLogged) TutorialEnd();
                }
                return;
            }
            for (int i = 0; i < LessonArrays.Length && lesson < 0; i++)
            {
                var steps = Get(tutorial, LessonArrays[i]) as Array;
                if (steps == null) continue;
                for (int s = 0; s < steps.Length; s++)
                {
                    var go = steps.GetValue(s) as GameObject;
                    if (go == null || !go.activeSelf) continue;
                    lesson = i;
                    lessonStep = s;
                    break;
                }
            }
            if (lesson != lastLesson)
            {
                if (lastLesson >= 0) Debug.Log("RUB_AUTOPLAY tutorial lesson " + (lastLesson + 1) + " done (" + LessonNames[lastLesson] + ") at " + T() + " events=" + Totals());
                if (lesson >= 0) Debug.Log("RUB_AUTOPLAY tutorial lesson " + (lesson + 1) + " (" + LessonNames[lesson] + ") at " + T());
                lastLesson = lesson;
                lastLessonStep = -1;
            }
            if (lesson >= 0 && lessonStep != lastLessonStep)
            {
                Debug.Log("RUB_AUTOPLAY tutorial lesson " + (lesson + 1) + " step " + lessonStep + " at " + T() + " player=" + player.transform.position.ToString("F1"));
                lastLessonStep = lessonStep;
            }
            dummy = Get(tutorial, "trainingDummy") as Component;
            master = Get(tutorial, "masterDialogueItem") as Component;
            tutorialEnded = Equals(Get(tutorial, "isTutorialEnd"), true);
            if (tutorialEnded && !tutorialEndLogged) TutorialEnd();
            if (lesson >= 0)
            {
                if (Active(dummy)) tutorialTarget = dummy;
                if (lesson == 2 && lessonStep == 1 && projectileType != null) projectile = FindObjectOfType(projectileType) as Component;
                tutorialDoing = "lesson " + (lesson + 1);
            }
            else if (!tutorialEnded && Active(master))
            {
                Collider2D c = master.GetComponent<Collider2D>();
                Vector2 p = playerCenter.position;
                masterPoint = c != null ? (Vector2)c.bounds.center : (Vector2)master.transform.position;
                masterGap = c != null ? Mathf.Sqrt(c.bounds.SqrDistance(new Vector3(p.x, p.y, c.bounds.center.z))) : (masterPoint - p).magnitude;
                tutorialGoal = masterPoint;
                tutorialDoing = "talk to the master";
                SetGoal("the master's dialogue " + master.name);
            }
            else if (!tutorialEnded && Active(dummy) && ((Vector2)(dummy.transform.position - player.transform.position)).magnitude > 5f)
            {
                tutorialGoal = dummy.transform.position;
                tutorialDoing = "walk to the dummy";
                SetGoal("the training dummy " + dummy.name);
            }
            else tutorialDoing = tutorialEnded ? "ended" : "wait";
            if (tutorialDoing != lastDoing)
            {
                if (lesson < 0) Debug.Log("RUB_AUTOPLAY tutorial: " + tutorialDoing + " at " + T() + " player=" + player.transform.position.ToString("F1"));
                lastDoing = tutorialDoing;
            }
        }

        void TutorialEnd()
        {
            tutorialEndLogged = true;
            Debug.Log("RUB_AUTOPLAY tutorial done (TutorialSystem.isTutorialEnd) at " + T() + " events=" + Totals() + "; on to the passage");
        }

        string Totals()
        {
            var line = new StringBuilder();
            for (int i = 0; i < events.Length; i++)
            {
                int n = totals[i] + events[i];
                if (n == 0) continue;
                if (line.Length > 0) line.Append(',');
                line.Append(EventNames[i]).Append(':').Append(n);
            }
            return line.ToString();
        }

        void Tutorial()
        {
            if (lesson >= 0)
            {
                Lesson();
                return;
            }
            if (tutorialDoing == "talk to the master")
            {
                if (masterGap > 0.35f)
                {
                    stick = steer;
                    return;
                }
                // at him: face him along an axis (the game's interact ray is cardinal) and press Triangle
                Vector2 d = masterPoint - (Vector2)playerCenter.position;
                stick = Mathf.Abs(d.x) >= Mathf.Abs(d.y) ? new Vector2(Mathf.Sign(d.x), 0f) : new Vector2(0f, Mathf.Sign(d.y));
                if (now >= nextPage && Tap(Triangle, EvTalk)) nextPage = now + 0.5f;
                return;
            }
            if (tutorialDoing == "walk to the dummy") stick = steer;
        }

        void PageForward()
        {
            if (now >= nextPage && Tap(R, EvSkip)) nextPage = now + 0.8f;
        }

        void Lesson()
        {
            float d;
            Vector2 to = ToTarget(out d);
            if (target == null)
            {
                if (lessonStep == 0 && lesson != 0 && lesson != 3) PageForward();
                return;
            }
            switch (lesson)
            {
                case 0:  // Movement: attacks that hit (5) and dashes during the dummy's attack without a hit (3)
                    var attacking = Get(dummy, "hasAttackedBool") as GameObject;
                    if (attacking != null && attacking.activeSelf)
                    {
                        if (!dummyAttackDodged && CanDash())
                        {
                            dodgeDir = new Vector2(-to.y, to.x) * (rng.NextDouble() < 0.5 ? 1f : -1f);
                            stick = dodgeDir;
                            if (Tap(Cross, EvDodge))
                            {
                                dummyAttackDodged = true;
                                dodgeUntil = now + 0.15f;
                            }
                            return;
                        }
                    }
                    else dummyAttackDodged = false;
                    Fight();
                    break;
                case 1: FocusLesson(d, to); break;
                case 2: DodgeLesson(d, to); break;
                case 3:  // the bottle (D-pad up), then hits until it refills
                    if (lessonStep == 0)
                    {
                        stick = Vector2.zero;
                        if (now >= nextHeal && Tap(Up, EvHeal)) nextHeal = now + 1.5f;
                    }
                    else Fight();
                    break;
                case 4: Fight(); break;
            }
        }

        // Lesson 2: pop-ups 0-3 paged with R; 4: Focus (R held on the dummy) until a mark, then a Critical (L) in reach;
        // 5: 5 marks and 3 criticals on the idle dummy; 6: 3 more marks and criticals while it attacks (a hit while she
        // strikes doesn't count, so dodge what comes, and strike in reach).
        void FocusLesson(float d, Vector2 to)
        {
            if (lessonStep <= 3)
            {
                PageForward();
                return;
            }
            if (lessonStep == 6 && Dodge(to)) return;
            if (targetMarks > 0 && d < critRange - 0.4f && (lessonStep == 4 || targetMarks >= 2 || lessonStep == 6))
            {
                stick = to * 0.75f;
                if (now >= nextCrit && Tap(L, EvCrit)) nextCrit = now + 0.8f;
                return;
            }
            if (targetMarks == 0 || lessonStep >= 5 && targetMarks < 2 && d >= critRange - 0.4f)
            {
                hold[R] = true;
                stick = to;
                if (Time.frameCount % 60 == 0) events[EvAim]++;
                return;
            }
            stick = to;  // marks: walk in
        }

        // Lesson 3: pop-up 0 paged with R; 1: Focus on the dummy until it throws its slow projectile, which stops in
        // front of her and waits: a dash (Cross) through it is the perfect dodge; 2: perfect dodges of its attacks with
        // Focus held (each gives a mark), 3 of each.
        void DodgeLesson(float d, Vector2 to)
        {
            if (lessonStep == 0)
            {
                PageForward();
                return;
            }
            if (lessonStep == 1)
            {
                hold[R] = true;
                if (projectile != null)
                {
                    bool stopped = Equals(Get(projectile, "isStoping"), true);
                    var dash = lmEnableDash == null ? null : lmEnableDash.Get(level) as GameObject;
                    Vector2 toShot = projectile.transform.position - playerCenter.position;
                    stick = toShot.sqrMagnitude > 0.001f ? toShot.normalized : to;
                    if ((stopped || dash != null && dash.activeSelf) && now >= nextPage && Tap(Cross, EvDodge)) nextPage = now + 0.4f;
                    return;
                }
                stick = to;
                return;
            }
            hold[R] = targetMarks < 3;
            if (Dodge(to)) return;
            if (targetMarks >= 3 && d < critRange - 0.4f)
            {
                stick = to * 0.75f;
                if (now >= nextCrit && Tap(L, EvCrit)) nextCrit = now + 0.8f;
                return;
            }
            stick = d > 5f ? to : to * 0.2f;  // aim at it (a short push turns her), closer when it's far
        }

        void Line()
        {
            var line = new StringBuilder("RUB_AUTOPLAY t=");
            line.Append((now - started).ToString("F1")).Append(" phase=").Append(phase).Append(" events=");
            int sum = 0;
            for (int i = 0; i < events.Length; i++)
            {
                if (i > 0) line.Append(',');
                line.Append(EventNames[i]).Append(':').Append(events[i]);
                sum += events[i];
                totals[i] += events[i];
                events[i] = 0;
            }
            int total = 0;
            foreach (int n in totals) total += n;
            line.Append(" n=").Append(sum).Append(" total=").Append(total).Append(" dmg=").Append(damage.ToString("F1"));
            damage = 0f;
            if (player != null)
                line.Append(" player=").Append(playerHP.ToString("F0")).Append('/').Append(playerMax.ToString("F0")).Append(" state=").Append(playerState)
                    .Append(" bottles=").Append(bottles).Append(" pos=").Append(playerCenter.position.x.ToString("F1")).Append(',').Append(playerCenter.position.y.ToString("F1"));
            if (target != null)
            {
                float distance;
                ToTarget(out distance);
                line.Append(" target=").Append(target.GetType().Name).Append('/').Append(targetName.Replace(' ', '_')).Append(" hp=").Append(targetHP.ToString("F1"))
                    .Append(" start=").Append(targetStartHP.ToString("F1")).Append(" dist=").Append(distance.ToString("F1")).Append(" marks=").Append(targetMarks);
                var bodies = Get(target, "bodies") as IList;  // autoplay (3): a body of segments: how many are out, its state
                if (bodies != null)
                {
                    int active = 0;
                    foreach (object o in bodies)
                    {
                        var segment = o as Component;
                        if (segment != null && segment.gameObject.activeInHierarchy) active++;
                    }
                    line.Append(" segs=").Append(active).Append('/').Append(bodies.Count).Append(" tstate=").Append(Get(target, "currentState"))
                        .Append(" at=").Append(targetCenter.name.Replace(' ', '_'));
                }
            }
            else line.Append(" target=none");
            if (boss != null && boss != target) line.Append(" boss=").Append(boss.GetType().Name).Append(" bosshp=").Append(F(enHP.Get(boss), 0f).ToString("F1"));
            if (mode == Mode.Tutorial && tutorialDoing.Length > 0) line.Append(" tutorial=").Append(tutorialDoing.Replace(' ', '_')).Append(lesson >= 0 ? "/step" + lessonStep : "");
            line.Append(" scene=").Append(sceneName);
            Debug.Log(line.ToString());
        }

        // ---- -rub-autoplay monkey: seeded mashing ----
        float monkeySpanEnd;
        Vector2 monkeyDir;
        bool monkeyAim, monkeyBias;

        void Mash(int button, float perSecond, int ev)
        {
            float p = 1f - Mathf.Exp(-perSecond * Mathf.Max(Time.unscaledDeltaTime, 0.001f));
            if (rng.NextDouble() < p) Tap(button, ev);
        }

        void Monkey()
        {
            if (phase == Phase.Explore)  // no fight yet: straight to what starts it (mashing there only wastes the run's minutes)
            {
                stick = steer;
                if (now >= nextDash && Tap(Cross, EvDash)) nextDash = now + 1.2f;
                return;
            }
            if (now >= monkeySpanEnd)
            {
                monkeySpanEnd = now + Range(0.15f, 0.7f);
                double r = rng.NextDouble();
                monkeyBias = r >= 0.1 && r < 0.55;
                float angle = Range(0f, Mathf.PI * 2f);
                monkeyDir = r < 0.1 ? Vector2.zero : new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                monkeyAim = rng.NextDouble() < 0.25;
                events[EvMove]++;
            }
            Vector2 dir = monkeyDir;
            if (monkeyBias)  // toward the fight: the way to the target, or to what starts the fight
            {
                float distance;
                Vector2 toTarget = target != null ? ToTarget(out distance) : Vector2.zero;
                dir = target != null ? (approachSteered ? approach : toTarget) : steer;
                if (dir.sqrMagnitude < 0.01f) dir = monkeyDir;
            }
            stick = dir;
            if (monkeyAim) hold[R] = true;
            Mash(Square, 8f, EvAttack);
            Mash(Cross, 4f, EvDash);
            Mash(L, 2f, EvCrit);
            Mash(Circle, 1f, EvShoot);
            Mash(Triangle, 0.7f, EvSkip);
            Mash(Up, 0.3f, EvHeal);
        }

        // ---- -rub-smoke: the bounds watchdog (LateUpdate: after this frame's moves) ----
        static string smokeFailure;     // from the log callback: an exception or RUB_NRE once armed
        static bool smokeArmed, smokeDone;
        float smokeArmedAt;
        Rect arena;
        string arenaFrom = "";
        readonly Dictionary<int, Vector3> lastPositions = new Dictionary<int, Vector3>();
        readonly List<Component> actors = new List<Component>();
        float nextActorScan;
        static Type[] confinerTypes;

        static void SmokeLog(string message, string stack, LogType type)
        {
            if (!smokeArmed || smokeDone || smokeFailure != null) return;
            if (type == LogType.Exception || message != null && message.Contains("RUB_NRE"))
            {
                string first = stack == null ? "" : stack.Split('\n')[0];
                smokeFailure = "exception " + (message ?? "").Replace('\n', ' ') + " at " + first.Trim();
            }
        }

        void LateUpdate()
        {
            if (!smoke || smokeDone) return;
            try
            {
                SmokeCheck();
            }
            catch (Exception e)
            {
                Debug.Log("RUB_SMOKE check failed: " + e.GetType().Name + " " + e.Message);
            }
        }

        void SmokeCheck()
        {
            if (!smokeArmed)
            {
                if (phase == Phase.Fight && player != null)
                {
                    smokeArmed = true;
                    smokeArmedAt = now;
                    Arena();
                    Debug.Log("RUB_SMOKE armed at " + T() + " scene=" + sceneName + " arena=" + Show(arena) + " from " + arenaFrom + " speed=" + smokeSpeed + " secs=" + smokeSecs);
                }
                else if (now - started > smokeSecs + 150f) SmokeEnd(false, "nofight: no fight started in " + (now - started).ToString("F0") + " s, phase=" + phase + " scene=" + sceneName);
                return;
            }
            if (smokeFailure != null)
            {
                SmokeEnd(false, smokeFailure);
                return;
            }
            if (now - smokeArmedAt >= smokeSecs)
            {
                SmokeEnd(true, "fight " + smokeSecs.ToString("F0") + " s in " + sceneName + ", actors in the arena, no exception; events=" + Totals());
                return;
            }
            if (player == null) return;  // a cutscene hiding her: checked again when she's back
            if (now >= nextActorScan)
            {
                nextActorScan = now + 1f;
                actors.Clear();
                actors.Add(player);
                if (boss != null) actors.Add(boss);
                // the game's own fighters (EnemyManager), not every EnemyCoreBase: Guardian's thrown sword flies off
                object manager = lmEnemyManager == null || level == null ? null : lmEnemyManager.Get(level);
                var list = manager == null || emEnemies == null ? null : emEnemies.Get(manager) as IList;
                if (list != null)
                    foreach (object o in list)
                    {
                        var c = o as Component;
                        if (c != null && !actors.Contains(c)) actors.Add(c);
                    }
            }
            // Real time: the game drives its actors' bodies at velocity x 1/timeScale in its hit-stops (Actor.
            // OnRebindAnimatorVelocity; TimeScaleManager scales fixedDeltaTime alike), so they keep their real-time
            // speed there: a body's velocity says nothing, how far it went in this frame's real time does.
            float dt = Time.unscaledDeltaTime;
            foreach (Component actor in actors)
            {
                if (actor == null || !actor.gameObject.activeInHierarchy)
                {
                    if (actor != null) lastPositions.Remove(actor.GetInstanceID());
                    continue;
                }
                int id = actor.GetInstanceID();
                Vector3 pos = actor.transform.position;
                Vector3 prev;
                bool seen = lastPositions.TryGetValue(id, out prev);
                lastPositions[id] = pos;
                var body = actor.GetComponent<Rigidbody2D>();
                Vector2 vel = body != null ? body.velocity : Vector2.zero;
                float moved = seen ? ((Vector2)(pos - prev)).magnitude : 0f;
                string why = null;
                // enemies teleport by design (Ghost to its puppets, Witch, Guardian): only the arena for them
                float allowed = smokeSpeed * Mathf.Min(dt, 0.25f) + 3f;
                // timing: enemies 4 units more: Ghost's Attack1 waits at player.center + (+-3, +-3) (GhostNode.Attack1.SetReadyPos,
                // walls not looked at), and the player reaches ~2 units past the camera confiner: 4.75 under it, by design
                if (!(actor == player ? arena : Grow(arena, 4f)).Contains((Vector2)pos)) why = "out of the arena";
                // timing: a caught player follows the grabbing boss's catchPoint (BeCatchedAction: MoveToPosition every frame), and
                // Nestling's GrabAttack flips the boss once mid-grab, so the player jumps across it by design, at any frame rate
                else if (actor == player && seen && moved > allowed && !Caught(actor))
                    why = "moved " + moved.ToString("F1") + " in a frame (" + (moved / Mathf.Max(dt, 0.001f)).ToString("F0") + " units/s real, unscaled dt " + dt.ToString("F3") + ", over " + allowed.ToString("F1") + ")";
                if (why == null) continue;
                SmokeEnd(false, why + " " + Describe(actor, pos, seen ? prev : pos, vel));
                return;
            }
        }

        // timing: the player held by a boss's grab (PlayerCore.State.BeCatched)
        static bool Caught(Component actor)
        {
            object state = Get(actor, "state");
            return state != null && state.ToString() == "BeCatched";
        }

        string Describe(Component actor, Vector3 pos, Vector3 prev, Vector2 vel)
        {
            var line = new StringBuilder();
            line.Append(actor == player ? "player " : "").Append(actor.GetType().Name).Append('/').Append(actor.name)
                .Append(" pos=").Append(pos.ToString("F2")).Append(" prev=").Append(prev.ToString("F2")).Append(" vel=").Append(vel.ToString("F1"));
            var animator = Get(actor, "animator") as Animator;
            if (animator == null) animator = actor.GetComponentInChildren<Animator>();
            if (animator != null)
            {
                line.Append(" anim=");
                AnimatorClipInfo[] clips = animator.GetCurrentAnimatorClipInfo(0);
                for (int i = 0; i < clips.Length; i++)
                    if (clips[i].clip != null) line.Append(i > 0 ? "+" : "").Append(clips[i].clip.name).Append('@').Append(clips[i].weight.ToString("F2"));
                AnimatorStateInfo info = animator.GetCurrentAnimatorStateInfo(0);
                line.Append(" stateHash=").Append(info.shortNameHash).Append(" t=").Append(info.normalizedTime.ToString("F2")).Append(" speed=").Append(animator.speed.ToString("F2"))
                    .Append(" rootMotion=").Append(animator.applyRootMotion).Append(" hasRoot=").Append(animator.hasRootMotion).Append(" update=").Append(animator.updateMode);
            }
            object controller = Get(actor, "animatorController");
            object current = controller == null ? null : Get(controller, "currentAnimation");
            if (current != null) line.Append(" gameAnim=").Append(current);
            object state = Get(actor, "state");
            if (state != null) line.Append(" state=").Append(state);
            line.Append(" timeScale=").Append(Time.timeScale.ToString("F3")).Append(" dt=").Append(Time.deltaTime.ToString("F4")).Append(" unscaledDt=").Append(Time.unscaledDeltaTime.ToString("F3"))
                .Append(" fixedDt=").Append(Time.fixedDeltaTime.ToString("F4")).Append(" player=").Append(stateName).Append(" t=").Append((now - smokeArmedAt).ToString("F1"))
                .Append(" scene=").Append(sceneName).Append(" arena=").Append(Show(arena));
            return line.ToString();
        }

        static string Show(Rect r)
        {
            return "(" + r.xMin.ToString("F1") + ".." + r.xMax.ToString("F1") + ", " + r.yMin.ToString("F1") + ".." + r.yMax.ToString("F1") + ")";
        }

        // The arena: the union of the confiners' shapes (a disabled shape's bounds are empty: then its points), plus 4.
        void Arena()
        {
            if (confinerTypes == null)
                confinerTypes = new[] { FindType("Cinemachine.CinemachineConfiner"), FindType("Cinemachine.CinemachineConfiner2D") };
            bool any = false;
            Rect r = new Rect();
            int shapes = 0;
            foreach (Type type in confinerTypes)
            {
                if (type == null) continue;
                foreach (UnityEngine.Object o in Resources.FindObjectsOfTypeAll(type))
                {
                    var c = o as Component;
                    if (c == null || !c.gameObject.scene.IsValid()) continue;  // prefabs and assets
                    var shape = Get(c, "m_BoundingShape2D") as Collider2D;
                    if (shape == null) continue;
                    Rect b;
                    if (!ShapeRect(shape, out b)) continue;
                    r = any ? Union(r, b) : b;
                    any = true;
                    shapes++;
                }
            }
            if (any)
            {
                arenaFrom = shapes + " confiner shape(s)";
                arena = Grow(r, 4f);
                return;
            }
            Vector2 p = player.transform.position;
            r = new Rect(p, Vector2.zero);
            ScanEnemies();
            foreach (UnityEngine.Object o in scanned)
            {
                var c = o as Component;
                if (c != null && c.gameObject.activeInHierarchy) r = Union(r, new Rect(c.transform.position, Vector2.zero));
            }
            arenaFrom = "no confiner: the player and enemies + 40";
            arena = Grow(r, 40f);
        }

        static bool ShapeRect(Collider2D shape, out Rect rect)
        {
            Bounds b = shape.bounds;
            if (b.size.sqrMagnitude > 0.01f)
            {
                rect = new Rect(b.min.x, b.min.y, b.size.x, b.size.y);
                return true;
            }
            var polygon = shape as PolygonCollider2D;
            rect = new Rect();
            if (polygon == null || polygon.pathCount == 0) return false;
            bool first = true;
            for (int i = 0; i < polygon.pathCount; i++)
                foreach (Vector2 point in polygon.GetPath(i))
                {
                    Vector2 w = shape.transform.TransformPoint(point + polygon.offset);
                    rect = first ? new Rect(w, Vector2.zero) : Union(rect, new Rect(w, Vector2.zero));
                    first = false;
                }
            return !first;
        }

        static Rect Union(Rect a, Rect b)
        {
            return Rect.MinMaxRect(Mathf.Min(a.xMin, b.xMin), Mathf.Min(a.yMin, b.yMin), Mathf.Max(a.xMax, b.xMax), Mathf.Max(a.yMax, b.yMax));
        }

        static Rect Grow(Rect r, float margin)
        {
            return Rect.MinMaxRect(r.xMin - margin, r.yMin - margin, r.xMax + margin, r.yMax + margin);
        }

        void SmokeEnd(bool pass, string what)
        {
            smokeDone = true;
            active = false;  // no more presses
            buttons = 0;
            stick = Vector2.zero;
            Debug.Log("RUB_SMOKE " + (pass ? "PASS " : "FAIL ") + what);
            if (!pass)
            {
                var others = new StringBuilder("RUB_SMOKE actors:");
                foreach (Component a in actors)
                    if (a != null && a.gameObject.activeInHierarchy) others.Append(' ').Append(a.GetType().Name).Append(a.transform.position.ToString("F1"));
                Debug.Log(others.ToString());
            }
            FrameStats.Final("smoke");
            Application.Quit();
        }

        // Windows test players built from work/memperf/WProject have an older bot of their own (RubAutoPlay, a virtual
        // InControl device) that also starts on -rub-autoplay: it goes, so only this one plays.
        static Type inputManager;
        static MethodInfo detach;

        static void DetachOldBots()
        {
            try
            {
                if (inputManager == null)
                {
                    inputManager = FindType("InControl.InputManager");
                    if (inputManager == null) return;
                    foreach (MethodInfo m in inputManager.GetMethods(BindingFlags.Public | BindingFlags.Static))
                        if (m.Name == "DetachDevice" && m.GetParameters().Length == 1) detach = m;
                }
                var devices = Member.Find(inputManager, "Devices");
                var list = devices == null ? null : devices.Get(null) as IList;
                if (list == null || detach == null) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    object device = list[i];
                    var name = Member.Find(device.GetType(), "Name");
                    if (name != null && Equals(name.Get(device), "RubAutoPlay"))
                    {
                        detach.Invoke(null, new[] { device });
                        Debug.Log("RUB_AUTOPLAY detached the old WinRepro RubAutoPlay device");
                    }
                }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_AUTOPLAY detach failed: " + e.GetType().Name + " " + e.Message);
            }
        }
    }


    // rubinite-autoplay: frame-time distribution for Diag (its Update gives each frame's wall-clock time). Fixed
    // histograms (0.1 ms bins to 100 ms, 10 ms bins to 2 s, then one bin), nothing allocated per frame. 'over16',
    // 'over33', 'over50' count frames that missed 1, 2, 3 or more vsyncs: longer than 1.25, 2.25 and 3.25 x 16.67 ms
    // (20.8, 37.5, 54.2 ms), the quarter frame absorbing the timer's jitter around 16.7 / 33.3 / 50 ms.
    static class FrameStats
    {
        const int Fine = 1000, Coarse = 190;
        const float Over1 = 20.8f, Over2 = 37.5f, Over3 = 54.2f;

        sealed class Histogram
        {
            readonly int[] bins = new int[Fine + Coarse + 1];
            internal int frames, over1, over2, over3;
            internal double sum;
            internal float worst;
            internal readonly GameSpeed.Window speed = new GameSpeed.Window();  // timing: speed= on RUB_FRAMES

            internal void Add(float ms)
            {
                speed.Add();
                int bin = ms < 100f ? (int)(ms * 10f) : ms < 2000f ? Fine + (int)((ms - 100f) / 10f) : Fine + Coarse;
                if (bin < 0) bin = 0;
                bins[bin]++;
                frames++;
                sum += ms;
                if (ms > worst) worst = ms;
                if (ms > Over1) over1++;
                if (ms > Over2) over2++;
                if (ms > Over3) over3++;
            }

            internal void Clear()
            {
                Array.Clear(bins, 0, bins.Length);
                frames = over1 = over2 = over3 = 0;
                sum = 0;
                worst = 0f;
                speed.Clear();
            }

            // The upper edge of the bin holding the q-th frame (the worst frame for the last bin).
            internal float Percentile(float q)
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

            internal void Append(StringBuilder line)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                line.Append(" p50=").Append(Percentile(0.5f).ToString("F1", inv)).Append(" p95=").Append(Percentile(0.95f).ToString("F1", inv))
                    .Append(" p99=").Append(Percentile(0.99f).ToString("F1", inv)).Append(" over16=").Append(over1).Append(" over33=").Append(over2)
                    .Append(" over50=").Append(over3);
            }
        }

        static readonly Histogram window = new Histogram(), run = new Histogram(), fight = new Histogram();
        static bool hooked, reported;
        static int fightFrames;

        internal static void Add(float ms)
        {
            if (!hooked)
            {
                hooked = true;
                Application.quitting += () => Final("quit");
            }
            window.Add(ms);
            run.Add(ms);
            if (Autoplay.InFight)
            {
                fight.Add(ms);
                fightFrames++;
            }
        }

        // Diag's heartbeat: this window's percentiles and frames over budget, and how many of its frames were fight.
        internal static void Beat(StringBuilder line)
        {
            window.Append(line);
            if (Autoplay.Requested) line.Append(" fightFrames=").Append(fightFrames);
            window.Clear();
            fightFrames = 0;
        }

        // At quit (-rub-quit-after, or Application.quitting): the whole run's and the fight's.
        internal static void Final(string why)
        {
            if (reported) return;
            reported = true;
            Report("run", run, why);
            if (Autoplay.Requested) Report("fight", fight, why);
        }

        static void Report(string what, Histogram h, string why)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var line = new StringBuilder("RUB_FRAMES ").Append(what).Append(" (").Append(why).Append(") frames=").Append(h.frames)
                .Append(" s=").Append((h.sum / 1000.0).ToString("F1", inv));
            if (h.frames > 0)
            {
                line.Append(" fps=").Append((h.frames / (h.sum / 1000.0)).ToString("F1", inv)).Append(" ms=").Append((h.sum / h.frames).ToString("F2", inv));
                h.Append(line);
                line.Append(" worst=").Append(h.worst.ToString("F1", inv))
                    .Append(" over16%=").Append((100.0 * h.over1 / h.frames).ToString("F1", inv))
                    .Append(" over33%=").Append((100.0 * h.over2 / h.frames).ToString("F1", inv));
                h.speed.Append(line);
            }
            Debug.Log(line.ToString());
        }
    }
}

using System;
using System.Collections;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// rubinite-autoplay: a scripted player for repeatable fight load (docs/performance.md, "Fight load"). Part of RubCompat;
// see Compat2018.cs.
//
// -rub-autoplay [fight|walk]  the bot presses the pad: the native device InControl.RubVitaInputDevice (rewriter/Input.cs)
//                         reads its buttons and sticks through Key/LeftStick/RightStick here (rewriter/Autoplay.cs), so
//                         the game sees ordinary presses through InControl and its PlayerActions; nothing in the game's
//                         code changes. The real pad still works on the PS Vita (the bot's presses are added to it).
//   fight (default): in a level, walks or dashes to the boss (LevelManager.boss, else the nearest live enemy of
//                         EnemyManager, else LevelManager.bossAppearPoint until one shows), attack combos (Square),
//                         dodges every 2-4 s (Cross; across, away, or through the boss), aims (R held, stick on the
//                         boss) and shoots (Circle), critical strike (L) after aiming, heals (D-pad up) under 55 % HP,
//                         and moves around the arena. The game has no jump. Cutscenes and dialogue: Cross and Square
//                         pressed every 0.7 s while the game is in cutscene mode or the player can't move.
//   walk: the player walks left and right (2.5 s each way, a little up or down every other leg), for the hub.
// -rub-autoplay-seed <n>  the schedule's seed (default 1): same seed, same sequence of decisions.
// -rub-god                so a long run stays in the fight (checked 10 times a second, by reflection): the level's own
//                         'can die' switch is off (LevelManager.enableDead's GameObject, which the game turns off in
//                         its tutorial: no death by HP, poison water or fire; fire's direct hits, which need it, don't
//                         land, the burning debuff still does), the player's HP
//                         goes back to full when it falls under 45 % (PlayerCore.HP), and the boss's back to 40 % of
//                         its fight-start HP when under 20 % (EnemyCoreBase.HP: the bot can kill Beast in ~110 s).
//                         Nothing else changes (hits, knockback, hurt animations, fire, the boss's phases all happen).
//                         Each refill is counted in the RUB_AUTOPLAY lines (god, bossfloor).
// Lines: 'RUB_AUTOPLAY' at start, at each phase change (wait, cutscene, explore, fight, walk), and every 5 s with the
// events since the last line, player HP/max/state/position, the target's type, name, HP and distance.
// FrameStats (below, called from Diag): frame-time percentiles and frames over budget for each heartbeat, and run and
// fight totals ('RUB_FRAMES') at quit; 'fight' frames are those while the bot is fighting a live target (with walk,
// while it walks).
namespace RubCompat
{
    public class Autoplay : MonoBehaviour
    {
        // Unity's PS Vita buttons as the native device reads them (KeyCode.JoystickButton0 + n).
        const int Cross = 0, Circle = 1, Square = 2, L = 4, R = 5, Up = 8;
        const int JoystickButton0 = 330;
        static readonly string[] EventNames = { "attack", "dash", "dodge", "aim", "shoot", "crit", "heal", "move", "skip", "god", "bossfloor" };
        const int EvAttack = 0, EvDash = 1, EvDodge = 2, EvAim = 3, EvShoot = 4, EvCrit = 5, EvHeal = 6, EvMove = 7, EvSkip = 8, EvGod = 9, EvBossFloor = 10;

        // -rub-autoplay given: the native device on any player (compat/Input.cs; InControl can set up before Install).
        static int requested = -1;

        internal static bool Requested
        {
            get
            {
                if (requested < 0) requested = RubFlags.Has(ProbeFiles.Args, "-rub-autoplay") ? 1 : 0;
                return requested == 1;
            }
        }

        internal static bool InFight;    // fighting a live target now (FrameStats' fight frames)
        static bool active, walkMode, god;
        static int buttons;              // the bot's buttons this frame, bit n = JoystickButton0 + n
        static Vector2 stick;
        static Autoplay bot;

        internal static void Install()
        {
            string[] args = ProbeFiles.Args;
            if (!Requested) return;
            string pattern = RubFlags.Optional(args, "-rub-autoplay") ?? "fight";
            walkMode = pattern == "walk";
            god = RubFlags.Has(args, "-rub-god");
            int seed = RubFlags.Int(args, "-rub-autoplay-seed", 1);
            active = true;
            var go = new GameObject("RubAutoplay");
            DontDestroyOnLoad(go);
            bot = go.AddComponent<Autoplay>();
            bot.rng = new System.Random(seed);
            Debug.Log("RUB_AUTOPLAY start pattern=" + (walkMode ? "walk" : "fight") + " seed=" + seed + " god=" + (god ? 1 : 0) +
                      (pattern != "fight" && pattern != "walk" ? " (unknown pattern '" + pattern + "': fight)" : ""));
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

        static bool typesFound;
        static Member gpInstance, gpPlayer, gpLevel, gpCutScene, gpMovement;
        static Member lmBoss, lmEnemyManager, lmAppear, lmEnableDead, emEnemies;
        static Member plHP, plAttr, plState, plBottles, attrMaxHP;
        static Member enHP, enDead;
        static readonly System.Collections.Generic.Dictionary<Type, Member> centers = new System.Collections.Generic.Dictionary<Type, Member>();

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
            lmBoss = Member.Find(level, "boss");
            lmEnemyManager = Member.Find(level, "enemyManager");
            lmAppear = Member.Find(level, "bossAppearPoint");
            lmEnableDead = Member.Find(level, "enableDead");
            emEnemies = Member.Find(enemies, "enemies");
            plHP = Member.Find(player, "HP");
            plAttr = Member.Find(player, "Attr");
            plState = Member.Find(player, "state");
            plBottles = Member.Find(player, "HPBottleCount");
            attrMaxHP = Member.Find(attr, "maxHP");
            enHP = Member.Find(enemy, "HP");
            enDead = Member.Find(enemy, "isDead");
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

        // ---- the bot ----

        enum Phase { Wait, Cutscene, Explore, Fight, Walk }
        enum Move { Combo, Dodge, Aim, Reposition, Critical }

        System.Random rng;
        Phase phase = Phase.Wait;
        float now, started, nextRead, nextLine = 5f, nextDetach, phaseSince;
        readonly int[] events = new int[EventNames.Length];
        readonly int[] totals = new int[EventNames.Length];
        readonly int[] tapFrames = new int[12], coolFrames = new int[12];
        readonly float[] tapUntil = new float[12];
        readonly bool[] hold = new bool[12];

        // read at 10 Hz
        Component player, target;
        Transform playerCenter, targetCenter, appearPoint, bossPlace;
        float playerHP, playerMax = 1f, targetHP, targetStartHP = -1f;
        int bottles;
        object playerState;
        bool cutscene, canMove, levelNoPlayer;
        string targetName = "none";

        // the schedule
        Move move;
        float approachMin = float.MaxValue, approachAt;
        float moveEnd, nextDodge, nextHeal, nextDash, nextSkip, nextAttackTap, dodgeUntil;
        Vector2 moveDir, dodgeDir;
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
            Phase next = player == null ? (levelNoPlayer ? Phase.Cutscene : Phase.Wait) : cutscene || !canMove ? Phase.Cutscene : walkMode ? Phase.Walk : target != null ? Phase.Fight : Phase.Explore;
            if (next != phase)
            {
                Debug.Log("RUB_AUTOPLAY phase " + phase + " -> " + next + " at " + (now - started).ToString("F1") + " s scene=" + SceneManager.GetActiveScene().name +
                          (next == Phase.Fight ? " target=" + targetName + " hp=" + targetHP.ToString("F0") : ""));
                phase = next;
                phaseSince = now;
                moveEnd = 0f;
                nextDodge = now + Range(2f, 4f);
            }
            InFight = phase == Phase.Fight || phase == Phase.Walk;  // walk: the walking frames count as the 'fight' total
            switch (phase)
            {
                case Phase.Cutscene:
                    if (now >= nextSkip && now - phaseSince > 1f)
                    {
                        nextSkip = now + 0.7f;
                        Tap(events[EvSkip] % 2 == 0 ? Cross : Square, EvSkip);
                    }
                    break;
                case Phase.Explore: Explore(); break;
                case Phase.Fight: Fight(); break;
                case Phase.Walk: Walk(); break;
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

        void Read()
        {
            if (!typesFound) FindTypes();
            player = null;
            target = null;
            levelNoPlayer = false;
            try
            {
                object gamePlay = gpInstance == null ? null : gpInstance.Get(null);
                var unityGamePlay = gamePlay as UnityEngine.Object;
                if (gamePlay == null || unityGamePlay == null) return;
                player = gpPlayer.Get(gamePlay) as Component;
                object level = gpLevel.Get(gamePlay);
                if (player == null || !player.gameObject.activeInHierarchy || level as UnityEngine.Object == null)
                {
                    // a level whose cutscene has the player hidden: pressed through like any cutscene
                    levelNoPlayer = player != null && level as UnityEngine.Object != null && Equals(gpCutScene == null ? null : gpCutScene.Get(gamePlay), true);
                    player = null;
                    return;
                }
                levelNoPlayer = false;
                playerCenter = Center(player);
                playerHP = F(plHP.Get(player), 0f);
                object attr = plAttr == null ? null : plAttr.Get(player);
                playerMax = attr == null || attrMaxHP == null ? Mathf.Max(playerMax, playerHP) : Mathf.Max(1f, F(attrMaxHP.Get(attr), 1f));
                playerState = plState == null ? null : plState.Get(player);
                bottles = plBottles == null ? 0 : (int)F(plBottles.Get(player), 0f);
                cutscene = gpCutScene != null && Equals(gpCutScene.Get(gamePlay), true);
                canMove = gpMovement == null || Equals(gpMovement.Get(gamePlay), true);
                bool dead = playerState != null && playerState.ToString() == "Dead";
                if (dead) canMove = false;
                if (god && !dead && playerHP < 0.45f * playerMax && playerHP > 0f)
                {
                    plHP.Set(player, playerMax);
                    events[EvGod]++;
                    playerHP = playerMax;
                }
                if (god && dead && phase != Phase.Cutscene)
                    Debug.Log("RUB_AUTOPLAY god: the player died anyway (one hit over the 45 % floor, or a kill that skips HP) at " + (now - started).ToString("F1") + " s");
                if (god && lmEnableDead != null)
                {
                    var canDie = lmEnableDead.Get(level) as GameObject;
                    if (canDie != null && canDie.activeSelf)
                    {
                        canDie.SetActive(false);
                        Debug.Log("RUB_AUTOPLAY god: LevelManager.enableDead off in " + SceneManager.GetActiveScene().name);
                    }
                }
                var appear = lmAppear == null ? null : lmAppear.Get(level) as Transform;
                appearPoint = appear;
                target = PickTarget(level);
                var bossObject = lmBoss == null ? null : lmBoss.Get(level) as Component;
                bossPlace = bossObject == null ? null : bossObject.transform;
                if (target == null && now >= nextExploreLog) LogNoTarget(level);
                if (target == null && !walkMode && !cutscene && canMove) Steer();
                if (target != null)
                {
                    targetCenter = Center(target);
                    float hp = F(enHP.Get(target), 0f);
                    int id = target.GetInstanceID();
                    if (!startHPs.TryGetValue(id, out targetStartHP))
                    {
                        targetStartHP = hp;
                        startHPs[id] = hp;
                    }
                    if (god && target == bossObject && hp < 0.2f * targetStartHP && hp > 0f)  // the level's boss only, not its adds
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
                    // A target the bot hits for 8 s without any damage (PlagueRoot's core, a boss's untouchable phase):
                    // another one, by distance, for 15 s (120 s if it never took any).
                    if (rangeTime > 8f)
                    {
                        float away = damaged.ContainsKey(id) ? 15f : 120f;
                        blacklist[id] = now + away;
                        rangeTime = 0f;
                        Debug.Log("RUB_AUTOPLAY target " + target.GetType().Name + "/" + target.name + " took no damage in 8 s in reach: another for " + away + " s");
                    }
                    targetHP = hp;
                    targetName = target.name;
                }
            }
            catch (Exception e)
            {
                player = null;
                Debug.Log("RUB_AUTOPLAY read failed: " + e.GetType().Name + " " + e.Message);
            }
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
        readonly System.Collections.Generic.List<Collider2D> sensors = new System.Collections.Generic.List<Collider2D>();

        void LogNoTarget(object level)
        {
            nextExploreLog = now + 10f;
            var boss = lmBoss == null ? null : lmBoss.Get(level) as Component;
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

        // The target: the level's boss; else (dead, inactive, or no damage lately) the nearest live enemy of the
        // EnemyManager; else of every active EnemyCoreBase in the scenes (scanned at most every 2 s); else the boss.
        readonly System.Collections.Generic.Dictionary<int, float> blacklist = new System.Collections.Generic.Dictionary<int, float>();
        readonly System.Collections.Generic.Dictionary<int, float> startHPs = new System.Collections.Generic.Dictionary<int, float>();
        readonly System.Collections.Generic.Dictionary<int, bool> damaged = new System.Collections.Generic.Dictionary<int, bool>();
        UnityEngine.Object[] scanned = new UnityEngine.Object[0];
        float nextScan, lastTargetHP, lastDamageAt, rangeTime, damage;
        Component lastTarget;
        static Type enemyType;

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
            var boss = lmBoss == null ? null : lmBoss.Get(level) as Component;
            if (Usable(boss)) return boss;
            object manager = lmEnemyManager == null ? null : lmEnemyManager.Get(level);
            var list = manager == null || emEnemies == null ? null : emEnemies.Get(manager) as IList;
            float bestDistance = float.MaxValue;
            Component best = list == null ? null : Nearest(list, null, ref bestDistance);
            if (best != null) return best;
            if (Alive(boss) || now - phaseSince > 5f || phase == Phase.Fight)
            {
                if (now >= nextScan)
                {
                    nextScan = now + 2f;
                    if (enemyType == null) enemyType = FindType("EnemyCoreBase");
                    if (enemyType != null) scanned = FindObjectsOfType(enemyType);
                }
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
        float lastProgress, wanderUntil;
        int side = 1;
        string goalName = "";

        bool ExploreGoal(out Vector2 goal)
        {
            Vector2 at = player.transform.position;
            for (int i = 0; i < sensors.Count; i++)
            {
                Collider2D c = sensors[i];
                if (c == null || !c.isActiveAndEnabled) continue;
                if (c.OverlapPoint(at) || c.bounds.Contains(new Vector3(at.x, at.y, c.bounds.center.z))) continue;  // inside: next
                goal = c.bounds.center;
                SetGoal("sensor " + c.transform.parent.name + "/" + c.name);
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

        void SetGoal(string name)
        {
            if (name == goalName) return;
            goalName = name;
            Debug.Log("RUB_AUTOPLAY explore goal " + name + " at " + (now - started).ToString("F1") + " s, player " + player.transform.position.ToString("F1"));
        }

        bool Free(Vector2 from, Vector2 dir)
        {
            int n = Physics2D.RaycastNonAlloc(from, dir, hits, 1.2f);
            for (int i = 0; i < n; i++)
            {
                Collider2D c = hits[i].collider;
                if (c == null || c.isTrigger || c.transform.IsChildOf(player.transform)) continue;
                if (c.attachedRigidbody != null && c.attachedRigidbody.transform.IsChildOf(player.transform)) continue;
                return false;
            }
            return true;
        }

        // At 10 Hz from Read: the steering direction.
        void Steer()
        {
            Vector2 at = player.transform.position;
            Vector2 goal;
            if (!ExploreGoal(out goal))
            {
                float t = now - phaseSince;
                steer = new Vector2(Mathf.Repeat(t, 6f) < 3f ? 1f : -1f, Mathf.Repeat(t, 12f) < 6f ? 0.3f : -0.3f).normalized;
                return;
            }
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
            for (int k = 0; k <= 8; k++)
            {
                foreach (int sign in new[] { side, -side })
                {
                    float angle = sign * k * 22.5f * Mathf.Deg2Rad;
                    var dir = new Vector2(desired.x * Mathf.Cos(angle) - desired.y * Mathf.Sin(angle), desired.x * Mathf.Sin(angle) + desired.y * Mathf.Cos(angle));
                    if (!Free(at, dir)) continue;
                    if (k > 0) side = sign;  // keep following the wall this way
                    steer = dir;
                    return;
                }
            }
            steer = -desired;
        }

        void Explore()
        {
            stick = steer;
        }

        void Walk()
        {
            float t = now - phaseSince;
            int leg = (int)(t / 2.5f);
            float y = leg % 2 == 1 ? (leg % 4 == 1 ? 0.4f : -0.4f) : 0f;
            stick = new Vector2(leg % 2 == 0 ? 1f : -1f, y).normalized;
            if (Mathf.Repeat(t, 2.5f) < Time.unscaledDeltaTime) events[EvMove]++;
        }

        void Fight()
        {
            float distance;
            Vector2 toTarget = ToTarget(out distance);
            // Heal first when low (the game gates it on bottles; a -rub-scene new game may have none).
            if (playerHP < 0.55f * playerMax && bottles > 0 && now >= nextHeal)
            {
                if (Tap(Up, EvHeal)) nextHeal = now + 6f;
                return;
            }
            // A dodge every 2-4 s whatever the move: across the boss's line, away, or through it (the stick held that
            // way from just before the press to 0.2 s after it).
            if (now < dodgeUntil)
            {
                stick = dodgeDir;
                if (!dodgeTapped && now >= dodgeUntil - 0.2f && Tap(Cross, EvDodge)) dodgeTapped = true;
                return;
            }
            if (now >= nextDodge && move != Move.Aim)
            {
                double r = rng.NextDouble();
                Vector2 side = new Vector2(-toTarget.y, toTarget.x) * (rng.NextDouble() < 0.5 ? 1f : -1f);
                dodgeDir = r < 0.5 ? side : r < 0.75 ? -toTarget : toTarget;
                dodgeUntil = now + 0.3f;
                dodgeTapped = false;
                nextDodge = now + Range(2f, 4f);
                stick = dodgeDir;
                return;
            }
            if (now >= moveEnd) NextMove(distance);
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
                        stick = toTarget;
                        if (distance > 6f && now >= nextDash && Tap(Cross, EvDash)) nextDash = now + 1.2f;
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
            if (previous == Move.Aim) move = Move.Critical;  // the marks aiming gave, spent
            else if (r < 0.55) move = Move.Combo;
            else if (r < 0.72) move = Move.Aim;
            else if (r < 0.88) move = Move.Reposition;
            else move = Move.Critical;
            switch (move)
            {
                case Move.Combo:
                    moveEnd = now + Range(1.2f, 2.6f);
                    approachMin = float.MaxValue;
                    approachAt = now;
                    comboTaps = 3 + rng.Next(3);
                    break;
                case Move.Aim:
                    moveEnd = now + Range(0.9f, 1.6f);
                    aimShot = false;
                    events[EvAim]++;
                    break;
                case Move.Reposition:
                    float angle = Range(0f, Mathf.PI * 2f);
                    moveDir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                    moveEnd = now + Range(0.6f, 1.4f);
                    events[EvMove]++;
                    break;
                case Move.Critical:
                    moveEnd = now + 0.4f;
                    critTapped = false;
                    break;
            }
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
                    .Append(" start=").Append(targetStartHP.ToString("F1")).Append(" dist=").Append(distance.ToString("F1"));
            }
            else line.Append(" target=none");
            line.Append(" scene=").Append(SceneManager.GetActiveScene().name);
            Debug.Log(line.ToString());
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

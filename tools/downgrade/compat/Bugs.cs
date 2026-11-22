// rubinite-bugs: fixes and probes for the Vita3K playtest bugs (work/HANDOFF.md 'bugs:' lines).
//   -rub-root-motion on|off   (default on) RootMotion below: the clips' root curves move the characters again.
//   -rub-root-motion-file <path>  test builds: the root curve table from a file (else Resources RubBugs/RootMotion).
//   -rub-timeline-root on|off (default on) TimelineRoot below: the timelines' root offsets (cutscene walks end where
//                     Unity 6 puts them); -rub-timeline-root-log for RUB_TLROOT lines of what it writes.
//   -rub-ripple-grab off|game (PS Vita default off) RippleGrab below: PlagueRoot's grab-distortion ripples ([G] black blob).
//   -rub-ui-select on|off     (default on) SelectionResync below: a menu's first selection shows as selected.
//   -rub-ps-sort on|off       (default on) ParticleSortModes below: particle renderers sorted by Unity 6's Depth mode
//                     (unknown to 2018.2: the Ghost console crash) sort by Distance.
//   -rub-bugs-probe   RUB_BUGS lines: the player's and the training dummies' root motion (Animator.velocity,
//                     deltaPosition, hasRootMotion, Actor.velocity, Rigidbody2D.velocity) every frame while the player
//                     dashes or a DimonCore swings, and a census of the Animators that have an OnAnimatorMove script.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace RubCompat
{
    // Root motion as Unity 6 gives it to the game. Its clips move a character by animating the Animator's own position
    // (path "", m_HasGenericRootTransform); Unity 6 turns that into Animator.velocity and calls OnAnimatorMove, where
    // AnimationMotionRebind hands it to Actor (the player's dash, the attack lunges, the bosses' charges and the tutorial
    // dummy's swing all move that way). None of the game's Animators has an Avatar, and Unity 2018.2 gives such an
    // Animator no root motion: hasRootMotion false, velocity zero, OnAnimatorMove never called, the root curve not
    // applied at all. Here the root curves (tools/downgrade/bug_rules.py writes them to Resources RubBugs/RootMotion)
    // are evaluated against the Animator's state: the rewriter (rewriter/Bugs.cs) routes the game's Animator.velocity
    // reads to Velocity and gives AnimationMotionRebind a LateUpdate that calls its OnAnimatorMove when Unity won't
    // (LateUpdate runs right after the animators, where Unity calls OnAnimatorMove).
    public static class RootMotion
    {
        internal class Curve
        {
            internal float start, stop;
            internal float[] time;
            internal Vector3[] value, inSlope, outSlope;

            internal bool moves;

            internal Vector3 At(float t)
            {
                int n = time.Length;
                if (t <= time[0]) return value[0];
                if (t >= time[n - 1]) return value[n - 1];
                int i = 0;
                while (i < n - 2 && t >= time[i + 1]) i++;
                float dt = time[i + 1] - time[i];
                if (dt <= 0f) return value[i + 1];
                float s = (t - time[i]) / dt, s2 = s * s, s3 = s2 * s;
                float h00 = 2f * s3 - 3f * s2 + 1f, h10 = s3 - 2f * s2 + s, h01 = -2f * s3 + 3f * s2, h11 = s3 - s2;
                return new Vector3(Axis(0, i, dt, h00, h10, h01, h11), Axis(1, i, dt, h00, h10, h01, h11), Axis(2, i, dt, h00, h10, h01, h11));
            }

            float Axis(int a, int i, float dt, float h00, float h10, float h01, float h11)
            {
                float m0 = outSlope[i][a], m1 = inSlope[i + 1][a];
                if (float.IsInfinity(m0) || float.IsInfinity(m1)) return value[i][a];  // a stepped key
                return h00 * value[i][a] + h10 * m0 * dt + h01 * value[i + 1][a] + h11 * m1 * dt;
            }
        }

        class Track
        {
            internal int frame = -10, hash, nextHash;
            internal float nt, nextNt;
            internal Vector3 velocity;
        }

        static bool on = true;
        static string file;
        static Dictionary<string, List<string>> byName;
        static readonly Dictionary<int, Curve> byClip = new Dictionary<int, Curve>();
        static readonly Dictionary<int, Track> tracks = new Dictionary<int, Track>();
        static readonly List<AnimatorClipInfo> infos = new List<AnimatorClipInfo>();
        static int logged, fastLogged;
        static float logOver = -1f;

        internal static void Configure(string[] args)
        {
            on = RubFlags.Value(args, "-rub-root-motion", "on", "on") == "on";
            file = RubFlags.Value(args, "-rub-root-motion-file");
            logOver = RubFlags.Number(args, "-rub-rm-log", -1f);
            realUnits = RubFlags.Value(args, "-rub-rm-units", "real", "real") == "real";
            // timing: with real units the rescale has nothing to undo (and would cut a right velocity to 2 %)
            physicsFix = RubFlags.Value(args, "-rub-rm-physics", realUnits ? "off" : "on", realUnits ? "off" : "on") == "on";
            avatarMode = RubFlags.Value(args, "-rub-rm-avatar");
            frictionCap = RubFlags.Value(args, "-rub-friction-cap", "on", "on") == "on";
            Debug.Log("RUB_ROOTMOTION " + (on ? "on" : "off") + " units " + (realUnits ? "real" : "game") + " physics-step rescale " + (physicsFix ? "on" : "off") +
                      " friction cap " + (frictionCap ? "on" : "off") + (file != null ? " (table from " + file + ")" : "") + (logOver >= 0f ? " log over " + logOver : ""));
            RootMotionWatch.Install(args);
        }

        internal static string RubPath(Transform t)
        {
            string p = t.name;
            for (Transform u = t.parent; u != null; u = u.parent) p = u.name + "/" + p;
            return p;
        }

        // The table's lines by clip name, each parsed when an Animator first plays that clip (the whole table is 280 KB).
        static void Load()
        {
            byName = new Dictionary<string, List<string>>();
            string text = null;
            try
            {
                if (file != null) text = System.IO.File.ReadAllText(file);
                else
                {
                    var asset = Resources.Load<TextAsset>("RubBugs/RootMotion");
                    if (asset != null) text = asset.text;
                }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_ROOTMOTION table not read: " + e.Message);
            }
            if (text == null)
            {
                Debug.Log("RUB_ROOTMOTION no table (Resources RubBugs/RootMotion): no root motion");
                return;
            }
            foreach (string line in text.Split('\n'))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                string name = line.Substring(0, tab);
                List<string> list;
                if (!byName.TryGetValue(name, out list)) byName[name] = list = new List<string>();
                list.Add(line.TrimEnd('\r'));
            }
            Debug.Log("RUB_ROOTMOTION " + byName.Count + " clip names with root curves");
        }

        static Curve Parse(string line)
        {
            string[] parts = line.Split('\t');
            var c = new Curve { start = F(parts[1]), stop = F(parts[2]) };
            int n = parts.Length - 3;
            c.time = new float[n];
            c.value = new Vector3[n];
            c.inSlope = new Vector3[n];
            c.outSlope = new Vector3[n];
            for (int k = 0; k < n; k++)
            {
                string[] w = parts[3 + k].Split(' ');
                c.time[k] = F(w[0]);
                c.value[k] = new Vector3(F(w[1]), F(w[2]), F(w[3]));
                c.inSlope[k] = new Vector3(F(w[4]), F(w[5]), F(w[6]));
                c.outSlope[k] = new Vector3(F(w[7]), F(w[8]), F(w[9]));
                if (k > 0 && (c.value[k] - c.value[0]).sqrMagnitude > 1e-8f) c.moves = true;
            }
            return c;
        }

        static float F(string w)
        {
            if (w == "inf") return float.PositiveInfinity;
            if (w == "-inf") return float.NegativeInfinity;
            return float.Parse(w, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        // The clip's root curve: by name, and by length where names repeat (equal curves where name and length agree).
        internal static Curve Of(AnimationClip clip)
        {
            if (clip == null) return null;
            int id = clip.GetInstanceID();
            Curve c;
            if (byClip.TryGetValue(id, out c)) return c;
            if (byName == null) Load();
            List<string> lines;
            string first = null;
            if (byName.TryGetValue(clip.name, out lines))
                foreach (string line in lines)
                {
                    Curve k = Parse(line);
                    if (Mathf.Abs((k.stop - k.start) - clip.length) < 0.002f)
                    {
                        if (c == null) { c = k; first = line.Substring(line.IndexOf('	')); }
                        else if (line.Substring(line.IndexOf('	')) != first) ambiguous.Add(id);  // same name and length, another curve
                    }
                }
            byClip[id] = c;
            return c;
        }

        static readonly HashSet<int> ambiguous = new HashSet<int>();

        // Whether Of(clip) may be another clip's curve (a few recorded clips share name and length).
        internal static bool Ambiguous(AnimationClip clip)
        {
            return clip != null && ambiguous.Contains(clip.GetInstanceID());
        }

        // The root position at a state's normalized time: looping states add a cycle's motion per loop.
        internal static Vector3 Position(Curve c, float nt, bool loop)
        {
            float length = c.stop - c.start;
            if (!loop) return c.At(c.start + Mathf.Clamp01(nt) * length);
            float cycles = Mathf.Floor(nt);
            return (c.At(c.stop) - c.At(c.start)) * cycles + c.At(c.start + (nt - cycles) * length);
        }

        static Vector3 Delta(Animator animator, AnimatorStateInfo state, bool next, float fromNt)
        {
            infos.Clear();
            if (next) animator.GetNextAnimatorClipInfo(0, infos);
            else animator.GetCurrentAnimatorClipInfo(0, infos);
            Vector3 delta = Vector3.zero;
            for (int i = 0; i < infos.Count; i++)
            {
                Curve c = Of(infos[i].clip);
                if (c == null || infos[i].weight <= 0f) continue;
                delta += (Position(c, state.normalizedTime, state.loop) - Position(c, fromNt, state.loop)) * infos[i].weight;
            }
            return delta;
        }

        static Vector3 Compute(Animator animator)
        {
            int id = animator.GetInstanceID();
            Track track;
            if (!tracks.TryGetValue(id, out track)) tracks[id] = track = new Track();
            if (track.frame == Time.frameCount) return track.velocity;
            AnimatorStateInfo current = animator.GetCurrentAnimatorStateInfo(0);
            bool fresh = track.frame < Time.frameCount - 1;  // not followed last frame: start from here
            bool transition = animator.IsInTransition(0);
            AnimatorStateInfo next = transition ? animator.GetNextAnimatorStateInfo(0) : default(AnimatorStateInfo);
            Vector3 delta = Vector3.zero;
            int prevHash = track.hash;
            float prevNt = track.nt;
            if (!fresh)
            {
                // A state goes on from where it was last frame (as the current or the next one); one that just began
                // (or restarted: Play from 0) moves from its start.
                float from = current.fullPathHash == track.hash && current.normalizedTime >= track.nt ? track.nt
                    : current.fullPathHash == track.nextHash && current.normalizedTime >= track.nextNt ? track.nextNt : 0f;
                delta += Delta(animator, current, false, from);
                if (transition)
                {
                    float nextFrom = next.fullPathHash == track.nextHash && next.normalizedTime >= track.nextNt ? track.nextNt : 0f;
                    delta += Delta(animator, next, true, nextFrom);
                }
            }
            track.frame = Time.frameCount;
            track.hash = current.fullPathHash;
            track.nt = current.normalizedTime;
            track.nextHash = transition ? next.fullPathHash : 0;
            track.nextNt = transition ? next.normalizedTime : 0f;
            // Unity's root motion is in the Animator's own space (its scale flips it with the sprite) and per second.
            float dt = animator.updateMode == AnimatorUpdateMode.UnscaledTime ? Time.unscaledDeltaTime
                : animator.updateMode == AnimatorUpdateMode.AnimatePhysics ? Time.fixedDeltaTime : Time.deltaTime;
            track.velocity = dt > 0f ? animator.transform.TransformVector(delta) / dt : Vector3.zero;
            if (track.velocity != Vector3.zero && logged < 3)
            {
                logged++;
                Debug.Log("RUB_ROOTMOTION " + animator.name + " moves " + track.velocity.ToString("F2") + " a second (frame " + Time.frameCount + ")");
            }
            if (logOver >= 0f && track.velocity.magnitude > logOver && fastLogged < 400)
            {
                fastLogged++;
                infos.Clear();
                animator.GetCurrentAnimatorClipInfo(0, infos);
                string clips = "";
                for (int i = 0; i < infos.Count; i++) clips += (infos[i].clip != null ? infos[i].clip.name : "null") + "*" + infos[i].weight.ToString("F2") + (Of(infos[i].clip) == null ? "(no curve)" : "") + ",";
                Debug.Log("RUB_RMFAST f" + Time.frameCount + " " + RubPath(animator.transform) + " v=" + track.velocity.ToString("F1") + " d=" + delta.ToString("F3") +
                          " dt=" + dt.ToString("F4") + " ts=" + Time.timeScale.ToString("F3") + " fdt=" + Time.fixedDeltaTime.ToString("F4") + " speed=" + animator.speed.ToString("F2") +
                          " prev=" + prevHash + "@" + prevNt.ToString("F3") + " cur=" + current.fullPathHash + " nt=" + current.normalizedTime.ToString("F3") + " len=" + current.length.ToString("F2") + " trans=" + transition +
                          (transition ? " next=" + next.fullPathHash + " nnt=" + next.normalizedTime.ToString("F3") : "") + " clips=" + clips +
                          " scale=" + animator.transform.lossyScale.ToString("F2"));
            }
            return track.velocity;
        }

        // timing (2026-11-22): the emulated velocity's units. Actor.OnRebindAnimatorVelocity multiplies Animator.velocity by
        // 1 / Time.timeScale (999.99994 at 0): the game expects a velocity that shrinks with the time scale, per real second,
        // and turns it back into the clip's speed in game time, which the physics (fixedDeltaTime 0.016 x timeScale, from
        // TimeScaleManager) moves the body by. Compute gives the clip's speed in game time already (delta / Time.deltaTime),
        // so Actor's factor made it 50 times the clip's speed in a hit's 0.02 slow motion, and the bodies kept it:
        //   - Actor.velocity is only written while actor.enable, and BasicEnemyCore.Update runs the tree (Attack01's Enter:
        //     enable = true) and then RigidbodyTopdown.Process (body velocity = ... + actor.velocity) before LateUpdate's
        //     OnRebindAnimatorVelocity: an attack's first frame moves the body by the velocity of the actor's last enabled
        //     frame, x 50 when that was in a slow motion (autoplay (2) 01:33: bosses at 1300-11000 u/s on the first frame of
        //     Attack01 at timeScale 1; the player at a Dash's start, after an Attack);
        //   - a slow motion that ends between the velocity's write and the physics step (bugs (4)'s throws).
        // bugs (4)'s physics-step rescale (RootMotionPhysics) undid the second case only, and made the first worse: it took the
        // time scale of Actor's last call, not of the velocity Actor kept. With "real" (the default) the velocity is the clip's
        // per real second (x Time.timeScale, the scale Actor divides by in the same frame), so Actor's result is always the
        // clip's speed in game time, whatever frame it is used in; the rescale is then off (-rub-rm-physics on to force it).
        // UnscaledTime Animators advance by real time already: left as they are.
        //   -rub-rm-units real|game   real (default) | game: bugs (4)'s, with -rub-rm-physics on by default
        static bool realUnits = true;

        // Animator.velocity as the game reads it (rewriter/Bugs.cs routes every read here).
        public static Vector3 Velocity(Animator animator)
        {
            if (animator == null) return Vector3.zero;
            if (!on || animator.hasRootMotion)
            {
                if (avatarMode != null && on && compared < 600 && Time.frameCount % 3 == 0)
                {
                    // the native velocity beside this file's emulation of it, for the same frame
                    Vector3 native = animator.velocity, ours = Compute(animator);
                    if (native.sqrMagnitude > 0.01f || ours.sqrMagnitude > 0.01f)
                    {
                        compared++;
                        infos.Clear();
                        animator.GetCurrentAnimatorClipInfo(0, infos);
                        Debug.Log("RUB_RMAVATAR cmp f" + Time.frameCount + " " + RubPath(animator.transform) + " native=" + native.ToString("F2") + " ours=" + ours.ToString("F2") +
                                  " clip=" + (infos.Count > 0 && infos[0].clip != null ? infos[0].clip.name : "-") + " nt=" + animator.GetCurrentAnimatorStateInfo(0).normalizedTime.ToString("F2") +
                                  " ts=" + Time.timeScale.ToString("F2") + " dt=" + Time.deltaTime.ToString("F3"));
                    }
                }
                return animator.velocity;
            }
            Vector3 v = Compute(animator);
            if (realUnits && animator.updateMode != AnimatorUpdateMode.UnscaledTime) v *= Time.timeScale;
            return v;
        }

        // Lead 2 of the orchestrator (bugs (4) evaluation, flag-gated): -rub-rm-avatar "" | name. Each Animator that
        // AnimationMotionRebind drives gets a generic Avatar built at run time (AvatarBuilder.BuildGenericAvatar, root
        // motion node "" or the Animator's own name), so that Unity 2018.2 itself gives it root motion: hasRootMotion,
        // velocity and OnAnimatorMove; Velocity/Drive above then step aside. RUB_RMAVATAR lines: what each Avatar did,
        // and native vs emulated velocity side by side.
        static string avatarMode;
        static int compared;
        static readonly HashSet<int> avatared = new HashSet<int>();

        static void NativeAvatar(Animator animator)
        {
            if (!avatared.Add(animator.GetInstanceID())) return;
            try
            {
                bool before = animator.hasRootMotion;
                string node = avatarMode == "name" ? animator.gameObject.name : "";
                // 2018.2's AvatarBuilder wants the Animator's object as the top of its hierarchy: out of its parent for the build
                Transform parent = animator.transform.parent;
                int sibling = animator.transform.GetSiblingIndex();
                animator.transform.SetParent(null, false);
                Avatar avatar;
                try { avatar = AvatarBuilder.BuildGenericAvatar(animator.gameObject, node); }
                finally { animator.transform.SetParent(parent, false); animator.transform.SetSiblingIndex(sibling); }
                avatar.name = animator.gameObject.name + "_RubAvatar";
                AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
                animator.avatar = avatar;
                animator.Play(state.fullPathHash, 0, state.normalizedTime);  // setting an avatar rebinds: keep the state
                animator.Update(0f);
                Debug.Log("RUB_RMAVATAR " + RubPath(animator.transform) + " node='" + node + "' valid=" + avatar.isValid + " human=" + avatar.isHuman +
                          " hasRootMotion " + before + " -> " + animator.hasRootMotion + " applyRootMotion=" + animator.applyRootMotion);
            }
            catch (Exception e)
            {
                Debug.Log("RUB_RMAVATAR failed on " + animator.name + ": " + e.GetType().Name + " " + e.Message);
            }
        }

        // Root motion at the physics step (bugs (4), rewriter RouteRootMotionPhysics). Actor.OnRebindAnimatorVelocity
        // divides the root velocity by Time.timeScale (x 999.99994 at 0) in frame K's animation step, the bodies take it
        // in frame K+1's Update, and frame K+2's physics moves them by it in game time. When the timeScale rises in
        // between (the end of a hit's 0.02 slow motion), that one step carries the clip's motion times 50; at the PS
        // Vita's 20 fps or Vita3K's 5-10 fps, 3-20 steps of 0.016 s run in such a frame, enough for a boss's charge to
        // go 100 units through the arena's walls into the void (emu (4) 21:15: Beast 120 units away, Master, Nestling).
        // At the PC's 60+ fps a step is a frame and the slow motion's recovery curve spans many frames, so the excess
        // stays small there. Here the root-motion part of the body's velocity is rescaled, in the first FixedUpdate
        // after each write, by (timeScale Actor divided by) / (timeScale of this step): the motion Actor meant.
        // Only ever down (the slow motion ended): when it begins, the first step's velocity is the clip's at timeScale 1
        // and Unity's fixed-step loop still has up to 0.016 s of the old step to catch up in 0.0003 s steps; x 50 there
        // moved Ghost 25 units in a frame (Vita3K, ghost-on.log f3140). The game's own one-step lag there is harmless.
        //   -rub-rm-physics on|off   (default off with -rub-rm-units real, the default; on with game)
        static bool physicsFix = true;
        static readonly Dictionary<int, float> actorScale = new Dictionary<int, float>();

        internal class Pending
        {
            internal Rigidbody2D body;
            internal Vector2 animation;
            internal float scale;
        }

        internal static readonly Dictionary<int, Pending> pending = new Dictionary<int, Pending>();

        // Actor.OnRebindAnimatorVelocity, before it returns: the timeScale it divided by.
        public static void ActorSet(Component actor)
        {
            if (actor != null) actorScale[actor.GetInstanceID()] = Time.timeScale;
        }

        static float ScaleOf(Component actor)
        {
            float s;
            return actor != null && actorScale.TryGetValue(actor.GetInstanceID(), out s) ? s : Time.timeScale;
        }

        static void Note(Rigidbody2D body, Vector2 animation, Component actor)
        {
            if (!physicsFix || body == null) return;
            int id = body.GetInstanceID();
            if (animation == Vector2.zero) { pending.Remove(id); return; }
            Pending p;
            if (!pending.TryGetValue(id, out p)) pending[id] = p = new Pending();
            p.body = body;
            p.animation = animation;
            p.scale = ScaleOf(actor);
            RootMotionPhysics.Ensure();
        }

        // RigidbodyTopdown.Process: rigidbody.velocity = move + force + animationVelocity + other + push.
        public static void SetVelocity(Rigidbody2D body, Vector2 velocity, Vector2 animation, Component actor)
        {
            body.velocity = velocity;
            if (logOver >= 0f && velocity.magnitude > logOver && fastLogged < 400)
            {
                // timing: what makes a body fast: the root-motion part (Actor's) or the rest (move + force + push + other)
                fastLogged++;
                Debug.Log("RUB_RMVEL f" + Time.frameCount + " " + RubPath(body.transform) + " v=" + velocity.ToString("F1") + " root=" + animation.ToString("F1") +
                          " rest=" + (velocity - animation).ToString("F1") + " ts=" + Time.timeScale.ToString("F3") + " dt=" + Time.deltaTime.ToString("F3") +
                          " udt=" + Time.unscaledDeltaTime.ToString("F3"));
            }
            Note(body, animation, actor);
        }

        // timing (rewriter RouteForceFriction): RigidbodyTopdown.Process's Time.deltaTime in its force decay
        // (forceVelocity -= forceVelocity * friction * dt), at most 1 / friction, so a long frame takes the force to zero
        // instead of reversing it and growing it (friction 16: frames over 0.0625 s reverse it, over 0.125 s grow it).
        //   -rub-friction-cap on|off   (default on; off: the game's)
        static bool frictionCap = true;

        public static float FrictionStep(float friction)
        {
            float dt = Time.deltaTime;
            return frictionCap && friction > 0f && dt * friction > 1f ? 1f / friction : dt;
        }

        // PlayerTrackingKnife, ShellCore, ThrowingKnife2: rigidbody.velocity = actor.velocity.
        public static void SetVelocityOfActor(Rigidbody2D body, Component actor, Vector2 velocity)
        {
            body.velocity = velocity;
            Note(body, velocity, actor);
        }

        internal static void Rescale()
        {
            if (pending.Count == 0) return;
            float now = Time.timeScale;
            if (now <= 0f) return;
            foreach (Pending p in pending.Values)
            {
                if (p.body == null) continue;
                // Actor's factor: 1 / timeScale, 999.99994 at 0.
                float meant = p.scale > 0f ? p.scale : 0.001f;
                float f = meant / now;
                if (f < 0.999f)  // only down: see below
                {
                    if (logOver >= 0f && p.animation.magnitude * Mathf.Abs(f - 1f) > logOver && fastLogged < 400)
                    {
                        fastLogged++;
                        Debug.Log("RUB_RMSTEP f" + Time.frameCount + " " + RubPath(p.body.transform) + " root " + p.animation.ToString("F1") + " x " + f.ToString("F3") +
                                  " (Actor's timeScale " + p.scale.ToString("F3") + ", this step's " + now.ToString("F3") + ") body v " + p.body.velocity.ToString("F1"));
                    }
                    p.body.velocity += p.animation * (f - 1f);
                }
            }
            pending.Clear();
        }

        // AnimationMotionRebind.LateUpdate (rewriter/Bugs.cs): whether to call its OnAnimatorMove, which Unity 2018.2
        // never calls for these Animators.
        public static bool Drive(Component rebind)
        {
            if (!on || rebind == null) return false;
            Animator animator = rebind.GetComponent<Animator>();
            if (avatarMode != null && animator != null) NativeAvatar(animator);
            if (animator == null || !animator.isActiveAndEnabled || animator.hasRootMotion) return false;
            Compute(animator);  // every frame, so a state is followed from its start even while Actor ignores it
            return true;
        }
    }

    // RootMotion.Rescale before the physics: FixedUpdate scripts run before Physics2DFixedUpdate, and this one first.
    [DefaultExecutionOrder(-32000)]
    public class RootMotionPhysics : MonoBehaviour
    {
        static RootMotionPhysics instance;

        internal static void Ensure()
        {
            if (instance != null) return;
            var go = new GameObject("RubRootMotionPhysics");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<RootMotionPhysics>();
        }

        void FixedUpdate()
        {
            RootMotion.Rescale();
        }
    }

    // -rub-rm-watch <s> (bugs (4) probe): every AnimationMotionRebind's Actor, each frame: a RUB_RMJUMP line when it
    // moves more than 2 units in a frame, and a RUB_RMPOS line per actor every <s> seconds.
    public class RootMotionWatch : MonoBehaviour
    {
        static float every = -1f;
        static Type rebindType;
        readonly Dictionary<int, Vector3> last = new Dictionary<int, Vector3>();
        float nextPos, nextFind;
        UnityEngine.Object[] rebinds = new UnityEngine.Object[0];
        int jumps;

        internal static void Install(string[] args)
        {
            every = RubFlags.Number(args, "-rub-rm-watch", -1f);
            if (every <= 0f) return;
            var go = new GameObject("RubRootMotionWatch");
            DontDestroyOnLoad(go);
            go.AddComponent<RootMotionWatch>();
        }

        static object Get(object target, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            if (target == null) return null;
            PropertyInfo p = target.GetType().GetProperty(name, flags);
            if (p != null) return p.GetValue(target, null);
            FieldInfo f = target.GetType().GetField(name, flags);
            return f != null ? f.GetValue(target) : null;
        }

        void LateUpdate()
        {
            try
            {
                if (rebindType == null)
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                        if ((rebindType = a.GetType("AnimationMotionRebind", false)) != null) break;
                if (rebindType == null) { enabled = false; return; }
                if (Time.unscaledTime >= nextFind) { nextFind = Time.unscaledTime + 3f; rebinds = FindObjectsOfType(rebindType); }
                bool pos = Time.unscaledTime >= nextPos;
                if (pos) nextPos = Time.unscaledTime + every;
                foreach (UnityEngine.Object o in rebinds)
                {
                    var rebind = o as Component;
                    if (rebind == null) continue;
                    var actor = Get(rebind, "actor") as Component;
                    if (actor == null || !actor.gameObject.activeInHierarchy) continue;
                    int id = actor.GetInstanceID();
                    Vector3 p = actor.transform.position, before;
                    bool had = last.TryGetValue(id, out before);
                    last[id] = p;
                    var rb = actor.GetComponent<Rigidbody2D>();
                    var animator = rebind.GetComponent<Animator>();
                    string state = "";
                    if (animator != null && animator.isActiveAndEnabled)
                    {
                        AnimatorStateInfo s = animator.GetCurrentAnimatorStateInfo(0);
                        var infos = new List<AnimatorClipInfo>();
                        animator.GetCurrentAnimatorClipInfo(0, infos);
                        state = " clip=" + (infos.Count > 0 && infos[0].clip != null ? infos[0].clip.name : "-") + " nt=" + s.normalizedTime.ToString("F2");
                    }
                    string line = RootMotion.RubPath(actor.transform) + " " + (had ? before.ToString("F2") + "->" : "") + p.ToString("F2") +
                                  " rbv=" + (rb != null ? rb.velocity.ToString("F1") + " type=" + rb.bodyType + " sim=" + rb.simulated : "none") +
                                  " enable=" + Get(actor, "enable") + " av=" + Get(actor, "velocity") + " tgt=" + Get(actor, "target") +
                                  " dir=" + Get(actor, "animationDirection") + " ms=" + Get(actor, "MovementScale") + " msxy=" + Get(actor, "MovementScaleXY") + state +
                                  " ts=" + Time.timeScale.ToString("F2") + " dt=" + Time.deltaTime.ToString("F3");
                    if (had && (p - before).sqrMagnitude > 4f && jumps < 300) { jumps++; Debug.Log("RUB_RMJUMP f" + Time.frameCount + " " + line); }
                    else if (pos) Debug.Log("RUB_RMPOS f" + Time.frameCount + " " + line);
                }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_RMWATCH failed: " + e.GetType().Name + " " + e.Message);
                enabled = false;
            }
        }
    }

    // Timeline root offsets (rubinite-bugs (3)). The game's timelines move characters, cameras and props by the root
    // position curves of their clips, and all 250 tracks that do use Unity's "Apply Transform Offsets": the root goes
    // to track offset * (clip offset * (curve - the curve at the clip's start, if 'remove start offset')), absolute, in
    // the parent's space. Unity6.cs's stand-ins for Timeline's internal offset playables are pass-throughs (2018.2's
    // own would do nothing for an Animator without an Avatar, and none has one), so the port played the raw curves:
    // Nestling's walk-in (infinite clip offset -13.16,-5.44) sent the player to the arena's right edge instead of the
    // bottom, and the fight began with her on the lava; Mira's 'parked at x=100' clips left her on screen; 98 tracks
    // differ in all. Here each offset stand-in registers its offset, and after the animators have run (a player loop
    // step right before the LateUpdate scripts) each bound Animator's root is written as Unity 6 would: the clips'
    // root curves (Resources RubBugs/RootMotion, RootMotion.Of) at their playables' times, offsets applied, mixed by
    // the graph's weights, the weight no clip has going to the Animator's pose from when the graph was built. Tracks
    // whose root would be what 2018.2 writes anyway (no offsets, no moving curve) are left alone.
    //   -rub-timeline-root on|off   (default on)     -rub-timeline-root-log   a line per written root every 2 s
    public static class TimelineRoot
    {
        struct Offset
        {
            internal Vector3 position;
            internal Quaternion rotation;
        }

        struct Pose
        {
            internal Vector3 position;
            internal Quaternion rotation;
        }

        class Graph
        {
            internal PlayableGraph graph;
            internal readonly Dictionary<int, Pose> defaults = new Dictionary<int, Pose>();
        }

        // One evaluation of a subtree: the weighted sums of the root positions and rotations under it, and their weight.
        struct Sum
        {
            internal Vector3 position;
            internal Vector4 rotation;
            internal float weight;
            internal bool differs, moves, offset;
        }

        static bool on = true, log, installed;
        static readonly List<Graph> graphs = new List<Graph>();
        // Keyed by handle (handles carry a version, so a destroyed graph's never match a new one's); emptied when no
        // registered graph is left.
        static readonly Dictionary<PlayableHandle, Offset> offsets = new Dictionary<PlayableHandle, Offset>();
        static readonly Dictionary<PlayableHandle, bool> overrideLoop = new Dictionary<PlayableHandle, bool>();
        static readonly Dictionary<PlayableHandle, bool> loopTime = new Dictionary<PlayableHandle, bool>();
        static readonly Dictionary<PlayableHandle, bool> removeStart = new Dictionary<PlayableHandle, bool>();
        static readonly Dictionary<int, Quaternion> written = new Dictionary<int, Quaternion>();
        static MethodInfo getRemoveStartOffset;
        static int ranFrame = -1, writes;
        static float nextLog;

        internal static void Configure(string[] args)
        {
            on = RubFlags.Value(args, "-rub-timeline-root", "on", "on") == "on";
            log = RubFlags.Has(args, "-rub-timeline-root-log");
            getRemoveStartOffset = typeof(AnimationClipPlayable).GetMethod("GetRemoveStartOffset", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Debug.Log("RUB_TLROOT " + (on ? "on" : "off") + (getRemoveStartOffset == null ? " (no GetRemoveStartOffset: start offsets kept)" : ""));
            if (on) Install();
        }

        // A step right before the LateUpdate scripts (after the directors and animators), and a LateUpdate fallback
        // for the frames where a later SetPlayerLoop dropped the step.
        static void Install()
        {
            if (installed) return;
            installed = true;
            var loop = UnityEngine_Experimental_LowLevel_PlayerLoop.GetCurrentPlayerLoop();
            var top = loop.subSystemList;
            bool placed = false;
            for (int t = 0; top != null && t < top.Length && !placed; t++)
            {
                if (top[t].type == null || top[t].type.Name != "PreLateUpdate" || top[t].subSystemList == null) continue;
                var steps = new List<UnityEngine.Experimental.LowLevel.PlayerLoopSystem>(top[t].subSystemList);
                int at = steps.FindIndex(x => x.type != null && x.type.Name == "ScriptRunBehaviourLateUpdate");
                if (at < 0) at = steps.Count;
                steps.Insert(at, new UnityEngine.Experimental.LowLevel.PlayerLoopSystem { type = typeof(TimelineRoot), updateDelegate = Run });
                top[t].subSystemList = steps.ToArray();
                placed = true;
            }
            if (placed)
            {
                loop.subSystemList = top;
                UnityEngine_Experimental_LowLevel_PlayerLoop.SetPlayerLoop(loop);
            }
            var go = new GameObject("RubTimelineRoot");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            go.AddComponent<TimelineRootLate>();
            Debug.Log("RUB_TLROOT step " + (placed ? "before PreLateUpdate.ScriptRunBehaviourLateUpdate" : "not placed (LateUpdate only)"));
        }

        // The AnimationOffsetPlayable stand-in (Unity6.cs) was made in this graph with this offset.
        public static void Register(PlayableGraph graph, PlayableHandle handle, Vector3 position, Quaternion rotation)
        {
            if (!on) return;
            if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f) rotation = Quaternion.identity;
            offsets[handle] = new Offset { position = position, rotation = rotation };
            for (int i = 0; i < graphs.Count; i++)
                if (graphs[i].graph.Equals(graph)) return;
            var g = new Graph { graph = graph };
            // The bound Animators' poses now, while the graph is built and before it plays: Unity's default values,
            // which the weight no clip has goes to (before the first clip, gaps between clips).
            try
            {
                var director = graph.GetResolver() as PlayableDirector;
                if (director != null && director.playableAsset != null)
                    foreach (PlayableBinding binding in director.playableAsset.outputs)
                    {
                        if (binding.sourceObject == null) continue;
                        UnityEngine.Object bound = director.GetGenericBinding(binding.sourceObject);
                        Animator animator = bound as Animator;
                        if (animator == null && bound is GameObject) animator = ((GameObject)bound).GetComponent<Animator>();
                        if (animator == null) continue;
                        Transform t = animator.transform;
                        g.defaults[animator.GetInstanceID()] = new Pose { position = t.localPosition, rotation = t.localRotation };
                    }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_TLROOT defaults not read: " + e.Message);
            }
            graphs.Add(g);
        }

        public static Vector3 GetPosition(PlayableHandle handle)
        {
            Offset o;
            return offsets.TryGetValue(handle, out o) ? o.position : Vector3.zero;
        }

        public static Quaternion GetRotation(PlayableHandle handle)
        {
            Offset o;
            return offsets.TryGetValue(handle, out o) ? o.rotation : Quaternion.identity;
        }

        public static void SetPosition(PlayableHandle handle, Vector3 value)
        {
            Offset o;
            if (!offsets.TryGetValue(handle, out o)) return;
            o.position = value;
            offsets[handle] = o;
        }

        public static void SetRotation(PlayableHandle handle, Quaternion value)
        {
            Offset o;
            if (!offsets.TryGetValue(handle, out o)) return;
            o.rotation = value;
            offsets[handle] = o;
        }

        // AnimationClipPlayable.SetOverrideLoopTime / SetLoopTime (2019.1, Unity6.cs): Timeline's choice, which 2018.2
        // can't make (it plays the clip's own setting); the root follows Timeline's.
        public static void SetLoop(PlayableHandle handle, bool? overrideValue, bool? loopValue)
        {
            if (!on) return;
            if (overrideValue.HasValue) overrideLoop[handle] = overrideValue.Value;
            if (loopValue.HasValue) loopTime[handle] = loopValue.Value;
        }

        // Playable.GetPlayableType in Timeline's AnimationOutputWeightProcessor.FindMixers (rewriter/Bugs.cs): the offset
        // stand-ins are pass-through mixers, named here as no mixer (as Unity 6's AnimationOffsetPlayable isn't one).
        public static Type PlayableType(ref Playable playable)
        {
            if (offsets.ContainsKey(playable.GetHandle())) return typeof(TimelineRoot);
            return playable.GetPlayableType();
        }

        // AnimationClip.hasGenericRootTransform (Unity6.cs): Timeline adds its offset playables only for clips with a
        // root curve.
        public static bool HasRoot(AnimationClip clip)
        {
            return on && RootMotion.Of(clip) != null;
        }

        internal static void Late()
        {
            if (ranFrame != Time.frameCount) Run();
        }

        static void Run()
        {
            ranFrame = Time.frameCount;
            if (!on || graphs.Count == 0) return;
            bool logNow = log && Time.unscaledTime >= nextLog;
            if (logNow) nextLog = Time.unscaledTime + 2f;
            for (int gi = graphs.Count - 1; gi >= 0; gi--)
            {
                Graph g = graphs[gi];
                if (!g.graph.IsValid())
                {
                    graphs.RemoveAt(gi);
                    if (graphs.Count == 0) Clear();
                    continue;
                }
                if (!g.graph.IsPlaying()) continue;
                int outputs = g.graph.GetOutputCountByType<AnimationPlayableOutput>();
                for (int oi = 0; oi < outputs; oi++)
                {
                    var output = (AnimationPlayableOutput)g.graph.GetOutputByType<AnimationPlayableOutput>(oi);
                    Animator animator = output.GetTarget();
                    if (animator == null || !animator.isActiveAndEnabled) continue;
                    Playable source = output.GetSourcePlayable();
                    if (!source.IsValid()) continue;
                    int port = output.GetSourceOutputPort();
                    Playable track = port >= 0 && port < source.GetInputCount() ? source.GetInput(port) : source;
                    if (!track.IsValid()) continue;
                    Transform t = animator.transform;
                    int id = animator.GetInstanceID();
                    Pose pose;
                    if (!g.defaults.TryGetValue(id, out pose)) g.defaults[id] = pose = new Pose { position = t.localPosition, rotation = t.localRotation };
                    // The rotation 2018.2 wrote this frame if it wrote one (a clip with a root rotation curve), else the default.
                    Quaternion last, leafRotation = pose.rotation;
                    if (written.TryGetValue(id, out last) && t.localRotation != last) leafRotation = t.localRotation;
                    Sum s = Evaluate(track, pose.position, leafRotation, t.localPosition, 0);
                    if (!s.offset || !(s.differs || s.moves)) continue;
                    Vector3 position = s.position + pose.position * (1f - Mathf.Clamp01(s.weight));
                    if (logNow)
                        Debug.Log("RUB_TLROOT " + animator.name + " " + t.localPosition.ToString("F2") + " -> " + position.ToString("F2") + " w=" + s.weight.ToString("F2") +
                                  (s.differs ? " offset" : "") + (s.moves ? " moves" : "") + " (" + (g.graph.GetResolver() as PlayableDirector) + ")");
                    t.localPosition = position;
                    if (s.differs && RotationOffset(track, 0))
                    {
                        Vector4 r = s.rotation + V(pose.rotation) * (1f - Mathf.Clamp01(s.weight));
                        if (r.sqrMagnitude > 1e-8f)
                        {
                            r.Normalize();
                            t.localRotation = new Quaternion(r.x, r.y, r.z, r.w);
                            written[id] = t.localRotation;
                        }
                    }
                    writes++;
                }
            }
        }

        static bool RotationOffset(Playable p, int depth)
        {
            if (depth > 24 || !p.IsValid()) return false;
            Offset o;
            if (offsets.TryGetValue(p.GetHandle(), out o) && Quaternion.Angle(o.rotation, Quaternion.identity) > 0.01f) return true;
            int n = p.GetInputCount();
            for (int i = 0; i < n; i++)
                if (RotationOffset(p.GetInput(i), depth + 1)) return true;
            return false;
        }

        static Vector4 V(Quaternion q) { return new Vector4(q.x, q.y, q.z, q.w); }

        // q * (a weighted sum of quaternions) = the weighted sum of q * each.
        static Vector4 Rotate(Quaternion q, Vector4 sum)
        {
            return V(q * new Quaternion(sum.x, sum.y, sum.z, sum.w));
        }

        static Sum Evaluate(Playable p, Vector3 defaultPosition, Quaternion leafRotation, Vector3 current, int depth)
        {
            var s = new Sum();
            if (depth > 24 || !p.IsValid()) return s;
            if (p.IsPlayableOfType<AnimationClipPlayable>())
            {
                var clipPlayable = (AnimationClipPlayable)p;
                AnimationClip clip = clipPlayable.GetAnimationClip();
                RootMotion.Curve c = RootMotion.Of(clip);
                s.weight = 1f;
                s.rotation = V(leafRotation);
                if (c == null)
                {
                    s.position = defaultPosition;  // no root curve: the Animator's default
                    return s;
                }
                if (RootMotion.Ambiguous(clip))
                {
                    s.position = current;  // 2018.2's own write of the clip's curve
                    return s;
                }
                PlayableHandle h = p.GetHandle();
                bool over, loop = clip.isLooping;
                if (overrideLoop.TryGetValue(h, out over) && over) loopTime.TryGetValue(h, out loop);
                float length = c.stop - c.start;
                float nt = length > 0f ? (float)p.GetTime() / length : 0f;
                Vector3 position = RootMotion.Position(c, nt, loop);
                if (RemoveStart(clipPlayable, h))
                {
                    Vector3 start = c.At(c.start);
                    position -= start;
                    if (start.sqrMagnitude > 1e-8f) s.differs = true;
                }
                s.position = position;
                s.moves = c.moves;
                return s;
            }
            int n = p.GetInputCount();
            bool layers = p.IsPlayableOfType<AnimationLayerMixerPlayable>();
            for (int i = 0; i < n; i++)
            {
                float w = p.GetInputWeight(i);
                if (w <= 0f) continue;
                Sum c = Evaluate(p.GetInput(i), defaultPosition, leafRotation, current, depth + 1);
                if (c.weight <= 0f) continue;
                if (layers)
                {
                    // an override layer: what it covers replaces the layers under it
                    float k = 1f - Mathf.Clamp01(w * c.weight);
                    s.position = s.position * k + c.position * w;
                    s.rotation = s.rotation * k + c.rotation * w;
                    s.weight = s.weight * k + c.weight * w;
                }
                else
                {
                    s.position += c.position * w;
                    s.rotation += c.rotation * w;
                    s.weight += c.weight * w;
                }
                s.differs |= c.differs;
                s.moves |= c.moves;
                s.offset |= c.offset;
            }
            Offset o;
            if (offsets.TryGetValue(p.GetHandle(), out o))
            {
                s.offset = true;
                if (o.position.sqrMagnitude > 1e-8f || Quaternion.Angle(o.rotation, Quaternion.identity) > 0.01f) s.differs = true;
                s.position = o.rotation * s.position + o.position * s.weight;
                s.rotation = Rotate(o.rotation, s.rotation);
            }
            return s;
        }

        static bool RemoveStart(AnimationClipPlayable playable, PlayableHandle h)
        {
            bool value;
            if (removeStart.TryGetValue(h, out value)) return value;
            value = false;
            try
            {
                if (getRemoveStartOffset != null) value = (bool)getRemoveStartOffset.Invoke(playable, null);
            }
            catch (Exception e)
            {
                Debug.Log("RUB_TLROOT GetRemoveStartOffset: " + e.Message);
                getRemoveStartOffset = null;
            }
            removeStart[h] = value;
            return value;
        }

        static void Clear()
        {
            if (log) Debug.Log("RUB_TLROOT no graph left: " + offsets.Count + " offsets dropped, " + writes + " writes so far");
            offsets.Clear();
            overrideLoop.Clear();
            loopTime.Clear();
            removeStart.Clear();
            written.Clear();
        }
    }

    public class TimelineRootLate : MonoBehaviour
    {
        void LateUpdate() { TimelineRoot.Late(); }
    }

    // bugs (3)'s probes, each off unless its flag is given (RUB_WATCH lines):
    //   -rub-bugs-player <s>      the player's position and state every s seconds, and at each 'End cutscene'-sized jump.
    //   -rub-bugs-slice           after a critical's screen slice: every sliced piece (SlicedSprite) that draws, with its
    //                             layer, material, shader, the _MainTex its property block gives, its screen rectangle;
    //                             then the game frozen 4 s (RUB_WATCH slice freeze) for an emulator screenshot.
    //   -rub-bugs-mats <regex>    5 s after each scene load and every 20 s: the renderers whose material name matches,
    //                             with shader, isSupported, queue, colours and textures (render textures: format, created).
    //   -rub-bugs-ui <s>          s seconds after each scene load (and every 3*s): the visible UGUI graphics outside the
    //                             screen-space-overlay canvases, and the renderers on TextMeshPro shaders, with screen rects.
    //   -rub-bugs-at <x> <y>      every 10 s: the drawing renderers whose screen rectangle holds pixel (x, y) (top-left
    //                             origin, 960x544), with layer, material, shader, keywords; at a slice also the Enemy layer's.
    public class BugsWatch : MonoBehaviour
    {
        static float playerEvery = -1f, uiAfter = -1f, atX = -1f, atY = -1f, smallEvery = -1f;
        float nextSmall;
        float nextAt;
        static bool slice;
        static System.Text.RegularExpressions.Regex mats;
        static Type gamePlayCore, sliceCore, slicedSprite, graphic, canvasType;
        float nextPlayer, nextMats = -1f, nextUi = -1f;
        int lastScene = -1;
        bool lastSlice;
        int sliceFrame = -1, freezes;
        Vector3 lastPos;

        internal static void Install(string[] args)
        {
            playerEvery = RubFlags.Number(args, "-rub-bugs-player", -1f);
            uiAfter = RubFlags.Number(args, "-rub-bugs-ui", -1f);
            int at = Array.IndexOf(args, "-rub-bugs-at");
            if (at >= 0 && at + 2 < args.Length)
            {
                float.TryParse(args[at + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out atX);
                float.TryParse(args[at + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out atY);
            }
            slice = RubFlags.Has(args, "-rub-bugs-slice");
            smallEvery = RubFlags.Number(args, "-rub-bugs-small", -1f);
            string m = RubFlags.Value(args, "-rub-bugs-mats");
            if (m != null) mats = new System.Text.RegularExpressions.Regex(m);
            if (playerEvery <= 0f && uiAfter <= 0f && !slice && mats == null && atX < 0f && smallEvery <= 0f) return;
            var go = new GameObject("RubBugsWatch");
            DontDestroyOnLoad(go);
            go.AddComponent<BugsWatch>();
            Debug.Log("RUB_WATCH on: player " + playerEvery + " ui " + uiAfter + " slice " + slice + " mats " + m);
        }

        static Type Find(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = assembly.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        static object Get(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            Type type = target as Type ?? target.GetType();
            object self = target is Type ? null : target;
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null) return property.GetValue(self, null);
            FieldInfo field = type.GetField(name, flags);
            return field != null ? field.GetValue(self) : null;
        }

        static string Path(Transform t)
        {
            string p = t.name;
            for (Transform u = t.parent; u != null; u = u.parent) p = u.name + "/" + p;
            return p;
        }

        static string Screen(Bounds b)
        {
            Camera cam = Camera.main;
            if (cam == null) return "?";
            Vector3 lo = cam.WorldToScreenPoint(b.min), hi = cam.WorldToScreenPoint(b.max);
            return "x " + Mathf.Min(lo.x, hi.x).ToString("F0") + "-" + Mathf.Max(lo.x, hi.x).ToString("F0") + " y(top) " +
                   (cam.pixelHeight - Mathf.Max(lo.y, hi.y)).ToString("F0") + "-" + (cam.pixelHeight - Mathf.Min(lo.y, hi.y)).ToString("F0");
        }

        static string Tex(Texture t)
        {
            if (t == null) return "null";
            var rt = t as RenderTexture;
            return t.name + " " + t.width + "x" + t.height + (rt != null ? " RT " + rt.format + " created=" + rt.IsCreated() : t is Texture2D ? " " + ((Texture2D)t).format : "");
        }

        static readonly MaterialPropertyBlock block = new MaterialPropertyBlock();

        static string Mat(Renderer r)
        {
            Material m = r.sharedMaterial;
            if (m == null) return "mat=null";
            string s = "mat=" + m.name + " shader=" + (m.shader == null ? "null" : m.shader.name + (m.shader.isSupported ? "" : " UNSUPPORTED")) + " q=" + m.renderQueue;
            if (m.HasProperty("_MainTex")) s += " matTex=" + Tex(m.GetTexture("_MainTex"));
            r.GetPropertyBlock(block);
            if (!block.isEmpty) s += " mpbTex=" + Tex(block.GetTexture("_MainTex"));
            if (m.HasProperty("_Color")) s += " _Color=" + m.GetColor("_Color");
            return s;
        }

        void Update()
        {
            try
            {
                int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
                if (scene != lastScene)
                {
                    lastScene = scene;
                    if (mats != null) nextMats = Time.unscaledTime + 5f;
                    if (uiAfter > 0f) nextUi = Time.unscaledTime + uiAfter;
                }
                if (playerEvery > 0f) PlayerWatch();
                if (atX >= 0f && Time.unscaledTime >= nextAt)
                {
                    nextAt = Time.unscaledTime + 10f;
                    AtDump("at", -1);
                }
                if (slice) SliceWatch();
                if (smallEvery > 0f && Time.unscaledTime >= nextSmall)
                {
                    nextSmall = Time.unscaledTime + smallEvery;
                    SmallDump();
                }
                if (nextMats > 0f && Time.unscaledTime >= nextMats)
                {
                    nextMats = Time.unscaledTime + 20f;
                    MatsDump();
                }
                if (nextUi > 0f && Time.unscaledTime >= nextUi)
                {
                    nextUi = Time.unscaledTime + 3f * uiAfter;
                    UiDump();
                }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_WATCH failed: " + e.GetType().Name + " " + e.Message + " " + e.StackTrace);
                enabled = false;
            }
        }

        void PlayerWatch()
        {
            if (gamePlayCore == null) gamePlayCore = Find("GamePlayCore");
            var player = Get(Get(gamePlayCore, "Instance"), "player") as Component;
            if (player == null) return;
            Vector3 pos = player.transform.position;
            bool jump = (pos - lastPos).sqrMagnitude > 1f;
            lastPos = pos;
            if (!jump && Time.unscaledTime < nextPlayer) return;
            nextPlayer = Time.unscaledTime + playerEvery;
            object combustion = Get(player, "combustion_Debuff");
            Debug.Log("RUB_WATCH player " + pos.ToString("F2") + " state=" + Get(player, "state") + " active=" + player.gameObject.activeInHierarchy +
                      (jump ? " JUMP" : "") + (combustion != null ? " combustion=" + Get(combustion, "value") : "") + " scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        }

        void SliceWatch()
        {
            if (sliceCore == null) sliceCore = Find("SliceScreenCore");
            if (slicedSprite == null) slicedSprite = Find("SlicedSprite");
            bool active = Equals(Get(sliceCore, "IsSliceActive"), true);
            if (active != lastSlice)
            {
                lastSlice = active;
                sliceFrame = 0;
                Debug.Log("RUB_WATCH slice " + (active ? "ON" : "off") + " f" + Time.frameCount);
            }
            if (sliceFrame < 0) return;
            sliceFrame++;
            if (sliceFrame != 2 && sliceFrame != 20) return;
            int n = 0;
            if (slicedSprite != null)
                foreach (UnityEngine.Object o in FindObjectsOfType(slicedSprite))
                {
                    var c = (Component)o;
                    var r = c.GetComponent<Renderer>();
                    if (r == null || !r.enabled || !c.gameObject.activeInHierarchy) continue;
                    Debug.Log("RUB_WATCH piece +" + sliceFrame + " " + Path(c.transform) + " layer=" + LayerMask.LayerToName(c.gameObject.layer) + " vis=" + r.isVisible +
                              " " + Screen(r.bounds) + " " + Mat(r) + " sort=" + r.sortingLayerName + "/" + r.sortingOrder);
                    if (++n >= 40) break;
                }
            foreach (Camera cam in Camera.allCameras)
            {
                RenderTexture t = cam.targetTexture;
                Debug.Log("RUB_WATCH cam +" + sliceFrame + " " + Path(cam.transform) + " depth=" + cam.depth + " target=" + Tex(t) + " clear=" + cam.clearFlags +
                          " bg=" + cam.backgroundColor + " mask=" + cam.cullingMask);
            }
            if (lastSlice && sliceFrame == 2) AtDump("slice-enemy", LayerMask.NameToLayer("Enemy"));
            if (lastSlice && sliceFrame == 2 && freezes < 6)
            {
                freezes++;
                Debug.Log("RUB_WATCH slice freeze " + freezes + " f" + Time.frameCount);
                StartCoroutine(Freeze());
            }
            if (sliceFrame >= 20) sliceFrame = -1;
        }

        System.Collections.IEnumerator Freeze()
        {
            float scale = Time.timeScale;
            Time.timeScale = 0f;
            yield return new WaitForSecondsRealtime(4f);
            Time.timeScale = scale;
            Debug.Log("RUB_WATCH unfreeze f" + Time.frameCount);
        }

        // The drawing renderers over pixel (atX, atY), or (layer >= 0) every drawing renderer of that layer.
        static void AtDump(string tag, int layer)
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            float sx = cam.pixelWidth / 960f, sy = cam.pixelHeight / 544f;
            int n = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (layer >= 0)
                {
                    if (r.gameObject.layer != layer) continue;
                }
                else
                {
                    if ((cam.cullingMask & (1 << r.gameObject.layer)) == 0 && !r.isVisible) continue;
                    Bounds b = r.bounds;
                    Vector3 lo = cam.WorldToScreenPoint(b.min), hi = cam.WorldToScreenPoint(b.max);
                    float x = atX * sx, y = cam.pixelHeight - atY * sy;
                    if (x < Mathf.Min(lo.x, hi.x) || x > Mathf.Max(lo.x, hi.x) || y < Mathf.Min(lo.y, hi.y) || y > Mathf.Max(lo.y, hi.y)) continue;
                }
                Material m = r.sharedMaterial;
                var sr = r as SpriteRenderer;
                Debug.Log("RUB_WATCH " + tag + " " + Path(r.transform) + " " + r.GetType().Name + " layer=" + LayerMask.LayerToName(r.gameObject.layer) + " vis=" + r.isVisible +
                          " inMain=" + ((cam.cullingMask & (1 << r.gameObject.layer)) != 0) + " " + Screen(r.bounds) + " " + Mat(r) +
                          " kw=" + (m == null ? "" : string.Join(",", m.shaderKeywords)) + (sr != null ? " sprite=" + (sr.sprite == null ? "null" : sr.sprite.name + "/" + Tex(sr.sprite.texture)) + " col=" + sr.color : "") +
                          " sort=" + r.sortingLayerName + "/" + r.sortingOrder);
                if (++n >= 40) break;
            }
            Debug.Log("RUB_WATCH " + tag + ": " + n + " renderers");
        }

        static string UvRange(Sprite s)
        {
            Vector2[] uv = s.uv;
            if (uv == null || uv.Length == 0) return "none";
            Vector2 lo = uv[0], hi = uv[0];
            foreach (Vector2 u in uv) { lo = Vector2.Min(lo, u); hi = Vector2.Max(hi, u); }
            return uv.Length + "v " + lo.ToString("F3") + "-" + hi.ToString("F3");
        }

        // -rub-bugs-small <s> (bugs (4), [F]): every s seconds, each drawing renderer of any kind whose screen rectangle is
        // small and flat (8-160 px by 4-48 px, either way round), with its screen rectangle to match a screenshot.
        static void SmallDump()
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            float sx = 960f / cam.pixelWidth, sy = 544f / cam.pixelHeight;
            int n = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.isVisible || !r.gameObject.activeInHierarchy || (cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                Bounds b = r.bounds;
                Vector3 lo = cam.WorldToScreenPoint(b.min), hi = cam.WorldToScreenPoint(b.max);
                float w = Mathf.Abs(hi.x - lo.x) * sx, h = Mathf.Abs(hi.y - lo.y) * sy, big = Mathf.Max(w, h), small = Mathf.Min(w, h);
                if (big < 8f || big > 160f || small < 2f || small > 48f) continue;
                if (Mathf.Max(lo.x, hi.x) < 0 || Mathf.Min(lo.x, hi.x) > cam.pixelWidth || Mathf.Max(lo.y, hi.y) < 0 || Mathf.Min(lo.y, hi.y) > cam.pixelHeight) continue;
                var sr = r as SpriteRenderer;
                var mf = r.GetComponent<MeshFilter>();
                Debug.Log("RUB_WATCH small " + Path(r.transform) + " " + r.GetType().Name + " layer=" + LayerMask.LayerToName(r.gameObject.layer) + " " + Screen(b) + " " + Mat(r) +
                          (sr != null ? " sprite=" + (sr.sprite == null ? "null" : sr.sprite.name + "/" + Tex(sr.sprite.texture) + " uv=" + UvRange(sr.sprite)) + " col=" + sr.color : "") +
                          (mf != null && mf.sharedMesh != null ? " mesh=" + mf.sharedMesh.name + " v" + mf.sharedMesh.vertexCount : "") +
                          " sort=" + r.sortingLayerName + "/" + r.sortingOrder);
                if (++n >= 60) break;
            }
            Debug.Log("RUB_WATCH small: " + n + " renderers f" + Time.frameCount);
        }

        static void MatsDump()
        {
            int n = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                Material m = r.sharedMaterial;
                var srm = r as SpriteRenderer;
                Sprite spr = srm != null ? srm.sprite : null;
                // bugs (4): also by sprite, its texture, or the renderer's path
                if (m == null || !(mats.IsMatch(m.name) || (spr != null && (mats.IsMatch(spr.name) || (spr.texture != null && mats.IsMatch(spr.texture.name)))) || mats.IsMatch(Path(r.transform)))) continue;
                if (!r.isVisible) continue;
                string tex = "";
                foreach (string p in new[] { "_MainTex", "_Tex", "_MaskTex", "_AlphaTex" })
                    if (m.HasProperty(p)) tex += " " + p + "=" + Tex(m.GetTexture(p));
                Debug.Log("RUB_WATCH mat " + Path(r.transform) + " en=" + r.enabled + " act=" + r.gameObject.activeInHierarchy + " vis=" + r.isVisible + " layer=" +
                          LayerMask.LayerToName(r.gameObject.layer) + " " + Mat(r) + tex + " kw=" + string.Join(",", m.shaderKeywords) + " sort=" + r.sortingLayerName + "/" + r.sortingOrder +
                          (spr != null ? " sprite=" + spr.name + " tex=" + Tex(spr.texture) + " rect=" + spr.rect + " trect=" + spr.textureRect + " uv=" + UvRange(spr) + " packed=" + spr.packed + " col=" + srm.color + " draw=" + srm.drawMode + " size=" + srm.size : "") +
                          " " + Screen(r.bounds));
                if (++n >= 30) break;
            }
            Debug.Log("RUB_WATCH mats: " + n + " renderers match");
        }

        static object TmpText(Renderer r)
        {
            foreach (Component c in r.GetComponents<Component>())
                if (c != null && c.GetType().Name.IndexOf("TextMeshPro", StringComparison.Ordinal) >= 0) return Get(c, "text");
            return null;
        }

        static void UiDump()
        {
            if (graphic == null) graphic = Find("UnityEngine.UI.Graphic");
            int n = 0;
            if (graphic != null)
                foreach (UnityEngine.Object o in FindObjectsOfType(graphic))
                {
                    var g = (Component)o;
                    if (!g.gameObject.activeInHierarchy || !((Behaviour)g).enabled) continue;
                    var canvas = Get(g, "canvas") as Canvas;
                    if (canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay) continue;
                    var rt = g.transform as RectTransform;
                    Vector3[] corners = new Vector3[4];
                    rt.GetWorldCorners(corners);
                    var b = new Bounds(corners[0], Vector3.zero);
                    for (int i = 1; i < 4; i++) b.Encapsulate(corners[i]);
                    Material m = Get(g, "materialForRendering") as Material;
                    Texture t = Get(g, "mainTexture") as Texture;
                    var sprite = Get(g, "sprite") as Sprite;
                    Debug.Log("RUB_WATCH ui " + g.GetType().Name + " " + Path(g.transform) + " canvas=" + canvas.name + "@" + canvas.renderMode + " " + Screen(b) +
                              " mat=" + (m == null ? "null" : m.name + "/" + m.shader.name) + " tex=" + Tex(t) +
                              (sprite != null ? " sprite=" + sprite.name + " rect=" + sprite.rect + " trect=" + sprite.textureRect + " border=" + sprite.border : "") +
                              " type=" + Get(g, "type") + " color=" + Get(g, "color"));
                    if (++n >= 60) break;
                }
            int k = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (!r.enabled || !r.isVisible) continue;
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null || m.shader.name.IndexOf("TextMeshPro", StringComparison.Ordinal) < 0) continue;
                Debug.Log("RUB_WATCH tmp " + Path(r.transform) + " " + Screen(r.bounds) + " " + Mat(r) + " text='" + TmpText(r) + "'");
                if (++k >= 30) break;
            }
            Debug.Log("RUB_WATCH ui: " + n + " graphics outside overlay canvases, " + k + " TMP renderers");
        }
    }

    // [G] PlagueRoot's black blob (rubinite-bugs (3)). The water ripples around the snake and the splashes are particles
    // on Game/Distortion_NamedGrab, which draws texture * the named grab _PlagueRootGrabTexture, opaque (alpha 1). On
    // Vita3K that grab comes out black, so every ripple is a black disc and together they make the blob (gone with the
    // ripples hidden: -rub-hide 'Ripple_DistortionFX@'). Whether the console's grab is black too isn't known yet;
    // either way the grab is a full-screen copy each frame the ripples draw. With off (PS Vita default) those materials
    // go onto Sprites/Default with a clear tint: the ripples draw nothing (their distortion is a few pixels' shift of
    // the water), and no grab happens. Materials are swapped at each scene load and 2 s and 10 s after it (the pools'
    // splashes share the scene's materials).
    //   -rub-ripple-grab off|game   (PS Vita default off; game elsewhere)
    public class RippleGrab : MonoBehaviour
    {
        const string ShaderName = "Game/Distortion_NamedGrab";
        static RippleGrab instance;
        float[] checks = new float[0];
        int swapped;

        internal static void Install(string[] args)
        {
            string mode = RubFlags.Value(args, "-rub-ripple-grab", "off", "game");
            Debug.Log("RUB_RIPPLE grab " + mode);
            if (mode != "off" || instance != null) return;
            var go = new GameObject("RubRippleGrab");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            instance = go.AddComponent<RippleGrab>();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, loadMode) =>
            {
                float now = Time.unscaledTime;
                instance.checks = new[] { now, now + 2f, now + 10f };
            };
        }

        void Update()
        {
            for (int i = 0; i < checks.Length; i++)
            {
                if (checks[i] < 0f || Time.unscaledTime < checks[i]) continue;
                checks[i] = -1f;
                Swap();
            }
        }

        void Swap()
        {
            Shader plain = Shader.Find("Sprites/Default");
            if (plain == null) return;
            int n = 0;
            foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (m == null || m.shader == null || m.shader.name != ShaderName) continue;
                m.shader = plain;
                m.SetColor("_Color", new Color(0f, 0f, 0f, 0f));
                n++;
            }
            swapped += n;
            if (n > 0) Debug.Log("RUB_RIPPLE " + n + " " + ShaderName + " materials onto Sprites/Default, clear (" + swapped + " so far)");
        }
    }

    // bugs (5), the Ghost console freeze: 27 of the game's particle renderers (Ghost's DownArrow, the bow puppet's arrows,
    // PlagueRootBodyExplosionFX, FlameCircle, FlowerAttack...) sort their particles by Depth, ParticleSystemSortMode 4,
    // which Unity 2018.2 doesn't have (None, Distance, OldestInFront, YoungestInFront). Its geometry job then reads a
    // sort index list that was never written: on the console the render thread took a data abort in ParticleGeomInit
    // (particle index 0x3c800000) the moment the bow puppet's arrows landed, every run; Vita3K reads the garbage without
    // faulting. Depth sorts along the camera's view, which for the game's 2D orthographic cameras orders the same as
    // Distance. Every ParticleSystemRenderer loaded (scene objects and prefab assets alike, so later instances are
    // right too) gets Distance at each scene load and 2 s and 10 s after it (the pools fill after the load).
    // tools/downgrade/bug_rules.py fixes the data the same way; this covers builds made before it.
    //   -rub-ps-sort on|off   (default on)
    public class ParticleSortModes : MonoBehaviour
    {
        static ParticleSortModes instance;
        float[] checks = new float[0];
        int fixedCount;

        internal static void Install(string[] args)
        {
            if (RubFlags.Value(args, "-rub-ps-sort", "on", "off") != "on" || instance != null) return;
            var go = new GameObject("RubParticleSortModes");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            instance = go.AddComponent<ParticleSortModes>();
            instance.Fix("start");
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, loadMode) =>
            {
                instance.Fix(scene.name);
                float now = Time.unscaledTime;
                instance.checks = new[] { now + 2f, now + 10f };
            };
        }

        void Update()
        {
            for (int i = 0; i < checks.Length; i++)
            {
                if (checks[i] < 0f || Time.unscaledTime < checks[i]) continue;
                checks[i] = -1f;
                Fix("later");
            }
        }

        void Fix(string when)
        {
            int n = 0;
            string first = null;
            foreach (ParticleSystemRenderer r in Resources.FindObjectsOfTypeAll<ParticleSystemRenderer>())
            {
                if (r == null || (int)r.sortMode <= (int)ParticleSystemSortMode.YoungestInFront) continue;
                if (first == null) first = r.name;
                r.sortMode = ParticleSystemSortMode.Distance;
                n++;
            }
            fixedCount += n;
            if (n > 0) Debug.Log("RUB_PSSORT " + when + ": " + n + " particle renderers sorted by Depth (Unity 6) now by Distance, e.g. " + first + " (" + fixedCount + " so far)");
        }
    }

    // playtest (2026-11-22, 'menu buttons not highlighted when focused'): Unity 2019.1+ works a Selectable's look out
    // from hasSelection whenever it is drawn, so the EventSystem's selection shows as selected once its button is
    // enabled and interactable. 2018.2 keeps a state that only OnSelect, pointer events and OnEnable set, and its
    // OnSelect leaves the state alone while the button isn't interactable: the title menu selects Start Game while
    // its CanvasGroup is still fading in (not interactable), so Start Game stayed Normal when the group turned
    // interactable, until the pad moved the focus. The same goes for a button selected while inactive (the
    // EventSystem sends OnSelect only to active objects; 2019.1's OnEnable picks the selection up). Here, once a
    // frame: when the selection is a new object, or its Selectable has just become enabled and interactable, the
    // Selectable's own OnSelect runs (only Selectable's: no sound or script of the game's ISelectHandlers, which
    // Unity 6 doesn't send then either), for the Selectables that don't override OnSelect (InputField's opens the
    // keyboard).
    //   -rub-ui-select on|off   (default on)
    public class SelectionResync : MonoBehaviour
    {
        static readonly Dictionary<Type, bool> plain = new Dictionary<Type, bool>();
        GameObject last;
        UnityEngine.UI.Selectable lastSelectable;
        bool lastReady;
        public static int Resynced;

        internal static void Install(string[] args)
        {
            string mode = RubFlags.Value(args, "-rub-ui-select", "on", "on");
            Debug.Log("RUB_UISELECT " + mode);
            if (mode != "on") return;
            var go = new GameObject("RubSelectionResync");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideInHierarchy;
            go.AddComponent<SelectionResync>();
        }

        void LateUpdate()
        {
            UnityEngine.EventSystems.EventSystem events = UnityEngine.EventSystems.EventSystem.current;
            GameObject selected = events == null ? null : events.currentSelectedGameObject;
            if (selected != last)
            {
                lastSelectable = selected == null ? null : selected.GetComponent<UnityEngine.UI.Selectable>();
                if (lastSelectable != null && !Plain(lastSelectable.GetType())) lastSelectable = null;
            }
            UnityEngine.UI.Selectable selectable = lastSelectable;
            bool ready = selectable != null && selectable.isActiveAndEnabled && selectable.IsInteractable();
            if (ready && (selected != last || !lastReady))
            {
                selectable.OnSelect(new UnityEngine.EventSystems.BaseEventData(events));
                if (++Resynced <= 20) Debug.Log("RUB_UISELECT " + Hierarchy.Full(selected.transform) + (selected != last ? "" : " (became interactable)"));
            }
            last = selected;
            lastReady = ready;
        }

        static bool Plain(Type type)
        {
            bool result;
            if (plain.TryGetValue(type, out result)) return result;
            MethodInfo method = type.GetMethod("OnSelect", new[] { typeof(UnityEngine.EventSystems.BaseEventData) });
            result = method != null && method.DeclaringType == typeof(UnityEngine.UI.Selectable);
            plain[type] = result;
            return result;
        }
    }

    public class Bugs : MonoBehaviour
    {
        static bool probe;

        static bool pdTest, hurtShots, swapDistortion, popup;
        int hurtFrames = -1, hurtShotCount, lastHurtScene = -1;
        string lastPlayerState;

        // -rub-bugs-hurt-shots: screenshots of the 3 frames after the player is hurt (LittleGirl_Hurt_FX's full-screen frame);
        // -rub-bugs-swap-distortion: UI_Distortion onto UI/Default at run time first (what bug_rules.py does in the data).
        System.Collections.IEnumerator Freeze()
        {
            float scale = Time.timeScale;
            Time.timeScale = 0f;
            yield return new WaitForSecondsRealtime(4f);
            Time.timeScale = scale;
            Debug.Log("RUB_BUGS hurt unfreeze f" + Time.frameCount);
        }

        void HurtWatch(Component player)
        {
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
            if (swapDistortion && scene != lastHurtScene)
            {
                lastHurtScene = scene;
                Shader ui = Shader.Find("UI/Default");
                int n = 0;
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                    if (m.name == "UI_Distortion" && ui != null && m.shader != ui) { m.shader = ui; n++; }
                Debug.Log("RUB_BUGS swapped " + n + " UI_Distortion materials onto " + (ui == null ? "(no UI/Default)" : ui.name));
            }
            string state = "" + Get(player, "state");
            if (state == "Hurting" && lastPlayerState != "Hurting" && hurtShotCount < 12) hurtFrames = 0;
            lastPlayerState = state;
            if (hurtFrames < 0) return;
            if (swapDistortion && hurtFrames == 0)
            {
                Shader ui = Shader.Find("UI/Default");
                foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                    if (m.name == "UI_Distortion" && ui != null && m.shader != ui) m.shader = ui;
            }
            // ScreenCapture gives black images on the PS Vita: freeze the game 4 s on the hurt's 2nd frame instead, for
            // an emulator screenshot (RUB_BUGS hurt freeze lines say when).
            if (hurtFrames == 1)
            {
                Debug.Log("RUB_BUGS hurt freeze " + hurtShotCount + " f" + Time.frameCount);
                StartCoroutine(Freeze());
            }
            hurtShotCount++;
            if (++hurtFrames >= 2) hurtFrames = -1;
        }

        public static void Install(string[] args)
        {
            RootMotion.Configure(args);
            TimelineRoot.Configure(args);
            BugsWatch.Install(args);
            RippleGrab.Install(args);
            ParticleSortModes.Install(args);
            SelectionResync.Install(args);
            pdTest =RubFlags.Has(args, "-rub-bugs-pd-test");
            popup = RubFlags.Has(args, "-rub-bugs-popup");
            hurtShots = RubFlags.Has(args, "-rub-bugs-hurt-shots");
            swapDistortion = RubFlags.Has(args, "-rub-bugs-swap-distortion");
            probe = RubFlags.Has(args, "-rub-bugs-probe") || pdTest || hurtShots || swapDistortion;
            if (!probe) return;
            var go = new GameObject("RubBugsProbe");
            DontDestroyOnLoad(go);
            go.AddComponent<Bugs>();
            Debug.Log("RUB_BUGS probe on");
        }

        static Type gamePlayCore, dimonCore, motionRebind;
        int lastScene = -1;
        float nextCensus;
        int dashFrames;

        static object Get(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            Type type = target as Type ?? target.GetType();
            object self = target is Type ? null : target;
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null) return property.GetValue(self, null);
            FieldInfo field = type.GetField(name, flags);
            return field != null ? field.GetValue(self) : null;
        }

        static string Root(Animator a)
        {
            if (a == null) return "anim=null";
            AnimatorStateInfo s = a.GetCurrentAnimatorStateInfo(0);
            return "anim=" + a.name + " lpos=" + a.transform.localPosition.ToString("F3") + " lscale=" + a.transform.localScale.ToString("F2") + " en=" + a.isActiveAndEnabled + " cull=" + a.cullingMode + " upd=" + a.updateMode + " root=" + a.hasRootMotion +
                   " apply=" + a.applyRootMotion + " human=" + a.isHuman + " init=" + a.isInitialized + " vel=" + a.velocity.ToString("F3") +
                   " dpos=" + a.deltaPosition.ToString("F4") + " state=" + s.fullPathHash + "/" + s.shortNameHash + " t=" + s.normalizedTime.ToString("F3") +
                   " len=" + s.length.ToString("F3") + " speed=" + a.speed + "x" + s.speed + " clips=" + a.GetCurrentAnimatorClipInfoCount(0) +
                   (a.GetCurrentAnimatorClipInfoCount(0) > 0 ? ":" + a.GetCurrentAnimatorClipInfo(0)[0].clip.name : "");
        }

        static GameObject proxy;

        // Does AnimationClip.SampleAnimation on a bare proxy give the root curve? (root motion emulation without tables)
        static void SampleTest(Animator a)
        {
            if (a == null || a.GetCurrentAnimatorClipInfoCount(0) == 0) return;
            AnimationClip clip = a.GetCurrentAnimatorClipInfo(0)[0].clip;
            if (proxy == null)
            {
                proxy = new GameObject("RubRootProxy");
                proxy.hideFlags = HideFlags.HideAndDontSave;
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string text = "";
            for (int i = 0; i <= 8; i++)
            {
                float t = clip.length * i / 8f;
                proxy.transform.localPosition = new Vector3(-99f, -99f, -99f);
                clip.SampleAnimation(proxy, t);
                text += " " + t.ToString("F3") + ":" + proxy.transform.localPosition.ToString("F3");
            }
            Debug.Log("RUB_BUGS sample " + clip.name + " len=" + clip.length + " loop=" + clip.isLooping + " legacy=" + clip.legacy + " 9 samples " +
                      (watch.Elapsed.TotalMilliseconds).ToString("F3") + " ms:" + text + " proxyActive=" + proxy.activeSelf);
            proxy.SetActive(true);
        }

        static string Actor(object actor)
        {
            if (actor == null) return " actor=null";
            return " actor.en=" + Get(actor, "enable") + " actor.vel=" + Get(actor, "velocity") + " target=" + Get(actor, "target") +
                   " adir=" + Get(actor, "animationDirection") + " mscale=" + Get(actor, "MovementScale");
        }

        // [E]: every loaded shader the GPU can't run (isSupported false: Unity draws its error shader, magenta), with
        // the renderers in the scene using it.
        static void ShaderCensus()
        {
            var bad = new HashSet<Shader>();
            foreach (Shader sh in Resources.FindObjectsOfTypeAll<Shader>())
                if (!sh.isSupported) bad.Add(sh);
            string names = "";
            foreach (Shader sh in bad) names += sh.name + "; ";
            Debug.Log("RUB_BUGS shaders: " + bad.Count + " unsupported of " + Resources.FindObjectsOfTypeAll<Shader>().Length + " loaded: " + names);
            int shown = 0;
            foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
                if (m.shader == null || bad.Contains(m.shader) || m.shader.name.Contains("Error"))
                    if (shown++ < 40) Debug.Log("RUB_BUGS bad material " + m.name + " shader=" + (m.shader == null ? "null" : m.shader.name));
            foreach (Renderer r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r.gameObject.scene.name == null) continue;
                foreach (Material m in r.sharedMaterials)
                    if (m != null && (m.shader == null || bad.Contains(m.shader) || m.shader.name.Contains("Error")))
                        if (shown++ < 80) Debug.Log("RUB_BUGS bad renderer " + Path(r.transform) + " active=" + r.gameObject.activeInHierarchy + " mat=" + m.name + " shader=" + (m.shader == null ? "null" : m.shader.name));
            }
        }

        static string Path(Transform t)
        {
            string p = t.name;
            for (Transform u = t.parent; u != null; u = u.parent) p = u.name + "/" + p;
            return p;
        }

        static Type sliceCore;
        static bool lastSlice;
        static int sliceFrames = -1;
        static int shotCount;

        static void SliceWatch()
        {
            if (sliceCore == null)
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    sliceCore = sliceCore ?? assembly.GetType("SliceScreenCore", false);
            bool active = Equals(Get(sliceCore, "IsSliceActive"), true);
            if (active != lastSlice)
            {
                lastSlice = active;
                sliceFrames = 0;
                Debug.Log("RUB_BUGS slice " + (active ? "ON" : "off") + " f" + Time.frameCount);
            }
            if (sliceFrames < 0 || sliceFrames > 3) return;
            foreach (Camera c in Camera.allCameras)
            {
                RenderTexture t = c.targetTexture;
                Debug.Log("RUB_BUGS cam f" + Time.frameCount + " +" + sliceFrames + " " + Path(c.transform) + " depth=" + c.depth + " target=" +
                          (t == null ? "screen" : t.name + " " + t.width + "x" + t.height + " " + t.format + " created=" + t.IsCreated()) +
                          " rect=" + c.rect + " pix=" + c.pixelRect + " clear=" + c.clearFlags + " bg=" + c.backgroundColor + " mask=" + c.cullingMask);
            }
            if (active && shotCount < 9)
            {
                ScreenCapture.CaptureScreenshot("ux0:data/rub/slice" + shotCount + ".png");
                shotCount++;
            }
            sliceFrames++;
        }

        // -rub-bugs-pd-test (TutorialLevel): once the training dummy is out, the tutorial's own tree is stopped and the dummy
        // kept on lesson 3's type (ShootPerfectDodgeProjectile): its wind-up, then the swing when the player dashes; a
        // PerfectDashing state is what lesson 3's first step waits for.
        static Type tutorialSystem, treeComponent;
        float pdSince = -1f;
        int pdCount;
        string lastState;

        void PerfectDodgeTest()
        {
            if (tutorialSystem == null)
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    tutorialSystem = tutorialSystem ?? assembly.GetType("TutorialSystem", false);
                    treeComponent = treeComponent ?? assembly.GetType("BehaviourTreeComponent", false);
                }
            if (tutorialSystem == null) return;
            var ts = FindObjectOfType(tutorialSystem) as Component;
            if (ts == null) return;
            var dummy = Get(ts, "trainingDummy") as Component;
            object play = Get(gamePlayCore, "Instance");
            var player = Get(play, "player") as Component;
            if (dummy == null || player == null || !dummy.gameObject.activeInHierarchy) return;
            // the tutorial's tree runs until the player has walked up to the dummy (it opens the training area)
            if (pdSince < 0f && Vector2.Distance(player.transform.position, dummy.transform.position) > 7f) return;
            if (pdSince < 0f)
            {
                if (popup)  // [A]: lesson 2's pop-up (its video area) shown for a screenshot
                {
                    var steps = Get(ts, "focusTeachingSteps") as Array;
                    var first = steps != null && steps.Length > 0 ? steps.GetValue(0) as GameObject : null;
                    if (first != null) first.SetActive(true);
                    Debug.Log("RUB_BUGS pd-test: focus pop-up " + (first != null ? first.name + " shown" : "not found"));
                }
                pdSince = Time.time;
                var tree = ts.GetComponent(treeComponent) as Behaviour;
                if (tree != null) tree.enabled = false;
                Debug.Log("RUB_BUGS pd-test: tutorial tree " + (tree != null ? "stopped" : "not found") + ", dummy " + dummy.name + " at " + dummy.transform.position + ", player at " + player.transform.position);
            }
            FieldInfo type = dummy.GetType().GetField("trainingType");
            type.SetValue(dummy, Enum.ToObject(type.FieldType, 2));
            object level = Get(play, "levelManager");
            foreach (string name in new[] { "enableDash", "enableControlMove", "enableControlTurn", "enableAiming" })
            {
                var go = Get(level, name) as GameObject;
                if (go != null && !go.activeSelf) go.SetActive(true);
            }
            string state = "" + Get(player, "state");
            if (state != lastState)
            {
                Debug.Log("RUB_BUGS pd-test f" + Time.frameCount + " player " + lastState + " -> " + state + " at " + player.transform.position.ToString("F2") +
                          " dummy at " + dummy.transform.position.ToString("F2") + " dist " + Vector2.Distance(player.transform.position, dummy.transform.position).ToString("F2") +
                          " hp " + Get(player, "HP"));
                if (state == "PerfectDashing") Debug.Log("RUB_BUGS pd-test PERFECT DODGE " + (++pdCount));
                lastState = state;
            }
        }

        void Update()
        {
            if (pdTest) PerfectDodgeTest();
            try
            {
                if (gamePlayCore == null)
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        gamePlayCore = gamePlayCore ?? assembly.GetType("GamePlayCore", false);
                        dimonCore = dimonCore ?? assembly.GetType("DimonCore", false);
                        motionRebind = motionRebind ?? assembly.GetType("AnimationMotionRebind", false);
                    }
                int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
                if (scene != lastScene)
                {
                    lastScene = scene;
                    nextCensus = Time.unscaledTime + 8f;
                }
                if (nextCensus > 0f && Time.unscaledTime > nextCensus && motionRebind != null)
                {
                    nextCensus = 0f;
                    int n = 0, root = 0;
                    foreach (UnityEngine.Object o in FindObjectsOfType(motionRebind))
                    {
                        var c = (Component)o;
                        Animator a = c.GetComponent<Animator>();
                        n++;
                        if (a != null && a.hasRootMotion) root++;
                        if (n <= 12) Debug.Log("RUB_BUGS rebind " + c.name + " " + Root(a));
                    }
                    Debug.Log("RUB_BUGS census scene " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + ": " + n + " AnimationMotionRebind, " + root + " with hasRootMotion");
                    ShaderCensus();
                }
                SliceWatch();
                object play = Get(gamePlayCore, "Instance");
                var player = Get(play, "player") as Component;
                if (player != null && (hurtShots || swapDistortion)) HurtWatch(player);
                if (player != null)
                {
                    string state = "" + Get(player, "state");
                    bool dash = state == "Dash" || state == "PerfectDashing";
                    dashFrames = dash ? dashFrames + 1 : 0;
                    if (dash && dashFrames <= 40)
                    {
                        var body = player.GetComponent<Rigidbody2D>();
                        if (dashFrames == 2) SampleTest(Get(player, "animator") as Animator);
                        Debug.Log("RUB_BUGS dash f" + Time.frameCount + " n" + dashFrames + " dt=" + Time.deltaTime.ToString("F4") + " pos=" + player.transform.position.ToString("F3") +
                                  " rb=" + (body == null ? "none" : body.velocity.ToString("F3") + " sim=" + body.simulated + " type=" + body.bodyType) + " " +
                                  Root(Get(player, "animator") as Animator) + Actor(Get(player, "actor")) + " pdfc=" + Get(player, "perfectDashFrameCount"));
                    }
                }
                if (dimonCore != null && Time.frameCount % 3 == 0)
                    foreach (UnityEngine.Object o in FindObjectsOfType(dimonCore))
                    {
                        var d = (Component)o;
                        object ac = Get(d, "animatorController");
                        object cur = Get(ac, "currentAnimation");
                        string c = "" + cur;
                        if (c != "Special01" && c != "Special02" && c != "Attack01") continue;
                        object actor = Get(d, "actor");
                        Animator a = actor == null ? null : Get(actor, "animator") as Animator;
                        Debug.Log("RUB_BUGS dimon f" + Time.frameCount + " " + d.name + " cur=" + c + " type=" + Get(d, "trainingType") + " pos=" + d.transform.position.ToString("F3") +
                                  " over=" + Get(ac, "isTimeOverCurrentAnimationLength") + " " + Root(a) + Actor(actor) +
                                  " player=" + (player == null ? "none" : player.transform.position.ToString("F3") + " " + Get(player, "state")));
                    }
            }
            catch (Exception e)
            {
                Debug.Log("RUB_BUGS failed: " + e.GetType().Name + " " + e.Message);
                enabled = false;
            }
        }
    }
}

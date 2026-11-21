using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

// timing (2026-11-22): what Unity's own Animator.velocity does under Time.timeScale, the question behind the arena
// throws. Actor.OnRebindAnimatorVelocity multiplies Animator.velocity by 1 / Time.timeScale; RubCompat.RootMotion
// emulates the velocity (Unity 2018.2 gives these Avatar-less Animators none). Whether the game's factor is a fix for a
// velocity that shrinks with the time scale, or a boost for one in game time, decides what the emulation must return.
//   -rub-rm-native-test <clip> [after s]   after s seconds (default 20) in a scene: a new top-level object with an Animator,
//       a generic Avatar (AvatarBuilder, root node "") and the loaded clip of that name in a PlayableGraph (game time); the
//       scene's TimeScaleManagers off; Time.timeScale 1, 0.5, 0.1, 0.02, 1 for 1.5 s of real time each; RUB_RMTEST lines:
//       per frame the native velocity, deltaPosition / deltaTime and / unscaledDeltaTime, then per phase the means.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public class RootMotionTest : MonoBehaviour
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        static string clipName;
        static float after = 20f;
        static readonly float[] Scales = { 1f, 0.5f, 0.1f, 0.02f, 1f };

        internal static void Install(string[] args)
        {
            clipName = RubFlags.Value(args, "-rub-rm-native-test");
            if (clipName == null) return;
            after = RubFlags.NumberAt(args, "-rub-rm-native-test", 2, 20f);
            var go = new GameObject("RubRootMotionTest");
            DontDestroyOnLoad(go);
            go.AddComponent<RootMotionTest>();
            Debug.Log("RUB_RMTEST armed: clip " + clipName + " after " + after.ToString(Inv) + " s");
        }

        float started = -1f, phaseStart;
        int phase = -1, frames;
        Animator animator;
        PlayableGraph graph;
        Vector3 sumVel, sumGame, sumReal;
        float sumDt;
        RootMotionTestMove mover;

        void Update()
        {
            if (started < 0f) { started = Time.realtimeSinceStartup; return; }
            float now = Time.realtimeSinceStartup;
            if (phase < 0)
            {
                if (now - started < after) return;
                if (!Begin()) { enabled = false; return; }
                phase = 0;
                phaseStart = now;
                Time.timeScale = Scales[0];
                return;
            }
            if (now - phaseStart < 1.5f) return;
            Report();
            phase++;
            if (phase >= Scales.Length)
            {
                Debug.Log("RUB_RMTEST done");
                graph.Destroy();
                Destroy(animator.gameObject);
                Time.timeScale = 1f;
                enabled = false;
                return;
            }
            phaseStart = now;
            Time.timeScale = Scales[phase];
        }

        bool Begin()
        {
            AnimationClip clip = null;
            foreach (AnimationClip c in Resources.FindObjectsOfTypeAll<AnimationClip>())
                if (c.name == clipName) { clip = c; break; }
            if (clip == null) { Debug.Log("RUB_RMTEST no loaded clip named " + clipName); return false; }
            // the game's TimeScaleManager writes Time.timeScale every frame
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = a.GetType("TimeScaleManager", false);
                if (t == null) continue;
                foreach (UnityEngine.Object o in FindObjectsOfType(t)) ((Behaviour)o).enabled = false;
            }
            var go = new GameObject("RubRMTestBody");
            go.transform.position = new Vector3(5000f, 5000f, 0f);  // away from everything
            animator = go.AddComponent<Animator>();
            Avatar avatar = AvatarBuilder.BuildGenericAvatar(go, "");
            animator.avatar = avatar;
            animator.applyRootMotion = true;
            mover = go.AddComponent<RootMotionTestMove>();
            mover.test = this;
            AnimationPlayableUtilities.PlayClip(animator, clip, out graph);
            Debug.Log("RUB_RMTEST start clip " + clip.name + " length " + clip.length.ToString("F3", Inv) + " loop " + clip.isLooping + " legacy " + clip.legacy +
                      " avatar valid " + avatar.isValid + " hasRootMotion " + animator.hasRootMotion + " graph update " + graph.GetTimeUpdateMode() +
                      " maximumDeltaTime " + Time.maximumDeltaTime.ToString("F3", Inv));
            return true;
        }

        // RootMotionTestMove.OnAnimatorMove, after each animation step
        internal void Moved(Animator a)
        {
            if (phase < 0) return;
            Vector3 v = a.velocity, d = a.deltaPosition;
            float dt = Time.deltaTime, udt = Time.unscaledDeltaTime;
            frames++;
            sumVel += v * udt;  // weighted by real time
            sumGame += d;
            sumReal += d;
            sumDt += udt;
            if (frames % 10 == 1)
                Debug.Log("RUB_RMTEST f" + Time.frameCount + " ts=" + Time.timeScale.ToString("F3", Inv) + " vel=" + v.ToString("F3") + " dpos=" + d.ToString("F4") +
                          " dt=" + dt.ToString("F4", Inv) + " udt=" + udt.ToString("F4", Inv) + " dpos/dt=" + (dt > 0f ? (d / dt).ToString("F3") : "na") +
                          " dpos/udt=" + (udt > 0f ? (d / udt).ToString("F3") : "na") + " root=" + a.hasRootMotion);
            a.transform.position += d;
        }

        void Report()
        {
            float gameTime = sumDt * Time.timeScale;
            Debug.Log("RUB_RMTEST phase ts=" + Time.timeScale.ToString("F3", Inv) + " frames=" + frames + " real=" + sumDt.ToString("F3", Inv) +
                      " mean vel=" + (sumDt > 0f ? (sumVel / sumDt).ToString("F3") : "na") +
                      " moved/real s=" + (sumDt > 0f ? (sumReal / sumDt).ToString("F3") : "na") +
                      " moved/game s=" + (gameTime > 0f ? (sumGame / gameTime).ToString("F3") : "na"));
            frames = 0;
            sumVel = sumGame = sumReal = Vector3.zero;
            sumDt = 0f;
        }
    }

    public class RootMotionTestMove : MonoBehaviour
    {
        internal RootMotionTest test;

        void OnAnimatorMove()
        {
            if (test != null) test.Moved(GetComponent<Animator>());
        }
    }
}

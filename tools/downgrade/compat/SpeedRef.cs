using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

// timing (2026-11-22, the user's request): what the game DOES per real second, not what its clocks say. The user saw
// the console run fast; GameSpeed.cs compares the clocks, this compares the player's run with her movement data.
//   -rub-speedtest   with -rub-autoplay walk: the walk's legs become straight runs, 3 s right, 3 s left, full stick, no
//                    dash or attack. From 1.2 s into a leg (MovementAction's acceleration is over by then) to 2.9 s, per
//                    frame: the player's position, the process clock (Stopwatch: sceKernelGetProcessTime on the PS Vita),
//                    the sum of Time.deltaTime, and her Animator's state time. Per leg:
//   RUB_SPEEDREF run expected=<PlayerAttr.moveSpeed, u/s> measured=<u per process-clock s> ratio=<measured/expected>
//       game=<u per game s> real=<s> ts=<lowest timeScale> clip=<state>
//   RUB_SPEEDREF anim expected=1 measured=<clip seconds played per real second / (state speed x multiplier x
//       Animator.speed)> ratio=<the same>
//   and after 6 legs a 'RUB_SPEEDREF summary' with the medians. A leg that a wall stops (measured under half the
//   expected) is logged 'blocked' and left out. 1.0 is real time; above 1 the game runs fast.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    static class SpeedRef
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        internal static readonly bool On = RubFlags.Has(ProbeFiles.Args, "-rub-speedtest");
        const float Leg = 3f, From = 1.2f, To = 2.9f;

        static int leg = -1, legs;
        static bool measuring, reported;
        static long startTicks;
        static Vector3 startPos;
        static double game;
        static float minScale, startNt, lastNt;
        static int startHash, lastHash;
        static float stateFactor;
        static string clip;
        static readonly List<float> runs = new List<float>(), anims = new List<float>();

        static object Get(object target, string name)
        {
            if (target == null) return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo p = target.GetType().GetProperty(name, flags);
            if (p != null) return p.GetValue(target, null);
            FieldInfo f = target.GetType().GetField(name, flags);
            return f != null ? f.GetValue(target) : null;
        }

        static float Expected(Component player)
        {
            object attr = Get(player, "Attr");
            object speed = Get(attr, "moveSpeed");
            return speed is float ? (float)speed : -1f;
        }

        // Autoplay.Walk with -rub-speedtest: the stick for this frame, t = seconds in the walk phase.
        internal static Vector2 Stick(Component player, float t)
        {
            int now = (int)(t / Leg);
            float into = t - now * Leg;
            if (now != leg)
            {
                if (measuring) End(player);
                leg = now;
            }
            if (player != null)
            {
                var animator = Get(player, "animator") as Animator;
                if (!measuring && into >= From && into < To) Begin(player, animator);
                else if (measuring && into >= To) End(player);
                else if (measuring) Sample(animator);
            }
            return new Vector2(leg % 2 == 0 ? 1f : -1f, 0f);
        }

        static void Begin(Component player, Animator animator)
        {
            measuring = true;
            startTicks = clock.ElapsedTicks;
            startPos = player.transform.position;
            game = 0;
            minScale = Time.timeScale;
            startHash = lastHash = 0;
            if (animator != null && animator.isActiveAndEnabled)
            {
                AnimatorStateInfo s = animator.GetCurrentAnimatorStateInfo(0);
                startHash = lastHash = s.fullPathHash;
                startNt = lastNt = s.normalizedTime;
                stateFactor = s.length > 0f ? s.length / Mathf.Max(1e-4f, s.speed * s.speedMultiplier * animator.speed) : 0f;
                AnimatorClipInfo[] clips = animator.GetCurrentAnimatorClipInfo(0);
                clip = clips.Length > 0 && clips[0].clip != null ? clips[0].clip.name : "-";
            }
        }

        static void Sample(Animator animator)
        {
            game += Time.deltaTime;
            minScale = Mathf.Min(minScale, Time.timeScale);
            if (animator == null || !animator.isActiveAndEnabled || startHash == 0) return;
            AnimatorStateInfo s = animator.GetCurrentAnimatorStateInfo(0);
            if (s.fullPathHash != startHash) { startHash = 0; return; }  // another state: no animation number for this leg
            lastNt = s.normalizedTime;
        }

        static void End(Component player)
        {
            // this frame's animation time too, or the window's real time is a frame longer than its clip time (2 % at 30 fps)
            if (player != null) Sample(Get(player, "animator") as Animator);
            measuring = false;
            double real = (clock.ElapsedTicks - startTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (player == null || real < 0.5) return;
            float moved = Mathf.Abs(player.transform.position.x - startPos.x);
            float expected = Expected(player);
            float measured = (float)(moved / real);
            bool blocked = expected > 0f && measured < 0.5f * expected;
            float ratio = expected > 0f ? measured / expected : -1f;
            Debug.Log("RUB_SPEEDREF run expected=" + expected.ToString("F3", Inv) + " measured=" + measured.ToString("F3", Inv) +
                      " ratio=" + ratio.ToString("F3", Inv) + " game=" + (game > 0 ? (moved / game).ToString("F3", Inv) : "na") +
                      " real=" + real.ToString("F2", Inv) + " ts=" + minScale.ToString("F2", Inv) + " clip=" + clip + " leg=" + leg +
                      (blocked ? " blocked" : "") + (minScale < 1f ? " slowed" : ""));
            if (!blocked && minScale >= 1f && ratio > 0f) runs.Add(ratio);
            if (startHash != 0 && stateFactor > 0f)
            {
                float anim = (float)((lastNt - startNt) * stateFactor / real);
                Debug.Log("RUB_SPEEDREF anim expected=1 measured=" + anim.ToString("F3", Inv) + " ratio=" + anim.ToString("F3", Inv) + " clip=" + clip + " leg=" + leg);
                if (minScale >= 1f) anims.Add(anim);
            }
            if (++legs >= 6 && !reported)
            {
                reported = true;
                Debug.Log("RUB_SPEEDREF summary run ratio=" + Median(runs) + " (" + runs.Count + " legs) anim ratio=" + Median(anims) + " (" + anims.Count + " legs)");
            }
        }

        static string Median(List<float> values)
        {
            if (values.Count == 0) return "na";
            var sorted = new List<float>(values);
            sorted.Sort();
            return sorted[sorted.Count / 2].ToString("F3", Inv);
        }
    }
}

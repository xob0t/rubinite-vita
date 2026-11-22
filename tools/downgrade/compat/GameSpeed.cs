using System;
using System.Text;
using UnityEngine;

// timing (2026-11-22): does the game's time keep pace with real time? The user saw everything run fast on the console
// during test runs. Each heartbeat (Diag) gets the game's clocks against two clocks Unity doesn't own:
//   the process clock (Stopwatch: sceKernelGetProcessTime on the PS Vita, libil2cpp os/PSP2/Time.cpp), read every frame,
//   and the real-time clock (DateTime.UtcNow: sceRtcGetCurrentTick), read once a beat.
// Fields, over the beat:
//   speed=   game seconds (the sum of Time.deltaTime) per process-clock second, over the frames at time scale 1 (this
//            frame's and the last's): 1.000 when the game keeps real time; the runner fails a fight beyond 3 %.
//   speedS=  the process-clock seconds those frames took (the weight of speed=)
//   uspeed=  the sum of Time.unscaledDeltaTime per process-clock second, all frames (Unity's frame clock)
//   ts=      the mean time scale, weighted by real time
//   unity=   Time.realtimeSinceStartup seconds per process-clock second
//   rtc=     process-clock seconds per real-time-clock second (na where the RTC doesn't move: Vita3K)
//   steps=   FixedUpdates per game second at time scale 1 (the fixed step's rate: 62.5 at the game's 0.016 s)
//   clamped= frames whose unscaled delta Unity clamped to maximumDeltaTime (each loses game time; those over 1 s, a
//            load's stall, are left out of speed=, the shorter ones count: -rub-max-step 0.1's are a speed change)
//   gtime=   Time.time, utime= Time.unscaledTime (absolute, for comparisons across beats and logs)
// The RUB_FRAMES lines (Autoplay.cs FrameStats, MultiRun.cs: scene, fight, A/B segments and sets) carry speed= and
// speedS= of their own frames (Window).
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class GameSpeed
    {
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        // A frame-time window's game and real seconds at time scale 1 (RUB_FRAMES' speed=).
        internal sealed class Window
        {
            internal double game, real;

            internal void Add() { double g, r; Sample(out g, out r); game += g; real += r; }
            internal void Merge(Window other) { game += other.game; real += other.real; }
            internal void Clear() { game = real = 0; }

            internal void Append(StringBuilder line)
            {
                if (real <= 0) return;
                line.Append(" speed=").Append((game / real).ToString("F3", Inv)).Append(" speedS=").Append(real.ToString("F1", Inv));
            }
        }

        static long lastTicks = -1;
        static float lastScale = 1f;
        static int sampledFrame = -1;
        static double frameGame, frameReal;
        // the beat's sums
        static double game1, real1, unscaled, real, scaled;
        static int steps1, clampedFrames;
        // the beat's start
        static long beatTicks;
        static float beatUnity;
        static DateTime beatRtc;
        static bool begun;

        static double Seconds(long ticks) { return ticks / (double)System.Diagnostics.Stopwatch.Frequency; }

        // This frame's game and process-clock seconds, 0 and 0 unless this frame and the last ran at time scale 1. The first
        // call in a frame reads the clock (Diag.Update, MultiRun.Update, FrameStats: whichever comes first, every frame).
        internal static void Sample(out double game, out double realS)
        {
            int frame = Time.frameCount;
            if (frame != sampledFrame)
            {
                sampledFrame = frame;
                long now = clock.ElapsedTicks;
                if (!begun) Begin(now);
                float scale = Time.timeScale;
                frameGame = frameReal = 0;
                if (lastTicks >= 0)
                {
                    double interval = Seconds(now - lastTicks);
                    real += interval;
                    unscaled += Time.unscaledDeltaTime;
                    scaled += interval * scale;
                    if (scale == 1f && lastScale == 1f && interval <= 1.0)  // a load's stall (over 1 s) is in clamped=, not speed=
                    {
                        frameReal = interval;
                        frameGame = Time.deltaTime;
                        real1 += interval;
                        game1 += Time.deltaTime;
                    }
                    if (Time.unscaledDeltaTime >= Time.maximumDeltaTime - 1e-4f) clampedFrames++;
                }
                lastTicks = now;
                lastScale = scale;
            }
            game = frameGame;
            realS = frameReal;
        }

        // Diag.Update, once a frame.
        public static void Frame()
        {
            double g, r;
            Sample(out g, out r);
        }

        // Diag.FixedUpdate: the steps at time scale 1.
        public static void Step()
        {
            if (Time.timeScale == 1f) steps1++;
        }

        static void Begin(long now)
        {
            begun = true;
            beatTicks = now;
            beatUnity = Time.realtimeSinceStartup;
            beatRtc = DateTime.UtcNow;
            game1 = real1 = unscaled = real = scaled = 0;
            steps1 = clampedFrames = 0;
        }

        // Diag.Beat: the fields, then a new beat.
        public static void Beat(StringBuilder line)
        {
            long now = clock.ElapsedTicks;
            DateTime rtc = DateTime.UtcNow;
            double sw = Seconds(now - beatTicks);
            double rtcS = (rtc - beatRtc).TotalSeconds;
            double unity = Time.realtimeSinceStartup - beatUnity;
            line.Append(" speed=").Append(real1 > 0 ? (game1 / real1).ToString("F3", Inv) : "na");
            line.Append(" speedS=").Append(real1.ToString("F1", Inv));
            line.Append(" uspeed=").Append(real > 0 ? (unscaled / real).ToString("F3", Inv) : "na");
            line.Append(" ts=").Append(real > 0 ? (scaled / real).ToString("F3", Inv) : "na");
            line.Append(" unity=").Append(sw > 0 ? (unity / sw).ToString("F3", Inv) : "na");
            line.Append(" rtc=").Append(rtcS > 0 ? (sw / rtcS).ToString("F3", Inv) : "na");
            line.Append(" steps=").Append(game1 > 0 ? (steps1 / game1).ToString("F1", Inv) : "na");
            line.Append(" clamped=").Append(clampedFrames);
            line.Append(" gtime=").Append(Time.time.ToString("F1", Inv));
            line.Append(" utime=").Append(Time.unscaledTime.ToString("F1", Inv));
            Begin(now);
        }
    }
}

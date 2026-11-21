using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEngine.Experimental.LowLevel;

// Where the engine's frame goes. The console has no sampling profiler, and the heartbeat's ms= is the whole
// frame: with a few hundred sprites on screen it passes 16.7 ms, and the game's own code (compat/Prof.cs) is
// 3 ms of it. -rub-phases puts a timestamp between every step of Unity's player loop (PlayerLoop: its
// Initialization, EarlyUpdate, FixedUpdate, PreUpdate, Update, PreLateUpdate and PostLateUpdate, and each one's
// steps, such as Update.ScriptRunBehaviourUpdate, the game's Updates, or PostLateUpdate.FinishFrameRendering,
// the cameras' rendering), and each heartbeat logs the steps that took the most, in ms per frame (RUB_PHASES).
// "(between frames)" is the time from the loop's last step to the next frame's first: the wait for vsync, if
// the engine's present step doesn't wait itself.
//
// UniTask (PlayerLoopHelper) and the game set loops of their own, through the shim of PlayerLoop.SetPlayerLoop
// (compat/Unity6.cs), which keeps the loop they set as the current one and hands Unity Instrument's copy of it:
// every loop anyone sets gets the markers, and nobody sees them (GetCurrentPlayerLoop gives back the loop without
// them, which UniTask and the game look their phases up in). UniTask's runners are steps of their phases, so
// they are timed one by one (Update.UniTaskLoopRunnerUpdate, ...). A step keeps its index, so its sums survive
// a new loop being set.
//   -rub-phases   the RUB_PHASES lines (with -rub-heartbeat)
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Phases
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static readonly List<string> names = new List<string>();
        static readonly Dictionary<string, PlayerLoopSystem> markers = new Dictionary<string, PlayerLoopSystem>();
        static long[] sums = new long[0];
        static int current = -1, loops;
        static long last;
        static bool? enabled;

        static bool Enabled
        {
            get
            {
                if (!enabled.HasValue) enabled = RubFlags.Has(ProbeFiles.Args, "-rub-phases");
                return enabled.Value;
            }
        }

        // -rub-profile-log <path> <s> <frames>: Unity's own profiler (a development player's) recorded into <path>.raw for
        // <frames> frames, from s seconds after the scene -rub-scene loads (else after the first scene) started. The 2018.2
        // editor reads it: work/memperf/ProfProject's ProfDump (ProfilerDriver.LoadProfile) sums each sample's time and
        // GC allocations by its path in the hierarchy, which says which script's Update allocates what (memperf).
        static string profileLog;
        static float profileAfter;
        static int profileFrames, profileStart = -1;
        static string profileScene;

        internal static void ProfileLog()
        {
            if (profileStart < 0)
            {
                string active = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if ((profileScene != null ? active != profileScene : UnityEngine.Time.frameCount < 10) || UnityEngine.Time.timeSinceLevelLoad < profileAfter)
                    return;
                UnityEngine.Profiling.Profiler.logFile = profileLog;
                UnityEngine.Profiling.Profiler.enableBinaryLog = true;
                UnityEngine.Profiling.Profiler.enabled = true;
                profileStart = UnityEngine.Time.frameCount;
                UnityEngine.Debug.Log("RUB_PROFILE recording " + profileFrames + " frames into " + profileLog + ".raw (profiler supported: " +
                                      UnityEngine.Profiling.Profiler.supported + ")");
            }
            else if (profileFrames > 0 && UnityEngine.Time.frameCount - profileStart >= profileFrames)
            {
                UnityEngine.Profiling.Profiler.enabled = false;
                UnityEngine.Profiling.Profiler.enableBinaryLog = false;
                UnityEngine.Profiling.Profiler.logFile = "";
                profileFrames = 0;
                UnityEngine.Debug.Log("RUB_PROFILE done");
            }
        }

        // From Diag: the current loop set again, so that it has the markers even if nobody set one before.
        internal static void Install(string[] args)
        {
            profileLog = RubFlags.Value(args, "-rub-profile-log");
            if (profileLog != null)
            {
                profileAfter = RubFlags.NumberAt(args, "-rub-profile-log", 2, 10f);
                profileFrames = (int)RubFlags.NumberAt(args, "-rub-profile-log", 3, 300f);
                profileScene = RubFlags.Value(args, "-rub-scene");
                var logger = new UnityEngine.GameObject("RubProfileLog");
                UnityEngine.Object.DontDestroyOnLoad(logger);
                logger.AddComponent<RubProfileLogger>();
            }
            if (!Enabled) return;
            UnityEngine_Experimental_LowLevel_PlayerLoop.SetPlayerLoop(UnityEngine_Experimental_LowLevel_PlayerLoop.GetCurrentPlayerLoop());
            UnityEngine.Debug.Log("RUB_PHASES timing " + names.Count + " steps of the player loop (" + loops + " loops set so far)");
        }

        // The loop to give Unity for one set: a copy with a marker before each step of each phase and at each
        // phase's end. The loop given isn't changed (its arrays are the caller's).
        internal static PlayerLoopSystem Instrument(PlayerLoopSystem loop)
        {
            if (!Enabled || loop.subSystemList == null) return loop;
            loops++;
            PlayerLoopSystem[] top = (PlayerLoopSystem[])loop.subSystemList.Clone();
            for (int t = 0; t < top.Length; t++)
            {
                string topName = top[t].type == null ? "?" : top[t].type.Name;
                PlayerLoopSystem[] steps = top[t].subSystemList ?? new PlayerLoopSystem[0];
                var timed = new List<PlayerLoopSystem>(steps.Length * 2 + 1);
                foreach (PlayerLoopSystem step in steps)
                {
                    timed.Add(Marker(topName + "." + (step.type == null ? "?" : step.type.Name)));
                    timed.Add(step);
                }
                timed.Add(Marker(t == top.Length - 1 ? "(between frames)" : topName + " (end)"));
                top[t].subSystemList = timed.ToArray();
            }
            loop.subSystemList = top;
            if (sums.Length < names.Count) System.Array.Resize(ref sums, names.Count);
            return loop;
        }

        static PlayerLoopSystem Marker(string name)
        {
            PlayerLoopSystem marker;
            if (markers.TryGetValue(name, out marker)) return marker;
            int index = names.Count;
            names.Add(name);
            marker = new PlayerLoopSystem { type = typeof(Phases), updateDelegate = () => Mark(index) };
            markers[name] = marker;
            return marker;
        }

        static void Mark(int next)
        {
            long now = clock.ElapsedTicks;
            if (current >= 0) sums[current] += now - last;
            current = next;
            last = clock.ElapsedTicks;  // the marker's own time left out
        }

        // The steps that took 0.1 ms a frame or more, the most first, since the last report; null without -rub-phases.
        internal static string Report(int frames)
        {
            if (!Enabled || frames <= 0) return null;
            double total = sums.Sum() * MsPerTick / frames;
            var line = new StringBuilder("RUB_PHASES ms/frame total=").Append(total.ToString("F2", Inv));
            if (loops == 0) line.Append(" (no player loop set: markers not in)");
            foreach (int i in Enumerable.Range(0, sums.Length).OrderByDescending(i => sums[i]))
            {
                double ms = sums[i] * MsPerTick / frames;
                if (ms < 0.1) break;
                line.Append(' ').Append(names[i].Replace(' ', '_')).Append('=').Append(ms.ToString("F2", Inv));
            }
            for (int i = 0; i < sums.Length; i++) sums[i] = 0;
            return line.ToString();
        }
    }

    // -rub-profile-log's frame hook (Phases.ProfileLog), as a top-level script class for AddComponent.
    public sealed class RubProfileLogger : UnityEngine.MonoBehaviour
    {
        void Update() { Phases.ProfileLog(); }
    }
}

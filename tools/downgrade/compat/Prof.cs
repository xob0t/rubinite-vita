using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

// Where a frame's time goes in the game's own code: in a build made with RUB_PROF=1 (a code-stage build
// switch; quickcode takes it), the rewriter (rewriter/Patches.cs, ProfileFrameMethods) times every
// FrameEvent, Update, LateUpdate and FixedUpdate of the game's classes, the methods its frame runs through
// (Main.Update -> Game.FrameEvent -> each object's FrameEvent). Times include the calls inside: the tree's
// top shows the game's whole frame, the levels below what it is spent on. Each heartbeat (-rub-heartbeat)
// logs the methods that took the most, per frame, and resets (RUB_PROF lines); the heartbeat's own ms= is
// the whole frame, so what the game's code doesn't take is the engine's (rendering, the sprites'
// transforms and batching) and the wait for vsync.
//   -rub-prof alloc   bytes allocated instead of time: KB per frame, for what the garbage collector has to
//                      collect (compat/Gc.cs; the PS Vita's count goes up a few KB at a time, so a method's share
//                      shows over many frames)
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Prof
    {
        sealed class Entry
        {
            internal string name;
            internal long sum;
            internal int calls;
        }

        // By the id the rewriter gives each timed method (one number per method over all assemblies), so a timed call
        // costs an array index, not a string's hash; the name is read only the first time.
        static Entry[] entries = new Entry[256];
        static readonly List<string> names = new List<string>();
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly bool Alloc = RubFlags.Value(ProbeFiles.Args, "-rub-prof") == "alloc";

        // True once an instrumented method has run: the build has the profiler in.
        internal static bool Active { get { return names.Count > 0; } }

        // memperf: the timed methods' nesting, so the report can give the outermost ones' sum ("outer=", the game's whole
        // share of the frame: against -rub-phases' Update/LateUpdate steps, the rest is Unity's calls into the scripts
        // and the scripts it doesn't time, UnityEngine.UI's among them).
        static int depth;
        static long outer;

        static long Now()
        {
            return Alloc ? Gc.Allocated() : Stopwatch.GetTimestamp();
        }

        public static long Enter()
        {
            depth++;
            return Now();
        }

        public static void Exit(int id, string name, long start)
        {
            long spent = Now() - start;
            if (--depth <= 0)
            {
                depth = 0;
                outer += spent;
            }
            if (id >= entries.Length) System.Array.Resize(ref entries, System.Math.Max(id + 1, entries.Length * 2));
            Entry entry = entries[id];
            if (entry == null)
            {
                entries[id] = entry = new Entry { name = name };
                names.Add(name);
            }
            entry.sum += spent;
            entry.calls++;
        }

        // "RUB_PROF <frames> frames: Main.Update 9.81 ms (1), Game.FrameEvent 8.02 ms (1), ..." for the top
        // methods by time per frame since the last report (KB per frame with -rub-prof alloc), then starts again.
        // memperf: -rub-prof-top <n>, how many methods a report lists (default 30; the timed set includes the game's
        // Process methods now, so more of the tree shows).
        static readonly int Top = RubFlags.Int(ProbeFiles.Args, "-rub-prof-top", 30);

        internal static string Report(int frames)
        {
            int top = Top;
            if (frames <= 0 || names.Count == 0) return null;
            var line = new StringBuilder("RUB_PROF " + frames + " frames: outer=" +
                (outer * (Alloc ? 1 / 1024.0 : MsPerTick) / frames).ToString("F2", Inv) + (Alloc ? " KB," : " ms,"));
            outer = 0;
            depth = 0;  // an exception out of a timed method skips its Exit: start the count again at each report
            foreach (Entry entry in entries.Where(e => e != null).OrderByDescending(e => e.sum).Take(top))
            {
                if (entry.sum == 0) break;
                line.Append(' ').Append(entry.name).Append(' ')
                    .Append((entry.sum * (Alloc ? 1 / 1024.0 : MsPerTick) / frames).ToString("F2", Inv)).Append(Alloc ? " KB (" : " ms (")
                    .Append(((double)entry.calls / frames).ToString("F0", Inv)).Append("),");
            }
            foreach (Entry entry in entries)
            {
                if (entry == null) continue;
                entry.sum = 0;
                entry.calls = 0;
            }
            return line.ToString().TrimEnd(',');
        }
    }
}

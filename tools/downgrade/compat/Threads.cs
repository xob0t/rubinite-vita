using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

// The PS Vita's threads and cores (render agent; docs/performance.md, "Threads").
//
// Unity 2018.2's PS Vita player runs, beside Unity_main_thread: UnityGfxDeviceWorker (the render thread: the main thread
// culls, sorts and writes a command stream, this thread runs it on the GPU), two job "Worker Thread"s, 16
// BackgroundWorkers, UnityPreload (async loads), AsyncReadManager, BatchDeleteObjects, FMOD's mixer/stream/file/NGS
// threads (Unity's own FMOD, our audio), and the system's (SceFios*, SceGxmDisplayQueue...): a core dump's thread list.
//
//   -rub-threads <s>         every s seconds (default 10), from a thread of its own: each thread's share of one core over
//                            the last s seconds (runClocks), its CPU affinity mask, the core it last ran on and its priority
//                            (RUB_THREADS), and each core's idle share (sceKernelGetSystemInfo; RUB_CORES). The kernel has
//                            no list of a process's threads for applications, so the probe looks up every odd UID in
//                            0x40010001-0x4008ffff once at start and again each minute (about half a second, off the main
//                            thread). PS Vita only.
//                            When the main thread hasn't rendered a frame for 2 s (a hang), it also writes
//                            RUB_STALL lines straight into the log (ProbeFiles.Direct, not Debug.Log): every thread's
//                            status, wait type and wait object, and the object's kind, name, owner thread and waiters
//                            (mutex, lightweight mutex, semaphore, event flag, condition), to find who holds what.
//   -rub-physics-mt off|on   an experiment, off by default: Physics2D.jobOptions.useMultithreading (2018.1+): the 2D
//                            physics step's islands, contacts and integration on the job workers. Logs RUB_PHYSICS.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Threads
    {
        static bool installed;
        static float every;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // kernel/threadmgr.h, sizes and offsets checked with psp2snc (SceKernelThreadInfo 0x80, runClocks at 0x60).
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        unsafe struct ThreadInfo
        {
            public uint size;
            public int processId;
            public fixed byte name[32];
            public uint attr, status;
            public int entry, stack, stackSize, initPriority, currentPriority, initAffinity, currentAffinity, currentCpu, lastCpu;
            public uint waitType;
            public int waitId, exitStatus;
            public ulong runClocks;
            public uint intrPreempt, threadPreempt, threadRelease;
            public int changeCpu, notifyCallback, reserved;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct CpuInfo
        {
            public ulong idleClock;
            public uint comesOutOfIdle, threadSwitches;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct SystemInfo
        {
            public uint size, activeCpuMask;
            public CpuInfo cpu0, cpu1, cpu2, cpu3;
        }

        [DllImport("__Internal")] static extern int sceKernelGetThreadInfo(int uid, ref ThreadInfo info);
        [DllImport("__Internal")] static extern int sceKernelGetSystemInfo(ref SystemInfo info);
        // The wait objects' info (all start: size, uid, name[32]); kernel/threadmgr.h.
        [DllImport("__Internal")] static extern int sceKernelGetMutexInfo(int uid, byte[] info);
        [DllImport("__Internal")] static extern int sceKernelGetLwMutexInfoById(int uid, byte[] info);
        [DllImport("__Internal")] static extern int sceKernelGetSemaInfo(int uid, byte[] info);
        [DllImport("__Internal")] static extern int sceKernelGetEventFlagInfo(int uid, byte[] info);
        [DllImport("__Internal")] static extern int sceKernelGetCondInfo(int uid, byte[] info);

        static long lastFrameTicks;  // Stopwatch ticks of the main thread's last onBeforeRender
        static readonly System.Diagnostics.Stopwatch frameClock = System.Diagnostics.Stopwatch.StartNew();

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            string physics = RubFlags.Value(args, "-rub-physics-mt", "off", "off");
            if (physics == "on")
            {
                PhysicsJobOptions2D options = Physics2D.jobOptions;
                options.useMultithreading = true;
                Physics2D.jobOptions = options;
                Debug.Log("RUB_PHYSICS Physics2D.jobOptions.useMultithreading on (consistency sorting " + options.useConsistencySorting + ")");
            }
            if (System.Array.IndexOf(args, "-rub-threads") < 0) return;
            every = Mathf.Max(1f, RubFlags.Number(args, "-rub-threads", 10f));
            if (Application.platform != RuntimePlatform.PSP2)
            {
                Debug.Log("RUB_THREADS PS Vita only");
                return;
            }
            Application.onBeforeRender += () => Interlocked.Exchange(ref lastFrameTicks, frameClock.ElapsedTicks);
            var thread = new Thread(Run) { IsBackground = true, Name = "RubThreads" };
            thread.Start();
        }

        sealed class Seen
        {
            internal string name;
            internal ulong run;
            internal int affinity, lastCpu, priority;
        }

        static unsafe string Name(ref ThreadInfo info)
        {
            var text = new StringBuilder();
            fixed (byte* p = info.name)
                for (int i = 0; i < 32 && p[i] != 0; i++) text.Append((char)p[i]);
            return text.Length == 0 ? "?" : text.ToString().Replace(' ', '_');
        }

        static List<int> Scan()
        {
            var found = new List<int>();
            var info = new ThreadInfo();
            for (int page = 0x4001; page <= 0x4008; page++)
                for (int low = 1; low < 0x10000; low += 2)
                {
                    info.size = 0x80;
                    int uid = (page << 16) | low;
                    if (sceKernelGetThreadInfo(uid, ref info) == 0) found.Add(uid);
                }
            return found;
        }

        static void Run()
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                List<int> uids = Scan();
                Debug.Log("RUB_THREADS found " + uids.Count + " threads in " + clock.ElapsedMilliseconds + " ms");
                var seen = new Dictionary<int, Seen>();
                var sys = new SystemInfo { size = 0x48 };
                sceKernelGetSystemInfo(ref sys);
                SystemInfo lastSys = sys;
                double lastTime = clock.Elapsed.TotalSeconds;
                double lastScan = lastTime;
                Sample(uids, seen, null, 0);
                while (true)
                {
                    Thread.Sleep((int)(every * 1000));
                    double now = clock.Elapsed.TotalSeconds, span = now - lastTime;
                    var lines = new List<KeyValuePair<double, string>>();
                    Sample(uids, seen, lines, span);
                    long last = Interlocked.Read(ref lastFrameTicks);
                    double since = last == 0 ? 0 : (frameClock.ElapsedTicks - last) / (double)System.Diagnostics.Stopwatch.Frequency;
                    bool stalled = since >= 2.0;  // no frame for 2 s: Debug.Log may block behind the main thread
                    if (stalled) Stalled(uids, seen, lines, since);
                    lines.Sort((a, b) => b.Key.CompareTo(a.Key));
                    var line = new StringBuilder("RUB_THREADS % of one core over ").Append(span.ToString("F1", Inv)).Append(" s:");
                    double total = 0;
                    foreach (KeyValuePair<double, string> l in lines)
                    {
                        total += l.Key;
                        if (l.Key >= 0.05) line.Append(' ').Append(l.Value);
                    }
                    line.Append(" | all threads ").Append(total.ToString("F0", Inv)).Append('%');
                    if (stalled) ProbeFiles.Direct(line.ToString());
                    else Debug.Log(line.ToString());
                    if (stalled) { lastTime = now; continue; }  // RUB_CORES and the rescan log through Debug.Log
                    sys = new SystemInfo { size = 0x48 };
                    if (sceKernelGetSystemInfo(ref sys) == 0)
                    {
                        var cores = new StringBuilder("RUB_CORES idle % (activeCpuMask 0x").Append(sys.activeCpuMask.ToString("x")).Append("):");
                        Idle(cores, 0, sys.cpu0, lastSys.cpu0, span);
                        Idle(cores, 1, sys.cpu1, lastSys.cpu1, span);
                        Idle(cores, 2, sys.cpu2, lastSys.cpu2, span);
                        Idle(cores, 3, sys.cpu3, lastSys.cpu3, span);
                        Debug.Log(cores.ToString());
                        lastSys = sys;
                    }
                    lastTime = now;
                    if (now - lastScan >= 60)
                    {
                        uids = Scan();
                        lastScan = clock.Elapsed.TotalSeconds;
                    }
                }
            }
            catch (System.Exception e)
            {
                Debug.Log("RUB_THREADS stopped: " + e);
            }
        }

        static void Idle(StringBuilder line, int cpu, CpuInfo now, CpuInfo then, double span)
        {
            double idle = (now.idleClock - then.idleClock) / 1e6 / span * 100;
            line.Append(" cpu").Append(cpu).Append('=').Append(idle.ToString("F0", Inv))
                .Append(" (switches/s ").Append(((now.threadSwitches - then.threadSwitches) / span).ToString("F0", Inv)).Append(')');
        }

        // A hang: each thread's state and what it waits on, straight into the log.
        static void Stalled(List<int> uids, Dictionary<int, Seen> seen, List<KeyValuePair<double, string>> busy, double since)
        {
            ProbeFiles.Direct("RUB_STALL the main thread rendered no frame for " + since.ToString("F1", Inv) + " s; threads (status, wait type, wait object):");
            var info = new ThreadInfo();
            var names = new Dictionary<int, string>();
            foreach (int uid in uids)
            {
                Seen s;
                names[uid] = seen.TryGetValue(uid, out s) ? s.name : "?";
            }
            foreach (int uid in uids)
            {
                info.size = 0x80;
                if (sceKernelGetThreadInfo(uid, ref info) != 0) continue;
                var line = new StringBuilder("RUB_STALL thread 0x").Append(uid.ToString("x")).Append(' ').Append(Name(ref info))
                    .Append(" status 0x").Append(info.status.ToString("x")).Append(" pri ").Append(info.currentPriority)
                    .Append(" cpu").Append(info.lastCpu).Append(" waitType 0x").Append(info.waitType.ToString("x"))
                    .Append(" waitId 0x").Append(info.waitId.ToString("x"));
                if (info.waitId != 0) line.Append(' ').Append(WaitObject(info.waitId, names));
                ProbeFiles.Direct(line.ToString());
            }
        }

        static string WaitObject(int uid, Dictionary<int, string> names)
        {
            var b = new byte[0x80];
            System.Func<int, int> i32 = o => System.BitConverter.ToInt32(b, o);
            System.Func<string> name = () =>
            {
                int end = 8;
                while (end < 40 && b[end] != 0) end++;
                return Encoding.ASCII.GetString(b, 8, end - 8).Replace(' ', '_');
            };
            System.Func<int, string> thread = t =>
            {
                string n;
                return "0x" + t.ToString("x") + (names.TryGetValue(t, out n) ? "(" + n + ")" : "");
            };
            System.BitConverter.GetBytes(0x80).CopyTo(b, 0);
            if (sceKernelGetMutexInfo(uid, b) == 0)  // attr 40, init 44, current 48, owner 52, waiters 56
                return "mutex '" + name() + "' count " + i32(48) + " owner " + thread(i32(52)) + " waiters " + i32(56);
            System.Array.Clear(b, 0, b.Length);
            System.BitConverter.GetBytes(0x80).CopyTo(b, 0);
            if (sceKernelGetLwMutexInfoById(uid, b) == 0)  // attr 40, work 44, init 48, current 52, owner 56, waiters 60
                return "lwmutex '" + name() + "' count " + i32(52) + " owner " + thread(i32(56)) + " waiters " + i32(60);
            System.Array.Clear(b, 0, b.Length);
            System.BitConverter.GetBytes(0x80).CopyTo(b, 0);
            if (sceKernelGetSemaInfo(uid, b) == 0)  // attr 40, init 44, current 48, max 52, waiters 56
                return "sema '" + name() + "' count " + i32(48) + "/" + i32(52) + " waiters " + i32(56);
            System.Array.Clear(b, 0, b.Length);
            System.BitConverter.GetBytes(0x80).CopyTo(b, 0);
            if (sceKernelGetEventFlagInfo(uid, b) == 0)  // attr 40, init 44, current 48, waiters 52
                return "eventflag '" + name() + "' bits 0x" + i32(48).ToString("x") + " waiters " + i32(52);
            System.Array.Clear(b, 0, b.Length);
            System.BitConverter.GetBytes(0x80).CopyTo(b, 0);
            if (sceKernelGetCondInfo(uid, b) == 0)  // attr 40, mutex 44, waiters 48
                return "cond '" + name() + "' mutex 0x" + i32(44).ToString("x") + " waiters " + i32(48);
            return "(unknown object)";
        }

        static void Sample(List<int> uids, Dictionary<int, Seen> seen, List<KeyValuePair<double, string>> lines, double span)
        {
            var info = new ThreadInfo();
            foreach (int uid in uids)
            {
                info.size = 0x80;
                if (sceKernelGetThreadInfo(uid, ref info) != 0) continue;
                Seen s;
                bool known = seen.TryGetValue(uid, out s);
                if (!known) seen[uid] = s = new Seen { name = Name(ref info), run = info.runClocks };
                if (lines != null && known && span > 0)
                {
                    double busy = (info.runClocks - s.run) / 1e6 / span * 100;
                    lines.Add(new KeyValuePair<double, string>(busy, s.name + "=" + busy.ToString("F1", Inv) + "[aff 0x" + info.currentAffinity.ToString("x") +
                                                                       " cpu" + info.lastCpu + " pri " + info.currentPriority + "]"));
                }
                s.run = info.runClocks;
            }
        }
    }
}

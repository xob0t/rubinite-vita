using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

// Main memory (LPDDR) on the PS Vita: where it goes, and settings that leave more of it to the game (docs/performance.md,
// Main memory). Adapted from crow-country-vita's compat/Memory.cs (the same 2018.2.19f1 player).
// The PS Vita's defaults, each with a flag to turn it off:
//   PHYCONT pool: the 26 MB of physically contiguous memory, which nothing in Rubinite uses (Unity's PSVitaVideoPlayer
//     needs it for its decoder; RubCompat's Video.cs plays no video through it), becomes a pool of Unity's
//     BigAlignmentKernelAllocator (PSVitaVideoPlayer.TransferMemToMonoHeap), which serves memalign calls with a large
//     alignment, the GC heap's sections among them: the GC heap grows into it before main memory.
//     -rub-phycont-heap off   keep it out.
//   Heap block sorting (PSVita.Utility.EnableHeapBlockSorting): the low-level allocator reuses its free blocks
//     best-first, so scene loads fragment main memory less (crow: 2-3 MB lost per area round trip without it).
//     -rub-heap-sort off
//   GC section size: Boehm grows its heap by heap/divisor at a time (3: an 18 MB section at a 55 MB heap, more than the
//     hub has free); 6 halves the steps. -rub-gc-divisor <n> (0: Boehm's own 3).
//   Low-memory collection (LowMemory, called by Gc.CheckCap while the collector is held): when free main memory is
//     under -rub-gc-low <MB> (default 10) and 1 MB or more of garbage has built up, collect instead of letting the held
//     heap grow into the last of main memory (Gc.cs held it up to 24 MB of garbage, sized for 160-190 MB free; the
//     console has 0-27). At most once every 5 s. -rub-gc-low 0: off.
// Probes (off unless given):
//   -rub-memory <s> [types]  every s seconds, and 5 s after each scene load, a RUB_MEM line: Unity's allocator totals
//     (Profiler: allocated, reserved, graphics driver, Mono used and heap), the PS Vita's free LPDDR/CDRAM/PHYSCONT, the
//     GC heap's size and free part, FMOD's loaded clips (FmodRuntime.MemoryReport); with "types", after each scene load,
//     RUB_MEMTYPES (count and size per type: Profiler.GetRuntimeMemorySizeLong where the player gives it, else an
//     estimate: textures by format, readable ones' CPU copy apart; meshes by vertices and indices; clips as HEVAG),
//     RUB_MEMTOP (largest textures, meshes, clips) and RUB_MEMOBJ (GameObjects, MonoBehaviours by class, top 25).
//   -rub-memory-watch [ms]  a thread samples memory every ms (default 250), also through a load's long frames: a
//     RUB_MEMWATCH line when a value moved by 1 MB or more, and every 10 s. The last lines before an out-of-memory crash
//     show which pool ran out.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public class MainMem : MonoBehaviour
    {
        const float MB = 1048576f;
        const long Bytes = 1048576L;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static float every;
        static bool types;
        static float lowMB = 10f;
        static float lastLow = -100f;
        static int lowFrame = -1000;
        float started, lastBeat, typesAt = -1f;

        // From Diag.Install (Guard "MainMem").
        internal static void Install(string[] args)
        {
            if (RubFlags.Vita)
            {
                string settings = HeapSort(args) + PhyContPool(args) + Divisor(args);
                lowMB = RubFlags.Number(args, "-rub-gc-low", 10f);
                Debug.Log("RUB_MEM settings" + settings + " gcLowMB=" + lowMB.ToString("0", Inv));
            }
            if (RubFlags.Has(args, "-rub-memory-watch"))
            {
                int ms = RubFlags.Int(args, "-rub-memory-watch", 250);
                Watch(ms > 0 ? ms : 250);
            }
            if (RubFlags.Has(args, "-rub-pools"))
            {
                var pools = new GameObject("RubPoolWatch");
                DontDestroyOnLoad(pools);
                pools.AddComponent<PoolWatch>();
            }
            if (!RubFlags.Has(args, "-rub-memory")) return;
            every = RubFlags.Number(args, "-rub-memory", 30f);
            types = RubFlags.Word(args, "-rub-memory", 2) == "types";
            var probe = new GameObject("RubMainMem");
            DontDestroyOnLoad(probe);
            probe.AddComponent<MainMem>();
        }

        // Gc.CheckCap, once a frame while the collector is held: whether main memory is low enough to collect now.
        internal static bool LowMemory()
        {
            if (lowMB <= 0f || VitaMemory.FreeLPDDR == null) return false;
            int frame = Time.frameCount;
            if (frame - lowFrame < 30) return false;  // the free memory read, twice a second at most
            lowFrame = frame;
            float now = Time.realtimeSinceStartup;
            if (now - lastLow < 5f) return false;
            if (VitaMemory.FreeMainMB() >= lowMB) return false;
            lastLow = now;
            return true;
        }

        void Start()
        {
            started = lastBeat = Time.realtimeSinceStartup;
            SceneManager.sceneLoaded += (scene, mode) => typesAt = Time.realtimeSinceStartup + 5f;
            Line("start");
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (typesAt >= 0f && now >= typesAt)
            {
                typesAt = -1f;
                Line("loaded");
                if (types) Section(null, "types", () => { TypesPass(); return ""; });
                lastBeat = now;
            }
            else if (every > 0f && now - lastBeat >= every)
            {
                lastBeat = now;
                Line("beat");
            }
        }

        static string F(double megabytes)
        {
            return megabytes.ToString("0.0", Inv);
        }

        void Line(string why)
        {
            var line = new StringBuilder("RUB_MEM");
            line.Append(" t=").Append((Time.realtimeSinceStartup - started).ToString("F1", Inv));
            line.Append(" why=").Append(why);
            line.Append(" scene=").Append(SceneManager.GetActiveScene().name.Replace(' ', '_'));
            Section(line, "profiler", () =>
                " allocMB=" + F(Profiler.GetTotalAllocatedMemoryLong() / MB) +
                " reservedMB=" + F(Profiler.GetTotalReservedMemoryLong() / MB) +
                " unusedMB=" + F(Profiler.GetTotalUnusedReservedMemoryLong() / MB) +
                " gfxMB=" + F(Profiler.GetAllocatedMemoryForGraphicsDriver() / MB) +
                " monoUsedMB=" + F(Profiler.GetMonoUsedSizeLong() / MB) +
                " monoHeapMB=" + F(Profiler.GetMonoHeapSizeLong() / MB));
            Section(line, "vita", VitaFree);
            Section(line, "gc", GcHeap);
            Section(line, "fmod", FmodRuntime.MemoryReport);
            Debug.Log(line.ToString());
        }

        static void Section(StringBuilder line, string name, Func<string> section)
        {
            try
            {
                string text = section();
                if (line != null) line.Append(text);
            }
            catch (Exception e)
            {
                if (line != null) line.Append(' ').Append(name).Append("=error:").Append(e.GetType().Name);
                else Debug.Log("RUB_MEM " + name + " failed: " + e);
            }
        }

        static string VitaFree()
        {
            if (!RubFlags.Vita) return "";
            Func<Func<int>, string> free = read => read == null ? "missing" : F(read() / MB);
            return " freeLPDDR=" + free(VitaMemory.FreeLPDDR) + " freeCDRAM=" + free(VitaMemory.FreeCDRAM) +
                   " freePHYSCONT=" + free(VitaMemory.FreePHYSCONT);
        }

        // IL2CPP's collector (Boehm, linked into the game module): its heap as taken from the system, which it never gives
        // back, and the part free after the last collection.
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern UIntPtr GC_get_heap_size();
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern UIntPtr GC_get_free_bytes();
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern void GC_set_free_space_divisor(UIntPtr value);
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern UIntPtr GC_get_free_space_divisor();

        static string GcHeap()
        {
            string managed = " gcUsedMB=" + F(GC.GetTotalMemory(false) / MB);
            if (!RubFlags.Vita) return managed;
            return managed + " gcHeapMB=" + F((ulong)GC_get_heap_size() / MB) + " gcFreeMB=" + F((ulong)GC_get_free_bytes() / MB);
        }

        static string Divisor(string[] args)
        {
            int divisor = RubFlags.Int(args, "-rub-gc-divisor", 6);
            try
            {
                if (divisor > 0) GC_set_free_space_divisor((UIntPtr)(uint)divisor);
                return " gcDivisor=" + (ulong)GC_get_free_space_divisor() + " gcHeapMB=" + F((ulong)GC_get_heap_size() / MB);
            }
            catch (Exception e)
            {
                return " gcDivisor=error:" + e.GetType().Name;
            }
        }

        static string HeapSort(string[] args)
        {
            if (RubFlags.Value(args, "-rub-heap-sort") == "off") return " heapSort=off";
            try
            {
                UnityEngine.PSVita.Utility.EnableHeapBlockSorting();
                return " heapSort=on";
            }
            catch (Exception e)
            {
                return " heapSort=error:" + e.GetType().Name;
            }
        }

        static string PhyContPool(string[] args)
        {
            if (RubFlags.Value(args, "-rub-phycont-heap") == "off") return " phycontPool=off";
            try
            {
                return " phycontPool=" + (UnityEngine.PSVita.PSVitaVideoPlayer.TransferMemToMonoHeap() ? "on" : "failed");
            }
            catch (Exception e)
            {
                return " phycontPool=error:" + e.GetType().Name;
            }
        }

        static void Watch(int ms)
        {
            Func<int>[] free = { VitaMemory.FreeLPDDR, VitaMemory.FreeCDRAM, VitaMemory.FreePHYSCONT };
            bool gc = RubFlags.Vita;
            var thread = new System.Threading.Thread(() =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                float[] last = null;
                long lastAt = -100000;
                float lowest = float.MaxValue;
                string[] names = { "gcHeap", "gcFree", "freeLPDDR", "freeCDRAM", "freePHYSCONT" };
                while (true)
                {
                    var now = new float[5];
                    try
                    {
                        if (gc)
                        {
                            now[0] = (ulong)GC_get_heap_size() / MB;
                            now[1] = (ulong)GC_get_free_bytes() / MB;
                        }
                        for (int i = 0; i < 3; i++)
                            if (free[i] != null) now[2 + i] = free[i]() / MB;
                    }
                    catch (Exception e)
                    {
                        Debug.Log("RUB_MEMWATCH failed: " + e.GetType().Name + " " + e.Message);
                        return;
                    }
                    if (free[0] != null && now[2] < lowest) lowest = now[2];
                    bool moved = last == null;
                    for (int i = 0; !moved && i < now.Length; i++) moved = Math.Abs(now[i] - last[i]) >= 1f;
                    long at = clock.ElapsedMilliseconds;
                    if (moved || at - lastAt >= 10000)
                    {
                        var line = new StringBuilder("RUB_MEMWATCH t=").Append((at / 1000.0).ToString("F2", Inv));
                        for (int i = 0; i < now.Length; i++)
                            if (i < 2 ? gc : free[i - 2] != null)
                                line.Append(' ').Append(names[i]).Append('=').Append(F(now[i]));
                        if (free[0] != null) line.Append(" lowestLPDDR=").Append(F(lowest));
                        Debug.Log(line.ToString());
                        last = now;
                        lastAt = at;
                    }
                    System.Threading.Thread.Sleep(ms);
                }
            });
            thread.IsBackground = true;
            thread.Name = "RubMemWatch";
            thread.Start();
            Debug.Log("RUB_MEMWATCH every " + ms + " ms");
        }

        static float BitsPerTexel(TextureFormat format)
        {
            switch (format)
            {
                case TextureFormat.Alpha8: case TextureFormat.R8: return 8f;
                case TextureFormat.DXT1: return 4f;
                case TextureFormat.DXT5: return 8f;
                case TextureFormat.RGB565: case TextureFormat.ARGB4444: case TextureFormat.RGBA4444: case TextureFormat.R16: return 16f;
                case TextureFormat.RGB24: return 24f;
                case TextureFormat.RGBAHalf: return 64f;
                default: return 32f;
            }
        }

        static long TextureBytes(Texture texture)
        {
            var t2 = texture as Texture2D;
            if (t2 != null)
                return (long)(t2.width * (long)t2.height * BitsPerTexel(t2.format) / 8f * (t2.mipmapCount > 1 ? 4f / 3f : 1f));
            var cube = texture as Cubemap;
            if (cube != null)
                return (long)(cube.width * (long)cube.height * 6 * BitsPerTexel(cube.format) / 8f * (cube.mipmapCount > 1 ? 4f / 3f : 1f));
            var rt = texture as RenderTexture;
            if (rt != null)
            {
                int color = rt.format == RenderTextureFormat.ARGBHalf ? 8 : rt.format == RenderTextureFormat.R8 ? 1 : 4;
                return rt.IsCreated() ? rt.width * (long)rt.height * (color + (rt.depth > 0 ? 4 : 0)) : 0L;
            }
            return texture.width * (long)texture.height * 4;
        }

        // A non-readable mesh's vertices can't be read from scripts: 32 bytes a vertex and 2 an index.
        static long MeshBytes(Mesh mesh)
        {
            long indices = 0;
            for (int sub = 0; sub < mesh.subMeshCount; sub++) indices += mesh.GetIndexCount(sub);
            return mesh.vertexCount * 32L + indices * 2L;
        }

        // HEVAG: 16 bytes per 28 samples per channel.
        static long ClipBytes(AudioClip clip)
        {
            return (clip.samples + 27L) / 28L * 16L * clip.channels;
        }

        class Tally
        {
            public int count, flagged;
            public long runtime, estimate, flaggedBytes;
        }

        static void Add(Dictionary<string, Tally> tallies, string name, UnityEngine.Object asset, long estimate, bool flag)
        {
            Tally tally;
            if (!tallies.TryGetValue(name, out tally)) tallies[name] = tally = new Tally();
            tally.count++;
            tally.runtime += Profiler.GetRuntimeMemorySizeLong(asset);
            tally.estimate += estimate;
            if (flag)
            {
                tally.flagged++;
                tally.flaggedBytes += estimate;
            }
        }

        static void TypesPass()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var tallies = new Dictionary<string, Tally>();
            var textures = new List<KeyValuePair<long, string>>();
            var readable = new List<KeyValuePair<long, string>>();
            foreach (Texture texture in Resources.FindObjectsOfTypeAll<Texture>())
            {
                long bytes = TextureBytes(texture);
                var t2 = texture as Texture2D;
                bool isReadable = t2 != null && UnityEngine_Texture.get_isReadable(t2);  // 2018.2 has no Texture.isReadable (ApiShims)
                string kind = texture is RenderTexture ? "RenderTexture" : texture is Cubemap ? "Cubemap" : t2 != null ? "Texture2D" : "Texture";
                Add(tallies, kind, texture, bytes, isReadable);
                textures.Add(new KeyValuePair<long, string>(bytes, texture.name + " " + texture.width + "x" + texture.height + (t2 != null ? " " + t2.format : "")));
                if (isReadable) readable.Add(new KeyValuePair<long, string>(bytes, texture.name));
            }
            var meshes = new List<KeyValuePair<long, string>>();
            foreach (Mesh mesh in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                long bytes = MeshBytes(mesh);
                Add(tallies, "Mesh", mesh, bytes, mesh.isReadable);
                meshes.Add(new KeyValuePair<long, string>(bytes, mesh.name + " v" + mesh.vertexCount + (mesh.isReadable ? " rw" : "")));
            }
            var loaded = new Dictionary<string, int>();
            var clips = new List<KeyValuePair<long, string>>();
            foreach (AudioClip clip in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                bool inMemory = clip.loadState == AudioDataLoadState.Loaded && clip.loadType != AudioClipLoadType.Streaming;
                long bytes = inMemory ? ClipBytes(clip) : 0L;
                Add(tallies, "AudioClip", clip, bytes, inMemory);
                if (inMemory) clips.Add(new KeyValuePair<long, string>(bytes, clip.name));
                string key = clip.loadType + "/" + clip.loadState;
                int count;
                loaded.TryGetValue(key, out count);
                loaded[key] = count + 1;
            }
            Type animationClip = Type.GetType("UnityEngine.AnimationClip, UnityEngine.AnimationModule");
            Type particles = Type.GetType("UnityEngine.ParticleSystem, UnityEngine.ParticleSystemModule");
            // Scene objects' own costs (mainmem 2: what a GameObject, Transform, component and particle system takes).
            Type[] scene = {
                typeof(RectTransform), typeof(Component), typeof(Renderer),
                Type.GetType("UnityEngine.ParticleSystemRenderer, UnityEngine.ParticleSystemModule"),
                Type.GetType("UnityEngine.Animator, UnityEngine.AnimationModule"),
                Type.GetType("UnityEngine.CanvasRenderer, UnityEngine.UIModule"),
                Type.GetType("UnityEngine.Canvas, UnityEngine.UIModule"),
                Type.GetType("UnityEngine.Collider2D, UnityEngine.Physics2DModule"),
                Type.GetType("UnityEngine.Rigidbody2D, UnityEngine.Physics2DModule"),
            };
            foreach (Type type in new[] { typeof(Material), typeof(Shader), animationClip, typeof(Font), typeof(Sprite), typeof(TextAsset), typeof(ScriptableObject),
                                          typeof(GameObject), typeof(Transform), typeof(MonoBehaviour), typeof(SpriteRenderer), particles }.Concat(scene))
            {
                if (type == null) continue;
                UnityEngine.Object[] found = Resources.FindObjectsOfTypeAll(type);
                var tally = new Tally { count = found.Length };
                foreach (UnityEngine.Object asset in found)
                {
                    tally.runtime += Profiler.GetRuntimeMemorySizeLong(asset);
                    var text = asset as TextAsset;
                    if (text != null) tally.estimate += text.bytes.Length;
                }
                tallies[type.Name] = tally;
            }
            var line = new StringBuilder("RUB_MEMTYPES");
            line.Append(" scene=").Append(SceneManager.GetActiveScene().name.Replace(' ', '_'));
            foreach (KeyValuePair<string, Tally> pair in tallies)
            {
                Tally t = pair.Value;
                line.Append(' ').Append(pair.Key).Append('=').Append(t.count);
                if (t.runtime > 0) line.Append(",rt").Append(F(t.runtime / MB));
                if (t.estimate > 0) line.Append(",est").Append(F(t.estimate / MB));
                if (t.flagged > 0) line.Append(pair.Key == "AudioClip" ? ",inMemory" : ",readable").Append(t.flagged).Append(",").Append(F(t.flaggedBytes / MB));
            }
            foreach (KeyValuePair<string, int> pair in loaded) line.Append(" clips:").Append(pair.Key).Append('=').Append(pair.Value);
            line.Append(" passMs=").Append(clock.ElapsedMilliseconds);
            Debug.Log(line.ToString());
            Debug.Log("RUB_MEMTOP textures " + Top(textures, 12));
            Debug.Log("RUB_MEMTOP readable " + Top(readable, 20));
            Debug.Log("RUB_MEMTOP meshes " + Top(meshes, 10));
            Debug.Log("RUB_MEMTOP clips " + Top(clips, 15));
            // Scene objects: what the hub has that fights don't (its 64,000 objects; each behaviour is a managed object too).
            var behaviours = new Dictionary<string, int>();
            foreach (MonoBehaviour behaviour in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (behaviour == null) continue;
                string name = behaviour.GetType().Name;
                int n;
                behaviours.TryGetValue(name, out n);
                behaviours[name] = n + 1;
            }
            Debug.Log("RUB_MEMOBJ behaviours " + string.Join(" ", behaviours.OrderByDescending(p => p.Value).Take(25).Select(p => p.Key + "=" + p.Value).ToArray()));
        }

        static string Top(List<KeyValuePair<long, string>> rows, int n)
        {
            return F(rows.Sum(p => p.Key) / MB) + " MB in " + rows.Count + ": " +
                   string.Join(" | ", rows.OrderByDescending(p => p.Key).Take(n).Select(p => F(p.Key / MB) + " " + p.Value).ToArray());
        }
    }

    // -rub-pools (mainmem 2): how much of each ObjectPooler pool a fight uses. The game's ObjectPooler instantiates every
    // pool's maximumCount objects at a level's start (ObjectPool assets in Resources/objectpools; GhostLevel's are 21,000
    // objects with 1,351 particle systems) and grows a pool when it runs dry (SpawnFromPool: Instantiate, maximumCount++).
    // Four times a second the free count of each pool's queue is read (reflection: ObjectPooler.poolDictionary); a
    // RUB_POOLS line every 30 s and at a scene change gives, per prefab, start/lowest free/the asset's maximumCount now
    // (higher than start: the pool grew), the largest first.
    class PoolWatch : MonoBehaviour
    {
        static readonly Type Pooler = Type.GetType("ObjectPooler, Recovered.Rubinite");
        static readonly FieldInfo Queues = Pooler != null ? Pooler.GetField("poolDictionary") : null;
        static readonly FieldInfo Asset = Pooler != null ? Pooler.GetField("objectPoolSO", BindingFlags.NonPublic | BindingFlags.Instance) : null;
        readonly Dictionary<string, int[]> seen = new Dictionary<string, int[]>();  // prefab -> start, lowest free, maximumCount
        UnityEngine.Object[] poolers = new UnityEngine.Object[0];
        float nextScan, nextSample, nextLine;
        string scene = "";

        void Start()
        {
            Debug.Log("RUB_POOLS watching " + (Queues != null ? "ObjectPooler.poolDictionary" : "nothing (no ObjectPooler)"));
        }

        void Update()
        {
            if (Queues == null) return;
            float now = Time.realtimeSinceStartup;
            string active = SceneManager.GetActiveScene().name;
            if (active != scene)
            {
                if (seen.Count > 0) Report("scene change");
                seen.Clear();
                scene = active;
            }
            if (now >= nextScan)
            {
                nextScan = now + 2f;
                poolers = FindObjectsOfType(Pooler);
            }
            if (now >= nextSample)
            {
                nextSample = now + 0.25f;
                try { Sample(); }
                catch (Exception e) { Debug.Log("RUB_POOLS failed: " + e.GetType().Name + " " + e.Message); enabled = false; }
            }
            if (now >= nextLine && seen.Count > 0)
            {
                nextLine = now + 30f;
                Report("beat");
            }
        }

        void Sample()
        {
            foreach (UnityEngine.Object pooler in poolers)
            {
                if (pooler == null) continue;
                var queues = Queues.GetValue(pooler) as System.Collections.IDictionary;
                if (queues == null) continue;
                var counts = new Dictionary<string, int>();
                foreach (System.Collections.DictionaryEntry pair in queues)
                {
                    var prefab = pair.Key as GameObject;
                    var queue = pair.Value as System.Collections.ICollection;
                    if (prefab == null || queue == null) continue;
                    int free = queue.Count;
                    int[] row;
                    if (!seen.TryGetValue(prefab.name, out row)) seen[prefab.name] = row = new[] { free, free, 0 };
                    if (free < row[1]) row[1] = free;
                }
                var asset = Asset != null ? Asset.GetValue(pooler) : null;
                var list = asset != null ? asset.GetType().GetField("pools").GetValue(asset) as System.Collections.IList : null;
                if (list == null) continue;
                foreach (object pool in list)
                {
                    var prefab = pool.GetType().GetField("prefab").GetValue(pool) as GameObject;
                    int[] row;
                    if (prefab != null && seen.TryGetValue(prefab.name, out row))
                        row[2] = (int)pool.GetType().GetField("maximumCount").GetValue(pool);
                }
            }
        }

        void Report(string why)
        {
            int start = 0, used = 0;
            foreach (int[] row in seen.Values)
            {
                start += row[0];
                used += Math.Max(row[0] - row[1], 0) + Math.Max(row[2] - row[0], 0);
            }
            Debug.Log("RUB_POOLS scene=" + scene.Replace(' ', '_') + " why=" + why + " pools=" + seen.Count + " start=" + start + " peakUsed~" + used + " " +
                      string.Join(" ", seen.OrderByDescending(p => p.Value[0]).Select(p => p.Key.Replace(' ', '_') + "=" + p.Value[0] + "/" + p.Value[1] + "/" + p.Value[2]).ToArray()));
        }
    }

    // The PS Vita's free memory (UnityEngine.PSVita.Diagnostics, kept by link.xml: asset_rules.PLATFORM_LINK_PRESERVE; by
    // reflection, as other players have no PSVitaModule), each function a delegate made once: Invoke allocates.
    static class VitaMemory
    {
        internal static readonly Func<int> FreeLPDDR, FreeCDRAM, FreePHYSCONT;

        static VitaMemory()
        {
            Type diagnostics = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEngine.PSVita.Diagnostics", false)).FirstOrDefault(t => t != null);
            if (diagnostics == null) return;
            FreeLPDDR = Make(diagnostics.GetMethod("GetFreeMemoryLPDDR"));
            FreeCDRAM = Make(diagnostics.GetMethod("GetFreeMemoryCDRAM"));
            FreePHYSCONT = Make(diagnostics.GetMethod("GetFreeMemoryPHYSCONT"));
        }

        static Func<int> Make(MethodInfo method)
        {
            if (method == null) return null;
            try
            {
                return (Func<int>)Delegate.CreateDelegate(typeof(Func<int>), method);
            }
            catch (Exception)
            {
                return () => Convert.ToInt32(method.Invoke(null, null));
            }
        }

        internal static float FreeMainMB()
        {
            try
            {
                return FreeLPDDR == null ? -1f : FreeLPDDR() / 1048576f;
            }
            catch (Exception)
            {
                return -1f;
            }
        }
    }
}

// The engine's internal calls behind UnityEngine.PSVitaModule's PSVitaVideoPlayer.TransferMemToMonoHeap and
// Utility.EnableHeapBlockSorting (MainMem). The linker keeps only Diagnostics of that module, so RubCompat declares
// the calls under the names the PS Vita player registers them by ("UnityEngine.PSVita.PSVitaVideoPlayer::
// TransferMemToMonoHeap()", "UnityEngine.PSVita.Utility::EnableHeapBlockSorting()"), as crow-country-vita does.
// PS Vita only: other players have no such calls.
namespace UnityEngine.PSVita
{
    public static class PSVitaVideoPlayer
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        public static extern bool TransferMemToMonoHeap();
    }

    public static class Utility
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        public static extern void EnableHeapBlockSorting();
    }
}

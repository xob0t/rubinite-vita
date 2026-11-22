using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

// FMOD Studio's event playback on Unity AudioSources, behind the native API in FmodNative.cs. The data is what
// tools/downgrade/fmod_rules.py read from the game's banks (Resources/FmodData/events.json, the clips beside it);
// docs/audio.md says what is covered and what approximated. Adapted from butcher-vita's runtime (FMOD 1.08).
//
// An event instance runs FMOD's timeline: a cursor in 48 kHz samples that starts at 0 and plays the instruments
// whose regions it is in, jumps where a transition's conditions on the event's parameters hold (loop regions are
// transitions too), and ends once past its last region with nothing left playing. Its clock is the audio
// output's (AudioSettings.dspTime): each frame the instance plans LOOKAHEAD seconds ahead, starting voices with
// PlayScheduled and ending them with SetScheduledEndTime at the exact sample, so a music loop or a transition is
// seamless instead of landing on the next frame.
//   - Sync instruments (most single and multi instruments) play while the cursor is in their region, from where
//     the cursor is in it (plus the instrument's trim).
//   - Async instruments start when the cursor enters their region and play to their end; a looping one stops
//     looping when the cursor leaves. Instruments on a parameter sheet are async, their region the whole event,
//     and play while their parameter is in range (their trigger condition).
//   - Event instruments start a child instance of the nested event, which follows its parent's jumps inside the
//     region (TitleMenu's loop regions over its nested music) and stops when the cursor leaves it; snapshot
//     instruments apply their snapshot while active, at their intensity (automated: Skill_ducking and the rest).
//   - Scatterers spawn one of their playlist's sounds at random intervals while active.
//
// Voices are pooled AudioSources on one object, 2D (FMOD's 3D panning and distance rolloff are computed here from
// the listener the game's StudioListener sets), capped at MaxVoices and MaxStreams streaming ones; the quietest
// gives way. An instance nobody can hear keeps its timeline but holds no voices, and gets its sync voices back
// at the cursor when it becomes audible again.
//
// Buses: the mixer buses' volumes, VCAs (the options' master, music and sound volumes), Bus.setVolume, mute and
// pause (the pause menu pauses SFX_ExceptUI), and the snapshots' bus volumes, blended by intensity, multiply into
// each voice. Clips load when the game creates an instance of an event that plays them (or loads its sample data),
// and the ones no live event needs are unloaded when a scene unloads.
//
// -rub-fmod-log logs each voice as it starts and every five seconds the runtime's cost (RUB_FMOD lines);
// -rub-fmod-cost only the cost.
// Probes for the Ghost console crash (bugs (5)), both off unless given: -rub-fmod-silent loads the clips as usual but
// starts no voice; -rub-fmod-noload loads no clip either (no sound at all); -rub-fmod-nostreams loads no streamed clip.
// -rub-fmod-preload: a level's bank's in-memory clips load with the level (PreloadBank).
// -rub-fmod-ready: a voice of an in-memory clip starts only once the clip's audio data is Loaded (the Ghost crash
// came the frame the bow puppet's event started voices, several mid-clip, on clips loaded that same frame).
// -rub-fmod-stream-gap <s>: for 3D events (never music): an instance started within s seconds of the event's previous
// instance opens no streamed voice (its in-memory voices play), and an instance restarts a streamed clip at most once
// every s seconds. Ghost's bow puppet lights FireOnGround objects whose emitters start
// GP_Puppet_Item_Fire_Loop_Space over and over (maxInstances 4, the oldest stolen): ~40 voice starts a second, among
// them two streamed MP3 clips seeked 0.5-1.9 M samples in.

// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    [Serializable] public class FmodData
    {
        public string[] banks;
        public FmodEventData[] events;
        public FmodSnapshotData[] snapshots;
        public FmodBusData[] buses;
        public FmodVcaData[] vcas;
        public FmodParameterData[] parameters;
        public FmodInstrumentData[] instruments;
        public FmodClipData[] clips;
    }

    [Serializable] public class FmodClipData
    {
        public string path;
        public string bank;
        public string name;
        public int samples;
        public int rate;
        public int channels;
        public bool stream;
    }

    [Serializable] public class FmodBusData { public string path; public int[] guid; public int parent; public float volume; }

    [Serializable] public class FmodVcaData { public string path; public int[] guid; public float volume; public int[] buses; }

    [Serializable] public class FmodParameterData
    {
        public string name;
        public int[] guid;
        public float minimum;
        public float maximum;
        public float defaultValue;
        public bool global;
        public bool discrete;
        public bool labeled;
        public bool distance;
        public string[] labels;
    }

    [Serializable] public class FmodSnapshotData
    {
        public string path;
        public int priority;
        public float intensity;
        public int[] buses;
        public int[] properties;
        public float[] values;
    }

    [Serializable] public class FmodInstrumentData
    {
        public int kind;  // 0 single, 1 multi, 2 scatterer, 3 event, 4 snapshot, 5 command
        public int clip;
        public int[] children;
        public float[] weights;
        public bool shuffle;
        public int loopCount;
        public float volume;
        public float pitch;
        public float volumeRandom;
        public float pitchRandom;
        public float startOffset;
        public float startOffsetRandom;
        public int trim;
        public float attack;
        public float release;
        public float probability;
        public float delayMin;
        public float delayMax;
        public int maxVoices;
        public int @event;
        public int snapshot;
        public float intensity;
        public float intervalMin;
        public float intervalMax;
        public float spawnRate;
        public int spawnCount;
    }

    [Serializable] public class FmodPlacementData
    {
        public int instrument;
        public int start;
        public int length;
        public bool async;
        public bool sheet;
        public float volume;
        public int[] automation;
        public int[] parameters;
        public float[] minimum;
        public float[] maximum;
    }

    [Serializable] public class FmodMarkerData { public string name; public int position; }

    [Serializable] public class FmodTransitionData
    {
        public int start;
        public int end;
        public int destination;
        public int[] parameters;
        public float[] minimum;
        public float[] maximum;
        public bool stopping;
        public int quantization;
        public int quantizationCount;
        public float chance;
        public int fadeOut;
        public int fadeIn;
    }

    [Serializable] public class FmodTempoData { public int position; public float bpm; public int upper; public int lower; }

    [Serializable] public class FmodAutomationData { public int property; public int parameter; public float[] x; public float[] y; public bool[] step; }

    [Serializable] public class FmodEventData
    {
        public string path;
        public int[] guid;
        public int[] banks;
        public int bus;
        public float volume;
        public float pitch;
        public float volumeRandom;
        public float pitchRandom;
        public float attack;
        public float release;
        public bool is3D;
        public int rolloff;
        public float minDistance;
        public float maxDistance;
        public int maxInstances;
        public float cooldown;
        public int priority;
        public bool oneshot;
        public int length;
        public int snapshot;
        public int[] parameters;
        public FmodPlacementData[] placements;
        public FmodMarkerData[] markers;
        public FmodTransitionData[] transitions;
        public FmodTempoData[] tempos;
        public FmodAutomationData[] automation;
    }

    sealed class FmodBus
    {
        internal FmodBusData Data;
        internal int Index;
        internal FmodBus Parent;
        internal float Fader = 1f;   // Bus.setVolume
        internal float Vca = 1f;     // the VCAs on it, multiplied
        internal bool Paused, Muted;
        internal float SnapshotDb;   // this frame's volume, after the snapshots
        internal float Gain;         // linear, this bus up to the master
        internal bool ChainPaused;   // this bus or a parent paused
    }

    sealed class FmodEvent
    {
        internal FmodEventData Data;
        internal int Index;
        internal FmodBus Bus;
        internal float Gain;
        internal bool HasStopping;   // a transition on "the event is stopping" (FMOD 2's condition opcode 3)
        internal bool Streams;
        internal int SampleRefs;     // EventDescription.loadSampleData calls not yet undone
        internal int[] Clips;        // every clip it can play, nested events' too
        internal float LastStart = -1e9f;
        internal readonly List<FmodInstance> Playing = new List<FmodInstance>();
        internal int[] ParameterSlots;  // global parameter index -> this event's slot, by search (a few each)
    }

    sealed class FmodVoice
    {
        internal AudioSource Source;
        internal FmodInstance Owner;
        internal int Placement;
        internal bool Stream;
        internal bool Sync;
        internal double StartDsp, EndDsp;
        internal double FadeInEnd, FadeOutStart, FadeOutEnd;  // transition fades; 0: none
        internal float Db;       // instrument, track and random volume
        internal float Pitch;    // semitones, fixed at the start
        internal float Attack;   // seconds
        internal float Volume, Pan, Ratio;  // last set on the source
        internal int Clip;
        internal bool Logging;
    }

    // A snapshot applied by a snapshot event instance or a snapshot instrument.
    sealed class FmodSnapshotUse
    {
        internal FmodSnapshotData Data;
        internal float Intensity;
    }


    static class FmodRuntime
    {
        // Seconds the timelines are planned ahead of the audio clock: longer than a frame, so a voice's start
        // or end is set before its time.
        internal const double Lookahead = 0.12;
        // For events that stream: a stream's start gets the time to fill its buffer from the memory card.
        internal const double StreamLookahead = 0.5;
        internal static int MaxVoices { get { return RubFlags.Vita ? 28 : 32; } }
        internal static int MaxStreams { get { return RubFlags.Vita ? 6 : 12; } }
        // FMOD pans a 3D sound by its direction from the listener; at full width a sound a step to the side
        // would come from one speaker only.
        const float PanWidth = 0.75f;

        internal static FmodData Data;
        internal static FmodEvent[] Events = new FmodEvent[0];
        internal static FmodBus[] Buses = new FmodBus[0];
        internal static float[] Globals = new float[0];  // global parameter values, by parameter index
        internal static float[] VcaVolumes = new float[0];
        static AudioClip[] clips = new AudioClip[0];
        static readonly List<FmodInstance> updating = new List<FmodInstance>();
        static readonly List<FmodVoice> freeVoices = new List<FmodVoice>(), usedVoices = new List<FmodVoice>();
        internal static readonly List<FmodSnapshotUse> Snapshots = new List<FmodSnapshotUse>();
        static readonly Dictionary<FmodInstrumentData, int> sequence = new Dictionary<FmodInstrumentData, int>();
        static readonly Dictionary<FmodInstrumentData, int> lastPick = new Dictionary<FmodInstrumentData, int>();
        internal static readonly System.Random Rng = new System.Random();
        internal static Vector3 ListenerPosition;
        internal static bool ListenerSet;
        static int streams;
        static GameObject host;
        static AudioListener ownListener;
        static int lastUpdateFrame = -1;
        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        internal static bool Quitting;
        internal static bool LogVoices, LogCost;
        static readonly System.Diagnostics.Stopwatch updateWatch = new System.Diagnostics.Stopwatch();
        static long updateMax, updateTotal;
        static int updateFrames;
        static float lastReport;

        internal static bool Initialize()
        {
            if (Data != null) return Data.events.Length > 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var text = Resources.Load<TextAsset>("FmodData/events");
            Data = text != null ? JsonUtility.FromJson<FmodData>(text.text) : new FmodData();
            if (text != null) Resources.UnloadAsset(text);
            if (Data.events == null)
            {
                Debug.Log("RUB_FMOD no event data (Resources/FmodData/events.json): the game plays silently");
                Data = new FmodData
                {
                    banks = new string[0], events = new FmodEventData[0], snapshots = new FmodSnapshotData[0],
                    buses = new FmodBusData[0], vcas = new FmodVcaData[0], parameters = new FmodParameterData[0],
                    instruments = new FmodInstrumentData[0], clips = new FmodClipData[0],
                };
            }
            clips = new AudioClip[Data.clips.Length];
            Buses = new FmodBus[Data.buses.Length];
            for (int i = 0; i < Buses.Length; i++)
            {
                var bus = new FmodBus { Data = Data.buses[i], Index = i };
                if (bus.Data.parent >= 0 && bus.Data.parent < i) bus.Parent = Buses[bus.Data.parent];
                Buses[i] = bus;
            }
            VcaVolumes = new float[Data.vcas.Length];
            for (int i = 0; i < VcaVolumes.Length; i++) VcaVolumes[i] = 1f;
            Globals = new float[Data.parameters.Length];
            for (int i = 0; i < Globals.Length; i++) Globals[i] = Data.parameters[i].defaultValue;
            Events = new FmodEvent[Data.events.Length];
            for (int i = 0; i < Events.Length; i++) Events[i] = MakeEvent(Data.events[i], i);
            Application.quitting += () => Quitting = true;
            SceneManager.sceneUnloaded += scene => SweepClips();
            SceneManager.sceneLoaded += (scene, mode) => KeepOneListener();
            if (RubFlags.Has(ProbeFiles.Args, "-rub-fmod-preload")) SceneManager.sceneLoaded += (scene, mode) => PreloadBank(scene.name);
            LogVoices = RubFlags.Has(ProbeFiles.Args, "-rub-fmod-log");
            Silent = RubFlags.Has(ProbeFiles.Args, "-rub-fmod-silent");
            StreamGap = RubFlags.Number(ProbeFiles.Args, "-rub-fmod-stream-gap", 0f);
            WaitLoaded = RubFlags.Has(ProbeFiles.Args, "-rub-fmod-ready");
            if (WaitLoaded) Debug.Log("RUB_FMOD ready: in-memory voices wait for their clip's data");
            if (StreamGap > 0f) Debug.Log("RUB_FMOD stream gap " + StreamGap.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s");
            NoLoad = RubFlags.Has(ProbeFiles.Args, "-rub-fmod-noload");
            NoStreams = RubFlags.Has(ProbeFiles.Args, "-rub-fmod-nostreams");
            if (NoStreams) Debug.Log("RUB_FMOD probe: no streamed clips");
            if (Silent || NoLoad) Debug.Log("RUB_FMOD probe: " + (NoLoad ? "no clip loads, no voices" : "clips load, no voices"));
            LogCost = LogVoices || RubFlags.Has(ProbeFiles.Args, "-rub-fmod-cost");
            BuildPool();
            UpdateBuses();
            Debug.Log("RUB_FMOD " + Data.events.Length + " events, " + Data.snapshots.Length + " snapshots, " +
                      Data.clips.Length + " clips, " + MaxVoices + " voices; data read in " + watch.ElapsedMilliseconds + " ms; " +
                      "audio output " + AudioSettings.outputSampleRate + " Hz");
            return Data.events.Length > 0;
        }

        static FmodEvent MakeEvent(FmodEventData data, int index)
        {
            if (data.parameters == null) data.parameters = new int[0];
            if (data.placements == null) data.placements = new FmodPlacementData[0];
            if (data.markers == null) data.markers = new FmodMarkerData[0];
            if (data.transitions == null) data.transitions = new FmodTransitionData[0];
            if (data.tempos == null) data.tempos = new FmodTempoData[0];
            if (data.automation == null) data.automation = new FmodAutomationData[0];
            var ev = new FmodEvent { Data = data, Index = index, Gain = Decibels(data.volume) };
            ev.Bus = data.bus >= 0 && data.bus < Buses.Length ? Buses[data.bus] : null;
            foreach (FmodTransitionData t in data.transitions) ev.HasStopping |= t.stopping;
            return ev;
        }

        // The voices' object, DontDestroyOnLoad, with the one AudioListener (FMOD had its own output).
        static void BuildPool()
        {
            host = new GameObject("RubFmod");
            UnityEngine.Object.DontDestroyOnLoad(host);
            ownListener = host.AddComponent<AudioListener>();
            host.AddComponent<FmodHost>();
            for (int i = 0; i < MaxVoices; i++)
            {
                var voiceObject = new GameObject("Voice");
                voiceObject.transform.SetParent(host.transform, false);
                var source = voiceObject.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.spatialBlend = 0f;
                source.dopplerLevel = 0f;
                freeVoices.Add(new FmodVoice { Source = source });
            }
            KeepOneListener();
        }

        // Unity mixes for one AudioListener; the scenes' cameras have their own, which would warn every frame.
        static void KeepOneListener()
        {
            if (ownListener == null) return;
            foreach (AudioListener listener in UnityEngine.Object.FindObjectsOfType<AudioListener>())
                if (listener != ownListener) listener.enabled = false;
        }

        // The pool's object is being destroyed: the instances lose their voices, and the next voice asked for,
        // unless the player is quitting, makes a new pool.
        internal static void PoolLost()
        {
            for (int i = usedVoices.Count - 1; i >= 0; i--)
                if (usedVoices[i].Owner != null) usedVoices[i].Owner.Lose(usedVoices[i]);
            usedVoices.Clear();
            freeVoices.Clear();
            streams = 0;
            host = null;
            if (!Quitting) Debug.Log("RUB_FMOD the voices' object was destroyed: a new one at the next sound");
        }

        internal static float Decibels(float db) { return db <= -80f ? 0f : Mathf.Pow(10f, db / 20f); }

        // ------------------------------------------------------------ clips

        internal static int[] EventClips(FmodEvent ev)
        {
            if (ev.Clips != null) return ev.Clips;
            var found = new List<int>();
            var seen = new HashSet<int>();
            CollectClips(ev, found, seen, 0);
            ev.Clips = found.ToArray();
            foreach (int c in ev.Clips) ev.Streams |= Data.clips[c].stream;
            return ev.Clips;
        }

        static void CollectClips(FmodEvent ev, List<int> found, HashSet<int> seen, int depth)
        {
            if (depth > 4) return;
            foreach (FmodPlacementData placement in ev.Data.placements) CollectInstrument(Data.instruments[placement.instrument], found, seen, depth);
        }

        static void CollectInstrument(FmodInstrumentData instrument, List<int> found, HashSet<int> seen, int depth)
        {
            if (instrument.clip >= 0 && seen.Add(instrument.clip)) found.Add(instrument.clip);
            if (instrument.children != null)
                foreach (int child in instrument.children) CollectInstrument(Data.instruments[child], found, seen, depth);
            if (instrument.kind == 3 && instrument.@event >= 0) CollectClips(Events[instrument.@event], found, seen, depth + 1);
        }

        internal static void LoadClips(FmodEvent ev)
        {
            foreach (int c in EventClips(ev)) Clip(c);
        }

        internal static AudioClip Clip(int index)
        {
            if (clips[index] == null)
            {
                if (NoLoad || NoStreams && Data.clips[index].stream) return null;
                clips[index] = LoadTimer.Load<AudioClip>("FmodData/" + Data.clips[index].path);  // timed like the game's loads
                if (clips[index] == null) Debug.Log("RUB_FMOD no clip FmodData/" + Data.clips[index].path);
            }
            return clips[index];
        }

        internal static bool ClipsLoaded(FmodEvent ev)
        {
            foreach (int c in EventClips(ev))
                if (clips[c] == null || clips[c].loadState == AudioDataLoadState.Loading) return false;
            return true;
        }

        // --- mainmem (2026-11-21): the loaded clips for MainMem's RUB_MEM line: count, the in-memory ones' HEVAG bytes
        // (16 bytes per 28 samples per channel), the streamed ones apart, and the live instances and events with
        // loadSampleData held (what keeps clips from SweepClips).
        internal static string MemoryReport()
        {
            int loaded = 0, streamed = 0, refs = 0;
            long bytes = 0;
            for (int i = 0; i < clips.Length; i++)
            {
                AudioClip clip = clips[i];
                if (clip == null) continue;
                loaded++;
                if (clip.loadType == AudioClipLoadType.Streaming) streamed++;
                else bytes += (clip.samples + 27L) / 28L * 16L * clip.channels;
            }
            foreach (FmodEvent ev in Events)
                if (ev.SampleRefs > 0) refs++;
            int live = 0;
            foreach (FmodInstance instance in FmodNative.LiveInstances()) live++;
            return " fmodClips=" + loaded + " fmodClipMB=" + (bytes / 1048576.0).ToString("0.0", Inv) + " fmodStreams=" + streamed +
                   " fmodLive=" + live + " fmodSampleRefs=" + refs;
        }
        // --- end mainmem

        // After a scene unloads: the clips no live instance and no loadSampleData needs go, so memory holds the
        // current scene's sounds (FMOD unloads an event's samples when its last instance is released).
        static void SweepClips()
        {
            if (Data == null || Quitting) return;
            var needed = new bool[clips.Length];
            foreach (FmodEvent ev in Events)
            {
                if (ev.SampleRefs <= 0 && ev.Playing.Count == 0) continue;
                foreach (int c in EventClips(ev)) needed[c] = true;
            }
            foreach (FmodInstance instance in FmodNative.LiveInstances())
                foreach (int c in EventClips(instance.Event)) needed[c] = true;
            if (preloadBank != null && SceneManager.GetSceneByName(preloadScene).isLoaded)
                for (int i = 0; i < clips.Length; i++)
                    if (Data.clips[i].bank == preloadBank && !Data.clips[i].stream) needed[i] = true;
            int unloaded = 0;
            for (int i = 0; i < clips.Length; i++)
            {
                if (clips[i] == null || needed[i]) continue;
                Resources.UnloadAsset(clips[i]);
                clips[i] = null;
                unloaded++;
            }
            if (LogCost || unloaded > 0) Debug.Log("RUB_FMOD unloaded " + unloaded + " clips after a scene unload");
        }

        // A multi instrument's or scatterer's next entry: shuffle (random by weight, not the same twice running)
        // or in order.
        internal static int Pick(FmodInstrumentData instrument)
        {
            int count = instrument.children.Length;
            int index;
            if (!instrument.shuffle)
            {
                sequence.TryGetValue(instrument, out index);
                sequence[instrument] = (index + 1) % count;
            }
            else
            {
                int last;
                if (!lastPick.TryGetValue(instrument, out last)) last = -1;
                index = Weighted(instrument, last);
                lastPick[instrument] = index;
            }
            return instrument.children[index];
        }

        static int Weighted(FmodInstrumentData instrument, int exclude)
        {
            int count = instrument.children.Length;
            float total = 0f;
            for (int i = 0; i < count; i++)
                if (i != exclude || count == 1) total += Weight(instrument, i);
            double roll = Rng.NextDouble() * total;
            for (int i = 0; i < count; i++)
            {
                if (i == exclude && count > 1) continue;
                roll -= Weight(instrument, i);
                if (roll <= 0) return i;
            }
            return count - 1;
        }

        static float Weight(FmodInstrumentData instrument, int i)
        {
            return instrument.weights != null && i < instrument.weights.Length && instrument.weights[i] > 0f ? instrument.weights[i] : 1f;
        }

        // ------------------------------------------------------------ instances and voices

        internal static void Track(FmodInstance instance)
        {
            if (!updating.Contains(instance)) updating.Add(instance);
        }

        internal static void Untrack(FmodInstance instance) { updating.Remove(instance); }

        // A free voice, or the quietest one playing if it is quieter than the sound that wants one; null if none.
        internal static bool Silent, NoLoad, NoStreams;

        // -rub-fmod-preload: as a level loads (behind its loading screen), its bank's in-memory clips load, so the fight
        // makes no synchronous clip load (bugs (5): Ghost stopped right after a burst of them, mid-fight). The level's
        // bank is the one its name starts with (GhostLevel: Ghost).
        static string preloadScene, preloadBank;  // kept loaded by SweepClips while that scene is

        static void PreloadBank(string scene)
        {
            string bank = null;
            foreach (string b in Data.banks)
                if (b != "Master" && scene.StartsWith(b, StringComparison.Ordinal) && (bank == null || b.Length > bank.Length)) bank = b;
            if (bank == null) return;
            preloadScene = scene;
            preloadBank = bank;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int loaded = 0;
            for (int i = 0; i < Data.clips.Length; i++)
            {
                FmodClipData c = Data.clips[i];
                if (c.stream || c.bank != bank || clips[i] != null) continue;
                Clip(i);
                loaded++;
            }
            Debug.Log("RUB_FMOD preload " + scene + ": " + loaded + " clips of bank " + bank + " in " + watch.ElapsedMilliseconds + " ms");
        }
        internal static float StreamGap;
        internal static bool WaitLoaded;
        static int notReady;

        // -rub-fmod-ready: a voice not started because its clip's audio data isn't loaded yet.
        internal static void NotReady(FmodEvent ev, int clip, AudioDataLoadState state)
        {
            notReady++;
            if (LogVoices || notReady <= 20 || notReady % 100 == 0)
                Debug.Log("RUB_FMOD not ready: " + Name(ev) + " clip " + Data.clips[clip].path + " " + state + " (" + notReady + " voices)");
        }
        static int streamsHeld;

        // -rub-fmod-stream-gap: a streamed voice an instance doesn't open.
        internal static void StreamHeld(FmodEvent ev, int clip)
        {
            streamsHeld++;
            if (LogVoices || streamsHeld <= 5 || streamsHeld % 100 == 0)
                Debug.Log("RUB_FMOD stream gap: " + Name(ev) + " restarted within the gap, no voice of " + Data.clips[clip].path + " (" + streamsHeld + " held)");
        }

        internal static FmodVoice Allocate(bool stream, float gain)
        {
            if (Quitting || Silent || NoLoad) return null;
            if (host == null) BuildPool();  // Unity-null: destroyed (PoolLost)
            FmodVoice voice = null;
            if (!(stream && streams >= MaxStreams) && freeVoices.Count > 0)
            {
                voice = freeVoices[freeVoices.Count - 1];
                freeVoices.RemoveAt(freeVoices.Count - 1);
            }
            else
            {
                FmodVoice quietest = null;
                for (int i = 0; i < usedVoices.Count; i++)
                {
                    FmodVoice candidate = usedVoices[i];
                    if (stream && streams >= MaxStreams && !candidate.Stream) continue;
                    if (quietest == null || candidate.Volume < quietest.Volume) quietest = candidate;
                }
                if (quietest == null || quietest.Volume >= gain) return null;
                quietest.Owner.Lose(quietest);
                Free(quietest);
                freeVoices.Remove(quietest);
                voice = quietest;
            }
            usedVoices.Add(voice);
            if (stream) streams++;
            return voice;
        }

        internal static void Free(FmodVoice voice)
        {
            if (!usedVoices.Remove(voice)) return;
            if (voice.Source != null) voice.Source.Stop();
            voice.Logging = false;
            if (voice.Stream) streams--;
            voice.Owner = null;
            freeVoices.Add(voice);
        }

        internal static void LogStart(FmodVoice voice, double now, long sample)
        {
            voice.Logging = true;
            Debug.Log("RUB_FMOD voice " + Name(voice.Owner.Event) + " clip " + Data.clips[voice.Clip].path +
                      (voice.StartDsp <= now + 0.005 ? " plays now" : " scheduled at " + voice.StartDsp.ToString("F3", Inv)) +
                      " dsp=" + now.ToString("F3", Inv) + " from sample " + sample + (voice.Source.loop ? " looping" : "") +
                      " volume=" + voice.Volume.ToString("F3", Inv));
        }

        internal static void LogPlaying(FmodVoice voice, double now)
        {
            voice.Logging = false;
            AudioSource source = voice.Source;
            Debug.Log("RUB_FMOD " + (source.isPlaying ? "playing " : "NOT playing ") + Data.clips[voice.Clip].path +
                      " (" + Name(voice.Owner.Event) + ") dsp=" + now.ToString("F3", Inv) + " timeSamples=" + source.timeSamples +
                      " volume=" + source.volume.ToString("F3", Inv) + " loaded=" + source.clip.loadState);
        }

        internal static string Name(FmodEvent ev) { return ev.Data.path.Length > 0 ? ev.Data.path : "(nested " + ev.Index + ")"; }

        // ------------------------------------------------------------ mixer

        static readonly List<FmodSnapshotUse> sortedSnapshots = new List<FmodSnapshotUse>();

        // Also right away when a bus, a VCA or a snapshot changes, so an event started in the same frame (or before
        // the first one) doesn't take its bus for silent.
        internal static void UpdateBuses()
        {
            for (int i = 0; i < Buses.Length; i++)
            {
                Buses[i].SnapshotDb = Buses[i].Data.volume;
                Buses[i].Vca = 1f;
            }
            // Snapshots by priority, the highest last (it wins where two set the same bus); each moves the bus's
            // volume towards its own by its intensity.
            // memperf: an insertion sort (stable, a handful of snapshots); List.Sort made a delegate, 40 B, every frame
            sortedSnapshots.Clear();
            for (int s = 0; s < Snapshots.Count; s++)
            {
                FmodSnapshotUse use = Snapshots[s];
                int at = sortedSnapshots.Count;
                while (at > 0 && sortedSnapshots[at - 1].Data.priority > use.Data.priority) at--;
                sortedSnapshots.Insert(at, use);
            }
            for (int s = 0; s < sortedSnapshots.Count; s++)
            {
                FmodSnapshotUse use = sortedSnapshots[s];
                float t = Mathf.Clamp01(use.Intensity);
                for (int i = 0; i < use.Data.buses.Length; i++)
                {
                    if (use.Data.properties[i] != 0) continue;
                    FmodBus bus = Buses[use.Data.buses[i]];
                    bus.SnapshotDb += (use.Data.values[i] - bus.SnapshotDb) * t;
                }
            }
            for (int v = 0; v < Data.vcas.Length; v++)
            {
                float gain = VcaVolumes[v] * Decibels(Data.vcas[v].volume);
                foreach (int b in Data.vcas[v].buses) Buses[b].Vca *= gain;
            }
            for (int i = 0; i < Buses.Length; i++)  // parents first (fmod_rules writes them so)
            {
                FmodBus bus = Buses[i];
                float own = bus.Muted ? 0f : Decibels(bus.SnapshotDb) * bus.Fader * bus.Vca;
                bus.Gain = (bus.Parent != null ? bus.Parent.Gain : 1f) * own;
                bus.ChainPaused = bus.Paused || (bus.Parent != null && bus.Parent.ChainPaused);
            }
        }

        internal static bool BusContains(FmodBus outer, FmodBus bus)
        {
            for (FmodBus b = bus; b != null; b = b.Parent)
                if (b == outer) return true;
            return false;
        }

        // FMOD's distance rolloff (DSP_PAN_3D_ROLLOFF_TYPE) from the listener, and the pan of the direction.
        internal static float Spatialize(float min, float max, int rolloff, Vector3 position, out float pan, out float distance)
        {
            pan = 0f;
            Vector3 listener = ListenerPosition;
            if (!ListenerSet)
            {
                Camera camera = Camera.main;
                if (camera == null)
                {
                    distance = 0f;
                    return 1f;
                }
                listener = camera.transform.position;
            }
            Vector3 offset = position - listener;
            offset.z = 0f;  // a side view: the camera's depth is not distance
            distance = offset.magnitude;
            min = Mathf.Max(0.0001f, min);
            max = Mathf.Max(min, max);
            pan = Mathf.Clamp(offset.x / Mathf.Max(distance, min), -1f, 1f) * PanWidth;
            if (distance <= min) return 1f;
            if (distance >= max && rolloff != 2) return 0f;
            float linear = 1f - (distance - min) / (max - min);
            switch (rolloff)
            {
                case 1:                                                   // linear
                case 4: return linear;                                    // custom: its curve is not read
                case 2: return min / Mathf.Min(distance, max);            // inverse
                case 3: return Mathf.Min(min / distance, linear * linear); // inverse tapered
                case 0:                                                   // linear squared
                default: return linear * linear;
            }
        }

        // ------------------------------------------------------------ the frame

        internal static void Update()
        {
            if (Data == null || Quitting || lastUpdateFrame == Time.frameCount) return;
            lastUpdateFrame = Time.frameCount;
            if (!LogCost)
            {
                UpdateInstances();
                return;
            }
            updateWatch.Reset();
            updateWatch.Start();
            UpdateInstances();
            updateWatch.Stop();
            long ticks = updateWatch.ElapsedTicks;
            updateMax = Math.Max(updateMax, ticks);
            updateTotal += ticks;
            updateFrames++;
            float time = Time.realtimeSinceStartup;
            if (time - lastReport < 5f) return;
            int playing = 0;
            for (int i = 0; i < usedVoices.Count; i++)
                if (usedVoices[i].Source.isPlaying) playing++;
            double toMicroseconds = 1e6 / System.Diagnostics.Stopwatch.Frequency;
            int loaded = 0;
            for (int i = 0; i < clips.Length; i++) if (clips[i] != null) loaded++;
            Debug.Log("RUB_FMOD frame cost avg=" + (updateTotal * toMicroseconds / Math.Max(1, updateFrames)).ToString("F0", Inv) +
                      " us max=" + (updateMax * toMicroseconds).ToString("F0", Inv) + " us over " + updateFrames + " frames; instances=" +
                      updating.Count + " voices=" + usedVoices.Count + "/" + MaxVoices + " playing=" + playing + " streams=" + streams +
                      " snapshots=" + Snapshots.Count + " clips loaded=" + loaded);
            lastReport = time;
            updateTotal = updateMax = 0;
            updateFrames = 0;
        }

        static void UpdateInstances()
        {
            UpdateBuses();
            double now = AudioSettings.dspTime;
            for (int i = updating.Count - 1; i >= 0; i--)
            {
                if (i >= updating.Count) continue;  // an update stopped others
                FmodInstance instance = updating[i];
                if (instance.Update(now)) continue;
                updating.Remove(instance);
                if (instance.Released) FmodNative.Recycle(instance);
            }
        }
    }

    sealed class FmodHost : MonoBehaviour
    {
        // FMOD for Unity's RuntimeManager calls Studio::System::update after its emitters move; this is the
        // fallback when it doesn't run (FmodRuntime.Update runs once a frame).
        void LateUpdate() { FmodRuntime.Update(); }

        void OnDestroy() { FmodRuntime.PoolLost(); }
    }
}

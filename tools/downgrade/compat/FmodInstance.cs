using System;
using System.Collections.Generic;
using UnityEngine;

// One FMOD Studio event instance on Unity's audio: the timeline, parameters, voices, nested events and snapshots.
// FmodRuntime.cs says how it plays; FmodNative.cs hands out the handles.

// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    sealed class FmodInstance
    {
        // FMOD.Studio.PLAYBACK_STATE
        internal const int PLAYING = 0, STOPPED = 2, STARTING = 3, STOPPING = 4;
        const double Rate = 48000.0;
        const double MinVoice = Rate / 50;  // 20 ms
        const float MinRelease = 0.03f;     // STOP_MODE.ALLOWFADEOUT without an AHDSR: a short fade, not a click
        const float StoppingLimit = 120f;   // seconds an event "stopping" through its own timeline may take

        internal FmodEvent Event;
        internal int Generation, Slot = -1;
        internal int State = STOPPED;
        internal Vector3 Position;
        internal float Volume = 1f, Pitch = 1f;
        internal float MinDistance = -1f, MaxDistance = -1f;  // EVENT_PROPERTY overrides; -1: the event's
        internal FmodInstance Parent;
        internal IntPtr UserData;

        bool released, paused, effectivePaused, started, virtualVoices, stopping, fading, resuming;
        float gain = 1f, audibleGain = 1f, pan, distance;
        bool noStreams;  // -rub-fmod-stream-gap: started right after another instance of its (3D) event
        Dictionary<int, float> streamStarts;  // -rub-fmod-stream-gap: when this instance last started each streamed clip
        float[] parameters = new float[0];
        bool[] active = new bool[0];
        double[] spawnAt = new double[0];        // scatterers' next sound
        FmodSnapshotUse[] snapshotUses = new FmodSnapshotUse[0];
        readonly List<FmodVoice> voices = new List<FmodVoice>();
        readonly List<FmodInstance> children = new List<FmodInstance>();
        readonly List<int> childGenerations = new List<int>(), childPlacements = new List<int>();
        FmodSnapshotUse ownSnapshot;
        float randomDb, randomPitch;
        double startDsp, fadeStart, fadeEnd;
        float silentFor, stoppingFor;

        // The cursor: from dsp time segmentDsp on, the timeline is at segmentPos + (dsp - segmentDsp) * Rate. A
        // jump planned ahead waits in the list until its time.
        readonly double[] segmentDsp = new double[8], segmentPos = new double[8];
        int segments;
        double planDsp, planPos;
        double jumpTo = -1;
        bool landed, includeStart, timelineDone;
        int jumpFadeIn;

        internal float ChildGain { get { return gain; } }
        internal float ChildAudibleGain { get { return audibleGain; } }

        // A nested event's: recycled when it stops (FmodRuntime's update), never handed out.
        internal void MarkInternal() { released = true; }
        internal float ChildPan { get { return pan; } }
        internal bool Released { get { return released; } }
        internal bool EffectivePaused { get { return effectivePaused; } }
        internal bool Paused { get { return paused; } }
        internal float FinalVolume { get { return gain; } }

        internal void Reset(FmodEvent ev)
        {
            Event = ev;
            State = STOPPED;
            Position = Vector3.zero;
            Volume = Pitch = 1f;
            MinDistance = MaxDistance = -1f;
            Parent = null;
            UserData = IntPtr.Zero;
            released = paused = effectivePaused = started = stopping = fading = resuming = virtualVoices = false;
            int count = ev.Data.parameters.Length;
            if (parameters.Length != count) parameters = new float[count];
            for (int i = 0; i < count; i++) parameters[i] = FmodRuntime.Data.parameters[ev.Data.parameters[i]].defaultValue;
            int placements = ev.Data.placements.Length;
            if (active.Length != placements)
            {
                active = new bool[placements];
                spawnAt = new double[placements];
                snapshotUses = new FmodSnapshotUse[placements];
            }
            for (int i = 0; i < placements; i++)
            {
                active[i] = false;
                snapshotUses[i] = null;
            }
            children.Clear();
            childGenerations.Clear();
            childPlacements.Clear();
            ownSnapshot = null;
        }

        // ------------------------------------------------------------ parameters

        internal int SlotOf(int parameter)
        {
            int[] slots = Event.Data.parameters;
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] == parameter) return i;
            return -1;
        }

        internal float Parameter(int slot)
        {
            int index = Event.Data.parameters[slot];
            return FmodRuntime.Data.parameters[index].global ? FmodRuntime.Globals[index] : parameters[slot];
        }

        internal void SetParameter(int slot, float value)
        {
            FmodParameterData data = FmodRuntime.Data.parameters[Event.Data.parameters[slot]];
            parameters[slot] = Mathf.Clamp(value, data.minimum, data.maximum);
            // Nested events see their parent's parameters of the same name (TitleMenu's WhiteRoom_to_Title).
            for (int c = 0; c < children.Count; c++)
            {
                if (!ChildAlive(c)) continue;
                int childSlot = children[c].SlotOf(Event.Data.parameters[slot]);
                if (childSlot >= 0) children[c].SetParameter(childSlot, value);
            }
        }

        bool Holds(int[] slots, float[] minimum, float[] maximum)
        {
            for (int c = 0; c < slots.Length; c++)
            {
                float value = Parameter(slots[c]);
                FmodParameterData data = FmodRuntime.Data.parameters[Event.Data.parameters[slots[c]]];
                float low = minimum[c], high = maximum[c];
                // A discrete parameter's condition is the values from its minimum up to (not including) its
                // maximum (RubyMovementType's [0, 1), [1, 2)); a continuous one's includes both ends.
                bool inside = data.discrete ? value >= low && (value < high || (high <= low && value == low))
                    : value >= low && value <= high;
                if (!inside) return false;
            }
            return true;
        }

        // ------------------------------------------------------------ control

        internal int TimelineMilliseconds
        {
            get { return !started ? 0 : (int)((effectivePaused ? planPos : Cursor(AudioSettings.dspTime)) / 48.0); }
        }

        double Cursor(double dsp)
        {
            int i = segments - 1;
            while (i > 0 && segmentDsp[i] > dsp) i--;
            return segments == 0 ? 0 : segmentPos[i] + Math.Max(0, dsp - segmentDsp[i]) * Rate;
        }

        internal void Start() { StartAt(AudioSettings.dspTime, 0); }

        // Starts the timeline at position (samples) from dsp time dsp on (a nested event, at its parent's sample).
        internal void StartAt(double dsp, double position)
        {
            FmodEventData data = Event.Data;
            if (data.snapshot >= 0)
            {
                if (ownSnapshot == null)
                {
                    FmodSnapshotData snapshot = FmodRuntime.Data.snapshots[data.snapshot];
                    ownSnapshot = new FmodSnapshotUse { Data = snapshot, Intensity = snapshot.intensity };
                    FmodRuntime.Snapshots.Add(ownSnapshot);
                    FmodRuntime.UpdateBuses();
                }
                State = PLAYING;
                started = true;
                return;
            }
            if (started) Finish(true);
            float time = Time.realtimeSinceStartup;
            if (data.cooldown > 0f && time - Event.LastStart < data.cooldown) return;  // FMOD skips it
            noStreams = FmodRuntime.StreamGap > 0f && data.is3D && time - Event.LastStart < FmodRuntime.StreamGap;  // -rub-fmod-stream-gap
            if (streamStarts != null) streamStarts.Clear();
            Event.LastStart = time;
            // FMOD's default stealing for an event at its instance limit: the oldest instance stops.
            if (data.maxInstances > 0)
            {
                while (Event.Playing.Count >= data.maxInstances)
                {
                    FmodInstance oldest = Event.Playing[0];
                    oldest.Stop(true);
                    Event.Playing.Remove(oldest);
                }
            }
            FmodRuntime.LoadClips(Event);
            randomDb = -Random01() * data.volumeRandom;
            randomPitch = RandomCentered(data.pitchRandom);
            started = true;
            stopping = fading = false;
            stoppingFor = 0f;
            State = PLAYING;
            if (!Event.Playing.Contains(this)) Event.Playing.Add(this);
            FmodRuntime.Track(this);
            startDsp = Math.Max(dsp, AudioSettings.dspTime);
            effectivePaused = WantsPause();
            if (effectivePaused) planPos = position;
            else Restart(Math.Max(dsp, AudioSettings.dspTime), position, true);
        }

        internal void Seek(int milliseconds)
        {
            if (!started || State == STOPPED) return;
            double position = Math.Max(0, milliseconds * 48.0);
            if (effectivePaused)
            {
                planPos = position;
                return;
            }
            StopEverything();
            Restart(AudioSettings.dspTime, position, true);
        }

        void Restart(double now, double position, bool atStart)
        {
            segments = 1;
            segmentDsp[0] = now;
            segmentPos[0] = position;
            planDsp = now;
            planPos = position;
            landed = true;
            includeStart = atStart;
            timelineDone = false;
            for (int i = 0; i < active.Length; i++) active[i] = false;
            Update(AudioSettings.dspTime);  // not now: a nested event's start can be ahead of the clock
        }

        internal void SetPaused(bool value) { paused = value; }

        bool WantsPause()
        {
            return paused || (Event.Bus != null && Event.Bus.ChainPaused) || (Parent != null && Parent.effectivePaused);
        }

        // Paused (the instance, a bus it plays on, or its parent): the cursor stops where it is and the voices
        // go; they start again from there, with the nested events and the looping sounds, not the one-shots.
        void ApplyPause(double now)
        {
            bool wanted = WantsPause();
            if (wanted == effectivePaused) return;
            effectivePaused = wanted;
            if (wanted)
            {
                planPos = Cursor(now);
                StopEverything();
            }
            else
            {
                resuming = true;
                Restart(now, planPos, false);
                resuming = false;
            }
        }

        internal void Stop(bool immediate)
        {
            if (Event.Data.snapshot >= 0)
            {
                if (ownSnapshot != null) FmodRuntime.Snapshots.Remove(ownSnapshot);
                ownSnapshot = null;
                FmodRuntime.UpdateBuses();
                State = STOPPED;
                started = false;
                if (released) FmodNative.Recycle(this);
                return;
            }
            if (State == STOPPED) return;
            if (immediate || effectivePaused || (voices.Count == 0 && LiveChildren() == 0 && !Event.HasStopping))
            {
                Finish(true);
                return;
            }
            if (State == STOPPING) return;
            State = STOPPING;
            for (int c = 0; c < children.Count; c++)
                if (ChildAlive(c)) children[c].Stop(false);
            if (Event.HasStopping)
            {
                // The event's own ending: its "stopping" transitions now hold (Master_LevelBGM_Memory jumps to its
                // end marker) and it plays on to the end of its timeline.
                stopping = true;
                return;
            }
            float release = Mathf.Max(MinRelease, Event.Data.release);
            for (int i = 0; i < active.Length; i++)
                if (active[i]) release = Mathf.Max(release, Instrument(i).release);
            fading = true;
            fadeStart = AudioSettings.dspTime;
            fadeEnd = fadeStart + release;
        }

        internal void Release()
        {
            released = true;
            if (State == STOPPED) FmodNative.Recycle(this);
        }

        void Finish(bool immediate)
        {
            StopEverything();
            started = false;
            stopping = fading = false;
            State = STOPPED;
            Event.Playing.Remove(this);
        }

        void StopEverything()
        {
            for (int i = voices.Count - 1; i >= 0; i--) FmodRuntime.Free(voices[i]);
            voices.Clear();
            for (int c = 0; c < children.Count; c++)
                if (ChildAlive(c)) children[c].Stop(true);
            children.Clear();
            childGenerations.Clear();
            childPlacements.Clear();
            for (int i = 0; i < snapshotUses.Length; i++) RemoveSnapshot(i);
        }

        void RemoveSnapshot(int placement)
        {
            if (snapshotUses[placement] == null) return;
            FmodRuntime.Snapshots.Remove(snapshotUses[placement]);
            snapshotUses[placement] = null;
        }

        internal void Lose(FmodVoice voice) { voices.Remove(voice); }

        bool ChildAlive(int c)
        {
            FmodInstance child = children[c];
            return child.Generation == childGenerations[c] && child.State != STOPPED;
        }

        int LiveChildren()
        {
            int live = 0;
            for (int c = 0; c < children.Count; c++)
                if (ChildAlive(c)) live++;
            return live;
        }

        FmodInstrumentData Instrument(int placement) { return FmodRuntime.Data.instruments[Event.Data.placements[placement].instrument]; }

        // ------------------------------------------------------------ the frame

        // One frame: plan ahead, mix the voices. Returns false once the instance has stopped.
        internal bool Update(double now)
        {
            FmodEventData data = Event.Data;
            if (data.snapshot >= 0) return State != STOPPED;
            if (State == STOPPED) return false;
            if (FmodRuntime.Quitting) return true;
            ApplyPause(now);
            if (effectivePaused) return true;
            while (segments > 1 && segmentDsp[1] <= now)
            {
                for (int i = 1; i < segments; i++)
                {
                    segmentDsp[i - 1] = segmentDsp[i];
                    segmentPos[i - 1] = segmentPos[i];
                }
                segments--;
            }
            ComputeGain(now);
            if (fading && now >= fadeEnd)
            {
                Finish(true);
                return false;
            }
            if (stopping)
            {
                stoppingFor += Time.unscaledDeltaTime;
                if (stoppingFor > StoppingLimit)
                {
                    Finish(true);
                    return false;
                }
            }
            // Out of hearing (muted, or past the maximum distance) the voices go, after a moment, so that a fade
            // to silence doesn't cut a sound that comes straight back. Nested events and snapshots carry on.
            // Not counting the attack and the stop's fade: an event's attack starts it at 0.
            bool audible = audibleGain > 0.0005f;
            silentFor = audible ? 0f : silentFor + Time.unscaledDeltaTime;
            if (!audible && !virtualVoices && (audibleGain == 0f || silentFor > 0.25f))
            {
                virtualVoices = true;
                if (FmodRuntime.LogVoices) Debug.Log("RUB_FMOD inaudible " + FmodRuntime.Name(Event) + " gain=" + audibleGain + " dsp=" + now);
                for (int i = voices.Count - 1; i >= 0; i--) FmodRuntime.Free(voices[i]);
                voices.Clear();
            }
            else if (audible && virtualVoices)
            {
                virtualVoices = false;
                if (FmodRuntime.LogVoices) Debug.Log("RUB_FMOD audible again " + FmodRuntime.Name(Event) + " dsp=" + now);
                Revive(now);
            }
            if (!fading)
            {
                Plan(now + (Event.Streams ? FmodRuntime.StreamLookahead : FmodRuntime.Lookahead));
                Sheets(now);
                Scatter(now);
            }
            double cursor = Cursor(now);
            UpdateSnapshots(cursor);
            for (int i = voices.Count - 1; i >= 0; i--)
            {
                FmodVoice voice = voices[i];
                if (voice.Logging && now >= voice.StartDsp + 0.03) FmodRuntime.LogPlaying(voice, now);
                if (now >= voice.EndDsp || (now > voice.StartDsp + 0.1 && !voice.Source.isPlaying))
                {
                    voices.RemoveAt(i);
                    FmodRuntime.Free(voice);
                    continue;
                }
                Mix(voice, cursor, now);
            }
            if (timelineDone && voices.Count == 0 && LiveChildren() == 0 && !LoopingSheetActive())
            {
                Finish(true);
                return false;
            }
            return true;
        }

        void ComputeGain(double now)
        {
            FmodEventData data = Event.Data;
            float g = Event.Gain * Volume * FmodRuntime.Decibels(randomDb);
            float parentEnvelope = 1f;
            pan = 0f;
            if (Parent != null)
            {
                // The parent's attack and stop fade reach the voices, not the decision to go virtual.
                g *= Parent.ChildAudibleGain;
                parentEnvelope = Parent.ChildAudibleGain > 0f ? Parent.ChildGain / Parent.ChildAudibleGain : 0f;
                pan = Parent.ChildPan;
            }
            else
            {
                if (Event.Bus != null) g *= Event.Bus.Gain;
                if (data.is3D)
                {
                    float min = MinDistance >= 0 ? MinDistance : data.minDistance;
                    float max = MaxDistance >= 0 ? MaxDistance : data.maxDistance;
                    g *= FmodRuntime.Spatialize(min, max, data.rolloff, Position, out pan, out distance);
                }
                else distance = DistanceTo();
            }
            // The built-in distance parameters follow the listener.
            for (int s = 0; s < data.parameters.Length; s++)
            {
                FmodParameterData p = FmodRuntime.Data.parameters[data.parameters[s]];
                if (p.distance) parameters[s] = Mathf.Clamp(distance, p.minimum, p.maximum);
            }
            audibleGain = g;
            g *= parentEnvelope;
            if (data.attack > 0f) g *= Mathf.Clamp01((float)(now - startDsp) / data.attack);
            if (fading) g *= Mathf.Clamp01((float)((fadeEnd - now) / Math.Max(1e-4, fadeEnd - fadeStart)));
            gain = g;
        }

        float DistanceTo()
        {
            if (!FmodRuntime.ListenerSet) return 0f;
            Vector3 offset = Position - FmodRuntime.ListenerPosition;
            offset.z = 0f;
            return offset.magnitude;
        }

        bool LoopingSheetActive()
        {
            FmodPlacementData[] placements = Event.Data.placements;
            for (int i = 0; i < placements.Length; i++)
                if (placements[i].sheet && active[i] && Instrument(i).loopCount != 0) return true;
            return false;
        }

        void Mix(FmodVoice voice, double cursor, double now)
        {
            FmodEventData data = Event.Data;
            FmodPlacementData placement = data.placements[voice.Placement];
            float db = voice.Db, semitones = voice.Pitch, fade = 1f;
            int[] automation = placement.automation;
            for (int i = 0; i < automation.Length; i++)
            {
                FmodAutomationData curve = data.automation[automation[i]];
                if (curve.property == 3) continue;
                float x = curve.parameter < 0 ? (float)cursor : Parameter(curve.parameter);
                float y = Evaluate(curve, x);
                if (curve.property == 0) db += y;
                else if (curve.property == 1) semitones += y;
                else fade *= Mathf.Clamp01(y);
            }
            if (voice.Attack > 0f) fade *= Mathf.Clamp01((float)(now - voice.StartDsp) / voice.Attack);
            if (voice.FadeInEnd > 0 && now < voice.FadeInEnd)
                fade *= Mathf.Clamp01((float)(1.0 - (voice.FadeInEnd - now) / Math.Max(1e-4, voice.FadeInEnd - voice.StartDsp)));
            if (voice.FadeOutEnd > 0 && now > voice.FadeOutStart)
                fade *= Mathf.Clamp01((float)((voice.FadeOutEnd - now) / Math.Max(1e-4, voice.FadeOutEnd - voice.FadeOutStart)));
            float volume = Mathf.Min(1f, gain * fade * Mathf.Pow(10f, db / 20f));
            if (Math.Abs(volume - voice.Volume) > 0.002f) voice.Source.volume = voice.Volume = volume;
            if (Math.Abs(pan - voice.Pan) > 0.01f) voice.Source.panStereo = voice.Pan = pan;
            float ratio = Mathf.Pow(2f, (semitones + randomPitch + data.pitch) / 12f) * Pitch;
            if (Math.Abs(ratio - voice.Ratio) > 0.001f) voice.Source.pitch = voice.Ratio = ratio;
        }

        static float Evaluate(FmodAutomationData curve, float x)
        {
            float[] xs = curve.x, ys = curve.y;
            if (xs.Length == 0) return 0f;
            if (x <= xs[0]) return ys[0];
            for (int i = 1; i < xs.Length; i++)
            {
                if (x > xs[i]) continue;
                if (curve.step != null && i - 1 < curve.step.Length && curve.step[i - 1]) return ys[i - 1];
                return ys[i - 1] + (ys[i] - ys[i - 1]) * (x - xs[i - 1]) / Math.Max(1e-6f, xs[i] - xs[i - 1]);
            }
            return ys[ys.Length - 1];
        }

        // ------------------------------------------------------------ the timeline

        // Plans the timeline from planPos (at planDsp) up to horizon: instruments entering and leaving their
        // regions and jumps, each at its dsp time. After a frame longer than the lookahead (a level load) what
        // fell in the gap is planned all the same, its voices starting now.
        void Plan(double horizon)
        {
            FmodEventData data = Event.Data;
            for (int guard = 0; guard < 8 && planDsp < horizon && !timelineDone; guard++)
            {
                double windowEnd = planPos + (horizon - planDsp) * Rate;
                double jumpAt = double.MaxValue;
                int jump = -1;
                for (int t = 0; t < data.transitions.Length; t++)
                {
                    FmodTransitionData transition = data.transitions[t];
                    double at;
                    if (transition.start == transition.end)
                    {
                        at = transition.start;
                        bool crossed = includeStart ? at >= planPos : at > planPos;
                        if (!crossed || at > windowEnd) continue;
                    }
                    else
                    {
                        at = Quantize(Math.Max(planPos, transition.start), transition);
                        if (at >= transition.end || at > windowEnd) continue;
                    }
                    if (at < jumpAt && TransitionHolds(transition))
                    {
                        jumpAt = at;
                        jump = t;
                    }
                }
                double until = jump >= 0 ? jumpAt : windowEnd;
                jumpTo = jump >= 0 ? data.transitions[jump].destination : -1;
                Placements(planPos, until);
                jumpTo = -1;
                includeStart = false;
                landed = false;
                if (jump < 0)
                {
                    planPos = windowEnd;
                    planDsp = horizon;
                    if (planPos > data.length) timelineDone = true;
                    break;
                }
                FmodTransitionData taken = data.transitions[jump];
                double jumpDsp = planDsp + (jumpAt - planPos) / Rate;
                double destination = taken.destination;
                double fadeOut = taken.fadeOut / Rate;
                for (int i = 0; i < data.placements.Length; i++)
                {
                    if (!active[i]) continue;
                    FmodPlacementData p = data.placements[i];
                    bool inside = destination >= p.start && destination < p.start + (double)p.length;
                    if (p.sheet) continue;
                    FmodInstrumentData instrument = Instrument(i);
                    if (instrument.kind == 3)
                    {
                        // A nested event follows its parent's jumps inside its region, and stops when one leaves it.
                        if (inside) SeekChildren(i, jumpDsp, destination - p.start);
                        else EndPlacement(i, jumpDsp, fadeOut);
                        continue;
                    }
                    if (p.async || instrument.kind >= 2)
                    {
                        if (!inside) EndPlacement(i, jumpDsp, fadeOut);
                        continue;
                    }
                    // Sync instruments the jump leaves (or moves within) end at it; the destination's start there.
                    // A looping one whose loop the jump repeats exactly plays on.
                    if (LoopsOver(i, jumpAt, destination)) continue;
                    EndPlacement(i, jumpDsp, fadeOut);
                }
                planPos = destination;
                planDsp = jumpDsp;
                landed = true;
                if (segments == segmentDsp.Length) segments--;
                segmentDsp[segments] = jumpDsp;
                segmentPos[segments] = destination;
                segments++;
                jumpFadeIn = taken.fadeIn;
                Placements(planPos, planPos);
                jumpFadeIn = 0;
                landed = false;
            }
        }

        bool TransitionHolds(FmodTransitionData transition)
        {
            if (transition.stopping && !stopping) return false;
            if (!Holds(transition.parameters, transition.minimum, transition.maximum)) return false;
            return transition.chance >= 100f || FmodRuntime.Rng.NextDouble() * 100.0 < transition.chance;
        }

        // Whether a jump from at back to destination is one turn of placement's looping clip, which then needs no
        // new voice: a loop region over a whole looping waveform.
        bool LoopsOver(int placement, double at, double destination)
        {
            FmodPlacementData where = Event.Data.placements[placement];
            FmodInstrumentData instrument = Instrument(placement);
            if (instrument.loopCount == 0 || instrument.clip < 0 || instrument.pitchRandom > 0f) return false;
            if (destination < where.start || destination >= where.start + (double)where.length) return false;
            FmodClipData clip = FmodRuntime.Data.clips[instrument.clip];
            double turn = clip.samples * Rate / clip.rate / Math.Pow(2.0, (randomPitch + instrument.pitch + Event.Data.pitch) / 12.0);
            return Math.Abs(at - destination - turn) < 64;
        }

        // A region transition's jump point: the next beat (quantization 1) or bar (2) of the event's tempo, times
        // the count.
        double Quantize(double position, FmodTransitionData transition)
        {
            FmodTempoData[] tempos = Event.Data.tempos;
            if (transition.quantization == 0 || tempos.Length == 0) return position;
            FmodTempoData tempo = tempos[0];
            for (int i = 1; i < tempos.Length; i++)
                if (tempos[i].position <= position) tempo = tempos[i];
            double grid = 60.0 / Math.Max(1f, tempo.bpm) * Rate * (transition.quantization >= 2 ? Math.Max(1, tempo.upper) : 1)
                          * Math.Max(1, transition.quantizationCount);
            double n = Math.Ceiling((position - tempo.position) / grid - 1e-9);
            return tempo.position + Math.Max(0, n) * grid;
        }

        // Instruments whose regions start or end in (from, to]; on landing (a start, a jump), first the ones the
        // cursor is in.
        void Placements(double from, double to)
        {
            FmodPlacementData[] placements = Event.Data.placements;
            for (int i = 0; i < placements.Length; i++)
            {
                FmodPlacementData placement = placements[i];
                if (placement.sheet) continue;
                double start = placement.start, end = placement.start + (double)placement.length;
                if (landed)
                {
                    if (from >= start && from < end && !active[i])
                    {
                        active[i] = true;
                        Trigger(i, planDsp, from - start);
                    }
                    else if ((from < start || from >= end) && active[i]) active[i] = false;
                }
                if (start > from && start <= to && !active[i])
                {
                    active[i] = true;
                    Trigger(i, planDsp + (start - from) / Rate, 0);
                }
                if (end > from && end <= to && active[i] && !(jumpTo >= 0 && end >= to && LoopsOver(i, to, jumpTo)))
                {
                    // A region a jump at its very end returns into stays (a loop region the size of the region).
                    if (jumpTo >= 0 && end >= to && jumpTo >= start && jumpTo < end && (Instrument(i).kind >= 2 || placement.async)) continue;
                    EndPlacement(i, planDsp + (end - from) / Rate, 0);
                }
            }
        }

        void EndPlacement(int placement, double dsp, double fadeOut)
        {
            FmodPlacementData where = Event.Data.placements[placement];
            FmodInstrumentData instrument = Instrument(placement);
            active[placement] = false;
            switch (instrument.kind)
            {
                case 3:
                    for (int c = 0; c < children.Count; c++)
                        if (childPlacements[c] == placement && ChildAlive(c)) children[c].Stop(false);
                    return;
                case 4:
                    RemoveSnapshot(placement);
                    return;
                case 2:
                    return;  // the scatterer stops spawning
            }
            for (int v = 0; v < voices.Count; v++)
            {
                FmodVoice voice = voices[v];
                if (voice.Placement != placement) continue;
                if (where.async || where.sheet)
                {
                    voice.Source.loop = false;  // a looping async sound finishes its turn
                    continue;
                }
                if (voice.EndDsp <= dsp) continue;
                if (fadeOut > 0)
                {
                    // A transition's fade: the sound plays on past the jump, fading out.
                    voice.FadeOutStart = dsp;
                    voice.FadeOutEnd = dsp + fadeOut;
                    voice.EndDsp = dsp + fadeOut;
                }
                else voice.EndDsp = dsp;
                voice.Source.SetScheduledEndTime(voice.EndDsp);
            }
        }

        // For an instance that becomes audible again: the sync voices the cursor is in, at the cursor, and the
        // looping async ones (ambiences) from their start; not the one-shots.
        void Revive(double now)
        {
            // A jump already planned (a nested event's start or seek ahead of the clock): from there.
            if (segments > 0 && segmentDsp[segments - 1] > now) now = segmentDsp[segments - 1];
            double cursor = Cursor(now);
            FmodPlacementData[] placements = Event.Data.placements;
            for (int i = 0; i < placements.Length; i++)
            {
                if (!active[i] || Instrument(i).kind > 1) continue;
                bool async = placements[i].async || placements[i].sheet;
                if (!async) Spawn(i, now, cursor - placements[i].start);
                else if (Instrument(i).loopCount != 0) Spawn(i, now, 0);
            }
        }

        // Instruments on a parameter sheet play while their parameter is in range.
        void Sheets(double now)
        {
            FmodPlacementData[] placements = Event.Data.placements;
            for (int i = 0; i < placements.Length; i++)
            {
                FmodPlacementData p = placements[i];
                if (!p.sheet) continue;
                bool holds = Holds(p.parameters, p.minimum, p.maximum);
                if (holds && !active[i])
                {
                    active[i] = true;
                    if (!(resuming && Instrument(i).loopCount == 0)) Trigger(i, now, 0);
                }
                else if (!holds && active[i]) EndPlacement(i, now, 0);
            }
        }

        void Scatter(double now)
        {
            FmodPlacementData[] placements = Event.Data.placements;
            for (int i = 0; i < placements.Length; i++)
            {
                if (!active[i] || placements[i].sheet && !Holds(placements[i].parameters, placements[i].minimum, placements[i].maximum)) continue;
                FmodInstrumentData instrument = Instrument(i);
                if (instrument.kind != 2 || now < spawnAt[i]) continue;
                if (instrument.children.Length > 0) Spawn(i, Math.Max(now, spawnAt[i]), 0);
                spawnAt[i] = Math.Max(now, spawnAt[i]) + NextInterval(instrument);
            }
        }

        static double NextInterval(FmodInstrumentData instrument)
        {
            double rate = Math.Max(1f, instrument.spawnRate) / 100.0;
            double interval = instrument.intervalMin + FmodRuntime.Rng.NextDouble() * Math.Max(0f, instrument.intervalMax - instrument.intervalMin);
            return Math.Max(0.01, interval / rate);
        }

        void UpdateSnapshots(double cursor)
        {
            for (int i = 0; i < snapshotUses.Length; i++)
            {
                FmodSnapshotUse use = snapshotUses[i];
                if (use == null) continue;
                FmodPlacementData placement = Event.Data.placements[i];
                float intensity = Instrument(i).intensity / 100f;
                for (int a = 0; a < placement.automation.Length; a++)
                {
                    FmodAutomationData curve = Event.Data.automation[placement.automation[a]];
                    if (curve.property != 3) continue;
                    intensity *= Mathf.Clamp01(Evaluate(curve, curve.parameter < 0 ? (float)cursor : Parameter(curve.parameter)));
                }
                if (fading) intensity *= Mathf.Clamp01((float)((fadeEnd - AudioSettings.dspTime) / Math.Max(1e-4, fadeEnd - fadeStart)));
                use.Intensity = intensity;
            }
        }

        // An instrument's region entered (or a parameter sheet's condition met) at dsp, offset samples into it.
        void Trigger(int placement, double dsp, double offset)
        {
            FmodPlacementData where = Event.Data.placements[placement];
            FmodInstrumentData instrument = Instrument(placement);
            if (!where.sheet && where.parameters.Length > 0 && !Holds(where.parameters, where.minimum, where.maximum)) return;
            if (instrument.probability < 100f && FmodRuntime.Rng.NextDouble() * 100.0 >= instrument.probability) return;
            if (instrument.delayMax > 0f) dsp += instrument.delayMin + FmodRuntime.Rng.NextDouble() * (instrument.delayMax - instrument.delayMin);
            switch (instrument.kind)
            {
                case 2:
                    spawnAt[placement] = dsp;
                    return;
                case 3:
                    StartChild(placement, instrument, dsp, offset);
                    return;
                case 4:
                    if (snapshotUses[placement] == null && instrument.snapshot >= 0)
                    {
                        snapshotUses[placement] = new FmodSnapshotUse { Data = FmodRuntime.Data.snapshots[instrument.snapshot], Intensity = instrument.intensity / 100f };
                        FmodRuntime.Snapshots.Add(snapshotUses[placement]);
                    }
                    return;
                case 5:
                    return;
            }
            // A one-shot async sound isn't played again when the instance unpauses.
            if (resuming && (where.async || where.sheet) && instrument.loopCount == 0) return;
            Spawn(placement, dsp, where.async || where.sheet ? 0 : offset);
        }

        void StartChild(int placement, FmodInstrumentData instrument, double dsp, double offset)
        {
            if (instrument.@event < 0) return;
            FmodInstance child = FmodNative.CreateChild(FmodRuntime.Events[instrument.@event], this);
            if (child == null) return;
            for (int s = 0; s < child.Event.Data.parameters.Length; s++)
            {
                int mine = SlotOf(child.Event.Data.parameters[s]);
                if (mine >= 0) child.SetParameter(s, Parameter(mine));
            }
            child.Volume = FmodRuntime.Decibels(instrument.volume);
            children.Add(child);
            childGenerations.Add(child.Generation);
            childPlacements.Add(placement);
            child.StartAt(dsp, offset > MinVoice ? offset : 0);
        }

        void SeekChildren(int placement, double dsp, double position)
        {
            for (int c = 0; c < children.Count; c++)
                if (childPlacements[c] == placement && ChildAlive(c)) children[c].JumpAt(dsp, position);
        }

        // The timeline moved to position at dsp (a parent's jump): sync voices end there, voices planned past it go.
        internal void JumpAt(double dsp, double position)
        {
            if (State == STOPPED || effectivePaused) return;
            for (int i = voices.Count - 1; i >= 0; i--)
            {
                FmodVoice voice = voices[i];
                if (voice.StartDsp >= dsp - 0.001)
                {
                    voices.RemoveAt(i);
                    FmodRuntime.Free(voice);
                }
                else if (voice.Sync && voice.EndDsp > dsp)
                {
                    voice.EndDsp = dsp;
                    voice.Source.SetScheduledEndTime(dsp);
                }
            }
            for (int i = 0; i < active.Length; i++)
                if (active[i] && Instrument(i).kind <= 1 && !Event.Data.placements[i].async && !Event.Data.placements[i].sheet) active[i] = false;
            while (segments > 1 && segmentDsp[segments - 1] >= dsp) segments--;
            if (segments == segmentDsp.Length) segments--;
            segmentDsp[segments] = dsp;
            segmentPos[segments] = position;
            segments++;
            planDsp = dsp;
            planPos = position;
            landed = true;
            includeStart = true;
            timelineDone = false;
            Placements(planPos, planPos);
            landed = false;
        }

        void Spawn(int placement, double dsp, double offset)
        {
            if (virtualVoices) return;
            FmodData data = FmodRuntime.Data;
            FmodPlacementData where = Event.Data.placements[placement];
            FmodInstrumentData instrument = data.instruments[where.instrument], leaf = instrument;
            bool sync = !where.async && !where.sheet && instrument.kind <= 1;
            if (instrument.maxVoices > 0)
            {
                int count = 0;
                for (int v = 0; v < voices.Count; v++) if (voices[v].Placement == placement) count++;
                if (count >= instrument.maxVoices) return;
            }
            float db = where.volume + instrument.volume - Random01() * instrument.volumeRandom;
            float semitones = instrument.pitch + RandomCentered(instrument.pitchRandom);
            float startOffset = instrument.startOffset + Random01() * instrument.startOffsetRandom;
            float attack = instrument.attack;
            int trim = instrument.trim;
            if (instrument.children != null && instrument.children.Length > 0)
            {
                leaf = data.instruments[FmodRuntime.Pick(instrument)];
                db += leaf.volume - Random01() * leaf.volumeRandom;
                semitones += leaf.pitch + RandomCentered(leaf.pitchRandom);
                startOffset += leaf.startOffset;
                attack = Mathf.Max(attack, leaf.attack);
                trim = leaf.trim;
                offset = 0;  // a playlist entry plays from its start
            }
            if (leaf.clip < 0) return;
            AudioClip clip = FmodRuntime.Clip(leaf.clip);
            if (clip == null) return;
            FmodClipData clipData = data.clips[leaf.clip];
            float ratio = Mathf.Pow(2f, (semitones + randomPitch + Event.Data.pitch) / 12f) * Pitch;
            long frames = clip.samples;
            long sample = (long)((offset * ratio + trim) * clip.frequency / Rate);
            if (startOffset > 0f) sample += (long)(frames * Mathf.Clamp(startOffset, 0f, 100f) / 100f);
            bool loop = leaf.loopCount != 0 || instrument.loopCount != 0;
            // A sync instrument with under MinVoice left in its region would be a click.
            if (sync && where.length - offset < MinVoice) return;
            if (loop && frames > 0) sample %= frames;
            else if (sample >= frames - MinVoice * clip.frequency / Rate) return;
            bool stream = clipData.stream;
            if (FmodRuntime.WaitLoaded && !stream && clip.loadState != AudioDataLoadState.Loaded)
            {
                // -rub-fmod-ready: an in-memory clip whose data is still loading doesn't start (nor seek) yet.
                if (clip.loadState == AudioDataLoadState.Unloaded) clip.LoadAudioData();
                FmodRuntime.NotReady(Event, leaf.clip, clip.loadState);
                return;
            }
            if (stream && FmodRuntime.StreamGap > 0f && Event.Data.is3D)
            {
                // -rub-fmod-stream-gap (3D events only, so music is never held): no streamed voice for an instance
                // started right after another, nor a streamed clip restarted by the same instance within the gap.
                float wall = Time.realtimeSinceStartup, last;
                if (noStreams || streamStarts != null && streamStarts.TryGetValue(leaf.clip, out last) && wall - last < FmodRuntime.StreamGap)
                {
                    FmodRuntime.StreamHeld(Event, leaf.clip);
                    return;
                }
                if (streamStarts == null) streamStarts = new Dictionary<int, float>();
                streamStarts[leaf.clip] = wall;
            }
            FmodVoice voice = FmodRuntime.Allocate(stream, gain * Mathf.Pow(10f, db / 20f));
            if (voice == null) return;
            voice.Owner = this;
            voice.Placement = placement;
            voice.Stream = stream;
            voice.Sync = sync;
            voice.Db = db;
            voice.Pitch = semitones;
            voice.Attack = attack;
            voice.Ratio = 0f;
            voice.Volume = -1f;
            voice.Pan = 2f;
            voice.StartDsp = dsp;
            voice.EndDsp = double.MaxValue;
            voice.FadeOutStart = voice.FadeOutEnd = 0;
            voice.FadeInEnd = jumpFadeIn > 0 ? dsp + jumpFadeIn / Rate : 0;
            voice.Clip = leaf.clip;
            AudioSource source = voice.Source;
            source.clip = clip;
            source.loop = loop;
            source.timeSamples = (int)sample;
            Mix(voice, Cursor(dsp), dsp);
            double now = AudioSettings.dspTime;
            if (dsp <= now + 0.005) source.Play();
            else source.PlayScheduled(dsp);
            // A sync instrument ends with its region; a looping one with a loop count plays that many turns.
            if (sync)
            {
                double regionLeft = (where.length - offset) / Rate;
                voice.EndDsp = Math.Max(now, dsp) + regionLeft;
                if (!loop) voice.EndDsp = Math.Min(voice.EndDsp, Math.Max(now, dsp) + (frames - sample) / (double)clip.frequency / ratio + 0.05);
            }
            if (loop && leaf.loopCount > 0)
            {
                double turns = (frames * (double)leaf.loopCount + (frames - sample)) / clip.frequency / ratio;
                voice.EndDsp = Math.Min(voice.EndDsp, Math.Max(now, dsp) + turns);
            }
            if (voice.EndDsp < double.MaxValue && sync) source.SetScheduledEndTime(voice.EndDsp);
            voices.Add(voice);
            if (FmodRuntime.LogVoices) FmodRuntime.LogStart(voice, now, sample);
        }

        static float Random01() { return (float)FmodRuntime.Rng.NextDouble(); }

        static float RandomCentered(float range)
        {
            return range > 0f ? (float)((FmodRuntime.Rng.NextDouble() - 0.5) * range) : 0f;
        }
    }
}

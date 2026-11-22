# Sound

Rubinite plays all of its sound through FMOD Studio 2.3.8: FMOD for Unity 2.03 (`FMODUnity.dll`: RuntimeManager, StudioEventEmitter, the Timeline tracks), the native `fmodstudio` library under it, and 16 banks plus `Master.strings.bank` in StreamingAssets.
No PS Vita build of FMOD Studio exists, so the port plays the game's events on Unity's own audio, from data the pipeline reads out of the banks, as butcher-vita does for FMOD 1.08.
Prose here is one sentence per line, so a diff shows only the sentences that changed.

## How it works

FMOD for Unity's managed code stays as it is, and so do the game's code and its 16,000 emitters in the scenes.
Only the native library goes: in the code stage `StubAssembly --native-only --redirect` (`pipeline.py`, `NATIVE_STUBBED_ON` and `NATIVE_REDIRECTS`) gives each of FMODUnity's 583 `fmodstudio` P/Invokes a managed body.
The 124 that `RubCompat.FmodNative` (`compat/FmodNative.cs`) has a method for call it; the others log their name once (`RUB_FMOD unsupported ...`) and return `RESULT.OK` with empty results.
The others are the Core API (FMOD for Unity's initialization: output, software format, DSP buffers), CPU and memory statistics, command capture and replay, callbacks and user properties, none of which Rubinite uses for sound.
FmodNative's methods have the P/Invokes' names and signatures with FMOD's own types taken out, since RubCompat cannot reference FMODUnity: an enum is its underlying integer, a `ref` or `out` of a primitive stays one, and any other `ref` or `out` (GUID, ATTRIBUTES_3D, PARAMETER_DESCRIPTION, PLAYBACK_STATE) or a struct passed by value (PARAMETER_ID) becomes the variable's address, which IL2CPP compiles to a plain pointer cast.
StubAssembly stops the build if a method of FmodNative matches no P/Invoke, so a signature mistake can't silently leave a call stubbed.
Handles are ids (a kind, an index and, for instances, a generation), so a released instance's handle stops being valid, as FMOD's does.

At build time (`project` stage) `tools/downgrade/fmod_rules.py` reads the banks with `tools/downgrade/fmod_bank.py` and writes into the project, under `Assets/Resources/FmodData`:

- `events.json` (1.8 MB): 966 events, 9 nested events, 11 snapshots, 57 mixer buses, 3 VCAs, 37 parameters, 1931 instruments and 1331 clips, with indexes instead of GUIDs, for JsonUtility.
- `<bank>/<n>_<name>.wav`: every waveform an event plays, decoded from the banks' FSB5 (FMOD's Vorbis) by vgmstream into `work/fmod-clips/banks/`, checked against the FSB5's sample counts, and processed for the platform into `work/fmod-clips/<platform>/`.

The banks themselves stay out of the project (220 MB), and Unity's audio is on in the project (`m_DisableAudio: 0`, 32 real voices).
Nothing derived from the game is committed: all of it goes to `work/` and the assembled project.

`compat/FmodRuntime.cs` (the mixer, voices, clips) and `compat/FmodInstance.cs` (an event instance) play the events on pooled AudioSources, adapted from butcher-vita's runtime.
Each instance runs FMOD's timeline: a cursor in 48 kHz samples that plays the instruments whose regions it is in, and jumps where a transition's conditions on the event's parameters hold; loop regions are transitions too.
Its clock is the audio output's: each frame it plans 0.12 s ahead (0.5 s for events that stream) and starts and ends voices with `PlayScheduled` and `SetScheduledEndTime`, so loops and transitions land on the sample instead of the next frame.
`Studio::System::update`, which RuntimeManager calls after moving the emitters, runs the frame; a LateUpdate on the runtime's own object runs it when RuntimeManager doesn't, once a frame either way.
The voices sit on one object kept across scene loads, with the only enabled AudioListener: the scenes' cameras have their own, which the runtime disables.

## What it covers

- Sync instruments (single and multi) play while the cursor is in their region, from where the cursor is in it plus the instrument's trim; async ones start when the cursor enters and play to their end, and a looping one stops looping when the cursor leaves.
- Multi instruments: shuffle by weight (never the same entry twice running) or sequential playlists.
- Instruments on parameter sheets (RubyMovement on the global RubyMovementType, FocusItem on AttackLevelCount and 14 others) play while their parameter is in their range.
- Trigger conditions, probability, delay and start offset (with its random modulator); instrument loop counts.
- Nested events (TitleMenu, AmbienceCollection and five others) run as child instances with their own timelines and parameters, which see the parent's parameters of the same name.
- Scatterers (9 events: the campfire's crackling and the like) spawn one of their sounds at random intervals, scaled by their spawn rate, while active.
- Snapshot instruments (63 events: Skill_ducking, player_dead_duching and the rest) apply their snapshot while active, at their intensity, with its automation.
- Snapshots started as events (the pause menu's MenuPaused, Focusing through emitters) and through instruments move their buses' volumes towards theirs by intensity, applied in priority order.
- Transitions: parameter conditions (discrete parameters' ranges include their minimum, not their maximum), chance, quantization to the event's beats or bars, and the fades of the 49 transition timelines as linear crossfades.
- FMOD 2's condition opcode 3 is read as "the event is stopping" (Master_LevelBGM_Memory's jump to its "end" marker, a loop in WitchCore's FireRipple): `stop(ALLOWFADEOUT)` on such an event lets its timeline play on through that transition to its end.
- Automation of volume, pitch, instrument fades and snapshot intensity, on the timeline or on a parameter; FMOD's own property maps turn the curves into dB and semitones.
  A curve is straight in its property's control units (a volume curve in fader units), so `fmod_rules.mapped_curve` splits each segment where it crosses a corner of the map, and the runtime's linear interpolation in dB is exact. Mapping only the points made fades from silence far too quiet in between: the Intro cutscene's music, at LocalSoundFade 0.635, played at -29 dB instead of -15 dB (playtest, 22 Nov). The points' curve shapes are not read.
- Modulators: random volume (downwards), pitch (centred) and start offset; the AHDSR's attack and release on the event's master and on instruments (a stop with ALLOWFADEOUT fades over the longest release, or 30 ms).
- Parameters: local, global (TalkSoundVolume, Focusing, BGMVolumeForTransition, RubyMovementType) and the built-in Distance ones, set from the listener; by name, by ID, by label.
- 3D: FMOD's linear, linear squared, inverse and inverse tapered rolloff (the custom one as linear) with each event's or its panner's distances, from the listener the game's StudioListener sets; the pan is the direction's left-right part, at 75% width.
- Buses and VCAs: the mixer's volumes, the options menu's master, music and sound VCAs, Bus volume, mute, pause (the pause menu pauses SFX_ExceptUI) and stopAllEvents.
- Instances: start, stop, release, pause, timeline position, volume, pitch, minimum and maximum distance, playback state; an event's instance limit stops its oldest instance; its cooldown skips a start.
- Event descriptions: paths, IDs, parameters and labels, length, oneshot, 3D, snapshot, stream, instance lists, sample data loading.

## What it approximates

- Event instruments follow their parent's jumps inside their region (the parent's loop regions over TitleMenu's nested music seek it); FMOD might instead leave an async nested event running.
  Nobody has listened to the PC game to settle it.
- Snapshots blend each bus's volume towards the snapshot's by intensity, whatever FMOD's blending or overriding mode for it.
- Pausing an instance stops its voices and remembers the cursor; unpausing starts its sync instruments, nested events and looping sounds again from there, not its one-shots.
- An instance nobody can hear (volume 0, or past its maximum distance) keeps its timeline but holds no voices, and gets its sync voices back at the cursor when it becomes audible again.
- Gains above 0 dB are capped at an AudioSource's full volume.
- Transition fades are linear; their curves are not read.
- Quantization is read as (1: beats, 2: bars) times a count; the five quantized transitions are in ambiences and one music event.
- Pitch on an event's master bus (four events at 0.3) is read as semitones.

## What it leaves out

- Effects: reverb sends and returns, EQs, compressors, limiters, distortion, echo, flange, tremolo, pitch shift, low- and high-pass on events and buses, and their automation and snapshot entries. `fmod_rules.py` logs how many of each it leaves out.
- Modulators of kinds 3 and 4 (LFO-like, on 15 events), the command instrument (Common_Grab_attack) and one transition timeline's own instruments (BigEye_MoveAroundLoop).
- Callbacks (none of the game's code sets one), user properties, programmer sounds.
- Instruments at -60 dB or lower with no volume automation (30), such as TitleMenu's muted 98 s copy of its theme, and instruments on tracks muted in the event's mixer (101: FocusItem's and RubyMovement's spare layers, Master_LevelBGM_Memory's phase 1), which FMOD plays silently and which would otherwise take voices and load their clips.

## On the PS Vita

- Clips of 30 s or more (`RUB_FMOD_STREAM_MIN`) stream, 77 of them, music and long ambiences; FMOD streamed 98 waveforms of 3.5 to 255 s but kept others of up to 134 s in memory, which would take 6 MB each.
  An AudioSource opens a streamed clip on the main thread (35 ms on the PS Vita, butcher-vita measured), so the short ones FMOD streamed stay in memory.
- The other 1254 clips are kept in memory as HEVAG (the builder encodes every clip as HEVAG), halved to 24 kHz first (`RUB_FMOD_RATE`; a 63-tap half-band low-pass, then every second sample): 8505 channel-seconds, 97 MB if all were loaded, twice that at 48 kHz.
- Clips load when the game creates an instance of an event that plays them or loads its sample data (FmodSampleDataPreloader), as FMOD loads samples, and the ones no live instance or loaded event needs are unloaded after each scene unload.
- 28 voices (32 elsewhere), at most 6 of them streams (12 elsewhere); the quietest gives way.
- `-rub-fmod-log` logs each voice's start and, 30 ms later, whether its AudioSource plays, and every 5 s the runtime's cost; `-rub-fmod-cost` only the cost lines.

## Checks

`uv run tools/downgrade/fmod_rules.py [--platform vita|windows] [--json out.json] [--clips]` prints the data's summary and what it leaves out; `--clips` decodes and processes the clips.
The build stops if the banks' counts of events, snapshots, parameters, clips or VCAs drop below the Steam release's, or if a decoded clip's sample count differs from its FSB5 header's.

### The Windows test player

`work/fmod-test` (untracked) is a small Unity 2018.2 project with the redirected FMODUnity.dll, RubCompat for Windows, the FmodData of six events and `FmodTest.cs`, a scripted run that records Unity's output mix to `capture.wav`.
`sh work/fmod-test/run.sh [-rub-fmod-log]` rebuilds it with the 2018.2 editor and runs the player muted (`mute_players.ps1`); `uv run python work/fmod-test/levels.py [step]` prints the recording's loudness.
FMOD's Settings asset isn't in it, so the test makes a default platform by reflection; the game has its own.
On 2026-11-20 it played, as the log and the recording show:

- TitleMenu: both nested music events start where the parent's first transition sends it (20.25 s), the seek parameter's transition moves parent and children to 41.75 s, the pause menu's snapshot lowers the music, pausing silences it and keeps the cursor, unpausing resumes there, setTimelinePosition seeks to 66 s, and the stop fades it.
- RubyMovement on the global RubyMovementType and FocusItem on AttackLevelCount play the parameter sheets' sounds for each value; FocusItem's snapshot instrument applies Skill_ducking with its automated intensity.
- CampFireCracking's looping layers and scatterer play; pausing SFX_ExceptUI leaves it alone, as its bus is SFX_Environment.
- A 3D one-shot at x = -8, 0, 8 and 30 comes from the left, the centre, the right, and not at all past its maximum distance.
- Master_LevelBGM_Memory, stopped with ALLOWFADEOUT after 18 s, jumps on the beat to its "end" marker (67 s), plays its piano ending and stops at the end of its timeline (72 s).
- The runtime took 3 to 6 microseconds a frame on this PC, with spikes of 1 to 4 ms in the frames that load clips.

# Frame rate on the PS Vita

What Rubinite draws and runs in its fights, what the PS Vita build changes for its frame rate, and what to try next once the console gives frame times.
Prose here is one sentence per line, so a diff shows only the sentences that changed.

The target is 60 fps in the fights, the eight boss levels below.
Nothing here has been measured on the console yet: the numbers are counts from the game's scenes, and the costs per item come from the earlier ports' measurements (Huntdown, Butcher; their docs/status.md).

## The survey

`tools/assess/perf_survey.py` reads every build scene of the exported project (`work/rip-2018.2.19f1/ExportedProject`), the game's MonoScripts for the scripts' class names (`Rubinite_Data/globalgamemanagers.assets`), and the PS Vita project's decompiled shaders for their GrabPasses.
It writes one JSON file per scene and `summary.md` to `work/perf-survey/` (not tracked: it names the game's objects).

```powershell
uv run python -I tools/assess/perf_survey.py                  # all 51 scenes, ~1 min
uv run python -I tools/assess/perf_survey.py BeastLevel       # one
```

"Active" is what is active in the hierarchy and enabled as the scene is saved, that is, at load.
A fight turns more on later (its phases, timelines and spawned prefabs), so for QueenLevel and WitchLevel, which keep their fights off until a cutscene starts them, the totals say more than the active counts.
The survey can't say what is on screen; the rooms are one screen wide, so most of a fight's active sprites are.

### The fights at load

| Level (build index) | Objects active / all | Sprites active / all | Light masks | BlendMode grabs active / all | Particle systems active / all | UI graphics | Animators active / all |
| --- | --- | --- | --- | --- | --- | --- | --- |
| BeastLevel (9) | 775 / 2,856 | 334 / 833 | 32 | 32 / 35 | 1 / 218 | 74 | 8 / 93 |
| GuardianLevel (10) | 380 / 2,174 | 132 / 592 | 22 | 22 / 24 | 3 / 104 | 74 | 12 / 112 |
| GhostLevel (19) | 197 / 1,992 | 50 / 470 | 2 | 6 / 20 | 5 / 94 | 8 | 6 / 79 |
| EyesTreeLevel (20) | 594 / 4,555 | 326 / 1,437 | 39 | 40 / 72 | 12 / 273 | 57 | 4 / 493 |
| NestlingLevel (22) | 1,224 / 3,342 | 772 / 1,751 | 231 | 0 / 1 | 1 / 65 | 74 | 7 / 80 |
| PlagueRootLevel (23) | 1,856 / 34,864 | 302 / 15,376 | 9 | 11 / 15, and 9 of one named grab | 56 / 1,142 | 142 | 78 / 1,056 |
| QueenLevel (26) | 111 / 3,727 | 25 / 483 | 0 | 0 / 3 | 0 / 119 | 8 | 1 / 141 |
| WitchLevel (27) | 456 / 7,140 | 163 / 2,872 | 0 | 0 / 106 | 3 / 208 | 57 | 21 / 168 |
| NamelessChurch (4), the hub | 1,389 / 19,031 | 328 / 5,777 | 11 | 0 / 248 | 1 / 241 | 26 | 14 / 941 |

Light masks are the sprites the LightMaskCamera draws into LightingMap (layers 12, 13, 29 and 30: `light_mask`, `LightMask`, `GlobalLight`).
Every scene's counts are in `work/perf-survey/summary.md`.

### The cameras

Every level has the same camera rig, six cameras, under `<Level>_Camera/Main Camera`:

| Camera | Depth | Draws | Into |
| --- | --- | --- | --- |
| LightMaskCamera | -1 | The light masks (layers 12, 13, 29, 30) | LightingMap, a one-channel texture |
| MaskCamera | -1 | The aiming's mask (layer 18), only while the player aims (AimingEffectGate turns it on) | AimingMask |
| Main Camera | -1 | The world (mask 0x7fb6fdf), then PPv2's PostProcessLayer (Bloom, grading, vignette) | The screen |
| AmplifyColor_Dark | 10 | Nothing (culling mask 0): AmplifyColorEffect's LUT over the frame, masked by LightingMap; the darkness outside the lights | The screen |
| AmplifyColor | 10 | Nothing: AmplifyColorEffect's grey LUT outside AimingMask, only while the player aims | The screen |
| UICamera | 11 | The HUD (layer 5) | The screen |

All six allow HDR, for Bloom's 1.5 threshold.
PlagueRootLevel has three more, each into a mask texture at the screen's size (the poison ground, the shadows in the water and on the platforms), and the hub's MirrorRoom 198 cameras, all but 6 off.
TitleMenu has 12, 4 on.

The two AmplifyColor cameras are image effects on cameras that draw nothing: each costs a copy of the frame and a full-screen LUT pass.
AmplifyColor_Dark is the game's lighting (outside the lights the level's LUT darkens the picture), so it stays.

### Post-processing

PPv2's profiles in the fights are mild: Bloom at intensity 2 to 3.5 over a threshold of 1.5 (only the HDR sprites, `Sprites/SpriteHDR`, glow), a small lift and gain tint in four of them (Guardian, Ghost, Eyes Tree, Nestling), and a black vignette of 0.3 to 0.4 in Beast and Guardian.
The aiming adds Pug's EdgeDetectionRoberts (outlines while aiming), and PlagueRootLevel's opening a vignette (XPostProcessing's RapidVignetteV2).
Scripts drive some of it: the poison debuff's vignette and colour filter (ScreenFX), the distance vignette (DistanceVignetteControler), the lens distortion of some cutscenes.
The Uber shader doesn't decompile (shader_rules.UNDECOMPILED_SHADERS), so the PS Vita can't draw it anyway.

### BlendModes

BlendModes.BlendModeEffect gives a renderer a Photoshop-style blend mode.
The build's scenes have 1,554 effects and the prefabs they reference 30 more, all of them Grab or UnifiedGrab modes: their shaders start with a GrabPass, unnamed for Grab, which copies the whole screen into a texture before each such sprite draws.
On a tiled GPU such as the PS Vita's that is the worst case: each copy ends the scene's tiles, writes the frame out and starts again.
In the scenes' active effects, 400 of 459 are Overlay (the lights, `light` and `GlobalLight`), 20 HardLight, 12 Normal (which is Sprites/Default, no grab), 10 SoftLight, 8 Multiply, and 1 each of LinearLight, LinearDodge, ColorDodge, PinLight and Divide.
Of the scenes' 1,554: Overlay 1,286, Normal 70, Multiply 67, SoftLight 50, LinearLight 27, HardLight 28, the rest 2 to 8 each.

The game's Switch port met the same problem: the PC build carries its settings components (SwitchFullScreenLightMode, SwitchGrabLightGroup, SwitchGrabLightMerge, SwitchGrabParticleShare, SwitchHurtFxNoGrab, SwitchUiHardLightNoGrab) and their no-grab shaders (`BlendModes/ParticleDefault/Overlay2xMultiply`, `LinearDodgeAdditive`, `BlendModes/UIDefault/HardLightNoGrab`), with the code that used them compiled out (`IsSwitchRuntime` constant false).
Their default for the full-screen lights is Overlay drawn as a doubled multiply with gains 0.9 above mid grey and 1 below.

Other grabs: `Game/Distortion_NamedGrab` (PlagueRootLevel's pillars, 9 sprites, one named grab a frame), `Game/Distortion` and 2DxFX's distortion and water shaders (none on in a fight at load).

### Render textures

The game's render textures are 1920x1080 assets (FoucsTutorial 720x480).
RenderTextureResizeWithScreen sizes the masks to the screen as their scenes start (on the Switch AimingMask, CharacterMask and CamMask_MemoryTransition at half of it), but in the levels LightingMap has no resizer and stays at its asset's size.
Their formats were wrong in the export: Unity 6 writes a GraphicsFormat in m_ColorFormat (5 R8, 8 RGBA8, 48 RGBA16 float) and 2018.2 reads it as a RenderTextureFormat (ARGB4444, ARGB2101010, none), and the depth and stencil buffers (D24S8, D32S8) were dropped.

### Scripts

The game's own code was tuned for the Switch already: most per-object updates go through a hub (FrameCallbackHub: SortOrderSetter, SetSpriteByAnotherSpriteRenderer), the grass shader's 176-201 components share one manager per material (_2dxFX_GrassFXManager).
What is left per frame, by count at load:

- CullSpriteRenddereByCamera: 258 in BeastLevel, each Update reads Camera.main and turns its sprite on or off by the view.
- Camera.main: 54 call sites, 51 of them the game's. Unity 6 caches the main camera; 2018.2 looks it up by tag on every call.
- ParallaxObject: 6-28 per level, a LateUpdate each, Camera.main twice.
- SetSpriteDetailToMaterial: 42 in WitchLevel, each LateUpdate sets three vectors on `spriteRenderer.material`, a material of its own (no batching).
- BrokenExplosion (57 in Beast, 35 in Eyes Tree): an Update that returns at once until it breaks.
- PlagueRootLevel: 49 PlagueRootBody parts with a Rigidbody2D, Shaker, SpriteFlasher and EnemyHurtTrigger each, 339 BezierPoints, 78 Animators.
- Cinemachine: one or two virtual cameras on at a time (up to 164 in the hub, all but 2 off).
- AmplifyColorEffect's Update (the volumes' blending) on its two cameras, and BlendModeEffect's LateUpdate on each active effect (6-46), which checks whether its sprite is transparent.

### The fixed timestep

The game's TimeManager has a fixed timestep of 0.02 s (Unity 6 keeps it as a rational, 2,822,399 ticks of 141,120,000 a second), which the export wrote as 0.
Unity 2018.2 takes 0 as its smallest step, so FixedUpdate and the physics would run up to Maximum Allowed Timestep / 0.0001 times a frame wherever no script sets the step.
In the levels TimeScaleManager sets `Time.fixedDeltaTime` to 0.016 s every frame (times the time scale in slow motion): 62.5 steps a second, so at 60 fps every 24th frame runs FixedUpdate and the physics twice.
Physics2D runs 8 velocity and 3 position iterations, with transforms not synced automatically.

## What the build changes

Each change has a flag, read from `ux0:data/rub/args.txt` on the console ([vita.md](vita.md#probe-flags)); the PS Vita's default is the first value, other players' the game's.

| Flag | What | Where |
| --- | --- | --- |
| `-rub-postfx off\|game` | PPv2's PostProcessLayer never runs: the rewriter has its OnEnable turn it off before it makes anything, so no command buffers, no OnRenderImage (which makes a camera draw into a temporary texture) and no per-frame work. The volumes stay, unread. | `compat/PostFx.cs`, rewriter `SkipPostProcessLayers` |
| `-rub-hdr off\|game` | Every camera without HDR and MSAA, set as it starts to draw. | `compat/PostFx.cs` |
| `-rub-vignette on\|off` | Off by default. On: a fixed vignette sprite at the front of the main camera's last sorting layer, before the grading and the HUD, in place of PPv2's (`-rub-vignette-intensity`, default 0.35; `-rub-vignette-smoothness`, 0.4). | `compat/PostFx.cs` |
| `-rub-blend nograb\|game` | BlendModes' materials without a grab: the light modes (Overlay, SoftLight, HardLight, VividLight, LinearLight, PinLight, HardMix) as the Switch's doubled multiply, `Overlay2xMultiply`; the darkening ones as a multiply (`RubVita/BlendMultiply`); Screen, Lighten, ColorDodge and LighterColor as a screen (`RubVita/BlendScreen`); LinearDodge additive; UI Overlay, SoftLight and HardLight as the Switch's `HardLightNoGrab`. Difference, Exclusion, Subtract, Divide, meshes and UI's other modes keep the game's. Each replacement made logs a RUB_BLEND line. | `compat/BlendModesVita.cs`, rewriter `ReplaceBlendMaterials`, shaders from `perf_rules.py` |
| `-rub-blend-gains <b> <d>` | Overlay's gains above and below mid grey (0.9 and 1, the Switch's). | `compat/BlendModesVita.cs` |
| `-rub-camera-main cached\|game` | Camera.main asked once a frame, at the 54 call sites of the game and its plugins. | `compat/FrameCosts.cs`, rewriter `CacheCameraMain` |
| `-rub-rt-sizes switch\|game` | RenderTextureResizeWithScreen sizes the masks as on the Switch: AimingMask, CharacterMask, CamMask_MemoryTransition at half the screen. | `compat/FrameCosts.cs`, rewriter `SwitchRenderTextureSizes` |
| `-rub-gc-scene on\|off` | With the collector held (`compat/Gc.cs`), a collection at each scene load (2 MB or more of garbage), behind the scene transition. Nothing else calls Gc's safe points in this port yet, so without it the held collector collects only at its 24 MB cap. | `compat/FrameCosts.cs` |
| `-rub-fixed-step game\|60` | TimeScaleManager's step: the game's 0.016 s (the default everywhere, until measured), or 1/60 s, one physics step a frame at 60 fps. | `compat/FrameCosts.cs`, rewriter `RouteFixedStep` |
| `-rub-rt-half on\|off` | The masks the project stage makes half size (Memory, below) stay at most half the screen where a RenderTextureResizeWithScreen would make them the screen's size (ApplicationCore's own resizes LightingMap every frame). | `compat/FrameCosts.cs` `MaskScale`, rewriter `SwitchRenderTextureSizes` |
| `-rub-cull-sprites unity\|game` | CullSpriteRenddereByCamera (258 in BeastLevel) turns itself off on its first Update and leaves its sprite on, for Unity's own culling (about 1 us a renderer and camera) instead of a script call a sprite a frame. | `compat/FrameCosts.cs` `UnityCulls`, rewriter `RouteSpriteCulling` |
| `-rub-animator-cull off\|on` | Off by default, an experiment: at each scene load, the active Animators that always animate are set to CullUpdateTransforms (state machines and events run, off-screen ones write nothing). A clip that turns its own renderer on wouldn't while it is off: look for missing effects. | `compat/FrameCosts.cs` |
| `-rub-unitask-idle skip\|run` | UniTask's 16 PlayerLoopRunners (one per player loop timing; the game uses Update and LastFixedUpdate) take three locks a frame each with nothing to run. With skip (the PS Vita default) an idle runner returns first. | `compat/FrameCosts.cs`, rewriter `SkipIdleUniTaskRunners` |
| `-rub-lightmask-every 1\|n` | 2 on the PS Vita (perf3, 2026-11-21: Beast's fight 28.0 -> 24.5 ms on the console, the Vita3K picture the same), 1 elsewhere: LightMaskCamera draws LightingMap every nth frame while the main camera is still, and on every frame it moves or zooms (the Switch build drew it every second frame, with an offset for camera moves this build's shader lacks). Flickering and moving lights change at 60/n Hz. | `compat/FrameCosts.cs`, rewriter `RouteLightMaskThrottle` |
| `-rub-usprite-uv stored\|game` | USprite (the hub's and corridors' quads) computes its UVs from Sprite.rect and the texture's size, which is wrong for every texture the PS Vita stores smaller; stored (the default) reads the rect in the stored texture's texels. | `compat/FrameCosts.cs`, rewriter `StoredSpriteRects` |
| `-rub-bench [s]` | Measuring only: s seconds (20) into the first level, RUB_BENCH lines with the console's cost of an empty lock, Transform.position, a virtual and a delegate call, a Stopwatch read and GetComponent, then 200 empty Updates off and on in 10 s windows (Unity's call into a script). | `compat/FrameCosts.cs` |

The project stage (`tools/downgrade/perf_rules.py`) also writes the render textures' formats from the game's data, on all players: R8 masks as R8 (ARGB32 on the PS Vita, until it is known that its Unity renders to R8: RUB_POSTFX logs what it supports), RGBA8 as ARGB32, RGBA16 float as ARGBHalf (ARGB32 on the PS Vita, which draws without HDR), and their depth and stencil as 24 bits.
On the PS Vita it makes the 1920x1080 ones 960x544, the screen's size, and the masks half that (Memory, below).
It writes the game's fixed timestep, 0.02 s, into the TimeManager the export left at 0.
These are build changes, without a flag.

HDR off also takes AmplifyColor to its LDR LUT pass, which is the cheaper one (`ComputeShaderPass` picks the HDR passes from the camera's `allowHDR`).

What the player gives up with the defaults: Bloom's glow on the HDR sprites, the four levels' grading tint, Beast's and Guardian's vignette, the poison's vignette and colour filter, the aiming's outlines (its grey stays: AmplifyColor), the glitch effects; the lights' Overlay is exact where the picture is dark and stronger where it is bright.

## Measuring

Console runs are requests in `work/console-queue/`, which `tools/console/runner.py` runs ([console-queue.md](console-queue.md)); not prose CONSOLE REQUESTs in the Log.

### Measurement protocol

The rules every console number follows (speed review #5, work/speed-review.md section 6, each from a trap that cost hours on 20-21 Nov).
The runner enforces what it can, noted as (runner).

1. **Fight load only.** A frame time counts only under the bot: `-rub-autoplay -rub-god -rub-autoplay-seed 1 -rub-mute -rub-heartbeat 5 -rub-phases`, about 120 s of fight frames per scene, read from `RUB_FRAMES fight` (or `scene`, `ab`). Idle, no-input numbers ranked the work until 15:45 on 21 Nov (Ghost "58 fps" idle against 25.7 fighting). (runner: a `timing` run's load is `fight` or `walk`.)
2. **A real fight.** The boss within reach (< 10 units) for 80 % of the fight and its HP falling, else the run is invalid: the 19:49 table was taken while bosses walked out of the arena (Beast in reach 38 % of c5-ap2's fight, Nestling 55 %). No RUB_NRE. (runner: fightq checks, per scene.)
3. **A/B on the same build**, in the same session where the flag switches at run time (`-rub-ab`, the switches below), so both sets get the same fight, boss phases and heat; order A B B A cancels a slow drift. Run-to-run noise was ±1 ms in Beast's B1-B5. Otherwise the variants are runs in one request, which is one build. (runner: one request = one build, its sha256 in the results.)
4. **Every flag shows it engaged.** A flag's line that says it took effect must be in the log, or the A/B is a null test: the grass-share A/B of 07:34-10:12 measured a feature that never turned on. (runner: the engaged table, and a regex in the request for flags it doesn't know; `-rub-ab` reads each switch back and counts only engaged segments.)
5. **A Vita3K smoke test before a console fight table**: the module boots on Vita3K, the bot fights each scene, no NRE, the boss in reach, its HP falls. 2D physics off and execution orders 0 were found on Vita3K after 10 hours of console numbers. (runner: a `timing` request names a smoke log newer than its module, and it must pass `runner.py smoke`.)
6. **No probes in timing runs.** RUB_PROF costs 1.7 us per timed call; census, visible-top, stall dumps, memory probes and screenshots change the frame or the memory. They go in `probe` requests. (runner: refused in `timing`.)
7. **A slow or collapsing scene gets the triage batch first**, before any theory: `-rub-gpu-mhz 166` (GPU- or CPU-bound), `-rub-threads 10` (which thread), `-rub-render-census 10` (which camera, which renderers). Nestling's collapse took about 4 hours on a texel-read theory and a 25-minute build before the 166 MHz run showed a GPU wait on the Fire shader. One `probe` request; in a MultiRun module, `gpu-mhz=222/166` as an A/B.
8. One unmuted fight per table (the goal is 60 fps with sound); load times from two runs or not at all.
9. **The game keeps real time.** Every heartbeat and `RUB_FRAMES` line has `speed=`: the game's seconds (the sum of `Time.deltaTime`) per second of the process clock (`sceKernelGetProcessTime`), over the frames at time scale 1 (`compat/GameSpeed.cs`; the heartbeat also has `uspeed=` for the unscaled clock, `unity=` for `realtimeSinceStartup`, `rtc=` against the real-time clock, `steps=` for the physics steps per game second, `clamped=` for frames cut to `maximumDeltaTime`). A perf flag that makes the game run fast or slow makes every frame time it gives a number for another game: the user saw the console run fast on 22 Nov at 02:10. (runner: a scene or A/B set whose `speed=` is off by more than 3 % over 10 s or more is a problem; so is a run with `-rub-fps`, `-rub-fixed-step`, `-rub-max-step`, `-rub-no-vsync`, `-rub-physics-cap` or a `vsync-count`/`fixed-step`/`max-step` A/B whose log has no `speed=` at all. Vita3K logs aren't checked: its 3-10 fps frames pass `maximumDeltaTime`, which Unity clamps, so its game runs a few % slow.)
   Frames over 1 s (a load's stall, such as the 6-9 s one at BeastAppearCutscene's start on the console) are left out of `speed=` and counted in `clamped=`; shorter clamped frames count, so `-rub-max-step 0.1` shows as the slow-down it is.
   What the game does per real second, for a check against the PC: `-rub-speedtest` with `-rub-autoplay walk` (`compat/SpeedRef.cs`) runs the player in straight 3 s legs and logs `RUB_SPEEDREF run` (units per process-clock second / `PlayerAttr.moveSpeed`) and `RUB_SPEEDREF anim` (her run clip's time per real second). On 22 Nov the port's Windows player gave 1.000 on a clean leg, BeastLevel's legs 0.84 on every platform (the scene's own), and NamelessChurch's start spot doesn't let her move.

### More fights per boot (`compat/MultiRun.cs`)

A console run spends about 100 s booting and walking in for about 110 s of fight (37 % of its time; review section 1).
Two flags put more fight into one boot; they are off unless given.

| Flag | What it does |
| --- | --- |
| `-rub-scenes A,B,C [fight s] [cap s]` | From the title (a new game through `ApplicationCore.LoadLevel`, as `-rub-scene`), loads A, lets the bot fight until it has `fight s` seconds of fight frames (120) or `cap s` passed since the load was asked for (300), prints `RUB_FRAMES scene A i=1 (fight-120s) ...` with the fields of `RUB_FRAMES fight`, loads B, and so on; then `RUB_SCENES done` and the run's totals. `RUB_SCENES mem` lines at each load, 10 s after it and at the end (free LPDDR, CDRAM, PHYSCONT, the managed heap, textures, meshes): a scene that leaks shows in the next one's; to check, repeat a scene (A,B,A). |
| `-rub-ab <change>=<a>/<b>[+...] [every] <s>` | From each scene's first fight frame, switches between set A and set B every s seconds (20), A B B A A B B A, and prints `RUB_FRAMES ab scene=... seg=n set=A|B ... engaged=0|1` per segment and `RUB_FRAMES ab-total ... (sofar)` per set after each segment (fight frames only; the first second after a switch is left out, `-rub-ab-settle`). Each change is read back every 0.5 s; a segment counts once it reads as set (`RUB_AB engaged`). Set A is put back at each scene's end. `game` is the value the change had. |

The run-time switches `-rub-ab` takes (anything else is refused with a `RUB_AB refused` line naming these):

| Change | What it switches | Read back from |
| --- | --- | --- |
| `gpu-mhz`, `cpu-mhz`, `xbar-mhz` | The clocks Clock.cs keeps | `Clock.Describe` (the plugin's clocks) |
| `max-step` | `Time.maximumDeltaTime` (Perf3's `-rub-max-step`) | the same |
| `fixed-step` | FrameCosts' fixed step: `0.016` (the game's), `<hz>`, `auto` (perf4's FrameCosts) | `Time.fixedDeltaTime`, which TimeScaleManager writes each frame |
| `blend-check-every` | Perf3's BlendModes transparency check every n frames (re-staggered) | Perf3's field |
| `lightmask-every` | FrameCosts' light mask camera every n frames | FrameCosts' field |
| `camera-main` | `cached` or `game` Camera.main | FrameCosts' field |
| `unitask-idle` | `skip` or `run` UniTask's idle runners | FrameCosts' field |
| `static-check` | Render's static sprites checked every n frames | Render's field |
| `physics-mt` | `Physics2D.jobOptions.useMultithreading` | the same |
| `physics-iter` | `Physics2D.velocityIterations,positionIterations` (perf4's `-rub-physics-iter`) | the same |
| `vsync-count` | `QualitySettings.vSyncCount` 0-2 (2 is the game's HalfVSync) | the same |

Not switchable, because they act once at a scene load or change objects for good: `-rub-fire`, `-rub-caustics`, `-rub-grass-merge`, `-rub-hide`, `-rub-combustion` (Perf3), `-rub-rt-sizes`, `-rub-rt-half` (render textures are sized when made), `-rub-cull-sprites`, `-rub-animator-cull`, `-rub-gc-scene`, `-rub-static-sprites`, `-rub-grass-share`, `-rub-dark-fold`, `-rub-layout-filter`, `-rub-animator-half` (Render), `-rub-physics-prune`, `-rub-physics-interp`, `-rub-ui-split` (perf4), and the build-time switches.
These stay one variant per run, in one request.

What an earlier scene leaves behind (Vita3K, RUBI00005, 21 Nov, Beast, Ghost, Beast in one boot): Beast's second load had 14 MB less LPDDR free and 35 more textures than its first, 10 s after the load, even after `Resources.UnloadUnusedAssets` and a GC (`-rub-scenes` does both at each later load; `-rub-scenes-clean off` doesn't). Without them the gap was 26 MB and 38 textures.
What stays is GhostLevel's boss: `-rub-textures 12 all` after each load lists 9.4 MB of Ghost_Prince_* sheets (Dominate, Bow_Attack1, S_Attack1, H_Attack1_EX1, Suiside, ...) still loaded in the third scene, Beast (the render-texture pool's TempBuffers only swapped). Something outside the level keeps references to them, such as a DontDestroyOnLoad object, a pool or a static field. RubCompat's static caches (Bugs' clip table by id, Perf3's fire twins) don't hold sprites. Probe: work/infra2/tq/2250-infra2-emu-leak.json.
On the console, which has about 80 MB of LPDDR free in a fight, that is a real share. So:
- memory numbers come from one boot per scene, never from a `-rub-scenes` sequence;
- in a sequence, the scene a table is about goes first, or the order is rotated between two runs; the memory-tight scenes (PlagueRoot, the hub) go first or alone;
- before the first console fight table from sequences, one probe request on the console compares a scene alone with the same scene third (A,B,A), to see whether the leftover changes its frame time. On Vita3K the frame times are too noisy to tell (Beast third was 9 % faster in one run, 68 % slower in the other).
The fields are reached by reflection, so a switch whose field a module lacks (perf4's `autoStep` before perf4 is merged) reports `:not-taken` and its segments don't count.

### Fight load (`-rub-autoplay`)

A scene's frame rate counts only under fight load: a scripted player fighting the boss, with the boss on screen.
Numbers taken with no input are marked "idle, no input": the player stands, usually before or outside the fight.

`-rub-autoplay` (`compat/Autoplay.cs`) is that player. The rewriter pass `AutoplayPad` (`rewriter/Autoplay.cs`) points the native pad device's reads (`InControl.RubVitaInputDevice.Update`: 14 `Input.GetKey` calls and both sticks) at `RubCompat.Autoplay`. That code returns the real pad unless the flag is given, and adds the bot's presses to it when it is. The game therefore sees ordinary presses through InControl, and nothing in its own code changes.

| Flag | What it does |
| --- | --- |
| `-rub-autoplay [fight]` | In a level, the bot first walks to what starts the fight: the level's `PlayerSensorCondition` triggers, then the boss's place, then `bossAppearPoint`, steering around walls with 2D raycasts. It then fights the target, which is `LevelManager.boss`, else the nearest live enemy. KingCore (Queen) is fought through his puppet `QueenCore`, whose hits drain his HP; he stays up the stage out of reach. On the way to a target more than 2.5 units off it steers around walls the same way (EyesTree's ground roots pinned the player before). A target that takes no damage for 8 s within reach, or for 15 s at all, is left for another one (PlagueRoot's core, which takes none, gives way to its body segments); the level boss's HP falling counts as damage whatever the bot hits. Fighting means attack combos (Square), a dodge every 2-4 s (Cross; across, away from or through the boss), aiming with R held toward the boss and then shooting (Circle), critical strikes (L) after aiming, healing (D-pad up) under 55 % HP when there are bottles, and short moves around the arena. While the game is in cutscene mode, or the player can't move, is talking or is hidden, it presses Cross and Square (Triangle while talking) every 0.7 s. The game has no jump. |
| `-rub-autoplay walk` | Walks left and right, a little up or down every other leg, for the hub. |
| `-rub-autoplay tutorial` | TutorialLevel by its own objectives (`TutorialSystem`, read by reflection). Between lessons it walks to the master when his dialogue is waiting and presses Triangle, then walks to the training dummy (the lesson starts within 8 units). Lesson 1: attacks and a dash on each of the dummy's attacks. Lesson 2: the Focus pop-ups paged with R, Focus (R held) on the dummy until a mark, a Critical (L) in reach, then marks and criticals on the idle and the attacking dummy. Lesson 3: Focus until the dummy throws its waiting projectile, a dash through it, then perfect dodges of its attacks with Focus held. Lesson 4: the healing bottle (D-pad up). Lesson 5: the dummy beaten. Then the passage the tutorial opens, the next scenes, and the hub (`NamelessChurch`), where it stops. It dodges as `-rub-autoplay-win` does. `-rub-god` is ignored (the tutorial turns death off itself). Lines: `RUB_AUTOPLAY tutorial lesson <n> (<name>)`, `... step <s>`, `... lesson <n> done (<name>)`, `tutorial done`, `tutorial reached the hub`. |
| `-rub-autoplay-win` | Plays to win, without `-rub-god` (ignored with this flag). Instead of the timed dodges it dashes when an enemy attack trigger or projectile is within half a unit of the player now or a frame ahead, and at once when the game holds a hit in its perfect-dodge window (`PlayerCore.isPerfectDodgeChecking`: 4 fixed steps after the hit, a dash then is a perfect dodge). It spends Focus marks on critical strikes in reach, best right after a perfect dodge, and heals under 50 %. Implies `-rub-autoplay`. On Vita3K's 8-15 fps several fixed steps pass in one frame, so fewer dodges come in time than on the console. |
| `-rub-autoplay monkey`, `-rub-smoke [secs]` | The smoke test's player and its watchdog (docs/emulator.md, "Smoke test"; `tools/console/smoke.sh`). Not a timing load: it mashes. |
| `-rub-autoplay-walk-in` | Fight load (fight, monkey) normally WARPS: 0.5 s after the level's walk-in cutscene gives control back, the player is put at a clear spot inside the sensor that starts the fight (`RUB_AUTOPLAY warp <from> -> <to> <sensor>`), and cutscenes are skipped the game's way (Start held over 1 s, `SkipCheck`; not while a dialogue is open; given up after 8 s). A cutscene whose director owns a stand-in (`IDummyPlayer`, `DummyPlayer`) is not skipped (`RUB_AUTOPLAY cutscene skip off`; 40 s cap): skipped, it left the player where the stand-in's `OnDisable` read its pose, outside Master's and PlagueRoot's arenas (0 % and ~50 % in reach), so their first fight is ~40 s after the load. Stuck lines name the first solid collider between the player and the target (`blockedBy=`). The first Fight line says `first fight N s after the scene load`: 3.4-13.2 s in every fight scene on Vita3K (2026-11-22), against 25-65 s walking (Ghost could stay stuck at its wall forever in a `-rub-scenes` run). This flag walks instead. |
| `-rub-autoplay-seed <n>` | Seeds the schedule (default 1). |
| `-rub-god` | Turns off the level's own "can die" switch (`LevelManager.enableDead`, which the tutorial also uses). Puts the player's HP back to full when it falls under 45 %, and the level boss's back to 40 % of its start when it falls under 20 %. A run then stays in the fight for as long as it lasts. Each refill is counted (`god`, `bossfloor`). With the switch off, fire's direct hits don't land; the burning debuff still does. |

Fight-bot checks on Vita3K: two instances at most. With eight in parallel the game runs at about 4.7 fps and the bot barely damages anything (PlagueRoot 0, Beast 2 HP in 110 s); with two (9-14 fps) Beast went 200 to 52 in 300 s, Witch 660 to 463, Master 500 to 410, Nestling 400 to 305, Queen 420 to 373, Ghost 360 to 313, PlagueRoot's snake 120 to 37 (2026-11-22, the merged code of vita-port a559c47).

`RUB_AUTOPLAY` lines: one at the start, one at each phase change (wait, cutscene, explore, fight, walk, tutorial, hub), and one every 5 s. The 5 s line counts the events since the last line (`talk`, `perfect`, `threat` among them: Triangle to the master, PerfectDashing states, dodges of a threat) and gives the damage dealt, the player's HP, state and position, the target's type, HP, starting HP, distance and Focus marks, and the level boss's HP when the target is another. `RUB_AUTOPLAY stuck:` comes when the fight's HP (the level boss's while it lives, else the target's) hasn't changed for 20 s, and again every 20 s, with the player's transform, body, state and the camera. `RUB_AUTOPLAY win:` comes when the level boss dies.

Frame-time distribution (`FrameStats` in `Autoplay.cs`, called from Diag):
- Each heartbeat adds `p50`, `p95`, `p99` (ms) and `over16`, `over33`, `over50`. These count frames that missed 1, 2, or 3 or more vsyncs, meaning longer than 20.8, 37.5 and 54.2 ms; the extra quarter frame absorbs the timer's jitter around 16.7 ms. With `-rub-autoplay` the heartbeat also adds `fightFrames`.
- At `-rub-quit-after` (or `Application.quitting`), two `RUB_FRAMES` lines report the whole run and the fight alone. The fight total counts only the frames while the bot fights a live target (with walk, while it walks): fps, average ms, the percentiles, worst, the over-budget counts and their percentages.
- The histograms are fixed (0.1 ms bins up to 100 ms, then 10 ms bins up to 2 s), so nothing is allocated per frame.

`work/autoplay/fights.py <logs>` makes the fight table. The console batch is `work/autoplay/console-batch.sh`. Windows checks run on `work/memperf/Player2` (`work/autoplay/win.sh`), which needs `-rub-autosim2d` because that player's own data predates the Physics2D fix. EyesTreeLevel isn't in that player.

Each comparison is a run with one flag at the game's value against one with the defaults, in the same fight, with `-rub-heartbeat 5 -rub-phases`: the heartbeat's `ms=` and `fps=`, and Phases' `PostLateUpdate.FinishFrameRendering` (rendering and the wait for vsync), `Update.ScriptRunBehaviourUpdate` and `PreLateUpdate.ScriptRunBehaviourLateUpdate`.
`-rub-gpu-mhz 166` against 222 tells a GPU-bound frame from a CPU-bound one (Butcher's frames didn't change: all main thread).
`-rub-visible-top` adds what is on screen by name and shader (RUB_VISIBLE, RUB_COVER), which the survey can't know; its own scan makes those seconds slow, so not in the timing runs.
A `RUB_PROF=1` build ranks the game's own methods (RUB_PROF lines); each timed call now costs an array index (the rewriter numbers the methods), not a string's hash.

`-rub-phases` reported nothing on the console at first: UniTask (and the game) set player loops of their own through the shim of `PlayerLoop.SetPlayerLoop` (`compat/Unity6.cs`), which replaced the loop Phases had set with its markers.
The shim now hands Unity `Phases.Instrument`'s copy of every loop anyone sets (markers before each step and at each phase's end), and keeps the loop as set for the next caller to add to; UniTask's runners are steps of their phases, so they are timed one by one (`Update.UniTaskLoopRunnerUpdate`, ...).
On winrepro's Windows player (headless) it times 122 steps in GhostLevel.

What allocates, on Windows: `-rub-profile-log <path> <s> <frames>` records Unity's own profiler (a development player's; the PS Vita build's player isn't one) into `<path>.raw`, s seconds after the scene `-rub-scene` loads.
The 2018.2 editor in batch mode reads it back: `work/memperf/ProfProject` (`ProfDump.Run -profIn <raw> -profOut <tsv>`) writes each sample path's time, self time, GC allocations and calls per frame.
The player is a copy of winrepro's (`work/memperf/Player`, own company and product names, so its saves go to its own folder), with the current rewriter's assemblies and RubCompat swapped in (`work/memperf/rewrite.py`, `swap.sh`, `run.sh`): no editor build.
The fights' player, `work/memperf/Player2` (`wbuild.sh`: the same with Beast, Nestling and PlagueRoot in its build, and `RubAutoPlay`, a virtual InControl pad that walks, attacks, dashes and shoots with `-rub-autoplay`), runs with `run2.sh`, `swap2.sh` and `profile5.sh`; `rank2.py` ranks the dumps.
ProfDump reads the profiler's columns as numbers (`GetColumnAsSingle`): the strings it read before are rounded to 0.01 ms, so every script under 5 us came out as 0.

## The console's frame
**Idle, no input.** Every console frame time in this document up to 2026-11-21 16:00 was measured with no pad input: the player stands, so the fights' numbers are the boss's opening, the boss attacking an idle player, or the game-over screen, not a fight played. A played fight can only be slower. Fight numbers come from the scripted fight bot (`-rub-autoplay`, rubinite-autoplay), with the heartbeat's worst frame next to the average.

The first fight reached through the game's own loader (GhostLevel from the title, the 02:34 build of 2026-11-21, no exception in 90 s) runs at 32 fps, 31 ms a frame (idle, no input).
Its `-rub-phases` steps, ms a frame:

| Step | Console | Windows, the same scene (headless) |
| --- | --- | --- |
| Update.ScriptRunBehaviourUpdate | 12.9 | 0.17 |
| PostLateUpdate.FinishFrameRendering | 5.2 | (no rendering headless) |
| PreLateUpdate.ScriptRunBehaviourLateUpdate | 2.9 | 0.13 |
| UniTask's 16 runners (each its own step) | 0.16 each, about 2.6 | 0.02 in all |
| PreLateUpdate.DirectorUpdateAnimationBegin + End | 1.2 | 0.15 |
| FixedUpdate.PhysicsFixedUpdate | 1.2 | |
| PostLateUpdate.UpdateRectTransform | 1.1 | 0.05 |
| FixedUpdate.ScriptRunBehaviourFixedUpdate | 0.7 | |
| PostLateUpdate.UpdateAudio | 0.5 | |

The scripts' Update takes 75 times its Windows time on the console, their LateUpdate 23 times, the engine's own steps 8 to 21 times: something in the Update scripts is much dearer on the console than the rest, and the Windows profile can't say what.
Measured there per script (Unity's profiler, `-rub-profile-log`, the fights autoplayed by work/memperf's RubAutoPlay pad, 300 frames), the whole of the scripts is 0.3-0.5 ms a frame in Ghost, Beast, Nestling and PlagueRoot, 73-312 Update calls and 41-80 LateUpdate calls a frame.

| Script method, Windows ms a frame (calls) | Ghost | Beast | Nestling | PlagueRoot |
| --- | --- | --- | --- | --- |
| CinemachineBrain.LateUpdate | 0.053 | 0.044 | 0.044 | 0.048 |
| ColliderTrigger.Update | 0.005 | - | 0.126 (90) | 0.004 |
| _2dxFX_GrassFXManager + _2dxFX_GrassFX.Update | - | 0.095 (176) | - | - |
| GamePlayCore.Update (PlayerCore.Process, LevelManager.Process) | 0.029 | 0.007 | 0.036 | 0.027 |
| InControlManager.Update | 0.025 | 0.023 | 0.024 | 0.024 |
| SendMouseEvents (engine) | 0.021 | 0.018 | 0.023 | 0.018 |
| RectTransform.SendReapplyDrivenProperties (engine) | - | 0.030 (26) | 0.029 (26) | - |
| TimelinePlayable.PrepareFrame | - | 0.030 | - | - |
| BlendModeEffect.LateUpdate | 0.009 (8) | 0.021 (32) | 0.001 | 0.012 (13) |
| FocusItem.Update | - | 0.021 | 0.020 | - |
| ParallaxObject.LateUpdate | 0.007 (8) | 0.015 (20) | 0.005 | 0.003 |
| RuntimeManager.Update (FMOD's replacement) | 0.012 | 0.013 | 0.011 | 0.014 |
| AroundPoint.Update | - | - | 0.011 (20) | - |
| ApplicationCore, Runner, EventSystem, CanvasScaler (8-11), InteractAction | 0.007-0.011 each | | | |
| BrokenExplosion.Update | - | 0.006 (57) | - | - |

So the console needs to say where its 12.9 ms go: a `RUB_PROF=1` build times every Update, LateUpdate, FixedUpdate, coroutine step and the game's Process and Hub*Update methods on the console (RUB_PROF lines, `outer=` their outermost sum, against the Update and LateUpdate steps), and `-rub-bench` gives the console's price of a lock, an engine call and Unity's call into an Update.
Until then the fixes are the ones that cost nothing to try: UniTask's idle runners (`-rub-unitask-idle`, up to about 2 ms if the locks are their cost), the light mask camera every second frame (`-rub-lightmask-every 2`, half a camera), and the Camera.main and sprite culling changes already in.
If one Update call costs tens of microseconds there, the many-instance Updates (Beast's 175 grass and 57 explosion scripts, Nestling's 90 collider triggers) are the next target, called from one hub instead of one by one: that is in, behind the code build switch `RUB_UPDATE_HUB=1` (off by default; rewriter `HubManyUpdates`, `RubCompat.UpdateHub` in compat/FrameCosts.cs). Twelve classes' Update or LateUpdate is renamed so that Unity doesn't call it, their OnEnable adds them to the hub and OnDisable takes them out, and the hub calls them from its own Update and LateUpdate, not in the frame they were enabled (Start first, as Unity does), each in a try. On Windows it takes BeastLevel from 312 to 62 Update calls a frame and 80 to 24 LateUpdate calls, NestlingLevel from 207 to 60, with the same work done.

The masks are at half the screen on the console, as the project stage makes them (RUB_TEXTURES_ALL in GhostLevel: AimingMask, CharacterMask, CamMask_MemoryTransition, SliceScreenLightMaskTexture at 480x272, about 1 MB each with their 24-bit depth and stencil; LightingMap 480x272 R8).
The 18.1 MB of RT_ARGB32 are those five (5 MB), the cameras' temporaries (TempBuffer_4 960x544 with depth 4 MB, ImageEffects_Temp 2 MB, TempBuffer_5 2 MB), SliceScreenTexture (960x544 with depth, 4 MB), FoucsTutorial (0.7 MB) and AmplifyColor's LUTs (0.5 MB).

### Shaders the PS Vita couldn't compile

The title's light shafts and logo drew magenta, Unity's error shader: 22 of the decompiled shader graphs had no program psp2cgc compiles (`work/memperf/shaderscan.py` compiles every shader's base variants as the builder does).
USCSandbox writes the uniforms of a named constant buffer commented out, which is right for Unity's own UnityPerDraw but not for a shader graph's UnityPerMaterial, its properties; their varyings have the semantics INTERP, INTERP1 (psp2cgc wants TEXCOORDn); and a few use what psp2cgc lacks: `asint` and `uint1` in the graphs' integer noise hash, a fragment reading its SV_POSITION (psp2cgc's fragment profile wants WPOS), a Voronoi loop whose counter the decompiler didn't declare.
`perf_rules.shader_fix_overlay` (all platforms) declares the property uniforms the programs read, renames the varyings, and on the PS Vita gives the hash the cell's value instead of its bits (the same noise, another pattern), the fragment position WPOS and the loop its counter.
After it all but two compile (WaterShader and PixlelGlitchFade, which no scene's renderer uses): ColorGradient (the title's shafts, MemoryItemGradient), Fire (212 of NestlingLevel's light masks, the hub's and Ghost's fires), UI/Fire, Fire_BakedNoise, WaterCaustic and UI_WaterCaustic, PoisonGroundShader and ShadowInWaterShader (PlagueRoot), WaterReflection (Witch, EndingSea), SecondMaskEmission, TrailShader, SpriteBlur, SpriteDissolve, SliceScreenFX, BlinkScreenEffect, DottedLine, Tentacle, FogShader 1, SaveSlot_FrameEffect_NGPlus, MaskEmission, AxisMove.
2DxFX's deferred passes and PPv2's hidden shaders don't compile either, which doesn't matter: the game renders forward and PPv2 is off.

## Memory

`tools/assess/memory_budget.py` gives each level's texture and render-texture memory as the PS Vita build has it (`work/memperf/budget.json`; `--level <name>` lists a level's textures, `--why <regex>` the references that bring one in, `--before` the build before these cuts, `--dxt1a` with `RUB_DXT1A=on`).
A level holds what its scene reaches through references, plus what stays loaded: the core prefabs (ApplicationCore, GamePlayCore in play, MenuCore for the pause menu), the data overviews and TextMeshPro's fonts.
Each texture's size and format are the builder's (`target_size`, `texture_format`), from `asset_rules.vita_texture`, so a new cap shows without a project stage.
Checked against winrepro's player in GhostLevel (`-rub-textures 20 all`, RUB_TEXTURES_ALL): all 472 textures the model lists were loaded, and 28 more it doesn't list (Unity's built-in ones, and four of the title's pictures that stay loaded after it).
The console's `-rub-scene GhostLevel` run, 95.4 MB with 4 MB of video memory left, had no MenuCore (its LoadLevel fell back to LoadScene); in play the level is about 117 MB.
Cameras' temporaries are an estimate, 8 MB in a level with the camera rig (AmplifyColor's image effects: TempBuffer_1 with depth, ImageEffects_Temp, TempBuffer_2 on the console).

The cuts, all on the PS Vita only:

- Fonts (`perf_rules.font_atlas_caps`): each TextMeshPro atlas at the power of two that keeps 48 texels to its em: NotJamOldStyle11 and Butler_Black (329 and 322 points on 2048 atlases) at 512, SILVER and its Cyrillic fallback and boss-name atlases (100 points) at 1024; the Korean (30 points) and Chinese (90 points on 8192) fallbacks stay at 2048. TextMeshPro takes the glyphs' UVs from the font asset, so the text is the same with fewer texels. 22.8 MB to 13 MB, in every level.
- Fonts by language (`tools/downgrade/font_rules.py`, `compat/Fonts.cs`, rewriter `RouteFontLanguage`/`RouteMissingGlyphs`; all platforms): the Chinese and Korean atlases only for the languages that need them, below. 8 MB to 1 MB in every level in the other eight languages; 5 MB in Chinese and Japanese, 5 MB in Korean.
- English only on the PS Vita (`RUB_FONTS_ENGLISH=on`, `font_rules.english_overlay`, rewriter `LockLanguageMenu`; replaces the fonts by language there): English is forced, and every font English reaches is cut to the glyphs English draws from it, below. The font atlases go from 6.0 to 2.4 MB, 3.63 MB less in every level (4.51 in PlagueRootLevel).
- Masks at half the screen (`perf_rules.VITA_RT_HALF`, `-rub-rt-half`): LightingMap, CharacterMask, AimingMask, AimingMask_MissionFailed, CamMask_MemoryTransition, SliceScreenLightMaskTexture, and the tutorials' FoucsTutorial at 360x240 (drawn at about that size). The game samples them in screen space with bilinear filtering; the Switch had three of them at half. SliceScreenTexture, the slice effect's copy of the screen, stays. 28 MB to 18.2 MB in every level, 8 of it the cameras' temporaries.
- Smooth textures (`perf_rules.smooth_factor`): light fades, glows, gradients, soft noise and smoke. Each texture is measured: made 2, 4 and 8 times smaller and drawn back at its size with its own filter, the largest factor whose 99.5th percentile difference stays within 4 of 255 (and the mean within 1). 59 textures qualify (16 at a half, 19 at a quarter, 24 at an eighth); at a quarter or an eighth they are stored uncompressed, which is smaller than DXT5 at full size and has no blocks to magnify. About 15 MB over the game, 4-5 MB of it in every level (the light fades and noise the core prefabs hold).
- The witch's challenge-mode finishing move (ExecutionCutScene_Challenge, in WitchLevel, Witch2Level, Witch_FirstRunLevel and MasterLevel) flips through 86 water-splash frames of up to 1514 pixels: 46 MB at 1024. Made at 100 pixels a unit, twice the game's 50, so at 512 (`water-splash` in `asset_rules.VITA_TEXTURE_CAPS`) they are as fine as the rest of the pixel art: 12 MB.
- `RUB_DXT1A=on` (a project switch, off until the console confirms it): textures whose alpha is only 0 or 255 (two thirds of the fights' DXT5 memory: hard-edged pixel art) are DXT1 with one-bit alpha, half DXT5's size; `tools/builder/bc1a.py` writes the blocks with a transparent texel in BC1's three-colour mode (index 3 transparent), the rest are the builder's four-colour blocks. Decoded, the colours differ from DXT5's by as little (mean 1-3 of 255 on four boss sheets) and no texel's transparency changes. Whether the PS Vita's Unity samples DXT1's alpha (GXM's UBC1 with the ABGR swizzle) or forces it to 1 (black boxes around every such sprite) only the console can say.

Not cut, and why: the boss and character sheets (point-filtered pixel art at 50 pixels a unit, which the cameras' orthographic sizes of 3 to 3.9 draw at 1.4-1.8 screen pixels a texel on the PS Vita: any cut shows); 156 textures marked readable (3.6-13 MB of main memory, not video memory, a level), which ShapeTextureFollowSprite and Combustion_Debuff read for their particles' shapes; the other bosses' animations and finishing moves each fight's timelines reference (1-5 MB a fight, content the timelines play).

The fonts by language.
Nothing in the game swaps fonts on a language change (I2 Localization has no font terms, and no script sets one): 5385 TextMeshPro texts, in every language, are drawn in Cubic_11_1, a Chinese pixel font (90 points on an 8192 atlas, 6670 characters, hiragana and katakana among them), whose fallbacks are fusion-pixel (Korean, 11173 hangul on 4096), SILVER's Latin and Cyrillic set, NotoSansCJKTC and NotJamOldStyle11.
English has no letters in Cubic but takes its spaces, quotes, brackets, `+ _ … —` from it, and its letters from the fallbacks; so every scene loaded Cubic's and fusion-pixel's atlases, 4 MB each at the PS Vita's 2048.
`font_rules.font_overlay` (after `texture_overlay`) writes, under the same files and GUIDs, cut-down copies of the two: the characters a language other than zh-TW, zh-CN, ja and ko can show (its translations with I2's fallbacks and TermWithFilter's zh-TW one, every TextMeshPro text's own text in the scenes and prefabs, dialogue given as text, the credits' names, which are shown in Chinese in every language, the languages' names, the punctuation in the game's code's strings), and those a font searched after them has, so no character changes font.
That is 1216 of Cubic's characters and 16 of fusion-pixel's.
Each cut atlas is stored at the PS Vita's size already (1024x1024 and 128x128, from 2048 each): every kept glyph's block is copied from the game's atlas resampled as the builder resamples it, with the texels bilinear filtering reads around TextMeshPro's padded quad, so the glyphs' texels are the game's exactly (`work/fonts/check_atlas.py`: 0 difference over 0.9 million texels); the font asset keeps the game's units for the UVs, and the materials' `_TextureWidth` follows.
The game's fonts go to `Assets/Resources/RubFonts` as `<name> Full` with `fonts.txt` (each language's full fonts, and the characters only each full font has).
At run time `RubCompat.Fonts.Language`, first in I2's `LocalizationManager.SetLanguageAndCode` (the options menu, and I2's startup language: the saved one, else the system's), loads the full fonts the language needs and puts them in TextMeshPro's global fallback list, which it searches after a text's own font and fallbacks: zh-TW, zh-CN and ja take Cubic Full (4 MB), ko fusion-pixel Full (4 MB).
They stay loaded until a restart (a switch back to English keeps them: TextMeshPro caches the characters it found in them in the texts' fonts).
`RubCompat.Fonts.Missing`, first in `TMP_Text.DoMissingGlyphCallback`, is the safety net: a character no loaded font has loads the full font that has it and redraws the text, else it is logged once (`RUB_FONTS missing`).
`-rub-language <code>` sets the language as the options menu does.
Checked on a Windows player (`work/fonts`, headless, its own save folder; FontCheck regenerates every text in the loaded scenes and draws every I2 translation in Cubic): in English the title and GhostLevel load neither full atlas and miss no glyph; after live switches at the title to zh-TW, zh-CN, ja and ko, and after restarts in zh-TW and ko (title and GhostLevel), the scenes' texts miss none.
The only characters missing from the translations are in none of the game's fonts, so the game misses them too: Ukrainian Є І Ї є і ї (4168 of them in the Ukrainian text), the combining overlays U+0334-0338 and U+0488-0489, ▪, and in Simplified Chinese ♪ and eight rare hanzi.

English only on the PS Vita (fonts round 2, 2026-11-21; the user's decision: the PS Vita build is English only for now).
With the project switch `RUB_FONTS_ENGLISH=on` (the PS Vita's default; other platforms keep the fonts by language above), `font_overlay` calls `english_overlay` instead, which writes only `Resources/RubFonts/fonts.txt`, with the line `english en-US English`, and no full fonts.
English is forced at run time. `RubCompat.Fonts.Language`, first in I2's `SetLanguageAndCode` (the one place I2 sets its language), turns every language into English when fonts.txt has that line. That covers I2's startup language (the saved choice, else the system's: Russian on the console), the options menu and `-rub-language` (`RUB_FONTS language Русский (Russian) (ru) -> English (en-US): English only`).
The options menu's language button does nothing: the rewriter's `LockLanguageMenu` returns at once from `GameSettingPaper.ChangeLanguage` (`RubCompat.Fonts.LanguageLocked`). The button stays and still reads English. That is simpler than hiding it, since `GameSettingPaper.Enter` selects it for the pad.
What English draws is worked out per text, from the font the text starts in, because TextMeshPro takes a character from the first font that has it: the text's font, its fallbacks depth first, the global fallback list (empty in this game), then TMP Settings' default font (LiberationSans SDF) and its fallbacks.
For each start font, the characters English can show:
- every English I2 translation (all are filled), with the Localize's prefix and suffix;
- every scene and prefab text's own text, except where an enabled Localize has a term with an English translation, since I2 replaces it in Awake and OnEnable before it is drawn;
- RubyTextMeshPro texts' own text and `_uneditedText` always: when the text sizes itself automatically, its `ForceMeshUpdate` rebuilds `m_text` from `_uneditedText`, whatever I2 put in `m_text`, and MenuCore and ApplicationCore have Japanese ruby text there;
- what the code can put in any text: the punctuation of its strings (but I2's obfuscator password), digits, and the prefab instances' `m_text`;
- for Cubic_11_1, the dialogue, choice and credits font: dialogue given as text (`TermType.Sentence` TalkNodes return their text untranslated, 495 Chinese glyphs that the shipped English game shows too), choice words, and the credits' names (shown in Chinese in every language).
LiberationSans' own texts get only digits besides their text: the code writes only numbers into them (SaveDataTimeDisplay, ItemFrame's counts).
Each character is kept in the font that drew it, so each font draws what it drew and the fonts before it still lack what they lacked.
Every asset with text is reached by the build (15,138 of 15,194 assets from the 51 scenes and Resources), so nothing is left out for being unused.
Dynamic fonts (SILVER SDF, SILVER SDF BossName) are cut like static ones and made static without their source font: RubCompat's FontEngine renders no glyph, so in this port they never grow anyway.

| Font (PS Vita atlas) | Glyphs | Atlas | Why |
| --- | --- | --- | --- |
| Cubic_11_1 | 6670 to 1058 | 2048 to 1024x1024 (4 to 1 MB; round 1 had 1024 too) | punctuation and spaces (23 glyphs) and the Chinese of untranslated texts, Sentence dialogue, credits, Japanese ruby text |
| LiberationSans SDF | 250 to 39 | 1024 to 512 | digits, and what no other font in a text's chain has |
| SILVER SDF | 715 to 105 | 1024 to 256x512 | GamePlayCore's titles and numbers |
| SILVER SDF - Latin_CyrillicFallback | 476 to 131 | 1024 to 256x512 | English's letters for every Cubic text |
| SILVER SDF BossName | 417 to 100 | 1024 to 256x512 | PlagueRootLevel's boss name |
| NotoSansCJKTC_SDF | 157 to 13 | 1024 to 256x512 | `& @ ^ # $ Z ]` and 測試 for SILVER's texts |
| NotJamOldStyle11 SDF | 68 to 0 | 512 to 16x16 | English finds all of its characters in earlier fonts |
| fusion-pixel-12px-monospaced-ko SDF | 11173 to 9 | 2048 to 64x128 | Korean names in the credits |

Butler_Black (the fights' boss-name font) keeps all 97 of its glyphs: English uses its ASCII. The glyphs' texels are the game's as the PS Vita stores them (`work/fonts/check_en.py`: 0 difference on all eight, 1.29 million texels).
Cubic can't go further without changing what English shows. Punctuation alone would fit 128x128, and the untranslated texts on top 256x512, but the Sentence dialogue (pushed over 512 glyphs by itself) and the credits keep it at 1024.
Checked on the Windows player (`work/fonts`, with the PS Vita's cut fonts; FontCheck now applies each enabled Localize before it regenerates every text, as activation does). With a saved choice of Russian the player starts in English. The title, GhostLevel and the hub miss no glyph in their texts. English's 1948 translations miss only the characters in none of the game's fonts, the same 62 as before (U+0334-0338, U+0488-0489, ▪). Three presses of the language button (`GameSettingPaper.ChangeLanguage`) leave English and the menu's index at 0.

Texture and render-texture memory per level, MB, in play (with MenuCore and, in the levels, GamePlayCore); render textures in brackets. Bold: the fights and the hub.

| Level (index) | Before | After | After, `RUB_DXT1A=on` | After, fonts by language (not CJK) |
| --- | --- | --- | --- | --- |
| GameStartup (0) | 75.1 (28.0) | 50.4 (18.2) | 46.7 | 43.4 |
| TitleMenu (1) | 111.4 (28.0) | 84.4 (18.2) | 73.7 | 77.4 |
| **NamelessChurch** (4) | 116.2 (28.0) | 89.3 (18.2) | 78.1 | 82.3 |
| **BeastLevel** (9) | 98.0 (28.0) | 68.3 (18.2) | 58.1 | 61.3 |
| **GuardianLevel** (10) | 103.2 (28.0) | 73.3 (18.2) | 61.0 | 66.3 |
| **PlagueLevel** (18) | 110.5 (28.0) | 81.0 (18.2) | 68.0 | 74.0 |
| **GhostLevel** (19) | 117.1 (28.0) | 86.6 (18.2) | 68.9 | 79.6 |
| **EyesTreeLevel** (20) | 99.4 (28.0) | 68.7 (18.2) | 60.1 | 61.7 |
| **MasterLevel** (21) | 158.9 (28.0) | 126.0 (18.2) | 95.0 | 119.0 |
| **NestlingLevel** (22) | 91.2 (28.0) | 61.7 (18.2) | 54.7 | 54.7 |
| **PlagueRootLevel** (23) | 103.4 (35.5) | 69.0 (25.7) | 63.4 | 62.0 |
| **CultLevel** (24) | 103.8 (28.0) | 74.0 (18.2) | 61.2 | 67.0 |
| **GuardianLevel2** (25) | 112.4 (28.0) | 82.9 (18.2) | 65.1 | 75.9 |
| **QueenLevel** (26) | 114.5 (28.0) | 83.9 (18.2) | 66.8 | 76.9 |
| **WitchLevel** (27) | 201.3 (28.0) | 122.0 (18.2) | 93.5 | 115.0 |
| **Witch2Level** (28) | 166.2 (28.0) | 99.9 (18.2) | 72.6 | 92.9 |
| **Witch_FirstRunLevel** (29) | 168.9 (28.0) | 97.6 (18.2) | 73.7 | 90.6 |
| **DarkRubyLevel** (44) | 82.2 (28.0) | 56.4 (18.2) | 51.6 | 49.4 |
| Garden (31) | 108.1 (28.0) | 81.9 (18.2) | 71.2 | 74.9 |
| QueenSceneCamp (47) | 104.8 (28.0) | 78.5 (18.2) | 63.8 | 71.5 |
| EndingSea (48) | 110.6 (28.0) | 70.9 (18.2) | 62.2 | 63.9 |

The other 30 levels are between 50 and 80 MB after (`uv run python -I tools/assess/memory_budget.py`).
The fonts by language take 6.98 MB from every one of the 51 levels in English and the seven other non-CJK languages (memory_budget before and after the project stage, 2026-11-21 05:45; the model counts no Resources asset that nothing references, so it shows the English case).
In zh-TW, zh-CN and ja add Cubic Full's 4 MB, in ko fusion-pixel Full's 4 MB: still 3 MB less than before in every level.
English only on the PS Vita takes 3.63 MB more from every level (PlagueRootLevel 4.51, its boss-name font): memory_budget on the shared project of 08:39 with english_overlay's atlases substituted (`work/fonts/budget_en.py`), e.g. TitleMenu 76.9 to 73.2, GhostLevel 76.4 to 72.8, the hub 74.2 to 70.5, WitchLevel 101.7 to 98.1, MasterLevel 96.1 to 92.5 (that project's totals, with the scene cuts and later rules, so lower than the table's).
Dropping the full fonts from Resources takes about 9 MB off the VPK (the Windows test build's resources.assets went from 54.5 to 45.2 MB).
The budget: the console's GhostLevel had 95.4 MB of textures with 4 MB of its 128 MB of video memory left, so about 100 MB is the most textures can have; 80 MB leaves room for the scene's meshes and buffers.
Without `RUB_DXT1A`, GhostLevel, QueenLevel, GuardianLevel2, PlagueLevel and the hub are 81-89 MB and WitchLevel and MasterLevel 122-126; with it every fight but those two is under 74 MB, and they are at 94-95.
What is left for those two (2026-11-21, memperf round 2), MB in play:

| Level | Now | `RUB_REPACK=on` | `RUB_DXT1A=on` | both |
| --- | --- | --- | --- | --- |
| WitchLevel | 122.0 | 114.7 | 93.5 | 89.8 |
| MasterLevel | 126.0 | 116.7 | 95.0 | 90.1 |
| Witch2Level | 99.9 | 94.4 | 72.6 | 69.8 |
| Witch_FirstRunLevel | 97.6 | 92.0 | 73.7 | 70.9 |
| GhostLevel | 86.6 | 84.5 | 68.9 | 67.7 |
| QueenLevel | 83.9 | 81.9 | 66.8 | 65.9 |
| GuardianLevel2 | 82.9 | 77.3 | 65.1 | 62.2 |
| PlagueLevel | 81.0 | 75.9 | 68.0 | 65.4 |
| NamelessChurch | 89.3 | 88.5 | 78.1 | 77.4 |
| TitleMenu | 84.4 | 83.8 | 73.7 | 73.3 |

`RUB_REPACK` (a project switch, off until the console has drawn a repacked build: it moves sprites' UVs) stores a sprite texture as only its sprites' parts, packed closer (`repack_rules.py`, `tools/builder/repack.py`; 7-9 MB in Witch and Master).
None of the DXT5 textures of Witch, Master and Ghost is opaque (`work/memperf/opaque.py`), so plain DXT1 has nothing to give; what halves them is the one-bit alpha of `RUB_DXT1A`.
Without `RUB_DXT1A` the two can't reach 80 MB without cutting what is drawn: the rest of what could go was about 13 MB, the Chinese and Korean font atlases (8 MB in every level; now 1 MB but in those languages, above, and English only on the PS Vita) and the masks' 24-bit depth and stencil buffers (about 2.6 MB: AimingMask, its MissionFailed copy, CharacterMask, CamMask_MemoryTransition and SliceScreenLightMaskTexture; not LightingMap, whose light masks in WitchLevel are cut by 90 SpriteMasks, `work/memperf/stencil_layers.py`).
With both switches and those, Witch and Master come to about 77 MB.
The witch's clips reuse other bosses' effects (PlagueBird_JumpAttackFX4 in her Attack4_2) and the execution cutscene (ExecutionCutScene.playable) brings in the beast's injured sprite: real references, not export errors.

What allocates: on winrepro's Windows player in GhostLevel (`-rub-profile-log`), the scripts allocated 126 bytes a frame: Diag's Update read the scene's name every frame (46 B; now only while a `-rub-scene` load is pending), and FMOD's replacement sorted its snapshots with `List.Sort` twice a frame (40 B each; TimeScaleManager unpauses a bus every frame, and the runtime's own update), now an insertion sort, and a bus whose pause doesn't change returns at once. After: 0.3 B a frame in the scripts, and the heap grows about 50 B a frame elsewhere (the player loop's own systems, which the profiler doesn't show): 3 KB/s at 60 fps, the 24 MB cap of the held collector in two hours.
The console's 1.3 MB every 5 s in GhostLevel was the NullReferenceExceptions it logged, about 120 a second, each a stack trace and a log line, from `-rub-scene`'s LoadScene fallback; a fight reached through the game's own LoadLevel has none (winrepro).
A fight with the boss attacking hasn't been profiled on Windows (headless, no input): `-rub-profile-log` there is the next step.

## Main memory

The PS Vita gives the game its main memory (LPDDR) with the largest expansion (`psp2MemoryExpansionMode` 3, +109 MB). What is free is what `UnityEngine.PSVita.Diagnostics.GetFreeMemoryLPDDR` reports (HEARTBEAT `freeLPDDRMB`).
Video memory (CDRAM, 128 MB) is separate, and so is the 26 MB of physically contiguous memory (`freePHYSCONTMB`), which stayed free in every run up to 2026-11-21.
When CDRAM is full, textures go to main memory (crow-country-vita saw this). The hub had 2.4 MB of CDRAM free.

The 04:26 build on the console (2026-11-21, `work/scratch/run40..49-*.log`), steady state after the load:

| Scene | free LPDDR | free CDRAM | managed heap (used) | objects in the scene file | outcome |
| --- | --- | --- | --- | --- | --- |
| GameStartup | 78 | 67.6 | 39.2 | | |
| TitleMenu | 40 | 11.4 | 47.1 | | |
| **NamelessChurch** (hub) | **0** | 2.4 | 54.8 | 63,977 (19,031 GameObjects, 15,579 behaviours, 5,777 sprite renderers, 241 particle systems) | worst frame 802 ms; **core dump** at 05:37:51, after its screenshot |
| BeastLevel | 11 | 23.9 | 48.0 | 10,226 (218 particle systems) | |
| GhostLevel | 15-16 | 5.3 | 48.4 | 6,583 | |
| NestlingLevel | 27 | 30.5 | 48.1 | | |
| PlagueRootLevel | ? | ? | ? | 115,944 (34,864 GameObjects, 1,142 particle systems: 8 MB of the file) | no log; **core dump** at 05:49:20 |

The two core dumps (psp2core-1795228644, psp2core-1795229329) are still on the console. The `vita.py` session lists show both appearing during those two runs.

What holds main memory, by part (MB):

| Part | Size | Source |
| --- | --- | --- |
| Code: `il2CppAssemblies.suprx` | 50.0 | 48.2 of code and read-only data, 1.8 of data; 45 MB of compiled code, 26 MB of which is IL2CPP's generic instances (`work/mainmem/objsize.py`) |
| Code: the player (`rub-2018.2.self`) | 23.0 | Unity's engine |
| IL2CPP metadata (`global-metadata.dat`) | 13.9 | loaded whole |
| System modules (libsmart, libc, libfios2, ...) | ~3 | |
| Managed heap, used | 39 at the start, 48-49 in the fights, 54.8 in the hub | the heap Boehm took from the system is larger (`-rub-memory` logs it) and never shrinks |
| FMOD's clips (HEVAG, 24 kHz) | at most 7.5 always loaded, 18.2 hub, 12.4 Beast, 16.5 Ghost, 15.2 Nestling, 14.7 PlagueRoot, 22.1 Master, 17.4 Witch | the clips of every event the level's assets reference (`work/mainmem/fmod_levels.py`). An upper bound: a clip loads only with an instance or with loadSampleData |
| Readable textures' CPU copy | 4.0 hub, 13.0 Beast, 5.8 Ghost, 4.4 Nestling, 4.9 PlagueRoot, 7.4 Master, 7.9 Witch | the 156 textures the game marks readable (`work/mainmem/readable.py`) |
| Scene objects | the hub's 64,000 and PlagueRoot's 116,000, against 6,600-10,000 in a fight | each GameObject, component and particle system takes engine memory, and each behaviour is also a managed object |

About 90 MB is code and metadata before anything loads.
The hub differs from the fights in four ways: it has 6-10 times a fight's objects, 6 MB more managed heap, more FMOD events (202, against 130-150), and textures that spill out of a full CDRAM.

The cuts of round 1. All are PS Vita only, in the code, link and project stages; the build of 07:02 has them (results below, The console after round 1):

- The PHYCONT pool (`compat/MainMem.cs`; `-rub-phycont-heap off` turns it off). `PSVitaVideoPlayer.TransferMemToMonoHeap` makes the 26 MB of physically contiguous memory a pool for the large-alignment allocations, the GC heap's sections among them, so the heap grows into the pool before main memory. Rubinite plays no video through the PS Vita's player, which would otherwise need it. The heap grows by about 16 MB between Diag's start and the hub, so up to that much more main memory stays free.
- Heap block sorting (`PSVita.Utility.EnableHeapBlockSorting`; `-rub-heap-sort off`): the low-level allocator reuses free blocks best-first. Without it, crow-country lost 2-3 MB of main memory to fragmentation per area round trip; with it, a fight had 8 MB more free.
- Boehm grows its heap by a sixth at a time instead of a third (`-rub-gc-divisor`, default 6 on the PS Vita). At a 55 MB heap, that means steps of 9 MB, not 18.
- A low-memory collection (`MainMem.LowMemory`, called from `Gc.CheckCap`). `Gc.cs` holds the collector and lets up to 24 MB of garbage build up, a limit it sized for "160-190 MB free". Now, when less than 10 MB of main memory is free (`-rub-gc-low <MB>`; 0 turns it off) and at least 1 MB is garbage, it collects, at most once every 5 s. That is a 0.15-0.4 s stop instead of the heap taking the last of main memory.
- UniTask's recursion (code switch `RUB_TRIM_UNITASK`, PS Vita default 1; `rewriter/MainMem.cs`). `UniTask<T>.SuppressCancellationThrow` returns `UniTask<(bool, T)>`, and IL2CPP writes every method of every generic instance it meets. Each `UniTask<T>` therefore brought `UniTask<(bool, (bool, ... T))>` seven levels deep, each level with its own awaiters and Task, ValueTask and TaskFactory instances. Only UniTask's own generic `Timeout<T>` and `TimeoutWithoutException<T>` call it, and nothing calls those (no game or plugin assembly names them), so the pass removes all three. IL2CPP's C++ conversion of the 04:26 build's assemblies, without compiling, went from 802 to 634 MB in all, and the generic function bodies from 213 to 137 MB. Compiled, the code module should be roughly 7-10 MB smaller; the next build's module size will give the real figure.
- Readable textures (`tools/downgrade/mainmem_rules.py`, `readable_overlay`, run after `font_overlay`). The game reads pixels on the CPU only for particle shapes: the shape modules' own textures, and the sprite textures that `Combustion_Debuff` (a burning character) and `ShapeTextureFollowSprite` hand to a shape when they are readable. Counting every sprite of every clip of the Animators above those renderers, 98 of the 156 can be read. The other 58 become non-readable: 2.3-3.8 MB in each fight and the hub (hub 2.4, Beast 2.4, Ghost 2.3, Nestling 2.5, PlagueRoot 3.3, Master 3.8). `work/mainmem/readers.py` lists each texture's readers. BeastLevel keeps 10.6 MB readable because the beast burns in Witch2Level. Dropping a texture's copy only in the levels where nothing burns it would take a run-time rule (`Texture2D.Apply(false, true)` at a level's start), which is not written yet.

Measuring with `-rub-memory <s> [types]` (`compat/MainMem.cs`):
- Every s seconds, and 5 s after each scene load, it logs a `RUB_MEM` line: Unity's allocator totals, free LPDDR, CDRAM and PHYSCONT, the GC heap's size and free part, and FMOD's loaded clips (`fmodClips`, `fmodClipMB`, `fmodLive`).
- With `types`, it also logs `RUB_MEMTYPES` (count and size per type, with the readable textures' and in-memory clips' share), `RUB_MEMTOP` (the largest textures, readable textures, meshes and clips) and `RUB_MEMOBJ` (behaviours by class).
- `-rub-memory-watch [ms]` samples memory on its own thread, through a load's long frames, so the last lines before an out-of-memory crash show which pool ran out.
- At startup on the PS Vita, a `RUB_MEM settings` line shows what MainMem set.

Next steps, depending on what the console shows:
- The run-time readable release described above.
- Unloading FMOD clips that no live instance has used for a while. Now a clip unloads only after a scene unload.
- Storing as mono the stereo clips whose two channels are the same, and the stereo clips of 3D events.
- IL2CPP's GC handle table, which doubles to 512 KB at 65,536 handles. crow-country crashed there in a 30,000-object area; the hub has 19,000 GameObjects and 15,600 behaviours.

### The console after round 1 (build of 07:02)

`-rub-memory 10 types -rub-memory-watch 500` (work/scratch/run63-68; HANDOFF 07:14, 07:35). The pool took all 26 MB of PHYSCONT, the code module is 85.5 MB on disk against 102.6 (-17.1 MB), and no `RUB_GC low` line appeared.

| Scene | free LPDDR, 04:26 | free LPDDR, 07:02 | lowest during the load | allocMB / reservedMB | GC heap used / size |
| --- | --- | --- | --- | --- | --- |
| GhostLevel | 15-16 | 60-61 | 57 | 100.5 / 121.1 | 45.4 / 54.0 |
| MasterLevel | 132 ms | the GPU (173 ms at 166 MHz, main thread 15 %) | the 103 ms in ParticleSystemBeginUpdateAll is the main thread waiting; 9.5 screens of cover, so one dear pixel shader: the full-screen `Shader Graphs/WaterCaustic` (`-rub-caustics off`) |
| NamelessChurch (hub) | 0 | 45-54 | 41 | 104.4 / 126.6 | 53.1 / 54.0 |
| BeastLevel | 11 | 55 | | 103.7 / 124.0 | |
| NestlingLevel | 27 | 69 | | 90.6 / 110.4 | |
| PlagueRootLevel | crashed loading | 11-13 (loads in 57 s) | **4** | 135.9 / 162.8 | 49.7 / 54.0 |

PlagueRoot loads now, but only just: its load took the console from 74 MB free (SceneTransition) to 4, and Unity allocates 35 MB more there than in the other fights. That is its scene objects.
With `-rub-phycont-heap off -rub-heap-sort off` the hub had 16 MB free, and its load took 25.1 s instead of 51.7 s. Either the pool or the heap sorting doubles the load time. Which one is a console run with one of them off (CONSOLE REQUEST, HANDOFF mainmem 2).

### Scene objects (mainmem round 2)

What an object costs. Unity 2018.2's own sizes (`Profiler.GetRuntimeMemorySizeLong`, `-rub-memory types`) come only from a development player, so they were measured on Windows (memperf's Mono Player2, work/mainmem/win, PlagueRootLevel loaded with the core prefabs and pools). The console's release player reports 0 for them.
Per object, 64-bit Windows: GameObject 208 B; Transform about 360 B (RectTransform 280); MonoBehaviour 318 B native, plus its managed object; SpriteRenderer 1.34 KB; CanvasRenderer 340 B; Animator 1.4 KB; ParticleSystem 11.7 KB with its modules and curves, plus 1.5 KB for its ParticleSystemRenderer; Collider2D 300 B; Canvas 650 B.
In 2018.2 a particle system's particle buffers grow as it emits, so `maxParticles` costs nothing at load. The particle meshes are a few shared meshes (270 in PlagueRoot, 0.4 MB in all).
The console's numbers follow Windows': PlagueRoot minus GhostLevel is +35.4 MB allocated on the console and +32.4 on Windows, with the same object counts (52,286 and 52,403 GameObjects loaded).

Where they are. A fight's scene has 6,600-16,000 objects, the hub 64,000 and PlagueRootLevel 116,000. Besides those, every level loads its object pool. ObjectPooler instantiates each pool's `maximumCount` at the level's start (Resources/objectpools): GhostLevel's pool is 21,371 objects with 1,351 particle systems (more than its scene), GuardianLevel's 20,225, PlagueRoot's 15,601, WitchLevel's 14,916, the hub's 4,963. ApplicationCore, GamePlayCore and MenuCore add about 400 particle systems and 5,400 UI Images in every level.

`tools/downgrade/scene_rules.py` (project stage, after `font_overlay` and before `readable_overlay`; PS Vita only, project switch `RUB_SCENE_CUTS`, on by default, `off` keeps the scenes whole). An inactive GameObject R and everything under it is taken out of a scene only when nothing can ever activate R or read what is under it:
- No object outside the subtree references R or anything in it. That covers a script field, a UnityEvent's target (`SetActive` calls included), a timeline's scene binding or exposed reference, a particle system's sub-emitter or collider, a Cinemachine target. R's own entry in its parent's `m_Children` doesn't count.
- No Animator or legacy Animation above R has a clip with an `m_IsActive` binding on R itself. That counts its controller's clips, an override controller's, and every clip of the timelines whose director binds that Animator, matched by path and taking every same-named child. Clips that animate what is under R don't count, since nothing under an inactive R is drawn or runs.
- No behaviour that walks the hierarchy sits on R or an ancestor of R, or references one of them. `work/mainmem/walkers.py` lists every call in the game's assemblies that can reach inactive objects: `Transform.GetChild/Find`, a `foreach` over a Transform, `GetComponent(s)InChildren(true)`, scene-wide searches that include inactive objects. `scene_rules.SELF_WALKERS` walk only below themselves; `REF_WALKERS` also walk below what they reference. DummyPlayer and TutorialSystem stand for behaviour-tree nodes (GiveItemToDummyPlayer finds a child by name, TutorialFocus activates children by index). The scene-wide searches (PlagueRootDistortionScale, PlagueRootCausticDisable, PlagueRootPostProcessSwitch, GrabPassSharer, I2's Localize scan, FMOD's RuntimeManager) only change or collect what they find. `GetComponent(s)InChildren` without `includeInactive` doesn't reach inactive objects.
- No sibling of R numbers itself by its sibling index (TalismanFrame).
- The scene has no prefab instances (none of Rubinite's has).
The subtree's documents go, with R's entry in its parent's `m_Children`. Every scene comes out with no dangling local reference (`work/mainmem/win/check_cut.py`). The rule takes about 35 s of the project stage. The project log has one line: `Scene cuts: <n> objects in <k> scenes (...): <scene> <objects>-<cut>, ...`.

What goes. 198,952 objects in 50 scenes: 58,490 GameObjects, 40,278 behaviours, 21,635 sprite renderers, 13,588 RectTransforms, 10,850 CanvasRenderers and 2,073 particle systems.
- PlagueRootLevel: 115,945 to 40,414 objects. Its boss is a snake of PlagueRootBody segments of 869 objects each, and 126 sit in the scene. Each PlagueRootBodyManager uses the segments its `bodies` list names: PlagueRootBodyManager_1_1 lists 5 of the 21 under it. The rest are inactive copies nothing names, and the opening cutscene's copy of the boss has its own.
- NamelessChurch (hub): 63,978 to 45,193. Old inactive copies of Office, BedRoom and Corridor2 under Church (each is a scene of its own now), a duplicate `X_Day10_Master_Night (1)`, an unused lawn in Day 4's unlock cutscene, `[AbandonedThings]/Campfire_FourDaysLeft_CutScene Old`, a Sanctuary prototype.
- MirrorRoom 53,325 to 29,668, Garden 29,128 to 17,634, WitchLevel 23,470 to 14,932, MasterSceneCamp 8,876 to 3,527, Witch_FirstRunLevel 14,579 to 9,563, MasterLevel 12,574 to 8,764 (its `Test` object), QueenLevel 11,199 to 7,573, NestlingLevel 10,337 to 7,200, GhostLevel 6,585 to 5,515. The project log has every scene.
What stays, for example: each live segment's `Prototype` art. It is the game's cube mode (GameSetting.isCubeMode, an option in the settings), which `IsCubeModeChecker` turns on. Also the opening cutscene, which the level's process activates, and the hub's days. Each day's content is inactive until `[AllDayCheckers]` turns on the current one.

Measured on Windows: the same player with the same assemblies, with the uncut scenes (A) and the cut ones (B), `RUB_MEM` 5 s after the load, MB:

| Scene | allocated A | allocated B | reserved A | reserved B | scene file A | scene file B |
| --- | --- | --- | --- | --- | --- | --- |
| PlagueRootLevel | 232.3 | 172.0 (-60.3) | 319.3 | 245.6 (-73.7) | 22.0 | 7.0 |
| NamelessChurch | 165.5 | 153.3 (-12.2) | 237.5 | 221.7 (-15.8) | 10.0 | 7.4 |
| GhostLevel | 199.9 | 199.0 (-0.9) | 277.3 | 271.8 (-5.5) | | |

The hub's managed heap in use was 2.5 MB smaller too. Since the console allocated the same as Windows for PlagueRoot's extra objects, PlagueRoot should come out about 50 MB lower on the console (from 13 MB free to about 60, and well clear of the load's 4 MB low), and the hub about 10 MB lower. The fights change by 1-4 MB.
Windows checks (autoplayed, 150 s each, in PlagueRoot, Ghost, Beast, Nestling and the hub): the same exception count with the cut scenes as without, and the opening and walk-in cutscenes play.

Particle systems that never play: after the cut, no scene has a particle system that doesn't play on awake and that nothing references or plays through a parent (PlagueRoot has 18 that don't play on awake, all referenced). Colliders on decoration are few (630 CircleCollider2D in PlagueRoot, 265 of them in the cut subtrees). Animator layers: nothing to give at load, since a controller's playables are made on enable.

### Object pools

Every level's ObjectPool asset (`Resources/objectpools/<level>ObjectPool.asset`) lists prefabs and a `maximumCount` each, which `ObjectPooler.Init` instantiates when the level starts. When a pool runs dry, `SpawnFromPool` instantiates another and adds one to the asset's `maximumCount`. In the editor that count is saved, so the assets hold the most that a developer's play sessions ever needed: BloodDust ×177 in Ghost, Guardian, EyesTree and Witch, ×228 in Master; FireOnGround ×149 in Ghost; SlicedSpriteObject ×254 in PlagueRoot.
`-rub-pools` (compat/MainMem.cs PoolWatch) reads every pool's free count four times a second and logs `RUB_POOLS ... <prefab>=<start>/<lowest free>/<maximumCount now>` every 30 s and at a scene change. On Windows, autoplayed for 150 s (RubAutoPlay, which doesn't fight through a boss's phases), PlagueRoot used 6 of its 739 pooled objects, so autoplay can't size the pools. The counts have to come from real fights: the console or Vita3K with the pad, `-rub-pools`. A cap would be a project rule on the pool assets. A pool that runs dry still grows, so a cap moves instantiation into the fight (a hitch at first use) rather than breaking it.

### Code: Json.NET's converters and the linked plugins

The builder links the code (tools/builder/il2cpp.py: UnityLinker with the scripts as roots, then IL2CPP). The project's `Assets/link.xml` (`asset_rules.link_xml`) keeps every game and plugin assembly whole. Trials of that link and IL2CPP's C++ conversion, without compiling (`work/mainmem/linktrial.py <variant> [Assembly...] [Name.dll=path]`, private folders, 6 GB job limit):

| Variant | generated C++ | change |
| --- | --- | --- |
| builder's link, as now | 651.2 MB (generics 224.6) | |
| UniTask linked, not kept whole | 651.2 | 0: its tuple generics come from code it uses |
| Newtonsoft.Json, Steamworks, DiscordWebhook, Sirenix attributes, Mixpanel linked | 614.2 | -37.0 |
| the same, and Json.NET without its seven unused built-in converters | 561.2 | -90.0: System.Data -13.6 (all), System.Xml -16.4, Json.NET -7.8, generics -18.7, mscorlib -4.6, Steamworks -3.7, metadata tables -10 |
| the same, and UniTask without WhenAll/WhenAny over 2-15 tasks and its tuple awaiters | **516.8** | **-134.4** in all: generic function bodies 138.6 -> 105.8 MB; tuples of 3 or more 20.5 -> 1.3 |

Why: Json.NET's DefaultContractResolver tries ten built-in converters on every type it serializes. XmlNodeConverter, DataSetConverter, DataTableConverter, BinaryConverter, EntityKeyMemberConverter, ExpandoObjectConverter and DiscriminatedUnionConverter are for XmlNode/XObject, DataSet/DataTable, SQL binary, Entity Framework, ExpandoObject and F# unions. The game saves none of those: `JsonConvert.SerializeObject`/`DeserializeObject` of GameData, SettingData, FlagsBundle and the flags' Data, which are classes, lists, dictionaries, enums and strings. Yet through those converters the linker keeps all of System.Data and half of System.Xml. jilleJr's Json.NET for Unity also embeds a linker descriptor (`Newtonsoft.Json.xml`) that keeps every `Newtonsoft.Json.Converters.*Converter` whole.
The rewriter pass `TrimJsonConverters` (rewriter/MainMem.cs, code switch `RUB_TRIM_JSON`, PS Vita default 1) builds BuiltInConverters with the other three, in their order, and rewrites the descriptor to name the eight other converters instead of the wildcard. `asset_rules.PLATFORM_LINKED['vita']` leaves Json.NET and the four dead plugins to the linker, which already keeps whatever the scripts reach. `TrimUniTaskWhenAll` (rewriter/MainMem.cs, under `RUB_TRIM_UNITASK`) takes out UniTask's WhenAll over 2-15 tasks, WhenAny over 3-15, their 27 promise classes and the 28 tuple awaiters (`await (a, b, ...)`). IL2CPP 2018.2 wrote all of them over object, with every ValueTuple`8 nesting and those tuples' own Equals, GetHashCode, CompareTo and ToString, though no assembly names them: the rewritten ones and the game's Managed folder were scanned (work/mainmem/jsontrim/Ext2.cs). WhenAny over two tasks stays, because the non-generic Timeout awaits WhenAny<bool, bool>. The pass fails the rewrite if UniTask has other counts, or if anything left in it names what went.
The 17 MB the round-1 UniTask trim took off the module came from 168 MB of C++. By that rate these 134 MB should take about 7-8 MB off the module and some off global-metadata.dat; the compiled module will give the real figure.
On Windows (memperf/Player2 with the cut scenes and these assemblies, autoplayed 150 s in PlagueRoot, Ghost, Beast, Nestling and the hub) the saves are written as before, with no new exception.

## Locks and GetComponent

The console's Update scripts take 12.8 ms in GhostLevel. RUB_BENCH (04:26 build) gives the prices: an uncontended `lock` costs 50 us there (30 ns on Windows), `GetComponent<T>` 13.5 us, a Stopwatch read 0.8 us, `transform.position` 0.38 us, `==null` on a UnityEngine.Object 0.31 us, and Unity's call into an empty Update 2.4-4.2 us.

### Why a lock costs 50 us

This comes from the disassembly of the code module and of `PSP2Player/Media/Modules/pthread.suprx` (work/cpu: calls.py, direct.py, graph.py over psp2bin listings).

- Unity's PS Vita pthread layer is slow.
  - `pthread_self()` calls `sceKernelGetThreadId` and `sceKernelGetThreadInfo` (a 0x80-byte copy) and parses the thread id out of the thread's name.
  - `pthread_mutex_lock` waits on a kernel semaphore.
  - `pthread_mutex_unlock` calls `pthread_self`, signals the semaphore and may change the thread's priority twice.
  - The rwlock calls wait on and signal a semaphore.
- libil2cpp 2018.2's `Monitor::TryEnter` and `Monitor::Exit` each read `os::Thread::CurrentThreadId()`, which is `pthread_self`. Exit deflates the monitor of every uncontended lock. It also resets an `os::Event` (a pthread mutex lock and unlock) even when no thread waits. That comes to about nine kernel calls per lock.
- `typeof(T)`, and with it every generic `GetComponent<T>()`, goes through `Reflection::GetTypeObject`. That takes `s_ReflectionICallsLock`, a pthread rwlock.

libil2cpp is not linked from the plugin's prebuilt `libil2cpp_r.a`. il2cpp.exe compiles the editor's libil2cpp sources into the module (`work/builder/il2cpp/cache/libil2cpp`, 412 objects), and the link map has no member of that archive. So no override object or link-order trick is needed: the runtime can be patched at its source, as `RubNullReference` already is.

### Counts per frame

The counts come from an instrumented Windows player (work/cpu):

- CpuCount.cs instruments a scratch copy of the Windows Mono player's assemblies (work/cpu/Player: memperf's Player2 with the current rewriter's PS Vita assemblies).
- It puts a counter before every call to `Monitor.Enter/TryEnter`, to `typeof`, and to engine, reflection, LINQ and string-formatting methods, in every assembly, mscorlib included. Counts are kept per site and per thread (main or other).
- RubCpuReport writes the counts every 120 frames.
- Each run autoplays the scene (RubAutoPlay) at 60 fps with the PS Vita's flag defaults (`run.sh`). `analyze.py` skips the first 20 s after the scene loads.

Call counts don't depend on the platform. The estimated console cost uses RUB_BENCH's prices, with typeof guessed at 6 us.

| Per frame (est. console ms) | GhostLevel | BeastLevel | NestlingLevel | Hub (NamelessChurch) |
| --- | --- | --- | --- | --- |
| locks, all | 153 (7.7) | 177 (8.8) | 172 (8.6) | 225 (11.2) |
| of them SingletonPrefab<T>.Instance | 149 (7.5) | 172 (8.6) | 168 (8.4) | 218 (10.9) |
| InControl SingletonMonoBehavior.IsNotTheSingleton | 2 | 2 | 2 | 2 |
| UnitySynchronizationContext.Exec + BeforeRenderHelper.Invoke | 2 | 2 | 2 | 2 (+ FMOD StringHelper 2) |
| GetComponent* | 8 (0.06) | 61 (0.8) | 61 (0.8) | 13 (0.1) |
| of them UGUI LayoutRebuilder (26 ReapplyDrivenProperties) | 0 | 52 | 52 | 3 |
| typeof | 11 | 64 | 64 | 17 |
| FindObjectOfType, Camera.main | 0, 1 (cached) | 0, 1 | 0, 1 | 0, 1 |
| engine calls, all | 2318 (0.8) | 5866 (2.1) | 3273 (1.2) | 3933 (1.4) |

- No BCL lock runs per frame, and no lock is taken off the main thread in a fight. UniTask's idle runners are already skipped.
- Nearly every lock is PugTool's `SingletonPrefab<ApplicationCore>.Instance`, which runs `lock (_lock)` on every access, even when the instance exists. `GamePlayCore.Instance` (45-74 calls a frame) and `MenuCore.Instance` (23, which reads it twice) go through it, and so do the player's actions, SortOrderSetter and the conditions.
- GetComponent is small: 8 calls a frame in GhostLevel. In Beast and Nestling, layout drivers re-mark 26 RectTransforms a frame (ReapplyDrivenProperties → MarkLayoutForRebuild, two GetComponents(typeof) each), about 1 ms.

RUB_PROF on the console (HANDOFF 06:06) shows a cost the counts can't price: InControl's 4 `UnityInputDevice.Update` take 2.6 ms. The PS Vita lists 4 joysticks, "PS Vita" and three with no name. InControl makes each one an unknown controller that reads 20 buttons with `Input.GetKey(string)` and 20 axes with `Input.GetAxisRaw(string)` every frame, 160 calls by name.

### What changed

| Change | Where | Flag (PS Vita default) | Estimated console saving |
| --- | --- | --- | --- |
| Singleton locks skipped on the main thread | rewriter/Locks.cs ElideMainThreadLocks, compat/Locks.cs | `-rub-locks elide\|game` | Ghost 7.5 ms, Beast 8.6, Nestling 8.4, hub 10.9 |
| No device for nameless joystick slots; buttons read by KeyCode | rewriter/Locks.cs CheaperJoysticks, compat/Locks.cs InputCosts | `-rub-empty-pads skip\|poll`, `-rub-pad-keycodes on\|off` | ~2 ms (3 of the 4 devices) in every scene |
| libil2cpp: thread id cached per thread; no event reset on an uncontended Exit; the PS Vita's ReaderWriterLock on a FastMutex (sceKernelLwMutex) | tools/builder/il2cpp_locks.py, 3 delimited lines in il2cpp.py | code-module build switch `RUB_FAST_LOCKS=1` (off by default) | every remaining lock (~4 a frame, plus engine-internal ones) and every typeof; measure with `-rub-bench` (lock, lockNested, typeof) |

How ElideMainThreadLocks works:

- It changes only methods whose lock statements contain nothing but Unity calls (FindObjectOfType, Instantiate, GetInstanceID). Unity calls only work on the main thread anyway.
- In those methods, `Monitor.Enter(obj, ref taken)` becomes `Locks.Enter`.
- On the thread that ran Diag.Install, `Locks.Enter` returns without locking and leaves `taken` false, so the lock statement's finally doesn't Exit. On any other thread it locks as before.
- The pass fails the rewrite if a listed method has a lock of another form or count.

On Windows (work/cpu, 4 scenes, 150 s each, autoplayed), main-thread locks drop from 153-225 a frame to 2-4, with no new exception.

The libil2cpp patches compile with psp2snc the way the plugin compiles libil2cpp (work/cpu/proto.py). Without the define, the three objects are identical to the originals, instruction for instruction. With it, the disassembly shows:

- `pthread_self` only on a thread's first call;
- `Exit` without `Event::Reset` on the uncontended path;
- `LockShared` calling `FastMutex::Lock`.

With the FastMutex, Reflection's readers run one at a time instead of together. They are short cache lookups.

`-rub-bench` now also logs these, in ns per call (compat/FrameCosts.cs): `lockNested`, `lockElided`, `typeof`, `Thread.CurrentThread`, `GetComponent(Type)`, `GetComponentInChildren<Camera>`, `gameObject`, `Input.GetKey(string)`, `Input.GetAxisRaw(string)`, `Camera.main` and `FindObjectOfType<Camera>`.

### Left for later

- UGUI's 26 re-marked layouts a frame in Beast and Nestling, about 1 ms. Next step: find the drivers, likely a LayoutGroup or ContentSizeFitter under an animated HP bar or icon.
- `SingletonPrefab<ApplicationCore>.Instance` still makes ~150-220 calls a frame, each a `==null` and two static reads: about 0.06 ms at 0.31 us.
- Engine calls, not locks: the 12 HighSpeedTrigger (1.7 ms) and 12 BeastThrowRock (1.0 ms) in Beast, and Nestling's 90 ColliderTrigger (5.3 ms; each does one `OverlapCollider` and a Dictionary lookup).

## Rendering

What `PostLateUpdate.FinishFrameRendering` is on the console, what each fight draws, and what the build draws less of (render agent, 2026-11-21).

### What FinishFrameRendering is

Unity 2018.2's PS Vita player renders with a thread of its own: the core dumps' thread lists (`vita.py crashes`) have `UnityGfxDeviceWorker` beside `Unity_main_thread`.
The main thread culls each camera's renderers, sorts them and writes the frame as a command stream; the render thread plays it to the GPU.
So the main thread's FinishFrameRendering is its own work per camera and renderer, plus any wait: for the render thread when that falls a frame behind, and for the GPU or vsync through it.

Huntdown's and Butcher's measurements on the same console price the main thread's part: about 20 us per renderer a camera draws, whatever its material; about 16 us more where the texture or material changes from the renderer before in drawing order; about 0.7 ms per camera that draws nothing.
Dynamic batching changed nothing in Butcher's frame: only drawing fewer renderers lowers it.

The census (`-rub-render-census`, below) counts what each camera draws in a fight.
On Windows, in the same fights (work/cpu/Player rendering on the hidden desktop, autoplayed), it matches the console's own count of visible renderers: NestlingLevel's 365 + 135 against the console's 503.

| Scene, boss on screen, player idle (no input) | Cameras on | Main camera: drawn, changes | LightMaskCamera: drawn, changes | Console FinishFrameRendering, ms (build of 04:26 / 07:02) |
| --- | --- | --- | --- | --- |
| GhostLevel | 4 (light mask, main, AmplifyColor_Dark, UI) | 12, 5 | 2, 1 | 5.2 / 6.0 |
| BeastLevel | 4 | 196, 138 (94 materials: the grass) | 32, 7 | 14.0 / 13.4 |
| NestlingLevel | 4 | 365, 53 | 135, 19 | 19.5 / 31.7 |
| NamelessChurch, at the spawn | 4 | 60, 31 | 20, 9 | 7.0 / 7.3 |

GhostLevel draws almost nothing, so its 5-6 ms are the cameras (4 x 0.7), AmplifyColor_Dark's copy of the frame and LUT pass, the UI canvases and the render thread's hand-off.
In BeastLevel and NestlingLevel the renderers dominate.
NestlingLevel's FinishFrameRendering grew from 19.5 to 31.7 ms when its scripts got 10 ms cheaper, and its frame stayed at 53 ms: there the main thread waits for the render thread or the GPU.
Its screen coverage (Diag's `cover=`, RUB_COVER) is 17 screens' worth of rectangles: the candle glows 4.1 screens at full size, the light masks about 8.5 at LightingMap's quarter size, the lava's 2DxFX Liquid one full screen, two foreground layers.
A run at `-rub-gpu-mhz 166` says whether that fill is the limit (console request in the log, 07:34).

### What each fight's renderers are

NestlingLevel's 211 candles are three sprites each, all static: the flame (`Shader Graphs/Fire`, one material for all 211), a glow (`512light_fade_circle`, Sprites-Default, alpha 0.27) and a light mask in LightingMap; with its 90 skeletons, 740 of the level's 891 sprites never change.
BeastLevel's 176 grass sprites (2DxFX GrassFX) each have a material of their own, all with the same values: `_2dxFX_GrassFXManager` sets each material's wind from one clock, and Heat and Alpha from the grass's component, which take three sets of values.
Each grass sprite has a SortOrderSetter (its order from its height), so it sorts among the actors and can't be merged.
Its other blockers: 57 BrokenExplosion grass and trunks, 32 BlendModeEffect lights.

`tools/assess/render_survey.py` reads the same from the scenes as saved (per camera: renderers in the mask, in the saved view, material and texture changes, BlendModeEffect, _2dxFX, AllIn1, alpha 0, duplicates, and the light masks by material); it writes `work/render-survey/`.
Sprites with nothing on them or above them that animates, scripts or re-sorts them, by level: NestlingLevel 740 (8 meshes), the hub 68 (13), BeastLevel 50 (6), GuardianLevel 29, PlagueRootLevel 28, EyesTreeLevel 22.
The scenes have almost no invisible renderers to drop: one or two alpha-0 sprites on screen per fight and no duplicates.

The Director steps (`PreLateUpdate.DirectorUpdateAnimationBegin` and `End`) are the Animators, not the timelines: every fight's PlayableDirectors have wrap mode None and stop at their end.
NestlingLevel runs 39 Animators, 30 of them `NestlingLava` (4.8 ms); BeastLevel 10 (2.3 ms), among them BossUI and PlayerUI.

UGUI's 26 re-marked layouts a frame in every boss fight (cpu's count) are BossUI's: its Animator animates 13 of its parts (`Dec_Frame_L/R`, `PhaseLines`, `Value_L/R_FillAngle`, `Middle_CrystalShape`) in both its Normal and Pause bars, and each write makes the engine reapply the part's driven properties, which UGUI answers with two GetComponent calls to find no layout component.

### What changed

All in `compat/Render.cs` (RubCompat; its MonoBehaviours need a full data build, before which it logs that it is off).
Each was checked on Windows against the same run without it: the screenshots match but for the autoplayed actors and the lava's frame (work/render/runs/*-compare*.png).

| Change | Flag (PS Vita default) | Effect measured on Windows | Estimated console saving |
| --- | --- | --- | --- |
| Static sprites drawn as one mesh per layer, sorting layer, order, material and texture, a second after the scene loads; a few checked each frame (on, active, moved, sprite, colour, order, material: all every 8 frames), a group put back as sprites on any change | `-rub-static-sprites on\|off`, `-rub-static-check <frames>` | NestlingLevel: 740 sprites in 8 meshes; main camera 365 -> 95 renderers, LightMaskCamera 135 -> 42 | NestlingLevel ~7 ms of the main thread (363 renderers), less the checks (~0.25 ms), and as much of the render thread's work |
| Grass sprites with the same Heat and Alpha share one material; the grass manager is rebuilt to set 3 instead of 176 | `-rub-grass-share on\|off` | BeastLevel: material/texture changes on the main camera 138 -> 54 | BeastLevel 1.5-2 ms (84 changes, 692 SetFloat calls a frame) |
| AmplifyColor_Dark's camera off; its AmplifyColorEffect runs as the main camera's last image effect, the same LUT pass; back to the camera if it throws | `-rub-dark-fold on\|off` | GhostLevel: the picture identical | every level ~0.7-1 ms (a camera, and a copy of the frame on the GPU) |
| UGUI's answer to a reapplied RectTransform (does it or its parent have a layout component) kept 5 s per RectTransform | `-rub-layout-filter on\|off` | 26 reapplies a frame, no layout GetComponent left | boss fights ~0.7 ms (52 GetComponent at 13.5 us) |
| The named Animators updated by hand at half the frame rate, half of them each frame (an experiment) | `-rub-animator-half off\|<names>`, e.g. `NestlingLava` | NestlingLevel's 30 lava Animators; the lava animates as before | NestlingLevel ~1-1.5 ms of the Director steps, if an Animator costs there what Beast's suggest |
| LightMaskCamera every nth frame while the main camera is still (memperf's) | `-rub-lightmask-every 1\|n` | | GhostLevel 0.43 ms measured at 2; NestlingLevel ~0.5-0.8 ms after the static meshes |

How the static meshes keep the picture: each sprite's mesh (`Sprite.vertices`, `uv`, `triangles`) goes in through its transform, flipped as the renderer flips it, in back-to-front order, its colour in the vertex colours; the mesh renderer gets the sprite's material, sorting layer and order, and a property block with the sprite's texture, `_RendererColor` white and `_Flip` (1, 1), which a SpriteRenderer gives Unity's sprite shaders.
A sprite whose colour isn't white is merged only under a `Sprites/` shader, since other shaders may not read the colour the same way.
The Fire graph reads the vertex colour, the UVs, the screen position and the time, all of which the mesh keeps.
Not merged: sprites with an Animator, Animation, Rigidbody2D, SortingGroup, particle system or any script on them or above them but SetAllChildsCullSR (an editor helper) and CullSpriteRenddereByCamera (off on the PS Vita); sliced or tiled sprites; sprites inside a mask; groups of fewer than 3.

### The census

`-rub-render-census <s>` (off unless given) logs every s seconds:

- `RUB_RENDER_TIME`: each camera's main-thread time a frame, from `Camera.onPreCull` to `onPreRender` (culling), to `onPostRender` (drawing), and to the next camera or the frame's end (image effects and what follows).
- `RUB_RENDER_CAM`: per enabled camera, the renderers in its culling mask and view (`drawn`), the material or texture changes in Unity's order for sprites (sorting layer, order, back to front; `breaks`), those back to a texture already drawn in the same sorting layer (`revisits`: what sorting could join), distinct materials and textures, renderers with a property block (every SpriteRenderer has one), material instances, alpha-0 sprites, BlendModeEffect and _2dxFX users.
- `RUB_RENDER_TOP`: the most drawn names, shaders and changes per camera.
- `RUB_ANIMATORS`: the Animators that run, by controller, and those with no visible renderer.
- `RUB_LAYOUT`: the RectTransforms reapplied a frame, with the layout components on them and their parents.

The census scans every renderer in the frame it runs in; its frame isn't timed.

### Left for later

- NestlingLevel's fill, if `-rub-gpu-mhz 166` slows it: the 211 candle glows are static and cover 4 screens at full size; drawn once into a texture at load and shown as one quad, they would cover one. The same for the static light masks in LightingMap.
- BeastLevel's grass stays 176 renderers (its SortOrderSetter sorts each among the actors); its sorting orders could be bucketed so that neighbours merge, at the cost of the actors' depth among the grass.
- BossUI's Animator writes its parts every frame in every boss fight: the engine's side of the reapply and the canvas rebuild stay.
- (Done by perf3: `-rub-lightmask-every` is 2 on the PS Vita.)

## Round 3: the fights' frame (perf3)

Console numbers on the 10:24 build (rubinite-critical's batch7/batch8, 2026-11-21). ALL IDLE, NO INPUT: the player stands while the boss fights her, so these are lower bounds for a real fight (hit effects, more particles and enemy scripts, camera shake); the next numbers come from `-rub-autoplay` (rubinite-autoplay's fight bot) with p95/p99.
With no input the player dies about 40 s into each fight, and the game-over screen runs 37-44 ms: count only the window between the boss's appear cutscene (`End cutscene : <Boss>AppearCutscene`, Nestling's `PlayerEnterCutscene`) and `GameOver/AllGameObject/EffectCamera` in the log.

| Fight (idle, no input) | Frame | Bound by | Where |
|---|---|---|---|
| BeastLevel | 28.0 ms | the main thread (92 % busy; GPU at 166 MHz 27.6 ms, no vsync 27.5 ms) | FinishFrameRendering 12.1 (LightMaskCamera ~3.5: `-rub-lightmask-every 2` gives 24.5 ms; main camera 3.9; the frame's end after the UI camera ~6), Update 5.0, LateUpdate 2.3, Director 2.5, UpdateRectTransform 1.3 |
| EyesTreeLevel | 46-48 ms | the GPU (FinishFrameRendering 20.2 -> 29.2 ms at 166 MHz, main thread 60 %) | FinishFrameRendering 16 (UI camera's end ~6, main camera draw 4.4-4.9), Update 8, LateUpdate 4-5, Director 6, Physics2D 2-4 |
| NestlingLevel, before the fight | ~50 ms | the GPU (1.28x at 166 MHz) | 211 candle flames on `Shader Graphs/Fire`; LightMaskCamera's 'cull' 25 ms is the first camera waiting on the GPU |
| NestlingLevel, fight | 280-425 ms | the GPU: CPU idle, render thread 2 % (run112) | a burning character: Combustion_Debuff puts `Shader Graphs/Fire` on its particles and on a full-screen overlay (screenFX_SP, FireScreen_*), drawn by the main camera and LightMaskCamera |
| NamelessChurch (hub) | 21.5 ms | the main thread (90 %; GPU at 166 MHz the same) | FinishFrameRendering 6.8, Update 4.7, LateUpdate 2.6, RectTransform 1.2, Director 1.6, canvases 1.1 |

`Shader Graphs/Fire` is the PC's flame: three octaves of integer-hash noise per pixel, about 200 instructions.
The game's Switch build swapped the ground flames to its twin `Shader Graphs/Fire_BakedNoise` (one lookup in FireNoise_Baked; FireBakedNoiseRenderers, compiled out of the PC build) but never the burning debuff's.

### Flags (compat/Perf3.cs, rewriter/Perf3.cs)

| Flag | What | PS Vita default |
|---|---|---|
| `-rub-fire baked\|game` | every renderer with a `Shader Graphs/Fire` material gets a baked twin (its values, the template's noise texture) at scene loads and 2 s later, and so do Combustion_Debuff's six fire materials (fields and renderers) and the DontDestroyOnLoad scene. Console (15:08 build, idle, run122 vs run123): NestlingLevel before the fight 46.4 -> 38.6 ms (p95 51 -> 43), the burning fight 252 -> 51.7 ms (p95 290 -> 55) | baked |
| `-rub-grass-merge on\|off` | runs of static 2DxFX grass sprites as one mesh each (Beast's main camera 172 -> 130 renderers on Windows, same picture) | off until measured |
| `-rub-caustics off\|game` | `Shader Graphs/WaterCaustic` renderers off, 2 s and 6 s after a load: the game's Switch build hid them too (PlagueRootCausticDisable). MasterLevel's caustic covers the screen; MasterLevel idle is GPU-bound (132 ms, 173 at 166 MHz, CPU 15 % busy); on Vita3K off takes it 88 -> 19 ms with the same picture; console 132 -> 22.1 ms (run139) | off |
| `-rub-blend-check-every n` | BlendModeEffect's transparency check every nth frame, staggered (0.43 ms a frame in Beast) | 4 |
| `-rub-max-step <s>` (experiment) | Time.maximumDeltaTime: fewer physics steps in a slow frame; game time slows below 1/s fps | off |
| `-rub-hide <regex>` (probe) | turns off renderers and root canvases whose key matches, 2 s/5 s after a load, then every 10 s, DontDestroyOnLoad's too; keys `Name@SortingLayer/Shader`, `Canvas:Name@RenderMode` | |
| `-rub-combustion nosub\|rect\|noshape\|off` (probe) | the burning particle without sub-emitters, on a rectangle, without shape, or never on | |
| `-rub-particles <s>`, `-rub-canvases <s>` (probes) | particle systems by count, each Combustion_Debuff's state; root canvases that draw | |

### Console results (batch9, 2026-11-21, perf3's module on the 15:08 data, idle, no input)

Fight windows only (between the boss's appear cutscene and the game over). Runs: work/scratch/run122-run133.

| Run | Fight frame | Note |
|---|---|---|
| Nestling N1, defaults | before 46.4 ms (p95 51); burning 251-259 ms (p95 290) | lightmask every 2 already |
| N2 `-rub-fire baked` | before 38.6 (p95 43); burning 51.7-52.8 (p95 54-57) | now the PS Vita default |
| N2 at 166 MHz | before 49.4; burning 66.8 | still GPU-bound (x1.28) |
| N3 `-rub-hide CombustionScreenFX` (game fire) | burning 70 ms | the full-screen burn overlay was ~180 ms of the 252 |
| N4 `-rub-combustion off` | burning 250 ms | the fire particles cost nothing |
| Beast B1, defaults | 24.6-25.9 ms (p95 29-31); FinishFrameRendering 9.6 (UICamera 'after' 3.8, main 3.3, light mask ~1.0) | was 28.0 with the light mask every frame |
| B3 `-rub-grass-merge on` | 24.9 ms; visible 161 -> 95, main camera draw 2.33 -> 2.0 | ~0.3 ms, in the noise: stays off |
| B4 `-rub-animator-cull on` | 24.2-24.7 ms | no gain |
| B5 `-rub-blend-check-every 1` | 24.4-25.3 ms | the throttle's 4 is no measurable gain either |
| Master run139, `-rub-caustics off` (now the PS Vita default) | 22.1 ms (p95 23.2) | was 132 ms (run119/120); idle opening |
| EyesTree E1, defaults | 40.2 ms (p95 53) | the fight window is 15 s before the game over: noisy |
| E2 grass merge + animator cull | 43-45 ms | no gain |

### Fight load (autoplay, 2026-11-21 18:3x)

rubinite-autoplay's bot (`-rub-autoplay -rub-god`) on a module with the defaults above (fire baked, caustics off, light mask every 2); runs work/scratch/run-ap1..4, last 15 s of each fight.

| Fight | Frame (p95) | Biggest steps (ms) |
|---|---|---|
| GhostLevel | 39.0 (52), RUB_FRAMES fight | FinishFrameRendering 8.5, Update 6.0, Physics2D 3.5, Director 4.3, LateUpdate 2.2, renderers 1.5, canvases 1.4 |
| BeastLevel | 32.5 (42-46) | FinishFrameRendering 9.1, Update 5.2, Physics2D 3.4, canvases 2.5, LateUpdate 2.5, Director 2.7 |
| NestlingLevel | 43-50 (57-70) | Physics2D 4.7-11.8, Update 10.5, FinishFrameRendering 7.7, Director 6.8, LateUpdate 2.7, canvases 2.5 |
| EyesTreeLevel | 52-59 (65-86) | FinishFrameRendering 15.6, Update 10.4, Physics2D 5.1, Director 7.8, LateUpdate 4.0, canvases 2.2 |

The fight adds 2D physics (idle 0.5-0.7 ms), doubles Update in Nestling and EyesTree, and adds canvas rebuilds (HP bars, combo). Physics feeds on itself: the levels set fixedDeltaTime 0.016 and the project's Maximum Allowed Timestep is 0.333, so a 45 ms frame runs about 3 steps. Being measured: `-rub-physics-mt on` (render's), `-rub-max-step 0.034` (Perf3: at most 2 steps a frame), GPU at 166 MHz in the fight, the overlay canvases, RUB_PROF under load.

### Findings that aren't flags

- render's `-rub-grass-share` never ran on the console: Render.cs looked the grass type up in Assembly-CSharp-firstpass, which on the PS Vita is Recovered.Firstpass. Fixed 10:12 (Beast's Update 5.9 -> 5.2 ms on the console).
- Nestling's burning system is small: 8 particles; its 3 birth sub-emitters' objects are off in the prefab (0 particles); it is the level's only playing particle system. The Windows player never burns (autoplay), so the collapse never showed there; Vita3K doesn't model the GPU's cost, so it shows only a mild slowdown.

## Round 4: the fights' frame under fight load (perf4)

All numbers here come from fights the bot plays (`-rub-autoplay -rub-god`), unless marked otherwise.
The baseline is the console's fight table on the build of 18:15 (docs/status.md, 'Fight load (console)'), to be re-measured on the 19:49 build with root motion.

### Where a fight's frame goes (console, 18:15 build, the late fight's `-rub-phases`, ms a frame)

| Step | Ghost | Beast | Nestling | EyesTree | PlagueRoot | Hub (walking) |
| --- | --- | --- | --- | --- | --- | --- |
| total | 38.1 | 34.4 | 36.0 | 55.1 | 72.0 | 31.5 |
| FinishFrameRendering | 9.3 | 9.6 | 7.9 | 15.7 | 16.2 | 8.4 |
| Update scripts | 7.8 | 5.4 | 7.0 | 9.6 | 12.1 | 6.0 |
| Physics2DFixedUpdate | 2.4 | 2.7 | 3.7 | 6.6 | 16.0 | 3.2 |
| Director animation (Begin + End) | 4.7 | 3.4 | 6.0 | 7.8 | 7.7 | 1.6 |
| LateUpdate scripts | 2.4 | 2.6 | 2.7 | 3.3 | 3.0 | 2.6 |
| PlayerUpdateCanvases | 3.1 | 3.4 | 2.1 | 2.5 | 2.5 | 2.1 |
| UpdateAllRenderers + RectTransform | 2.7 | 2.3 | 2.2 | 2.8 | 3.6 | 2.4 |

PlagueRoot's Physics2D isn't steady: it swings between 7 and 31 ms a frame with the boss's cycle, while FixedUpdate scripts run about 4 times a frame (1.2 ms).

### The physics world is small; the step count is what costs

On Windows (`-rub-physics-report`, PlagueRoot under the bot) the fight has 1 dynamic body (the player), 21-27 kinematic ones (PlagueRoot's segments, all interpolated), 14-60 active colliders (the segments' 22 circles and 21 boxes come and go as it dives), 20-97 trigger contacts and no solid ones.
The game's hit tests don't need contacts: `Collider2D.Overlap` with a layer mask (ColliderTrigger, BloodMist, GrabAttackCollider, InhalationArea, ApostleNode.Attack2), and Raycast, CircleCast and BoxCast with masks. Only six game scripts and OnColliderListener get trigger or collision messages, and nothing calls IsTouching or GetContacts.
So a step's cost on the console (2-7 ms in PlagueRoot) is per-step overhead, not contacts, and the levels' fixed step multiplies it: 0.016 s, so a 40-70 ms frame runs 2.5-4.4 steps, which makes the frame longer, and so on.
On the throttled Windows player the same spiral reaches 7 or more steps a frame.

### Flags (compat/Perf4.cs, rewriter/Perf4.cs, compat/FrameCosts.cs)

| Flag | What | PS Vita default |
| --- | --- | --- |
| `-rub-fixed-step game\|60\|<hz>\|auto` | TimeScaleManager's step (FrameCosts, rewriter RouteFixedStep). auto: the frame time's moving average (1/8 of each new frame), between 0.016 s and 1/30 s, so a slow fight runs about one step a frame and the game's time keeps pace; at 60 fps it is the game's 0.016 s; the project's 0.333 s maximum delta stays (timing measured that `-rub-max-step 0.1` loses game time on frames over 100 ms) | auto (console: physics -2.8 to -3.4 ms, PlagueRoot -12.4, at 30 fps) |
| (rewriter ScaleStepCounters) | the windows the game counts in steps keep their game time at any step: DashAction's perfectDashFrameCount, AimingAction's exit and enter counts, BeastThrowRock's hitPlayerFrame, GrabProjectile's checkingFrame, HighSpeedTrigger's and PerfectDodgeAction's frame counters (`+1` becomes `+FrameCosts.StepTicks()`, the step in 0.016 s units with the fraction carried over), and the 4-step WaitForFixedUpdate loops in PlayerCore.CheckHurtPerfectDodgeTime and GrabAttackCollider. 1 at the game's step: no change unless the step changes | always (no effect at the game's step) |
| `-rub-physics-prune on\|off` | the layer collision matrix cut to the pairs anything uses: solid against a dynamic (or full-kinematic) solid, or a side with a trigger/collision message receiver or an effector; looked at over every collider in memory 1 s and 4 s after a load, then every 10 s; a pair once needed is put back | off, until measured |
| `-rub-physics-interp off\|game` | no Rigidbody2D interpolates (PreUpdate.Physics2DUpdate 0.6-1.4 ms in the fights); with the auto step a body moves about once a frame anyway | game, until measured |
| `-rub-physics-iter v,p` | Physics2D velocity and position iterations (the game's 8,3) | game |
| `-rub-physics-mt-jobs n` | with `-rub-physics-mt on`: the job options' per-job counts, so a small world reaches both workers | game |
| `-rub-ui-split on\|off`, `-rub-ui-split-share <pct>` | each UGUI graphic dirty on more than pct (30) percent of the frames of a 3 s window gets a nested Canvas (one draw call more), so its rebuild doesn't rebuild its root canvas's batch | off, until measured |
| `-rub-physics-report <s>` (probe) | steps per frame, bodies, colliders, contacts by layer pair and object, colliders rebuilt in a frame (static ones that moved, a body's that moved against it) | |
| `-rub-ui-dirty <s>` (probe) | UGUI's graphic and layout rebuild queues each frame, by root canvas and element (`(anim)`: under an enabled Animator) | |
| `-rub-animators <s>` (probe) | enabled Animators (visible, culling and update modes, by controller) and playing PlayableDirectors | |

### What the UI rebuilds in a fight (Windows, `-rub-ui-dirty`, Beast under the bot)

BossUI's damage trail (`Value_Mask/Value_After`) is dirty on 31-60 % of the frames, its animated frame pieces (`Dec_Frame_L/R`) on 21-39 %, its HP value on 13-25 %; eight bars on the root canvas `Canvas` on 59-65 %; PlayerUI's trail on 12 %.
Every one of them sits under an enabled Animator, and a dirty graphic makes its whole root canvas rebuild its batch.
In the cutscene before the fight nothing is dirty.

### Console results so far (19:49 build, bot fighting)

The 19:49 build (root motion on) is the new baseline (rubinite-critical (5), work/crit5/c5-ap*.log, `RUB_FRAMES fight`):

| Fight | fps | ms | p95 | p99 | worst | frames over 33 ms |
| --- | --- | --- | --- | --- | --- | --- |
| BeastLevel | 27.4 | 36.5 | 47.2 | 68 | 911 | 28.5 % |
| NestlingLevel | 21.4 | 46.8 | 60.7 | 92 | 3124 | 59.8 % |
| EyesTreeLevel | 19.1 | 52.3 | 68.8 | 160 | 1620 | 97.3 % |
| PlagueRootLevel | 13.6 | 73.5 | 130 | 180 | 379 | 100 % |

On this build the bosses leave the arena (root motion carries them through the walls: emu (4), 21:15), so a run's fight frames are partly a boss far away. `work/perf4/fightq.py` counts the RUB_AUTOPLAY beats with the target within 8 units: on the 18:15 build 85-100 % in every fight; on 19:49 Ghost 83 %, Beast 34 %, Nestling 51 %, EyesTree 96 %, PlagueRoot 85 %, F1 26 %, F2 41 %. The Beast and Nestling rows and F1/F2 below are therefore rough; EyesTree and PlagueRoot stand. perf4's batch runs every fight with `-rub-root-motion off` and a baseline of its own.

Physics in Nestling's fight, against that baseline:

| Run | ms | p95 | p99 | worst | over 33 ms | Physics2DFixedUpdate |
| --- | --- | --- | --- | --- | --- | --- |
| baseline | 46.8 | 60.7 | 92 | 3124 | 59.8 % | 3.9-4.7 ms |
| F1 `-rub-physics-mt on` | 46.8 | 63.7 | 95 | 755 | 83.0 % | 10.2-12.5 ms: the job hand-off costs more than the step; stays off |
| F2 `-rub-max-step 0.034` | 39.5 | 55.0 | 73 | 646 | 45.3 % | 3.4-4.4 ms: the gain is the catch-up after spikes |

`-rub-max-step 0.034` slows the game's time on every frame over 34 ms, most fight frames now, so it can't be the default as it is.
`-rub-fixed-step auto -rub-max-step 0.1` keeps the game's time down to 10 fps and bounds the catch-up to 3 steps of at most 1/30 s; it is in the batch below.
The console's battery went flat at 20:42 during F3 (Nestling at 166 MHz); F3-F6 and everything after wait for it.

### Checked on Vita3K and Windows (no timings)

- Beast, bot fighting, `-rub-ui-split on`: BossUI's damage trail, HP value and two animated frame pieces and the seven bars on the root `Canvas` got canvases of their own; the boss bar, the player bar and the aiming arc draw as without the split (work/perf4/emu/beast-off, beast-split2).
- PlagueRoot, bot fighting, auto step + max-step 0.1 + no interpolation + pruning + split: 74 bodies' interpolation off, the prune cut and put back pairs as the scene loaded (Projectile and VisionBlocked pairs stay cut), the bot damages the body, no exception; the black discs around the boss are bug [G] (the Distortion_NamedGrab ripples drawn opaque; `-rub-ripple-grab off`, bugs (3)), the same in autoplay's run without these flags.
- The rewritten step counters read `player.perfectDashFrameCount += FrameCosts.StepTicks();` and `for (int i = 0; i < Attr.perfectDodgeFrameInHurtStart; i += FrameCosts.StepTicks())` (ilspy of work/perf4/assemblies).
- PlagueRoot's contacts (Vita3K, `-rub-physics-report`): 46-68 trigger contacts between the 22 segment BodyColliders and three arena-wide Default triggers (CameraCollider, Run_GroundCollider, InArea_Detec); Default has message receivers, so the per-layer prune keeps them. Few colliders rebuild (8 in a sampled frame, the player's when she flips).

### The first target: a steady 30 fps

The user's near-term target is a steady 30 fps in every fight (p95 under 33 ms), then 60.
The game has a Half V-Sync mode: `DataSaver.ApplyFrameRateMode` sets `QualitySettings.vSyncCount` 1 for VSync, 2 for HalfVSync, or 0 and a `targetFrameRate`.
`-rub-fps 30` (compat/Perf4.cs) holds vSyncCount 2 whatever the save says, checked every frame; `-rub-fps 30t` holds vSyncCount 0 and targetFrameRate 30, in case the PS Vita player ignores vSyncCount 2; `-rub-fps 60` holds 1.
Vita3K honours vSyncCount 2 (Ghost's fight frame median 34.3 ms with it); the console is to say.

At a steady 30 fps `-rub-fixed-step auto` runs exactly one physics step a frame, where the levels' 0.016 s step now runs 2.4-4.4.
From the 18:15 console phases (physics a frame divided by steps a frame), a step costs about 1.0 ms in Ghost, 1.3 in Nestling, 1.9 in EyesTree and 3.6 in PlagueRoot, so at 30 fps the auto step saves about 1.4, 2.6, 4.7 and 12.4 ms (estimates).
That alone brings no fight's p95 under 33 ms: script Update (8-12 ms), the Director's animation (3.4-7.8 ms) and rendering (8-16 ms) are next.

### The game's own Switch cuts

The PC build keeps the game's Switch optimisations as classes whose switch, `IsSwitchRuntime`, is a false constant, so the compiler left some of them empty.
Those that bear on the fights' frame:

| Class | Where | What it did on the Switch | Here |
| --- | --- | --- | --- |
| SwitchFocusBarThrottle | every focus item (3 Animators each; 9 items in EyesTree's fight, 27 of its 43-52 enabled Animators) | turns the ring Animator off and evaluates it by hand only when the ring's state or fill changes (1/64 steps, at most every second frame); FocusItem already leaves the alpha it owns to it | `Attach` returned null; rewriter RestoreSwitchCuts makes it add the throttle again: `-rub-focus-throttle on`, the PS Vita default |
| SwitchAnimatorIdleSleep | EyesTreeLevel's 176 TreeRoot parts | a part's Animator off while it rests in its 0-length idle pose; TreeRootLine wakes them (`Wake(hold: true)`) before they move | LateUpdate was empty; it now calls `SwitchCuts.IdleSleep` with its fields: `-rub-idle-sleep on`, the PS Vita default (with the focus throttle: EyesTree's Director animation 7.0 -> 4.7 ms on the console) |
| PlagueRootMaskCameraThrottle | PlagueRootLevel's PoisonGroundMaskCamera (content PoisonWater), ShadowInPlatformMaskCamera, ShadowInWaterMaskCamera | each mask camera draws every 5th frame (the scene's `switchUpdateInterval`), and not while its content is gone | LateUpdate was empty; it now calls `SwitchCuts.MaskThrottle`: `-rub-mask-throttle switch\|n` (one more frame when content goes, so the mask clears; again when the target texture changes) |
| SwitchLowResFog | EyesTreeLevel (3), PlagueLevel (1) | the white fog particles drawn at 1/4 resolution into a texture | mostly stripped; not restored yet |
| SwitchAnimatorHalfRate | nowhere in the scenes | | |

Also on the list, not yet looked at: SwitchVolumeDofOff (6-9 per level), SwitchFullScreenLightMode and SwitchGrabJoinGroup (Ghost), SwitchGrabLightGroup (EyesTree), SwitchGrabLightShare (PlagueLevel).

### Console: the physics step and the static cuts (perf4-30fps-v6, 2026-11-22)

Module work/perf4v6/out (wt/perf4 2e60b45 = vita-port a559c47 + perf4) over builds/, root motion on with bugs (4)'s arena fix, the bot fighting; each fight in one boot with `-rub-ab vsync-count=1/2+fixed-step=game/auto+max-step=game/0.1 every 20`: A = 60 fps and the game's 0.016 s step, B = 30 fps (vsync 2), the auto step and a 0.1 s maximum delta.
Per segment from the heartbeats inside it (work/perf4/abseg.py); Unity's unscaled clock against the wall clock was 1.000 in every fight and segment (work/perf4/gamespeed.py).

| Fight | run | A ms (p95) | B ms (p95) | Physics2DFixedUpdate A / B | Director animation A / B | canvases A / B |
| --- | --- | --- | --- | --- | --- | --- |
| PlagueRoot | base | 84.9 (140) | 57.1 (99.4) | 20.7 / 8.3 | 10.3 / 5.6 | 2.9 / 2.3 |
| PlagueRoot | cuts | 70.3 (120) | 57.0 (96.6) | 16.7 / 6.7 | 8.7 / 7.3 | 3.1 / 2.6 |
| EyesTree | base | 54.3 (70.1) | 49.6 (56.8) | 6.9 / 3.5 | 7.0 / 6.2 | 2.9 / 2.2 |
| EyesTree | cuts | 48.6 (62.2) | 47.8 (60.0) | 6.1 / 3.7 | 4.7 / 5.0 | 2.1 / 2.2 |
| Nestling | base | 46.4 (62.7) | 43.7 (55.8) | 7.2 / 4.4 | 6.6 / 7.3 | 3.5 / 3.3 |
| Nestling | cuts | 43.6 (67.8) | 42.2 (55.7) | 6.3 / 4.2 | 6.2 / 6.3 | 2.7 / 2.4 |
| Beast | base | 38.3 (49.9) | 37.4 (43.4) | 4.8 / 3.0 | 3.3 / 3.0 | 3.2 / 3.3 |
| Beast | cuts | 37.5 (48.0) | 38.0 (48.1) | 4.4 / 2.6 | 2.6 / 3.0 | 3.0 / 3.1 |
| Ghost | cuts | 40.3 (48.9) | 37.0 (48.6) | 4.0 / 1.9 | 3.7 / 3.7 | 5.0 / 2.6 |

"cuts" = `-rub-burn-idle on -rub-physics-prune on -rub-ui-split on -rub-focus-throttle on -rub-idle-sleep on -rub-mask-throttle switch`; base-ab's Ghost leg is missing from its log.
The step count is the clear win: 2.8-3.4 ms of physics in EyesTree, Nestling and Beast and 12.4 ms in PlagueRoot at 30 fps, so `-rub-fixed-step auto` is the PS Vita default from a2950ed (with a 0.1 s maximum delta until d207437 dropped it: the timing agent found the console keeps real time under every one of these settings, game s per real s 0.996-1.007, except that a 0.1 s cap loses game time on frames over 100 ms).
At vsync 2 a frame over 33.3 ms still waits for a third vblank, so where the rest of the frame is over 33 ms, part of the physics saving doesn't show in the frame time.
The static cuts take EyesTree's Director animation from 7.0 to 4.7 ms (the focus-ring throttle and the TreeRoot idle sleep, both EyesTree's) and the canvases down 0.2-0.8 ms; the two runs are separate sessions, so about 2 ms either way is noise.

### Where the fights stand at 30 fps (console, perf4-30-v9)

`-rub-fps 30` (vsync 2) with perf4's PS Vita defaults, the bot fighting, 120 s of fight each, game speed 1.0; PlagueRoot's run lost reach (50 %) and Ghost's was too short:

| Fight | fps | ms | p95 | Update | physics | Director | LateUpdate | canvases | rendering |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Beast | 27.1 | 36.9 | 48.8 | 6.1 | 3.3 | 3.1 | 2.8 | 2.8 | 11.2 |
| Nestling | 23.4 | 42.8 | 59.5 | 9.2 | 4.5 | 6.4 | 3.9 | 2.6 | 9.0 |
| EyesTree | 20.6 | 48.5 | 64.0 | 9.3 | 3.7 | 5.3 | 3.5 | 2.2 | 15.2 |
| PlagueRoot (reach 50 %) | 16.8 | 59.6 | 110 | 10.8 | 6.9 | 7.4 | 3.4 | 2.7 | 14.3 |

The p95 is 16 (Beast) to 31 ms (EyesTree) over 33 ms, PlagueRoot's about 77.

### The scripts under fight load (console RUB_PROF, perf4-prof-v9 / -v11)

The RUB_PROF modules time every frame method of the game under the bot (the timing adds its own cost, so the ranking, not the sum, is the point):

| Script | Fight | ms a frame (calls) |
| --- | --- | --- |
| ColliderTrigger.Update | Nestling | 3.9-4.0 (90): the static fire and lava hazards' `Collider2D.Overlap`, every frame |
| InControlManager.Update + PlayerActionSet.Update (PlayerAction.Update inside) | every scene, menus too | 1.5-2.0 (1 + 6, 105 actions) |
| FocusItem.Update | EyesTree | 1.85-1.95 (6) |
| CinemachineBrain.LateUpdate (+ AfterPhysics in Ghost) | every fight | 0.5-1.0 (+0.6) |
| _2dxFX_GrassFX.Update | Beast, EyesTree | 0.6-0.7 (166-200), mostly Unity's call itself: the grass manager runs them |
| CanvasIdleDisabler.LateUpdate | every scene | 0.17-0.45 (2-5) |
| Combustion_Debuff.Update | every fight | 0.06-0.09 (the particle sync is cheap on the console) |

Cuts for them, each off by default and each a `-rub-ab` switch (so one session measures it against its off state):

| Flag | What |
| --- | --- |
| `-rub-hazard-every n` | a ColliderTrigger driven by a CombustionTrigger or NestlingLava runs its Overlap on every nth frame, staggered (rewriter ThrottleHazardTriggers); attack triggers keep every frame |
| `-rub-no-keyboard on` | InControl's `KeyMapping.IsPressed` (an `Input.GetKey` or two for every keyboard binding of the 105 actions, every frame) returns false at once: the PS Vita has no keyboard, its pad is the port's own device (rewriter NoKeyboardReads) |
| `-rub-focus-lite on` | FocusItem's wall raycast every 4th frame (it ran on "% 1": the Switch build's stagger compiled to 1) and its warning arrow's two transform writes only on change (rewriter LighterFocusItems) |
| `-rub-canvas-cache on` | CanvasIdleDisabler remembers the active graphic it found; while that one is still active in the hierarchy the answer is the same without walking the canvas (rewriter CachedCanvasGraphic) |
| `-rub-cine-late on` | the game's CinemachineBrains use SmartUpdate, so they also update after every physics step (AfterPhysics, 0.6 ms a frame in Ghost); with on they get LateUpdate, once a frame, 1 s and 5 s after each scene load (the game's value back when off; a search every 2 s cost 1-8 ms a frame on the console: `FindObjectsOfType` walks every object) |

The update hub (`RUB_UPDATE_HUB=1`, memperf's) calls the many-instance classes' frame methods from one hub; ParallaxObject is out of its list, the only listed class with a game execution order (10800, from globalgamemanagers via exec_order.py), which a hub at order 0 would lose.
Each was checked on Windows (0 exceptions, the bot fights, burning still lands with the hazard throttle) and the switches on Vita3K (every A/B set engaged); the console numbers come from perf4-cpu-ab and perf4-30-v11hub.

### The object pools at a fight's start (`-rub-pool-spread`)

`ObjectPooler.Init` builds the level's whole object pool in one frame as a fight scene starts: every pool's `maximumCount` objects are instantiated (each runs its Awake and OnEnable) and turned off.
That is 275-739 objects a level (PlagueRoot 739, Ghost 626, Witch 545, Guardian 434, Beast 417, Master 406, Nestling 309, EyesTree 275), and on the console the frame that does it took about 3.7 s of the 6-9 s stall timing saw at BeastAppearCutscene.
`-rub-pool-spread <ms>` (off by default; rewriter SpreadPoolInit routes Init's loop bound through `Perf4.PoolFirst` and its `poolDictionary.Add` through `Perf4.PoolAdd`) makes one object a pool in Init and the rest in the next frames, at most `<ms>` of each frame, into the same queues.
A spawn that finds its queue empty meanwhile instantiates on the spot, which the game already does when a pool runs out.
Windows Beast: 381 objects over 3 frames; Vita3K Beast at 25 ms: Init 1.28 s -> 0.13 s, the rest over 47-51 frames (2.7-2.8 s), the fight normal (reach 93 %, speed 0.999).

### In-session switches (`-rub-ab`)

compat/MultiRun.cs lists perf4's run-time switches next to the others: `fixed-step` (game, Hz or auto), `max-step`, `physics-iter`, `vsync-count`, and `focus-throttle`, `idle-sleep`, `burn-idle` (on/off; Perf4.AbSet: the game's `SwitchFocusBarThrottle.Enabled` and `SwitchAnimatorIdleSleep.GlobalEnabled`, which take over or release their Animators at once).
The runner reads the switch names from the main checkout's MultiRun.cs, so a request can use the last three only once wt/perf4 is merged.

### The main thread is the frame

perf5's GPU split (console, bot fighting, GPU 222 against 166 MHz in the same session) found every fight bound by the main thread: 85-90 % busy, the render thread 17-22 %, the job workers 20-34 %; only Nestling has about 3 ms of GPU wait.
`EarlyUpdate.UpdatePreloading` at about 5 ms a frame in PlagueRoot and Beast there is the runner's averaging, not loading in the fight: with `-rub-scenes` the bot is still fighting when the next scene loads, so the load's heartbeat counts fight frames and carries 175 ms of preloading a frame, and the summary averages every beat with fight frames equally (175.6 / 33 beats = 5.3 ms in Beast).
In the fight beats themselves, and in single-scene runs, it doesn't show.

### The burning debuff's particle sync (`-rub-burn-idle`)

On Vita3K (RUB_PROF module, EyesTree under the bot) `Combustion_Debuff.Update` is 17.8-22.8 ms of the scripts' 25-32 ms a frame; the next script is FocusItem.Update at 1.2-1.4 ms (11 calls).
The debuff sits on the player (GamePlayCore, every level) and the bosses; every frame nobody burns it calls `Clear()`, which reads its ParticleSystem's `isPlaying` and `particleCount`, and those wait for the particle jobs.
`-rub-burn-idle on` (off by default: no gain on the console, where the render thread is idle; rewriter RouteBurnParticles, 3 sites) skips the two reads while the particle's object is inactive, the state `Clear()` leaves it in.
On Vita3K (early fight beats, before the host got busy) Update fell from 27-31 to 5.6-6.5 ms, but `ParticleSystemBeginUpdateAll` rose from about 0 to 14-23 ms: the wait is for the render thread, and moves to the next particle sync; the frame went from 53-63 to 40-46 ms.
The console decides (perf4-30fps-v6's burn-ab run). Other scripts that read particle state every frame, if it pays: SoundMatchParticle, PoisonSmoke, ParticleLimiter, DoThingMatchParticle, EllipseParticleCountControl.

### Console requests

The console queue (work/console-queue, docs/console-queue.md) has perf4-30fps-v6 (every fight in one boot, A/B every 20 s of 60 fps with the game's step against 30 fps with the auto step and a 0.1 s cap; with all perf4 cuts, without, and with only `-rub-burn-idle`), perf4-cuts-v6 (each cut alone) and perf4-prof (RUB_PROF under load), module work/perf4v6/out. Before the queue: perf4's CONSOLE REQUEST (20:08, module v3 21:08; work/perf4/batch-p4.sh, the module work/perf4/out over the 19:49 data, 17 runs): each fight with `-rub-fixed-step auto`, with pruning and the UI split, and with `-rub-max-step 0.1`; PlagueRoot also with `-rub-physics-iter 4,2`, without interpolation and with the three probes; Nestling with `-rub-animator-half NestlingLava`.

## Threads

What runs beside the main thread on the PS Vita, and what could move off it.

### What the player runs

From the core dumps' thread lists (the hub's and PlagueRoot's, 2026-11-21): `Unity_main_thread`; `UnityGfxDeviceWorker`, the render thread (multithreaded rendering is on: the project's `m_MTRendering: 1`, which the PS Vita player follows; `mobileMTRendering` is Android's and iOS's); two job workers, `Worker Thread` (2018.2 has no `JobsUtility.JobWorkerCount` to ask: the dumps count them); 16 `BackgroundWorker`s; `UnityPreload` (asynchronous scene loads); `AsyncReadManager`; `BatchDeleteObjects`; FMOD's mixer, stream, file and NGS threads (Unity's own FMOD, which plays our audio); and the system's (`SceFios*`, `SceGxmDisplayQueue`, `SceNpBasicThread`, `SceCommonDialogWorker`).
`Physics2D.jobOptions.useMultithreading` is off (the game's settings).

### The probe

`-rub-threads <s>` (`compat/Threads.cs`; PS Vita only) logs every s seconds, from a thread of its own:

- `RUB_THREADS`: each thread's share of one core over the last s seconds (`sceKernelGetThreadInfo`'s `runClocks`), with its affinity mask, the core it last ran on and its priority.
- `RUB_CORES`: each core's idle share (`sceKernelGetSystemInfo`), and the mask of the cores the application may use.

The kernel gives applications no list of a process's threads, so the probe tries every odd UID from 0x40010001 to 0x4008ffff once at start and each minute (the dumps' thread UIDs are odd numbers in 0x4001xxxx-0x4004xxxx), about half a second of its own thread.
It answers what FinishFrameRendering can't: whether the render thread is the busy one when the main thread waits, whether the job workers get the Animators' and particles' work, and how much of the three cores is idle.

### What could move off the main thread

Unity's API is the main thread's only, for the game's scripts as for RubCompat, so the candidates are the engine's own jobs and pure computation:

- 2D physics (1.1-1.9 ms): `-rub-physics-mt on` (an experiment, off by default) sets `Physics2D.jobOptions.useMultithreading`, which spreads the step's islands, contacts and integration over the job workers; worth it only if the workers are idle (`RUB_THREADS`).
- The Animators and particle systems: 2018.2 schedules their evaluation as jobs where there are workers, the main thread joining in; how much of the Director steps the two workers take is what `RUB_THREADS` shows (busy workers during them, or idle ones).
- The rendering's main-thread part (culling, sorting, command building): the project has no graphics jobs for the PS Vita (`m_BuildTargetGraphicsJobs: []`) and the render thread already takes the GPU submission; fewer renderers is the lever (above).
- Game code that only computes (no Unity calls) could run on a worker thread, but the game's per-frame work is engine calls (OverlapCollider, transforms, GetComponent), so there is little of it.

## Round 5: the GPU side (perf5)

The GPU and rendering half of the fights' frame (perf5, 2026-11-21/22; perf4 has the CPU half).
The question for each fight is how much of its frame waits on the GPU, and which layers the GPU spends it on.

### GPU or CPU, under fight load

Console, 2026-11-22 00:12-00:38, builds/ of acba1e8 (the arena fix), the bot fighting, `-rub-ab gpu-mhz=222/166 every 20` (A B B A in the same fight) with `-rub-threads 10` (work/console-results/perf5-gpu-split.md).
A GPU-bound frame grows by up to a third at 166 MHz; a CPU-bound one doesn't change.

| Fight | 222 MHz, ms | 166 MHz, ms | `render` (FinishFrameRendering), ms | Bound by |
| --- | --- | --- | --- | --- |
| NestlingLevel | 41.8 | 45.0 | 8.3 | partly the GPU (about 3 ms of wait) |
| EyesTreeLevel | 53.7 | 50.9 | 15.5 | the main thread |
| PlagueRootLevel | 74.1 | 70.4 | 15.3 | the main thread (2D physics 16.1) |
| WitchLevel | 51.7 | 52.5 | 17.4 | the main thread |
| BeastLevel | 36.8 | 35.6 | 10.2 | the main thread |
| GhostLevel | 39.4 | 38.7 | 8.7 | the main thread |

The main thread is 85-90 % busy, the render thread (UnityGfxDeviceWorker) 17-22 %, the two job workers 20-34 % each.
So under fight load the rendering cost is the main thread's own work in FinishFrameRendering (culling, sorting and the command stream per camera and renderer, the overlay canvases), not a wait for the GPU: the idle runs' GPU-bound EyesTree and Nestling (perf3) aren't any more, because the fight's CPU work grew past the GPU's.
What cuts it is fewer renderers, cameras and material changes, not cheaper pixels; a smaller back buffer can only help Nestling.

### What the GPU has to draw

`cover=` (Diag's heartbeat) is the screens of fill the visible renderers' rectangles add up to, clipped to the screen; RUB_COVER lists the largest by key, `Name@SortingLayer/Shader`.
Vita3K, instance 9, the 19:49 data, the bot fighting (`-rub-autoplay -rub-god`), `-rub-visible-top -rub-render-census 20`; logs work/perf5/emu/census-*/ and w1 (Witch).
The light masks count at the screen's size, though LightMaskCamera draws them into LightingMap at a quarter of it.

| Fight | cover, screens | Main camera renderers | The largest layers (screens) |
| --- | --- | --- | --- |
| EyesTreeLevel | 30-40 | 278 (114 2DxFX) | light_mask 4.6, HugeFadeCircle 2.2, SpriteMask `light_` 2.0, LightMask 1.6, DoodleDraw `Note` 1.4, MergedLight (Overlay2xMultiply) 1.3, RoarDistortion 1.1, additive smoke 1.9, five full-screen background layers (Sky, Later, Shadow, Mid, Front) |
| PlagueRootLevel | 15-21 | 126 | light_mask 3.4-3.8, Ripple Distortion_NamedGrab 1-1.4, poisonWater (PoisonGroundShader) 1, ShadowInWater 1 + 1, AllIn1 Underwater/Darken/Platform 2-3, GlobalLight 1, SpriteMask Mask_Outside/Inside 1.5 |
| BeastLevel | 11-19 | 107 (50 2DxFX) | light_mask 2.6, static trunks 1.9, light_fade 1, ground 1 |
| WitchLevel | 8-15 | 91 | Light 1.3, EnvironmentFX particles 1, backgrounds 3; no WaterReflection on screen in the fight (its 42 renderers are elsewhere in the level) |
| NestlingLevel | 17-27 | 66 | light masks into LightingMap 7.6 (LightMask 3.2, ForegroundLightMask 1.9, static 2.4), Light glows 2.3 + the static candle glows' mesh, GlobalLight 1, Magma (2DxFX Liquid) 1, Sketch 1, two foregrounds 1.9, baked-fire candles 0.9 |
| MasterLevel | 16-30 | 61 | SpriteMasks (stencil) 5.4 (Mask 3.2, StrikeFXMask 1.3, Mask 1.0), particle layers 2, Black 1, floor/water layers 3-4 |
| GhostLevel | 3-14 | 70 | cloud particles 1, Distortion 0.5, baked fire 0.4 |

A static sprite mesh (`RubStatic_*`) counts at most one screen however much its sprites overlap, so Nestling's candle glows (211 sprites, 4.1 screens at full size by the render agent's count) show as 1.

PlagueRoot's PoisonGroundMaskCamera and ShadowInPlatformMaskCamera drew 0 renderers in every census of the fight, yet each clears and stores a screen-size target every frame: perf4's `-rub-mask-throttle` (the game's PlagueRootMaskCameraThrottle) is the cut, to be measured.
The shader graphs left on screen in the fights are cheap per pixel (ShadowInWater and PoisonGround read two textures each); after perf3's fire and caustics the cost is the number of full-screen layers, not one dear shader.

### Probes and switches (Render.cs: Perf5)

| Flag | What | Default |
| --- | --- | --- |
| `-rub-ab hide=none/<keys>` | MultiRun switch: set B turns off the renderers whose Perf3 key matches any of the comma-separated regexes (write `.` for the key's `/`), set A turns them back on, in the same fight. Only the renderers there at the switch; each switch scans in both sets alike. One `-rub-scenes` run can price one layer per scene. Logs `RUB_PERF5 hide <keys>: <n> of <m> renderers off ...` | probe |
| `-rub-resolution <w>x<h>\|game`, `-rub-ab resolution=game/720x408` | The back buffer's size through `Screen.SetResolution`: the PS Vita's display scales a smaller frame buffer to the screen, and every layer costs (w*h)/(960*544) of its fill. A picture trade-off, measured first. | game |
| `-rub-static-bake on [scale]` | Experiment: static `Sprites/Default` groups of the static sprite meshes whose sprites cover their 256-texel tiles 2x or more are drawn once into those tiles and shown as one quad each (premultiplied). On Windows the candle glows cover only 1.4x their tiles, so no group qualifies: off. | off |

### Console requests

- work/perf5/req/2340-perf5-gpu-split.json: GPU 222 against 166 MHz in the same fight (A B B A, 20 s) in all six fights, on builds/.
- work/perf5/req/2350-perf5-layers.json: in EyesTree, PlagueRoot and Nestling, the back buffer at 720x408, the big single layers, the light masks, the SpriteMasks and the whole Background sorting layer, each priced with `hide`.

## Round 6: the low preset (perf6)

The user (2026-11-22): more aggressive cuts, visual downgrades allowed; then "can we make it so only 1 camera is used?".
The fights are bound by the main thread, and its rendering part is per camera and per renderer, so the preset draws less: fewer cameras, renderers and particles.
Gameplay doesn't change: actors, attacks, hazards and their telegraphs, hit effects and the HUD stay.
All in `compat/Low.cs` (RubCompat, no MonoBehaviour of its own, so a code module runs on any data build).

### Flags

| Flag | What |
| --- | --- |
| `-rub-one-camera on\|flat` | The Main Camera alone draws the fight (the parts `light-off` or `light-flat`, `ui`, `aim`, `masks` below). |
| `-rub-low on\|off\|<parts>` | The preset: `on` is `one-camera,grass,glow,ambient,particles`; parts joined by `,`. Off by default until the console decides. |
| `-rub-ab low=<a>/<b>` | The same values as a run-time switch (MultiRun): each change puts back what the preset did and applies the new set. |
| `-rub-low-share <f>` | The `particles` part's share of each system's maxParticles and emission (default 0.5). |
| `-rub-low-flat <f>` | `light-flat`'s constant mask (default 0.5). |
| `-rub-low-report` | What each part finds, by key with a sample path (`RUB_LOW found`), and the camera rig, root canvases and UI-layer renderers. |

| Part | What |
| --- | --- |
| `light-off` | LightMaskCamera off (a cull and sort of 30-135 light masks into LightingMap), AmplifyColor_Dark's AmplifyColorEffect and the main camera's DarkFold off: no darkness pass; the fight is fully lit. |
| `light-flat` | LightMaskCamera off; the darkness LUT stays (folded into the main camera) with a constant mask instead of LightingMap: a flat tint. |
| `ui` | UICamera off; the Main Camera draws its layer (5: FocusItem rings, world-space canvases, the knife count). The HUD's root canvases are Screen Space - Overlay already and need no camera. |
| `aim` | The aiming's MaskCamera and AmplifyColor (the grey LUT outside the aim) kept off; aiming works as before. |
| `masks` | PlagueRoot's ShadowInWater and ShadowInPlatform mask cameras off, with the shadow renderers that read their textures; PoisonGroundMaskCamera (the poison ground, a hazard) every 6th frame. |
| `grass` | 2DxFX GrassFX sprites off (Beast 176, EyesTree 166), their `_2dxFX_GrassFX` scripts too. |
| `glow` | Light glow sprites (named light/glow/fade, with a BlendModes shader, a BlendModeEffect or a glow texture) off, with their BlendModeEffect. Not masks, not under a camera of their own. |
| `ambient` | Ambient particle systems (Scene_Particle*, DustInAir, Cloud_Particle, LightParticle*) stopped and hidden; never pooled or spawned ones. |
| `particles` | Every other world particle system: half its maxParticles and emission rate, no noise, collision, trail or light module. |

PPv2's PostProcessLayer already never runs on the PS Vita (`-rub-postfx off`, round 1).
Scans run 1, 3, 6 and 12 s after a scene loads (inactive objects too: the pools fill at the fight scene's start); a scan costs about 40 ms on Windows and several hundred on Vita3K, so none runs during the fight. Every 2 s only the cameras are looked at again and what the game turned back on is turned off.

### Checked on Windows and Vita3K (no console timings)

- One camera: in Beast, EyesTree, Nestling and PlagueRoot (Vita3K RUBI00015, the bot fighting, `-rub-ab low=off/one-camera every 30`) the census shows the Main Camera alone in set B; the boss bar, the player bar, the FocusItem rings and the knife count draw. Nestling loses its darkness outside the candles; Beast and EyesTree change little. Shots: work/perf6/shots/one-<fight>-seg<n>-<A|B>.png.
- Vita3K's frame (software GPU, not comparable with the console): Beast 198 -> 90 ms, Nestling 260 -> 119, EyesTree 338 -> 216, PlagueRoot unchanged.
- The whole preset on Windows (Beast, `low=off/on`): the main camera's renderers 191 -> 100, its materials 93 -> 6; 954 particle systems cut (most of them pooled), the picture the same but the grass.
- The whole preset on Vita3K (51b3a6a data, `low=off/on every 30`, A then B means): Beast 171 -> 74 ms, Nestling 183 -> 76, EyesTree 246 -> 114. Shots: work/perf6/shots/low-<fight>-seg<n>-<A|B>.png. Beast loses its vignette-like darkness and grass, Nestling its darkness and the candle glows (the flames stay), EyesTree its grass.
- A white rectangle with scraps of sprites over Nestling's angel (and white blocks by PlagueRoot's body) shows on Vita3K with the preset off as well (work/perf6/shots/base-nest-seg3-B-1.png, `low=off/grass` in a level without grass): an existing bug, not the preset's.
- Part names also take `_` for `-` (`low=off/one_camera`): the runner's A/B values allow no `-`.
- `one-camera-flat` (Nestling, work/perf6/shots/flat-nest-*): the whole screen at half the level's darkness, no lit pools around the candles; it keeps the mood that plain one camera loses, for the LUT pass's cost.
- Gates with `-rub-low on` (Vita3K, 51b3a6a data + the perf6 module): smoke.sh 5/5, `-r 2` 5/5, `-m fight` 7/7.

### Console requests

- work/console-queue/1700-perf6-one-camera.json (priority 1): each fight A B B A, `low=off/one_camera`; Nestling and Beast also `low=off/one_camera_flat`. Default vsync, so the frame shows the saving.
- work/console-queue/1701-perf6-low-30.json (priority 2): each fight A B B A, `low=off/on` at `-rub-fps 30`: how close the preset gets each fight to p95 < 33 ms.
- Both need wt/perf6 merged first: the runner reads the `low` switch's name from the main checkout's MultiRun.cs.

## What to try next, in order

Ranked by what the counts above and the earlier ports' costs suggest, each to be kept only if the console shows it saves time.
Huntdown and Butcher were bound by the main thread, not the GPU: about 20 us of it per visible sprite (twice that where neighbours in drawing order don't share a texture), about 0.7 ms per camera even with nothing to draw, and their GPU at 166 MHz instead of 222 changed nothing.
The first runs decide which half of the list matters.
The first fight measured (GhostLevel, The console's frame, above) is bound by the main thread, 13 ms of it in the Update scripts: item 3 and the RUB_PROF run come first.

0. (Done: RUB_PROF and RUB_BENCH ran. The locks are the cost: see Locks and GetComponent for `-rub-locks elide`, the joystick changes and `RUB_FAST_LOCKS`.) Where the Update scripts' 12.9 ms go: a `RUB_PROF=1` build in GhostLevel, BeastLevel and NestlingLevel, and `-rub-bench` (the console's price of a lock, an engine call and an Update call). Then `-rub-unitask-idle run` against the default (the UniTask runner steps), `-rub-lightmask-every 2` against the default (FinishFrameRendering).
1. The baseline and the defaults' worth. Each fight with the defaults, then one at a time `-rub-blend game`, `-rub-camera-main game`, `-rub-hdr game`, and `-rub-gpu-mhz 166`. That says what each change saved, and whether the frame waits on the GPU (slower at 166) or the main thread (the same). `-rub-postfx game` only to see its cost: the Uber shader is a placeholder, so its picture is wrong.
2. If the GPU is the limit, the full-screen passes, cheapest look change first.
   - AmplifyColor_Dark at Mobile quality (`QualityLevel`, one LUT sample; the aiming's camera already is), then folded into one pass with the frame: the main camera into a texture and one LUT pass to the screen, instead of the camera stack's copy and pass. The Switch merged it into PPv2's Uber (SwitchAmplifyLutInUber); without Uber, a pass of our own.
   - LightingMap at half the screen: done (Memory; `-rub-rt-half off` for the full size). LightMaskCamera every second frame while the main camera is still (the Switch's SwitchLightMaskCameraThrottle, 2 frames; this build's Amplify shader has no offset for a moving camera): in, `-rub-lightmask-every 2`, to measure.
   - The Overlay lights' own fill: many are large; the doubled multiply draws every pixel of each. Merge the full-screen ones (SwitchFullScreenLightMode's names: GlobalLight_Mask, light_Center, light_ColorUp) into one, as the Switch's Multiply2Colored does.
   - Fill from big transparent layers (`cover=` and RUB_COVER): backgrounds, fog, 2DxFX sprites.
3. If the main thread is the limit, fewer renderers and cameras.
   - The two AmplifyColor cameras draw nothing and cost a camera each (about 0.7 ms in Butcher): one camera for both LUT passes, the aiming's only while aiming (AimingEffectGate already turns its camera off when not aiming).
   - NestlingLevel: 536 sprites in the world and 231 light masks at load, 212 of them `Shader Graphs/Fire`. If most are on screen, that is 10 ms or more at Huntdown's rates. Static ones batched into meshes per sorting layer, order and texture (Huntdown's EffectBatch for effects; Butcher's static batching saved little because of the checks, so only where the sprites never move).
   - CullSpriteRenddereByCamera (258 in BeastLevel): Unity culls off-screen sprites itself for about 1 us each; the script's Update costs more on the PS Vita. `-rub-cull-sprites unity|game` (unity, the PS Vita default) to measure.
   - The light masks: every light is two sprites, its Overlay in the world and its mask in LightingMap, culled by every camera. Fewer of either where lights overlap.
   - SetSpriteDetailToMaterial (42 in WitchLevel): three material vectors a frame each, on a material of its own; once per sprite change instead.
   - Animators: PlagueRootLevel's 78 (Butcher's 59 cost 5-6 ms). Culling the unseen ones' updates (cullingMode), where no animation event or root motion is needed off screen: `-rub-animator-cull on` to measure and look at.
   - The fixed step: `-rub-fixed-step 60`, one physics step a frame instead of two every 24th, if the frames with two show as spikes.
   - BlendModeEffect.LateUpdate on every active effect: its transparency check once on changes instead of every frame.
   - Garbage: `-rub-profile-log` on Windows (Measuring) for what allocates in a fight, `-rub-prof alloc` on the console; the collector is held, so it matters only for the 24 MB cap and the collection at each scene load (RUB_GC lines).
   - FMOD's replacement (`-rub-fmod-cost`, docs/audio.md) and Cinemachine's brain, which the RUB_PROF build times with the rest.
4. Frame pacing. With vsync the PS Vita shows 60 or 30; a fight that can't hold 60 is better at a steady 30 than between them. The game's own HalfVSync mode (`FrameRateMode.HalfVSync`, vSyncCount 2) is there to offer in the options, as Huntdown's `-hunt-fps 30`.
5. The look. What the defaults take away that a player would miss: the HDR sprites' glow (a cheap additive halo sprite on the few that glow, instead of Bloom), the poison's red vignette and colour filter (ScreenFX: the vignette sprite above, driven by the volume's settings through reflection, `-rub-vignette`), the aiming's outlines.

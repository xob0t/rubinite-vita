# Status

What works, what the build changes, and what is still open.
Prose here is one sentence per line, so a diff shows only the sentences that changed.

## Where it stands (2026-11-20)

The pipeline is forked from huntdown-vita, with Huntdown's own rules taken out.
On the Steam release (build 26734516, Unity 6000.3.23f1, Mono):

- `rip`: AssetRipper exports the game as a 2018.2 project in about 2 minutes, with a patch for Unity 6000.3's animation clips (below).
- `code`: the 23 assemblies the game's scenes and code need are rewritten against Unity 2018.2 with no unresolved references.
- `link`: Unity 2018.2's linker and IL2CPP convert them to C++ without errors.
- `project`: assembles the Unity project; 289 shaders decompile, one doesn't (below).
- `build`: the editor-free builder writes all 51 levels, the shared files and the code module; `package` makes a VPK of about 515 MB.

On the PS Vita (console runs with Diag's `-rub-heartbeat`):

- The player starts, the scripts run and FMOD initialises (986 events; its data read in about 2 s). The first frame, GameStartup's, takes about 32 s.
- At the start, with nothing on screen, it holds 60 fps with 132 MB of main memory, 40.8 MB of video memory (CDRAM) and 26 MB of physically contiguous memory free.
- ApplicationCore sets up (InControl finds the PS Vita pad), GameStartup's logo cutscenes play, and the title menu loads about 76 s after launch, with no exception; it runs at 41-52 fps.
- The title's logo and light shafts drew solid magenta: 22 decompiled shader graphs, ColorGradient and Fire among them, had no program psp2cgc compiles. The project rule `perf_rules.shader_fix_overlay` makes 20 of them compile (all that scenes use; [performance.md](performance.md#shaders-the-ps-vita-couldnt-compile)), and since the build of 2026-11-21 04:26 the title draws with no magenta, its logo white with the red slash.
- At GameStartup, with nothing drawn, it holds 60 fps with 42 MB of textures loaded and 85 MB of main, 63.6 MB of video and 26 MB of physically contiguous memory free.
- A fight started from the title as a new game (`-rub-scene GhostLevel`, through the game's own `ApplicationCore.LoadLevel`) loads in about 15 s and runs at 58-60 fps (17.2 ms a frame; the build of 08:39) with no exception, 78 MB of textures, 12 MB of video memory and 60 MB of main memory free.
- The console's costs differ from a PC's in odd places (`-rub-bench`): an uncontended C# `lock` costs 50 us (IL2CPP 2018.2 inflates and deflates a monitor each time), `GetComponent<T>` 13.5 us, a Stopwatch read 0.8 us, an engine property such as `Transform.position` 0.4 us, and Unity's call into an empty Update 2.4-4.2 us.
- UniTask's 16 player-loop runners took about 3 ms a frame doing nothing, in their locks; on the PS Vita an idle runner now returns first (`-rub-unitask-idle`).
- A new game's save (GameData and Flags, with their backups) is written to `ux0:data/Rubinite/Release`.
- A NullReferenceException on the console names the method it came from: the build's null checks raise it with the address of the call (`RUB_NRE site=...` in its message), which `tools/console/nre_sites.py` looks up in the build's symbols, since the PS Vita's stack walk gives managed code no stack.

**Fight load (console).** This table holds the fight numbers, taken under the measurement protocol ([performance.md](performance.md#measurement-protocol)): `tools/console/runner.py`, the bot fighting (`-rub-autoplay -rub-god -rub-autoplay-seed 1 -rub-mute -rub-heartbeat 5 -rub-phases`, warped to the fight trigger), 120 s of fight frames per scene, one boot per scene, no `-rub-max-step`. Build: vita-port 9c14b47 (autoplay (2)'s warp, timing's throw fix and speed probe) code-only over the 9816394 full build's data, VPK sha256 c7618f6d...; measured 22 Nov 04:55-06:23 (work/console-results/crit6-t3-a, -b, -c, -g). A row is valid when the boss was within reach 80 % of the fight, its HP fell, no RUB_NRE showed and the game kept real time (speed= within 3 %). The target is a steady 30 fps: p95 under 33 ms.

| Scene (fight, bot playing) | fps | ms | p50 | p95 ms | p99 ms | worst ms | frames over 33 ms | in reach | boss HP | speed= | valid |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| BeastLevel | 26.0 | 38.5 | 36.6 | 51.5 | 85.3 | 827 | 43.4 % | 100 % | 200 to 41 | 0.995 | yes |
| NestlingLevel | 21.0 | 47.7 | 44.8 | 68.6 | 97.2 | 694 | 89.3 % | 100 % | 400 to 10 | 0.997 | yes |
| EyesTreeLevel | 19.0 | 52.7 | 48.3 | 73.4 | 140 | 1513 | 96.0 % | 94 % | 400 to 10 | 0.996 | yes |
| WitchLevel | 18.8 | 53.1 | 50.1 | 69.3 | 99.1 | 675 | 98.7 % | 97 % | 660 to 489 | 0.995 | yes |
| NamelessChurch (hub, walking) | 31.5 | 31.7 | 30.1 | 37.1 | 110 | 838 | 4.6 % | | | 0.996 | yes |
| GhostLevel | | | | | | | | 94-100 % | | | no: the game HANGS in the fight, twice of two (see below) |
| MasterLevel | (28.9) | (34.7) | (31.8) | (50.8) | | | (19.2 %) | 0 % | 500 to 500 | 0.997 | no: since the warp the bot stays ~12 units off the Master |
| PlagueRootLevel | (14.7) | (67.8) | (62.1) | (120) | | | (100 %) | 56 % | 120 to 67 | 0.998 | no: boss in reach 56 % |

No fight reaches the target yet; the hub is closest (p95 37.1). Numbers in brackets are from invalid runs.

**Ghost hangs on the console.** Every GhostLevel run on this build hung in the fight: crit6-t3-a's log stops ~110 s into the fight, crit6-t3-g's ~67 s in; the app stays listed until the runner's cap (a hang, not a crash), with 63-66 MB LPDDR free, no slow frames before and speed=1.000. The 9816394 build's Ghost (crit6-leftovers, second in a -rub-scenes sequence) ended with the app gone and no crash dump; round 5's c5-ap1 (19:49 build) hung the same way. Vita3K's Ghost fights pass. The stall-dump probe (crit6-ghost-freeze) is queued for the main thread's stack.

Where the fight's frame goes (`-rub-phases` over the fight beats, ms): Beast render 10.7, Update 6.5, 2D physics 4.8, canvases 3.3; Nestling Update 9.2, render 8.9, physics 6.0, Director 7.2, canvases 4.1; EyesTree render 14.9, Update 10.7, physics 5.6, Director 7.1; Witch render 16.5, Update 8.2, physics 5.5, canvases 3.9; PlagueRoot render 14.5, physics 14.3, Update 11.4, Director 8.7; hub render 8.4, Update 6.3, physics 3.0.

GPU or CPU (perf5-gpu-split on acba1e8, the GPU at 222 against 166 MHz in the same fight, A B B A): only Nestling slows at 166 MHz (41.8 to 45.0 ms); EyesTree, PlagueRoot, Witch, Beast and Ghost don't, so those fights are bound by the CPU's main thread, not the GPU.

Memory in the fight: Witch free LPDDR 87 MB at the load, 43 MB at the end, CDRAM 5.0 then 1.1 MB; Master (acba1e8) LPDDR 89 to 62 MB, CDRAM 12.5 to 0.4 MB.

The acba1e8 table (22 Nov 00:57-02:02, before the warp and timing's fix: Ghost 25.0 fps / p95 53.7, Beast 26.0 / 51.0, Nestling 24.0 / 58.7, EyesTree 19.7 / 64.7, Master 26.5 / 52.6, Witch 19.0 / 69.1, hub 31.9 / 35.9) and the older 21 Nov tables are in this file's history.

**Idle, no input.** None of these is a fight number: the player stands (no pad input), so most of them show the boss's opening or the player dying, not a fight played. Fight numbers come from the scripted fight bot (`-rub-autoplay`, the table above). Measured on the console (`-rub-mute -rub-heartbeat 5 -rub-phases`, steady state after the load; ms a frame by `-rub-phases` step) with the builds of 2026-11-21 08:39 and 10:24 (Beast, EyesTree, Witch, Master and the title: 10:24), the first with 2D physics stepping and the game's execution orders; in brackets the build of 04:26 (no physics, before the lock, joystick and main memory changes):

| Scene (idle, no input) | fps | ms | worst frame ms, median / max of 5 s beats | Update scripts | FinishFrameRendering | LateUpdate scripts | Free LPDDR / CDRAM MB |
| --- | --- | --- | --- | --- | --- | --- | --- |
| TitleMenu | 51-54 (52.6) | 18.5-19.6 (19.0) | 107 / 190 | | | | 100 / 22 (40 / 11.4) |
| GhostLevel | 58.1 (34.9) | 17.2 (28.7) | 156 / 2026 | 3.6 (12.8) | 6.3 (5.2) | 1.8 (2.4) | 71 / 14 (16 / 5.3) |
| NamelessChurch (hub) | 46.0 (27) | 21.9 (37) | 59 / 851 | 4.7 (14.5) | 6.8 (7.0) | 2.5 (4.1) | 72 / 15.8 (0 / 2.4) |
| BeastLevel, boss on screen, player idle | 35.6 (22) | 28.0 (45) | 45 / 111 | 5.2 (17.8) | 12.2 (14.0) | 2.5 (3.2) | 83 / 34.6 (11 / 24) |
| NestlingLevel, before the fight starts | 20 (18.9) | 50 (53) |  | 7.2 (18.3) | 30.7 (19.5) | 2.0 (2.5) | 83 / 35.5 (27 / 30.5) |
| NestlingLevel, boss attacking, player idle | 2.3-3.5 | 285-443 | 528 / 982 | 188 | 244 | 2.2 | |
| EyesTreeLevel | 22.7 | 46.0 | 124 / 1619 | 8.4 | 20.2 | 3.9 | 85 / 32.4 |
| WitchLevel | 21.8 | 46.0 | 65 / 1328 | 7.0 | 20.1 | 4.0 | 50 / 1.5 |
| MasterLevel | 7.4 | 135 | 138 / 140 | 4.5 | 12.2 | 2.4 | 79 / 2.4 |
| PlagueRootLevel | 59.4 (crashed loading) | 16.9 | 45 / 115 | | | | 61 / 39 |

- GhostLevel's numbers are with the player standing, and even so most 5 s stretches have one frame of about 150 ms (a hitch the average hides); NestlingLevel's fight is the first measured where the boss really attacks (without 2D physics nothing hit the player), and it collapses once the fire hits: its light mask camera's culling takes 250 ms a frame and the scripts' Update 190-220 ms, nearly all of it in `Combustion_Debuff.Update` (the burning debuff, which plays a particle system shaped like the burning character's sprite); not yet fixed.
- NestlingLevel waits on the GPU before its fight: at a GPU clock of 166 MHz its frame grows from 52.5 to 67.3 ms (the build of 07:02). So does EyesTreeLevel (46.0 to 56.0 ms; its light mask camera culls for 9 ms a frame, Beast's for 1.8). BeastLevel and the hub don't: at 166 MHz, or with vsync off, Beast's fight stays at 27.8 ms, and its main thread is 68-79 % busy (the hub's 90 %), so their FinishFrameRendering is the main thread's own work; drawing Beast's light mask every second frame takes its frame from 28.0 to 24.5 ms.
- In NestlingLevel's fight the processor is idle: the main thread runs 8-17 % of the time and every core is 82-96 % idle, so its 300 ms frames are a wait, not work. MasterLevel spends 104 ms of its steady 135 ms frame in `ParticleSystemBeginUpdateAll`.
- Both were the GPU (their frames grow with a slower GPU clock while the processor idles; Nestling's core dump has the main thread in `GfxDeviceClient::BeginFrame`, waiting for the previous frame): full-screen layers on shader graphs. Nestling's burning overlay (`CombustionScreenFX`, `Shader Graphs/Fire`) took about 200 ms of GPU a frame; on the game's own baked-noise Fire (`-rub-fire baked`) its burning fight runs at 52 ms (idle). MasterLevel's full-screen caustic (`Shader Graphs/WaterCaustic`) took about 110 ms; turned off as the game's Switch build does (`-rub-caustics off`), MasterLevel runs at 22 ms (idle). Both are the PS Vita's defaults from the build of 18:15.
- At 04:26 the hub crashed taking a screenshot with no main memory left, and PlagueRootLevel crashed in Unity's loading thread when an allocation failed; with the main memory changes since (a pool of physically contiguous memory for the managed heap, a code module of 69 MB instead of 103, fewer readable textures, inactive scene objects cut) both have 60-70 MB free, and PlagueRootLevel loads in 22.5 s.
- At 04:26 `RUB_PROF` (a build that times the game's methods) put InControl's four Unity joystick devices at 2.6 ms a frame, GamePlayCore's update at 4.3-4.9 ms, NestlingLevel's 90 ColliderTriggers at 5.3 ms and Beast's grass at 2.6 ms; Unity's call into the scripts was not the cost, their bodies were (locks, then InControl's polling: both cut at 07:02).

On Vita3K (the emulator on green; [emulator.md](emulator.md)): the same build reaches the title and loads the fights with no exception, and loads the same textures with the same video memory free; frame rates and main memory there don't compare with the console's.
The PS Vita pad drives neither the menus nor the player there (InControl takes it for an unknown controller; touch works in menus), and the console logs the same unknown controller.

## What the build changes

Export:

- AssetRipper 2.0.0 stopped on 321 animation clips: Unity 6000.3 counts a streamed clip's PPtr (sprite swap) curves in a field of its own, which AssetRipper's type for it doesn't read, so the dense and constant curves were matched to the wrong bindings. `tools/downgrade/patches/assetripper-unity6000.3-clips.patch` counts the streamed curves from the bindings instead; all 2,114 clips convert.
- Neither AssetRipper nor UnityPy reads the game's PlayerSettings (no type tree, an older layout), so the project's `ProjectSettings.asset` is a 2018.2 template with the game's names and productGUID (`tools/downgrade/templates`).
- One GameObject named `|FakePlace` is written unquoted in the YAML; the project stage quotes such names.
- ParticleSystemForceField (3 in three scenes) doesn't exist in 2018.2 and is taken out.

Code:

- Unity 6's API the game and its packages use goes to RubCompat shims (`compat/Unity6.cs`, `compat/TextCore.cs`, `compat/ApiShims.cs`): TextMeshPro 3.2's TextCore, Timeline's notifications and frame rates, the player loop (Experimental in 2018.2, with a TimeUpdate phase added for UniTask), renamed physics properties, object pools, Awaitable, ValueTask.
- The rewriter also shims nested types the target lacks, members of generic types, and drops C# 8 default interface methods (UniTask's), which 2018.2's IL2CPP can't build.
- Steamworks.NET, Mixpanel and the Discord bug reporter are stubs.
- Unity 2018.2 serializes no field of a generic type but `List<T>` (Unity 2020.1 does), and the game has such fields: the ids and names of its data assets (PugTool's `UniqueId<DO>`, without which no level, skill or item was found by id and GameStartup never loaded the title), its flags' values and defaults (`GameFlagBase<T>.Data`), its flag lists (`List<GameFlagBase<bool>>`), the behaviour tree nodes' `UnityEvent<Node, Node>` and other `UnityEvent<T>` fields. The rewriter (`rewriter/GenericFields.cs`) gives each a type 2018.2 serializes under the same name: `UniqueId` without its type parameter, non-generic subclasses, and serialized stand-ins the classes copy in their serialization callbacks (`compat/SerializedFields.cs`).
- FMOD for Unity's native calls go to RubCompat.FmodNative, which plays the banks' events on Unity's audio from data the project stage writes ([audio.md](audio.md)).
- SpriteShape (109 shapes) and 2D Animation (12 skinned sprites) run on Jobs, Burst and Unity.Collections, so stand-ins of the same assembly names take their places (below).

SpriteShape and SpriteSkin (`tools/downgrade/spriteshape_rules.py`, `tools/downgrade/standins/*.cs`):

- The shapes are the black masks around the hub's rooms ("Black Outside"), rooms' ground, Guardian's and the Sanctuary's props, and Master's red explosion warnings; all are closed and flat-coloured over white textures, and nothing edits a spline at run time (no game code touches SpriteShape; 11 clips fade the renderers' `m_Color.a`).
- The game caches no geometry (`m_GeometryCached: 0`): Unity 6's package generates it at load. Unity 2018.2 has a generator of its own in the engine (`SpriteShapeUtility`, which the package's 1.x versions called), so the stand-in `Unity.2D.SpriteShape.Runtime` keeps the package's serialized types and its `SpriteShapeController` hands the spline and profile to that generator on enable, filling the scene's own SpriteShapeRenderer (the fades keep working). The parameters are the package's (`UpdateSpriteShapeParameters`, `UpdateSpriteData`). The 4 shapes with no profile draw nothing, as in the game.
- Checked by generating all 109 shapes with the stand-in in the 2018.2 editor (batch mode, `SpriteShapeUtility.Generate` into a mesh) and rendering them: every shape fills its spline, with the edge band around it. Two came out with a spike: 2018.2's generator leaves one edge quad half written (two vertices at the shape's origin) on a short segment between two corners, a thin black line across MirrorRoom's and the Sanctuary's room view. The rule disables those two corners (`CORNER_FIXES`), which the editor confirmed fixes both. Not compared against Unity 6's own output.
- The 12 SpriteSkins are QueenLevel's WhiteLine, a 16 by 0.08 unit line on 89 bones that PinePie's ChainBones swings every frame (Queen's fight and its cutscenes). The stand-in `Unity.2D.Animation.Runtime` deforms it on the CPU in LateUpdate into the SpriteRenderer's deformable buffer (2018.2's `SpriteRendererDataAccessExtensions`), and sets the renderer's bounds to the deformed line (internal `SetLocalAABB`, by reflection; link.xml keeps it).
- The builder writes sprites without bones or weights, and the export's weights are garbled (Unity 6's layout), so the rule writes the game's own skin (bind poses, vertices, weights, read from its Sprite with UnityPy) into each SpriteSkin. The built sprite's 202 vertices are the game's (each matches a skin vertex exactly); deforming them by the scene's saved bone pose gives the curled lines the scene shows.
- In the 06:34 build, levels 4, 21, 26 and 35 (NamelessChurch, MasterLevel, QueenLevel, MirrorRoom) read back with the stand-ins' layouts: every controller's points as the scene has them, the profiles' angle ranges and corners, the skins with all 89 bone references. UnityLinker and IL2CPP keep the generator's and the deformable buffer's engine calls.
- Not yet seen on a PS Vita: the native generator and the deformable buffer on the console, and their cost (the 2D Animation package's own 2018 versions used the same calls).

Assets:

- Textures: on the PS Vita each is at most 1024 pixels on its longer side and DXT-compressed, resampled to powers of two (the PS Vita compresses only those); sprites keep their size in the world. Alpha8 textures (font atlases) stay Alpha8, at most 4096.
- Cubemaps stay uncompressed (the one there is, Unity's default skybox, is tiny); the builder writes RGB24 and RGBA32 cubemaps only.
- Sprites: most of the game's sprites are in no container but in its `sharedassets<n>.assets`, so `sprite_rules.py` reads those too (keyed by texture name). 13,895 of the 13,926 sheet sprites and 391 of 660 single sprites get the game's own mesh; the 31 left (one sheet whose name two textures share) keep the export's outline, which the builder ear-clips where it is concave.
- AnimatorControllers: 41 of 233 have parameters, 44 transitions, 18 blend trees, which the builder doesn't bake. Unity 6's baked controller has 2018.2's runtime layout but for one array (`m_EntityIdValues`), so the builder takes the game's own (`animation.from_game`), read with UnityPy, with its clips pointed at the project's by name. No controller has state machine behaviours or layer masks.
- PostProcessing's Uber shader doesn't decompile; the PS Vita build draws without post-processing ([performance.md](performance.md)).
- Script data: the builder's script type trees match the 2018.2 editor's for all 1,108 script classes the game uses (checked with an editor-built AssetBundle of one instance of each). Unity 2018.2 writes Color32, Rect, Bounds, Matrix4x4, Vector2Int/3Int and Gradient from native storage, writes no field of a generic type but `List<T>` and `ExposedReference<T>`, and writes a PropertyName as its int id.
- Timelines (193 `.playable` assets) are built; without them every PlayableDirector had none.
- Assets that only Resources assets reach (no scene) go to resources.assets too, as in Unity's build: without them the 56 LevelData behind `LevelDataOverview` and about 670 other assets (skills, talismans, items, prefabs, clips) read as null on the console, and GameStartup's load of the title threw.
- The Resources container lists a prefab's root GameObject first, which `Resources.Load` returns: with the smallest fileID first, `Core/ApplicationCore` loaded a child object, and the game's singleton loaded and instantiated the prefab again on every access (seconds a frame).
- The methods UnityEvents call by name are kept from the linker (`methods.xml`, from each call's target type).
- VideoPlayers (32; the PS Vita's 2018.2 player has none) become RubCompat's VideoPlayer, without their clips: the videos aren't converted yet. Its target texture is cleared to transparent, so the tutorial's pop-ups show no video instead of uninitialized video memory.
- UI sprites: where the build stores a texture smaller (or larger) than its image, Unity writes the sprites' rect, border and pixels per unit in the stored texture's pixels, at one scale; UGUI lays images out from those with the texture rect. The builder wrote them in the image's pixels, so UI images drew too small or too big and sliced panels (the pause menu, the settings) took other parts of their atlas. The 101 textures UGUI draws (`tools/builder/ui_sprites.py`) are now stored at one scale, the image in the lower left of the same texture, with their sprites as Unity writes them (`textures.uniform_scale`); 89 of them were affected.
- FMOD for Unity's 13 platform objects are sub-assets of its settings again, where its runtime looks for them; as separate assets FMOD's initialisation failed.
- Fonts by language (`tools/downgrade/font_rules.py`, `compat/Fonts.cs`, all platforms): the game draws nearly all its text through the Chinese pixel font Cubic_11, whose fallbacks give the other scripts, so every level loaded the Chinese and Korean (fusion-pixel) atlases whatever the language.
- The scenes now reference cut-down copies of the two that hold every glyph the other eight languages and the untranslated texts can show (1216 of Cubic's 6670, 16 of fusion-pixel's 11173), each glyph's texels identical to the game's atlas as the PS Vita stores it.
- The full fonts are in Resources and load with zh-TW, zh-CN and ja (Cubic) or ko (fusion-pixel), at startup from the saved language or on a switch in the options; they stay loaded until a restart.
- Checked on a Windows player (`work/fonts`): no glyph is missing that the game's fonts have, in English, after live switches to each CJK language, and after restarts in Chinese and Korean.
- The PS Vita build is English only for now (the user's decision; `RUB_FONTS_ENGLISH=on`, [performance.md](performance.md#memory)): I2's language is forced to English whatever the saved choice or the system language (Russian on the console), the options menu's language button does nothing, and every font English reaches is cut to the glyphs English draws (Cubic keeps the Chinese of the dialogue given as text, the credits and the untranslated texts, which the English game shows too). Font atlases 6.0 to 2.4 MB, 3.63 MB less in every level, and the full fonts leave Resources (about 9 MB of the VPK). Other platforms keep the fonts by language.
- Video memory: Alpha8 font atlases at most 2048 (the Korean and Chinese fallback atlases were 16 MB each, loaded from the start); the finishing-move sheets (`*Execution*`, which every fight loads for every boss) at most 512; the game's R8 render targets stay R8.
- Video memory, per level (`tools/assess/memory_budget.py`; [performance.md](performance.md#memory)): TextMeshPro atlases at 48 texels to the em, the masks at half the screen, smooth textures (light fades, gradients, noise) at a half to an eighth by measured error, the witch's water-splash flipbook at 512. In play GhostLevel goes from about 117 to 87 MB, WitchLevel 201 to 122; `RUB_DXT1A=on` (one-bit-alpha DXT1 for hard-edged sprites, untested on the console) would take every fight but Witch's and Master's under 75 MB.
- Main memory on the PS Vita (mainmem, [performance.md](performance.md#main-memory)): the 26 MB physically contiguous pool backs the GC heap, heap block sorting is on, Boehm grows by a sixth, the held collector collects when less than 10 MB is free (`compat/MainMem.cs`, `Gc.cs`); UniTask's seven-deep `SuppressCancellationThrow` generic recursion is removed (`RUB_TRIM_UNITASK`, `rewriter/MainMem.cs`: generated C++ 802 to 634 MB); 58 of the 156 readable textures, which nothing reads, are non-readable (`mainmem_rules.py`: 2.3-3.8 MB a level). `-rub-memory <s> [types]` and `-rub-memory-watch` measure it. On the console (build of 07:02): 17 MB off the code module, Ghost 60 MB free (was 16), the hub 45-54 (0), PlagueRootLevel loads.
- Scene objects on the PS Vita (mainmem 2, [performance.md](performance.md#scene-objects-mainmem-round-2)): `scene_rules.py` takes out the scenes' inactive subtrees that nothing can activate (no reference from outside, no clip setting their `m_IsActive`, no script that walks the hierarchy above them): 199,000 objects in 50 scenes, PlagueRootLevel 116,000 to 40,000, the hub 64,000 to 45,000 (`RUB_SCENE_CUTS`). On Windows that is 60 MB less allocated in PlagueRoot and 12 MB in the hub. Json.NET loses seven built-in converters the saves never use, and Json.NET and four dead plugins go to the linker instead of being kept whole, and UniTask loses its WhenAll/WhenAny over 2-15 tasks, which nothing calls: generated C++ 651 to 517 MB (`RUB_TRIM_JSON`, `asset_rules.PLATFORM_LINKED`, `RUB_TRIM_UNITASK`). Not yet on the console.
- Render textures get their formats and depth buffers from the game's data (the export had Unity 6's format numbers, which 2018.2 reads as others), and the fixed timestep the game's 0.02 s (the export had 0, which 2018.2 runs as its smallest step): `perf_rules.py`.
- Physics: the export turns 2D physics off (Physics2DSettings `m_AutoSimulation: 0`; Unity 6 says `m_SimulationMode` instead), so no Rigidbody2D moved and the player couldn't walk; the project stage turns it on, and 3D physics off, which the game never steps (its mode is Script) (`asset_rules.PHYSICS_RULES`). Console frame times before the build of 2026-11-21 08:19 were measured without 2D physics.
- Script execution orders: the export's plugin metas have none, so every script ran at order 0 (InControl's manager could set up after the game and clear its input actions). The project stage writes the game's 35 orders (its MonoScripts' `m_ExecutionOrder`) into the plugin metas (`exec_order.py`), and the builder gives Unity's UI classes theirs.
- Readable textures on the PS Vita: only the 16 that particle shape modules name keep their CPU copy (`mainmem_rules.py`); the textures the game hands particle shapes at run time (Combustion_Debuff, ShapeTextureFollowSprite) don't, so the shapes take no texture there (`RUB_SHAPE_TEXTURES=on` keeps them readable).
- Rendering on the PS Vita (`compat/Render.cs`, [performance.md](performance.md#rendering)): sprites that never change are drawn as one mesh per sorting layer, order, material and texture (NestlingLevel's 211 candles and 90 skeletons: 740 sprites in 8 meshes, its fight's 500 drawn renderers down to 137), BeastLevel's 176 grass sprites share 3 materials instead of one each, AmplifyColor_Dark's LUT pass runs on the main camera without a camera of its own, and UGUI no longer looks for layout components on BossUI's animated parts every frame; each has a `-rub-*` flag, and all are checked on a Windows player against screenshots without them. They need a full data build (two MonoBehaviours made at run time); not yet on the console.
- The PS Vita player renders on a thread of its own (`UnityGfxDeviceWorker` in the core dumps) and has two job workers; `-rub-threads` (`compat/Threads.cs`) logs each thread's and core's load, and `-rub-physics-mt on` tries 2D physics on the workers ([performance.md](performance.md#threads)).

## Open

- FMOD Studio on the console: the runtime plays on a Windows test player ([audio.md](audio.md)); its cost, memory and sound on the PS Vita are untested.
- SpriteShape and SpriteSkin on the console (see above).
- TextMeshPro's dynamic font atlases and the 8192x8192 CJK pixel font atlas.
- The fonts by language on the console: the cut atlases in English, and the full Chinese font loading on a switch to Chinese (on hold: the PS Vita build is English only).
- English only on the PS Vita: not yet in a build (registered 2026-11-21 08:50); English at the title with the Russian system language, the small atlases in `RUB_TEXTURES_ALL` and no boxes need the next full build, on Vita3K and the console.
- Ukrainian's Є, І, Ї (and є, і, ї) are in none of the game's fonts, so they draw as boxes, in the game as here.
- Memory, frame rate and load times on the console. [performance.md](performance.md) has the fights' costs, what the PS Vita build changes for its frame rate, and what to try once frame times come in.
- The docs other than this one still describe Huntdown.
- Replacing the settings file on the console: saves are replaced through `RubCompat.Saves.Replace` without an error (a level's save in GhostLevel, 2026-11-21), and the settings use the same call, not yet seen.
- WitchLevel has 85 MB of textures of its own (178, many of them 1024x1024 frames of water splashes): it needs a cap of its own before it fits.
- Main memory: WitchLevel and MasterLevel load (in 20 and 19 s, with 50 and 79 MB of main memory free), but with 1.5 and 2.4 MB of video memory left.
- 60 fps (idle, no input; no fight has been measured under play yet): GhostLevel and PlagueRootLevel hold it on average, with hitches of 45-160 ms; the hub runs at 46 fps and Beast at 36, the main thread's work, EyesTreeLevel and WitchLevel at 22 (EyesTree waits on the GPU), MasterLevel at 7 and NestlingLevel's fight at 2-4 fps, both in their particle systems (above).
- The videos (VP8 WebM) aren't converted: RubCompat's VideoPlayers show nothing.

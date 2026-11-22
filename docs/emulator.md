# Testing on Vita3K

The port runs in a headless Vita3K emulator on the ssh host `green` (Docker, software Vulkan; the `vita3k-debug` skill has the emulator itself).
Use it for correctness checks and playtests, so the real PS Vita, which every port on this PC shares, is used only for timing and memory runs.
Prose here is one sentence per line.

## What compares with the console

- Comparable: which textures load and their sizes (`RUB_TEXTURES`), free video memory (CDRAM), missing art, magenta (a shader that didn't load), exceptions and `RUB_NRE` sites, the order of scene loads, saves.
- Measured on the build of 2026-11-21 04:26: the title's 80.7 MB of textures with 11.4-11.6 MB of CDRAM free, GhostLevel's 5.3 MB free, NestlingLevel's 60.2 MB and the hub's 89.8 MB of textures all match the console's runs.
- Not comparable: frame rates and load times (faster CPU and file reads; several instances share one host), and main memory: Vita3K leaves more LPDDR free (title 130-149 MB against the console's 40), so the console's out-of-memory crashes (hub, PlagueRootLevel) don't happen there.
- Shader output: Vita3K's shader recompiler draws some shader graphs differently from the console (NestlingLevel's Fire flames come out faint or pink, yellow on the console). No magenta on the emulator means none on the console; how fine effects look still needs the console.
- No sound: the emulator's audio is a dummy driver. `-rub-fmod-cost` lines (`RUB_FMOD frame cost ... voices=... playing=...`) show whether events play.

## Install

1. Copy the VPK under the build lock, so it isn't half-written: `uv run tools/downgrade/lock.py run vita-build "rubinite-emu: copy vpk" --wait 3600 -- cp builds/rub-2018.2.19f1-vita.vpk work/emu/rub.vpk`.
2. Upload it and compare hashes: `scp work/emu/rub.vpk green:/opt/vita3k/apps/rub.vpk`, then `sha256sum` on both ends (530 MB takes about 5.5 minutes).
3. Check that no instance runs (`ssh green vita3k ps`): an install while one runs breaks it, and other ports' agents use green's Vita3K too.
4. Install with a short run: `ssh green 'VITA3K_IMG=vita3k-headless-rw vita3k -n 1 shot /opt/vita3k/apps/rub.vpk 30 1'`. It fails to boot the first time (next step).
5. `bash work/emu/emu.sh fixcase`: the VPK has `Media/Modules/il2CppAssemblies.suprx` and the player asks for `Il2CppAssemblies.suprx`; green's file system is case-sensitive, so a symlink goes into the installed copy. Redo it after every reinstall.

After that, run the installed game by its title ID, `RUBI00001`, on any instance.

## Run

`work/emu/emu.sh` wraps the emulator for this port (run it from the repo root):

- `emu.sh run N secs shots [flags...]`: writes the flags to instance N's `ux0:data/rub/args.txt`, runs the game headless for `secs` seconds with `shots` screenshots, and copies the results to `work/emu/runs/<run>/` (`shot*.png`, `vita3k.log`, and `ux0-data/rub/log.txt`, the game's log).
- `emu.sh start N [flags...]`: the same flags, but the game keeps running for input (VNC on green's 127.0.0.1:5900+N).
- `emu.sh key N keys...`, `emu.sh shot N name` (to `work/emu/shots/`), `emu.sh log N [regex]`, `emu.sh stop N`; `work/emu/tap.sh N x y` touches the front screen.
- Flags: Diag reads `ux0:data/rub/args.txt`, as on the console (`tools/downgrade/compat/ProbeFiles.cs`). Each instance has its own `ux0:data` (`/opt/vita3k/inst/N/ux0-data`), so `emu.sh` writes the file there before each run.
- Instances 1-3 run at once for checks that don't need timing (about 2-3 host cores and 2 GB each). The game reaches the title in about 30 s; `-rub-scene <level>` loads a fight about 10-20 s later.
- Saves are per instance, in `/opt/vita3k/inst/N/ux0-user/00/savedata/RUBI00001/persistentdata/Release`.
- More helpers: `emu.sh step N name keys...` (keys, then a screenshot), `emu.sh wait N regex [secs]` (until the game log matches), `emu.sh errs N` (exception/NRE lines counted), `emu.sh pull N name` (game + emulator log to `work/emu/logs/`); `work/emu/talk.sh N` presses Triangle until a dialogue closes; `work/emu/fight2.sh N rounds prefix [w|a|s|d]` focus/critical/attack/roll rounds that stop at death; `work/emu/hunt.sh` walks toward the Ghost; `python -I work/emu/sheet.py out.png cols shots...` makes a labelled contact sheet.
- The game's state: run with `-rub-input-log`, then `emu.sh log N 'RUB_INPUT state'` gives the player's position, state (Idle, Dash, Attack, Aiming, CriticalStrike, Dead), hp, the open menu and the selected button, and which controls the game has enabled (`enables=Co1Da1At1...`).
- Instance 5 has the system language set to Russian (`sys-lang: 8` in its config), for language checks.
- A `run` (headless shot) can hang at its end when Vita3K ignores the wrapper's SIGTERM; the screenshots are already taken. Kill it with `ssh green 'docker exec vita3k-N pkill -9 -f "Vita3K --frontend"'` and the wrapper copies `ux0-data` and returns.
- Scripted fights don't win: each key press over ssh lags 0.5-2 s, and boss damage needs Focus marks and a timed Critical, so the player dies in 10-25 s. Use the emulator for "does it draw and run", the console or a person for "can it be beaten".
- For fights, use the game's own bot instead of keys: `-rub-autoplay` (plus `-rub-god` for long runs), as in docs/performance.md. `RUB_AUTOPLAY t=` heartbeats give the player's HP and position, the target and its HP, and the distance to it every 5 s. A distance that jumps to 50-200 units means somebody was thrown out of the arena.
- The bot doesn't fit the tutorial. It plays lesson 1 by itself, but between lessons its explore phase steers to TutorialLevel's only player sensor, which sits behind the passage that is still closed. Its stick also overrides yours, so you can't walk back to the master. Do the tutorial by hand (`HOLD=300`; `talk.sh` for the dialogues).
- When the link to green is slow (scp of a 400 KB PNG took about 9 s on 2026-11-21 evening), keep screenshots on green:
  - `work/emu/burst.sh N prefix count [gap]` takes count screenshots into `/opt/vita3k/out/rub/<prefix>/` and checks each for magenta there (`magscan.py`, which uses ffmpeg; green has no PIL).
  - `work/emu/tile.sh prefix 4x3` fetches a contact sheet built on green.
  - `work/emu/fetch.sh /opt/vita3k/out/rub/<prefix>/<file>.png` fetches single frames as JPEG.

## Smoke test

`tools/console/smoke.sh` is the quick gameplay gate: Ghost, Beast, Nestling, Master and PlagueRoot at once, one Vita3K instance each, about 90 s of fight each, PASS or FAIL per scene in about 5 minutes of wall time.

```bash
bash tools/console/smoke.sh                         # RUBI00008, 90 s, the five scenes, instances 8-15 that are free
bash tools/console/smoke.sh -a RUBI00008 -s 60 GhostLevel BeastLevel
```

Instances belong to agents (22 Nov): emu 1-2, bugs 3-6, perf4 7, autoplay 8-12, timing 13-15, rubinite-critical 16-22, perf6 23-26.
Pass `-i` with your own range.
An agent that keeps an instance between runs holds its lock, `uv run tools/downgrade/lock.py take vita3k-7 "perf4: <purpose>"`, and releases it when done (`lock.py release vita3k-7 perf4`).
smoke.sh skips an instance that is running, whose lock is held, or whose `/opt/vita3k/inst/<n>/owner.txt` on green names another checkout and is under 20 minutes old.
It then holds `vita3k-<n>` for every instance it uses, inside `lock.py run`, so they are freed however it ends, and it writes their owner.txt.
`work/emu/emu.sh` refuses `args`, `start`, `stop` and `run` on an instance whose lock someone else holds; set `EMU_OWNER=<your name>` for your own.

Each instance runs `-rub-scene <scene> -rub-autoplay monkey -rub-god -rub-smoke <secs>` (`compat/Autoplay.cs`):
- `monkey` mashes the pad from a seed (stick spans, about half of them toward the fight; attack, dash, Focus, Critical, shoot). It has no fight plan, so it has nothing to stall on, and it dashes and gets slowed down far more often than the fight bot.
- `-rub-smoke` arms when the fight starts. The arena is the union of the scene's Cinemachine confiner shapes plus 4 units. Every frame it checks the player, the level boss and the game's `EnemyManager` enemies: outside the arena, or (the player only; enemies teleport by design: Ghost to its puppets, Witch, Guardian) moved further in the frame than 60 units/s (`-rub-smoke-speed`) allows for the frame's real (unscaled) time plus 3 units. A body's velocity isn't checked: the game sets its actors' velocity to x 1/timeScale in its hit-stops (`Actor.OnRebindAnimatorVelocity`, with `fixedDeltaTime` scaled alike), so 400+ units/s at timeScale 0.02 is normal there. The first violation, an exception or a `RUB_NRE` gives `RUB_SMOKE FAIL` with the actor, its position, velocity, Animator clips, state, root motion settings, `timeScale` and `deltaTime`, and the game quits. A fight that never starts fails too. `RUB_SMOKE PASS` comes after the fight time.
- Two of the game's designed moves are let through (timing, 22 Nov): the player held by a boss's grab (`BeCatched`: `BeCatchedAction` puts the player on the boss's catch point every frame, and Nestling's `GrabAttack` flips the boss once mid-grab, so the player jumps across it) has no frame-jump check; enemies get 4 more units of arena (Ghost's Attack1 waits 3 units diagonal of the player, `GhostNode.Attack1.SetReadyPos`, whatever the walls). The throws it is there for were 50-930 units.
- The app needs a code module with the smoke mode. Logs go to `work/smoke/<stamp>/`.

## Emulator-only problems

- **Case-sensitive paths**: the module symlink above.
- **Every file reads as read-only.** Stock Vita3K's `stat_file` gives every file mode 0444, so IL2CPP's `File.Delete` throws UnauthorizedAccessException on an existing file: the settings file and every save after the first failed, and `-rub-scene`'s new game threw and fell back to a bare scene load, with a hundred NREs a frame. The image `vita3k-headless-rw` (`/opt/vita3k/rw` on green, README there) is the same binary with that mode patched to 0666; `emu.sh` uses it (`VITA3K_IMG`). Rebuild it after Vita3K is updated.
- **Saves go elsewhere.** On Vita3K, Unity's `Application.persistentDataPath` is `savedata0:/persistentdata`; on the console it is empty and RubCompat's `Saves` uses `ux0:data/Rubinite`. A save problem seen on one may not happen on the other.
- **Presses get lost** when the game runs well below 60 fps (several instances): hold each key for 300 ms or more (`HOLD=300`).

## Known port problems seen here

- The pad works since the 08:39 build (`RUB_PAD native`): menus, walking, dash, attack, Focus (R), Critical (L), Interact (Triangle), pause (Start), inventory (Select), settings tabs (R).
- On the 10:24 build (work/HANDOFF.md, emu (2), 2026-11-21 ~15:30-17:00): TutorialLevel's lesson 3 (Perfect Dodge) softlocks, so a new game can't reach the hub; most menu panels (pause, settings, inventory, craft, stats, mission failed) draw garbled while their text works; a magenta rectangle flashes in MasterLevel and PlagueRoot; NestlingLevel sets the player on fire right after the walk-in.
- On the 19:49 build (root motion, magenta materials, fire baked, caustics off; work/HANDOFF.md, emu (4), 2026-11-21 20:12-22:40):
  - Fixed:
    - the menu panels draw correctly (pause, settings, inventory, talismans, craft, equipment, dialogs);
    - no magenta in about 130 fight frames;
    - the dash and attacks travel;
    - the tutorial pop-up has no garbage tiles. Its video still doesn't play.
  - New:
    - (Causes, timing, 22 Nov: the game's Actor multiplies the root velocity by 1 / timeScale, and RubCompat's emulated velocity was the clip's game-time speed, so a velocity from a hit's 0.02 slow motion was 50 times the clip's; it reached the bodies at a slow motion's end and, kept by a disabled Actor, on the first frame of the next attack. Fixed by the velocity per real second, `-rub-rm-units real`. And `RigidbodyTopdown`'s knockback friction reverses and grows in frames over 1/8 s, fixed by `-rub-friction-cap`.)
    - Some time into a fight, a boss (Beast, Nestling, Master) or the player (PlagueRoot) is thrown 100-225 units, out of the arena, and the fight can't go on. Root motion is the suspect.
    - Grey boxes cover the lower part of TutorialLevel's props that stand in water.
    - Tutorial lesson 2's last step, against the attacking dummy, can't be done with lagged key presses.
  - Still open:
    - the dummy draws as a white shape after a critical;
    - PlagueRoot's black blob (fixed after this build);
    - Nestling's walk-in ends on the lava (fixed after this build);
    - scrambled small quads.
- The language doesn't survive a restart: I2 stores it with `PlayerPrefs.SetString` and never calls `PlayerPrefs.Save()`, and a PS Vita app never quits cleanly (the title's Quit does nothing), so Unity never writes the prefs (work/HANDOFF.md, emu, 2026-11-21 07:30). Moot for the language since the PS Vita build is English only (`RUB_FONTS_ENGLISH`, fonts 08:51); other PlayerPrefs settings are still lost.
- Other agents may test their own copies under other title IDs (the input agent's `RUBI00009` on instance 4); check `vita3k ps` and leave their instances alone.

## Asking for a check

Post an `EMU REQUEST (rubinite-emu)` line in work/HANDOFF.md's Log: the build (a VPK in builds/, or "the next full build"), the flags or level, what to look at, and screenshots wanted.
Results come back as `emu:` Log lines with screenshot and log paths under `work/emu/`.

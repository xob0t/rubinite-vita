# Building

The pipeline turns your copy of Rubinite into a Unity 2018.2 project, and builds a PS Vita app or a Windows test player from it.
The PS Vita app is built without the Unity editor, by [the builder](builder.md), from files setup extracts from Unity's installers: nothing of Unity is installed, and no Unity license is needed.
The Windows players, and the PS Vita app with `--unity`, are built by the Unity editor.
The pipeline only reads the game.
It writes the export and the Unity projects to `work/`, the players and the VPK to `builds/`, and the logs to `artifacts/`. Every step shows a bar or a spinner while it runs, with what it is on; the tools it runs (the C# compiler, the rewriter, UnityLinker, IL2CPP, the native plugin's build) write their output to logs, `artifacts/downgrade/tools/` for the small ones, and a step that fails prints its log's last lines.
Prose here is one sentence per line, so a diff shows only the sentences that changed.

You need Windows 10 or 11 on x64, and Rubinite from Steam or GOG.
Put the repository at `C:\rubinite`: Unity's IL2CPP crashes if the folder's path is longer than 72 characters, and the build stops with a message before it starts if it is (see [When something fails](#when-something-fails)).
With [uv](https://docs.astral.sh/uv/) installed, the short version is:

```powershell
uv run build.py                 # the PS Vita app: builds/rub-2018.2.19f1-vita.vpk
uv run build.py --windows       # a Windows test player: builds/rub-2018.2.19f1/Rubinite.exe
```

`build.py` runs the setup for your targets (step 1), then the pipeline's stages in order (step 2).
After a failure or a change, run it again.
It skips what is installed and what is up to date.
The builder writes the player's data and AssetBundles again on each run, and reuses the code module when the code hasn't changed; the editor imports only what changed.

## 1. Set up

1. Install Rubinite from Steam or GOG and update it to the current release.
2. Install uv, then open a new terminal so it finds uv:

   ```powershell
   powershell -ExecutionPolicy ByPass -c "irm https://astral.sh/uv/install.ps1 | iex"
   ```

3. Clone the repository, and in its folder run the setup for your targets:

   ```powershell
   uv run tools/setup.py                 # Windows Mono player
   uv run tools/setup.py --vita          # PS Vita app
   uv run tools/setup.py --vita --il2cpp # every target, the Windows IL2CPP player included
   ```

`build.py` runs setup itself, so you can skip step 3.
Setup can run again at any time: it installs what is missing and skips the rest.
In this order, it:

- Runs `uv sync` for the Python packages.
- For the Windows players, and with `--vita --unity`, installs the Unity 2018.2.19f1 editor into `%LOCALAPPDATA%\Unity\Editors\2018.2.19f1`, with the Windows IL2CPP module for `--il2cpp` and the PS Vita module for `--vita --unity`.
- With `--vita`, downloads the editor's and the PS Vita module's installers and extracts what the pipeline and the builder read (CGIncludes, the engine and class libraries, IL2CPP, the built-in resources, the PS Vita player), about 1.2 GB, into `tools/external/unity-2018.2.19f1`, with 7-Zip: an installed one, or 7-Zip's own package from GitHub. Nothing is installed or run. It also installs the current Visual C++ runtime when Windows has an older one: the builder's texture encoder crashes in the 2015 runtime that Unity 2018's installer brings.
- Downloads AssetRipper 2.0.0 into `tools/external/assetripper-2.0.0`, the .NET 8 SDK 8.0.425 into `tools/external/dotnet`, and Mono.Cecil 0.10.0-beta6 from NuGet.
- Finds [the game](#the-game).
- With `--vita`, installs [the PS Vita SDK](#the-ps-vita-sdk), and with `--unity` its tools.
- When it installed the editor: removes the editor's license checks ([the Unity license](#the-unity-license)), turns on the editor's local cache server (Preferences > Cache Server: Local, 40 GB) unless you set that preference yourself (it is a setting of every Unity editor on the machine; `--no-cache-server` leaves it alone), and starts the editor once in batch mode.
- Prints [the doctor's checklist](#checking-the-setup).

Setup checks every download against a pinned hash, and runs a Unity installer, or extracts files from it, only if it carries Unity Technologies' Authenticode signature; the Visual C++ Redistributable must carry Microsoft's.
Installers that need administrator rights ask for them.

| Option | Effect |
| --- | --- |
| `--il2cpp` | Also install the editor's Windows IL2CPP module. An IL2CPP player also needs Visual Studio 2022 Build Tools with "Desktop development with C++"; the doctor checks for them. |
| `--vita` | The PS Vita build: extract Unity's files from its installers (no editor) and install the PS Vita SDK. |
| `--unity` | With `--vita`, what the editor's PS Vita build (`pipeline.py build --unity`) needs instead: the editor and its PS Vita module, Target Manager Server, Publishing Tools, and the license check. |
| `--vita-sdk <path>` | Use your own PS Vita SDK, an archive or a folder, instead of the download. Implies `--vita`. |
| `--vita-sdk-dir <dir>` | Extract the archive or copy the folder here. The default for an archive is `C:\vitasdk`; a folder is used where it is. |
| `--vita-host <address>` | Set `RUB_VITA_HOST`, the console's address, for `vita.py`. |
| `--game <folder>` | Set `RUB_GAME` to this copy of the game. |
| `--yes`, `-y` | Accept every offer (setting a variable for a game or SDK it found, running the SDK's tool installers). Without a terminal to ask in, setup declines and says to rerun with `--yes`. |
| `--dry-run` | Report what setup would do, and change nothing. |
| `--keep-downloads` | Keep the installers and archives in `work/installers`. |
| `--no-unigate` | Keep the editor's license checks, for an editor with a license of its own. `build.py` takes it too. |
| `--no-cache-server` | Leave the editor's cache server preference as it is. |
| `--skip-license-check` | Don't start the editor at the end. |

To download and check installers without installing them, for another machine say:

```powershell
uv run tools/setup.py download editor il2cpp vita assetripper dotnet cecil --to <folder>
```

### The game

The pipeline reads the game from `RUB_GAME` if it is set, else from `C:\Program Files (x86)\Steam\steamapps\common\Rubinite`.
Setup also searches your other Steam libraries, and offers to set `RUB_GAME` if it finds the game in one.
The tools also look in `C:\GOG Games\Rubinite`, and setup finds a GOG install elsewhere from the folder GOG's installer recorded.

The rules were written for Steam build 20193748 and checked on GOG 1.227, both made with Unity 2019.4.13f1. GOG's is the game's older build 277 (Steam's is 279): it has no Steamworks.NET and no analytics, and lacks a few of the later fixes, such as the footstep sounds in water.
The doctor tells it from other releases by the hash of `Rubinite_Data\Managed\Assembly-CSharp.dll`.
Steamworks.NET is replaced with a stub (`STUBBED_ON` in `pipeline.py`), so no player signs in to Steam (GOG's release has no Steamworks.NET).

### The PS Vita SDK

With `--vita`, setup looks for an SDK in `SCE_PSP2_SDK_DIR`, in `C:\vitasdk` and in the SCE folder.
If it finds none, it downloads `PSVITA.zip` (350 MB) from archive.org's [copy of the SDK 3.570 DevNet release](https://archive.org/details/psvita-sdk-3.570-devnet-full), extracts it to `C:\vitasdk\PSVITA\sdk`, and applies Sony's `psp2cgc` and `libc` patches from the same item, which bring it to 3.570.071.
An SDK passed with `--vita-sdk` must be 3.570 or later and have the tools Unity checks for before a build (`psp2snc`, `psp2ld`, `arm-eabi-as`, `psp2snarl`, `psp2bin` and `psp2psarc`).

The builder uses the SDK alone.
The editor's PS Vita build (`--unity`) also runs `psp2ctrl` and `psp2run` from Target Manager Server, and `psp2pubcmd` from Publishing Tools, under `SCE_ROOT_DIR` (usually `C:\Program Files (x86)\SCE`).
With `--vita --unity`, if they are missing, setup offers to run their installers, from the SDK's folder or from the same archive.org item.
Publishing Tools needs .NET Framework 3.5, which setup turns on first.

Setup sets `SCE_PSP2_SDK_DIR`, and with `--unity` `SCE_ROOT_DIR`, for your user.
Shells opened before that don't see them; `build.py` reads both from the registry, but if you run `pipeline.py build` yourself, use a new shell.

### The Unity license

Only the editor's builds need this: the Windows players, and the PS Vita app with `--unity`.
They run the editor in batch mode, and Unity hides the PS Vita target unless the license includes console access.
So setup patches `Unity.exe` with [unigate](https://github.com/xob0t/unigate), downloaded at a pinned commit into `tools/external/unigate`, which keeps the original beside it.
Close Unity before you run setup, since Windows can't write the `Unity.exe` of a running editor.
With a license of your own, pass `--no-unigate`.
To undo the patch, close Unity and run:

```powershell
uv run tools/external/unigate/unigate.py --editor "$env:LOCALAPPDATA\Unity\Editors\2018.2.19f1\Editor" --restore
```

Setup then starts the editor once with an empty project, which takes about a minute, and remembers a pass in `work/license-check.ok` until the editor changes.
`uv run tools/setup.py doctor --license` checks again.

### Checking the setup

```powershell
uv run tools/setup.py doctor                                 # every target
uv run tools/setup.py doctor --target vita                   # one target: vita, windows or il2cpp
uv run tools/setup.py doctor --target vita --unity           # the editor's PS Vita build
```

The doctor prints a checklist of what the targets need, with the command that fixes each missing item, and the free space on the repository's drive.
It changes nothing, and exits with code 1 if a required item is missing.
Items marked `optional` don't stop a build: Mono.Cecil and USCSandbox (fetched or built on first use), the console's address, and a release of the game other than Steam build 20193748 or GOG 1.227.

## 2. Build

```powershell
uv run build.py                       # the PS Vita app
uv run build.py --unity               # the PS Vita app, built by the Unity editor
uv run build.py --windows             # a Windows player with Mono
uv run build.py --il2cpp              # a Windows player with IL2CPP, which runs the code as the PS Vita does
uv run build.py --vita --windows      # both, side by side
uv run build.py --dry-run             # print the setup command and the stages, run nothing
```

`build.py` runs `tools/setup.py` for the targets, then these stages of `tools/downgrade/pipeline.py`:

1. `rip`: AssetRipper exports the game as a 2018.2 project into `work/rip-2018.2.19f1`, shared by the targets. `build.py` skips it while the export comes from the same game files, AssetRipper and settings.
2. `project`: assembles the Unity project in `work/rub-2018.2.19f1-vita`, or `work/rub-2018.2.19f1` for Windows. It rewrites the game's assemblies, decompiles the shaders and applies the asset, bundle and sprite rules.
3. `build`: builds the player and makes the game's AssetBundles again for the target. The builder writes the PS Vita player into `builds/rub-2018.2.19f1-vita` ([builder.md](builder.md)). With `--unity`, and for the Windows players, the editor imports the project in batch mode and builds the player into `builds/rub-2018.2.19f1-vita-unity`, or `builds/rub-2018.2.19f1/Rubinite.exe` (`builds/rub-2018.2.19f1-il2cpp/Rubinite.exe` for IL2CPP).
4. `package`, PS Vita only: makes `builds/rub-2018.2.19f1-vita.vpk` (`-vita-unity.vpk` with `--unity`) with the title ID `RUBI00001`, with LiveArea art from the game's Steam store images.

`build.py` holds a build lock from `tools/downgrade/lock.py` for the whole run: `vita-build` when the targets include the PS Vita, `pc-build` otherwise.
If another job runs the pipeline, it waits.

| Option | Effect |
| --- | --- |
| `--vita`, `--windows`, `--il2cpp` | The targets. Without any, `build.py` builds the PS Vita app. |
| `--unity` | Build the PS Vita app with the Unity editor instead of the builder. Setup then installs the editor and patches its license check. |
| `--game <folder>` | The game's folder, if it isn't in Steam's or GOG's default folder. Setup saves it in `RUB_GAME`. |
| `--vita-sdk <path>`, `--no-unigate` | Passed to setup. |
| `--skip-setup` | Go straight to the pipeline. |
| `--from <stage>` | Start at `rip`, `project`, `build` or `package`, when the earlier stages are done. |
| `--wait <seconds>` | How long to wait for the build lock. The default is 6 hours. |
| `--dry-run` | Print the setup command and the stages, and run nothing. |

### Running the stages one at a time

`tools/downgrade/pipeline.py` runs one stage.
Its platform is `vita` unless you pass `--platform windows`.

```powershell
uv run tools/downgrade/pipeline.py rip                       # always exports again when run alone
uv run tools/downgrade/pipeline.py code                      # rewrite the game's assemblies, list what doesn't resolve
uv run tools/downgrade/pipeline.py link                      # Unity's linker on the rewritten assemblies, without the editor
uv run tools/downgrade/pipeline.py project                   # assemble work/rub-2018.2.19f1-vita
uv run tools/downgrade/pipeline.py build                     # the PS Vita player, with the builder
uv run tools/downgrade/pipeline.py build --unity             # the PS Vita player, imported and built by the editor
uv run tools/downgrade/pipeline.py package                   # builds/rub-2018.2.19f1-vita.vpk (--unity: -vita-unity.vpk)
uv run tools/downgrade/pipeline.py quickcode                 # code changes only, into the last editor build (-vita-unity)
```

For Windows players, pass `--platform windows` to `code`, `link`, `project` and `build`, and `--backend il2cpp` to `build` for IL2CPP.
`loadcheck` loads every rewritten type and compiles every method under the 2018 Mono, so it needs a Windows Mono player.
`build --unity --development` makes Unity's development player.
`build --unity --scenes <a,b>` makes a test build of only some of the build settings' scenes into `builds/rub-2018.2.19f1-vita-scenes`; Rubinite's build has two scenes, and its levels are AssetBundles.
`--game <folder>` reads the game from another folder.

Other jobs on the machine share `work/`, `builds/` and `artifacts/`, so run each stage under a build lock:

```powershell
uv run tools/downgrade/lock.py run vita-build "me: what for" --wait 1800 -- uv run tools/downgrade/pipeline.py project
```

Use `pc-build` for a Windows stage.
A stage that writes the PS Vita build (a PS Vita `build`, `package`, `quickcode`) needs `vita-build`, and stops under `pc-build`.
Without a lock, `pipeline.py` stops if another run holds one, and warns otherwise.

For a code change (the rewriter or RubCompat) to the builder's build, `tools/builder/il2cpp.py` rebuilds just the code module, after `pipeline.py code` and `project`; a whole `build` also writes the data again.
`quickcode` does the same for the editor's build: [vita.md](vita.md#code-changes-without-a-full-build) describes it and what it refuses.
For the builder's build, [snapshot builds](#snapshot-builds) do a code-only build from a commit and check first that it is enough.

The builder's `build` makes the code module on a thread while it writes the data files, since neither reads the other's output.
The one value the module takes from the data is `g_PSP2FileCount`, the number of data files.
The thread takes the number the folder's last build recorded, and the module is built again if the data ends up with another number.
`tools/builder/make.py --serial` builds them one after the other.
A full `build` also removes the data files an older build left in the folder and this one didn't write, such as an old stream file or a class library's resources from an older module, so a reused folder ends up like a new one.
The builder resolves the junctions in its work and project paths, and IL2CPP gets canonical paths too, because the shader-program, UI-sprite and C++ object caches key on them: a worktree or snapshot then shares the main checkout's caches instead of compiling everything again.

### Snapshot builds

`tools/console/snapshot_build.py` builds one commit from a checkout of its own, so that edits made anywhere during the build can't reach it:

```powershell
uv run tools/console/snapshot_build.py --commit vita-port                        # code, link, project, build, package
uv run tools/console/snapshot_build.py --commit vita-port --code-only            # code, link, code module, package
uv run tools/console/snapshot_build.py --commit vita-port --code-only --check-only   # only says whether it may
uv run tools/console/snapshot_build.py --commit <sha> --out C:\rubinite-vita-build\out-x   # into another folder
uv run tools/console/snapshot_build.py --compare <build folder> <build folder>   # file lists and hashes
```

The script resolves the commit before waiting for the build lock and passes that exact hash to the build.
It checks the commit out into `C:\rubinite-vita-build\snap` (`git worktree add --detach`, later `git checkout --detach`), a path of 26 characters, with junctions to the main checkout's `work/`, `builds/`, `artifacts/` and `tools/external` as [worktrees](worktrees.md) have.
The name holds `rubinite-vita`, so `work/bin/throttle.ps1` takes the build's processes too.
The script marks the tree as a build snapshot (`tools/downgrade/stages.py`), and `pipeline.py` runs there only while the marker, `RUB_BUILD_SNAPSHOT`, the tree's commit and its clean state all agree.
In any other linked worktree, `pipeline.py` still stops.
The script holds `vita-build` for the whole run, taking it itself if needed, and posts a line in the HANDOFF Log when it starts and when it ends or fails.
A snapshot data build runs `code`, `link` and `project` before `build` in the same invocation.
If the shared export is stale for the selected commit, put `rip` first in `--stages rip,code,link,project,build,package`.
Each stage writes its output to `work/snapshot/<time>-<commit>/<stage>.out`, and the stage times go to `times.json` there.

After a successful build, the script keeps the game module's symbols (`SymbolFiles/il2CppAssemblies.suprx`) in `work/symbols/<code commit>/`, next to a `symbols.json` with the module's sha256 and fingerprint (`tools/downgrade/build_symbols.py`).
The Log line names the folder.
The runner does the same for every test module it sends to the console, in `work/symbols/module-<module sha256>/`.
Copies are never dropped automatically; each is about 70 MB.
`vita.py crashes` finds a dump's symbols there by the module fingerprint the dump lists, after builds/ and `artifacts/vita/symbols` (which keeps only the last 5 synced).
`nre_sites.py <log>` finds them by the module sha256 in the log's result (`work/console-results/<request>.json`).
`uv run python -I tools/downgrade/build_symbols.py list` lists the copies, and `find <sha256 | fingerprint | commit>` looks one up.

Every builder build writes two files into its build folder:
- `build-info.txt` names the commits of its data and of its code (`+dirty` for a checkout with local edits). It is in the VPK as `app0:build-info.txt`.
- `build-record.json` holds what a code-only build checks against: the data's commit, the serialized layout of its assemblies, the project's and the builder's switches, and the number of data files. It is left out of the VPK.

`--code-only` rebuilds the code module, the native plugins and `boot.config` over the folder's data, then packages.
It refuses in two cases:
- A file that differs between the data's commit and the new one feeds the data. `stages.FILE_STAGES` says which stage each file feeds. In `pipeline.py` and `common.py` the script compares each top-level definition separately, against `stages.MIXED_CODE_SIDE`.
- `make.py --code-only` finds new or missing assemblies, other serialized types or startup methods (the `quickcode` check), or other project or build switches.

For a folder built before build records, pass its data commit with `--data-commit`.
An existing build record takes precedence.
New snapshot data builds also record a fingerprint of the translated project's linker inputs.
A code-only build over that data requires those inputs to match.
The source check in `--check-only` runs without building, so the serialized layout and switches are checked during the actual code-only build.
`--assume-code <path>` counts one file as code after you've read its diff; the line in the Log and the record say so.
`--out` builds into another folder.
For `--code-only`, a new output folder starts as an independent copy of `--base` (`builds/` by default).

### Build switches

These environment variables change what a stage writes.
The list is `BUILD_SWITCHES` in `tools/downgrade/common.py`, and there is one:

| Variable | Values | Default | Read by | What it does |
| --- | --- | --- | --- | --- |
| `RUB_GFX_JOBS` | `on`, `off` | `on`, PS Vita only | `build`, `quickcode` | Writes `gfx-enable-gfx-jobs=1` into the PS Vita build's `Media/boot.config`, so Unity's job workers record the camera's draws beside the render thread. The 2018.2 editor has no setting for it on the PS Vita. `off` leaves it out. |

`pipeline.py` stops before any stage on a value a switch doesn't take, and each stage logs the values in effect.
`project` records the switches with the project and `build` warns when they differ; a full PS Vita `build` records them for `quickcode`, which applies `RUB_GFX_JOBS` itself.

### Time and disk space

| Step | Time |
| --- | --- |
| A first `uv run build.py` from the release ZIP, setup and downloads included | about 25 minutes |
| A builder rebuild (`pipeline.py build`), the code module reused | about 10 minutes |
| The builder's code module alone (`tools/builder/il2cpp.py`) after a code change | about 5 minutes |
| An editor build (`--unity`), with the editor's import of every sound clip | 30 minutes or more |
| An editor rerun that changes a few assets | 4 to 5 minutes |
| `quickcode` (the editor's build) | about 100 s |
| `vita.py sync` of a code change | seconds |

Most of a builder run is encoding the sound into the bundles; most of a first editor build is the editor importing the game's 3,868 sound clips for the target, on one thread.
A change that makes the editor import every clip again takes as long.

A first `uv run build.py` from the release ZIP left 6.4 GB in the folder: 2.8 GB of work files, 1.5 GB in `builds/` (the build and its 521 MB VPK), 2.0 GB of tools in `tools/external` (Unity's files among them) and 0.2 GB of Python packages.
The doctor asks for about 13 GB free on the repository's drive for a first PS Vita or Mono build, 14 GB for IL2CPP, and 4 to 5 GB for a rebuild, plus 3 GB for the export when several targets are built at once; those figures, carried over from Crow Country's port, leave room for the editor's builds.
The editor with its modules wants another 5 GB in `%LOCALAPPDATA%`, and the PS Vita SDK takes about 0.6 GB.

### Reproducible outputs

Two builds of the same tree aim to give the same files.
`pipeline.reproducible_assembly` sets the time stamp, module ID and GUID of the assemblies the pipeline compiles, since the .NET Framework's `csc` has no `/deterministic`.
`pipeline.reproducible_player_data` sorts the lists the editor writes in another order on each build in `globalgamemanagers`, and derives its build GUID from the content; the `[RuntimeInitializeOnLoadMethod]` methods then run in a fixed order, RubCompat's first.
`asset_rules.product_guid` fixes the project's `productGUID`, and `package` gives every file in the VPK the same date and attributes.
`tools/console/snapshot_build.py --compare` compares two build folders file by file.
The code module is never the same twice, since psp2ld links the objects in the order they finish compiling, so the script compares its sections, imports, exports and symbols instead (`il2cpp.compare`).

## 3. Install the PS Vita app

Install `builds/rub-2018.2.19f1-vita.vpk` with VitaShell on a console with HENkaku or Ensō.
After that, `vita.py sync` updates the app from the PC.
[vita.md](vita.md#installing) has the steps and the console tools.

## When something fails

`build.py` stops at the first failure and says what failed.
Fix it and run `build.py` again: it picks up where it stopped.

- "This folder's path is ... characters long": `build.py`, `setup.py --vita` and the builder stop before they start when the repository's folder is deeper than 72 characters, and the doctor lists it as `Folder path`.
  Unity 2018.2's `il2cpp.exe` is a 32-bit .NET Framework program held to Windows' 260-character path limit, whatever Windows' long-path setting, and the longest file it reads, a header of the PS Vita plugin's libil2cpp in `tools/external/unity-2018.2.19f1`, is 186 characters below the folder.
  From a deeper folder the `IL2CPP` step fails with "IL2CPP error: The specified output path is too long to write generated files" and `System.IO.PathTooLongException` in `work/builder/il2cpp/il2cpp.log` (exit code `0xE0434352`); the builder checks the headers' own paths just before it starts `il2cpp.exe`.
  Move the whole folder to a short path such as `C:\rubinite` and run `build.py` again there.
  With Unity's files from an installed editor (under `%LOCALAPPDATA%\Unity\Editors`, no `tools/external/unity-2018.2.19f1`), and for `--unity`, the folder's length doesn't matter.
- The pipeline turns Windows' crash dialogs off for itself and the tools it starts (`SetErrorMode`, which they inherit; `common.no_crash_dialogs`), so a tool that crashes exits rather than waiting behind "has stopped working", and its error is in its log and at the end of the output.
- Setup: a download whose hash doesn't match is deleted, and setup stops; run it again. "unigate could not patch" means Unity is running while the editor still needs the patch; close it. "To do" lines at the end are steps setup couldn't take, such as an offer you declined; `build.py` won't build until they are done.
- The game: "another release than the rules were written for" means your `Assembly-CSharp.dll` differs from Steam build 20193748's and GOG 1.227's. It may still build; if a rule stops in `project`, update the game or have Steam or GOG Galaxy verify its files. "built with Unity ..., the rules expect 2019.4.13f1" has the same fix. If the doctor finds no `Rubinite.exe`, run `uv run tools/setup.py --game <folder>`.
- `rip`: "AssetRipper did not start" or "AssetRipper export produced no project": check `tools/external/assetripper-2.0.0` and `artifacts/downgrade/assetripper.log`.
- `project`: "No .NET 8 SDK" means `tools/external/dotnet` is missing; run setup. A rewriter failure names the assemblies that don't resolve, with its log in `artifacts/downgrade/rewrite-<version>-<platform>.log`. "expected at least ... The export changed or the rule no longer matches it" means a rule matched less than on the export it was written for, usually another release of the game.
- `build` with the builder: each step names what it is on, and a failure prints the step and the file. UnityLinker's log is `work/builder/il2cpp/unitylinker.log`, IL2CPP's `work/builder/il2cpp/il2cpp.log`. [builder.md](builder.md) lists the checks that compare its output with the editor's.
- `build` with the editor: the editor's log is `artifacts/downgrade/build-<version>-<platform>.log` (with `-il2cpp` or `-scenes` for those builds), and the pipeline prints a summary of it. A good build logs `DOWNGRADE_BUILD Succeeded errors=0`; the stage stops on any error in the build report and lists them, and they are also in `<player>.messages.txt` beside the player. "A Unity editor has ... open" means an editor still has the project open. If the editor stops at once, run `uv run tools/setup.py doctor --license`; a failed check leaves its log in `work/license-check.log`. If IL2CPP or the PS Vita steps fail, run `uv run tools/setup.py doctor --target vita`, from a new shell.
- `quickcode`: "No saved PS Vita build to update" means there is no full editor build yet; run `pipeline.py build --unity` once.
- Locks: "Held by another run" means another pipeline holds a build lock; `uv run tools/downgrade/lock.py status` shows who.
- `vita.py`: "Set RUB_VITA_HOST" means the console's address is not set; run `uv run tools/setup.py --vita-host <address>`.

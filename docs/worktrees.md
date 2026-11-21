# Worktrees for agents

Several agents edit the port's tools at the same time.
An agent that edits code can work in a git worktree of its own, so its edits stay out of everyone else's checkout until the orchestrator merges them.
Prose here is one sentence per line, so a diff shows only the sentences that changed.

## Setting one up

The orchestrator makes the worktree from `vita-port`'s last commit, on a branch for the agent:

```bash
git worktree add -b wt/<agent> ../rubinite-vita-<agent> vita-port
cd ../rubinite-vita-<agent>
uv run tools/worktree.py setup     # junctions to the main checkout's untracked folders
uv run tools/worktree.py check     # prints "ok" when the locks resolve to the main checkout's
uv run tools/downgrade/lock.py status   # the same holders as in the main checkout
```

`uv run` makes the worktree its own `.venv` the first time, which takes a few seconds.

Keep the worktree's path at 72 characters or fewer.
IL2CPP reads Unity's files through the tree's own `tools/external` junction, unresolved, so the tree's path is the one it is held to (`common.MAX_ROOT`; [build.md](build.md#when-something-fails)).
T3's worktrees, `C:\Users\admin\.t3\worktrees\rubinite-vita\t3-xxxxxxxx-xxxxxxxxxxxxxxxx`, are 71.

To remove it, take the junctions away first, then the tree:

```bash
uv run tools/worktree.py remove
git worktree remove ../rubinite-vita-<agent>        # --force if it has uncommitted files
git branch -D wt/<agent>                            # once merged
```

Git deletes a tree's files without following a junction, so `git worktree remove` never deletes the shared folders.
This was tested on a junction to a dummy folder.
`worktree.py remove` only unlinks the junctions (`os.rmdir` on a junction leaves its target alone).

## What is shared and what is per tree

`setup` makes a directory junction for each of these untracked folders, to the folder of the same name in the main checkout.
Junctions need no admin rights.

| Folder | Shared through the junction |
| --- | --- |
| `work/` | The `vita-build` and `pc-build` locks, `HANDOFF.md`, the exported and translated projects, the builder and IL2CPP caches, `work/bin`, the Windows test players, every agent's folder. |
| `builds/` | The PS Vita build and VPK. |
| `artifacts/` | The pipeline's logs, `vita.py`'s record of what is on the console, the crash symbols. |
| `tools/external/` | AssetRipper, the .NET SDK, the Unity 2018.2 editor files. |

`lock.py` and `common.py` find `work/` as `<their checkout>/work`, which the junction leads to the main checkout's.
So a lock taken in a worktree is the same file the main checkout's jobs see.
`vita-device` is the global `~/.t3/vita-device.lock` in every checkout.

Each tree has its own copy of everything git tracks: `tools/` (the rewriter, RubCompat, the rules, the builder, `tools/console`), `docs/`, `build.py`.
Each tree also has its own `.venv`.
Anything compiled from `tools/` in a worktree uses that worktree's sources.

## What an agent in a worktree may do

- Edit its own `tools/` and `docs/`.
- Compile and check its edits, and build a private test code module with `tools/console/testmodule.py`:
  ```bash
  uv run tools/console/testmodule.py rewrite <agent> vita            # rewriter + RubCompat + assemblies into work/<agent>/
  uv run tools/downgrade/lock.py run vita-build "<agent>: test code module" --wait 3600 -- \
      uv run tools/console/testmodule.py module <agent>              # code module into work/<agent>/out
  ```
  `rewrite ... --compile-only` only compiles the rewriter and RubCompat; it needs no lock.
  `module` uses the shared IL2CPP cache, so it runs under `vita-build`.
  A test module goes with the current data build only when no serialized type changed.
- Read anything in `work/` and `builds/`, keep its scratch in `work/<agent>/`, and post in the HANDOFF Log.
- Run Vita3K on green with its own app ID, as the agents' `work/<agent>/emu.sh` scripts do.

## What reaches the shared build only through the merge

A worktree's `tools/` edits reach the shared exported project, `work/assemblies-*`, `work/bin` and `builds/` only after the orchestrator merges the branch into `vita-port`.
The console and build owner then runs the pipeline from the main checkout.
To prevent mistakes, `pipeline.py` stops in a linked worktree, and so do the build scripts in `tools/console` (`code.sh`, `codelink.sh`, `codemodule.sh`, `fullpipe2.sh`, `buildpkg.sh`) and the console run script `fight2.sh`.
`RUB_WORKTREE_PIPELINE=1` lifts `pipeline.py`'s stop, for an agent whose brief says so.
`pipeline.py` also runs in a build snapshot that `tools/console/snapshot_build.py` made, a clean checkout of one commit in `C:\rubinite-vita-build\snap` ([build.md](build.md#snapshot-builds)).
IL2CPP gets canonical paths, with the junctions resolved, so every checkout passes the same paths and shares one object cache (`il2cpp.canonical`).
An agent in a worktree doesn't touch the console or the `vita-device` lock.
It asks the console owner in the Log, as the CONSOLE REQUEST lines do.

## Helper scripts (tools/console)

The console helpers agents reuse are tracked in `tools/console`, and each one works from its own checkout's root.
The originals stay in `work/scratch` for the batches that already call them.

| Script | What |
| --- | --- |
| `fight2.sh <name> <s> <flags>` | One console run under `vita-device`. It writes `$RUNS/<name>.*` (default `work/scratch`), then runs `summarize.py` and `nre_sites.py`. `SESSION=session.sh` syncs first. A name listed in `$RUNS/skip-runs.txt` is skipped. |
| `session.sh`, `session_nosync.sh` | Set the flags, launch (after a sync for `session.sh`), poll `perf` every 30 s, then fetch the log and any crash, and quit. |
| `session_ui2.sh`, `session_ui3.sh` | Pause or title menu, then Settings and its pages, with `-rub-shots`. They pull the shots. |
| `summarize.py <log>...` | One line per run: load time, fps and ms after the load, worst frame, free memory, exceptions. |
| `worst.py <log> <scene> [from] [to] [min_visible]` | The heartbeats' average ms and the median and maximum `worst=`. |
| `phases_avg.py <log> [top] [skip] [from_t]` | The average `RUB_PHASES` step ms after the load. |
| `beastcmp.py <log>...` | Beast runs over the beats with the fight on screen. |
| `nre_sites.py <log> [module]` | Names the managed methods of the `RUB_NRE site=` addresses. |
| `pull.py <remote> <local>...` | Fetches files from the console over FTP. |
| `bt_walk.py <guid> [depth]` | Walks a behaviour-tree node graph in the exported project. |
| `edit.py <file> <script.py>` | A line-ending-safe edit. The script gets `s` with `\n` endings and sets it. |
| `logline.py <file>` | Appends the file's text to the HANDOFF Log as one line. |
| `testmodule.py` | A private test code module from this checkout's sources (above). |
| `code.sh`, `codelink.sh`, `codemodule.sh`, `fullpipe2.sh`, `buildpkg.sh` | The build owner's pipeline steps under `vita-build`, with their output in `work/scratch`. They run in the main checkout only. |

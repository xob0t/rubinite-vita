# The console request queue

How an agent gets runs on the PS Vita without writing bash, and how the one runner (`tools/console/runner.py`) runs them.
Prose here is one sentence per line, so a diff shows only the sentences that changed.
The rules the runner enforces are in [performance.md](performance.md#measurement-protocol).

## Filing a request

Write one JSON file into `work/console-queue/`, named `<HHMM>-<agent>-<name>.json`.
That is all: no Log line, no batch script.
Check it first; the runner skips a request that fails these checks and says why.

```bash
uv run tools/console/runner.py check work/console-queue/2230-perf4-physics.json
uv run tools/console/runner.py plan     # the whole queue in run order, with the exact commands; runs nothing
```

```json
{
  "schema": 1,
  "name": "perf4-physics",
  "requester": "perf4",
  "priority": 2,
  "kind": "timing",
  "build": {"module": "work/perf4/out"},
  "smoke": "work/perf4/emu/beast-step.log",
  "summaries": ["frames", "phases", "fightq", "nre"],
  "runs": [
    {"name": "fights", "scenes": ["BeastLevel", "NestlingLevel", "PlagueRootLevel"], "fight_s": 120, "cap_s": 300,
     "flags": ["-rub-physics-prune", "on"],
     "ab": {"switch": "fixed-step=game/auto+max-step=game/0.1", "every": 20},
     "engaged": {"-rub-physics-prune": "RUB_PERF4 (physics )?prune"}}
  ],
  "note": "One line on what the request answers."
}
```

| Key | Meaning |
| --- | --- |
| `name` | Lower case, digits and `-`, unique. The results are `work/console-results/<name>.md` and `.json`. |
| `requester` | The agent's name for reports and HANDOFF Log lines. |
| `priority` | 1 runs first, 5 last. Within a priority, requests for the build already on the console go first (no sync), then filing order. |
| `kind` | `timing` (frame times: fight load only, no probes, a smoke log), `probe` (anything: census, threads, RUB_PROF, stall dumps), `memory`. |
| `build.module` | A test code module's folder (`work/<agent>/out`, from `testmodule.py module`) laid over `builds/`, or leave `build` out for `builds/` as it is. The runner records the module's and the VPK's sha256 in the results. |
| `smoke` | `timing` only: a Vita3K log of the same module (newer than its `il2CppAssemblies.suprx`) that passes `runner.py smoke`: no RUB_NRE, the bot fought, the target within reach 80 % of the fight, its HP fell. |
| `summaries` | Any of `frames`, `phases` (RUB_PHASES over the fight beats), `fightq` (reach and HP), `nre` (named sites), `summarize` (summarize.py's load/heap line), `prof` (the last RUB_PROF lines), `threads`, `memory` (RUB_SCENES mem), `ab`. Frames, the checks and the A/B table are always in. |
| `runs[].scenes` | Build scene names. Several scenes in one run need MultiRun in the module (`-rub-scenes`: one boot, each fight in turn). Without it, one scene per run. |
| `runs[].load` | `fight` (the default: `-rub-autoplay -rub-god -rub-autoplay-seed 1 -rub-mute -rub-heartbeat 5 -rub-phases`), `walk` (the hub), or `none` (probe and memory kinds only). |
| `runs[].fight_s`, `cap_s` | Seconds of fight frames per scene (default 120), and the most a scene may take from its load (default 300). |
| `runs[].flags` | The other flags, one plain word per element: no spaces, quotes, parentheses, `|`, `;`, `&`, `$` or wildcards (batch9's B2 never started with `Canvas:(PlayerUI|BossUI)@`). Each flag must be in the module's RubCompat (its string is in global-metadata.dat). The runner's own flags (`-rub-scene(s)`, `-rub-ab`, `-rub-quit-after`, the load's) are refused. |
| `runs[].ab` | In-session A/B (`-rub-ab`): `switch` is `<change>=<a>/<b>`, several joined by `+`; `every` is the segment length (10-120 s, fight_s at least 4 segments). Only run-time switches: `gpu-mhz cpu-mhz xbar-mhz max-step fixed-step blend-check-every lightmask-every camera-main unitask-idle static-check physics-mt physics-iter vsync-count`. `game` is the value it had. |
| `runs[].engaged` | A regex per flag for the line that shows it took effect, for a flag the runner doesn't know (its table: `ENGAGED` in runner.py). A timing run's flag without one is refused. |
| `emu_title` | For `runner.py run --emu N`: the app ID the module is deployed as on green (default RUBI00005). |

A request that compares variants puts them in one request (same build), as an A/B where the flag switches at run time, or as runs side by side.
Results from two requests are on two builds unless their `build` is the same.

## What the runner does

`uv run tools/console/runner.py run` (the console and build owner, from the main checkout):

1. Reads the queue, drops what fails the checks (printed), orders by priority, and takes the first request. It reads the queue again before each request, so a request filed meanwhile joins by its priority.
2. Holds `vita-device` only per step, so other ports' sessions get the console between runs (`lock.py` queues waiters in arrival order): one short hold `runner: <name> sync (short)` for step 3, then one hold per run, `runner: <name>/<run> (run <i> of <n>, at most <m> min)`. A multi-scene run still holds the console for all its scenes; split long runs so each stays short.
   It waits for every holder and identifies a person's hold (`user: ...` or `USER`).
   The runs done so far are kept in `work/console-results/<name>/.session.json` with the build they ran on. A runner that is stopped and started again picks up after the last finished run if the build is the same, and starts the request over if `builds/` or its module changed. A run that finds the console or the build changed since the sync asks for the sync again first.
3. Holds a `vita-build` reader lock while it fingerprints the build, composes the module over a hard-linked copy of `builds/` if needed, and syncs changed files.
   It reuses a composed build when the data and module files match the previous composition.
4. Per run: `vita.py args` with the run's flags and a `-rub-tag <request>-<run>-<random-id>`, `vita.py launch`, then every 20 s `do "nosleep on; screen on"` and `perf` (kept as `<run>.perf.N`), and from 60 s every 30 s the log.
   The run ends when the log header has the exact tag and the log contains its end line: `RUB_SCENES done` (MultiRun), else `RUB_FRAMES fight` (or `RUB_FRAMES run` without load).
   It also ends when the app is gone for 3 polls after it was seen (the crash dump is pulled), or at the cap (load and boot allowance plus each scene's `cap_s`).
   A crash, and a hang too, can leave the app listed while `perf` shows `app=0.0` with the system shell drawing (`shell=60.0`) and every core idle. Three such polls end the run as `crashed`: the runner quits the app, waits 30 s and pulls the newest dump, if any (check its APP_INFO: other ports share the console's dump folder).
   No fixed sleep: round 4 lost fight lines when the log was fetched before quit-after.
   Then it saves the log to `work/console-results/<name>/<run>.log`, quits the game and clears the launch flags.
5. Battery: before each run, under 30 % (`--min-battery`), it stops and posts "charge the console" in the Log.
6. Checks for a frame summary of each requested scene, load and scene timeouts, and enough measured frames.
   Fight runs verify the target was in reach (< 10) for at least 80 % of the fight and compare each target's HP with its own starting HP; the level boss's `bosshp=` falling counts too (the bot fighting a part: PlagueRoot's snakes count PlagueRootCore down).
   The log must be free of game errors and show that the requested flags and A/B sets took effect.
   The game's speed too (timing, `compat/GameSpeed.cs`): the scene's and each A/B set's `speed=` (game seconds per real second at time scale 1) within 1 +- 0.03, and `speed=` present at all when the run has a setting that can change it ([performance.md](performance.md#measurement-protocol), rule 9). The tables get a game speed column.
   A run that fails a check is marked invalid in the table, with the reason; it is kept, not rerun.
7. Writes `work/console-results/<name>.md` (the fight table, the A/B table with each segment, phases, memory, the problems) and `<name>.json` (the same, for scripts), moves the request to `work/console-queue/done/`, and appends one Log line: `runner: <name> (<requester>) on the console: <valid>/<runs> runs valid; <scene ms p95, A=, B=>; <results path>`.
8. After the queue, if a module was on the console, syncs `builds/` back for the user (`--no-sync-back` to leave it).

`run --only <name>` runs one request, `--max N` the first N.
`run --emu N --only <name>` runs it on green's Vita3K instance N instead (the module deployed there beforehand as `emu_title`; the runner checks the module and metadata hashes): the same args, end lines, pulls and checks, for a smoke test or to check a request before it costs console time.
Vita3K writes results under `work/console-results/vita3k/<instance>/`.
`report <name> [--logs DIR]` reads logs already pulled and writes under `work/console-results/reports/`.
An imported log can verify its launch arguments, while its build hashes are unverified.
`smoke <log>...` runs the fight checks on Vita3K logs.
`RUB_QUEUE` and `RUB_RESULTS` point the runner at another queue and results folder, and `RUB_NO_LOG=1` keeps its line out of the Log (tests).

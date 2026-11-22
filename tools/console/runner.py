"""The console request queue's one runner (docs/console-queue.md; docs/performance.md, "Measurement protocol").

Agents drop request files in work/console-queue/ (one JSON each, format in docs/console-queue.md); this runs them,
highest priority first, and writes work/console-results/<request>.md + .json. On the console it holds vita-device
only per step (one short hold to compose and sync, then one per run), so other ports' sessions get the console
between runs; the queue is read again before each request.

    uv run tools/console/runner.py check [files...]      validate requests (default: the whole queue)
    uv run tools/console/runner.py plan                  the order and the exact commands, running nothing (dry run)
    uv run tools/console/runner.py run [--only NAME] [--max N] [--no-sync-back] [--min-battery 30]
                                                         run the queue on the console (main checkout only)
    uv run tools/console/runner.py run --emu N --only NAME   run one request on green's Vita3K instance N (the
                                                         module must be deployed there as the request's emu_title)
    uv run tools/console/runner.py report NAME [--logs DIR]  (re)write NAME's summary from pulled logs
    uv run tools/console/runner.py smoke LOG...          the fight validity checks on Vita3K logs (the smoke gate)

Per request: the build is composed (a hard-linked copy of builds/ with the module's Media copied in, under a short
vita-build hold), synced (incremental: vita.py sync sends changed files only), then each run: args (with a -rub-tag
the log must echo), launch, keep awake, poll until the log has the run's end line (RUB_SCENES done, RUB_FRAMES fight,
RUB_FRAMES run) or the app is gone or the cap passes, pull the log, quit. Then the checks (NRE, fight validity, engaged
lines, A/B engaged segments) and the summaries. After the queue, builds/ is synced back if a module was on the console.
"""

import argparse
import hashlib
import json
import os
import re
import shlex
import shutil
import statistics
import subprocess
import sys
import time
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / 'work'
# RUB_QUEUE / RUB_RESULTS: another queue and results folder (tests; the real ones are shared through work/)
QUEUE = Path(os.path.abspath(os.environ.get('RUB_QUEUE') or WORK / 'console-queue'))
RESULTS = Path(os.path.abspath(os.environ.get('RUB_RESULTS') or WORK / 'console-results'))


def rel(path: Path):
    try:
        return Path(os.path.abspath(path)).relative_to(ROOT).as_posix()
    except ValueError:
        return str(path)


COMPOSED = WORK / 'console-builds'
DATA = ROOT / 'builds' / 'rub-2018.2.19f1-vita'
VPK = ROOT / 'builds' / 'rub-2018.2.19f1-vita.vpk'
SCENE_LIST = WORK / 'rub-2018.2.19f1-vita' / 'ProjectSettings' / 'EditorBuildSettings.asset'
UV = ['uv', 'run']
VITA = [*UV, 'tools/downgrade/vita.py']
LOCK = [*UV, 'tools/downgrade/lock.py']
GREEN_DATA = '/opt/vita3k/inst/{n}/ux0-data'
GREEN_APP = '/opt/vita3k/data/Vita3K/ux0/app/{title}'

# ---- the request format ----
NAME = re.compile(r'[a-z0-9][a-z0-9-]{1,47}')
SCENE = re.compile(r'[A-Za-z0-9_-]+')
TITLE = re.compile(r'[A-Z0-9]{9}')
# One shell word each, nothing a shell or args.txt could split or eat: batch9's B2 never started with
# '-rub-hide Canvas:(PlayerUI|BossUI)@' (Log 18:25).
BAD_ARG = re.compile(r'[()|;&$`<>"\'\\\s*?!{}]')
KINDS = ('timing', 'probe', 'memory')
LOADS = ('fight', 'walk', 'none')
SUMMARIES = ('frames', 'phases', 'fightq', 'nre', 'summarize', 'prof', 'threads', 'memory', 'ab')
# Probes perturb the frame (RUB_PROF 1.7 us a call; census and visible-top slow frames; memory probes hold LPDDR):
# not in timing runs (docs/performance.md).
PROBES = ('-rub-prof', '-rub-prof-top', '-rub-render-census', '-rub-visible-top', '-rub-textures', '-rub-find',
          '-rub-stall-dump', '-rub-stall-after', '-rub-shot', '-rub-shots', '-rub-memory', '-rub-memory-watch',
          '-rub-particles', '-rub-canvases', '-rub-ui-dirty', '-rub-animators', '-rub-physics-report', '-rub-threads',
          '-rub-directors', '-rub-input-log', '-rub-exceptions', '-rub-mem-top', '-rub-pools', '-rub-watch')
# The runner fills in these flags.
OWN = ('-rub-tag', '-rub-scenes', '-rub-scene', '-rub-ab', '-rub-quit-after', '-rub-autoplay', '-rub-god',
       '-rub-autoplay-seed', '-rub-mute', '-rub-heartbeat')
# The fight load (docs/performance.md): the bot, god mode, muted, heartbeats, phases.
FIGHT_BASE = ['-rub-mute', '-rub-heartbeat', '5', '-rub-phases', '-rub-autoplay', '-rub-god', '-rub-autoplay-seed', '1']
WALK_BASE = ['-rub-mute', '-rub-heartbeat', '5', '-rub-phases', '-rub-autoplay', 'walk']
PROBE_BASE = ['-rub-mute', '-rub-heartbeat', '5']
# Each flag's line that shows it engaged, from what the flag is given (None: the value doesn't matter). A timing run's
# flag without one needs the request's own "engaged" regex.
ENGAGED = {
    # the clock as it is after the set ('GPU 166 MHz, target 166', 'GPU 222 -> 166 MHz'), not the target: on Vita3K
    # the clocks stay ('GPU 222 -> 222 MHz (target 166)')
    '-rub-gpu-mhz': lambda v: rf'CLOCK \w+: GPU (\d+ -> )?{re.escape(v)} MHz' if v != '0' else None,
    '-rub-cpu-mhz': lambda v: rf'CLOCK \w+: ARM (\d+ -> )?{re.escape(v)} MHz' if v != '0' else None,
    '-rub-max-step': lambda v: rf'RUB_PERF3 maximum delta time {re.escape(f"{float(v):.3f}")} s\b',
    '-rub-fixed-step': lambda v: r'RUB_FRAME camera\.main .*fixed step ' + (
        'auto' if v == 'auto' else '0.0160' if v == 'game' else f'{1 / float(v):.4f}' if re.fullmatch(r'[\d.]+', v) else v),
    '-rub-fire': lambda v: rf'RUB_PERF3 fire {v}\b',
    '-rub-caustics': lambda v: rf'RUB_PERF3 .*caustics {v}\b',
    '-rub-grass-merge': lambda v: r'RUB_PERF3 .*grass ' + ('merged' if v == 'on' else 'game'),
    '-rub-blend-check-every': lambda v: rf'RUB_PERF3 .*blend checks every {v} frames',
    '-rub-hide': lambda v: r'RUB_PERF3 hide ',
    '-rub-physics-mt': lambda v: r'RUB_PHYSICS Physics2D\.jobOptions\.useMultithreading on' if v == 'on' else None,
    '-rub-lightmask-every': lambda v: rf'RUB_FRAME light mask camera every {v} frames' if v != '1' else None,
    '-rub-camera-main': lambda v: rf'RUB_FRAME camera\.main {v}\b',
    '-rub-unitask-idle': lambda v: rf'RUB_FRAME .*unitask idle runners {v}\b',
    '-rub-animator-cull': lambda v: rf'RUB_FRAME .*animator culling {v}\b',
    '-rub-cull-sprites': lambda v: rf'RUB_FRAME .*sprite culling {v}\b',
    '-rub-gc-scene': lambda v: rf'RUB_FRAME .*gc at scene loads {v}\b',
    '-rub-static-sprites': lambda v: r'RUB_RENDER static sprites ' + ('on' if v == 'on' else 'off'),
    '-rub-grass-share': lambda v: r'RUB_RENDER .*grass materials ' + ('shared' if v == 'on' else 'game'),
    '-rub-dark-fold': lambda v: r'RUB_RENDER .*dark camera ' + ('folded' if v == 'on' else 'game'),
    '-rub-layout-filter': lambda v: r'RUB_RENDER .*layout marks ' + ('filtered' if v == 'on' else 'game'),
    '-rub-physics-prune': lambda v: r'RUB_PERF4 (physics )?prune' if v == 'on' else None,
    '-rub-physics-interp': lambda v: r'RUB_PERF4 interpolation off' if v == 'off' else None,
    '-rub-threads': lambda v: r'RUB_THREADS found',
    '-rub-prof-top': lambda v: r'RUB_PROF \d+ frames',
    '-rub-phases': lambda v: r'RUB_PHASES timing',
    '-rub-autoplay': lambda v: r'RUB_AUTOPLAY start',
}
# timing (2026-11-22): game speed. The heartbeats and RUB_FRAMES lines of modules with compat/GameSpeed.cs carry speed=,
# the game's seconds (the sum of Time.deltaTime) per process-clock second over the frames at time scale 1, and speedS=,
# those frames' seconds. A scene or A/B set whose speed is off by more than SPEED_TOL (with at least SPEED_MIN_S
# seconds at time scale 1) is a problem: its frame times are for a game that runs too fast or too slow.
# A run with a setting that can change the game's speed (SPEED_FLAGS, SPEED_SWITCHES) and no speed= at all (a module
# from before GameSpeed) is a problem too.
SPEED_TOL = 0.03
SPEED_MIN_S = 10.0
SPEED_FLAGS = {'-rub-fps', '-rub-fixed-step', '-rub-max-step', '-rub-no-vsync', '-rub-physics-cap'}
SPEED_SWITCHES = {'vsync-count', 'fixed-step', 'max-step'}
# Flags that take no value (for reading a request's flags as flag/value pairs).
NO_VALUE = {'-rub-mute', '-rub-god', '-rub-phases', '-rub-no-vsync', '-rub-visible-top', '-rub-input-log', '-rub-directors',
            '-rub-exceptions', '-rub-help', '-rub-bench'}


def die(message):
    sys.exit(f'runner: {message}')


def now():
    return time.strftime('%H:%M:%S')


def sha256(path: Path, cache={}):
    key = (str(path), path.stat().st_mtime_ns, path.stat().st_size)
    if key not in cache:
        h = hashlib.sha256()
        with open(path, 'rb') as f:
            for block in iter(lambda: f.read(1 << 20), b''):
                h.update(block)
        cache[key] = h.hexdigest()
    return cache[key]


def build_scenes():
    if not SCENE_LIST.exists():
        return None
    return re.findall(r'path: .*/([^/\n]+)\.unity', SCENE_LIST.read_text(encoding='utf-8', errors='replace'))


def module_dir(request):
    module = (request.get('build') or {}).get('module')
    return ROOT / module if module else None


def metadata(request):
    """The global-metadata.dat the request runs: its string literals hold every flag RubCompat reads."""
    folder = module_dir(request) or DATA
    path = folder / 'Media' / 'Metadata' / 'global-metadata.dat'
    return path.read_bytes() if path.exists() else b''


def switches():
    """-rub-ab's run-time switches, from compat/MultiRun.cs (Switch_("name", ...))."""
    source = ROOT / 'tools' / 'downgrade' / 'compat' / 'MultiRun.cs'
    return re.findall(r'Switch_\("([a-z0-9-]+)"', source.read_text(encoding='utf-8')) if source.exists() else []


def pairs(flags):
    """A flag list as (flag, first value or None) pairs; a flag's later words (-rub-textures 12 all) go with it."""
    out, i = [], 0
    while i < len(flags):
        flag, j = flags[i], i + 1
        while flag not in NO_VALUE and j < len(flags) and not flags[j].startswith('-rub-'):
            j += 1
        out.append((flag, flags[i + 1] if j > i + 1 else None))
        i = j
    return out


def validate(request, path=None):
    """Problems with a request (empty: it can run). Fills in the defaults."""
    p = []
    where = f'{path.name}: ' if path else ''
    if not isinstance(request, dict):
        return [where + 'request: a JSON object']
    for key in ('name', 'requester', 'priority', 'kind', 'runs'):
        if key not in request:
            p.append(f'missing "{key}"')
    if p:
        return [where + x for x in p]
    if request.get('schema', 1) != 1:
        p.append('schema must be 1')
    if not isinstance(request['name'], str) or not NAME.fullmatch(request['name']):
        p.append(f'name {request["name"]!r}: lower case, digits and -, 2-48 characters')
    if (not isinstance(request['requester'], str) or not request['requester'].strip()
            or not request['requester'].isprintable()):
        p.append('requester: one printable line')
    if type(request['priority']) is not int or not 1 <= request['priority'] <= 5:
        p.append('priority: 1 (first) to 5')
    if request['kind'] not in KINDS:
        p.append(f'kind: one of {KINDS}')
    summaries = request.setdefault('summaries', ['frames', 'phases', 'fightq', 'nre'])
    if not isinstance(summaries, list) or any(s not in SUMMARIES for s in summaries):
        p.append(f'summaries: a list drawn from {SUMMARIES}')
    title = request.get('emu_title', 'RUBI00005')
    if not isinstance(title, str) or not TITLE.fullmatch(title):
        p.append('emu_title: a nine-character app ID (A-Z and digits)')
    build = request.get('build')
    if build is not None and (not isinstance(build, dict) or not isinstance(build.get('module', ''), str)
                              or (build.get('module') and not build['module'].isprintable())):
        p.append('build.module: the path to a module folder')
    if p:
        return [where + x for x in p]
    module = module_dir(request)
    if module is not None:
        for need in ('Media/Modules/il2CppAssemblies.suprx', 'Media/Metadata/global-metadata.dat'):
            if not (module / need).is_file():
                p.append(f'module {rel(module)}: no {need}')
    if not (DATA / 'Media').is_dir():
        p.append(f'no data build in {rel(DATA)}')
    if p:
        return [where + x for x in p]
    meta = metadata(request)
    scenes_known = build_scenes()
    multirun = b'-rub-scenes' in meta
    names = set()
    if not isinstance(request['runs'], list) or not request['runs']:
        p.append('runs: a list of at least one run')
        return [where + x for x in p]
    for run in request['runs']:
        if not isinstance(run, dict):
            p.append('run: a JSON object')
            continue
        name = run.get('name')
        r = f'run {name!r}: '
        if not isinstance(name, str) or not NAME.fullmatch(name):
            p.append(r + 'name: lower case, digits and -')
        elif name in names:
            p.append(r + 'name used twice')
        else:
            names.add(name)
        scenes = run.get('scenes')
        if not isinstance(scenes, list) or not scenes or not all(isinstance(s, str) and SCENE.fullmatch(s) for s in scenes):
            p.append(r + 'scenes: a list of scene names')
            scenes = []
        for s in scenes:
            if scenes_known is not None and s not in scenes_known:
                p.append(r + f'scene {s!r} is not a build scene')
        load = run.setdefault('load', 'fight' if request['kind'] == 'timing' else 'none')
        if load not in LOADS:
            p.append(r + f'load: one of {LOADS}')
        if request['kind'] == 'timing' and load == 'none':
            p.append(r + 'a timing run is under fight load (fight or walk): idle numbers do not count')
        run.setdefault('fight_s', 120)
        run.setdefault('cap_s', 300)
        if (type(run['fight_s']) is not int or type(run['cap_s']) is not int
                or not 20 <= run['fight_s'] <= 600 or not run['fight_s'] < run['cap_s'] <= 900):
            p.append(r + 'fight_s 20-600 and below cap_s, cap_s at most 900 (whole seconds)')
            continue
        flags = run.setdefault('flags', [])
        if not isinstance(flags, list) or not all(isinstance(f, str) for f in flags):
            p.append(r + 'flags: a list of strings, one word each')
            continue
        custom = run.get('engaged', {})
        if not isinstance(custom, dict) or any(not isinstance(v, str) for v in custom.values()):
            p.append(r + 'engaged: an object mapping flags to regex strings')
            continue
        for f in flags:
            if BAD_ARG.search(f) or not f.isprintable() or f.startswith('--'):
                p.append(r + f'argument {f!r}: no spaces, quotes, parentheses, | ; & $ or wildcards (one plain word each)')
        seen_flags = set()
        for flag, value in pairs(flags):
            if flag in seen_flags:
                p.append(r + f'{flag}: repeated flag')
            seen_flags.add(flag)
            if not flag.startswith('-rub-'):
                p.append(r + f'{flag!r} is not after a -rub- flag')
                continue
            if flag in OWN:
                p.append(r + f'{flag} is the runner\'s (use scenes / load / ab / fight_s)')
            if request['kind'] == 'timing' and flag in PROBES:
                p.append(r + f'{flag} is a probe: not in a timing run (kind "probe")')
            if meta and flag.encode() not in meta:
                p.append(r + f'{flag} is not in the build\'s RubCompat (global-metadata.dat): another module?')
            try:
                engaged = custom.get(flag) or (ENGAGED[flag](value or '') if flag in ENGAGED else None)
            except (ValueError, ZeroDivisionError):
                p.append(r + f'{flag}: invalid value {value!r}')
                continue
            if request['kind'] == 'timing' and flag not in ENGAGED and not custom.get(flag):
                p.append(r + f'{flag}: no known engaged line; give one ("engaged": {{"{flag}": "<regex>"}})')
            if engaged:
                try:
                    re.compile(engaged)
                except re.error as e:
                    p.append(r + f'engaged regex for {flag}: {e}')
        ab = run.get('ab')
        if ab is not None:
            if not isinstance(ab, dict) or not isinstance(ab.get('switch'), str):
                p.append(r + 'ab: an object with a switch string')
                continue
            spec = ab['switch']
            every = ab.setdefault('every', 20)
            if not multirun:
                p.append(r + 'ab needs MultiRun (-rub-ab) in the module: build it from wt/infra2 or later')
            for part in spec.split('+'):
                m = re.fullmatch(r'([a-z0-9-]+)=([A-Za-z0-9.,_^@:]+)/([A-Za-z0-9.,_^@:]+)', part)  # perf5: _^@: for hide's keys
                if not m:
                    p.append(r + f'ab switch {part!r}: <change>=<a>/<b>[+...]')
                elif m.group(1) not in switches():
                    p.append(r + f'ab: {m.group(1)} cannot switch at run time; switchable: {" ".join(switches())}')
            if type(every) is not int or not 10 <= every <= 120:
                p.append(r + 'ab every: 10-120 s (whole seconds)')
            elif run['fight_s'] < 4 * every:
                p.append(r + 'ab: fight_s should hold at least 4 segments (A B B A)')
        if len(scenes) > 1 and not multirun:
            p.append(r + 'several scenes need MultiRun (-rub-scenes) in the module; or one run per scene')
    if request['kind'] == 'timing':
        smoke = request.get('smoke')
        if not isinstance(smoke, str) or not smoke or not smoke.isprintable():
            p.append('a timing request names its Vita3K smoke log ("smoke": "work/<agent>/....log"), of this module')
        else:
            log = ROOT / smoke
            if not log.is_file():
                p.append(f'smoke log {smoke} does not exist')
            else:
                built = (module / 'Media' / 'Modules' / 'il2CppAssemblies.suprx') if module else VPK
                if built.exists() and log.stat().st_mtime < built.stat().st_mtime:
                    p.append(f'smoke log {smoke} is older than the module it should test')
                bad = smoke_problems(log)
                if bad:
                    p.append(f'smoke log {smoke} fails: {"; ".join(bad)}')
    return [where + x for x in p]


def load_queue():
    out = []
    for path in sorted(QUEUE.glob('*.json')):
        try:
            request = json.loads(path.read_text(encoding='utf-8'))
        except (OSError, ValueError) as e:
            out.append((path, None, [f'{path.name}: not JSON: {e}']))
            continue
        try:
            problems = validate(request, path)
        except OSError as error:
            problems = [f'{path.name}: {error}']
        out.append((path, request, problems))
    return out


def installed_module():
    state = RESULTS / 'installed.json'
    try:
        return json.loads(state.read_text(encoding='utf-8')).get('module')
    except (FileNotFoundError, ValueError):
        return None


def order(requests):
    """Priority first; within a priority, the build that is on the console first (no sync), then filing order."""
    on = installed_module()
    return sorted(requests, key=lambda t: (t[1]['priority'], (t[1].get('build') or {}).get('module') != on, t[0].name))


# ---- the command lines ----
def run_flags(request, run, tag, multirun):
    load = run['load']
    base = FIGHT_BASE if load == 'fight' else WALK_BASE if load == 'walk' else PROBE_BASE
    flags = ['-rub-tag', tag, *base, *run['flags']]
    if multirun:
        flags += ['-rub-scenes', ','.join(run['scenes']), str(run['fight_s']), str(run['cap_s'])]
    else:
        # the 19:49-style build: one scene, quit-after from the probe's start (~41 s after launch): a ~90 s walk-in
        flags += ['-rub-scene', run['scenes'][0], '-rub-quit-after', str(90 + run['fight_s'])]
    ab = run.get('ab')
    if ab:
        flags += ['-rub-ab', ab['switch'], 'every', str(ab['every'])]
    return flags


def run_cap(run, multirun):
    return 60 + 150 + (len(run['scenes']) * run['cap_s'] if multirun else 90 + run['fight_s'] + 60) + 60


def end_markers(run, multirun):
    if multirun:
        return ['RUB_SCENES done']
    return ['RUB_FRAMES fight' if run['load'] != 'none' else 'RUB_FRAMES run']


def composed_dir(request):
    module = module_dir(request)
    if module is None:
        return DATA
    slug = re.sub(r'[^a-z0-9]+', '-', rel(module).lower()).strip('-')
    return COMPOSED / slug


# ---- targets: the console (vita.py) or a Vita3K instance on green ----
class Console:
    name = 'console'

    def __init__(self, trace):
        self.trace = trace

    def sh(self, cmd, timeout=600, check=False, env=None):
        self.trace(f'$ {" ".join(cmd)}')
        r = subprocess.run(cmd, cwd=ROOT, env=env, capture_output=True, text=True, encoding='utf-8', errors='replace',
                           timeout=timeout)
        out = (r.stdout or '') + (r.stderr or '')
        if check and r.returncode:
            raise RuntimeError(f'{cmd[2:4]} exit {r.returncode}: {out[-400:]}')
        return r.returncode, out

    def sync(self, build: Path, build_locked=False):
        env = {**os.environ, 'PYTHONUTF8': '1'}
        if build_locked:
            # This subprocess only reads the build, and its parent holds a reader lock until it returns.
            locks = os.environ.get('RUB_LOCKS', '').split(',')
            env['RUB_LOCKS'] = ','.join(dict.fromkeys([*filter(None, locks), 'vita-build']))
        rc, out = self.sh([*VITA, 'sync', '--build', rel(build)], timeout=3600, env=env)
        self.trace(out.strip().splitlines()[-1] if out.strip() else '')
        return rc == 0

    def args(self, flags):
        return self.sh([*VITA, 'args', '--', *flags], check=True)[1]

    def launch(self):
        return self.sh([*VITA, 'launch'], check=True)[1]

    def perf(self, timeout=120):
        self.sh([*VITA, 'do', 'nosleep on; screen on'], timeout=min(60, timeout / 2))
        return self.sh([*VITA, 'perf'], timeout=min(60, timeout / 2))[1]

    def alive(self, perf):
        return 'app: RUBI' in perf

    def frozen(self, perf):
        """The app is listed but draws nothing while the system shell draws: a crash or a hang (bugs (5): every Ghost
        run since 9c14b47 stopped like this; the runner waited to its cap and pulled no dump)."""
        m = re.search(r'fps: app=([\d.]+) shell=([\d.]+)', perf)
        return self.alive(perf) and m is not None and float(m.group(1)) == 0 and float(m.group(2)) > 0

    def battery(self, perf):
        m = re.search(r'battery: (\d+)%', perf)
        return int(m.group(1)) if m else None

    def tail(self, timeout=120):
        return self.sh([*VITA, 'log', '--tail', '120'], timeout=timeout)[1]

    def log(self, timeout=300):
        return self.sh([*VITA, 'log'], timeout=timeout)[1]

    def crashes(self, pull):
        return self.sh([*VITA, 'crashes', *(['--pull'] if pull else [])], timeout=600)[1]

    def quit(self):
        return self.sh([*VITA, 'quit'])[1]


class Emu(Console):
    name = 'vita3k'

    def __init__(self, trace, n, title):
        super().__init__(trace)
        if n < 0 or not TITLE.fullmatch(title):
            raise ValueError('invalid Vita3K instance or app ID')
        self.n, self.title = n, title
        self.data = GREEN_DATA.format(n=n)

    def ssh(self, command, stdin=None, timeout=120, check=False):
        self.trace(f'$ ssh green {command}')
        r = subprocess.run(['ssh', 'green', command], input=stdin, capture_output=True, text=True, encoding='utf-8',
                           errors='replace', timeout=timeout)
        out = (r.stdout or '') + (r.stderr or '')
        if check and r.returncode:
            raise RuntimeError(f'Vita3K command exit {r.returncode}: {out[-400:]}')
        return r.returncode, out

    def code_hashes(self):
        media = GREEN_APP.format(title=self.title) + '/Media'
        _, out = self.ssh(f'sha256sum {media}/Modules/il2CppAssemblies.suprx {media}/Metadata/global-metadata.dat',
                          check=True)
        return re.findall(r'^([0-9a-f]{64})\s', out, re.M)

    def sync(self, build):
        return True  # deployed by the agent (its deploy.sh); run() checks the module's sha

    def args(self, flags):
        return self.ssh(f'mkdir -p {self.data}/rub && cat > {self.data}/rub/args.txt && cat {self.data}/rub/args.txt', ' '.join(flags), check=True)[1]

    def launch(self):
        self.ssh(f'vita3k -n {self.n} stop >/dev/null 2>&1; rm -f {self.data}/rub/log.txt', check=True)
        # green's wrapper exits 1 after a good 'vnc' start (its last line is '$g && echo ...' without --gdb): judge the
        # start by the container running, not by the wrapper's status
        return self.ssh(f'VITA3K_IMG=vita3k-headless-rw vita3k -n {self.n} vnc {self.title}; '
                        f'vita3k ps | grep -q "^vita3k-{self.n}\\s"', timeout=180, check=True)[1]

    def perf(self, timeout=120):
        return self.ssh('vita3k ps', timeout=timeout)[1]

    def alive(self, perf):
        return re.search(rf'^vita3k-{self.n}\s', perf, re.M) is not None

    def frozen(self, perf):
        return False

    def battery(self, perf):
        return None

    def tail(self, timeout=120):
        return self.ssh(f'tail -n 120 {self.data}/rub/log.txt', timeout=timeout)[1]

    def log(self, timeout=300):
        return self.ssh(f'cat {self.data}/rub/log.txt', timeout=timeout)[1]

    def crashes(self, pull):
        return ''

    def quit(self):
        return self.ssh(f'vita3k -n {self.n} stop')[1]


# ---- running ----
def post(line):
    """One short dated line in the HANDOFF Log (not with RUB_NO_LOG=1: tests)."""
    if os.environ.get('RUB_NO_LOG'):
        print(f'(no Log line, RUB_NO_LOG) runner: {line}')
        return
    tmp = RESULTS / f'.logline-{uuid.uuid4().hex}.txt'
    try:
        tmp.write_text(f'- {time.strftime("%H:%M")} runner: {line}', encoding='utf-8')
        subprocess.run([*UV, 'python', '-I', 'tools/console/logline.py', str(tmp)], cwd=ROOT, timeout=60)
    finally:
        tmp.unlink(missing_ok=True)


def compose(request, trace):
    """builds/ hard-linked, the module's Media copied over it (as batch9 / console-batch.sh), when not already."""
    module = module_dir(request)
    if module is None:
        return DATA
    dest = composed_dir(request)
    stamp = {
        'module': str(module.resolve()),
        'overlay': {p.relative_to(module).as_posix(): sha256(p) for p in (module / 'Media').rglob('*') if p.is_file()},
        'data': {p.relative_to(DATA).as_posix(): [p.stat().st_size, p.stat().st_mtime_ns]
                 for p in DATA.rglob('*') if p.is_file()},
    }
    symbols = module / 'SymbolFiles' / 'il2CppAssemblies.suprx'
    if symbols.exists():
        stamp['symbols'] = sha256(symbols)
    stamp_file = dest / '.composed.json'
    if stamp_file.exists() and json.loads(stamp_file.read_text()) == stamp:
        trace(f'composed build {rel(dest)} up to date')
        return dest
    trace(f'composing {rel(dest)}')
    if dest.exists():
        shutil.rmtree(dest)
    shutil.copytree(DATA, dest, copy_function=os.link)
    for src in (module / 'Media').rglob('*'):
        if src.is_file():
            target = dest / src.relative_to(module)
            target.parent.mkdir(parents=True, exist_ok=True)
            if target.exists():
                target.unlink()  # a hard link: never write through it into builds/
            shutil.copy2(src, target)
    if symbols.exists():
        target = dest / 'SymbolFiles' / 'il2CppAssemblies.suprx'
        target.parent.mkdir(parents=True, exist_ok=True)
        target.unlink(missing_ok=True)
        shutil.copy2(symbols, target)
    stamp_file.write_text(json.dumps(stamp))
    return dest


def log_args(text):
    """ProbeFiles writes the argument header once, before any measurements."""
    return next((line[6:].split() for line in text.splitlines() if line.startswith('args: ')), [])


def log_tag(text):
    args = log_args(text)
    if '-rub-tag' in args and args.index('-rub-tag') + 1 < len(args):
        return args[args.index('-rub-tag') + 1]
    return None


def end_marker(text, markers):
    return next((marker for marker in markers if re.search(rf'^\d+(?:\.\d+)? {re.escape(marker)}(?: |$)', text, re.M)), None)


def wait_for_end(target, run, tag, multirun, folder, trace):
    """Poll until the run's end line is in its log (after its tag), the app is gone, or the cap: (why, seconds)."""
    cap = run_cap(run, multirun)
    markers = end_markers(run, multirun)
    start = time.monotonic()
    end = start + cap
    seen, gone, i, next_log, mine, frozen = False, 0, 0, start + 60, False, 0
    while (remaining := end - time.monotonic()) > 0:
        time.sleep(min(20, remaining))
        if (remaining := end - time.monotonic()) <= 0:
            break
        i += 1
        try:
            perf = target.perf(timeout=min(120, remaining))
        except subprocess.TimeoutExpired:
            trace('perf poll timed out')
        else:
            (folder / f'{run["name"]}.perf.{i}').write_text(perf, encoding='utf-8')
            if target.alive(perf):
                seen, gone = True, 0
            elif seen:
                gone += 1
            frozen = frozen + 1 if seen and target.frozen(perf) else 0
            if frozen >= 3:
                return 'crashed', time.monotonic() - start
        if (remaining := end - time.monotonic()) <= 0:
            break
        if time.monotonic() >= next_log or gone >= 3:
            next_log = time.monotonic() + 30
            try:
                # After the tag is seen, use the tail to detect an end. Verify the whole log before accepting it.
                if mine and gone < 3:
                    if not end_marker(target.tail(timeout=min(120, remaining)), markers):
                        continue
                    remaining = end - time.monotonic()
                    if remaining <= 0:
                        break
                text = target.log(timeout=min(120, remaining))
            except subprocess.TimeoutExpired:
                trace('log poll timed out')
                continue
            mine = log_tag(text) == tag
            if mine and (hit := end_marker(text, markers)):
                time.sleep(min(5, max(0, end - time.monotonic())))  # the probe's queued lines
                return hit.replace(' ', '-'), time.monotonic() - start
            if gone >= 3:
                return 'app-gone', time.monotonic() - start
    return 'cap', time.monotonic() - start


def result_folder(request, target):
    if target.name == 'console':
        return RESULTS / request['name']
    return RESULTS / 'vita3k' / str(target.n) / request['name']


def prepare(path, request, target, trace):
    """Compose and sync the request's build (console), or check the code deployed on the Vita3K instance.
    Returns (build_info(), multirun)."""
    if target.name == 'console':
        # Lock order matches vita.py sync. Keep one data build through composition, fingerprinting and upload.
        from vita import reading

        with reading(DATA):
            problems = validate(request, path)
            if problems:
                raise RuntimeError('rejected: ' + '; '.join(problems))
            multirun = b'-rub-scenes' in metadata(request)
            build = build_info(request)
            composed = compose(request, trace)
            if not target.sync(composed, build_locked=True):
                raise RuntimeError('sync failed')
            keep_symbols(composed, request, trace)
            (RESULTS / 'installed.json').write_text(json.dumps({'module': build['module'], 'at': now()}))
    else:
        multirun = b'-rub-scenes' in metadata(request)
        build = build_info(request)
        have = target.code_hashes()
        want = [build['module_sha256'], build['metadata_sha256']]
        if have != want:
            raise RuntimeError(f'{target.title} on instance {target.n} has different code or metadata: deploy the requested build')
    return build, multirun


def run_one(request, run, target, trace, min_battery, multirun, folder):
    """One run: battery check, args, launch, wait for the end, pull the log (and crashes), quit. Returns its record."""
    perf = target.perf()
    battery = target.battery(perf)
    if battery is not None and battery < min_battery:
        post(f'STOPPED before {request["name"]}/{run["name"]}: battery {battery} %, under {min_battery} %. Charge the console.')
        raise RuntimeError(f'battery {battery} %')
    tag = f'{request["name"][:20]}-{run["name"][:16]}-{uuid.uuid4().hex[:16]}'
    flags = run_flags(request, run, tag, multirun)
    trace(f'=== {run["name"]} {now()}: {" ".join(flags)}')
    target.args(flags)
    launched = time.monotonic()
    try:
        trace(target.launch().strip()[-200:])
        why, secs = wait_for_end(target, run, tag, multirun, folder, trace)
        trace(f'end: {why} after {secs:.0f} s')
        log = target.log()
        (folder / f'{run["name"]}.log').write_text(log, encoding='utf-8')
        if why == 'crashed':
            # bugs (5): a crash's (or hang's) report is finished once the app is closed (crit6-t3-a's dump came at the
            # runner's quit).
            target.quit()
            time.sleep(30)
        if why in ('app-gone', 'crashed'):
            crash = target.crashes(pull=True)
            (folder / f'{run["name"]}.crash').write_text(crash, encoding='utf-8')
    finally:
        try:
            target.quit()
        finally:
            target.args([])
    return {'name': run['name'], 'flags': flags, 'tag': tag, 'end': why,
            'console_s': round(time.monotonic() - launched), 'tagged': log_tag(log) == tag}


def session(path, request, target, trace, min_battery):
    """One request in one go: prepare, the runs. Returns the run records (logs in work/console-results/<name>/).
    The console runs requests run by run instead (console_request: _prepare, then one _run per vita-device hold)."""
    folder = result_folder(request, target)
    folder.mkdir(parents=True, exist_ok=True)
    build, multirun = prepare(path, request, target, trace)
    records = [run_one(request, run, target, trace, min_battery, multirun, folder) for run in request['runs']]
    return records, build


# ---- reading the logs ----
FRAMES = re.compile(r'RUB_FRAMES (fight|run|scene \S+ i=\d+|ab scene=\S+ seg=\d+ set=[AB].*?engaged=[01]|ab-total scene=\S+ set=[AB].*?segs=\d+) \(([^)]*)\) (frames=.*)')
FIELD = re.compile(r'(\w+%?)=([\d.]+)')
AP = re.compile(r'RUB_AUTOPLAY t=[\d.]+ phase=Fight .*? target=\S+ hp=([\d.]+) start=([\d.]+) dist=([\d.]+)')
AUTOPLAY_SCENE = re.compile(r' scene=(\S+)$')
LOG_ERROR = re.compile(r'^\d+(?:\.\d+)? (?:(?:Error|Exception|Assert): |RUB_(?:INSTALL_FAIL|AB refused|UNHANDLED|EXCEPTION ))', re.M)
# The shipped Steamworks stub produces these on every boot (including valid console logs).
STEAM_INIT_ERRORS = ('Packsize Test returned false', 'DllCheck Test returned false', 'SteamAPI_Init() failed')
SHORT = {'PostLateUpdate.FinishFrameRendering': 'render', 'Update.ScriptRunBehaviourUpdate': 'Update',
         'FixedUpdate.Physics2DFixedUpdate': 'phys2D', 'PreLateUpdate.DirectorUpdateAnimationBegin': 'DirBegin',
         'PreLateUpdate.DirectorUpdateAnimationEnd': 'DirEnd', 'PreLateUpdate.ScriptRunBehaviourLateUpdate': 'Late',
         'PostLateUpdate.PlayerUpdateCanvases': 'canvases', 'FixedUpdate.ScriptRunDelayedFixedFrameRate': 'delayedFixed',
         'PostLateUpdate.UpdateAllRenderers': 'renderers'}


def fields(text):
    return {k: float(v) for k, v in FIELD.findall(text)}


def chunks(lines):
    """The log split per scene: -rub-scenes' 'RUB_SCENES load <scene>' lines, else the -rub-scene's one chunk."""
    out, name, start = [], None, 0
    for i, line in enumerate(lines):
        m = re.search(r'RUB_SCENES load (\S+) i=', line)
        if m:
            if name is not None:
                out.append((name, lines[start:i]))
            name, start = m.group(1), i
    if name is not None:
        out.append((name, lines[start:]))
        return out
    m = next((re.search(r'RUB_DIAG loading (\S+)', l) for l in lines if 'RUB_DIAG loading' in l), None)
    return [(m.group(1) if m else '?', lines)]


def game_errors(lines):
    return [line for line in lines if LOG_ERROR.match(line) and not any(
        f'Error: [Steamworks.NET] {message}' in line for message in STEAM_INIT_ERRORS
    ) and "RUB_EXCEPTION watching UniTask's unobserved exceptions" not in line]


def fight_quality(lines, scene=None):
    """The bot's fight beats, using each target's own starting HP. The HP falls when a beat's target is under its own
    start, or the level boss's (bosshp=, the bot fighting one of its parts: PlagueRoot's snakes count PlagueRootCore down)."""
    dists, hps, floors, boss = [], [], 0, []
    fell = False
    for line in lines:
        m = AP.search(line)
        where = AUTOPLAY_SCENE.search(line)
        if not m or (scene not in (None, '?') and where and where.group(1) != scene):
            continue
        hp, start, dist = map(float, m.groups())
        dists.append(dist)
        hps.append(hp)
        fell |= hp < start
        floor = re.search(r'\bbossfloor[:=](\d+)', line)
        floors += int(floor.group(1)) if floor else 0
        b = re.search(r' bosshp=([\d.]+)', line)
        if b:
            boss.append(float(b.group(1)))
    if not dists:
        return {'beats': 0}
    near = sum(1 for d in dists if d < 10)
    return {'beats': len(dists), 'near_pct': round(100 * near / len(dists)), 'near_beats': near,
            'median_dist': round(statistics.median(dists), 1), 'hp_start': hps[0], 'hp_min': min(hps),
            'hp_end': hps[-1], 'bossfloor': floors, 'boss_hp': [boss[0], min(boss)] if boss else None,
            'hp_fell': fell or floors > 0 or bool(boss) and min(boss) < boss[0]}


def phases(lines, top=9):
    """crit5's fightphases: RUB_PHASES averaged over the fight beats (the line after a HEARTBEAT with fightFrames > 0)."""
    fight, sums, n = False, {}, 0
    for line in lines:
        if 'HEARTBEAT' in line:
            m = re.search(r'fightFrames=(\d+)', line)
            fight = bool(m and int(m.group(1)) > 0)
        elif 'RUB_PHASES ms/frame' in line and fight:
            for k, v in re.findall(r' (\S+?)=([\d.]+)', line):
                sums[k] = sums.get(k, 0) + float(v)
            n += 1
            fight = False
    if not n:
        return None
    avg = sorted(((v / n, k) for k, v in sums.items() if k != 'total'), reverse=True)[:top]
    return {'beats': n, 'total': round(sums.get('total', 0) / n, 1), 'top': [[SHORT.get(k, k), round(v, 1)] for v, k in avg]}


def game_speed(lines):
    """timing: the fight heartbeats' speed= (GameSpeed.cs), weighted by speedS=: mean, lowest and highest beat."""
    beats = []
    for line in lines:
        if 'HEARTBEAT' not in line:
            continue
        f = re.search(r'fightFrames=(\d+)', line)
        m = re.search(r' speed=([\d.]+) speedS=([\d.]+)', line)
        if m and (not f or int(f.group(1)) > 0) and float(m.group(2)) >= 1.0:
            beats.append((float(m.group(1)), float(m.group(2))))
    if not beats:
        return None
    weight = sum(w for _, w in beats)
    return {'beats': len(beats), 's': round(weight, 1), 'mean': round(sum(v * w for v, w in beats) / weight, 3),
            'min': min(v for v, _ in beats), 'max': max(v for v, _ in beats)}


def speed_problem(what, speed, seconds):
    if speed is None or seconds is None or seconds < SPEED_MIN_S or abs(speed - 1) <= SPEED_TOL:
        return None
    return f'{what}: the game runs at {speed:.3f} game s per real s at time scale 1 (over {seconds:.0f} s; allowed 1 +- {SPEED_TOL})'


def speed_settings(run):
    """The run's settings that can change the game's speed."""
    names = [f for f, _ in pairs(run.get('flags', [])) if f in SPEED_FLAGS]
    switch = (run.get('ab') or {}).get('switch', '')
    names += [p.split('=', 1)[0] for p in switch.split('+') if p.split('=', 1)[0] in SPEED_SWITCHES]
    return names


def judge_scene(scene, lines, run, index=None):
    """One scene's numbers and checks."""
    out = {'scene': scene, 'problems': []}
    for line in lines:
        m = FRAMES.search(line)
        if not m:
            continue
        what = m.group(1)
        expected = f'scene {scene} i={index}' if index is not None else ('run' if run['load'] == 'none' else 'fight')
        if what == expected:
            out['frames'] = {**fields(m.group(3)), 'why': m.group(2)}
        elif what.startswith(f'ab-total scene={scene} '):
            s = re.search(r'set=([AB])(.*?) segs=(\d+)', what)
            out.setdefault('ab', {})[s.group(1)] = {'values': s.group(2).strip(), 'segs': int(s.group(3)), **fields(m.group(3))}
        elif what.startswith(f'ab scene={scene} '):
            out.setdefault('ab_segments', []).append({'seg': int(re.search(r'seg=(\d+)', what).group(1)),
                                                      'set': re.search(r'set=([AB])', what).group(1),
                                                      'engaged': what.endswith('engaged=1'), **fields(m.group(3))})
    out['nre'] = sum(1 for l in lines if 'RUB_NRE' in l)
    out['fightq'] = fight_quality(lines, scene)
    out['phases'] = phases(lines)
    out['speed'] = game_speed(lines)
    mem = [l.split('RUB_SCENES mem ', 1)[1] for l in lines if 'RUB_SCENES mem ' in l]
    if mem:
        out['memory'] = mem
    f = out.get('frames')
    if not f:
        out['problems'].append('no RUB_FRAMES line for the scene (cut off?)')
    elif not f.get('frames') or not f.get('s'):
        out['problems'].append('the frame summary has no measured frames')
    elif f['why'].startswith('cap-'):
        out['problems'].append(f'scene reached its time cap ({f["why"]})')
    elif run['load'] != 'none' and f['s'] < 0.5 * run['fight_s']:
        out['problems'].append(f'only {f["s"]:.0f} s of fight frames (wanted {run["fight_s"]})')
    if index is None and not any(re.search(rf'RUB_DIAG scene loaded {re.escape(scene)} \(', line) for line in lines):
        out['problems'].append('no confirmation that the requested scene loaded')
    q = out['fightq']
    if run['load'] == 'fight':
        if not q.get('beats'):
            out['problems'].append('no RUB_AUTOPLAY fight lines')
        else:
            if 5 * q['near_beats'] < 4 * q['beats']:
                out['problems'].append(f'the target in reach (<10) only {q["near_pct"]} % of the fight (median {q["median_dist"]})')
            if not q['hp_fell']:
                out['problems'].append(f'the target\'s HP never fell ({q["hp_start"]:.0f})')
    if run['load'] == 'walk' and not any('RUB_AUTOPLAY t=' in line and ' phase=Walk ' in line
                                         and (not (where := AUTOPLAY_SCENE.search(line)) or where.group(1) == scene)
                                         for line in lines):
        out['problems'].append('no RUB_AUTOPLAY walk lines in the scene')
    if out['nre']:
        out['problems'].append(f'{out["nre"]} RUB_NRE lines')
    # timing: the game's speed, from the scene's RUB_FRAMES (its fight frames), else the fight heartbeats
    sp = out['speed']
    problem = None
    if f and 'speed' in f:
        problem = speed_problem('game speed', f['speed'], f.get('speedS'))
    elif sp:
        problem = speed_problem('game speed (fight heartbeats)', sp['mean'], sp['s'])
    elif speed_settings(run):
        out['problems'].append(f'no speed= in the log (a module from before timing\'s GameSpeed): {", ".join(speed_settings(run))} '
                               'can change the game\'s speed, unchecked')
    if problem:
        out['problems'].append(problem)
    for set_, a in sorted(out.get('ab', {}).items()):
        problem = speed_problem(f'A/B set {set_} ({a["values"]})', a.get('speed'), a.get('speedS'))
        if problem:
            out['problems'].append(problem)
    if run.get('ab'):
        ab = out.get('ab', {})
        if not all(ab.get(s, {}).get('segs', 0) >= 1 for s in 'AB'):
            out['problems'].append('A/B: a set has no engaged segment')
        not_engaged = [s['seg'] for s in out.get('ab_segments', []) if not s['engaged']]
        if not_engaged:
            out['problems'].append(f'A/B segments not engaged (not counted): {not_engaged}')
    return out


def judge_run(run, record, log_text, _kind):
    lines = log_text.splitlines()
    rec = dict(record)
    rec['problems'] = []
    multi = '-rub-scenes' in record['flags']
    parts = chunks(lines)
    rec['scenes'] = [judge_scene(name, part, run, i if multi else None) for i, (name, part) in enumerate(parts, 1)]
    got = [s['scene'] for s in rec['scenes']]
    if got != run['scenes']:
        rec['problems'].append(f'scenes run {got}, asked {run["scenes"]}')
    if record.get('tagged') is False or (record.get('tag') and log_tag(log_text) != record['tag']):
        rec['problems'].append('the pulled log has a different or missing run tag')
    elif record.get('end') == 'from-log' and log_args(log_text):
        actual = log_args(log_text)
        expected = list(record['flags'])
        if '-rub-tag' in actual and log_tag(log_text) is not None:
            actual[actual.index('-rub-tag') + 1] = expected[expected.index('-rub-tag') + 1]
        if actual != expected:
            rec['problems'].append('the log header has different flags from the request')
    if record.get('end') in ('cap', 'app-gone', 'crashed'):
        rec['problems'].append(f'ended by {record["end"]}')
    rec['problems'].extend(line.split(' ', 1)[-1][:160] for line in game_errors(lines))
    if any('RUB_NRE' in line for line in lines) and not any(scene['nre'] for scene in rec['scenes']):
        rec['problems'].append('RUB_NRE before the first scene')
    if any('RUB_SCENES load-timeout ' in line for line in lines):
        rec['problems'].append('a requested scene did not finish loading')
    engaged = {}
    for flag, value in pairs(record['flags']):
        regex = run.get('engaged', {}).get(flag) or (ENGAGED[flag](value or '') if flag in ENGAGED else None)
        if regex:
            engaged[flag] = any(re.search(regex, l) for l in lines if not l.startswith('args: '))
            if not engaged[flag]:
                rec['problems'].append(f'{flag} {value or ""}: no engaged line /{regex}/')
    rec['engaged'] = engaged
    if multi and not end_marker(log_text, ['RUB_SCENES done']):
        rec['problems'].append('no RUB_SCENES done')
    fight_s = sum(s.get('frames', {}).get('s', 0) for s in rec['scenes'])
    rec['fight_s'] = round(fight_s, 1)
    if record.get('console_s'):
        rec['fight_share_pct'] = round(100 * fight_s / record['console_s'])
    rec['valid'] = not rec['problems'] and all(not s['problems'] for s in rec['scenes'])
    return rec


def tool_lines(cmd):
    r = subprocess.run([*UV, 'python', '-I', *cmd], cwd=ROOT, capture_output=True, text=True, errors='replace', timeout=60)
    return (r.stdout + r.stderr).strip()


def keep_symbols(build, request, trace):
    """The sent module's symbols into work/symbols/ (build_symbols.py), so its crash dumps and RUB_NRE sites get game
    names after the module's folder or builds/ is rebuilt. Never fails the session."""
    try:
        sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
        import build_symbols

        module = module_dir(request)
        kept = build_symbols.keep(build, source=f'runner {request["name"]}: {rel(module) if module else rel(DATA)}')
        trace(f'game symbols: {rel(kept.parent) if kept else "none kept"}')
    except Exception as e:  # noqa: BLE001
        trace(f'game symbols not kept: {e}')


def symbols_for(build, request):
    """The game module's symbol file for a session's build (build_info()): the kept copy with its module sha256, else
    the composed folder's (which is the module's if it was not rebuilt since)."""
    try:
        sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
        import build_symbols

        hit = build_symbols.find(module_sha256=(build or {}).get('module_sha256'))
    except Exception:  # noqa: BLE001
        hit = None
    return hit or composed_dir(request) / 'SymbolFiles' / 'il2CppAssemblies.suprx'


def build_info(request):
    media = (module_dir(request) or DATA) / 'Media'
    return {'data': rel(DATA), 'data_vpk_sha256': sha256(VPK) if VPK.exists() else None,
            'module': (request.get('build') or {}).get('module'),
            'module_sha256': sha256(media / 'Modules/il2CppAssemblies.suprx'),
            'metadata_sha256': sha256(media / 'Metadata/global-metadata.dat')}


def report(request, records, folder, target_name, started=None, build=None, output=None):
    """work/console-results/<name>.md and .json; build: build_info() as the session started."""
    output = output or folder.parent
    runs = {r['name']: r for r in request['runs']}
    judged = []
    for record in records:
        log = folder / f'{record["name"]}.log'
        text = log.read_text(encoding='utf-8', errors='replace') if log.exists() else ''
        judged.append(judge_run(runs[record['name']], record, text, request['kind']))
    build = build or build_info(request)
    result = {'request': request['name'], 'requester': request['requester'], 'kind': request['kind'], 'target': target_name,
              'build': build, 'started': started, 'ended': time.strftime('%Y-%m-%d %H:%M'), 'runs': judged,
              'valid': len(judged) == len(runs) and all(r['valid'] for r in judged)}
    (output / f'{request["name"]}.json').write_text(json.dumps(result, indent=1), encoding='utf-8')
    md = [f'# {request["name"]} ({request["requester"]}, {request["kind"]}, {target_name})', '',
          f'Build: {build["data"]} (VPK {(build["data_vpk_sha256"] or "unverified")[:12]})' +
          (f' + module {build["module"]} ({(build["module_sha256"] or "unverified")[:12]})' if build['module'] else ''),
          f'Ended {result["ended"]}. Valid: {"yes" if result["valid"] else "NO"}.', '']
    if request.get('note'):
        md += [request['note'], '']
    md += ['| run | scene | fight s | fps | ms | p50 | p95 | p99 | worst | over33 % | in reach | target HP | game speed | valid |',
           '| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |']
    for r in judged:
        for s in r['scenes']:
            f, q = s.get('frames', {}), s['fightq']
            hp = f'{q["hp_start"]:.0f} -> {q["hp_min"]:.0f}' if q.get('beats') else ''
            sp = s.get('speed') or {}
            speed = f.get('speed', sp.get('mean', ''))
            if sp:
                speed = f'{speed} (beats {sp["min"]}-{sp["max"]})'
            md.append(f'| {r["name"]} | {s["scene"]} | {f.get("s", "")} | {f.get("fps", "")} | {f.get("ms", "")} | {f.get("p50", "")} | '
                      f'{f.get("p95", "")} | {f.get("p99", "")} | {f.get("worst", "")} | {f.get("over33%", "")} | '
                      f'{str(q.get("near_pct", "")) + " %" if q.get("beats") else ""} | {hp} | {speed} | {"yes" if not s["problems"] else "NO"} |')
    if any(s.get('ab') for r in judged for s in r['scenes']):
        md += ['', 'A/B in the same session (engaged segments only; order A B B A):', '',
               '| run | scene | set | values | segs | fps | ms | p50 | p95 | p99 | worst | game speed |', '| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |']
        for r in judged:
            for s in r['scenes']:
                for set_, a in sorted(s.get('ab', {}).items()):
                    md.append(f'| {r["name"]} | {s["scene"]} | {set_} | {a["values"]} | {a["segs"]} | {a.get("fps", "")} | {a.get("ms", "")} | '
                              f'{a.get("p50", "")} | {a.get("p95", "")} | {a.get("p99", "")} | {a.get("worst", "")} | {a.get("speed", "")} |')
                segs = s.get('ab_segments', [])
                if segs:
                    md.append(f'| | | per segment | ' + ' '.join(f'{g["seg"]}{g["set"]}:{g.get("ms", "-")}' + (f'@{g["speed"]}' if 'speed' in g else '') +
                                                               ('' if g['engaged'] else '(not engaged)') for g in segs) + ' | | | | | | | | |')
    wanted = request.get('summaries', [])
    if 'phases' in wanted:
        md += ['', 'RUB_PHASES over the fight beats (ms a frame):', '']
        for r in judged:
            for s in r['scenes']:
                ph = s.get('phases')
                md.append(f'- {r["name"]} {s["scene"]}: ' + (f'{ph["beats"]} beats, total {ph["total"]}: ' +
                          ', '.join(f'{k} {v}' for k, v in ph['top']) if ph else 'no fight beats'))
    if 'memory' in wanted or any(s.get('memory') for r in judged for s in r['scenes']):
        md += ['', 'Memory at each scene\'s load and end (-rub-scenes):', '']
        md += [f'- {m}' for r in judged for s in r['scenes'] for m in s.get('memory', [])]
    for r in judged:
        log = folder / f'{r["name"]}.log'
        extra = []
        if 'summarize' in wanted and log.exists():
            extra.append(tool_lines(['tools/console/summarize.py', str(log)]))
        if 'nre' in wanted and log.exists() and any(s['nre'] for s in r['scenes']):
            sym = symbols_for(build, request)
            extra.append(tool_lines(['tools/console/nre_sites.py', str(log), str(sym)])[:2000])
        text = log.read_text(encoding='utf-8', errors='replace').splitlines() if log.exists() else []
        if 'prof' in wanted:
            extra += [l[:700] for l in text if 'RUB_PROF ' in l][-2:]
        if 'threads' in wanted:
            extra += [l[:500] for l in text if 'RUB_THREADS' in l][-3:]
        md += ['', f'## {r["name"]}', '', f'End: {r["end"]}, {r.get("console_s", "?")} s on the target, {r["fight_s"]} s of fight frames'
               + (f' ({r["fight_share_pct"]} %)' if 'fight_share_pct' in r else '') + f'. Log: {rel(log)}.', '',
               f'Flags: `{" ".join(r["flags"])}`', '',
               'Engaged: ' + (', '.join(f'{k} {"yes" if v else "NO"}' for k, v in r['engaged'].items()) or 'nothing to check')]
        problems = r['problems'] + [f'{s["scene"]}: {p}' for s in r['scenes'] for p in s['problems']]
        md += ['', 'Problems: ' + ('; '.join(problems) if problems else 'none')]
        if extra:
            md += ['', '```', *[e for e in extra if e], '```']
    (output / f'{request["name"]}.md').write_text('\n'.join(md) + '\n', encoding='utf-8')
    return result


def headline(result):
    bits = []
    for r in result['runs']:
        for s in r['scenes']:
            f = s.get('frames', {})
            if f:
                bits.append(f'{r["name"]} {s["scene"].replace("Level", "")} {f.get("ms", "?")} ms p95 {f.get("p95", "?")}')
            for set_, a in sorted(s.get('ab', {}).items()):
                bits.append(f'{set_}={a.get("ms", "?")}')
    return ', '.join(bits)[:300]


def smoke_problems(log: Path):
    """The fight checks on a Vita3K log (no timing): no NRE, the bot fought, the target in reach, its HP fell. No game-speed
    check: Vita3K's 3-10 fps frames pass maximumDeltaTime (0.333 s), which Unity clamps, so its game runs a few % slow."""
    lines = log.read_text(encoding='utf-8', errors='replace').splitlines()
    problems = [line.split(' ', 1)[-1][:160] for line in game_errors(lines)]
    if any('RUB_SCENES load-timeout ' in line for line in lines):
        problems.append('a requested scene did not finish loading')
    for name, part in chunks(lines):
        q = fight_quality(part, name)
        nre = sum(1 for l in part if 'RUB_NRE' in l)
        if nre:
            problems.append(f'{name}: {nre} RUB_NRE')
        if not q.get('beats'):
            if not any('RUB_AUTOPLAY t=' in line and ' phase=Walk ' in line
                       and (not (where := AUTOPLAY_SCENE.search(line)) or where.group(1) == name or name == '?')
                       for line in part):
                problems.append(f'{name}: no fight or walk lines')
            continue
        if 5 * q['near_beats'] < 4 * q['beats']:
            problems.append(f'{name}: target in reach {q["near_pct"]} %')
        if not q['hp_fell']:
            problems.append(f'{name}: HP never fell')
    if any('RUB_NRE' in line for line in lines) and not any('RUB_NRE' in problem for problem in problems):
        problems.append('RUB_NRE before the first scene')
    return problems


# ---- the commands ----
def cmd_check(args):
    paths = [Path(p) for p in args.files] or sorted(QUEUE.glob('*.json'))
    bad = 0
    for path in paths:
        try:
            request = json.loads(path.read_text(encoding='utf-8'))
        except (OSError, ValueError) as e:
            print(f'{path.name}: not JSON: {e}')
            bad += 1
            continue
        try:
            problems = validate(request, path)
        except OSError as error:
            problems = [str(error)]
        print(f'{path.name}: ' + ('ok' if not problems else 'REJECTED\n  ' + '\n  '.join(problems)))
        bad += bool(problems)
    return 1 if bad else 0


def plan_lines(request, target):
    out = []
    multirun = b'-rub-scenes' in metadata(request)
    build = composed_dir(request)
    total = 0
    if target == 'console':
        holder = f'runner: {request["name"]} sync (short)'
        out.append(shlex.join([*LOCK, 'run', 'vita-device', holder, '--wait', '7200', '--',
                               *UV, 'tools/console/runner.py', '_prepare', request['name']]))
        if module_dir(request):
            out.append(f'  compose {rel(build)} under the same vita-build reader lock as sync')
        out.append(f'  {shlex.join([*VITA, "sync", "--build", rel(build)])}')
    for i, run in enumerate(request['runs'], 1):
        flags = run_flags(request, run, f'{request["name"][:20]}-{run["name"][:16]}-RANDOM-ID', multirun)
        cap = run_cap(run, multirun)
        total += cap
        if target == 'console':
            holder = f'runner: {request["name"]}/{run["name"]} (run {i} of {len(request["runs"])}, at most {cap // 60} min)'
            out.append(shlex.join([*LOCK, 'run', 'vita-device', holder, '--wait', '7200', '--',
                                   *UV, 'tools/console/runner.py', '_run', request['name'], run['name']]))
        out += [f'  {shlex.join([*VITA, "args", "--", *flags])}', f'  {" ".join(VITA)} launch',
                f'  every 20 s: vita.py do "nosleep on; screen on"; vita.py perf (battery, app);'
                f' every 30 s from 60 s: vita.py log --tail 120 until {" or ".join(end_markers(run, multirun))} (cap {cap} s)',
                f'  {" ".join(VITA)} log > work/console-results/{request["name"]}/{run["name"]}.log; vita.py quit']
    out.append(f'  then: checks + work/console-results/{request["name"]}.md/.json, one Log line; at most ~{total // 60} min')
    return out


def cmd_plan(_args):
    queue = load_queue()
    good = [(p, r, e) for p, r, e in queue if not e]
    for p, r, e in queue:
        if e:
            print(f'SKIP {p.name} (rejected): ' + '; '.join(e))
    on = installed_module()
    print(f'{len(good)} request(s) to run, on the console now: {on or "builds/"}')
    for i, (p, r, _) in enumerate(order(good), 1):
        print(f'\n[{i}] {r["name"]} p{r["priority"]} {r["kind"]} from {r["requester"]} ({p.name}), module {(r.get("build") or {}).get("module") or "builds/"}'
              f', MultiRun {"yes" if b"-rub-scenes" in metadata(r) else "no"}')
        print('\n'.join(plan_lines(r, 'console')))
    if any(module_dir(r) for _, r, _ in good):
        command = [*LOCK, 'run', 'vita-device', 'runner: sync builds/ back', '--wait', '7200', '--',
                   *UV, 'tools/console/runner.py', '_sync_back']
        print(f'\nthen: {shlex.join(command)}')
    return 0


def in_worktree():
    return (ROOT / '.git').is_file()


def user_holds():
    """The vita-device holder's text when it is a person ("user: ...", or USER anywhere): never taken from them."""
    sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
    import lock
    text = (lock.holder_of('vita-device') or '').strip()
    return text if lock.user_holder(text) else None


def cmd_run(args):
    if args.emu is None and in_worktree() and not os.environ.get('RUB_WORKTREE_CONSOLE'):
        die('the console runs from the main checkout only (docs/worktrees.md); --emu N works anywhere')
    if args.emu is not None and args.emu < 0:
        die('--emu must be non-negative')
    synced_module = False
    failed = False
    attempted = set()
    rejected = set()
    while len(attempted) < args.max:  # the queue is read again before each request: new requests join by priority
        queue = []
        for path, request, errors in load_queue():
            if errors:
                if path.name not in rejected:
                    print(f'rejected {path.name}: ' + '; '.join(errors))
                    rejected.add(path.name)
            elif (not args.only or request['name'] == args.only) and request['name'] not in attempted:
                queue.append((path, request, errors))
        if not queue:
            break
        path, request, _ = order(queue)[0]
        attempted.add(request['name'])
        if args.emu is None:
            holder = user_holds()
            if holder:
                print(f'the user holds the console ("{holder}"): waiting for them')
            rc = console_request(request, args.min_battery)
            synced_module |= bool(module_dir(request)) and installed_module() is not None
        else:
            target = Emu(tracer(request, args.emu), args.emu, request.get('emu_title', 'RUBI00005'))
            rc = run_session(path, request, target, args.min_battery)
        if rc:
            failed = True
            print(f'session {request["name"]} exit {rc}')
            if rc == 3:  # battery
                break
            if rc == SYNC_FAILED:
                post(f'runner STOPPED: the sync for {request["name"]} failed (the console unreachable?); the queue is '
                     'left as it is: start the runner again once vita.py perf answers')
                return SYNC_FAILED
    if not attempted:
        print('nothing to run')
    if synced_module and args.emu is None and not args.no_sync_back:
        back = subprocess.run([*LOCK, 'run', 'vita-device', 'runner: sync builds/ back (short)', '--wait', '7200', '--',
                               *UV, 'tools/console/runner.py', '_sync_back'], cwd=ROOT)
        failed |= back.returncode != 0
    return int(failed)


def tracer(request, instance=None):
    folder = RESULTS / request['name'] if instance is None else RESULTS / 'vita3k' / str(instance) / request['name']
    folder.mkdir(parents=True, exist_ok=True)
    trace_file = folder / 'runner.trace'

    def trace(text):
        line = f'{now()} {text}'
        print(line, flush=True)
        with open(trace_file, 'a', encoding='utf-8') as f:
            f.write(line + '\n')
    return trace


def find(name, pending=False):
    found = [(path, request, errors) for path, request, errors in load_queue()
             if isinstance(request, dict) and request.get('name') == name]
    if len(found) > 1:
        die(f'multiple queued requests named {name!r}')
    if found:
        path, request, errors = found[0]
        if errors:
            die('; '.join(errors))
        return path, request
    for path in sorted((QUEUE / 'done').glob('*.json')):
        try:
            request = json.loads(path.read_text(encoding='utf-8'))
        except (OSError, ValueError):
            continue
        if isinstance(request, dict) and request.get('name') == name:
            if pending:
                return None, None  # a previous runner finished while we were waiting for the device
            validate(request, path)  # fill defaults for historical reports
            return path, request
    die(f'no request {name!r} in {rel(QUEUE)} or its done/')


def run_session(path, request, target, min_battery):
    trace = target.trace
    problems = validate(request, path)
    if problems:
        trace('rejected: ' + '; '.join(problems))
        return 2
    started = time.strftime('%Y-%m-%d %H:%M')
    try:
        records, build = session(path, request, target, trace, min_battery)
    except (RuntimeError, subprocess.TimeoutExpired) as e:
        trace(f'stopped: {e}')
        post(f'{request["name"]} ({request["requester"]}) STOPPED on {target.name}: {e}')
        return 3 if 'battery' in str(e) else 1
    finish(path, request, records, build, started, target, trace)
    return 0


def finish(path, request, records, build, started, target, trace):
    """The report, the request moved to done/ (console), one Log line."""
    folder = result_folder(request, target)
    result = report(request, records, folder, target.name, started, build)
    done = QUEUE / 'done'
    done.mkdir(exist_ok=True)
    if target.name == 'console' and path.parent == QUEUE:
        path.replace(done / path.name)
    valid = sum(r['valid'] for r in result['runs'])
    post(f'{request["name"]} ({request["requester"]}) on the {target.name}: {valid}/{len(result["runs"])} runs valid; '
         f'{headline(result)}; {rel(folder.parent)}/{request["name"]}.md')
    trace(f'done: {rel(folder.parent)}/{request["name"]}.md')


# ---- the console, run by run: one short vita-device hold to compose and sync, then one hold per run, so other ports'
# sessions get the console between runs (lock.py queues waiters in arrival order). The runs done so far are kept in
# work/console-results/<name>/.session.json with the build they ran on; a request picks up there when the build is the
# same, and starts over when builds/ or its module changed in between (one request = one build). ----
SESSION_STATE = '.session.json'
NOT_INSTALLED, ALREADY_DONE, SYNC_FAILED = 4, 5, 6  # _prepare/_run exit codes: sync again first; completed elsewhere;
# the sync failed (the console unreachable: 'run' stops instead of failing every request in turn)


def state_path(request):
    return RESULTS / request['name'] / SESSION_STATE


def runs_key(request):
    return hashlib.sha256(json.dumps(request['runs'], sort_keys=True).encode()).hexdigest()


def read_state(request):
    try:
        return json.loads(state_path(request).read_text(encoding='utf-8'))
    except (FileNotFoundError, ValueError):
        return None


def write_state(request, state):
    path = state_path(request)
    path.parent.mkdir(parents=True, exist_ok=True)
    part = path.with_name(path.name + '.part')
    part.write_text(json.dumps(state, indent=1), encoding='utf-8')
    part.replace(path)


def cmd_prepare(args):
    require_runner_lock('vita-device')
    path, request = find(args.name, pending=True)
    if request is None:
        print(f'{args.name} was already completed')
        return ALREADY_DONE
    trace = tracer(request)
    try:
        build, multirun = prepare(path, request, Console(trace), trace)
    except (RuntimeError, subprocess.TimeoutExpired) as e:
        trace(f'stopped: {e}')
        if str(e) == 'sync failed':  # the console is unreachable (off, asleep, no FTP): every request would fail
            return SYNC_FAILED
        post(f'{request["name"]} ({request["requester"]}) STOPPED on console: {e}')
        return 1
    old = read_state(request)
    same = bool(old) and old.get('build') == build and old.get('runs_key') == runs_key(request)
    records = old['records'] if same else []
    if records:
        trace(f'resuming: {", ".join(r["name"] for r in records)} already ran on this build')
    elif old:
        trace('earlier runs were on another build or another version of the request: starting over')
    write_state(request, {'build': build, 'multirun': multirun, 'runs_key': runs_key(request),
                          'started': old['started'] if same else time.strftime('%Y-%m-%d %H:%M'), 'records': records})
    return 0


def cmd_run_one(args):
    require_runner_lock('vita-device')
    path, request = find(args.name, pending=True)
    if request is None:
        print(f'{args.name} was already completed')
        return ALREADY_DONE
    trace = tracer(request)
    state = read_state(request)
    if state is None or installed_module() != state['build']['module'] or build_info(request) != state['build']:
        trace(f'{args.run}: the console or the build changed since the sync: syncing again')
        return NOT_INSTALLED
    if any(r['name'] == args.run for r in state['records']):
        return 0
    run = next(r for r in request['runs'] if r['name'] == args.run)
    target = Console(trace)
    folder = result_folder(request, target)
    folder.mkdir(parents=True, exist_ok=True)
    try:
        record = run_one(request, run, target, trace, args.min_battery, state['multirun'], folder)
    except (RuntimeError, subprocess.TimeoutExpired) as e:
        trace(f'stopped: {e}')
        post(f'{request["name"]} ({request["requester"]}) STOPPED on console at {args.run}: {e}')
        return 3 if 'battery' in str(e) else 1
    state['records'].append(record)
    write_state(request, state)
    return 0


def console_request(request, min_battery):
    """One request on the console, run by run. 0 done (or completed elsewhere), 1 failed, 3 battery."""
    name = request['name']
    multirun = b'-rub-scenes' in metadata(request)
    n = len(request['runs'])

    def hold(holder, *command):
        return subprocess.run([*LOCK, 'run', 'vita-device', holder, '--wait', '7200', '--',
                               *UV, 'tools/console/runner.py', *command], cwd=ROOT).returncode

    def sync():
        return hold(f'runner: {name} sync (short)', '_prepare', name)

    rc = sync()
    resyncs = 0
    while rc == 0:
        state = read_state(request)
        done = {r['name'] for r in (state or {}).get('records', [])}
        todo = [r for r in request['runs'] if r['name'] not in done]
        if state is None or not todo:
            break
        run = todo[0]
        rc = hold(f'runner: {name}/{run["name"]} (run {n - len(todo) + 1} of {n}, at most '
                  f'{run_cap(run, multirun) // 60} min)', '_run', name, run['name'], '--min-battery', str(min_battery))
        if rc == NOT_INSTALLED and resyncs < 2:
            resyncs += 1
            rc = sync()
    if rc == ALREADY_DONE:
        return 0
    if rc:
        return rc
    path, pending = find(name, pending=True)
    state = read_state(request)
    if pending is None or state is None:
        return 0
    target = Console(tracer(request))
    finish(path, pending, state['records'], state['build'], state['started'], target, target.trace)
    state_path(request).replace(state_path(request).with_name('.session-done.json'))
    return 0


def require_runner_lock(name):
    sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
    import lock

    if name not in lock.held_here() or not lock.ours(name):
        die(f'this command needs lock.py run {name}')


def cmd_session(args):
    require_runner_lock('vita-device')
    path, request = find(args.name, pending=True)
    if request is None:
        print(f'{args.name} was already completed')
        return 0
    return run_session(path, request, Console(tracer(request)), args.min_battery)


def cmd_sync_back(_args):
    require_runner_lock('vita-device')
    if not Console(print).sync(DATA):
        return 1
    (RESULTS / 'installed.json').write_text(json.dumps({'module': None, 'at': now()}))
    return 0


def cmd_compose(args):
    require_runner_lock('vita-build')
    _, request = find(args.name)
    compose(request, tracer(request))
    return 0


def cmd_report(args):
    _, request = find(args.name)
    output = RESULTS / 'reports'
    output.mkdir(parents=True, exist_ok=True)
    folder = Path(args.logs) if args.logs else RESULTS / request['name']
    previous_file = RESULTS / f'{request["name"]}.json'
    previous = json.loads(previous_file.read_text(encoding='utf-8')) if not args.logs and previous_file.is_file() else {}
    saved_runs = {r['name']: r for r in previous.get('runs', [])}
    records = []
    for run in request['runs']:
        if run['name'] in saved_runs:
            records.append(saved_runs[run['name']])
            continue
        log = folder / f'{run["name"]}.log'
        header = log_args(log.read_text(encoding='utf-8', errors='replace')) if log.is_file() else []
        flags = run_flags(request, run, '?', '-rub-scenes' in header)
        records.append({'name': run['name'], 'flags': flags, 'end': 'from-log', 'tagged': None})
    build = previous.get('build') or {'data': rel(DATA), 'data_vpk_sha256': None,
                                      'module': (request.get('build') or {}).get('module'), 'module_sha256': None}
    result = report(request, records, folder, args.target, build=build, output=output)
    print(f'{rel(output)}/{request["name"]}.md: valid {result["valid"]}; {headline(result)}')
    return 0


def cmd_smoke(args):
    bad = 0
    for log in args.logs:
        problems = smoke_problems(Path(log))
        print(f'{log}: ' + ('pass' if not problems else 'FAIL: ' + '; '.join(problems)))
        bad += bool(problems)
    return 1 if bad else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest='command', required=True)
    p = sub.add_parser('check')
    p.add_argument('files', nargs='*')
    sub.add_parser('plan')
    p = sub.add_parser('run')
    p.add_argument('--only')
    p.add_argument('--max', type=int, default=99)
    p.add_argument('--emu', type=int)
    p.add_argument('--no-sync-back', action='store_true')
    p.add_argument('--min-battery', type=int, default=30)
    p = sub.add_parser('_session')
    p.add_argument('name')
    p.add_argument('--min-battery', type=int, default=30)
    p = sub.add_parser('_prepare')
    p.add_argument('name')
    p = sub.add_parser('_run')
    p.add_argument('name')
    p.add_argument('run')
    p.add_argument('--min-battery', type=int, default=30)
    sub.add_parser('_sync_back')
    p = sub.add_parser('_compose')
    p.add_argument('name')
    p = sub.add_parser('report')
    p.add_argument('name')
    p.add_argument('--logs')
    p.add_argument('--target', default='console')
    p = sub.add_parser('smoke')
    p.add_argument('logs', nargs='+')
    args = parser.parse_args()
    QUEUE.mkdir(parents=True, exist_ok=True)
    RESULTS.mkdir(parents=True, exist_ok=True)
    return {'check': cmd_check, 'plan': cmd_plan, 'run': cmd_run, '_session': cmd_session, '_prepare': cmd_prepare,
            '_run': cmd_run_one, '_compose': cmd_compose,
            '_sync_back': cmd_sync_back, 'report': cmd_report, 'smoke': cmd_smoke}[args.command](args)


if __name__ == '__main__':
    sys.exit(main())

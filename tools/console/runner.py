"""The console request queue's one runner (docs/console-queue.md; docs/performance.md, "Measurement protocol").

Agents drop request files in work/console-queue/ (one JSON each, format in docs/console-queue.md); this runs them,
highest priority first, one vita-device session per request, and writes work/console-results/<request>.md + .json.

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
import shutil
import statistics
import subprocess
import sys
import time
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
NAME = re.compile(r'^[a-z0-9][a-z0-9-]{1,47}$')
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
# The runner's own (it adds them): not in a request's flags.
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
    '-rub-gpu-mhz': lambda v: rf'CLOCK \w+: GPU (\d+ -> )?{v} MHz' if v != '0' else None,
    '-rub-cpu-mhz': lambda v: rf'CLOCK \w+: ARM (\d+ -> )?{v} MHz' if v != '0' else None,
    '-rub-max-step': lambda v: r'RUB_PERF3 maximum delta time',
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
    for key in ('name', 'requester', 'priority', 'kind', 'runs'):
        if key not in request:
            p.append(f'missing "{key}"')
    if p:
        return [where + x for x in p]
    if request.get('schema', 1) != 1:
        p.append('schema must be 1')
    if not NAME.match(str(request['name'])):
        p.append(f'name {request["name"]!r}: lower case, digits and -, 2-48 characters')
    if not isinstance(request['priority'], int) or not 1 <= request['priority'] <= 5:
        p.append('priority: 1 (first) to 5')
    if request['kind'] not in KINDS:
        p.append(f'kind: one of {KINDS}')
    for s in request.setdefault('summaries', ['frames', 'phases', 'fightq', 'nre']):
        if s not in SUMMARIES:
            p.append(f'summary {s!r}: one of {SUMMARIES}')
    module = module_dir(request)
    if module is not None:
        for need in ('Media/Modules/il2CppAssemblies.suprx', 'Media/Metadata/global-metadata.dat'):
            if not (module / need).exists():
                p.append(f'module {rel(module)}: no {need}')
    if not (DATA / 'Media').exists():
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
        r = f'run {run.get("name")!r}: '
        if not NAME.match(str(run.get('name', ''))):
            p.append(r + 'name: lower case, digits and -')
        if run.get('name') in names:
            p.append(r + 'name used twice')
        names.add(run.get('name'))
        scenes = run.get('scenes') or []
        if not scenes or not all(isinstance(s, str) for s in scenes):
            p.append(r + 'scenes: a list of scene names')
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
        if not (20 <= run['fight_s'] <= 600 and run['fight_s'] < run['cap_s'] <= 900):
            p.append(r + 'fight_s 20-600 and below cap_s, cap_s at most 900')
        flags = run.setdefault('flags', [])
        if not all(isinstance(f, str) for f in flags):
            p.append(r + 'flags: a list of strings, one word each')
            continue
        for f in flags:
            if BAD_ARG.search(f) or not f:
                p.append(r + f'argument {f!r}: no spaces, quotes, parentheses, | ; & $ or wildcards (one plain word each)')
        for flag, value in pairs(flags):
            if not flag.startswith('-rub-'):
                p.append(r + f'{flag!r} is not after a -rub- flag')
                continue
            if flag in OWN:
                p.append(r + f'{flag} is the runner\'s (use scenes / load / ab / fight_s)')
            if request['kind'] == 'timing' and flag in PROBES:
                p.append(r + f'{flag} is a probe: not in a timing run (kind "probe")')
            if meta and flag.encode() not in meta:
                p.append(r + f'{flag} is not in the build\'s RubCompat (global-metadata.dat): another module?')
            engaged = run.get('engaged', {}).get(flag) or (ENGAGED[flag](value or '') if flag in ENGAGED else None)
            if request['kind'] == 'timing' and flag not in ENGAGED and not run.get('engaged', {}).get(flag):
                p.append(r + f'{flag}: no known engaged line; give one ("engaged": {{"{flag}": "<regex>"}})')
            if engaged:
                try:
                    re.compile(engaged)
                except re.error as e:
                    p.append(r + f'engaged regex for {flag}: {e}')
        ab = run.get('ab')
        if ab:
            spec = ab.get('switch', '') if isinstance(ab, dict) else ''
            ab.setdefault('every', 20) if isinstance(ab, dict) else None
            if not multirun:
                p.append(r + 'ab needs MultiRun (-rub-ab) in the module: build it from wt/infra2 or later')
            for part in spec.split('+'):
                m = re.fullmatch(r'([a-z0-9-]+)=([A-Za-z0-9.,_^@:]+)/([A-Za-z0-9.,_^@:]+)', part)  # perf5: _^@: for hide's keys
                if not m:
                    p.append(r + f'ab switch {part!r}: <change>=<a>/<b>[+...]')
                elif m.group(1) not in switches():
                    p.append(r + f'ab: {m.group(1)} cannot switch at run time; switchable: {" ".join(switches())}')
            if not 10 <= ab.get('every', 20) <= 120:
                p.append(r + 'ab every: 10-120 s')
            if run['fight_s'] < 4 * ab.get('every', 20):
                p.append(r + 'ab: fight_s should hold at least 4 segments (A B B A)')
        if len(scenes) > 1 and not multirun:
            p.append(r + 'several scenes need MultiRun (-rub-scenes) in the module; or one run per scene')
    if request['kind'] == 'timing':
        smoke = request.get('smoke')
        if not smoke:
            p.append('a timing request names its Vita3K smoke log ("smoke": "work/<agent>/....log"), of this module')
        else:
            log = ROOT / smoke
            if not log.exists():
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
        out.append((path, request, validate(request, path)))
    return out


def installed_module():
    state = RESULTS / 'installed.json'
    return json.loads(state.read_text()).get('module') if state.exists() else None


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
        return ['RUB_SCENES done', 'RUB_QUIT at']
    return ['RUB_FRAMES fight' if run['load'] != 'none' else 'RUB_FRAMES run', 'RUB_QUIT at']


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

    def sh(self, cmd, timeout=600, check=False):
        self.trace(f'$ {" ".join(cmd)}')
        r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, errors='replace', timeout=timeout)
        out = (r.stdout or '') + (r.stderr or '')
        if check and r.returncode:
            raise RuntimeError(f'{cmd[2:4]} exit {r.returncode}: {out[-400:]}')
        return r.returncode, out

    def sync(self, build: Path):
        rc, out = self.sh([*VITA, 'sync', '--build', rel(build)], timeout=3600)
        self.trace(out.strip().splitlines()[-1] if out.strip() else '')
        return rc == 0

    def args(self, flags):
        return self.sh([*VITA, 'args', '--', *flags])[1]

    def launch(self):
        return self.sh([*VITA, 'launch'])[1]

    def perf(self):
        self.sh([*VITA, 'do', 'nosleep on; screen on'], timeout=60)
        return self.sh([*VITA, 'perf'], timeout=60)[1]

    def alive(self, perf):
        return 'app: RUBI' in perf

    def battery(self, perf):
        m = re.search(r'battery: (\d+)%', perf)
        return int(m.group(1)) if m else None

    def tail(self):
        return self.sh([*VITA, 'log', '--tail', '120'], timeout=120)[1]

    def log(self):
        return self.sh([*VITA, 'log'], timeout=300)[1]

    def crashes(self, pull):
        return self.sh([*VITA, 'crashes', *(['--pull'] if pull else [])], timeout=600)[1]

    def quit(self):
        return self.sh([*VITA, 'quit'])[1]


class Emu(Console):
    name = 'vita3k'

    def __init__(self, trace, n, title):
        super().__init__(trace)
        self.n, self.title = n, title
        self.data = GREEN_DATA.format(n=n)

    def ssh(self, command, stdin=None, timeout=120):
        self.trace(f'$ ssh green {command}')
        r = subprocess.run(['ssh', 'green', command], input=stdin, capture_output=True, text=True, errors='replace', timeout=timeout)
        return r.returncode, (r.stdout or '') + (r.stderr or '')

    def module_sha(self):
        return self.ssh(f'sha256sum {GREEN_APP.format(title=self.title)}/Media/Modules/il2CppAssemblies.suprx')[1].split(' ')[0]

    def sync(self, build):
        return True  # deployed by the agent (its deploy.sh); run() checks the module's sha

    def args(self, flags):
        return self.ssh(f'mkdir -p {self.data}/rub && cat > {self.data}/rub/args.txt && cat {self.data}/rub/args.txt', ' '.join(flags))[1]

    def launch(self):
        self.ssh(f'vita3k -n {self.n} stop >/dev/null 2>&1; rm -f {self.data}/rub/log.txt')
        return self.ssh(f'VITA3K_IMG=vita3k-headless-rw vita3k -n {self.n} vnc {self.title}', timeout=180)[1]

    def perf(self):
        return self.ssh('vita3k ps')[1]

    def alive(self, perf):
        return re.search(rf'^vita3k-{self.n}\s', perf, re.M) is not None

    def battery(self, perf):
        return None

    def tail(self):
        return self.ssh(f'tail -n 120 {self.data}/rub/log.txt')[1]

    def log(self):
        return self.ssh(f'cat {self.data}/rub/log.txt', timeout=300)[1]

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
    tmp = RESULTS / '.logline.txt'
    tmp.write_text(f'- {time.strftime("%H:%M")} runner: {line}', encoding='utf-8')
    subprocess.run([*UV, 'python', '-I', 'tools/console/logline.py', str(tmp)], cwd=ROOT)


def compose(request, trace):
    """builds/ hard-linked, the module's Media copied over it (as batch9 / console-batch.sh), when not already."""
    module = module_dir(request)
    if module is None:
        return DATA
    dest = composed_dir(request)
    stamp = {'module_sha': sha256(module / 'Media/Modules/il2CppAssemblies.suprx'), 'data_vpk_mtime': VPK.stat().st_mtime_ns,
             'data_self_mtime': next(DATA.glob('*.self')).stat().st_mtime_ns}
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
    symbols = module / 'SymbolFiles' / 'il2CppAssemblies.suprx'
    if symbols.exists():
        target = dest / 'SymbolFiles' / 'il2CppAssemblies.suprx'
        target.unlink(missing_ok=True)
        shutil.copy2(symbols, target)
    stamp_file.write_text(json.dumps(stamp))
    return dest


def wait_for_end(target, run, tag, multirun, folder, trace):
    """Poll until the run's end line is in its log (after its tag), the app is gone, or the cap: (why, seconds)."""
    cap = run_cap(run, multirun)
    markers = end_markers(run, multirun)
    start = time.time()
    seen, gone, i, next_log, mine = False, 0, 0, start + 60, False
    while time.time() - start < cap:
        time.sleep(20)
        i += 1
        perf = target.perf()
        (folder / f'{run["name"]}.perf.{i}').write_text(perf, encoding='utf-8')
        if target.alive(perf):
            seen, gone = True, 0
        elif seen:
            gone += 1
            if gone >= 3:
                return 'app-gone', time.time() - start
        if time.time() >= next_log:
            next_log = time.time() + 30
            # the whole log until it has this run's tag (an old log stays on the target until the probe starts), then tails
            text = target.tail() if mine else target.log()
            mine = mine or f'-rub-tag {tag}' in text
            hit = next((m for m in markers if m in text), None) if mine else None
            if hit:
                time.sleep(5)  # the probe's queued lines
                return hit.replace(' ', '-'), time.time() - start
    return 'cap', time.time() - start


def session(path, request, target, trace, min_battery):
    """One request: compose, sync, the runs. Returns the run records (logs in work/console-results/<name>/)."""
    folder = RESULTS / request['name']
    folder.mkdir(parents=True, exist_ok=True)
    multirun = b'-rub-scenes' in metadata(request)
    build = composed_dir(request)
    if target.name == 'console':
        if not target.sync(build):
            raise RuntimeError('sync failed')
        (RESULTS / 'installed.json').write_text(json.dumps({'module': (request.get('build') or {}).get('module'), 'at': now()}))
    else:
        want = sha256(module_dir(request) / 'Media/Modules/il2CppAssemblies.suprx') if module_dir(request) else None
        have = target.module_sha()
        if want and have != want:
            raise RuntimeError(f'{target.title} on instance {target.n} has module {have[:12]}, the request\'s is {want[:12]}: deploy it first')
    records = []
    for run in request['runs']:
        perf = target.perf()
        battery = target.battery(perf)
        if battery is not None and battery < min_battery:
            post(f'STOPPED before {request["name"]}/{run["name"]}: battery {battery} %, under {min_battery} %. Charge the console.')
            raise RuntimeError(f'battery {battery} %')
        tag = f'{request["name"][:20]}-{run["name"][:16]}-{time.strftime("%H%M%S")}'
        flags = run_flags(request, run, tag, multirun)
        trace(f'=== {run["name"]} {now()}: {" ".join(flags)}')
        target.args(flags)
        launched = time.time()
        trace(target.launch().strip()[-200:])
        why, secs = wait_for_end(target, run, tag, multirun, folder, trace)
        trace(f'end: {why} after {secs:.0f} s')
        log = target.log()
        (folder / f'{run["name"]}.log').write_text(log, encoding='utf-8')
        crash = ''
        if why == 'app-gone':
            crash = target.crashes(pull=True)
            (folder / f'{run["name"]}.crash').write_text(crash, encoding='utf-8')
        target.quit()
        records.append({'name': run['name'], 'flags': flags, 'tag': tag, 'end': why, 'console_s': round(time.time() - launched),
                        'tagged': f'-rub-tag {tag}' in log})
    return records


# ---- reading the logs ----
FRAMES = re.compile(r'RUB_FRAMES (fight|run|scene \S+ i=\d+|ab scene=\S+ seg=\d+ set=[AB].*?engaged=[01]|ab-total scene=\S+ set=[AB].*?segs=\d+) \(([^)]*)\) (frames=.*)')
FIELD = re.compile(r'(\w+%?)=([\d.]+)')
AP = re.compile(r'RUB_AUTOPLAY t=[\d.]+ phase=Fight .*? target=(\S+) hp=([\d.]+) start=([\d.]+) dist=([\d.]+)')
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


def fight_quality(lines):
    """perf4's fightq: the bot's 5 s fight lines: the target in reach, its HP falling."""
    dists, hps, floors = [], [], 0
    for line in lines:
        m = AP.search(line)
        if m:
            dists.append(float(m.group(4)))
            hps.append(float(m.group(2)))
        if 'bossfloor' in line:
            f = re.search(r'bossfloor=(\d+)', line)
            floors = max(floors, int(f.group(1))) if f else floors
    if not dists:
        return {'beats': 0}
    near = sum(1 for d in dists if d < 10)
    return {'beats': len(dists), 'near_pct': round(100 * near / len(dists)), 'median_dist': round(statistics.median(dists), 1),
            'hp_start': hps[0], 'hp_min': min(hps), 'hp_end': hps[-1], 'bossfloor': floors}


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


def judge_scene(scene, lines, run, kind):
    """One scene's numbers and checks."""
    out = {'scene': scene, 'problems': []}
    for line in lines:
        m = FRAMES.search(line)
        if not m:
            continue
        what = m.group(1)
        if what.startswith('scene ') or (what == 'fight' and 'frames' not in out) or (what == 'run' and run['load'] == 'none'):
            out['frames'] = {**fields(m.group(3)), 'why': m.group(2)}
        elif what.startswith('ab-total'):
            s = re.search(r'set=([AB])(.*?) segs=(\d+)', what)
            out.setdefault('ab', {})[s.group(1)] = {'values': s.group(2).strip(), 'segs': int(s.group(3)), **fields(m.group(3))}
        elif what.startswith('ab scene='):
            out.setdefault('ab_segments', []).append({'seg': int(re.search(r'seg=(\d+)', what).group(1)),
                                                      'set': re.search(r'set=([AB])', what).group(1),
                                                      'engaged': what.endswith('engaged=1'), **fields(m.group(3))})
    out['nre'] = sum(1 for l in lines if 'RUB_NRE' in l)
    out['fightq'] = fight_quality(lines)
    out['phases'] = phases(lines)
    out['speed'] = game_speed(lines)
    mem = [l.split('RUB_SCENES mem ', 1)[1] for l in lines if 'RUB_SCENES mem ' in l]
    if mem:
        out['memory'] = mem
    f = out.get('frames')
    if not f:
        out['problems'].append('no RUB_FRAMES line for the scene (cut off?)')
    elif run['load'] != 'none' and f.get('s', 0) < 0.5 * run['fight_s']:
        out['problems'].append(f'only {f.get("s", 0):.0f} s of fight frames (wanted {run["fight_s"]})')
    q = out['fightq']
    if run['load'] == 'fight':
        if not q.get('beats'):
            out['problems'].append('no RUB_AUTOPLAY fight lines')
        else:
            if q['near_pct'] < 80:
                out['problems'].append(f'the target in reach (<10) only {q["near_pct"]} % of the fight (median {q["median_dist"]})')
            if not (q['hp_min'] < q['hp_start'] or q['bossfloor']):
                out['problems'].append(f'the target\'s HP never fell ({q["hp_start"]:.0f})')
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


def judge_run(run, record, log_text, kind):
    lines = log_text.splitlines()
    rec = dict(record)
    rec['problems'] = []
    multi = any('RUB_SCENES load ' in l for l in lines)
    parts = chunks(lines)
    rec['scenes'] = [judge_scene(name, part, run, kind) for name, part in parts]
    got = [s['scene'] for s in rec['scenes']]
    if got != run['scenes'][:len(got)] or len(got) < len(run['scenes']):
        rec['problems'].append(f'scenes run {got}, asked {run["scenes"]}')
    if record.get('tagged') is False:
        rec['problems'].append('the pulled log is not this run\'s (no -rub-tag): an old log?')
    if record.get('end') in ('cap', 'app-gone'):
        rec['problems'].append(f'ended by {record["end"]}')
    for l in lines:
        for word in ('RUB_INSTALL_FAIL', 'RUB_AB refused', 'RUB_UNHANDLED'):
            if word in l:
                rec['problems'].append(l.split(' ', 1)[-1][:160])
    engaged = {}
    for flag, value in pairs(record['flags']):
        regex = run.get('engaged', {}).get(flag) or (ENGAGED[flag](value or '') if flag in ENGAGED else None)
        if regex:
            engaged[flag] = any(re.search(regex, l) for l in lines)
            if not engaged[flag]:
                rec['problems'].append(f'{flag} {value or ""}: no engaged line /{regex}/')
    rec['engaged'] = engaged
    if multi and not any('RUB_SCENES done' in l for l in lines):
        rec['problems'].append('no RUB_SCENES done')
    fight_s = sum(s.get('frames', {}).get('s', 0) for s in rec['scenes'])
    rec['fight_s'] = round(fight_s, 1)
    if record.get('console_s'):
        rec['fight_share_pct'] = round(100 * fight_s / record['console_s'])
    rec['valid'] = not rec['problems'] and all(not s['problems'] for s in rec['scenes'])
    return rec


def tool_lines(cmd):
    r = subprocess.run([*UV, 'python', '-I', *cmd], cwd=ROOT, capture_output=True, text=True, errors='replace')
    return (r.stdout + r.stderr).strip()


def build_info(request):
    module = module_dir(request)
    return {'data': rel(DATA), 'data_vpk_sha256': sha256(VPK) if VPK.exists() else None,
            'module': (request.get('build') or {}).get('module'),
            'module_sha256': sha256(module / 'Media/Modules/il2CppAssemblies.suprx') if module else None}


def report(request, records, folder, target_name, started=None, build=None):
    """work/console-results/<name>.md and .json; build: build_info() as the session started."""
    runs = {r['name']: r for r in request['runs']}
    judged = []
    for record in records:
        log = folder / f'{record["name"]}.log'
        text = log.read_text(encoding='utf-8', errors='replace') if log.exists() else ''
        judged.append(judge_run(runs[record['name']], record, text, request['kind']))
    build = build or build_info(request)
    result = {'request': request['name'], 'requester': request['requester'], 'kind': request['kind'], 'target': target_name,
              'build': build, 'started': started, 'ended': time.strftime('%Y-%m-%d %H:%M'), 'runs': judged,
              'valid': all(r['valid'] for r in judged)}
    (RESULTS / f'{request["name"]}.json').write_text(json.dumps(result, indent=1), encoding='utf-8')
    md = [f'# {request["name"]} ({request["requester"]}, {request["kind"]}, {target_name})', '',
          f'Build: {build["data"]} (VPK {str(build["data_vpk_sha256"])[:12]})' +
          (f' + module {build["module"]} ({build["module_sha256"][:12]})' if build['module'] else ''),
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
            sym = composed_dir(request) / 'SymbolFiles' / 'il2CppAssemblies.suprx'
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
    (RESULTS / f'{request["name"]}.md').write_text('\n'.join(md) + '\n', encoding='utf-8')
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
    """The fight checks on a Vita3K log (no timing): no NRE, the bot fought, the target in reach, its HP fell."""
    lines = log.read_text(encoding='utf-8', errors='replace').splitlines()
    problems = []
    for name, part in chunks(lines):
        q = fight_quality(part)
        nre = sum(1 for l in part if 'RUB_NRE' in l)
        if nre:
            problems.append(f'{name}: {nre} RUB_NRE')
        if not q.get('beats'):
            if not any('pattern=walk' in l for l in lines):
                problems.append(f'{name}: no fight lines')
            continue
        if q['near_pct'] < 80:
            problems.append(f'{name}: target in reach {q["near_pct"]} %')
        sp = game_speed(part)
        problem = sp and speed_problem(f'{name}: game speed', sp['mean'], sp['s'])
        if problem:
            problems.append(problem)
        if not (q['hp_min'] < q['hp_start'] or q['bossfloor']):
            problems.append(f'{name}: HP never fell')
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
        problems = validate(request, path)
        print(f'{path.name}: ' + ('ok' if not problems else 'REJECTED\n  ' + '\n  '.join(problems)))
        bad += bool(problems)
    return 1 if bad else 0


def plan_lines(request, target):
    out = []
    multirun = b'-rub-scenes' in metadata(request)
    build = composed_dir(request)
    if module_dir(request):
        out.append(f'{" ".join(LOCK)} run vita-build "runner: compose {request["name"]}" --wait 3600 -- '
                   f'{" ".join(UV)} tools/console/runner.py _compose {request["name"]}   # -> {rel(build)}')
    total = 0
    if target == 'console':
        minutes = sum(run_cap(r, multirun) for r in request['runs']) // 60
        out.append(f'{" ".join(LOCK)} run vita-device "runner: {request["name"]} ({request["requester"]}, {len(request["runs"])} runs, '
                   f'at most {minutes} min)" '
                   f'--wait 7200 -- {" ".join(UV)} tools/console/runner.py _session {request["name"]}')
        out.append(f'  {" ".join(VITA)} sync --build {rel(build)}')
    for run in request['runs']:
        flags = run_flags(request, run, f'{request["name"][:20]}-{run["name"][:16]}-HHMMSS', multirun)
        cap = run_cap(run, multirun)
        total += cap
        out += [f'  {" ".join(VITA)} args -- {" ".join(flags)}', f'  {" ".join(VITA)} launch',
                f'  every 20 s: vita.py do "nosleep on; screen on"; vita.py perf (battery, app);'
                f' every 30 s from 60 s: vita.py log --tail 120 until {" or ".join(end_markers(run, multirun))} (cap {cap} s)',
                f'  {" ".join(VITA)} log > work/console-results/{request["name"]}/{run["name"]}.log; vita.py quit']
    out.append(f'  then: checks + work/console-results/{request["name"]}.md/.json, one Log line; at most ~{total // 60} min')
    return out


def cmd_plan(args):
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
        print(f'\nthen: {" ".join(VITA)} sync   # builds/ back for the user')
    return 0


def in_worktree():
    return (ROOT / '.git').is_file()


def user_holds():
    """The vita-device holder's text when it is a person ("user: ...", or USER anywhere): never taken from them."""
    sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
    import lock
    text = (lock.holder_of('vita-device') or '').strip()
    return text if re.match(r'user', text, re.I) or 'USER' in text else None


def cmd_run(args):
    RESULTS.mkdir(parents=True, exist_ok=True)
    if args.emu is None and in_worktree() and not os.environ.get('RUB_WORKTREE_CONSOLE'):
        die('the console runs from the main checkout only (docs/worktrees.md); --emu N works anywhere')
    queue = [(p, r) for p, r, e in load_queue() if not e and (not args.only or r['name'] == args.only)]
    for p, r, e in load_queue():
        if e:
            print(f'rejected {p.name}: ' + '; '.join(e))
    queue = [(p, r) for p, r, _ in order([(p, r, []) for p, r in queue])][: args.max]
    if not queue:
        print('nothing to run')
        return 0
    synced_module = False
    for path, request in queue:
        if args.emu is None:
            holder = user_holds()
            if holder:
                print(f'the user holds the console ("{holder}"): waiting for them, never taking it')
            if module_dir(request):
                rc = subprocess.run([*LOCK, 'run', 'vita-build', f'runner: compose {request["name"]}', '--wait', '3600', '--',
                                     *UV, 'tools/console/runner.py', '_compose', request['name']], cwd=ROOT).returncode
                if rc:
                    print(f'compose failed ({rc}); skipping {request["name"]}')
                    continue
            minutes = sum(run_cap(r, b'-rub-scenes' in metadata(request)) for r in request['runs']) // 60
            rc = subprocess.run([*LOCK, 'run', 'vita-device', f'runner: {request["name"]} ({request["requester"]}, '
                                 f'{len(request["runs"])} runs, at most {minutes} min)', '--wait', '7200', '--',
                                 *UV, 'tools/console/runner.py', '_session', request['name'], '--min-battery', str(args.min_battery)],
                                cwd=ROOT).returncode
            synced_module |= bool(module_dir(request))
            if rc:
                print(f'session {request["name"]} exit {rc}')
                if rc == 3:  # battery
                    break
        else:
            rc = run_session(path, request, Emu(tracer(request), args.emu, request.get('emu_title', 'RUBI00005')), args.min_battery)
    if synced_module and args.emu is None and not args.no_sync_back:
        subprocess.run([*LOCK, 'run', 'vita-device', 'runner: sync builds/ back', '--wait', '7200', '--', *VITA, 'sync'], cwd=ROOT)
        (RESULTS / 'installed.json').write_text(json.dumps({'module': None, 'at': now()}))
    return 0


def tracer(request):
    folder = RESULTS / request['name']
    folder.mkdir(parents=True, exist_ok=True)
    trace_file = folder / 'runner.trace'

    def trace(text):
        line = f'{now()} {text}'
        print(line, flush=True)
        with open(trace_file, 'a', encoding='utf-8') as f:
            f.write(line + '\n')
    return trace


def find(name):
    for path in sorted(QUEUE.glob('*.json')):
        request = json.loads(path.read_text(encoding='utf-8'))
        if request.get('name') == name:
            validate(request, path)  # the defaults
            return path, request
    for path in sorted((QUEUE / 'done').glob('*.json')):
        request = json.loads(path.read_text(encoding='utf-8'))
        if request.get('name') == name:
            validate(request, path)
            return path, request
    die(f'no request {name!r} in {rel(QUEUE)} or its done/')


def run_session(path, request, target, min_battery):
    trace = tracer(request)
    problems = validate(request, path)
    if problems:
        trace('rejected: ' + '; '.join(problems))
        return 2
    started = time.strftime('%Y-%m-%d %H:%M')
    build = build_info(request)
    try:
        records = session(path, request, target, trace, min_battery)
    except RuntimeError as e:
        trace(f'stopped: {e}')
        post(f'{request["name"]} ({request["requester"]}) STOPPED on {target.name}: {e}')
        return 3 if 'battery' in str(e) else 1
    result = report(request, records, RESULTS / request['name'], target.name, started, build)
    done = QUEUE / 'done'
    done.mkdir(exist_ok=True)
    if target.name == 'console' and path.parent == QUEUE:
        path.replace(done / path.name)
    valid = sum(r['valid'] for r in result['runs'])
    post(f'{request["name"]} ({request["requester"]}) on the {target.name}: {valid}/{len(result["runs"])} runs valid; '
         f'{headline(result)}; {rel(RESULTS)}/{request["name"]}.md')
    trace(f'done: {rel(RESULTS)}/{request["name"]}.md')
    return 0


def cmd_session(args):
    path, request = find(args.name)
    return run_session(path, request, Console(tracer(request)), args.min_battery)


def cmd_compose(args):
    path, request = find(args.name)
    compose(request, tracer(request))
    return 0


def cmd_report(args):
    path, request = find(args.name)
    folder = Path(args.logs) if args.logs else RESULTS / request['name']
    records = []
    for run in request['runs']:
        log = folder / f'{run["name"]}.log'
        text = log.read_text(encoding='utf-8', errors='replace') if log.exists() else ''
        # the request's flags (RUB_DIAG started lists only the -rub- words, not their values)
        flags = run_flags(request, run, '?', b'-rub-scenes' in metadata(request))
        records.append({'name': run['name'], 'flags': flags, 'end': 'from-log', 'tagged': None})
    if folder != RESULTS / request['name']:
        (RESULTS / request['name']).mkdir(parents=True, exist_ok=True)
        for run in request['runs']:
            if (folder / f'{run["name"]}.log').exists():
                shutil.copy2(folder / f'{run["name"]}.log', RESULTS / request['name'] / f'{run["name"]}.log')
    result = report(request, records, RESULTS / request['name'], args.target)
    print(f'{rel(RESULTS)}/{request["name"]}.md: valid {result["valid"]}; {headline(result)}')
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
    return {'check': cmd_check, 'plan': cmd_plan, 'run': cmd_run, '_session': cmd_session, '_compose': cmd_compose,
            'report': cmd_report, 'smoke': cmd_smoke}[args.command](args)


if __name__ == '__main__':
    sys.exit(main())

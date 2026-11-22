"""Checks of runner.py's validator and log reading on made-up requests and log lines (no console, no game data).

    uv run python -I tools/console/runner_test.py
"""

import json
import sys
import tempfile
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import runner  # noqa: E402

failures = 0
scratch = runner.WORK / 'codex-infra'
scratch.mkdir(parents=True, exist_ok=True)
fixture = tempfile.TemporaryDirectory(dir=scratch)
runner.DATA = Path(fixture.name) / 'data'
meta = runner.DATA / 'Media' / 'Metadata' / 'global-metadata.dat'
meta.parent.mkdir(parents=True)
meta.write_bytes(b'-rub-scenes -rub-ab -rub-hide -rub-render-census -rub-fixed-step')
runner.SCENE_LIST = Path(fixture.name) / 'EditorBuildSettings.asset'
runner.SCENE_LIST.write_text('path: Assets/BeastLevel.unity', encoding='utf-8')


def expect(what, ok):
    global failures
    print(('ok   ' if ok else 'FAIL ') + what)
    failures += not ok


def problems(request):
    return runner.validate(json.loads(json.dumps(request)))


base = {'schema': 1, 'name': 'test-req', 'requester': 'test', 'priority': 3, 'kind': 'probe',
        'runs': [{'name': 'r1', 'scenes': ['BeastLevel'], 'flags': []}]}
expect('a plain probe request is valid', problems(base) == [])
bad = json.loads(json.dumps(base))
bad['runs'][0]['flags'] = ['-rub-hide', 'Canvas:(PlayerUI|BossUI)@']
expect('parentheses and | are refused', any('parentheses' in p for p in problems(bad)))
bad['runs'][0]['flags'] = ['-rub-hide', 'a b']
expect('a space inside an argument is refused', any('parentheses' in p for p in problems(bad)))
bad['runs'][0]['flags'] = ['-rub-quit-after', '200']
expect("the runner's own flags are refused", any("runner's" in p for p in problems(bad)))
bad['runs'][0]['flags'] = ['-rub-no-such-flag', '1']
expect('a flag the build does not have is refused', any('global-metadata' in p for p in problems(bad)))
bad = json.loads(json.dumps(base))
bad['runs'][0]['scenes'] = ['NoSuchLevel']
expect('an unknown scene is refused', any('build scene' in p for p in problems(bad)))
bad = json.loads(json.dumps(base))
bad['build'] = {'module': 'work/no-such-agent/out'}
expect('a missing module is refused', any('no Media' in p for p in problems(bad)))
timing = json.loads(json.dumps(base))
timing['kind'] = 'timing'
timing['runs'][0]['flags'] = ['-rub-render-census', '10']
p = problems(timing)
expect('a timing request needs a smoke log', any('smoke' in x for x in p))
expect('a probe in a timing run is refused', any('is a probe' in x for x in p))
timing['runs'][0]['load'] = 'none'
expect('a timing run without fight load is refused', any('idle numbers' in x for x in problems(timing)))
ab = json.loads(json.dumps(base))
ab['runs'][0]['ab'] = {'switch': 'fire=baked/game', 'every': 20}
expect('a switch that is not run-time is refused', any('cannot switch at run time' in x for x in problems(ab)))
ab['runs'][0]['ab'] = {'switch': 'gpu-mhz=222/166', 'every': 20}
ab['runs'][0]['fight_s'] = 40
expect('an A/B needs four segments of fight', any('4 segments' in x for x in problems(ab)))
expect('pairs reads flags and values', runner.pairs(['-rub-mute', '-rub-gpu-mhz', '166', '-rub-god']) ==
       [('-rub-mute', None), ('-rub-gpu-mhz', '166'), ('-rub-god', None)])

# The log reading, on made-up lines in the shape of RubCompat's.
fight = lambda t, hp, d: f'{t} RUB_AUTOPLAY t={t} phase=Fight events=x player=1/1 target=Boss/Boss hp={hp} start=200 dist={d}'
log = ['1.0 RUB_DIAG started: -rub-tag t1 -rub-scenes', '2.0 CLOCK start: GPU 166 MHz, target 166',
       '3.0 RUB_SCENES load ALevel i=1/2 from TitleMenu at 3.0 s',
       *[fight(10 + i, 200 - i, 4.0) for i in range(10)],
       '30.0 RUB_FRAMES scene ALevel i=1 (fight-60s) frames=1800 s=60.0 fps=30.0 ms=33.33 p50=33.0 p95=40.0 p99=50.0 over16=1800 over33=10 over50=1 worst=60.0 over16%=100.0 over33%=0.6',
       '31.0 RUB_SCENES load BLevel i=2/2 from ALevel at 31.0 s',
       *[fight(40 + i, 300, 20.0) for i in range(10)], '45.0 RUB_NRE site=00000001 ref=00000002',
       '60.0 RUB_FRAMES scene BLevel i=2 (fight-60s) frames=900 s=60.0 fps=15.0 ms=66.67 p50=60.0 p95=90.0 p99=120.0 over16=900 over33=800 over50=100 worst=300.0 over16%=100.0 over33%=88.9',
       '60.0 RUB_SCENES done 2 scenes in 57 s']
run = {'name': 'r1', 'scenes': ['ALevel', 'BLevel'], 'flags': ['-rub-gpu-mhz', '166'], 'load': 'fight', 'fight_s': 60, 'cap_s': 300}
record = {'name': 'r1', 'flags': ['-rub-tag', 't1', '-rub-gpu-mhz', '166', '-rub-autoplay', '-rub-scenes'], 'end': 'RUB_SCENES-done', 'tagged': True, 'console_s': 240}
judged = runner.judge_run(run, record, '\n'.join(log), 'probe')
a, b = judged['scenes']
expect('the log splits per scene', [a['scene'], b['scene']] == ['ALevel', 'BLevel'])
expect('a scene in reach with HP falling is valid', a['problems'] == [] and a['frames']['ms'] == 33.33)
expect('a boss out of reach makes the scene invalid', any('in reach' in x for x in b['problems']))
expect('its HP not falling too', any('never fell' in x for x in b['problems']))
expect('an NRE makes the scene invalid', any('RUB_NRE' in x for x in b['problems']))
expect('the GPU clock line counts as engaged', judged['engaged'].get('-rub-gpu-mhz') is True)
expect('the autoplay line is missing and reported', judged['engaged'].get('-rub-autoplay') is False)
expect('the fight share is fight s over console s', judged['fight_share_pct'] == 50)
expect('the run is invalid', judged['valid'] is False)
expect('a max-step line for a different value cannot count as engaged',
       not __import__('re').search(runner.ENGAGED['-rub-max-step']('0.1'), 'RUB_PERF3 maximum delta time 0.200 s'))
expect('a clock left at 222 is not engaged at 166',
       not __import__('re').search(runner.ENGAGED['-rub-gpu-mhz']('166'), 'CLOCK start: GPU 222 -> 222 MHz (target 166)'))

with tempfile.TemporaryDirectory(dir=scratch) as d:
    smoke = Path(d) / 'smoke.log'
    smoke.write_text('\n'.join(log), encoding='utf-8')
    found = runner.smoke_problems(smoke)
    expect('the smoke check fails BLevel and passes ALevel', all('BLevel' in x for x in found) and len(found) == 3)

# The first args header belongs to the log. Neither a longer tag nor an embedded mention matches.
expect('log tag comes from the argument header', runner.log_tag('args: -rub-tag own -rub-mute\n3.0 RUB_DIAG started') == 'own')
expect('a log mention alone is not a tag', runner.log_tag('3.0 RUB_DIAG started: -rub-tag own') is None)
expect('an old log with a longer tag has a different token',
       runner.log_tag('args: -rub-tag own-longer') != 'own')
expect('quit cannot end a MultiRun poll', not runner.end_marker('1.0 RUB_QUIT at 1.0 s', runner.end_markers(run, True)))
expect('a substring in another message cannot end a run',
       not runner.end_marker('1.0 RUB_DIAG RUB_SCENES done 1 scene', runner.end_markers(run, True)))

single = dict(run, scenes=['ALevel'], load='none', flags=[])
single_record = dict(record, tag='test', flags=['-rub-tag', 'test', '-rub-scenes'])
frames = '30.0 RUB_FRAMES scene ALevel i=1 (fight-60s) frames=1800 s=60.0'
start = ['args: -rub-tag test -rub-scenes', '3.0 RUB_SCENES load ALevel i=1/1 from TitleMenu at 3.0 s']
done = ['60.0 RUB_SCENES done 1 scenes in 57 s']

def judged_single(*lines):
    return runner.judge_run(single, single_record, '\n'.join([*start, *lines, *done]), 'probe')

expect('a valid complete scene passes', judged_single(frames)['valid'])
expect('run totals cannot count as scene frames after a timeout',
       not judged_single('30.0 RUB_SCENES load-timeout ALevel after 27 s',
                         '31.0 RUB_FRAMES run (scenes-done) frames=909 s=30.0')['valid'])
expect('a summary for another scene cannot pass', not judged_single(frames.replace('ALevel', 'BLevel'))['valid'])
expect('a capped scene is invalid even after half the requested duration',
       not judged_single(frames.replace('fight-60s', 'cap-300s'))['valid'])
expect('Unity exception invalidates a run', not judged_single('5.0 Exception: ArgumentException: failed', frames)['valid'])
expect('known Steamworks boot messages do not invalidate a run',
       judged_single('5.0 Error: [Steamworks.NET] SteamAPI_Init() failed.', frames)['valid'])
expect('a boot-time NRE invalidates a multi-scene run',
       not runner.judge_run(single, single_record, '\n'.join(
            [start[0], '2.0 RUB_NRE boot', start[1], frames, *done]), 'probe')['valid'])

first = '1.0 RUB_AUTOPLAY t=1 phase=Fight events=x target=Boss/Boss hp=200 start=200 dist=4 scene=ALevel'
second = '2.0 RUB_AUTOPLAY t=2 phase=Fight events=x target=Add/Add hp=10 start=10 dist=4 scene=ALevel'
expect('switching to a lower-HP target does not prove damage', not runner.fight_quality([first, second], 'ALevel')['hp_fell'])
expect('damage already dealt before the first heartbeat is counted',
       runner.fight_quality([first.replace('hp=200', 'hp=199')], 'ALevel')['hp_fell'])
expect('bossfloor count follows the actual colon syntax',
       runner.fight_quality([first.replace('events=x', 'events=god:1,bossfloor:2')], 'ALevel')['bossfloor'] == 2)
expect('fight beats from the previous scene are ignored', runner.fight_quality([first], 'BLevel')['beats'] == 0)

for key, value in [('flags', '-rub-hide'), ('scenes', 'BeastLevel'), ('cap_s', '300'),
                   ('engaged', []), ('ab', 1), ('name', 'r1\n'), ('flags', ['-rub-fixed-step', '0'])]:
    bad = json.loads(json.dumps(base))
    bad['runs'][0][key] = value
    expect(f'malformed {key}: {value!r} is refused', bool(problems(bad)))
expect('Vita3K title must be an app ID', any('emu_title' in e for e in problems(dict(base, emu_title='RUBI00005 '))))
expect('no scene list is needed to reject an invalid scene token',
       bool(problems(dict(base, runs=[dict(base['runs'][0], scenes=['BeastLevel,TitleMenu'])]))))

class FakeClock:
    t = 0

    def monotonic(self):
        return self.t

    def sleep(self, amount):
        self.t += amount


class FakeTarget:
    def __init__(self):
        self.calls = 0
        self.reads = 0

    def perf(self, timeout):
        self.calls += 1
        return 'alive' if self.calls == 1 else 'gone'

    def alive(self, perf):
        return perf in ('alive', 'frozen')

    def frozen(self, perf):
        return perf == 'frozen'

    def log(self, timeout):
        self.reads += 1
        return ('args: -rub-tag test-longer\n2.0 RUB_SCENES done 1 scenes'
                if self.reads == 1 else 'args: -rub-tag test\n2.0 RUB_SCENES done 1 scenes')

    def tail(self, timeout):
        return '2.0 RUB_SCENES done 1 scenes'


clock, target = FakeClock(), FakeTarget()
with patch.object(runner, 'time', clock):
    end, secs = runner.wait_for_end(target, single, 'test', True, Path(fixture.name), print)
expect('old end marker is skipped, final tagged log wins over gone poll',
       end == 'RUB_SCENES-done' and secs == 85 and target.reads == 2)



class CrashedTarget(FakeTarget):
    # Draws for two polls, then the shell draws over the listed app (the console's crash report).
    def perf(self, timeout):
        self.calls += 1
        return 'alive' if self.calls <= 2 else 'frozen'

    def tail(self, timeout):
        return ''

    def log(self, timeout):
        self.reads += 1
        return 'args: -rub-tag test' + chr(10) + '2.0 HEARTBEAT t=1'


clock, target = FakeClock(), CrashedTarget()
with patch.object(runner, 'time', clock):
    end, secs = runner.wait_for_end(target, single, 'test', True, Path(fixture.name), print)
expect('three frozen polls end the run as crashed, long before the cap', end == 'crashed' and secs == 100)

fixture.cleanup()
print('all passed' if not failures else f'{failures} failed')
sys.exit(1 if failures else 0)

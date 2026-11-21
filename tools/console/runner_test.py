"""Checks of runner.py's validator and log reading on made-up requests and log lines (no console, no game data).

    uv run python -I tools/console/runner_test.py
"""

import json
import os
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import runner  # noqa: E402

failures = 0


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
record = {'name': 'r1', 'flags': ['-rub-tag', 't1', '-rub-gpu-mhz', '166', '-rub-autoplay'], 'end': 'RUB_SCENES-done', 'tagged': True, 'console_s': 240}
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
expect('a clock left at 222 is not engaged at 166',
       not __import__('re').search(runner.ENGAGED['-rub-gpu-mhz']('166'), 'CLOCK start: GPU 222 -> 222 MHz (target 166)'))

with tempfile.TemporaryDirectory() as d:
    smoke = Path(d) / 'smoke.log'
    smoke.write_text('\n'.join(log), encoding='utf-8')
    found = runner.smoke_problems(smoke)
    expect('the smoke check fails BLevel and passes ALevel', all('BLevel' in x for x in found) and len(found) == 3)

print('all passed' if not failures else f'{failures} failed')
sys.exit(1 if failures else 0)

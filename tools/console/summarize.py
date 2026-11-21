"""One line of numbers per console run log: load time, frame times after the load, memory, exceptions.

    uv run python -I tools/console/summarize.py <log> [<log>...] [--skip S]

The scene is the one -rub-scene loaded (else the last loaded). Heartbeats from `skip` seconds (default 10) after the
scene loaded are averaged; worst is the largest worst; free memory is the smallest; exceptions per second are the
"Exception:" lines in the measured window over its length.
"""

import re
import sys
from pathlib import Path


def summarize(path, skip):
    lines = Path(path).read_text(encoding='utf-8', errors='replace').splitlines()
    requested = loaded_at = asked_at = None
    target = None
    for line in lines:
        m = re.match(r'([\d.]+) RUB_DIAG loading (\S+)', line)
        if m:
            asked_at, target = float(m[1]), m[2]
        m = re.match(r'([\d.]+) RUB_DIAG scene loaded (\S+) \(', line)
        if m and (target is None or m[2] == target):
            loaded_at, requested = float(m[1]), m[2]
    if loaded_at is None:
        return f'{path}: no scene loaded'
    beats = []
    exceptions = 0
    first = last = None
    previous_exception = False
    for line in lines:
        repeat = re.match(r'\s+\(the line above (\d+) more times\)', line)
        if repeat:
            if previous_exception:
                exceptions += int(repeat[1])
            continue
        previous_exception = False
        m = re.match(r'([\d.]+) (.*)', line)
        if not m:
            continue
        t = float(m[1])
        if t < loaded_at + skip:
            continue
        if 'HEARTBEAT' in m[2]:
            fields = dict(re.findall(r'(\w+)=([-\d.]+)', m[2]))
            if re.search(r'scene=(\S+)', m[2])[1] != requested:
                continue
            beats.append(fields)
            first = t if first is None else first
            last = t
        elif m[2].startswith('Exception:') and first is not None:
            exceptions += 1
            previous_exception = True
    if len(beats) < 2:
        return f'{path}: {requested} loaded at {loaded_at:.1f}, {len(beats)} heartbeats after it'
    measured = beats[1:]
    ms = sum(float(b['ms']) for b in measured) / len(measured)
    fps = sum(float(b['fps']) for b in measured) / len(measured)
    worst = max(float(b['worst']) for b in measured)
    low = {k: min(float(b[k]) for b in measured if k in b) for k in ('freeLPDDRMB', 'freeCDRAMMB', 'freePHYSCONTMB')}
    heap = (float(measured[0]['heapMB']), float(measured[-1]['heapMB']))
    span = last - first
    load = f'{loaded_at - asked_at:.1f} s' if asked_at else '?'
    return (f'{requested}: load {load}, {len(measured)} beats over {span:.0f} s: {fps:.1f} fps, {ms:.1f} ms, worst {worst:.0f} ms; '
            f'free LPDDR {low["freeLPDDRMB"]:.0f} / CDRAM {low["freeCDRAMMB"]:.1f} / PHYSCONT {low["freePHYSCONTMB"]:.0f} MB; '
            f'heap {heap[0]:.1f} -> {heap[1]:.1f} MB; exceptions {exceptions / span if span else 0:.1f}/s')


def main():
    args = sys.argv[1:]
    skip = 10.0
    if '--skip' in args:
        i = args.index('--skip')
        skip = float(args[i + 1])
        del args[i:i + 2]
    for path in args:
        print(summarize(path, skip))


if __name__ == '__main__':
    main()

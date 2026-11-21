"""Heartbeat worst= over a window: uv run python -I tools/console/worst.py <log> <scene> [from_t] [to_t] [min_visible]
Prints the beats' average ms, the median and max of their worst= (ms of the slowest frame in each 5 s beat)."""
import re, sys, statistics
log, scene = sys.argv[1], sys.argv[2]
t0 = float(sys.argv[3]) if len(sys.argv) > 3 else 10.0
t1 = float(sys.argv[4]) if len(sys.argv) > 4 else 1e9
vis = int(sys.argv[5]) if len(sys.argv) > 5 else -1
beats = []
start = None
for line in open(log, encoding='utf-8', errors='replace'):
    if 'HEARTBEAT' not in line or f'scene={scene} ' not in line:
        continue
    t = float(re.search(r' t=([\d.]+)', line).group(1))
    if start is None:
        start = t
    v = re.search(r' visible=(\d+)', line)
    if t - start < t0 or t - start > t1 or (v and int(v.group(1)) < vis):
        continue
    beats.append((float(re.search(r' ms=([\d.]+)', line).group(1)), float(re.search(r' worst=([\d.]+)', line).group(1))))
if not beats:
    print(log, scene, 'no beats')
else:
    ms = [b[0] for b in beats]
    w = [b[1] for b in beats]
    print(f'{log} {scene}: {len(beats)} beats avg {statistics.mean(ms):.1f} ms, worst median {statistics.median(w):.0f} max {max(w):.0f} ms')

"""Average RUB_PHASES step ms over the lines after the scene loaded (+skip s): uv run python -I tools/console/phases_avg.py <log> [top] [skip]"""
import re, sys
from collections import defaultdict
lines = open(sys.argv[1], encoding='utf-8', errors='replace').read().splitlines()
top = int(sys.argv[2]) if len(sys.argv) > 2 else 14
skip = float(sys.argv[3]) if len(sys.argv) > 3 else 15
from_t = float(sys.argv[4]) if len(sys.argv) > 4 else 0  # absolute log time to start at
target = loaded = None
for l in lines:
    m = re.match(r'([\d.]+) RUB_DIAG loading (\S+)', l)
    if m: target = m[2]
    m = re.match(r'([\d.]+) RUB_DIAG scene loaded (\S+) \(', l)
    if m and (target is None or m[2] == target): loaded = float(m[1])
sums, n = defaultdict(float), 0
for l in lines:
    m = re.match(r'([\d.]+) RUB_PHASES ms/frame (.*)', l)
    if not m or loaded is None or float(m[1]) < max(loaded + skip, from_t): continue
    n += 1
    for k, v in re.findall(r'(\S+)=([\d.]+)', m[2]): sums[k] += float(v)
if not n: print('no RUB_PHASES lines'); sys.exit()
items = sorted(((v / n, k) for k, v in sums.items()), reverse=True)
uni = sum(v for v, k in items if 'UniTask' in k)
print(f'{n} lines: ' + ' '.join(f'{k}={v:.2f}' for v, k in items[:top]) + f' | UniTask runners {uni:.2f}')

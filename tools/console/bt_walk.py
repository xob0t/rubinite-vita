"""Walk a behaviour-tree node graph in the exported project from a node asset guid: uv run python -I tools/console/bt_walk.py <guid> [depth]"""
import os, re, sys
from pathlib import Path
A = str(Path(__file__).resolve().parents[2] / 'work' / 'rub-2018.2.19f1-vita' / 'Assets')
by_guid = {}
for root, _, files in os.walk(A + '/MonoBehaviour'):
    for f in files:
        if f.endswith('.asset.meta'):
            p = os.path.join(root, f)
            m = re.search(r'guid: ([0-9a-f]{32})', open(p, encoding='utf-8').read(300))
            by_guid[m.group(1)] = p[:-5]
REF = re.compile(r'\{fileID: 11400000, guid: ([0-9a-f]{32}), type: 2\}')
seen = {}


def walk(g, depth, indent=0, maxd=12):
    p = by_guid.get(g)
    if p is None:
        print(' ' * indent + f'?? {g} (no asset)')
        return
    text = open(p, encoding='utf-8').read()
    name = re.search(r'm_Name: (.*)', text).group(1)
    fields = {k: v for k, v in re.findall(r'\n  (\w+): ([^\n{]*\S)', text) if k not in (
        'm_ObjectHideFlags', 'm_Enabled', 'm_EditorHideFlags', 'm_Name', 'state', 'started', 'guid', 'description', 'm_EditorClassIdentifier')}
    tag = os.path.basename(p)
    if g in seen:
        print(' ' * indent + f'-> {tag} (again)')
        return
    seen[g] = 1
    print(' ' * indent + f'{tag} {name} {fields}')
    if indent // 2 >= maxd:
        return
    body = text.split('OnExit:', 1)[-1]
    for c in REF.findall(body):
        walk(c, depth, indent + 2, maxd)


walk(sys.argv[1], 0, 0, int(sys.argv[2]) if len(sys.argv) > 2 else 12)

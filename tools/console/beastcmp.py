"""Beast runs compared over the heartbeats with the fight on screen (visible >= 150): uv run python -I tools/console/beastcmp.py <log>..."""
import re, sys
from collections import defaultdict
for p in sys.argv[1:]:
    beats, phases = [], defaultdict(list)
    vis_on = False
    for l in open(p, encoding='utf-8', errors='replace'):
        m = re.match(r'([\d.]+) HEARTBEAT .*scene=BeastLevel .*fps=([\d.]+) ms=([\d.]+) .*visible=(\d+)', l)
        if m:
            vis_on = int(m[4]) >= 150
            if vis_on: beats.append((float(m[2]), float(m[3])))
            continue
        m = re.match(r'([\d.]+) RUB_PHASES ms/frame (.*)', l)
        if m and vis_on:
            for k, v in re.findall(r'(\S+)=([\d.]+)', m[2]): phases[k].append(float(v))
    if len(beats) < 2: print(p, 'no fight beats'); continue
    b = beats[1:]
    avg = lambda k: sum(phases[k]) / max(1, len(phases[k]))
    print(f"{p.split('/')[-1]:32s} {len(b):2d} beats fps={sum(x for x,_ in b)/len(b):5.1f} ms={sum(y for _,y in b)/len(b):5.1f} "
          f"total={avg('total'):5.1f} Update={avg('Update.ScriptRunBehaviourUpdate'):5.2f} Finish={avg('PostLateUpdate.FinishFrameRendering'):5.2f} "
          f"Late={avg('PreLateUpdate.ScriptRunBehaviourLateUpdate'):4.2f}")

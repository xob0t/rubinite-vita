"""What each fight's cameras draw, for the PS Vita's rendering cost (docs/performance.md, Rendering).

The console's engine spends about 20 us of the main thread per renderer a camera draws, about 16 us more where the
texture or material changes from the renderer before in drawing order, and about 0.7 ms per camera with nothing to
draw (Huntdown's and Butcher's measurements on the same console: their docs/status.md). Dynamic batching didn't
change Butcher's frame. So what this counts, per camera, at the scene's load:

- the renderers in the camera's culling mask and inside its view (the main camera's position and size as saved;
  the rooms are one screen wide), in Unity's drawing order for sprites (sorting layer, order, then depth);
- the changes of material or texture between neighbours in that order (what breaks a batch, and costs 16 us);
- what could share a batch and doesn't: renderers with the same texture and shader but material instances of their
  own (BlendModeEffect, _2dxFX components, AllIn1 materials with per-object keywords), sorting interleavings;
- what draws nothing: alpha 0 colours, empty sprites, zero scale, duplicates (same sprite, material, place, order);
- the light masks by material and shader (NestlingLevel's 212 Fire masks).

Reads the exported project (work/rip-2018.2.19f1/ExportedProject: scenes, texture metas, materials) and the game's
MonoScripts through tools/assess/perf_survey.py. Writes work/render-survey/<scene>.json and summary.md (not tracked:
it names the game's objects).

Usage:
    uv run python -I tools/assess/render_survey.py [scene names...]
"""

import json
import math
import re
import struct
import sys
from collections import Counter, defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import perf_survey as ps  # noqa: E402

OUT = ps.WORK / 'render-survey'
PROJECT_SETTINGS = ps.EXPORT.parent / 'ProjectSettings'
SCENES = ['GhostLevel', 'BeastLevel', 'NestlingLevel', 'GuardianLevel', 'EyesTreeLevel', 'PlagueRootLevel',
          'QueenLevel', 'WitchLevel', 'NamelessChurch', 'TitleMenu']
ASPECT = 960 / 544
# Unit costs on the console, ms (see the docstring).
PER_RENDERER = 0.020
PER_BREAK = 0.016
PER_CAMERA = 0.7
LIGHT_LAYERS = (12, 13, 29, 30)


def sorting_layers():
    text = (PROJECT_SETTINGS / 'TagManager.asset').read_text(encoding='utf-8')
    block = text[text.index('m_SortingLayers:'):]
    ids = [int(x) for x in re.findall(r'uniqueID: (\d+)', block)]
    names = re.findall(r'- name: (.*)', block)
    return {uid: (i, names[i]) for i, uid in enumerate(ids)}


def png_size(path):
    try:
        with open(path, 'rb') as f:
            head = f.read(24)
        if head[:8] == b'\x89PNG\r\n\x1a\n':
            return struct.unpack('>II', head[16:24])
    except OSError:
        pass
    return None


class Textures:
    """Sprite (fileID, texture guid) -> (texture name, width, height in units) from the texture metas."""

    def __init__(self, index):
        self.index = index
        self.cache = {}

    def sprite(self, fid, guid):
        if guid not in self.cache:
            self.cache[guid] = self._read(guid)
        tex = self.cache[guid]
        if tex is None:
            return None
        name, size, ppu, rects = tex
        rect = rects.get(fid)
        if rect is None:
            rect = (size[0], size[1]) if size else (0, 0)
        return name, rect[0] / ppu, rect[1] / ppu

    def _read(self, guid):
        path = self.index.get(guid)
        if path is None:
            return None
        meta = Path(str(path) + '.meta')
        if not meta.exists():
            return (path.name, None, 100.0, {})
        text = meta.read_text(encoding='utf-8', errors='replace')
        ppu = ps.first(r'spritePixelsToUnits: ([\d.e+-]+)', text, 100.0, float) or 100.0
        names = {int(k): v.strip() for k, v in re.findall(r'^    (-?\d+): (.*)$', text, re.MULTILINE)}
        by_name = {}
        for m in re.finditer(r'^      name: (.*)\n      rect:\n        serializedVersion: 2\n        x: [^\n]*\n'
                             r'        y: [^\n]*\n        width: ([\d.e+-]+)\n        height: ([\d.e+-]+)', text, re.MULTILINE):
            by_name[m.group(1).strip()] = (float(m.group(2)), float(m.group(3)))
        rects = {fid: by_name[n] for fid, n in names.items() if n in by_name}
        return (path.name, png_size(path), ppu, rects)


def quat_mul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz)


def quat_rot(q, v):
    x, y, z, w = q
    vx, vy, vz = v
    tx, ty, tz = 2 * (y * vz - z * vy), 2 * (z * vx - x * vz), 2 * (x * vy - y * vx)
    return (vx + w * tx + y * tz - z * ty, vy + w * ty + z * tx - x * tz, vz + w * tz + x * ty - y * tx)


VEC = r'\{x: ([-\d.e+]+), y: ([-\d.e+]+), z: ([-\d.e+]+)(?:, w: ([-\d.e+]+))?\}'


def world_transforms(objects):
    """Transform fileID -> (position, rotation, lossy scale), and GameObject -> transform."""
    local, father, go_of = {}, {}, {}
    for fid, (cls, text) in objects.items():
        if cls not in (4, 224):
            continue
        def vec(key, default):
            m = re.search(r'^  ' + key + ': ' + VEC, text, re.MULTILINE)
            return tuple(float(g) for g in m.groups() if g is not None) if m else default
        local[fid] = (vec('m_LocalPosition', (0, 0, 0)), vec('m_LocalRotation', (0, 0, 0, 1)),
                      vec('m_LocalScale', (1, 1, 1)), cls == 224)
        father[fid] = ps.first(r'^  m_Father: \{fileID: (-?\d+)', text, 0, int)
        go_of[ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', text, 0, int)] = fid
    cache = {}

    def world(t):
        if t in cache:
            return cache[t]
        pos, rot, scale, rect = local[t]
        f = father.get(t, 0)
        if f in local:
            fpos, frot, fscale, frect = world(f)
            p = quat_rot(frot, (pos[0] * fscale[0], pos[1] * fscale[1], pos[2] * fscale[2]))
            result = ((fpos[0] + p[0], fpos[1] + p[1], fpos[2] + p[2]), quat_mul(frot, rot),
                      (fscale[0] * scale[0], fscale[1] * scale[1], fscale[2] * scale[2]), rect or frect)
        else:
            result = (pos, rot, scale, rect)
        cache[t] = result
        return result

    sys.setrecursionlimit(50000)
    return {go: world(t) for go, t in go_of.items()}


def material_text(index, guid, cache={}):
    if guid not in cache:
        path = index.get(guid)
        cache[guid] = path.read_text(encoding='utf-8', errors='replace') if path and path.suffix == '.mat' else ''
    return cache[guid]


def material_values(text):
    """A material's shader, keywords, textures and values, for 'instances that differ only by values'."""
    textures = tuple(sorted(re.findall(r'- (\w+):\n        m_Texture: \{fileID: -?\d+(?:, guid: (\w+))?', text)))
    floats = tuple(re.findall(r'^    - (\w+): ([-\d.e+]+)$', text, re.MULTILINE))
    colors = tuple(re.findall(r'^    - (\w+): (\{r: .*\})$', text, re.MULTILINE))
    keywords = ps.first(r'^  m_ShaderKeywords: ?(.*)$', text, '')
    shader = ps.first(r'^  m_Shader: \{fileID: (-?\d+)(?:, guid: (\w+))?', text, '')
    return {'shader': ps.first(r'^  m_Shader: (\{.*\})', text, ''), 'keywords': keywords, 'textures': textures,
            'floats': floats, 'colors': colors, 'queue': ps.first(r'^  m_CustomRenderQueue: (-?\d+)', text, -1, int),
            '_': shader}


def survey(scene_path, scripts, mats, index, textures, layers):
    objects, gos, comps, active, path_of = ps.read_file(scene_path)
    world = world_transforms(objects)
    behaviours = defaultdict(list)  # go -> script class names (enabled ones)
    for fid, (cls, text) in objects.items():
        if cls == 114:
            go = ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            name = scripts.get(ps.first(r'^  m_Script: \{fileID: (-?\d+)', text, 0, int), '?')
            if ps.first(r'^  m_Enabled: (\d)', text, 1, int) == 1:
                behaviours[go].append(name)
    # Animators and PlayableDirectors anywhere above: the renderer may move, fade or change sprite.
    animated = set()
    for fid, (cls, text) in objects.items():
        if cls in (95, 320, 111):
            animated.add(ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int))

    cameras = []
    for fid, (cls, text) in objects.items():
        if cls != 20:
            continue
        go = ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
        on = go is not None and active(go) and ps.first(r'^  m_Enabled: (\d)', text, 1, int) == 1
        target = ps.first(r'^  m_TargetTexture: \{fileID: (-?\d+)(?:, guid: (\w+))?', text, '0')
        tguid = re.search(r'm_TargetTexture: \{fileID: -?\d+, guid: (\w+)', text)
        pos = world.get(go, ((0, 0, -10),))[0]
        cameras.append({
            'name': gos.get(go, {}).get('name', '?'), 'path': path_of(go, 3), 'on': on,
            'depth': ps.first(r'^  m_Depth: (-?[\d.]+)', text, 0, float),
            'mask': ps.first(r'^  m_CullingMask:\n    serializedVersion: 2\n    m_Bits: (\d+)', text, 0, int),
            'clear': ps.first(r'^  m_ClearFlags: (\d+)', text, 1, int),
            'ortho': ps.first(r'^  orthographic size: ([\d.]+)', text, 5, float),
            'target': index[tguid.group(1)].stem if tguid and tguid.group(1) in index else None,
            'pos': pos, 'scripts': behaviours.get(go, []),
        })
    main = next((c for c in cameras if c['on'] and c['name'] == 'Main Camera'), None) or \
        next((c for c in cameras if c['on'] and not c['target']), None)
    view = None
    if main:
        h = main['ortho']
        w = h * ASPECT
        view = (main['pos'][0] - w, main['pos'][1] - h, main['pos'][0] + w, main['pos'][1] + h)

    renderers = []
    for fid, (cls, text) in objects.items():
        if cls not in ps.RENDERER_CLASSES:
            continue
        go = ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
        if go is None or not active(go) or ps.first(r'^  m_Enabled: (\d)', text, 1, int) != 1:
            continue
        kind = ps.RENDERER_CLASSES[cls]
        info = gos.get(go, {})
        layer_id = ps.first(r'^  m_SortingLayerID: (-?\d+)', text, 0, int) & 0xffffffff
        layer_index, layer_name = layers.get(layer_id, (5, 'Default'))
        materials = tuple((m, g) for m, g in ps.list_after(text, 'm_Materials'))
        sprite = re.search(r'^  m_Sprite: \{fileID: (-?\d+)(?:, guid: (\w+))?', text, re.MULTILINE)
        tex = None
        size = None
        if sprite and sprite.group(2):
            s = textures.sprite(int(sprite.group(1)), sprite.group(2))
            if s:
                tex, sw, sh = s
                size = (sw, sh)
        elif sprite:
            tex = 'none' if sprite.group(1) == '0' else 'local'
        if kind == 'SpriteRenderer' and ps.first(r'^  m_DrawMode: (\d)', text, 0, int) != 0:
            m = re.search(r'^  m_Size: \{x: ([-\d.e+]+), y: ([-\d.e+]+)\}', text, re.MULTILINE)
            if m:
                size = (float(m.group(1)), float(m.group(2)))
        alpha = ps.first(r'^  m_Color: \{r: [^,]+, g: [^,]+, b: [^,]+, a: ([-\d.e+]+)\}', text, 1.0, float)
        pos, rot, scale, rect = world.get(go, ((0, 0, 0), (0, 0, 0, 1), (1, 1, 1), False))
        # the scripts on it and above (a parent's BlendModeEffect doesn't count; its own and Animators above do)
        anim = False
        t = go
        chain = []
        above = []
        for _ in range(40):
            if t in animated:
                anim = True
            chain.append(t)
            if t != go:
                above += behaviours.get(t, [])
            parent = None
            for c, f in comps.get(t, []):
                if c in (4, 224):
                    father = ps.first(r'^  m_Father: \{fileID: (-?\d+)', objects[f][1], 0, int)
                    parent = ps.first(r'^  m_GameObject: \{fileID: (-?\d+)', objects[father][1], None, int) \
                        if father in objects else None
            if not parent:
                break
            t = parent
        own = behaviours.get(go, [])
        mat_keys = []
        for m, g in materials:
            if g in mats:
                mat_keys.append(('asset', g))
            else:
                mat_keys.append(('builtin', m))
        shader = '+'.join(mats[g]['shader'] if g in mats else ps.BUILTIN_MATERIALS.get(m, f'builtin#{m}')
                          for m, g in materials) or 'none'
        bounds = None
        if size and not rect:
            # rotation ignored: a box round the sprite's rect, centred (pivots are mostly centred)
            w = abs(size[0] * scale[0]) / 2
            h = abs(size[1] * scale[1]) / 2
            r = max(w, h) if abs(rot[2]) > 0.05 else None
            if r:
                w = h = r
            bounds = (pos[0] - w, pos[1] - h, pos[0] + w, pos[1] + h)
        renderers.append({
            'kind': kind, 'name': info.get('name', '?'), 'path': path_of(go, 4), 'layer': info.get('layer', 0),
            'sortLayer': layer_index, 'sortLayerName': layer_name,
            'order': ps.first(r'^  m_SortingOrder: (-?\d+)', text, 0, int), 'z': pos[2],
            'materials': mat_keys, 'shader': shader, 'texture': tex, 'alpha': alpha,
            'sprite': (int(sprite.group(1)), sprite.group(2)) if sprite else None,
            'pos': (round(pos[0], 2), round(pos[1], 2)), 'scale0': abs(scale[0] * scale[1]) < 1e-6,
            'bounds': bounds, 'scripts': own, 'above': sorted(set(above)), 'animated': anim, 'ui': rect,
            'root': path_of(chain[-1], 1) if chain else '',
        })

    def in_view(r):
        if view is None or r['bounds'] is None:
            return True
        b = r['bounds']
        return not (b[2] < view[0] or b[0] > view[2] or b[3] < view[1] or b[1] > view[3])

    def draw_key(r):
        # what breaks a batch: material (asset or builtin) and texture
        return (tuple(r['materials']), r['texture'])

    per_camera = []
    for cam in sorted(cameras, key=lambda c: c['depth']):
        if not cam['on'] or cam['mask'] == 0:
            per_camera.append({'name': cam['name'], 'on': cam['on'], 'depth': cam['depth'], 'mask': cam['mask'],
                               'target': cam['target'], 'scripts': cam['scripts'], 'drawn': 0})
            continue
        in_mask = [r for r in renderers if (cam['mask'] >> r['layer']) & 1 and not r['ui']]
        drawn = [r for r in in_mask if in_view(r)]
        # Unity's order for sprites: sorting layer, order in layer, then back to front (larger z first)
        drawn.sort(key=lambda r: (r['sortLayer'], r['order'], -r['z']))
        breaks = sum(1 for a, b in zip(drawn, drawn[1:]) if draw_key(a) != draw_key(b))
        # the least breaks if, inside each (sorting layer, order) group, equal keys were drawn together
        groups = defaultdict(set)
        for r in drawn:
            groups[(r['sortLayer'], r['order'])].add(draw_key(r))
        least = max(0, sum(len(k) for k in groups.values()) - 1)
        instanced = Counter()
        by_tex_shader = defaultdict(set)
        for r in drawn:
            if r['texture'] and r['texture'] not in ('none', 'local'):
                by_tex_shader[(r['texture'], r['shader'])].add(tuple(r['materials']))
        for k, v in by_tex_shader.items():
            if len(v) > 1:
                instanced[f'{k[0]} {k[1]}'] = len(v)
        blank = [r for r in drawn if r['alpha'] <= 0.001 or r['texture'] == 'none' or r['scale0']]
        dup = Counter((r['sprite'], tuple(r['materials']), r['pos'], r['sortLayer'], r['order']) for r in drawn
                      if r['sprite'])
        duplicates = sum(n - 1 for n in dup.values() if n > 1)
        per_camera.append({
            'name': cam['name'], 'on': True, 'depth': cam['depth'], 'mask': cam['mask'], 'target': cam['target'],
            'scripts': cam['scripts'], 'inMask': len(in_mask), 'noBounds': sum(1 for r in drawn if r['bounds'] is None),
            'drawn': len(drawn), 'breaks': breaks, 'leastBreaks': least,
            'materials': len({tuple(r['materials']) for r in drawn}), 'textures': len({r['texture'] for r in drawn}),
            'kinds': dict(Counter(r['kind'] for r in drawn)),
            'shaders': dict(Counter(r['shader'] for r in drawn).most_common(12)),
            'blend': sum(1 for r in drawn if 'BlendModeEffect' in r['scripts']),
            'fx2d': sum(1 for r in drawn if any(s.startswith('_2dxFX') for s in r['scripts'])),
            'allin1': sum(1 for r in drawn if 'AllIn1Shader' in r['scripts'] or 'AllIn1' in r['shader']),
            'blank': len(blank), 'blankStatic': sum(1 for r in blank if not r['animated']),
            'duplicates': duplicates, 'animated': sum(1 for r in drawn if r['animated']),
            'sameTexOwnMaterials': dict(instanced.most_common(10)),
            'topNames': dict(Counter(re.sub(r'[\d ()_]+$', '', r['name']) for r in drawn).most_common(12)),
            'msEstimate': round(PER_CAMERA + PER_RENDERER * len(drawn) + PER_BREAK * breaks, 2),
        })
    for c in per_camera:
        if c['on'] and c['drawn'] == 0 and 'msEstimate' not in c:
            c['msEstimate'] = PER_CAMERA

    # light masks by material: which share, which differ only by values
    lights = [r for r in renderers if r['layer'] in LIGHT_LAYERS]
    light_mats = Counter(tuple(r['materials']) for r in lights)
    value_groups = defaultdict(list)
    for key, n in light_mats.items():
        guids = [g for kind, g in key if kind == 'asset']
        if len(guids) != 1:
            continue
        values = material_values(material_text(index, guids[0]))
        value_groups[(values['shader'], values['keywords'], values['textures'])].append((guids[0], n, values))
    shared = []
    for (shader, keywords, tex), members in value_groups.items():
        if len(members) < 2:
            continue
        differing = set()
        for _, _, v in members[1:]:
            differing |= set(v['floats']) ^ set(members[0][2]['floats'])
            differing |= set(v['colors']) ^ set(members[0][2]['colors'])
        shared.append({'shader': mats[members[0][0]]['shader'], 'materials': len(members),
                       'renderers': sum(n for _, n, _ in members),
                       'differ': sorted({d[0] for d in differing})})
    light_summary = {
        'renderers': len(lights), 'inView': sum(1 for r in lights if in_view(r)),
        'materials': len(light_mats),
        'shaders': dict(Counter(r['shader'] for r in lights).most_common(8)),
        'animated': sum(1 for r in lights if r['animated']),
        'withScripts': dict(Counter(s for r in lights for s in r['scripts']).most_common(8)),
        'topMaterials': [{'materials': [mats[g]['name'] if k == 'asset' and g in mats else str(g) for k, g in key],
                          'n': n} for key, n in light_mats.most_common(8)],
        'sameShaderTexturesDifferOnlyByValues': shared,
    }
    return {'scene': scene_path.stem, 'view': view, 'cameras': per_camera, 'renderers': len(renderers),
            'lights': light_summary, 'list': renderers,
            'shadersAll': dict(Counter(r['shader'] for r in renderers).most_common(15))}


def main(argv):
    names = [a for a in argv if not a.startswith('-')] or SCENES
    index = ps.guid_index()
    scripts = ps.script_names()
    mats, rts, shaders = ps.material_info(index)
    textures = Textures(index)
    layers = sorting_layers()
    scenes = {p.stem: p for p in ps.EXPORT.rglob('*.unity')}
    OUT.mkdir(parents=True, exist_ok=True)
    lines = ['# Render survey', '',
             f'Per camera at load: renderers drawn (in mask and view), texture/material breaks in drawing order, '
             f'estimate = {PER_CAMERA} ms + {PER_RENDERER * 1000:.0f} us x drawn + {PER_BREAK * 1000:.0f} us x breaks.', '']
    for name in names:
        if name not in scenes:
            print('no scene', name)
            continue
        result = survey(scenes[name], scripts, mats, index, textures, layers)
        (OUT / f'{name}.json').write_text(json.dumps(result, indent=1, default=str))
        lines.append(f'## {name} ({result["renderers"]} active renderers)')
        lines.append('')
        lines.append('| Camera | Depth | Target | In mask | Drawn | Breaks (least) | Materials | Textures | Blend | 2dxFX | Blank (static) | Dup | Animated | Est. ms |')
        lines.append('| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |')
        total = 0.0
        for c in result['cameras']:
            if not c['on']:
                continue
            total += c.get('msEstimate', 0)
            lines.append(f"| {c['name']} | {c['depth']:g} | {c['target'] or 'screen'} | {c.get('inMask', 0)} | {c['drawn']} | "
                         f"{c.get('breaks', 0)} ({c.get('leastBreaks', 0)}) | {c.get('materials', 0)} | {c.get('textures', 0)} | "
                         f"{c.get('blend', 0)} | {c.get('fx2d', 0)} | {c.get('blank', 0)} ({c.get('blankStatic', 0)}) | "
                         f"{c.get('duplicates', 0)} | {c.get('animated', 0)} | {c.get('msEstimate', 0)} |")
        lines.append(f'| total | | | | | | | | | | | | | {total:.1f} |')
        lines.append('')
        lt = result['lights']
        lines.append(f"Light masks: {lt['renderers']} ({lt['inView']} in view), {lt['materials']} materials, "
                     f"shaders {lt['shaders']}, animated {lt['animated']}, scripts {lt['withScripts']}")
        for s in lt['sameShaderTexturesDifferOnlyByValues']:
            lines.append(f"- {s['materials']} materials of {s['shader']} ({s['renderers']} renderers) differ only in {s['differ']}")
        for c in result['cameras']:
            if c.get('drawn'):
                lines.append(f"- {c['name']}: top {c['topNames']}; shaders {c['shaders']}; same texture, own materials {c['sameTexOwnMaterials']}")
        lines.append('')
        print('\n'.join(lines[-(len(result['cameras']) + 12):]))
    (OUT / 'summary.md').write_text('\n'.join(lines) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main(sys.argv[1:])

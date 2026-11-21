"""What each of the game's scenes draws and runs, for the PS Vita's frame-rate work (docs/performance.md).

Reads the exported project's YAML (work/rip-<version>/ExportedProject: the scenes, materials, shaders, render
textures, post-processing profiles, prefabs), the decompiled shaders of the PS Vita project (work/rub-<version>-vita,
for GrabPass), and the game's MonoScripts (Rubinite_Data/globalgamemanagers.assets, read with UnityPy) for the
MonoBehaviours' class names: a script in a DLL is referenced by the first 4 bytes of MD4("s\\0\\0\\0" + namespace +
class name).

"At load" is what is active in the hierarchy and enabled as the scene is saved; what a fight turns on later
(timelines, the boss's phases, spawned prefabs) shows as inactive, and the prefabs the scene references are
summed separately (one level of references from the scene, then their own references, 3 deep).

Usage:
    uv run python -I tools/assess/perf_survey.py [scene names...] [--jobs N]
Writes work/perf-survey/<scene>.json and work/perf-survey/summary.md, and prints the summary.
"""

import argparse
import json
import os
import re
import struct
import sys
from collections import Counter, defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / 'work'
EXPORT = WORK / 'rip-2018.2.19f1' / 'ExportedProject' / 'Assets'
VITA_PROJECT = WORK / 'rub-2018.2.19f1-vita' / 'Assets'
OUT = WORK / 'perf-survey'
GAME_DATA = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Rubinite\Rubinite_Data')

# The fight scenes the 60 fps target is about (build index: name).
FIGHTS = {
    9: 'BeastLevel',
    10: 'GuardianLevel',
    19: 'GhostLevel',
    20: 'EyesTreeLevel',
    22: 'NestlingLevel',
    23: 'PlagueRootLevel',
    26: 'QueenLevel',
    27: 'WitchLevel',
}

RENDERER_CLASSES = {
    212: 'SpriteRenderer',
    23: 'MeshRenderer',
    199: 'ParticleSystemRenderer',
    96: 'TrailRenderer',
    120: 'LineRenderer',
    137: 'SkinnedMeshRenderer',
    1971: 'SpriteShapeRenderer',
    483: 'TilemapRenderer',
}
OTHER_CLASSES = {
    1: 'GameObject',
    4: 'Transform',
    224: 'RectTransform',
    20: 'Camera',
    114: 'MonoBehaviour',
    198: 'ParticleSystem',
    95: 'Animator',
    223: 'Canvas',
    222: 'CanvasRenderer',
    50: 'Rigidbody2D',
    82: 'AudioSource',
    108: 'Light',
    331: 'SpriteMask',
    320: 'PlayableDirector',
    61: 'BoxCollider2D',
    58: 'CircleCollider2D',
    60: 'PolygonCollider2D',
    70: 'CapsuleCollider2D',
    68: 'EdgeCollider2D',
    66: 'CompositeCollider2D',
}
BUILTIN_MATERIALS = {
    10754: 'Sprites-Default',
    10758: 'Sprites-Mask',
    10306: 'Default-Particle',
    10301: 'Default-Particle(legacy)',
    10302: 'Default-Diffuse',
    10303: 'Default-Material',
    2100000: 'local',
    10308: 'Default-ParticleSystem',
    10305: 'Default-Line',
}
BLEND_MODES = [
    'Normal',
    'Darken',
    'Multiply',
    'ColorBurn',
    'LinearBurn',
    'DarkerColor',
    'Lighten',
    'Screen',
    'ColorDodge',
    'LinearDodge',
    'LighterColor',
    'Overlay',
    'SoftLight',
    'HardLight',
    'VividLight',
    'LinearLight',
    'PinLight',
    'HardMix',
    'Difference',
    'Exclusion',
    'Subtract',
    'Divide',
]
RENDER_MODES = ['Grab', 'UnifiedGrab', 'Framebuffer']
# MonoBehaviours worth a count of their own (class names).
WATCHED = [
    'BlendModeEffect',
    'PostProcessLayer',
    'PostProcessVolume',
    'AmplifyColorEffect',
    'AmplifyColorVolume',
    'AmplifyColorVolume2D',
    'Mirror',
    'CinemachineBrain',
    'CinemachineVirtualCamera',
    'CinemachineCamera',
    'CinemachineConfiner',
    'CinemachineConfiner2D',
    'CinemachineImpulseSource',
    'CinemachineImpulseListener',
    'TextAnimator',
    'TextAnimatorPlayer',
    'UIParticle',
    'TextMeshPro',
    'TextMeshProUGUI',
    'Image',
    'RawImage',
    'Text',
    'RenderTextureResizeWithScreen',
    'PixelPerfectCamera',
    'SortingGroup',
    'StudioEventEmitter',
    'BehaviourTreeComponent',
    'AfterImageEffect',
]


def guid_index():
    """guid -> path of every asset in the export."""
    index = {}
    for meta in EXPORT.rglob('*.meta'):
        with open(meta, encoding='utf-8', errors='replace') as f:
            for line in f:
                if line.startswith('guid: '):
                    index[line[6:].strip()] = meta.with_suffix('')
                    break
    return index


def script_names():
    """MonoScript fileID (MD4 hash) -> class name, from the game's data (cached in work/perf-survey)."""
    cache = OUT / 'scripts.json'
    if cache.exists():
        return {int(k): v for k, v in json.loads(cache.read_text()).items()}
    import UnityPy
    from Crypto.Hash import MD4

    names = {}
    env = UnityPy.load(str(GAME_DATA / 'globalgamemanagers.assets'))
    for obj in env.objects:
        if obj.type.name != 'MonoScript':
            continue
        tree = obj.read_typetree()
        key = 's\0\0\0' + tree['m_Namespace'] + tree['m_ClassName']
        names[struct.unpack('<i', MD4.new(key.encode()).digest()[:4])[0]] = tree['m_ClassName']
    OUT.mkdir(parents=True, exist_ok=True)
    cache.write_text(json.dumps(names))
    return names


SHADER_NAME = re.compile(r'^\s*Shader\s+"([^"]+)"', re.MULTILINE)
GRAB = re.compile(r'GrabPass\s*\{\s*(?:"([^"]*)")?')


def shader_info():
    """Shader name -> {'grab': [names; '' for an unnamed GrabPass], 'passes': n} from the PS Vita project's
    decompiled shaders (the export's are placeholders without GrabPass)."""
    info = {}
    for path in VITA_PROJECT.rglob('*.shader'):
        text = path.read_text(encoding='utf-8', errors='replace')
        match = SHADER_NAME.search(text)
        if not match:
            continue
        grabs = sorted({g or '' for g in GRAB.findall(text)})
        info[match.group(1)] = {
            'grab': grabs,
            'passes': len(re.findall(r'^\s*Pass\s*$|^\s*Pass\s*\{', text, re.MULTILINE)),
            'file': str(path.relative_to(VITA_PROJECT)),
        }
    return info


def first(pattern, text, default=None, cast=str):
    match = re.search(pattern, text, re.MULTILINE)
    return cast(match.group(1)) if match else default


def material_info(index):
    """Material guid -> {'name', 'shader', 'rt': [render texture names its textures are]}; render texture
    guid -> {'name', 'size'}; shader guid -> name."""
    shaders, rts, mats = {}, {}, {}
    for guid, path in index.items():
        suffix = path.suffix.lower()
        if suffix == '.shader':
            match = SHADER_NAME.search(path.read_text(encoding='utf-8', errors='replace')[:2000])
            shaders[guid] = match.group(1) if match else path.stem
        elif suffix == '.rendertexture':
            text = path.read_text(encoding='utf-8', errors='replace')
            rts[guid] = {
                'name': path.stem,
                'size': f'{first(r"m_Width: (\d+)", text)}x{first(r"m_Height: (\d+)", text)}',
                'format': first(r'm_ColorFormat: (\d+)', text),
            }
    for guid, path in index.items():
        if path.suffix.lower() != '.mat':
            continue
        text = path.read_text(encoding='utf-8', errors='replace')
        shader_guid = first(r'm_Shader: \{fileID: -?\d+, guid: (\w+)', text)
        shader_id = first(r'm_Shader: \{fileID: (-?\d+)', text)
        shader = shaders.get(shader_guid) or (f'builtin#{shader_id}' if shader_guid else 'none')
        used = [rts[g]['name'] for g in re.findall(r'm_Texture: \{fileID: -?\d+, guid: (\w+)', text) if g in rts]
        mats[guid] = {'name': first(r'm_Name: (.*)', text, path.stem), 'shader': shader, 'rt': used}
    return mats, rts, shaders


HEADER = re.compile(r'^--- !u!(\d+) &(-?\d+)')
REF = r'\{fileID: (-?\d+)(?:, guid: (\w+))?'


def documents(path):
    """(class ID, file ID, text) for each object of a Unity YAML file."""
    cls = fid = None
    lines = []
    with open(path, encoding='utf-8', errors='replace') as f:
        for line in f:
            if line.startswith('--- !u!'):
                if cls is not None:
                    yield cls, fid, ''.join(lines)
                match = HEADER.match(line)
                cls, fid = int(match.group(1)), int(match.group(2))
                lines = []
            else:
                lines.append(line)
    if cls is not None:
        yield cls, fid, ''.join(lines)


def list_after(text, key):
    """The '- {fileID: .., guid: ..}' items under a top-level list key."""
    start = text.find('\n  ' + key + ':')
    if start < 0:
        return []
    items = []
    for line in text[start:].split('\n')[2:]:
        if not line.startswith('  - '):
            break
        match = re.match(r'  - ' + REF, line)
        if match:
            items.append((int(match.group(1)), match.group(2)))
    return items


def read_file(path):
    """The objects of a scene or prefab, by kind."""
    objects = {}
    for cls, fid, text in documents(path):
        objects[fid] = (cls, text)
    gos, parent_of, go_of_transform = {}, {}, {}
    comps = defaultdict(list)  # go -> [(cls, fid)]
    for fid, (cls, text) in objects.items():
        if cls == 1:
            gos[fid] = {
                'name': first(r'^  m_Name: (.*)', text, ''),
                'active': first(r'^  m_IsActive: (\d)', text, 1, int) == 1,
                'layer': first(r'^  m_Layer: (\d+)', text, 0, int),
            }
        else:
            go = first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            if go is not None:
                comps[go].append((cls, fid))
            if cls in (4, 224):
                go_of_transform[fid] = go
                parent_of[fid] = first(r'^  m_Father: \{fileID: (-?\d+)', text, 0, int)
    transform_of = {go: t for t, go in go_of_transform.items()}

    active_cache = {}

    def active(go):
        if go in active_cache:
            return active_cache[go]
        info = gos.get(go)
        result = bool(info and info['active'])
        if result:
            father = parent_of.get(transform_of.get(go), 0)
            if father and father in go_of_transform:
                result = active(go_of_transform[father])
        active_cache[go] = result
        return result

    def path_of(go, depth=4):
        names = []
        t = transform_of.get(go)
        while t and depth:
            g = go_of_transform.get(t)
            names.append(gos.get(g, {}).get('name', '?'))
            t = parent_of.get(t, 0)
            depth -= 1
        return '/'.join(reversed(names))

    sys.setrecursionlimit(20000)
    return objects, gos, comps, active, path_of


def survey_file(path, scripts, mats, rts, shader_meta, index):
    objects, gos, comps, active, path_of = read_file(path)
    result = {
        'file': str(path.relative_to(EXPORT)),
        'gameObjects': len(gos),
        'activeGameObjects': sum(1 for g in gos if active(g)),
    }
    counts = Counter()
    effective = Counter()
    by_shader = Counter()  # effective renderers by runtime shader
    by_shader_all = Counter()
    grab_renderers = []
    rt_readers = Counter()
    cameras = []
    particles = {
        'systems': 0,
        'active': 0,
        'activeLooping': 0,
        'maxParticlesActive': 0,
        'maxParticlesAll': 0,
        'rateActive': 0.0,
        'top': [],
    }
    blend = {
        'total': 0,
        'active': 0,
        'modes': Counter(),
        'activeModes': Counter(),
        'types': Counter(),
        'names': Counter(),
        'activeNames': Counter(),
    }
    behaviours = Counter()
    behaviours_active = Counter()
    volumes, layers, amplify = [], [], []
    refs = set()
    # BlendModeEffect's GameObjects first: it replaces their renderer's material as it is enabled.
    blend_gos = {}
    for cls, text in objects.values():
        if cls == 114 and scripts.get(first(r'^  m_Script: \{fileID: (-?\d+)', text, 0, int)) == 'BlendModeEffect':
            blend_gos[first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)] = (
                BLEND_MODES[first(r'^  _blendMode: (\d+)', text, 0, int)],
                RENDER_MODES[first(r'^  _renderMode: (\d+)', text, 0, int)],
            )

    for cls, text in objects.values():
        for g in re.findall(r'guid: (\w{32}), type: [23]', text):
            refs.add(g)
        if cls == 114:
            script = first(r'^  m_Script: \{fileID: (-?\d+)', text, 0, int)
            name = scripts.get(script, f'script#{script}')
            go = first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            on = go is not None and active(go) and first(r'^  m_Enabled: (\d)', text, 1, int) == 1
            behaviours[name] += 1
            if on:
                behaviours_active[name] += 1
            if name == 'BlendModeEffect':
                mode = BLEND_MODES[first(r'^  _blendMode: (\d+)', text, 0, int)]
                render = RENDER_MODES[first(r'^  _renderMode: (\d+)', text, 0, int)]
                blend['total'] += 1
                blend['modes'][f'{mode}/{render}'] += 1
                gname = re.sub(r'[\d ()]+$', '', gos.get(go, {}).get('name', '?'))
                blend['names'][gname] += 1
                if on:
                    blend['active'] += 1
                    blend['activeModes'][f'{mode}/{render}'] += 1
                    blend['activeNames'][gname] += 1
            elif name == 'PostProcessVolume':
                profile = first(r'^  sharedProfile: \{fileID: -?\d+, guid: (\w+)', text)
                volumes.append(
                    {
                        'go': path_of(go),
                        'on': on,
                        'global': first(r'^  isGlobal: (\d)', text, 0, int) == 1,
                        'weight': first(r'^  weight: ([\d.]+)', text, 1.0, float),
                        'profile': index[profile].stem if profile in index else profile,
                    }
                )
            elif name == 'PostProcessLayer':
                layers.append(
                    {
                        'go': path_of(go),
                        'on': on,
                        'aa': first(r'^  antialiasingMode: (\d+)', text, 0, int),
                        'volumeLayer': first(
                            r'^  volumeLayer:\n    serializedVersion: 2\n    m_Bits: (\d+)', text, 0, int
                        ),
                    }
                )
            elif name == 'AmplifyColorEffect':
                amplify.append({'go': path_of(go), 'on': on})
        elif cls == 20:
            go = first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            on = go is not None and active(go) and first(r'^  m_Enabled: (\d)', text, 1, int) == 1
            target = re.search(r'^  m_TargetTexture: ' + REF, text, re.MULTILINE)
            tguid = target.group(2) if target else None
            effects = sorted(
                scripts.get(first(r'^  m_Script: \{fileID: (-?\d+)', objects[c][1], 0, int), '?')
                for k, c in comps.get(go, [])
                if k == 114
            )
            cameras.append(
                {
                    'go': path_of(go),
                    'on': on,
                    'depth': first(r'^  m_Depth: (-?[\d.]+)', text, 0, float),
                    'clear': first(r'^  m_ClearFlags: (\d+)', text, 1, int),
                    'mask': first(r'^  m_CullingMask:\n    serializedVersion: 2\n    m_Bits: (\d+)', text, 0, int),
                    'target': rts[tguid]['name'] + '(' + rts[tguid]['size'] + ')' if tguid in rts else None,
                    'ortho': first(r'^  orthographic size: ([\d.]+)', text, 0, float),
                    'scripts': [e for e in effects if e not in ('CinemachineBrain',)]
                    + (['CinemachineBrain'] if 'CinemachineBrain' in effects else []),
                }
            )
        elif cls == 198:
            go = first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            on = go is not None and active(go)
            maximum = first(r'^    maxNumParticles: (\d+)', text, 0, int)
            looping = first(r'^  looping: (\d)', text, 0, int) == 1
            rate = 0.0
            m = re.search(
                r'^  EmissionModule:.*?^    rateOverTime:.*?scalar: ([\d.e+-]+)', text, re.MULTILINE | re.DOTALL
            )
            if m:
                rate = float(m.group(1))
            particles['systems'] += 1
            particles['maxParticlesAll'] += maximum
            if on:
                particles['active'] += 1
                particles['maxParticlesActive'] += maximum
                particles['rateActive'] += rate
                if looping:
                    particles['activeLooping'] += 1
                particles['top'].append((rate, maximum, path_of(go, 3)))
        if cls in RENDERER_CLASSES:
            kind = RENDERER_CLASSES[cls]
            go = first(r'^  m_GameObject: \{fileID: (-?\d+)', text, None, int)
            on = go is not None and active(go) and first(r'^  m_Enabled: (\d)', text, 1, int) == 1
            counts[kind] += 1
            if on:
                effective[kind] += 1
            names = []
            for mfid, mguid in list_after(text, 'm_Materials'):
                if mguid in mats:
                    names.append(mats[mguid]['shader'])
                    for rt in mats[mguid]['rt']:
                        rt_readers[rt] += 1 if on else 0
                elif mguid and mguid.startswith('0000000000000000'):
                    names.append('builtin:' + BUILTIN_MATERIALS.get(mfid, str(mfid)))
                elif mfid == 0:
                    names.append('none')
                else:
                    names.append(f'mat?{mguid}')
            if go in blend_gos:  # BlendModeEffect replaces the material as it is enabled
                mode, render = blend_gos[go]
                obj = (
                    'SpriteDefault'
                    if kind == 'SpriteRenderer'
                    else 'ParticleDefault'
                    if kind == 'ParticleSystemRenderer'
                    else 'MeshDefault'
                )
                names = [
                    ('Sprites/Default' if obj == 'SpriteDefault' else 'Legacy Shaders/Particles/Additive')
                    if mode == 'Normal'
                    else f'BlendModes/{obj}/{render}'
                ]
            for shader in names[:1] or ['none']:
                by_shader_all[shader] += 1
                if on:
                    by_shader[shader] += 1
                    meta = shader_meta.get(shader)
                    if meta and meta['grab']:
                        grab_renderers.append(
                            (shader, ','.join(n or '(unnamed)' for n in meta['grab']), path_of(go, 3))
                        )
    for kind, n in Counter(OTHER_CLASSES.get(cls) for cls, _ in objects.values()).items():
        if kind and kind not in ('GameObject', 'Transform', 'RectTransform', 'MonoBehaviour'):
            counts[kind] += n
    # UI graphics: a CanvasRenderer on an active object draws if its Graphic is enabled.
    effective['CanvasRenderer'] = sum(
        1
        for fid, (cls, text) in objects.items()
        if cls == 222 and active(first(r'^  m_GameObject: \{fileID: (-?\d+)', text, 0, int))
    )
    effective['Animator'] = sum(
        1
        for fid, (cls, text) in objects.items()
        if cls == 95
        and active(first(r'^  m_GameObject: \{fileID: (-?\d+)', text, 0, int))
        and first(r'^  m_Enabled: (\d)', text, 1, int) == 1
    )
    effective['Rigidbody2D'] = sum(
        1
        for fid, (cls, text) in objects.items()
        if cls == 50 and active(first(r'^  m_GameObject: \{fileID: (-?\d+)', text, 0, int))
    )
    effective['Canvas'] = sum(
        1
        for fid, (cls, text) in objects.items()
        if cls == 223
        and active(first(r'^  m_GameObject: \{fileID: (-?\d+)', text, 0, int))
        and first(r'^  m_Enabled: (\d)', text, 1, int) == 1
    )
    particles['top'] = [f'{p} rate={r:g} max={m}' for r, m, p in sorted(particles['top'], reverse=True)[:12]]
    result.update(
        {
            'components': dict(counts),
            'effective': dict(effective),
            'renderersByShader': dict(by_shader.most_common()),
            'renderersByShaderAll': dict(by_shader_all.most_common(40)),
            'grabRenderers': len(grab_renderers),
            'grabUnnamed': sum(1 for g in grab_renderers if '(unnamed)' in g[1]),
            'grabList': [' | '.join(g) for g in grab_renderers[:60]],
            'grabByShader': dict(Counter(g[0] for g in grab_renderers).most_common()),
            'rtReaders': dict(rt_readers),
            'cameras': cameras,
            'particles': particles,
            'blendModes': {k: (dict(v.most_common(30)) if isinstance(v, Counter) else v) for k, v in blend.items()},
            'behaviours': dict(behaviours.most_common()),
            'behavioursActive': dict(behaviours_active.most_common()),
            'watched': {
                w: f'{behaviours_active.get(w, 0)}/{behaviours.get(w, 0)}' for w in WATCHED if behaviours.get(w)
            },
            'volumes': volumes,
            'postLayers': layers,
            'amplify': amplify,
        }
    )
    return result, refs


def prefab_closure(refs, index, depth=3):
    """The prefabs a scene references, then theirs, depth deep."""
    seen, frontier = set(), {g for g in refs if g in index and index[g].suffix == '.prefab'}
    for _ in range(depth):
        new = set()
        for g in frontier - seen:
            seen.add(g)
            text = index[g].read_text(encoding='utf-8', errors='replace')
            new |= {
                r
                for r in re.findall(r'guid: (\w{32}), type: [23]', text)
                if r in index and index[r].suffix == '.prefab'
            }
        frontier = new
    return seen


def profile_summary(index, scripts):
    """Post-processing profile name -> its effects with their state ('Bloom', 'Bloom(off)')."""
    profiles = {}
    for path in index.values():
        if path.suffix != '.asset':
            continue
        with open(path, encoding='utf-8', errors='replace') as f:
            head = f.read(4000)
        if 'settings:' not in head and 'PostProcessProfile' not in head:
            continue
        effects = []
        is_profile = False
        for cls, _, text in documents(path):
            if cls != 114:
                continue
            name = scripts.get(first(r'^  m_Script: \{fileID: (-?\d+)', text, 0, int), '?')
            if name == 'PostProcessProfile':
                is_profile = True
                continue
            if 'enabled:' not in text or 'active:' not in text:
                continue
            on = (
                first(r'^  active: (\d)', text, 1, int) == 1
                and first(r'^  enabled:\n    overrideState: \d\n    value: (\d)', text, 1, int) == 1
            )
            extra = ''
            if name == 'Bloom':
                extra = f'[i={first(r"^  intensity:\n    overrideState: \d\n    value: ([\d.]+)", text, "?")}]'
            effects.append(name + extra + ('' if on else '(off)'))
        if is_profile:
            profiles[path.stem] = effects
    return profiles


SHARED = {}


def init_worker(shared):
    SHARED.update(shared)


def scene_job(name_and_path):
    name, path = name_and_path
    s = SHARED
    result, refs = survey_file(path, s['scripts'], s['mats'], s['rts'], s['shader_meta'], s['index'])
    prefabs = prefab_closure(refs, s['index'])
    spawn = Counter()
    spawn_blend = Counter()
    spawn_grab = Counter()
    for g in prefabs:
        r, _ = survey_file(s['index'][g], s['scripts'], s['mats'], s['rts'], s['shader_meta'], s['index'])
        spawn['prefabs'] += 1
        spawn['blendModeEffects'] += r['blendModes']['total']
        spawn['particleSystems'] += r['particles']['systems']
        spawn['renderers'] += sum(v for k, v in r['components'].items() if k in RENDERER_CLASSES.values())
        spawn['grabRenderers'] += r['grabRenderers']
        for k, v in r['blendModes']['modes'].items():
            spawn_blend[k] += v
        for k, v in r['grabByShader'].items():
            spawn_grab[k] += v
    result['prefabs'] = dict(spawn)
    result['prefabBlendModes'] = dict(spawn_blend.most_common(20))
    result['prefabGrabByShader'] = dict(spawn_grab.most_common(20))
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / f'{name}.json').write_text(json.dumps(result, indent=1, default=str))
    return name, result


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('scenes', nargs='*')
    parser.add_argument('--jobs', type=int, default=max(1, (os.cpu_count() or 4) // 2))
    args = parser.parse_args()
    import UnityPy  # noqa: F401  (fails early, before the slow indexing)

    index = guid_index()
    scripts = script_names()
    mats, rts, shaders = material_info(index)
    shader_meta = shader_info()
    build = build_scenes()
    scenes = [(n, EXPORT / p) for i, (n, p) in enumerate(build) if not args.scenes or n in args.scenes]
    profiles = profile_summary(index, scripts)
    (OUT / 'profiles.json').write_text(json.dumps(profiles, indent=1))
    (OUT / 'rendertextures.json').write_text(json.dumps(rts, indent=1))
    grab_shaders = {k: v for k, v in shader_meta.items() if v['grab']}
    (OUT / 'grab-shaders.json').write_text(json.dumps(grab_shaders, indent=1))
    shared = {
        'scripts': scripts,
        'mats': mats,
        'rts': rts,
        'shaders': shaders,
        'shader_meta': shader_meta,
        'index': index,
    }
    results = {}
    with ProcessPoolExecutor(args.jobs, initializer=init_worker, initargs=(shared,)) as pool:
        for name, result in pool.map(scene_job, scenes):
            results[name] = result
            print(f'{name}: {result["activeGameObjects"]}/{result["gameObjects"]} objects', flush=True)
    order = [n for n, _ in build]
    summary = summarize([(n, results[n]) for n in order if n in results])
    (OUT / 'summary.md').write_text(summary, encoding='utf-8')
    print(summary)


def build_scenes():
    """(name, path relative to Assets) of the build's scenes, in build order (globalgamemanagers' BuildSettings)."""
    cache = OUT / 'build-scenes.json'
    if cache.exists():
        return json.loads(cache.read_text())
    import UnityPy

    env = UnityPy.load(str(GAME_DATA / 'globalgamemanagers'))
    for obj in env.objects:
        if obj.type.name == 'BuildSettings':
            scenes = [(Path(p).stem, p[len('Assets/') :]) for p in obj.read_typetree()['scenes']]
            OUT.mkdir(parents=True, exist_ok=True)
            cache.write_text(json.dumps(scenes))
            return scenes
    sys.exit('no BuildSettings')


def ratio(active, total):
    return f'{active}/{total}'


def summarize(results):
    header = [
        '#',
        'Scene',
        'objects',
        'sprites',
        'particles (sys, max)',
        'UI gfx',
        'cams',
        'BlendMode',
        'grab draws (unnamed)',
        'PPVol',
        'Amplify',
        'vcams',
        'Animators',
    ]
    lines = [
        '# Rubinite scene cost survey',
        '',
        'Generated by tools/assess/perf_survey.py; "a/b" is active at load/total.',
        '',
    ]
    lines += ['| ' + ' | '.join(header) + ' |', '|' + '---|' * len(header)]
    for i, (name, r) in enumerate(results):
        e, c, w, p, b = r['effective'], r['components'], r['watched'], r['particles'], r['blendModes']
        cells = [
            i,
            name,
            ratio(r['activeGameObjects'], r['gameObjects']),
            ratio(e.get('SpriteRenderer', 0), c.get('SpriteRenderer', 0)),
            f'{ratio(p["active"], p["systems"])}, {p["maxParticlesActive"]}',
            e.get('CanvasRenderer', 0),
            ratio(sum(1 for cam in r['cameras'] if cam['on']), len(r['cameras'])),
            ratio(b['active'], b['total']),
            f'{r["grabRenderers"]} ({r["grabUnnamed"]})',
            w.get('PostProcessVolume', '-'),
            w.get('AmplifyColorEffect', '-'),
            w.get('CinemachineVirtualCamera', w.get('CinemachineCamera', '-')),
            ratio(e.get('Animator', 0), c.get('Animator', 0)),
        ]
        lines.append('| ' + ' | '.join(map(str, cells)) + ' |')
    lines.append('')
    for name, r in results:
        if name not in FIGHTS.values() and name not in {'NamelessChurch', 'TitleMenu'}:
            continue
        p, b = r['particles'], r['blendModes']
        on = [c for c in r['cameras'] if c['on']]
        cameras = '; '.join(
            f'{c["go"]} d={c["depth"]:g} mask={c["mask"]:#x} -> {c["target"] or "screen"} {",".join(c["scripts"])}'
            for c in on
        )
        targets = ', '.join(sorted({c['target'] for c in r['cameras'] if c['target']}))
        volumes = [(v['go'], v['profile']) for v in r['volumes'] if v['on']][:6]
        post_layers = ratio(sum(1 for layer in r['postLayers'] if layer['on']), len(r['postLayers']))
        lines += [
            f'## {name}',
            '',
            f'- objects {ratio(r["activeGameObjects"], r["gameObjects"])}; effective renderers {json.dumps(r["effective"])}',
            f'- cameras on: {cameras}',
            f'- cameras off: {len(r["cameras"]) - len(on)}, targets: {targets}',
            f'- BlendModeEffect active modes: {json.dumps(b["activeModes"])}',
            f'- BlendModeEffect active names: {json.dumps(dict(list(b["activeNames"].items())[:15]))}',
            f'- grab draws by shader: {json.dumps(r["grabByShader"])}',
            f'- top shaders (active): {json.dumps(dict(list(r["renderersByShader"].items())[:14]))}',
            f'- particles: {p["active"]} active ({p["activeLooping"]} looping), max {p["maxParticlesActive"]},'
            f' rate/s {p["rateActive"]:.0f}; top {p["top"][:5]}',
            f'- post: volumes on {volumes}; layers on {post_layers}',
            f'- RT readers (active renderers): {json.dumps(r["rtReaders"])}',
            f'- watched: {json.dumps(r["watched"])}',
            f'- prefabs referenced: {json.dumps(r["prefabs"])}; their blend modes {json.dumps(r["prefabBlendModes"])}',
            '',
        ]
    return '\n'.join(lines) + '\n'


if __name__ == '__main__':
    main()

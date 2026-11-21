"""Each level's texture and render-texture memory as the PS Vita build has it (docs/performance.md, Memory).

A level holds the textures its scene reaches through references (the scene's objects, the prefabs, materials,
animations, timelines and data assets they reference, and theirs), plus what stays loaded from the start: the
game's core prefabs (ApplicationCore, GamePlayCore, MenuCore, loaded from Resources by SingletonPrefab and kept
across scenes), the data overviews and TextMeshPro's settings with their fonts. That is what Unity loads with the
scene, and what Diag's -rub-textures reports on the console (RUB_TEXTURES), against which the totals are checked.

Each texture's stored size and format are computed as the builder does (tools/builder/textures.py target_size and
texture_format), from the importer's own settings with the PS Vita caps of asset_rules.vita_texture, so a change
to asset_rules.VITA_TEXTURE_CAPS shows here without a project stage. Render textures: the project's assets with
perf_rules' formats and sizes, and RenderTextureResizeWithScreen's sizes on the PS Vita (-rub-rt-sizes switch);
cameras' temporary targets aren't assets and are given as a fixed estimate (RT_TEMPS, from the console's lists).

Usage:
    uv run python -I tools/assess/memory_budget.py [--level NAME [--top N]] [--why TEXTURE] [--md FILE]
Writes work/memperf/budget.json (per level: totals by format and every texture with its size) and prints a table.
"""

import argparse
import json
import math
import os
import re
import sys
from collections import defaultdict
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tools' / 'downgrade'))
sys.path.insert(0, str(ROOT / 'tools' / 'builder'))
WORK = ROOT / 'work'
PROJECT = WORK / 'rub-2018.2.19f1-vita'
EXPORT = WORK / 'rip-2018.2.19f1' / 'ExportedProject'
OUT = WORK / 'memperf'
CACHE = OUT / 'index.json'
INFO_CACHE = OUT / 'texinfo.json'

GUID = re.compile(rb'guid: ([0-9a-f]{32})')
META_GUID = re.compile(r'^guid: ([0-9a-f]{32})', re.MULTILINE)
YAML = {'.asset', '.prefab', '.mat', '.anim', '.controller', '.overrideController', '.renderTexture', '.playable',
        '.signal', '.unity', '.spriteatlas', '.fontsettings', '.physicsMaterial2D', '.mixer'}  # fmt: skip
IMAGES = {'.png', '.jpg', '.tga'}

# Loaded at the start and kept (Resources; SingletonPrefab<T> loads "Core/<T>"): their references load with them.
ALWAYS = [
    'Assets/Resources/core/ApplicationCore.prefab',
    'Assets/Resources/core/MenuCore.prefab',
    'Assets/Resources/TMP Settings.asset',
    'Assets/Resources/LevelDataOverview.asset',
    'Assets/Resources/CharacterDataOverview.asset',
    'Assets/Resources/ItemDataOverview.asset',
    'Assets/Resources/SkillDataOverview.asset',
    'Assets/Resources/SkillTreeDataOverview.asset',
    'Assets/Resources/TalismanDataOverview.asset',
    'Assets/Resources/StrikeSkillDataOverview.asset',
    'Assets/Resources/AchievementDataOverview.asset',
    'Assets/Resources/MissionDataOverview.asset',
    'Assets/Resources/PlayerProjectileDataOverview.asset',
    'Assets/Resources/ControlActionDataOverview.asset',
    'Assets/Resources/GameSetting.asset',
]
# In play (every level but the start, title and cutscene-only scenes): the player.
GAMEPLAY = ['Assets/Resources/core/GamePlayCore.prefab']
NO_GAMEPLAY = {'GameStartup', 'TitleMenu', 'SceneTransition'}

SCREEN = (960, 544)
# Cameras' temporaries in a level with the camera rig (console, GhostLevel: TempBuffer_1 960x544 with depth, 3.98 MB;
# ImageEffects_Temp and TempBuffer_2, 1.99 MB each): AmplifyColor's image effects.
RT_TEMPS = 7.96 * 2**20
# Before memperf (--before): RenderTextureResizeWithScreen on the PS Vita with -rub-rt-sizes switch had these at half
# the screen (their resizers have switchOnly, extraScale Half), the rest at the screen's size. Now perf_rules.vita_rt_size.
RT_SWITCH_HALF = {'AimingMask', 'AimingMask_MissionFailed', 'CharacterMask'}
BEFORE_CAPS = [('execution', r'execution[^/]*$', 512)]

ALPHA8, RGB24, RGBA32, DXT1, DXT5 = 1, 3, 4, 10, 12
FORMAT_NAMES = {ALPHA8: 'Alpha8', RGB24: 'RGB24', RGBA32: 'RGBA32', DXT1: 'DXT1', DXT5: 'DXT5'}
BYTES_PER_PIXEL = {ALPHA8: 1, RGB24: 4, RGBA32: 4, DXT1: 0.5, DXT5: 1}  # as Diag's RUB_TEXTURES counts them


def walk_metas(assets: Path):
    for folder, _, files in os.walk(assets):
        for name in files:
            if name.endswith('.meta'):
                yield os.path.join(folder, name)


def index_project():
    """{guid: [path, refs]} for the project's assets, refs only for YAML ones; cached by file times."""
    cache = json.loads(CACHE.read_text()) if CACHE.exists() else {}
    fresh, by_guid = {}, {}
    for meta in walk_metas(PROJECT / 'Assets'):
        source = meta[:-5]
        ext = os.path.splitext(source)[1]
        if ext not in YAML and ext not in IMAGES:
            continue
        try:
            stamp = [os.stat(meta).st_mtime_ns, os.stat(source).st_mtime_ns]
        except FileNotFoundError:
            continue
        hit = cache.get(meta)
        if hit and hit[0] == stamp:
            entry = hit[1]
        else:
            with open(meta, encoding='utf-8', errors='replace') as f:
                found = META_GUID.search(f.read())
            if not found:
                continue
            refs = []
            if ext in YAML:
                with open(source, 'rb') as f:
                    refs = sorted({g.decode() for g in GUID.findall(f.read())} - {found[1]})
            entry = [found[1], Path(source).relative_to(PROJECT).as_posix(), refs]
        fresh[meta] = [stamp, entry]
        by_guid[entry[0]] = entry
    OUT.mkdir(parents=True, exist_ok=True)
    if fresh != cache:
        CACHE.write_text(json.dumps(fresh))
    return by_guid


def image_info(path):
    """(width, height, any texel not opaque) of an image."""
    from PIL import Image
    import numpy as np

    with Image.open(path) as image:
        width, height = image.size
        if image.mode in ('RGB', 'L', 'P') and 'transparency' not in image.info:
            return width, height, False
        alpha = np.asarray(image.convert('RGBA'))[..., 3]
        return width, height, bool((alpha < 255).any())


def texture_infos(paths):
    """{path: [width, height, alpha]}, cached by size and time."""
    cache = json.loads(INFO_CACHE.read_text()) if INFO_CACHE.exists() else {}
    out, todo = {}, []
    for p in paths:
        st = (PROJECT / p).stat()
        key = f'{p}|{st.st_size}|{st.st_mtime_ns}'
        if key in cache:
            out[p] = cache[key]
        else:
            todo.append((p, key))
    if todo:
        print(f'reading {len(todo)} images...', file=sys.stderr)
        with ProcessPoolExecutor() as pool:
            for (p, key), info in zip(todo, pool.map(image_info, [PROJECT / p for p, _ in todo], chunksize=4)):
                out[p] = cache[key] = list(info)
        INFO_CACHE.write_text(json.dumps(cache))
    return out


def importer_value(text, key, default=None):
    found = re.search(rf'^  {key}: (.*)$', text, re.MULTILINE)
    return found[1].strip() if found else default


def default_platform(text):
    """The DefaultTexturePlatform block's textureFormat and textureCompression."""
    block = re.search(r'buildTarget: DefaultTexturePlatform\n((?:    .*\n)*)', text)
    body = block[1] if block else ''
    fmt = re.search(r'textureFormat: (-?\d+)', body)
    comp = re.search(r'textureCompression: (\d+)', body)
    return int(fmt[1]) if fmt else -1, comp[1] if comp else '1'


def nearest_pot(n, limit):
    return min(limit, 1 << max(0, round(math.log2(max(1, n)))))


def is_pot(n):
    return n & (n - 1) == 0


def repacked_size(path, size, kind, w, h):
    """(width, height) the builder stores a texture repack_rules marks at (tools/builder/repack.py), or None: the
    importer's settings with the PS Vita size asset_rules gives it now and the mark."""
    import copy

    import repack
    import textures

    settings = copy.deepcopy(textures.meta(str(PROJECT / (path + '.meta')))['TextureImporter'])
    psp2 = textures.platform(settings, textures.BUILD_TARGET)
    if psp2 is None:
        return None
    psp2['maxTextureSize'] = str(size)
    psp2['textureCompression'] = '0' if kind == 'raw' else '1'
    settings['userData'] = repack.MARK
    lay = repack.layout(path, settings, (w, h))
    return lay.size if lay else None


def stored(path, meta_text, width, height, alpha, before, repack_marked=False):
    """(width, height, format, cap name) the builder stores the texture at with asset_rules.vita_texture's caps (before:
    those before memperf, the execution sheets' only)."""
    import asset_rules

    if before:
        saved = asset_rules.VITA_TEXTURE_CAPS
        asset_rules.VITA_TEXTURE_CAPS = BEFORE_CAPS
        try:
            size, kind, cap = asset_rules.vita_texture(path.rsplit('.', 1)[0], meta_text)
        finally:
            asset_rules.VITA_TEXTURE_CAPS = saved
    else:
        size, kind, cap = asset_rules.vita_texture(path.rsplit('.', 1)[0], meta_text, PROJECT / path)
    alpha = alpha and importer_value(meta_text, 'alphaUsage', '1') != '0'
    scale = min(1.0, size / max(width, height))
    w, h = max(1, round(width * scale)), max(1, round(height * scale))
    sprite = importer_value(meta_text, 'textureType') == '8'
    pot_scaled = importer_value(meta_text, 'nPOTScale', '0') != '0' and not sprite
    compressed = kind in ('dxt', 'dxt1a')
    if (compressed or pot_scaled) and not (is_pot(w) and is_pot(h)):
        limit = 1 << int(math.log2(size))
        w, h = nearest_pot(w, limit), nearest_pot(h, limit)
    if kind == 'alpha8':
        fmt = ALPHA8
    elif compressed:
        fmt = DXT5 if alpha and kind == 'dxt' else DXT1
        if not (is_pot(w) and is_pot(h)):
            fmt = RGBA32 if alpha else RGB24
    else:
        fmt = RGBA32 if alpha else RGB24
    if repack_marked and fmt in (DXT1, DXT5):
        packed = repacked_size(path, size, kind, width, height)
        if packed:
            w, h = packed
            cap = (cap + '+' if cap else '') + 'repack'
    return w, h, fmt, cap


def render_texture(path, before):
    """(name, width, height, colour bytes, depth bytes) of a render texture asset on the PS Vita: perf_rules' formats
    (from the project) and sizes (from the game's sizes; before: 960x544 and the Switch's half masks)."""
    import perf_rules

    text = (PROJECT / path).read_text(encoding='utf-8', errors='replace')
    name = re.search(r'm_Name: (.*)', text)[1].strip()
    game = json.loads(perf_rules.CACHE.read_text())['textures'].get(name)
    width, height = (game[2], game[3]) if game else (int(re.search(r'm_Width: (\d+)', text)[1]), int(re.search(r'm_Height: (\d+)', text)[1]))
    if before:
        width, height = SCREEN if (width, height) == perf_rules.FULL_HD else (width, height)
        if name in RT_SWITCH_HALF:
            width, height = SCREEN[0] // 2, SCREEN[1] // 2
    else:
        width, height = perf_rules.vita_rt_size(name, width, height)
    color = {0: 4, 16: 1, 2: 8}.get(int(re.search(r'm_ColorFormat: (\d+)', text)[1]), 4)
    depth = 4 if int(re.search(r'm_DepthFormat: (\d+)', text)[1]) else 0
    return name, width, height, color, depth


def closure(roots, by_guid, path_to_guid):
    seen, stack = {}, [(path_to_guid[r], None) for r in roots if r in path_to_guid]
    while stack:
        g, parent = stack.pop()
        if g in seen or g not in by_guid:
            continue
        seen[g] = parent
        stack.extend((r, g) for r in by_guid[g][2] if r not in seen)
    return seen


def chain(g, parents, by_guid):
    out = []
    while g is not None:
        out.append(by_guid[g][1])
        g = parents.get(g)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--level', help='one level: its largest textures and render textures')
    ap.add_argument('--top', type=int, default=40)
    ap.add_argument('--why', help="with --level, the reference chain from the level's roots to textures matching this regex")
    ap.add_argument('--before', action='store_true', help="the build before memperf's cuts (execution sheets capped only)")
    ap.add_argument('--dxt1a', action='store_true', help='with RUB_DXT1A on (one-bit alpha DXT1 for binary-alpha sprites)')
    ap.add_argument('--no-repack', action='store_true', help='without repack_rules/tools/builder/repack.py (sprite textures repacked)')
    ap.add_argument('--md', help='write the table as markdown to this file')
    a = ap.parse_args()

    import asset_rules
    import perf_rules

    by_guid = index_project()
    path_to_guid = {e[1]: g for g, e in by_guid.items()}
    scenes = re.findall(r'path: (Assets/.*\.unity)', (PROJECT / 'ProjectSettings' / 'EditorBuildSettings.asset').read_text())
    images = [e[1] for e in by_guid.values() if os.path.splitext(e[1])[1] in IMAGES]
    infos = texture_infos(images)
    metas = {}
    for p in images:
        meta = (PROJECT / (p + '.meta')).read_text(encoding='utf-8', errors='replace')
        if 'TextureImporter:' in meta:
            metas[p] = meta
    if not a.before:
        asset_rules.FONT_ATLAS_CAPS.update(perf_rules.font_atlas_caps(PROJECT, {}))
        jobs = [asset_rules.smooth_job(PROJECT / p, m, asset_rules.vita_texture(p.rsplit('.', 1)[0], m)[0]) for p, m in metas.items()]
        perf_rules.prepare_smooth([job for job in jobs if job])
        if a.dxt1a:
            asset_rules.DXT1A['on'] = True
            perf_rules.prepare_binary([PROJECT / p for p, m in metas.items() if asset_rules.smooth_job(PROJECT / p, m, 1)])
    marks = {}
    if not (a.before or a.no_repack):
        import repack_rules

        marks = repack_rules.repack_marks(EXPORT)
    texture = {}
    for p, meta in metas.items():
        w, h, alpha = infos[p]
        sw, sh, fmt, cap = stored(p, meta, w, h, alpha, a.before, path_to_guid[p] in marks)
        texture[path_to_guid[p]] = (p, sw, sh, fmt, sw * sh * BYTES_PER_PIXEL[fmt], cap, (w, h))
    rts = {}
    for g, e in by_guid.items():
        if e[1].endswith('.renderTexture'):
            rts[g] = render_texture(e[1], a.before)

    always = closure(ALWAYS, by_guid, path_to_guid)
    gameplay = closure(ALWAYS + GAMEPLAY, by_guid, path_to_guid)
    results = {}
    for index, scene in enumerate(scenes):
        name = Path(scene).stem
        roots = [scene] + ([] if name in NO_GAMEPLAY else GAMEPLAY) + ALWAYS
        pool = f'Assets/Resources/objectpools/{name}ObjectPool.asset'
        if pool in path_to_guid:
            roots.append(pool)
        parents = closure(roots, by_guid, path_to_guid)
        by_format, rows = defaultdict(float), []
        for g in parents:
            if g in texture:
                p, sw, sh, fmt, size, cap, orig = texture[g]
                by_format[FORMAT_NAMES[fmt]] += size
                rows.append((size, p, f'{sw}x{sh}', FORMAT_NAMES[fmt], cap, g))
            elif g in rts:
                rt_name, w, h, color, depth = rts[g]
                size = w * h * (color + depth)
                kind = 'RT_R8' if color == 1 else 'RT_ARGB32'
                by_format[kind] += size
                rows.append((size, by_guid[g][1], f'{w}x{h}', kind, None, g))
        has_rig = any('LightingMap' in r[1] for r in rows)
        if has_rig:
            by_format['RT_temps'] += RT_TEMPS
        total = sum(by_format.values())
        rows.sort(reverse=True)
        results[name] = {
            'index': index,
            'total': total,
            'by_format': dict(by_format),
            'textures': [[r[1], r[2], r[3], r[0], r[4]] for r in rows],
        }
        if a.level == name:
            print(f'{name} (build index {index}): {total / 2**20:.1f} MB, {len(rows)} textures; '
                  + ' '.join(f'{k}={v / 2**20:.1f}' for k, v in sorted(by_format.items(), key=lambda kv: -kv[1])))
            only_here = {g for g in parents} - set(gameplay if name not in NO_GAMEPLAY else always)
            for size, p, dims, kind, cap, g in rows[: a.top]:
                where = 'level' if g in only_here else 'core'
                print(f'  {size / 2**20:6.2f} MB {dims:>9} {kind:9} {where:5} {p}' + (f'  [{cap}]' if cap else ''))
            if a.why:
                for size, p, dims, kind, cap, g in rows:
                    if re.search(a.why, p, re.IGNORECASE):
                        print(f'{p}:\n    ' + '\n    <- '.join(chain(g, parents, by_guid)[1:6]))
    OUT.mkdir(parents=True, exist_ok=True)
    name = 'budget-before' if a.before else 'budget-dxt1a' if a.dxt1a else 'budget-norepack' if a.no_repack else 'budget'
    (OUT / f'{name}.json').write_text(json.dumps(results, indent=1))
    lines = ['| Level (index) | Total MB | Textures | DXT5 | DXT1 | Alpha8 | RGBA32/RGB24 | Render textures |',
             '| --- | --- | --- | --- | --- | --- | --- | --- |']
    for name, r in sorted(results.items(), key=lambda kv: kv[1]['index']):
        f = r['by_format']
        mb = lambda *keys: sum(f.get(k, 0) for k in keys) / 2**20
        rt = mb('RT_R8', 'RT_ARGB32', 'RT_temps')
        lines.append(f"| {name} ({r['index']}) | {r['total'] / 2**20:.1f} | {r['total'] / 2**20 - rt:.1f} | {mb('DXT5'):.1f} | "
                     f"{mb('DXT1'):.1f} | {mb('Alpha8'):.1f} | {mb('RGBA32', 'RGB24'):.1f} | {rt:.1f} |")
    table = '\n'.join(lines)
    if not a.level:
        print(table)
    if a.md:
        Path(a.md).write_text(table + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()

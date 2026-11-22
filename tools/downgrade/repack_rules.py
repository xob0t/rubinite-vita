"""Which sprite textures the PS Vita build repacks (tools/builder/repack.py; memperf, docs/performance.md Memory).

The builder can store a sprite texture as only the parts its sprites draw, moved closer together, and point each
sprite's textureRect and UV transform at its new place. Every sprite then draws the same texels, as long as
whatever reads the texture goes through the sprites' UVs. This rule marks (importer userData `rub-repack`, which the
builder reads) the PS Vita's sprite textures for which that holds, as far as the project's files show:

- the texture as a texture (fileID 2800000) is referenced by nothing: no material, particle system, UI RawImage,
  font or script field samples it at UVs of its own;
- no sprite of it is referenced by a data asset (.asset: ScriptableObjects, TextMeshPro sprite assets, SpriteShape
  profiles), where any script could hand it to any renderer;
- not in a Resources folder (Resources.Load<Texture2D> by name), not readable (scripts read its pixels by the sprite's
  rect: ShapeTextureFollowSprite), not wrapping (Repeat: a UI Image tiles such a sprite by UVs beyond its rect);
- no renderer that may draw one of its sprites has a shader that does more with the UVs than sample the sprite there
  (2DxFX, AllIn1SpriteShader, the shader graphs: gradients, distortions, outlines by UV). "May draw": a SpriteRenderer
  or UI Image with such a material taints the sprites referenced anywhere under the topmost ancestor with an Animator
  (or the renderer's own GameObject), the clips of every Animator there, the timelines of the PlayableDirectors that
  bind one of them, and the sprites of renderers that scripts there point at (SetSpriteByAnotherSpriteRenderer).

What the rule can't see: a script that gives a renderer with such a shader a sprite it found elsewhere at run time
(MasterLevelShadow copies the player's sprite to a blurred shadow). Those read a few texels around the sprite's part
at most, and repack.PAD keeps 4 around each.

Scripts that compute UVs from Sprite.rect and the texture's size (USprite, the shadows by point lights) are routed to
RubCompat.FrameCosts.StoredRect by the rewriter (rewriter/Perf.cs, StoredSpriteRects): that was wrong already for
every texture the PS Vita stores smaller than its image.

    marks = repack_marks(folder)        # {texture guid: True} for the Assets under folder
    repack_overlay(exported, overlay, platform) -> {meta path: text with the mark}
"""

import re
from collections import defaultdict
from pathlib import Path

from common import listing, log, scan

MARK = 'rub-repack'
# Shaders that sample the sprite at its UVs and do nothing else with them (they may tint, blend with the screen by
# its position, or mask in world space).
SAFE_SHADERS = {
    'Sprites/Default',
    'UI/Default',
    'Sprites/SpriteHDR',
    'Alpha Masked/Sprites Alpha Masked - World Coords',
}
SAFE_SHADER_PREFIXES = ('BlendModes/SpriteDefault/', 'BlendModes/UIDefault/')
SAFE_SHADERS |= {'2DxFX_Extra_Shaders/Brightness', '2DxFX_Extra_Shaders/ColorOnly'}
# AllIn1SpriteShader is one shader whose material keywords pick its effects. The export lost them (Unity 6 keeps them
# in m_ValidKeywords; game_material_keywords reads them from the game). Safe: effects on the colour, outlines a few
# texels wide, and with ATLAS_ON (SetAtlasUvs gives the shader the sprite's textureRect, so its UV effects are
# relative to the sprite wherever it is) all but the ones that sample far from the texel drawn.
ALLIN1 = 'AllIn1SpriteShader/'
ALLIN1_SAFE = {
    'HITEFFECT_ON', 'GREYSCALE_ON', 'NEGATIVE_ON', 'HSV_ON', 'POSTERIZE_ON', 'GHOST_ON', 'COLORRAMP_ON', 'GRADIENTCOLORRAMP_ON',
    'CONTRAST_ON', 'ALPHACUTOFF_ON', 'ALPHAOUTLINE_ON', 'ATLAS_ON', 'OUTBASE_ON', 'OUTBASEPIXELPERF_ON', 'OUTBASE8DIR_ON',
    'ONLYOUTLINE_ON', 'INNEROUTLINE_ON', 'ONLYINNEROUTLINE_ON', 'CHROMABERR_ON', 'ETC1_EXTERNAL_ALPHA', 'FLICKER_ON',
    'GLOW_ON',  # the sprite's own colour, unless GLOWTEX_ON (a glow texture at the sprite's UVs)
    *(f'CHANGECOLOR{n}_ON' for n in ['', *range(1, 11)]),
}
ALLIN1_FAR = {'WAVEUV_ON', 'ROUNDWAVEUV_ON', 'TWISTUV_ON', 'ROTATEUV_ON', 'POLARUV_ON', 'FISHEYE_ON', 'PINCH_ON', 'ZOOMUV_ON',
              'OFFSETUV_ON', 'SHAKEUV_ON', 'DOODLE_ON', 'WIND_ON', 'DISTORT_ON', 'GLITCH_ON', 'BLUR_ON', 'BLURISHD_ON',
              'MOTIONBLUR_ON', 'OUTDIST_ON', 'PIXELATE_ON'}
# The game's scripts that copy one renderer's sprite to another they point at (a sprite assignment from another
# renderer's .sprite in their code): what the renderer they point at may draw, theirs may draw too.
COPIERS = {
    'AfterImageEffect', 'All1CreateUnifiedOutline', 'DummyPlayer', 'MasterLevelShadow', 'SetImageSpriteByAnotherImage',
    'SetMaskSpriteBySpriteRenderer', 'SetSpriteByAnotherSpriteRenderer', 'SetUSpriteByAnotherSpriteRenderer',
    'USpriteShadowByPointLight',
}
KEYWORD_CACHE = Path(__file__).resolve().parents[2] / 'work' / 'perf-material-keywords.json'
BUILTIN = '0000000000000000f000000000000000'
BUILTIN_SAFE_SHADERS = {10753: 'Sprites/Default', 10770: 'UI/Default'}
BUILTIN_SAFE_MATERIALS = {10754, 10755}  # Sprites-Default, Sprites-Mask
YAML = ('.unity', '.prefab', '.mat', '.anim', '.controller', '.overrideController', '.playable', '.asset', '.shader')

HEADER = re.compile(r'^--- !u!(\d+) &(-?\d+)', re.M)
REF = re.compile(r'\{fileID: (-?\d+), guid: ([0-9a-f]{32})')
LOCAL = re.compile(r'\{fileID: (-?\d+)\}')
SHADER_NAME = re.compile(r'^\s*Shader\s+"([^"]+)"', re.M)
SPRITE_RENDERER, ANIMATOR, DIRECTOR, TRANSFORM, RECT_TRANSFORM, MONO = 212, 95, 320, 4, 224, 114


def _is_sprite(fid):
    return 21300000 <= fid < 21400000


def scan_file(path: Path):
    """What repack_marks needs of one YAML file (common.scan caches it)."""
    text = path.read_text(encoding='utf-8', errors='replace')
    ext = path.suffix
    if ext == '.shader':
        name = SHADER_NAME.search(text)
        return {'name': name[1] if name else ''}
    refs = REF.findall(text)
    out = {
        'tex': sorted({g for f, g in refs if int(f) == 2800000}),
        'spr': sorted({g for f, g in refs if _is_sprite(int(f))}),
    }
    if ext == '.mat':
        shader = re.search(r'm_Shader: \{fileID: (-?\d+)(?:, guid: ([0-9a-f]{32}))?', text)
        out['shader'] = [int(shader[1]), shader[2] or ''] if shader else [0, '']
        name = re.search(r'^  m_Name: (.*)$', text, re.M)
        out['name'] = name[1].strip() if name else ''
    elif ext in ('.controller', '.overrideController', '.playable', '.anim'):
        out['refs'] = sorted({g for _, g in refs})
    if ext == '.anim':
        curves = defaultdict(set)  # path -> sprite guids its m_Sprite curves set
        block = re.search(r'^  m_PPtrCurves:\n((?:  [ -].*\n)*)', text, re.M)
        for entry in re.split(r'^  - curve:', block[1] if block else '', flags=re.M)[1:]:
            attribute = re.search(r'^    attribute: (.*)$', entry, re.M)
            path = re.search(r'^    path: ?(.*)$', entry, re.M)
            if attribute and attribute[1].strip() == 'm_Sprite':
                curves[(path[1].strip() if path else '').strip("'\"")] |= {g for f, g in REF.findall(entry) if _is_sprite(int(f))}
        out['curves'] = {k: sorted(v) for k, v in curves.items()}
    if ext not in ('.unity', '.prefab'):
        return out
    heads = list(HEADER.finditer(text))
    go_of, father_of_tr, go_spr, renderers, ctrl, directors, links = {}, {}, defaultdict(set), [], defaultdict(set), [], []
    mono_mats, names, monos = [], {}, []
    renderer_docs = {}
    bodies = []
    for i, h in enumerate(heads):
        cls, fid = int(h[1]), int(h[2])
        body = text[h.end() : heads[i + 1].start() if i + 1 < len(heads) else len(text)]
        bodies.append((cls, fid, body))
        g = re.search(r'm_GameObject: \{fileID: (-?\d+)', body)
        if g:
            go_of[fid] = int(g[1])
        if cls == SPRITE_RENDERER:
            renderer_docs[fid] = True
    for cls, fid, body in bodies:
        if cls == 1:
            n = re.search(r'^  m_Name: ?(.*)$', body, re.M)
            names[fid] = n[1].strip().strip("'\"") if n else ''
        go = go_of.get(fid)
        if cls in (TRANSFORM, RECT_TRANSFORM):
            f = re.search(r'm_Father: \{fileID: (-?\d+)', body)
            father_of_tr[fid] = int(f[1]) if f else 0
        if go is None:
            continue
        sprites = {g for f, g in REF.findall(body) if _is_sprite(int(f))}
        go_spr[go] |= sprites
        if cls == SPRITE_RENDERER or (cls == MONO and 'm_Sprite:' in body and 'm_Material:' in body):
            if cls == SPRITE_RENDERER:
                block = re.search(r'm_Materials:\n((?:  - .*\n)*)', body)
                mats = re.findall(r'\{fileID: (-?\d+)(?:, guid: ([0-9a-f]{32}))?', block[1]) if block else []
            else:
                m = re.search(r'm_Material: \{fileID: (-?\d+)(?:, guid: ([0-9a-f]{32}))?', body)
                mats = [(m[1], m[2] or '')] if m else []
            renderers.append([go, [[int(f), g or ''] for f, g in mats]])
        elif cls == ANIMATOR:
            c = re.search(r'm_Controller: \{fileID: (-?\d+), guid: ([0-9a-f]{32})', body)
            if c:
                ctrl[go].add(c[2])
        elif cls == DIRECTOR:
            p = re.search(r'm_PlayableAsset: \{fileID: (-?\d+), guid: ([0-9a-f]{32})', body)
            bound = [int(f) for f in re.findall(r'value: \{fileID: (-?\d+)\}', body)]
            if p:
                directors.append([p[2], bound])
        if cls == MONO:
            materials = sorted({g for f, g in REF.findall(body) if int(f) == 2100000})
            if materials and not ('m_Sprite:' in body and 'm_Material:' in body):
                mono_mats.append([go, materials])  # a script that may give a renderer one of these
            targets = set()
            script = re.search(r'm_Script: \{fileID: (-?\d+), guid: [0-9a-f]{32}', body)
            for t in LOCAL.findall(body):
                t = int(t)
                if t in renderer_docs and script:
                    links.append([go, t, int(script[1])])
                targets.add(t)
            if sprites and targets:
                monos.append([sorted(targets), sorted(sprites)])
    # GameObjects' fathers (by GameObject), from their transforms
    tr_of_go = {go: tr for tr, go in go_of.items() if tr in father_of_tr}
    father = {go: go_of.get(father_of_tr[tr], 0) for go, tr in tr_of_go.items()}
    out.update(
        father={str(k): v for k, v in father.items() if v},
        names={str(k): v for k, v in names.items()},
        go_spr={str(k): sorted(v) for k, v in go_spr.items() if v},
        renderers=renderers + [[go, [[2100000, m] for m in mats]] for go, mats in mono_mats],
        ctrl={str(k): sorted(v) for k, v in ctrl.items()},
        directors=[[p, [go_of.get(b, b) for b in bound]] for p, bound in directors],
        links=[[a, go_of.get(b, b), script] for a, b, script in links],
        # a script's sprites, by the GameObjects it points at: a script that sets a renderer's sprite holds it
        monos=[[sorted({go_of.get(t, t) for t in targets}), sprites] for targets, sprites in monos],
    )
    return out


def _closure(start, refs):
    seen, stack = set(), list(start)
    while stack:
        g = stack.pop()
        if g in seen:
            continue
        seen.add(g)
        stack.extend(refs.get(g, ()))
    return seen


def game_material_keywords(game: Path, joined=True) -> dict:
    """{material name: [keywords]} of the game's materials (Unity 6's m_ValidKeywords; all of a name's, joined), read
    with UnityPy from game (Rubinite_Data) and cached by file size and timestamp in work/perf-material-keywords.json.
    joined=False: {material name: [[keywords] of each distinct set its materials have]}."""
    import json

    game = game.resolve()
    files = sorted(p for p in game.iterdir() if p.suffix == '.assets' or (p.name.startswith('level') and not p.suffix))
    stamp = []
    for p in files:
        stat = p.stat()
        stamp.append([p.name, stat.st_size, stat.st_mtime_ns])
    if KEYWORD_CACHE.exists():
        cached = json.loads(KEYWORD_CACHE.read_text(encoding='utf-8'))
        if cached.get('game') == str(game) and cached.get('stamp') == stamp and 'sets' in cached:
            return _joined(cached['sets']) if joined else cached['sets']
    from concurrent.futures import ProcessPoolExecutor

    sets = defaultdict(set)
    with ProcessPoolExecutor(6) as pool:
        for found in pool.map(_material_keywords, files):
            for name, valid in found:
                sets[name].add(tuple(sorted(valid)))
    out = {k: sorted(list(x) for x in v) for k, v in sets.items()}
    record = {'game': str(game), 'stamp': stamp, 'sets': out}
    KEYWORD_CACHE.write_text(json.dumps(record, ensure_ascii=False), encoding='utf-8')
    return _joined(out) if joined else out


def _joined(sets):
    return {k: sorted({w for x in v for w in x}) for k, v in sets.items()}


def _material_keywords(path):
    import UnityPy

    out = []
    for obj in UnityPy.load(str(path)).objects:
        if obj.type.name == 'Material':
            try:
                t = obj.read_typetree()
            except Exception:  # noqa: BLE001 - a material UnityPy can't read keeps no keywords here
                continue
            out.append([t.get('m_Name') or '', t.get('m_ValidKeywords') or []])
    return out


def allin1_safe(keywords):
    k = set(keywords)
    return k <= ALLIN1_SAFE or ('ATLAS_ON' in k and not k & ALLIN1_FAR)


def repack_marks(folder: Path, report=None, game: Path = None):
    """{texture guid: True} for the sprite textures under folder/Assets the builder may repack (see the module)."""
    assets = folder / 'Assets'
    files = scan('repack', assets, lambda r: r.suffix in YAML, scan_file, version='6', processes=True)
    guid_of, path_of = {}, {}
    for relative, stat in listing(assets).items():
        if stat is None or relative.suffix != '.meta':
            continue
        source = relative.with_suffix('')
        if source.suffix not in YAML + ('.png', '.jpg', '.tga'):
            continue
        with open(assets / relative, encoding='utf-8', errors='replace') as f:
            g = re.search(r'^guid: ([0-9a-f]{32})', f.read(200), re.M)
        if g:
            guid_of[source] = g[1]
            path_of[g[1]] = source
    info = {guid_of[r]: v for r, v in files.items() if r in guid_of}
    shader_names = {g: v['name'] for g, v in info.items() if 'name' in v}
    refs = {g: v['refs'] for g, v in info.items() if 'refs' in v}
    sprites_of = {g: v.get('spr', ()) for g, v in info.items()}

    if game is None:
        from common import default_game, game_data

        game = game_data(default_game())
    keywords = game_material_keywords(game)
    from asset_rules import script_file_id

    copiers = {script_file_id('', name) for name in COPIERS}  # the game's scripts are in Assembly-CSharp, no namespace

    def material_safe(fid, guid):
        if fid == 0 or (guid == BUILTIN and fid in BUILTIN_SAFE_MATERIALS):
            return True
        m = info.get(guid)
        if m is None or 'shader' not in m:
            return False
        sfid, sguid = m['shader']
        if sguid == BUILTIN:
            return sfid in BUILTIN_SAFE_SHADERS
        name = shader_names.get(sguid)
        if name is None:
            return False
        if name.startswith(ALLIN1):
            return allin1_safe(keywords.get(m.get('name'), ['?']))
        if name.startswith('TextMeshPro/'):
            return True  # text: TextMeshPro draws glyphs from its font atlases and sprite assets (texture-referenced)
        return name in SAFE_SHADERS or name.startswith(SAFE_SHADER_PREFIXES)

    curves = {g: v['curves'] for g, v in info.items() if 'curves' in v}

    def clip_sprites(guids, path):
        """Sprite texture guids the clips these controllers or timelines reach set on the object at path (relative to
        the Animator)."""
        return {s for g in _closure(guids, refs) for s in curves.get(g, {}).get(path, ())}

    excluded, why = set(), defaultdict(set)
    for g, v in info.items():
        for t in v.get('tex', ()):
            excluded.add(t)
            why[t].add('texture referenced')
        if path_of[g].suffix == '.asset':
            for s in v.get('spr', ()):
                excluded.add(s)
                why[s].add('sprite in a data asset')
    unsafe_shaders = defaultdict(int)
    for g, v in info.items():
        if 'renderers' not in v:
            continue
        father = {int(k): f for k, f in v['father'].items()}
        ctrl = {int(k): c for k, c in v['ctrl'].items()}
        go_spr = {int(k): s for k, s in v['go_spr'].items()}
        names = {int(k): n for k, n in v['names'].items()}
        set_by = defaultdict(set)  # GameObject -> sprites of the scripts that point at it
        for targets, sprites in v['monos']:
            for t in targets:
                set_by[t].update(sprites)
        links = defaultdict(set)
        for a, b, script in v['links']:
            if script in copiers:
                links[a].add(b)

        def chain(go):
            out = [go]
            while father.get(out[-1], 0):
                out.append(father[out[-1]])
            return out

        def taint_of(go, follow_links=True):
            """Sprites that may be drawn by the renderer on go: its own components' references, those of the scripts
            that point at it, the clips that set its sprite through an Animator on it or above it (controllers and bound
            timelines), and what the renderers the scripts on it and above it point at may draw."""
            up = chain(go)
            out = set(go_spr.get(go, ())) | set_by.get(go, set())
            for i, a in enumerate(up):
                path = '/'.join(names.get(x, '') for x in reversed(up[:i]))
                if a in ctrl:
                    out |= clip_sprites(ctrl[a], path)
                for playable, bound in v['directors']:
                    if a in bound:
                        out |= clip_sprites({playable}, path)
                if follow_links:
                    for t in links.get(a, ()):
                        if t != go:
                            out |= taint_of(t, False)
            return out

        for go, mats in v['renderers']:
            if all(material_safe(f, m) for f, m in mats):
                continue
            for f, m in mats:
                if not material_safe(f, m):
                    s = info.get(m, {}).get('shader')
                    n = shader_names.get(s[1], s[1]) if s and s[1] != BUILTIN else f'builtin {s[0] if s else f}'
                    if n.startswith(ALLIN1):
                        n += ' ' + ' '.join(sorted(set(keywords.get(info[m].get('name'), ['?'])) - ALLIN1_SAFE))
                    unsafe_shaders[n] += 1
            for s in taint_of(go):
                excluded.add(s)
                why[s].add('drawn with ' + ', '.join(sorted({str(m) for f, m in mats})))
    marks = {}
    for source, g in guid_of.items():
        if source.suffix not in ('.png', '.jpg', '.tga') or g in excluded:
            continue
        if 'Resources' in source.parts:
            continue
        with open(assets / (source.as_posix() + '.meta'), encoding='utf-8', errors='replace') as f:
            meta = f.read()
        if (not re.search(r'^  textureType: 8$', meta, re.M) or not re.search(r'^  spriteMode: [12]$', meta, re.M)
                or re.search(r'^  isReadable: 1$', meta, re.M) or re.search(r'^    wrap[UV]: 0$', meta, re.M)):
            continue
        marks[g] = True
    if report is not None:
        report.update(excluded=excluded, why=why, unsafe_shaders=dict(unsafe_shaders), path_of=path_of)
    return marks


USER_DATA = re.compile(r'^  userData: ?(.*)$', re.M)


def repack_overlay(exported: Path, overlay: dict, platform: str, game: Path | None = None):
    """The mark in the importer metas of repack_marks' textures (PS Vita only)."""
    if platform != 'vita':
        return {}
    from asset_rules import current_text

    marks = repack_marks(exported, game=game)
    out = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.meta' or relative.with_suffix('').suffix not in ('.png', '.jpg', '.tga'):
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        g = re.search(r'^guid: ([0-9a-f]{32})', text, re.M)
        if not g or g[1] not in marks:
            continue
        found = USER_DATA.search(text)
        if not found or found[1].strip() not in ('', MARK):
            continue  # userData of its own: left alone
        out[path] = (text[: found.start()] + f'  userData: {MARK}' + text[found.end() :]).encode('utf-8')
    log(f'Repack: {len(out)} sprite textures marked for the builder to repack (repack_rules.py)')
    return out

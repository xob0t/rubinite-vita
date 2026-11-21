"""SpriteShape and 2D Animation on Unity 2018.2: stand-ins for their runtimes, and the skins they need.

Rubinite's scenes have 109 SpriteShapeControllers (the black masks around the hub's rooms, rooms' ground, Master's
red explosion warnings) and 12 SpriteSkins (QueenLevel's WhiteLine, a line on a chain of 89 bones). The game's
packages (com.unity.2d.spriteshape 10.x, com.unity.2d.animation) run on Jobs, Burst and Unity.Collections, which
2018.2 lacks, so the rewriter leaves them out (pipeline.ROOTS) and their places are taken by small assemblies of the
same names, compiled from standins/*.cs into the rewritten assemblies (compile_standins): the scenes name their
scripts by the assemblies' GUIDs (pipeline.assembly_overlay keeps the exported .meta files by name) and the classes'
names. standins/SpriteShape.cs hands each spline to 2018.2's own SpriteShape generator; standins/SpriteSkin.cs
deforms on the CPU into the SpriteRenderer's deformable buffer.

The builder writes sprites without their skin, and the export's skin weights are garbled (Unity 6 stores them in
another layout), so skin_overlay writes the game's own skin, read from its Sprite, into each SpriteSkin of the
scenes and prefabs (the stand-in's m_Skin* fields).
"""

import re
import shutil
import struct
from pathlib import Path

from asset_rules import current_text
from common import WORK, game_data, listing, log

HERE = Path(__file__).resolve().parent
# Assembly name -> (its stand-in's source, the UnityEngine modules it uses besides the core module).
STANDINS = {
    'Unity.2D.SpriteShape.Runtime': (HERE / 'standins' / 'SpriteShape.cs', ['SpriteShapeModule']),
    'Unity.2D.Animation.Runtime': (HERE / 'standins' / 'SpriteSkin.cs', []),
}


def compile_standins(out: Path, version: str, engine_library):
    """The stand-ins in out, the rewritten assemblies' folder: compiled with pipeline.engine_library (C# 5) into
    work/bin/standins, where they stay between runs (the rewriter empties out), and copied."""
    folder = WORK / 'bin' / 'standins'
    folder.mkdir(parents=True, exist_ok=True)
    for name, (source, modules) in STANDINS.items():
        dll = folder / f'{name}.dll'
        engine_library(version, dll, [source], modules)
        shutil.copy2(dll, out / dll.name)
    log('Stand-ins: ' + ', '.join(STANDINS))


def spriteshape_overlay(exported: Path, game: Path, overlay: dict):
    """The scenes with the corner fixes (corner_overlay) and the skins (skin_overlay)."""
    result = corner_overlay(exported, overlay)
    result.update(skin_overlay(exported, game, {**overlay, **result}))
    return result


# Control points whose corner 2018.2's generator mishandles, as (scene, SpriteShapeController's fileID, point index,
# its x as the scene has it). Each starts a short segment between two corners, and the generator leaves that
# segment's edge quad half written: two of its vertices stay at the shape's origin, and a thin black spike crosses
# the room (MirrorRoom's mask from its left wall, the hub's Sanctuary mask from its right wall). Many segments as
# short come out right; these two were found by generating all 109 shapes with the stand-in in the 2018.2 editor
# (docs/status.md). Without the corner (as if set to Disable) both segments come out whole; the corner sprite is
# the edge's colour, so nothing else changes.
CORNER_FIXES = [
    ('Assets/2_Scenes/NamelessChurch/MirrorRoom/MirrorRoom.unity', 47127, 1, '-9.810272'),
    ('Assets/2_Scenes/NamelessChurch/NamelessChurch.unity', 51973, 16, '12.435155'),
]
CONTROL_POINT = re.compile(r'^    - position: \{x: ([^,]+),[^\n]*\n(?:      [^\n]*\n)*', re.MULTILINE)


def corner_overlay(exported: Path, overlay: dict):
    """The scenes with CORNER_FIXES' corners disabled."""
    result, fixed = {}, 0
    for scene, file_id, index, x in CORNER_FIXES:
        path = Path(scene)
        text = result[path].decode('utf-8') if path in result else current_text(exported, overlay, path)
        document = re.search(rf'^--- !u!114 &{file_id}\n(?:(?!--- ).*\n?)*', text, re.MULTILINE)
        points = list(CONTROL_POINT.finditer(document[0])) if document else []
        if index >= len(points) or points[index][1] != x:
            log(f'  corner fix not applied, the point is not in {scene} &{file_id} (control point {index} at x {x})')
            continue
        point = points[index]
        new = re.sub(r'^      corner: 1$', '      corner: 0', point[0], flags=re.MULTILINE)
        new = re.sub(r'^      m_CornerMode: 1$', '      m_CornerMode: 0', new, flags=re.MULTILINE)
        start = document.start() + point.start()
        text = text[:start] + new + text[start + len(point[0]) :]
        result[path] = text.encode('utf-8')
        fixed += 1
    log(f"SpriteShapes: {fixed} of {len(CORNER_FIXES)} corners 2018.2's generator mishandles disabled")
    return result


SKIN_SCRIPT = re.compile(
    r'^  m_Script: \{fileID: -972417856, guid: f68e4d9210748575b7313c5ba1460876, type: 3\}$', re.MULTILINE
)
DOCUMENT = re.compile(r'^--- !u!(\d+) &(-?\d+)[^\n]*\n(?:(?!--- ).*\n?)*', re.MULTILINE)
GAME_OBJECT = re.compile(r'^  m_GameObject: \{fileID: (-?\d+)\}', re.MULTILINE)
SPRITE = re.compile(r'^  m_Sprite: \{fileID: (-?\d+), guid: (\w+), type: 3\}', re.MULTILINE)
SKIN_FIELDS = ('m_SkinBindPoses', 'm_SkinVertices', 'm_SkinBones', 'm_SkinWeights')


def skin_overlay(exported: Path, game: Path, overlay: dict):
    """The scenes and prefabs with the game's skin in each SpriteSkin (see the module's docstring)."""
    files = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix not in ('.unity', '.prefab'):
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        if SKIN_SCRIPT.search(text):
            files[path] = text
    if not files:
        log('Skins: no SpriteSkin')
        return {}
    textures = texture_metas(exported)
    skins, result, written, missing = {}, {}, 0, []
    for path, text in files.items():
        documents = {m[2]: m for m in DOCUMENT.finditer(text)}
        sprite_of = {}  # GameObject -> its SpriteRenderer's sprite reference
        for m in documents.values():
            if m[1] == '212':
                go, sprite = GAME_OBJECT.search(m[0]), SPRITE.search(m[0])
                if go and sprite:
                    sprite_of[go[1]] = (sprite[1], sprite[2])

        def add_skin(m, path=path, sprite_of=sprite_of):
            nonlocal written
            body = m[0]
            if m[1] != '114' or not SKIN_SCRIPT.search(body) or SKIN_FIELDS[0] in body:
                return body
            go = GAME_OBJECT.search(body)
            reference = sprite_of.get(go[1]) if go else None
            if reference is None:
                missing.append(f'{path.name} &{m[2]}: no SpriteRenderer')
                return body
            key = sprite_key(exported, overlay, textures, *reference)
            if key not in skins:
                skins[key] = game_skin(game, *key) if key else None
            skin = skins[key]
            if skin is None:
                missing.append(f'{path.name} &{m[2]}: no skin for {key or reference}')
                return body
            written += 1
            lines = ''.join(
                f'  {name}: [{", ".join(values)}]\n' for name, values in zip(SKIN_FIELDS, skin, strict=True)
            )
            return body.rstrip('\n') + '\n' + lines

        new = DOCUMENT.sub(add_skin, text)
        if new != text:
            result[path] = new.encode('utf-8')
    found = ', '.join(
        f'{texture}/{sprite} ({len(skin[0]) // 16} bones, {len(skin[1]) // 2} vertices)'
        for (texture, sprite), skin in ((k, v) for k, v in skins.items() if k and v)
    )
    log(f"Skins: {written} SpriteSkins given their sprite's skin in {len(result)} files: {found or 'none'}")
    for problem in missing:
        log(f'  skin left out, drawn undeformed: {problem}')
    return result


def texture_metas(exported: Path):
    """{guid: the .meta's path in the project} of the exported textures."""
    out = {}
    folder = exported / 'Assets' / 'Texture2D'
    for meta in folder.glob('*.meta'):
        with meta.open('rb') as f:
            head = f.read(200)
        m = re.search(rb'\nguid: (\w+)', head)
        if m:
            out[m[1].decode()] = Path('Assets') / 'Texture2D' / meta.name
    return out


def sprite_key(exported, overlay, textures, file_id, guid):
    """(texture name, sprite name) of a sprite reference, or None. The names come from the texture's importer
    settings as the rules before left them (sprite_rules renumbers a sheet's sprites)."""
    meta = textures.get(guid)
    if meta is None:
        return None
    texture = meta.name.removesuffix('.meta').rsplit('.', 1)[0]
    text = current_text(exported, overlay, meta)
    m = re.search(rf'^    {file_id}: (.+)$', text, re.MULTILINE)
    if m:
        return texture, m[1].strip()
    return (texture, texture) if file_id == '21300000' else None


# VertexAttributeFormat (Unity 2019 and later) -> struct code.
FORMATS = {0: 'f', 1: 'e', 2: 'B', 3: 'b', 4: 'H', 5: 'h', 6: 'B', 7: 'b', 8: 'H', 9: 'h', 10: 'I', 11: 'i'}
NORMALIZED = {2: 255.0, 3: 127.0, 4: 65535.0, 5: 32767.0}
POSITION, BLEND_WEIGHT, BLEND_INDICES = 0, 12, 13


def game_skin(game: Path, texture: str, name: str):
    """The skin of the game's sprite `name` of texture `texture`, as the stand-in's fields (lists of numbers as
    text): bind poses (16 per bone, row by row), vertices (x, y in units from the pivot), 4 bone indices and 4
    weights per vertex. None when the game has no such sprite or it has no skin."""
    import UnityPy

    data = game_data(game)
    files = sorted(data.glob('sharedassets*.assets'), key=lambda p: int(p.stem.removeprefix('sharedassets')))
    for path in [*files, data / 'resources.assets']:
        env = UnityPy.load(str(path))
        for obj in env.objects:
            if obj.type.name != 'Sprite' or obj.peek_name() != name:
                continue
            sprite = obj.read()
            rd = sprite.m_RD
            if not rd.texture or rd.texture.deref().peek_name() != texture:
                continue
            return skin_fields(rd)
    return None


def skin_fields(rd):
    vertex_data = rd.m_VertexData
    count, channels, raw = vertex_data.m_VertexCount, vertex_data.m_Channels, bytes(vertex_data.m_DataSize)
    if len(rd.m_Bindpose) == 0 or len(channels) <= BLEND_INDICES or not channels[BLEND_INDICES].dimension & 15:
        return None
    # Each stream's vertices are its channels' values one after another; a stream starts 16-byte aligned.
    sizes = {}
    for c in channels:
        if c.dimension & 15:
            end = c.offset + struct.calcsize('<' + FORMATS[c.format]) * (c.dimension & 15)
            sizes[c.stream] = max(sizes.get(c.stream, 0), end)
    starts, offset = {}, 0
    for stream in sorted(sizes):
        starts[stream] = offset
        offset = (offset + sizes[stream] * count + 15) // 16 * 16

    def values(index):
        c = channels[index]
        n, code = c.dimension & 15, FORMATS[c.format]
        out = []
        for v in range(count):
            items = struct.unpack_from(f'<{n}{code}', raw, starts[c.stream] + v * sizes[c.stream] + c.offset)
            out.append(
                [x / NORMALIZED[c.format] for x in items]
                if index == BLEND_WEIGHT and c.format in NORMALIZED
                else list(items)
            )
        return out

    def padded(rows, fill):
        return [(row + [fill] * 4)[:4] for row in rows]

    positions = values(POSITION)
    weights = padded(values(BLEND_WEIGHT), 0.0) if channels[BLEND_WEIGHT].dimension & 15 else [[1.0, 0, 0, 0]] * count
    indices = padded(values(BLEND_INDICES), 0)

    def number(x):
        return f'{float(x):.9g}'

    bind = [number(getattr(m, f'e{r}{c}')) for m in rd.m_Bindpose for r in range(4) for c in range(4)]
    return (
        bind,
        [number(x) for p in positions for x in p[:2]],
        [str(int(i)) for row in indices for i in row],
        [number(w) for row in weights for w in row],
    )

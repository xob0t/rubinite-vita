"""The textures whose sprites UGUI draws (rubinite-critical, 2026-11-21): UI Images and their subclasses in scenes,
prefabs and assets (a block with m_Sprite and m_FillCenter), and animation clips that set an Image's sprite (a PPtr
curve on m_Sprite of classID 114).

Why it matters: UGUI lays a sprite out from its rect, border and textureRect together (Sprites.DataUtility's outer
and inner UVs and padding, native). Unity's importer, when it stores a texture smaller than its image, writes all of
them in the stored texture's pixels with a pixels-per-unit scaled the same. textures.sprite kept rect and border in
the image's own pixels and only textureRect in the stored texture's: right for a SpriteRenderer (it draws the
sprite's mesh), wrong for UGUI, which then pads a Simple image by the difference (drawn too small or too big) and
cuts sliced and tiled images at the wrong places (the pause and settings panels drew other parts of the atlas).
A non-uniform scale (the stretch to powers of two) can't be written that way at all, so textures.py stores these
textures at one scale for both axes (uniform_scale) and their sprites as Unity does.

    guids()   # frozenset of texture guids (the scan is cached in work/builder/ui_sprites.json)
"""

import hashlib
import json
import os
import re
from functools import cache

from paths import PROJECT, WORK

CACHE = WORK / 'ui_sprites.json'
VERSION = 2
SPRITE_REF = re.compile(r'm_Sprite: \{fileID: -?\d+, guid: ([0-9a-f]{32})')
PPTR_CURVE = re.compile(r'\n  - curve:\n((?:    - time: .*\n      value: .*\n)*)    attribute: m_Sprite\n    path: .*\n    classID: 114\n')
CURVE_REF = re.compile(r'value: \{fileID: -?\d+, guid: ([0-9a-f]{32})')


def _files():
    assets = PROJECT / 'Assets'
    for root, _, files in os.walk(assets):
        for f in files:
            if f.endswith(('.unity', '.prefab', '.asset', '.anim')):
                yield os.path.join(root, f)


def _fingerprint(paths):
    digest = hashlib.sha256()
    for p in paths:
        st = os.stat(p)
        digest.update(repr((p, st.st_size, st.st_mtime_ns)).encode())
    return [VERSION, str(PROJECT), digest.hexdigest()]


@cache
def guids():
    paths = sorted(_files())
    fp = _fingerprint(paths)
    try:
        saved = json.loads(CACHE.read_text())
        if saved['fingerprint'] == fp:
            return frozenset(saved['guids'])
    except (OSError, ValueError, KeyError):
        pass
    found = set()
    for p in paths:
        with open(p, encoding='utf-8', errors='replace') as fh:
            text = fh.read()
        if p.endswith('.anim'):
            if 'classID: 114' in text:
                for m in PPTR_CURVE.finditer(text):
                    found.update(CURVE_REF.findall(m.group(1)))
            continue
        if 'm_FillCenter:' not in text:
            continue
        for block in text.split('\n--- '):
            if 'm_FillCenter:' in block:
                found.update(SPRITE_REF.findall(block))
    CACHE.parent.mkdir(parents=True, exist_ok=True)
    CACHE.write_text(json.dumps({'fingerprint': fp, 'guids': sorted(found)}))
    return frozenset(found)

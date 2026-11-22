"""Main memory (LPDDR) rules for the PS Vita (docs/performance.md, Main memory; mainmem).

readable_overlay: a readable texture keeps a copy of its pixels in main memory next to the GPU's. Rubinite reads
pixels on the CPU only for a ParticleSystem shape's texture: the shape modules' own m_Texture, and what Combustion_Debuff
(its userSR) and ShapeTextureFollowSprite (the shape's spriteRenderer) assign at run time, a SpriteRenderer's sprite
texture if it is readable (RubCompat's get_isReadable shim; else null, which the shape takes as "no texture"). Such a
renderer can show any sprite of the clips of the Animators on it and above it: all of their controllers' clips count
(more than it can show, so nothing it reads loses its copy). Mirror, GlitchDigitalStripe and BugReporter read render
textures and screenshots, not imported textures. Every other texture the game marked readable (58 of 156; 2.3-3.8 MB
in each fight and the hub) is made non-readable on the PS Vita. work/mainmem/readers.py is the same analysis on the
assembled project, with what each texture's readers are.
"""

import os
import re
from pathlib import Path

from asset_rules import current_bytes, current_text
from common import log

COMBUSTION = 'Combustion_Debuff'
FOLLOW = 'ShapeTextureFollowSprite'
IMAGES = ('.png', '.jpg', '.tga', '.psd')
DOC = re.compile(rb'\n--- !u!(\d+) &(-?\d+)( stripped)?')
GUID = re.compile(rb'guid: ([0-9a-f]{32})')
META_GUID = re.compile(r'^guid: ([0-9a-f]{32})', re.M)
SHAPE_TEX = re.compile(rb'ShapeModule:.*?\n    m_Texture: \{fileID: -?\d+(?:, guid: ([0-9a-f]{32}))?', re.S)
SHAPE_SR = re.compile(rb'ShapeModule:.*?\n    m_SpriteRenderer: \{fileID: (-?\d+)\}', re.S)
READABLE = re.compile(r'^  isReadable: 1$', re.M)


def _field(doc, name):
    m = re.search(rb'\n  ' + name + rb': \{fileID: (-?\d+)(?:, guid: ([0-9a-f]{32}))?', doc)
    if not m:
        return None, None
    return m.group(1), m.group(2).decode() if m.group(2) else None


class _Project:
    def __init__(self, exported: Path, overlay: dict):
        self.exported, self.overlay = exported, overlay
        self.assets = exported / 'Assets'
        self.by_guid = {}  # guid -> path under assets
        for folder, _, files in os.walk(self.assets):
            for name in files:
                if not name.endswith('.meta'):
                    continue
                meta = Path(folder) / name
                with open(meta, encoding='utf-8', errors='replace') as f:
                    m = META_GUID.search(f.read(400))
                if m:
                    self.by_guid[m.group(1)] = meta.with_suffix('')
        self.docs_cache, self.refs_cache = {}, {}

    def read(self, path):
        return current_bytes(self.exported, self.overlay, path.relative_to(self.exported))

    def refs(self, guid):
        if guid not in self.refs_cache:
            path = self.by_guid.get(guid)
            refs = GUID.findall(self.read(path)) if path is not None and path.is_file() else []
            self.refs_cache[guid] = {g.decode() for g in refs} - {guid}
        return self.refs_cache[guid]

    def docs(self, path: Path, raw=None):
        if path not in self.docs_cache:
            b = self.read(path) if raw is None else raw
            marks = list(DOC.finditer(b))
            self.docs_cache[path] = {
                m.group(2): (int(m.group(1)), bool(m.group(3)), b[m.end(): marks[i + 1].start() if i + 1 < len(marks) else len(b)])
                for i, m in enumerate(marks)
            }
        return self.docs_cache[path]

    def clip_textures(self, guid, seen):
        """The images a controller, override controller or clip references, through its clips."""
        path = self.by_guid.get(guid)
        if guid in seen or path is None or path.suffix not in ('.controller', '.overrideController', '.anim'):
            return set()
        seen.add(guid)
        out = set()
        for r in self.refs(guid):
            p = self.by_guid.get(r)
            if p is not None and p.suffix.lower() in IMAGES:
                out.add(r)
            elif p is not None:
                out |= self.clip_textures(r, seen)
        return out

    def resolve(self, path, fid, depth=0):
        docs = self.docs(path)
        if fid not in docs or depth > 4:
            return None
        cls, stripped, doc = docs[fid]
        if not stripped:
            return path, fid
        src, guid = _field(doc, rb'm_CorrespondingSourceObject')
        if src is None:
            src, guid = _field(doc, rb'm_PrefabParentObject')
        target = self.by_guid.get(guid)
        return self.resolve(target, src, depth + 1) if target is not None else None

    def animator_textures(self, path, go):
        docs, out, seen = self.docs(path), set(), set()
        for _ in range(30):
            entry = docs.get(go)
            if not entry:
                break
            transform = None
            for c in re.findall(rb'component: \{fileID: (-?\d+)\}', entry[2]):
                comp = docs.get(c)
                if comp and comp[0] == 95:
                    _, controller = _field(comp[2], rb'm_Controller')
                    if controller:
                        out |= self.clip_textures(controller, seen)
                if comp and comp[0] in (4, 224):
                    transform = comp
            if transform is None:
                break
            father, _ = _field(transform[2], rb'm_Father')
            if not father or father == b'0' or father not in docs:
                break
            go, _ = _field(docs[father][2], rb'm_GameObject')
        return out

    def renderer_textures(self, path, fid):
        hit = self.resolve(path, fid)
        if hit is None:
            return None
        p, f = hit
        _, _, doc = self.docs(p)[f]
        out = {g.decode() for g in GUID.findall(doc) if (self.by_guid.get(g.decode()) or Path('x')).suffix.lower() in IMAGES}
        go, _ = _field(doc, rb'm_GameObject')
        return out | (self.animator_textures(p, go) if go else set())


def read_textures(exported: Path, overlay: dict | None = None):
    """(guids of the images the game can read the pixels of, number of users found, unresolved users)."""
    import asset_rules
    from common import build_switches

    dynamic_shapes = build_switches('vita', ('project',))['RUB_SHAPE_TEXTURES'] == 'on'
    project = _Project(exported, overlay if overlay is not None else {})
    marks = {name: f'fileID: {asset_rules.script_file_id("", name)},'.encode() for name in (COMBUSTION, FOLLOW)}
    needed, users, unresolved = set(), 0, []
    for guid, path in project.by_guid.items():
        if path.suffix not in ('.unity', '.prefab') or not path.is_file():
            continue
        raw = project.read(path)
        if not any(m in raw for m in marks.values()) and b'm_Texture: {fileID: 2800000' not in raw:
            continue
        docs = project.docs(path, raw)
        for cls, stripped, doc in list(docs.values()):
            if cls == 198:
                m = SHAPE_TEX.search(doc)
                if m and m.group(1):
                    needed.add(m.group(1).decode())
                continue
            if cls != 114:
                continue
            found = None
            if marks[COMBUSTION] in doc:
                sr, _ = _field(doc, rb'userSR')
                found = project.renderer_textures(path, sr) if sr and sr != b'0' else set()
            elif marks[FOLLOW] in doc:
                go, _ = _field(doc, rb'm_GameObject')
                found = set()
                for cls2, _, doc2 in docs.values():
                    m = SHAPE_SR.search(doc2) if cls2 == 198 and b'm_GameObject: {fileID: ' + go + b'}' in doc2 else None
                    if m and m.group(1) != b'0':
                        found = project.renderer_textures(path, m.group(1))
            else:
                continue
            users += 1
            # rubinite-critical: with RUB_SHAPE_TEXTURES=off (the PS Vita's default) the run-time shape readers get no
            # readable texture (their code then gives the shape none): sampling DXT texels per particle cost 440 ms a frame.
            if not dynamic_shapes:
                continue
            if found is None:
                unresolved.append(str(path.relative_to(exported)))
            else:
                needed |= found
    return needed, users, unresolved, project


def readable_overlay(exported: Path, overlay: dict, platform: str):
    """On the PS Vita, the textures' metas with isReadable 0 where nothing reads their pixels (see the module's text)."""
    if platform != 'vita':
        return {}
    needed, users, unresolved, project = read_textures(exported, overlay)
    if unresolved:
        # A reader whose renderer can't be followed: keep every texture readable rather than guess.
        log(f'Readable textures: {len(unresolved)} readers not followed ({", ".join(sorted(set(unresolved))[:5])}): all kept readable')
        return {}
    result, kept, dropped = {}, 0, 0
    for guid, path in project.by_guid.items():
        if path.suffix.lower() not in IMAGES:
            continue
        relative = Path('Assets') / path.relative_to(project.assets)
        meta = relative.with_name(relative.name + '.meta')
        text = current_text(exported, overlay, meta).replace('\r\n', '\n')
        if not READABLE.search(text):
            continue
        if guid in needed:
            kept += 1
            continue
        result[meta] = READABLE.sub('  isReadable: 0', text).encode('utf-8')
        dropped += 1
    log(f'Readable textures: {dropped} made non-readable (nothing reads them), {kept} kept for {users} particle readers')
    return result

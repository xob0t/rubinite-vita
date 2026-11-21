"""Scene objects the PS Vita never shows, taken out of the scenes (docs/performance.md, Main memory; mainmem).

Every object of a scene costs main memory from its load to its unload, active or not: the GameObject, its Transform,
each component's native object, each behaviour's managed object and GC handle, and a ParticleSystem's modules and
curves. PlagueRootLevel has 115,944 objects and ran out of main memory while loading; 110,000 of them sit under
inactive GameObjects. A subtree under an inactive GameObject R is taken out when nothing can ever activate R or read
anything in it:

- no object outside the subtree references R or anything in it (a script field, a UnityEvent's target, a timeline's
  binding, a particle system's sub-emitter or collider, a Cinemachine target, ...; R's parent's m_Children entry
  aside);
- no Animator above R (or on R's ancestors' path) has a clip that binds into the subtree: its controller's clips, an
  override controller's, and every clip of the timelines whose director binds it (by path, every same-named
  child counts);
- no behaviour that walks the hierarchy (WALKERS: classes whose code calls Transform.GetChild/Find, enumerates a
  Transform, GetComponent(s)InChildren, or searches the scene) sits on R's ancestors, or references them;
- the scene has no prefab instances (none of Rubinite's has; such a scene is left alone).

Engine components don't activate anything, and the game's scene-wide searches (PlagueRootDistortionScale,
PlagueRootCausticDisable, PlagueRootPostProcessSwitch, GrabPassSharer, I2's Localize scan) only change or collect
what they find. A taken-out subtree's documents go, with R's entry in its parent's m_Children.

PS Vita only; RUB_SCENE_CUTS=off (project switch) keeps the scenes whole. `uv run python -I
tools/downgrade/scene_rules.py <scene.unity>...` reports what would go without writing anything.
"""

import os
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

DOC_HEAD = re.compile(r'^--- !u!(\d+) &(-?\d+)([^\n]*)$', re.M)
LOCAL_REF = re.compile(r'\{fileID: (-?\d+)\}')
GUID_REF = re.compile(r'guid: ([0-9a-f]{32})')
SCRIPT = re.compile(r'^  m_Script: \{fileID: (-?\d+), guid: ([0-9a-f]{32})', re.M)
OWNER = re.compile(r'^  m_GameObject: \{fileID: (-?\d+)\}', re.M)
FATHER = re.compile(r'^  m_Father: \{fileID: (-?\d+)\}', re.M)
CHILDREN = re.compile(r'^  m_Children:\n((?:  - \{fileID: -?\d+\}\n)*)', re.M)
COMPONENTS = re.compile(r'^  - component: \{fileID: (-?\d+)\}', re.M)
NAME = re.compile(r'^  m_Name: (.*)$', re.M)
ACTIVE = re.compile(r'^  m_IsActive: (\d)', re.M)
ACTIVE_PATH = re.compile(r'^ +attribute: m_IsActive\n +path: (.*)$', re.M)
SCENE_BINDINGS = re.compile(r'^  m_SceneBindings:\n((?:  - key:.*\n    value: .*\n)*)', re.M)
TRANSFORMS = (4, 224)
GAME_OBJECT, ANIMATOR, ANIMATION, DIRECTOR, MONO = 1, 95, 111, 320, 114

# Behaviours whose code can reach INACTIVE objects through the hierarchy (work/mainmem/walkers.py lists the calls in
# the game's decompiled assemblies: Transform.GetChild/Find, a foreach over a Transform, GetComponent(s)InChildren
# with includeInactive, scene-wide searches that include inactive objects). GetComponent(s)InChildren without
# includeInactive skips them, so those classes aren't here.
# SELF_WALKERS walk below their own GameObject: one on R or R's ancestors keeps R.
SELF_WALKERS = frozenset('''
CanvasIdleDisabler ChainBones CinemachineBlendListCamera CinemachineClearShot CinemachineFreeLook
CinemachineMixingCamera CinemachinePostProcessing CinemachineStateDrivenCamera DialogueBox HurtFxGrabApplier
LocalizeTarget_UnityStandard_Child LocalizeTarget_UnityStandard_Prefab NestlingProjectile ProjectileMover
ReboundSurroundBall SettingPaperBase SkipRenderersCoveredByOverlayCamera SpriteGroupAlphaController
SwitchUiHardLightNoGrab ObjectPooler
'''.split())
# REF_WALKERS also walk below the objects they reference: one on R's ancestors, or referencing R or one of them,
# keeps R. DummyPlayer and TutorialSystem stand for behaviour-tree nodes, which aren't scene objects:
# GiveItemToDummyPlayer finds a child of a DummyPlayer's animator by name, TutorialFocus activates children of the
# TutorialSystem's steps by index.
REF_WALKERS = frozenset('''
Combustion_Debuff Poison_Debuff FocusItem PlagueRootMaskCameraThrottle FireBakedNoiseRenderers SwitchGrabShareIgnoreZ
TitleMenu UIParticle CinemachineVirtualCamera CinemachineStoryboard HighSpeedTrigger SliceScreenCore
All1CreateUnifiedOutline AllIn1Shader DummyPlayer TutorialSystem
'''.split())
# Behaviours that number themselves by their place among their siblings (TalismanFrame: GetSiblingIndex): R stays
# if one of its siblings has one, so the numbers don't shift.
SIBLING_INDEX = frozenset({'TalismanFrame'})
# Not walkers, though walkers.py lists them: they only change or collect what they find, and never activate it or
# need it (scene-wide: PlagueRootCausticDisable, PlagueRootDistortionScale, PlagueRootPostProcessSwitch,
# GrabPassSharer, PPv2's RuntimeUtilities, FMOD's RuntimeManager, I2's LocalizationManager and I2Utils, UIParticle's
# Misc and ComponentExtensions; ToJ's Mask masks its parent's renderers; TMP_DefaultControls and TMP_Dropdown build
# UI at run time), or the call isn't a hierarchy walk (PlayerCore, JudgeNode, Attack4: foreach over lists).


def unquote(value: str) -> str:
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] == "'":
        return value[1:-1].replace("''", "'")
    if len(value) >= 2 and value[0] == value[-1] == '"':
        return value[1:-1].encode('utf-8').decode('unicode_escape', errors='replace')
    return value


class Scene:
    """A scene's objects: documents by fileID, the hierarchy, each object's owner GameObject and its references."""

    def __init__(self, text: str):
        self.text = text
        heads = list(DOC_HEAD.finditer(text))
        self.span, self.cls, self.extra = {}, {}, {}
        for i, m in enumerate(heads):
            fid = int(m[2])
            self.span[fid] = (m.start(), heads[i + 1].start() if i + 1 < len(heads) else len(text))
            self.cls[fid] = int(m[1])
            self.extra[fid] = m[3]
        self.prefab_parts = any('stripped' in e for e in self.extra.values()) or 1001 in self.cls.values()
        self.owner, self.father, self.children, self.transform_of, self.go_of = {}, {}, {}, {}, {}
        self.name, self.active, self.components, self.script = {}, {}, defaultdict(list), {}
        self.refs = {}  # fid -> local fileIDs it references (not the hierarchy's own fields)
        for fid, cls in self.cls.items():
            doc = self.doc(fid)
            if cls == GAME_OBJECT:
                self.owner[fid] = fid
                m = NAME.search(doc)
                self.name[fid] = unquote(m[1]) if m else ''
                m = ACTIVE.search(doc)
                self.active[fid] = not m or m[1] == '1'
                self.refs[fid] = ()
                continue
            m = OWNER.search(doc)
            go = int(m[1]) if m else 0
            self.owner[fid] = go
            self.components[go].append(fid)
            if cls in TRANSFORMS:
                self.transform_of[go] = fid
                self.go_of[fid] = go
                m = FATHER.search(doc)
                self.father[fid] = int(m[1]) if m else 0
                m = CHILDREN.search(doc)
                self.children[fid] = [int(x) for x in LOCAL_REF.findall(m[1])] if m else []
                self.refs[fid] = ()
                continue
            if cls == MONO:
                m = SCRIPT.search(doc)
                if m:
                    self.script[fid] = (int(m[1]), m[2])
            body = OWNER.sub('', doc, count=1)
            self.refs[fid] = tuple({int(x) for x in LOCAL_REF.findall(body)} - {0, fid})
        self.incoming = defaultdict(set)  # target fid -> owner GameObjects of the objects referencing it
        for fid, targets in self.refs.items():
            for t in targets:
                if t in self.cls:
                    self.incoming[t].add(self.owner.get(fid, 0))

    def doc(self, fid):
        a, b = self.span[fid]
        return self.text[a:b]

    def parent_go(self, go):
        return self.go_of.get(self.father.get(self.transform_of.get(go), 0))

    def child_gos(self, go):
        return [self.go_of[t] for t in self.children.get(self.transform_of.get(go), ()) if t in self.go_of]

    def ancestors(self, go):
        """go's ancestors, nearest first (not go)."""
        out = []
        p = self.parent_go(go)
        while p is not None:
            out.append(p)
            p = self.parent_go(p)
        return out

    def subtree(self, go):
        out, stack = [], [go]
        while stack:
            g = stack.pop()
            out.append(g)
            stack.extend(self.child_gos(g))
        return out

    def objects_of(self, gos):
        """fileIDs of the GameObjects and all their components."""
        out = []
        for g in gos:
            out.append(g)
            out.extend(self.components.get(g, ()))
        return out

    def path(self, go, depth=6):
        names = []
        while go is not None and depth:
            names.append(self.name.get(go, '?'))
            go = self.parent_go(go)
            depth -= 1
        return '/'.join(reversed(names))


class Assets:
    """The project's assets by GUID (paths relative to the export), read as the rules before left them."""

    def __init__(self, exported: Path, overlay: dict):
        self.exported, self.overlay = exported, overlay
        self.by_guid = {}
        assets = exported / 'Assets'
        for folder, _, files in os.walk(assets):
            for name in files:
                if name.endswith('.meta'):
                    with open(os.path.join(folder, name), encoding='utf-8', errors='replace') as f:
                        m = re.search(r'^guid: ([0-9a-f]{32})', f.read(300), re.M)
                    if m:
                        self.by_guid[m[1]] = (Path(folder) / name[:-5]).relative_to(exported)
        self.paths_cache = {}

    def text(self, guid):
        rel = self.by_guid.get(guid)
        if rel is None:
            return None
        content = self.overlay.get(rel)
        try:
            data = (content.read_bytes() if isinstance(content, Path) else content) if content is not None \
                else (self.exported / rel).read_bytes()
        except OSError:
            return None
        return data.decode('utf-8', errors='replace')

    def clip_paths(self, guid, seen=None):
        """The paths of the m_IsActive bindings of the clips an asset reaches (a clip, controller, override
        controller, timeline)."""
        if guid in self.paths_cache:
            return self.paths_cache[guid]
        seen = set() if seen is None else seen
        if guid in seen:
            return set()
        seen.add(guid)
        rel = self.by_guid.get(guid)
        out = set()
        if rel is not None and rel.suffix in ('.anim', '.controller', '.overrideController', '.playable', '.asset'):
            text = self.text(guid) or ''
            out |= {unquote(p) for p in ACTIVE_PATH.findall(text)}
            if rel.suffix != '.anim':
                for g in set(GUID_REF.findall(text)) - {guid}:
                    sub = self.by_guid.get(g)
                    if sub is not None and sub.suffix in ('.anim', '.controller', '.overrideController', '.playable'):
                        out |= self.clip_paths(g, seen)
        self.paths_cache[guid] = out
        return out


def animated_nodes(scene: Scene, assets: Assets):
    """GameObject -> the Animators' GameObjects whose clips set its m_IsActive (by path from the Animator)."""
    clip_paths = defaultdict(set)  # animator GO -> paths
    for fid, cls in scene.cls.items():
        if cls in (ANIMATOR, ANIMATION):
            for g in GUID_REF.findall(scene.doc(fid)):
                clip_paths[scene.owner[fid]] |= assets.clip_paths(g)
    for fid, cls in scene.cls.items():
        if cls != DIRECTOR:
            continue
        doc = scene.doc(fid)
        paths = set()
        for g in GUID_REF.findall(doc):
            paths |= assets.clip_paths(g)
        m = SCENE_BINDINGS.search(doc)
        for target in (LOCAL_REF.findall(m[1]) if m else ()):
            target = int(target)
            if target in scene.cls:
                clip_paths[scene.owner[target]] |= paths
    hit = defaultdict(set)
    for anim_go, paths in clip_paths.items():
        for path in paths:
            nodes = [anim_go]
            for part in path.split('/') if path else ():
                nodes = [c for n in nodes for c in scene.child_gos(n) if scene.name.get(c) == part]
                if not nodes:
                    break
            for n in nodes:
                if n != anim_go:
                    hit[n].add(anim_go)
    return hit


def walk_roots(scene: Scene, names: dict):
    """GameObject -> walker behaviours (fileIDs) that can reach below it: on it, or referencing it."""
    roots = defaultdict(set)
    for fid, (script_id, _) in scene.script.items():
        name = names.get(script_id)
        if name in SELF_WALKERS or name in REF_WALKERS:
            roots[scene.owner[fid]].add(fid)
        if name in REF_WALKERS:
            for t in scene.refs[fid]:
                if t in scene.owner:
                    roots[scene.owner[t]].add(fid)
    return roots


def removable(scene: Scene, names: dict, assets: Assets, blockers=None):
    """The tops of the inactive subtrees nothing can activate or read, and why the others stay (Counter)."""
    animated = animated_nodes(scene, assets)
    walkers = walk_roots(scene, names)
    numbered = {scene.parent_go(scene.owner[f]) for f, (sid, _) in scene.script.items() if names.get(sid) in SIBLING_INDEX}
    kept = Counter()
    result = []

    def check(go):
        gos = scene.subtree(go)
        inside = set(gos)
        objs = set(scene.objects_of(gos))
        for a in animated.get(go, ()):  # a clip that sets R's m_IsActive
            return 'animated', a
        if scene.parent_go(go) in numbered:
            return 'sibling index', scene.parent_go(go)
        for g in [go] + scene.ancestors(go):
            for w in walkers.get(g, ()):
                if scene.owner.get(w) not in inside:
                    return 'walker', w
        for o in objs:
            for src in scene.incoming.get(o, ()):
                if src not in inside:
                    return 'referenced', src
        return None

    def visit(go):
        if not scene.active.get(go, True):
            why = check(go)
            if why is None:
                result.append(go)
                return
            kept[why[0]] += 1
            if blockers is not None:
                blockers.append((go, *why))
        for c in scene.child_gos(go):
            visit(c)

    roots = [scene.go_of[t] for t, f in scene.father.items() if f == 0 and t in scene.go_of]
    sys.setrecursionlimit(100000)
    for r in roots:
        visit(r)
    return result, kept


def cut(scene: Scene, tops):
    """The scene's text without the subtrees under tops, and per-class counts of what went."""
    drop = set()
    for go in tops:
        drop |= set(scene.objects_of(scene.subtree(go)))
    gone = Counter(scene.cls[f] for f in drop)
    child_entries = defaultdict(set)  # parent transform -> child transforms to drop from its m_Children
    for go in tops:
        t = scene.transform_of[go]
        if scene.father.get(t):
            child_entries[scene.father[t]].add(t)
    pieces, last = [], 0
    for fid in sorted(scene.span, key=lambda f: scene.span[f][0]):
        a, b = scene.span[fid]
        if fid in drop:
            pieces.append(scene.text[last:a])
            last = b
        elif fid in child_entries:
            pieces.append(scene.text[last:a])
            doc = scene.text[a:b]
            for t in child_entries[fid]:
                doc = doc.replace(f'\n  - {{fileID: {t}}}\n', '\n', 1)
            pieces.append(doc)
            last = b
    pieces.append(scene.text[last:])
    return ''.join(pieces), gone


CLASS_NAMES = {1: 'GameObject', 4: 'Transform', 224: 'RectTransform', 114: 'MonoBehaviour', 212: 'SpriteRenderer',
               222: 'CanvasRenderer', 223: 'Canvas', 198: 'ParticleSystem', 199: 'ParticleSystemRenderer',
               95: 'Animator', 58: 'CircleCollider2D', 61: 'BoxCollider2D', 60: 'PolygonCollider2D',
               50: 'Rigidbody2D', 82: 'AudioSource', 96: 'TrailRenderer', 120: 'LineRenderer', 331: 'SpriteMask'}


def script_names(game: Path) -> dict:
    """MonoScript fileID (the MD4 hash of its namespace and class) -> class name, from the game's MonoScripts."""
    import struct

    import UnityPy
    from Crypto.Hash import MD4

    from common import game_data

    names = {}
    env = UnityPy.load(str(game_data(game) / 'globalgamemanagers.assets'))
    for obj in env.objects:
        if obj.type.name == 'MonoScript':
            tree = obj.read_typetree()
            key = 's\0\0\0' + tree['m_Namespace'] + tree['m_ClassName']
            names[struct.unpack('<i', MD4.new(key.encode()).digest()[:4])[0]] = tree['m_ClassName']
    return names


def scene_overlay(exported: Path, game: Path, overlay: dict, platform: str):
    """On the PS Vita (RUB_SCENE_CUTS=on), the scenes without their inactive subtrees nothing can activate (removable)."""
    from asset_rules import current_bytes
    from common import build_switches, expect, listing, log

    if platform != 'vita' or build_switches('vita', ('project',))['RUB_SCENE_CUTS'] != 'on':
        return {}
    assets = Assets(exported, overlay)
    names = script_names(game)
    result, rows, total, gone_by_class = {}, [], 0, Counter()
    for relative, stat in sorted(listing(exported / 'Assets').items()):
        if stat is None or relative.suffix != '.unity':
            continue
        path = Path('Assets') / relative
        scene = Scene(current_bytes(exported, overlay, path).decode('utf-8'))
        if scene.prefab_parts:
            continue
        tops, _ = removable(scene, names, assets)
        if not tops:
            continue
        text, gone = cut(scene, tops)
        result[path] = text.encode('utf-8')
        n = sum(gone.values())
        total += n
        gone_by_class.update(gone)
        rows.append((n, f'{path.stem} {len(scene.cls)}-{n}'))
    log(f'Scene cuts: {total} objects in {len(rows)} scenes, in inactive subtrees nothing activates ('
        + ', '.join(f'{CLASS_NAMES.get(c, c)} {k}' for c, k in gone_by_class.most_common(8)) + '): '
        + ', '.join(r for _, r in sorted(rows, reverse=True)))
    expect(total, 150000, 'scene objects cut (scene_rules.py)')
    return result


def _script_names():
    sys.path.insert(0, str(HERE.parents[1] / 'tools' / 'assess'))
    import perf_survey

    return perf_survey.script_names()


def main(argv):
    from common import WORK

    sys.stdout.reconfigure(encoding='utf-8')

    project = WORK / 'rub-2018.2.19f1-vita'
    assets = Assets(project, {})
    names = _script_names()
    paths = sorted((project / 'Assets').rglob('*.unity')) if argv == ['--all'] else [Path(a) for a in argv]
    for path in paths:
        scene = Scene(path.read_text(encoding='utf-8'))
        if scene.prefab_parts:
            print(f'{path.name}: has prefab instances, left alone')
            continue
        tops, kept = removable(scene, names, assets)
        text, gone = cut(scene, tops)
        total = len(scene.cls)
        print(f'{path.name}: {total} objects, {sum(gone.values())} go ({len(tops)} subtrees), '
              f'{len(text) / 1e6:.1f} of {len(scene.text) / 1e6:.1f} MB; inactive kept: {dict(kept)}')
        print('  gone: ' + ', '.join(f'{CLASS_NAMES.get(c, c)} {n}' for c, n in gone.most_common(12)))
        biggest = sorted(tops, key=lambda g: -len(scene.subtree(g)))[:15]
        for g in biggest:
            print(f'    {len(scene.objects_of(scene.subtree(g))):6}  {scene.path(g)}')


if __name__ == '__main__':
    main(sys.argv[1:])

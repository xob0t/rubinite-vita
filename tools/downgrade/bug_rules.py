"""rubinite-bugs: project rules for the bugs the Vita3K playtests found (work/HANDOFF.md, 'bugs:' lines).

Root motion (all platforms; read by RubCompat.RootMotion, compat/Bugs.cs):
  The game moves its characters with the root curves of their clips: a clip animates the Animator's own transform
  (path "", m_HasGenericRootTransform), Unity 6 turns that into Animator.velocity, and AnimationMotionRebind.OnAnimatorMove
  hands it to Actor (the player's dash, every attack lunge, the bosses' charges). None of the game's 1019 Animators has
  an Avatar. Unity 2018.2 gives such an Animator no root motion at all: hasRootMotion is false, velocity and
  deltaPosition stay zero, OnAnimatorMove is never called, and the root curve isn't written to the transform either
  (Vita3K probe, 2026-11-21). So nothing moved: the dash left the player in place and the tutorial's training dummy
  never lunged into reach, so lesson 3 (perfect dodge) could not finish and a new game never reached the hub.
  This rule writes the root position curves of the export's clips to Assets/Resources/RubBugs/RootMotion.txt, one
  clip a line: name, start and stop time, then per key: time, value xyz, in slope xyz, out slope xyz (Unity's
  Hermite keys; the clips have no weighted keys). RubCompat evaluates them against the Animator's state.

Shaders the builder can't build (all platforms): [E] the magenta rectangles (MasterLevel, PlagueRoot, any fight):
  - UI_Distortion (LittleGirl_Hurt_FX's full-screen UI_Frame_Hurt Image, shown whenever the player is hurt) is on the
    built-in surface shader Particles/Standard Surface, which the builder compiles to no programs: Unity draws it with
    its error shader, magenta. It goes onto UI/Default: the hurt frame's sprite drawn plainly, without the distortion.
  - a2 (MasterLevel, Roy's StrikeAttack_FX), add (EyesTreeLevel) and addtive (CultLevel) are on the fixed-function
    Mobile/Particles/Alpha Blended and Additive (SetTexture combiners: the builder builds no programs from those
    either). They go onto the CG twins Particles/Alpha Blended and Particles/Additive with _TintColor 0.5, which draw
    the same (2 x tint x vertex colour x texture).

    overlay.update(bug_overlay(exported, overlay))
"""

import re
from pathlib import Path

import yaml

from asset_rules import current_text
from common import log, meta_of, stable_meta

FOLDER = Path('Assets') / 'Resources' / 'RubBugs'
ROOT_MOTION = FOLDER / 'RootMotion.txt'
HEADER = re.compile(r'^--- !u!(\d+) &(-?\d+)( stripped)?[^\n]*$', re.MULTILINE)
Loader = getattr(yaml, 'CBaseLoader', yaml.BaseLoader)


def number(text):
    text = str(text).strip()
    return {'Infinity': float('inf'), '-Infinity': float('-inf'), 'NaN': float('nan')}.get(text) or float(text)


def word(value):
    """A float as RubCompat reads it (invariant culture; inf for the stepped keys' slopes)."""
    if value == float('inf'):
        return 'inf'
    if value == float('-inf'):
        return '-inf'
    return repr(float(value))


def root_curve(fields):
    """The keys of the clip's root position curve (path ""), or None."""
    for c in fields.get('m_PositionCurves') or []:
        if (c.get('path') or '') != '':
            continue
        keys = c['curve']['m_Curve'] or []
        out = []
        for k in keys:
            v, i, o = k['value'], k['inSlope'], k['outSlope']
            out.append([number(k['time'])] + [number(v[a]) for a in 'xyz'] + [number(i[a]) for a in 'xyz'] + [number(o[a]) for a in 'xyz'])
        return out or None
    return None


def root_motion_text(exported: Path, overlay: dict):
    lines, weighted = [], 0
    for path in sorted((exported / 'Assets').rglob('*.anim')):
        relative = path.relative_to(exported)
        text = current_text(exported, overlay, relative)
        if 'm_HasGenericRootTransform: 1' not in text:
            continue
        head = HEADER.search(text)
        body = yaml.load(HEADER.sub('---', text[head.start():]).split('---', 1)[1], Loader=Loader)
        fields = body['AnimationClip']
        keys = root_curve(fields)
        if not keys:
            continue
        if re.search(r'weightedMode: [123]', text):
            weighted += 1
        settings = fields['m_AnimationClipSettings']
        name = fields['m_Name'].replace('\t', ' ')
        head = [name, word(number(settings['m_StartTime'])), word(number(settings['m_StopTime']))]
        lines.append('\t'.join(head + [' '.join(word(x) for x in k) for k in keys]))
    log(f'bug_rules: root motion curves of {len(lines)} clips ({weighted} with weighted keys somewhere, read as unweighted)')
    return '\n'.join(lines) + '\n'


BUILTIN = '0000000000000000f000000000000000'
# built-in shader fileID -> (built-in shader fileID it goes to, colour properties to add when missing)
SHADER_SWAPS = {
    210: (10770, {}),  # Particles/Standard Surface -> UI/Default
    10720: (200, {'_TintColor': '{r: 0.5, g: 0.5, b: 0.5, a: 0.5}'}),  # Mobile/Particles/Additive -> Particles/Additive
    10721: (203, {'_TintColor': '{r: 0.5, g: 0.5, b: 0.5, a: 0.5}'}),  # Mobile/Particles/Alpha Blended -> Particles/Alpha Blended
}
SHADER_REF = re.compile(r'(  m_Shader: \{fileID: )(\d+)(, guid: ' + BUILTIN + r', type: 0\})')


def material_overlay(exported: Path, overlay: dict):
    out, swapped = {}, []
    for path in sorted((exported / 'Assets').rglob('*.mat')):
        relative = path.relative_to(exported)
        text = current_text(exported, overlay, relative)
        m = SHADER_REF.search(text)
        if not m or int(m[2]) not in SHADER_SWAPS:
            continue
        target, colours = SHADER_SWAPS[int(m[2])]
        text = text[: m.start()] + m[1] + str(target) + m[3] + text[m.end() :]
        for name, value in colours.items():
            if re.search(r'\n    m_Colors:\n(?:(?:    - |      )\S.*\n)*?(?:    - |      )' + re.escape(name) + ':', text):
                continue
            if '\n    m_Colors: []' in text:
                text = text.replace('\n    m_Colors: []', f'\n    m_Colors:\n    - {name}: {value}', 1)
            else:
                anchor = re.search(r'\n    m_Colors:\n(    - |      )', text)
                indent = anchor[1]
                at = anchor.end() - len(indent)
                text = text[:at] + f'{indent}{name}: {value}\n' + text[at:]
        out[relative] = text.encode()
        swapped.append(f'{path.stem} {m[2]}->{target}')
    log(f'bug_rules: {len(swapped)} materials onto shaders the builder builds: {", ".join(swapped)}')
    return out


def bug_overlay(exported: Path, overlay: dict):
    return {
        **material_overlay(exported, overlay),
        meta_of(FOLDER): stable_meta('folder', FOLDER, 'DefaultImporter').encode(),
        ROOT_MOTION: root_motion_text(exported, overlay).encode(),
        meta_of(ROOT_MOTION): stable_meta('asset', 'RubBugs/RootMotion.txt', 'TextScriptImporter').encode(),
    }

"""Render textures and the no-grab blend shaders: the project stage's part of the PS Vita's frame-rate work
(docs/performance.md).

Render textures (all platforms): Unity 6 serializes a RenderTexture's colour as a GraphicsFormat and its depth as
m_DepthStencilFormat; AssetRipper writes the GraphicsFormat number into m_ColorFormat, which 2018.2 reads as a
RenderTextureFormat (the game's 5, R8_UNorm, became ARGB4444; 8, R8G8B8A8_UNorm, ARGB2101010; 48, RGBA16 float, no
format at all), and writes no depth (m_DepthFormat 0) where the game had a depth and stencil buffer. The rule reads
each render texture's own formats from the game's data and writes 2018.2's: R8 as R8 (the PS Vita's Unity reports
it supported; ARGB32 there took four times the video memory, which the fights run out of), RGBA8 as ARGB32,
RGBA16 float as ARGBHalf elsewhere and ARGB32 on the PS Vita (its cameras draw without HDR, compat/PostFx.cs), and a
depth with stencil as 24 bits (2018.2's 24 has the stencil).

Sizes (PS Vita): the game's render textures are 1920x1080 assets. The ones a RenderTextureResizeWithScreen keeps at
the screen's size are resized as the scene starts, but LightingMap in the levels has none (only the title's rig
resizes it) and stayed at 1920x1080, four times the PS Vita's 960x544 screen it is drawn over. The PS Vita's are
960x544.

The fixed timestep (all platforms): the export's TimeManager has 0 (time_overlay); the rule writes the game's 0.02 s.

Shaders (all platforms; used on the PS Vita): RubVita/BlendMultiply and RubVita/BlendScreen, which
compat/BlendModesVita.cs gives the BlendModes sprites in place of their GrabPass shaders (the game's own
Overlay2xMultiply and LinearDodgeAdditive cover the rest). Written in the form of the decompiled shaders the builder
compiles (shader_rules.py), in Resources so that Shader.Find finds them in the player.
"""

import json
import re
from pathlib import Path

from asset_rules import current_text
from common import WORK, code_digest, game_data, log, meta_of, stable_meta

# Unity 6 GraphicsFormat -> 2018.2 RenderTextureFormat, (other players, PS Vita).
COLOR_FORMATS = {
    5: (16, 16),  # R8_UNorm -> R8 (the PS Vita renders to R8: PostFx's RUB_POSTFX line on the console says R8=1)
    8: (0, 0),  # R8G8B8A8_UNorm -> ARGB32
    4: (0, 0),  # R8G8B8A8_SRGB -> ARGB32 (m_SRGB says sRGB)
    48: (2, 0),  # R16G16B16A16_SFloat -> ARGBHalf / ARGB32
}
# Unity 6 depth GraphicsFormat -> 2018.2 m_DepthFormat (0 none, 1 16 bits, 2 24 bits with stencil).
DEPTH_FORMATS = {0: 0, 90: 1, 91: 2, 92: 2, 93: 2, 94: 2}
VITA_SCREEN = (960, 544)
FULL_HD = (1920, 1080)
CACHE = WORK / 'perf-rendertextures.json'

SHADER_FOLDER = Path('Assets') / 'Resources' / 'RubVita'


def game_render_textures(game: Path):
    """name -> (GraphicsFormat, depth GraphicsFormat, width, height) of the game's render textures, read with
    UnityPy from its resources.assets and sharedassets*.assets, cached by those files' sizes and times."""
    data = game_data(game)
    sources = sorted([data / 'resources.assets', *data.glob('sharedassets*.assets')], key=lambda p: p.name)
    stamp = [[p.name, p.stat().st_size, p.stat().st_mtime_ns] for p in sources]
    if CACHE.exists():
        cached = json.loads(CACHE.read_text())
        if cached.get('stamp') == stamp:
            return {k: tuple(v) for k, v in cached['textures'].items()}
    import UnityPy

    textures = {}
    for source in sources:
        env = UnityPy.load(str(source))
        for obj in env.objects:
            if obj.type.name != 'RenderTexture':
                continue
            tree = obj.read_typetree()
            depth = tree.get('m_DepthStencilFormat', 0)
            textures[tree['m_Name']] = (tree['m_ColorFormat'], depth, tree['m_Width'], tree['m_Height'])
    CACHE.write_text(json.dumps({'stamp': stamp, 'textures': textures}))
    return textures


# Masks at half their size on the PS Vita (memperf): one-colour masks the game samples in screen space with bilinear
# filtering (the lights' LightingMap, the character, aiming and memory-transition masks, the slice effect's light
# mask), and the tutorials' focus view, which the HUD draws at about 720x480 of 1080p, so 360x240 of the PS Vita's
# 544 lines. The Switch port has AimingMask, CharacterMask and CamMask_MemoryTransition at half too (its
# RenderTextureResizeWithScreen settings; FrameCosts -rub-rt-sizes switch resizes those as on the Switch where a
# scene has a resizer); as assets they are made at half here, so a scene without one doesn't make them full size.
# The slice effect's copy of the screen (SliceScreenTexture) stays at the screen's size.
VITA_RT_HALF = {
    'LightingMap', 'CharacterMask', 'AimingMask', 'AimingMask_MissionFailed', 'CamMask_MemoryTransition',
    'SliceScreenLightMaskTexture', 'FoucsTutorial',
}  # fmt: skip


def vita_rt_size(name: str, width: int, height: int):
    """A render texture's size on the PS Vita: 1920x1080 ones at the screen's 960x544, VITA_RT_HALF at half."""
    if (width, height) == FULL_HD:
        width, height = VITA_SCREEN
    if name in VITA_RT_HALF:
        width, height = width // 2, height // 2
    return width, height


def set_field(text: str, field: str, value) -> str:
    return re.sub(rf'^(  {field}: ).*$', lambda m: f'{m.group(1)}{value}', text, count=1, flags=re.MULTILINE)


def render_texture_overlay(exported: Path, game: Path, overlay: dict, platform: str):
    vita = platform == 'vita'
    textures = game_render_textures(game)
    changed, notes = {}, []
    for path in sorted((exported / 'Assets').rglob('*.renderTexture')):
        relative = path.relative_to(exported)
        text = current_text(exported, overlay, relative)
        name = re.search(r'^  m_Name: (.*)$', text, re.MULTILINE).group(1).strip()
        if name not in textures:
            notes.append(f'{name}: not in the game data, left as exported')
            continue
        color, depth, width, height = textures[name]
        if color not in COLOR_FORMATS or depth not in DEPTH_FORMATS:
            raise SystemExit(
                f'perf_rules: render texture {name} has formats {color}/{depth}, which COLOR_FORMATS/DEPTH_FORMATS lack'
            )
        new = set_field(text, 'm_ColorFormat', COLOR_FORMATS[color][1 if vita else 0])
        new = set_field(new, 'm_DepthFormat', DEPTH_FORMATS[depth])
        if vita:
            size = vita_rt_size(name, width, height)
            new = set_field(set_field(new, 'm_Width', size[0]), 'm_Height', size[1])
        if new != text:
            changed[relative] = new.encode()
    log(
        f'Render textures: {len(changed)} given 2018.2 formats'
        + (', 960x544 on the PS Vita' if vita else '')
        + (f'; {"; ".join(notes)}' if notes else '')
    )
    return changed


# The vertex program of the decompiled particle shaders (BlendModes/ParticleDefault/*): position, colour, uv.
SHADER = """Shader "RubVita/{name}" {{
    Properties {{
        _Color ("Tint Color", Color) = (1, 1, 1, 1)
        [PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {{}}
    }}
    SubShader {{
        Tags {{
            "IGNOREPROJECTOR"="true"
            "QUEUE"="Transparent"
            "RenderType"="Transparent"
        }}
        Pass {{
            Name ""
            Blend {blend}
            ColorMask RGB
            ZClip On
            ZWrite Off
            Cull Off
            Tags {{
                "IGNOREPROJECTOR"="true"
                "QUEUE"="Transparent"
                "RenderType"="Transparent"
            }}
            CGPROGRAM

            #pragma vertex vert
            #pragma fragment frag

            struct appdata
            {{
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 texcoord : TEXCOORD;
            }};
            struct v2f
            {{
                float4 position : SV_POSITION;
                float4 color : COLOR;
                float2 texcoord : TEXCOORD;
            }};

            float4 _MainTex_ST;

            v2f vert(appdata v)
            {{
                v2f o;
                float4 tmp0;
                float4 tmp1;
                tmp0 = v.vertex.yyyy * unity_ObjectToWorld._m01_m11_m21_m31;
                tmp0 = unity_ObjectToWorld._m00_m10_m20_m30 * v.vertex.xxxx + tmp0;
                tmp0 = unity_ObjectToWorld._m02_m12_m22_m32 * v.vertex.zzzz + tmp0;
                tmp0 = tmp0 + unity_ObjectToWorld._m03_m13_m23_m33;
                tmp1 = tmp0.yyyy * unity_MatrixVP._m01_m11_m21_m31;
                tmp1 = unity_MatrixVP._m00_m10_m20_m30 * tmp0.xxxx + tmp1;
                tmp1 = unity_MatrixVP._m02_m12_m22_m32 * tmp0.zzzz + tmp1;
                o.position = unity_MatrixVP._m03_m13_m23_m33 * tmp0.wwww + tmp1;
                o.color = v.color;
                o.texcoord.xy = v.texcoord.xy * _MainTex_ST.xy + _MainTex_ST.zw;
                return o;
            }}

            struct fout
            {{
                float4 sv_target : SV_Target;
            }};

            float4 _Color;
            sampler2D _MainTex;

            fout frag(v2f inp)
            {{
                fout o;
                float4 tmp0;
                tmp0 = tex2D(_MainTex, inp.texcoord.xy);
                tmp0 = tmp0 * inp.color * _Color;
{body}
                return o;
            }}
            ENDCG

        }}
    }}
}}
"""

# Multiply: the screen times the sprite's colour where it covers (1 where it is transparent).
# Screen: 1 - (1 - screen) * (1 - colour): the screen plus the colour over what is left to white.
BLEND_SHADERS = {
    'BlendMultiply': (
        'DstColor Zero',
        '                o.sv_target = float4(lerp(float3(1.0, 1.0, 1.0), tmp0.xyz, tmp0.www), 1.0);',
    ),
    'BlendScreen': ('OneMinusDstColor One', '                o.sv_target = float4(tmp0.xyz * tmp0.www, 1.0);'),
}


def blend_shader_overlay():
    overlay = {meta_of(SHADER_FOLDER): stable_meta('folder', SHADER_FOLDER, 'DefaultImporter').encode()}
    for name, (blend, body) in BLEND_SHADERS.items():
        relative = SHADER_FOLDER / f'{name}.shader'
        overlay[relative] = SHADER.format(name=name, blend=blend, body=body).encode()
        overlay[meta_of(relative)] = stable_meta('shader', name, 'ShaderImporter').encode()
    return overlay


def fixed_timestep(game: Path) -> float:
    """The game's fixed timestep in seconds: Unity 6 keeps it as a rational time (m_Count ticks of m_Rate a second)."""
    import UnityPy

    env = UnityPy.load(str(game_data(game) / 'globalgamemanagers'))
    for obj in env.objects:
        if obj.type.name == 'TimeManager':
            step = obj.read_typetree()['Fixed Timestep']
            if isinstance(step, (int, float)):
                return float(step)
            rate = step['m_Rate']
            return step['m_Count'] * rate['m_Denominator'] / rate['m_Numerator']
    raise SystemExit('perf_rules: no TimeManager in globalgamemanagers')


def time_overlay(exported: Path, game: Path, overlay: dict):
    """AssetRipper writes Unity 6's rational fixed timestep as 0, which 2018.2 takes as its smallest step: FixedUpdate
    and the physics would run up to Maximum Allowed Timestep / 0.0001 times a frame where no script sets
    Time.fixedDeltaTime (the levels' TimeScaleManager sets 0.016 every frame; the title and the hub's rooms may not).
    The game's own step is 0.02 s."""
    relative = Path('ProjectSettings') / 'TimeManager.asset'
    text = current_text(exported, overlay, relative)
    step = fixed_timestep(game)
    if not 0.001 <= step <= 0.1:
        raise SystemExit(f"perf_rules: the game's fixed timestep reads as {step} s")
    new = re.sub(r'^(  Fixed Timestep: ).*$', lambda m: f'{m.group(1)}{step:.9g}', text, count=1, flags=re.MULTILINE)
    log(f'Fixed timestep: {step:.9g} s (the export had {re.search(r"Fixed Timestep: (.*)", text).group(1)})')
    return {relative: new.encode()} if new != text else {}


# Smooth textures (PS Vita): light fades, glows, gradients, soft noise and smoke, drawn with bilinear filtering or so
# smooth that point filtering doesn't show, lose nothing visible at a half, a quarter or an eighth of their size.
# Each texture is measured: its image at the PS Vita's size (asset_rules.vita_texture's cap), made 2, 4 and 8 times
# smaller and drawn back at that size with its own filter; the largest factor whose round trip stays within
# SMOOTH_P995 (99.5th percentile of each texel's largest channel difference, premultiplied, 0-255, over the texels
# that aren't transparent) and SMOOTH_MEAN (the mean) is the texture's. At 4 or 8 it is stored uncompressed: a
# 256x256 RGBA32 is a quarter of a 1024x1024 DXT5 and has no DXT blocks to magnify. Results are cached by file size
# and time in work/perf-smoothness.json. tools/assess/memory_budget.py shows what it saves per level.
SMOOTH_P995 = 4.0
SMOOTH_MEAN = 1.0
SMOOTH_FACTORS = (2, 4, 8)
SMOOTH_MIN_SIDE = 32
SMOOTH_CACHE = WORK / 'perf-smoothness.json'
_smooth = None


def _smooth_cache():
    global _smooth
    if _smooth is None:
        _smooth = json.loads(SMOOTH_CACHE.read_text()) if SMOOTH_CACHE.exists() else {}
    return _smooth


def _smooth_key(image: Path, size: int, point: bool):
    st = image.stat()
    recipe = code_digest(_measure_smooth), code_digest(_measure_binary)
    return f'{image.resolve()}|{st.st_size}|{st.st_mtime_ns}|{size}|{int(point)}|{recipe}'


def _measure_smooth(job):
    """The largest of SMOOTH_FACTORS whose round trip stays within the thresholds, else 1."""
    image, size, point = job
    import numpy as np
    from PIL import Image

    with Image.open(image) as im:
        im = im.convert('RGBA').convert('RGBa')
    scale = min(1.0, size / max(im.size))
    w, h = max(1, round(im.size[0] * scale)), max(1, round(im.size[1] * scale))
    base = im.resize((w, h), Image.Resampling.LANCZOS) if (w, h) != im.size else im
    a = np.asarray(base).astype(np.int16)
    best = 1
    for factor in SMOOTH_FACTORS:
        if min(w, h) // factor < SMOOTH_MIN_SIDE:
            break
        small = base.resize((w // factor, h // factor), Image.Resampling.LANCZOS)
        back = small.resize((w, h), Image.Resampling.NEAREST if point else Image.Resampling.BILINEAR)
        b = np.asarray(back).astype(np.int16)
        mask = (a[..., 3] > 4) | (b[..., 3] > 4)
        if mask.any():
            d = np.abs(a - b).max(axis=2)[mask]
            if np.percentile(d, 99.5) > SMOOTH_P995 or d.mean() > SMOOTH_MEAN:
                break
        best = factor
    return best


def prepare_smooth(jobs):
    """Measures the (image, size, point filter) jobs not in the cache, in parallel, and saves the cache."""
    cache = _smooth_cache()
    todo = [(job, _smooth_key(*job)) for job in dict.fromkeys(jobs)]
    todo = [(job, key) for job, key in todo if key not in cache]
    if not todo:
        return
    from concurrent.futures import ProcessPoolExecutor

    with ProcessPoolExecutor() as pool:
        for (job, key), factor in zip(todo, pool.map(_measure_smooth, [job for job, _ in todo], chunksize=4)):
            cache[key] = factor
    SMOOTH_CACHE.write_text(json.dumps(cache, indent=0))


def _measure_binary(image):
    """Whether at most 0.1% of the image's visible texels have partial alpha (tools/builder/bc1a.py is_binary)."""
    import numpy as np
    from PIL import Image

    with Image.open(image) as im:
        a = np.asarray(im.convert('RGBA'))[..., 3]
    visible = int((a > 0).sum())
    return visible > 0 and int(((a > 0) & (a < 255)).sum()) <= 0.001 * visible


def prepare_binary(images):
    """Measures binary_alpha for the images not in the cache, in parallel."""
    cache = _smooth_cache()
    todo = [(image, 'binary|' + _smooth_key(image, 0, False)) for image in dict.fromkeys(images)]
    todo = [(image, key) for image, key in todo if key not in cache]
    if not todo:
        return
    from concurrent.futures import ProcessPoolExecutor

    with ProcessPoolExecutor() as pool:
        for (image, key), binary in zip(todo, pool.map(_measure_binary, [image for image, _ in todo], chunksize=4)):
            cache[key] = binary
    SMOOTH_CACHE.write_text(json.dumps(cache, indent=0))


def binary_alpha(image: Path) -> bool:
    """Whether a texture's alpha is (almost) only 0 and 255: DXT1 with one-bit alpha keeps it (RUB_DXT1A)."""
    key = 'binary|' + _smooth_key(image, 0, False)
    if key not in _smooth_cache():
        prepare_binary([image])
    return _smooth_cache()[key]


def smooth_factor(image: Path, size: int, point: bool) -> int:
    key = _smooth_key(image, size, point)
    cache = _smooth_cache()
    if key not in cache:
        prepare_smooth([(image, size, point)])
    return cache[key]


# TextMeshPro's font atlases (PS Vita): signed distance fields, which keep their shapes when made smaller as long as
# a glyph's em keeps enough texels. The game's were made at very different sizes (NotJamOldStyle11 and Butler_Black
# at 329 and 322 points on 2048-texel atlases, SILVER at 100, the Korean fallback at 30 on 4096), for 1080p; the PS
# Vita draws its text at half that. Each font asset's atlas is capped at the power of two that keeps FONT_MIN_EM
# texels to its em (and at asset_rules.VITA_MAX_ALPHA8): 512 for the first two, 1024 for SILVER's, the others as
# they were. TextMeshPro takes its glyphs' UVs from the font asset's atlas size, not the texture's, and its shader
# the distance field's spread from the material, so a smaller atlas draws the same text with fewer texels.
FONT_MIN_EM = 48


def font_atlas_caps(exported: Path, overlay: dict) -> dict:
    """{atlas texture GUID: longest side} for the TextMeshPro font assets under exported/Assets."""
    from common import listing

    caps = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.asset':
            continue
        with open(exported / 'Assets' / relative, 'rb') as f:
            if b'm_FaceInfo:' not in f.read(2000):
                continue
        text = current_text(exported, overlay, Path('Assets') / relative)
        point = re.search(r'^    m_PointSize: ([\d.]+)$', text, re.MULTILINE)
        width = re.search(r'^  m_AtlasWidth: (\d+)$', text, re.MULTILINE)
        height = re.search(r'^  m_AtlasHeight: (\d+)$', text, re.MULTILINE)
        textures = re.search(r'^  m_AtlasTextures:\n((?:  - .*\n)*)', text, re.MULTILINE)
        if not (point and width and height and textures) or float(point[1]) <= 0:
            continue
        need = max(int(width[1]), int(height[1])) * FONT_MIN_EM / float(point[1])
        side = 1 << max(0, (int(need) - 1).bit_length())
        for guid in re.findall(r'guid: ([0-9a-f]{32})', textures[1]):
            caps[guid] = max(caps.get(guid, 0), side)
    return caps


# memperf: two faults of the decompiled shader graphs (USCSandbox, shader_rules.decompile_shaders) that leave their
# programs uncompilable, so the build has no variant of them and the PS Vita draws them as the error shader, magenta
# (the title's light shafts and logo: Shader Graphs/ColorGradient; Windows' d3d11 says the same of PoisonGroundShader):
# - USCSandbox writes the uniforms of a named constant buffer commented out ("// float _Direction; // 32 (starting at
#   cb0[2].x)"), since Unity's includes declare the UnityPerDraw/UnityPerCamera ones; a shader graph's own properties
#   are in UnityPerMaterial, which no include declares. Such a line whose name is a property of the shader (or its
#   texture's _ST/_TexelSize/_HDR) and which the program reads becomes a declaration, behind a RUB_DECLARED_ guard as
#   shader_rules.guard_repeated_declarations makes them (a variant compiles one vertex and one fragment block, and
#   both may declare it); the name's other unguarded declarations in the program get the same guard.
# - Their varyings have the semantics INTERP, INTERP1... (D3D takes any name; psp2cgc and GL want TEXCOORDn): each
#   struct's INTERPn becomes TEXCOORD(n + the first index the struct doesn't use).
SHADER_PROPERTY = re.compile(r'^\s*(?:\[[^\]]*\]\s*)*(\w+)\s*\(\s*"', re.MULTILINE)
COMMENTED_UNIFORM = re.compile(r'^(\s*)// ((?:float|half|fixed|int|uint|bool)\w*) (\w+)((?:\[\d+\])?); // \d+ \(starting at cb.*$', re.MULTILINE)
GLOBAL_UNIFORM = re.compile(r'^\s*(?:uniform\s+)?(?:float|half|fixed|int|uint|bool)\w*\s+(\w+)\s*(?:\[[^\]]*\])?\s*;')
STRUCT = re.compile(r'(struct\s+\w+\s*\{)(.*?)(\};)', re.DOTALL)
INTERP = re.compile(r':\s*INTERP(\d*)\s*;')


def shader_properties(text: str) -> set:
    """The names in the shader's Properties block, and its textures' _ST, _TexelSize and _HDR vectors."""
    block = re.search(r'Properties\s*\{(.*?)\n\s*\}\s*\n\s*(?:SubShader|Category)', text, re.DOTALL)
    if not block:
        return set()
    names = set(SHADER_PROPERTY.findall(block[1]))
    return names | {n + suffix for n in names for suffix in ('_ST', '_TexelSize', '_HDR')}


def _guard(indent: str, name: str, declaration: str) -> str:
    return f'#ifndef RUB_DECLARED_{name}\n#define RUB_DECLARED_{name}\n{indent}{declaration}\n#endif'


def material_uniforms(text: str) -> tuple:
    """(text, uniforms declared): the commented-out property uniforms the programs read, declared."""
    from shader_rules import for_each_program

    props = shader_properties(text)
    declared = 0

    def program(match):
        nonlocal declared
        body = match[2]
        code = '\n'.join(line for line in body.split('\n') if not line.lstrip().startswith('//'))
        names = set()

        def declare(m):
            name = m[3]
            if name not in props or not re.search(rf'\b{name}\b', code):
                return m[0]
            names.add(name)
            return _guard(m[1], name, f'{m[2]} {name}{m[4]};')

        body = COMMENTED_UNIFORM.sub(declare, body)
        if not names:
            return match[0]
        declared += len(names)
        lines, depth = body.split('\n'), 0
        for i, line in enumerate(lines):
            d = GLOBAL_UNIFORM.match(line) if depth == 0 else None
            if d and d[1] in names and not (i > 0 and lines[i - 1].strip() == f'#define RUB_DECLARED_{d[1]}'):
                lines[i] = _guard('', d[1], line)
            depth += line.count('{') - line.count('}')
        return match[1] + '\n'.join(lines)

    return for_each_program(text, program), declared


def varying_semantics(text: str) -> tuple:
    """(text, semantics renamed): INTERPn varyings as TEXCOORDs."""
    renamed = 0

    def struct(m):
        nonlocal renamed
        body = m[2]
        if not INTERP.search(body):
            return m[0]
        used = [int(n or 0) for n in re.findall(r':\s*TEXCOORD(\d*)\s*;', body)]
        base = max(used) + 1 if used else 0

        def one(s):
            nonlocal renamed
            renamed += 1
            return f': TEXCOORD{base + int(s[1] or 0)};'

        return m[1] + INTERP.sub(one, body) + m[3]

    return STRUCT.sub(struct, text), renamed


# memperf: what else the decompiled shader graphs need on psp2cgc (programs that don't use these are left as they are):
# - asint: the graphs' integer hash (Simple Noise; Fire, UI/Fire, WaterShader) reinterprets a cell's float coordinate
#   as an int, which psp2cgc has no function for. The coordinates are whole numbers (floor), so on the PS Vita the
#   hash takes the number's value instead of its bits: another, equally random pattern of the same noise. uint1,
#   int1 and float1, which psp2cgc doesn't define either (HLSLSupport.cginc has uint2-4 only), are the scalars.
# - A fragment that reads its position (inp.position: SV_POSITION in the struct) needs WPOS on psp2cgc's fragment
#   profile, as UnityCG's UNITY_POSITION has it; the vertex stage keeps SV_POSITION (Fire_BakedNoise, SaveSlot frame).
# - Voronoi (WaterCaustic, UI_WaterCaustic, PixlelGlitchFade): the decompiler lost the declaration of the outer loop's
#   counter, "i", whose start it wrote into a temporary on the line before "while (true) {"; it is declared there,
#   and floor() of the inner int counter is given a float.
PSP2_SCALARS = """#if defined(SHADER_API_PSP2)
int asint(float x) { return (int)x; }
int2 asint(float2 x) { return (int2)x; }
int3 asint(float3 x) { return (int3)x; }
int4 asint(float4 x) { return (int4)x; }
#define uint1 uint
#define int1 int
#define float1 float
#endif
"""
PSP2_POSITION = """#if defined(SHADER_API_PSP2) && defined(SHADER_STAGE_FRAGMENT)
#define RUB_SV_POSITION WPOS
#else
#define RUB_SV_POSITION SV_POSITION
#endif
"""
LOST_COUNTER = re.compile(r'^(\s*)(tmp\d+\.[xyzw]) = (-?[\d.]+);\n(\s*)while \(true\) \{\n(\s*)(tmp\d+\.[xyzw]) = i ([<>]=?) ', re.MULTILINE)


def psp2_programs(text: str) -> tuple:
    """(text, programs changed): PSP2_SCALARS, PSP2_POSITION and the lost loop counters, where a program needs them."""
    from shader_rules import for_each_program

    changed = 0

    def program(match):
        nonlocal changed
        body = match[2]
        before = body
        if re.search(r'\b(asint|uint1|int1|float1)\b', body):
            body = PSP2_SCALARS + body
        if re.search(r'\binp\.position\b', body):
            body = PSP2_POSITION + re.sub(r'(\bfloat4\s+position\s*:\s*)SV_POSITION\b', r'\1RUB_SV_POSITION', body)
        if re.search(r'\bi = i \+ 1;', body) and not re.search(r'\b(?:int|float)\s+i\b', body):
            body = LOST_COUNTER.sub(lambda m: f'{m[1]}{m[2]} = {m[3]};\n{m[4]}float i = {m[2]};\n{m[4]}while (true) {{\n{m[5]}{m[6]} = i {m[7]} ', body)
        # floor() of a for loop's int counter (the same Voronoi loops) has three overloads on psp2cgc: as a float.
        for counter in set(re.findall(r'for \(int (\w+) = ', body)):
            body = re.sub(rf'\bfloor\({counter}\)', f'floor((float){counter})', body)
        if body == before:
            return match[0]
        changed += 1
        return match[1] + body

    return for_each_program(text, program), changed


def vita_shader_fixes(text: str) -> str:
    text, _ = material_uniforms(text)
    text, _ = varying_semantics(text)
    text, _ = psp2_programs(text)
    return text


def shader_fix_overlay(exported: Path, overlay: dict) -> dict:
    """The shaders shader_overlay decompiled, with material_uniforms, varying_semantics and psp2_programs applied."""
    out, fixed = {}, []
    for path in [p for p in overlay if p.suffix == '.shader']:
        text = current_text(exported, overlay, path)
        new, declared = material_uniforms(text)
        new, renamed = varying_semantics(new)
        new, programs = psp2_programs(new)
        if new != text:
            out[path] = new.encode('utf-8')
            name = re.match(r'\s*Shader\s+"([^"]+)"', text)
            fixed.append(f'{name[1] if name else path.name} ({declared} uniforms, {renamed} varyings, {programs} psp2 programs)')
    log(f'Shader graph fixes: {len(out)} shaders: ' + ', '.join(sorted(fixed)))
    return out


def perf_overlay(exported: Path, game: Path, overlay: dict, platform: str):
    out = {
        **render_texture_overlay(exported, game, overlay, platform),
        **blend_shader_overlay(),
        **time_overlay(exported, game, overlay),
        **shader_fix_overlay(exported, overlay),  # memperf: the decompiled shader graphs' uniforms and varyings
    }
    # memperf: sprite textures the builder repacks (repack_rules.py, tools/builder/repack.py; RUB_REPACK, PS Vita)
    from common import build_switches

    if platform == 'vita' and build_switches('vita', ('project',)).get('RUB_REPACK', 'on') == 'on':
        import repack_rules

        out.update(repack_rules.repack_overlay(exported, overlay, platform, game_data(game)))
    if build_switches(platform, ('project',)).get('RUB_MAT_KEYWORDS', 'off') == 'on':
        out.update(material_keyword_overlay(exported, game, overlay))
    else:
        out.update(focus_material_overlay(exported, overlay))
    return out


# playtest (2026-11-22): the material the game's ButtonSelectMaterialChange puts on a focused button's Image (the
# title menu's buttons, the save slots', the menus' doodle look), with its keywords in the game (m_ValidKeywords,
# which the export drops), so focus draws as in the game whatever RUB_MAT_KEYWORDS says: one menu material, one
# AllIn1 variant more (allin1spriteshader has the ATLAS_ON DISTORT_ON one).
FOCUS_MATERIALS = {'DoodleFluid_LowerAmount': 'ATLAS_ON DISTORT_ON'}


def focus_material_overlay(exported: Path, overlay: dict) -> dict:
    from common import listing

    out = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.mat' or relative.stem not in FOCUS_MATERIALS:
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        name = re.search(r'^  m_Name: (.*)$', text, re.MULTILINE)
        line = re.search(r'^  m_ShaderKeywords: ?(.*)$', text, re.MULTILINE)
        if not name or name[1].strip() not in FOCUS_MATERIALS or not line or line[1].strip():
            continue
        keywords = FOCUS_MATERIALS[name[1].strip()]
        out[path] = (text[: line.start()] + '  m_ShaderKeywords: ' + keywords + text[line.end() :]).encode('utf-8')
    log(f'Material keywords: {len(out)} of the {len(FOCUS_MATERIALS)} focus materials given the game keywords')
    return out


# memperf: the materials' shader keywords. Unity 6 keeps them in m_ValidKeywords (and m_InvalidKeywords); the export
# writes 2018.2's m_ShaderKeywords empty, so every keyword effect the game's materials have (AllIn1SpriteShader's glow,
# distortion, fades, outlines, greyscale; 2DxFX's; the shader graphs' _ALPHABLEND_ON...) draws as the shader's base
# variant, and the builder compiles only that one. 229 of the game's 455 material names have keywords. With
# RUB_MAT_KEYWORDS=on the rule writes each exported material's m_ShaderKeywords from the game's material of that name
# (repack_rules.game_material_keywords), where all the game's materials of the name agree. More variants to compile,
# more costly effects drawn: a look and frame-time change to measure on the console, so off by default.
def material_keyword_overlay(exported: Path, game: Path, overlay: dict) -> dict:
    from common import game_data, listing

    import repack_rules

    data = game if (game / 'globalgamemanagers').exists() else game_data(game)
    keywords = repack_rules.game_material_keywords(data, joined=False)
    out, skipped = {}, 0
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.mat':
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        name = re.search(r'^  m_Name: (.*)$', text, re.MULTILINE)
        sets = keywords.get(name[1].strip()) if name else None
        if not sets:
            continue
        if len(sets) > 1:
            skipped += 1
            continue
        line = re.search(r'^  m_ShaderKeywords: ?(.*)$', text, re.MULTILINE)
        if not line or line[1].strip() or not sets[0]:
            continue
        out[path] = (text[: line.start()] + '  m_ShaderKeywords: ' + ' '.join(sets[0]) + text[line.end() :]).encode('utf-8')
    log(f'Material keywords: {len(out)} materials given the game\'s keywords ({skipped} names whose materials differ left out)')
    return out

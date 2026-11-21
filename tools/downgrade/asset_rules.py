"""Project rules for the exported assets and settings: each *_overlay function returns
{path in the project: new content} for pipeline.asset_overlay, which runs them in order."""

import collections
import re
import sys
from pathlib import Path

from common import (
    build_switches,
    expect,
    folder_meta,
    game_data,
    guid_for,
    listing,
    log,
    meta_of,
    scan,
)


def current_bytes(exported: Path, overlay: dict, relative: Path):
    """A file as the rules before left it: its overlay entry, else the export's file. An overlay entry is
    the file's bytes, or the Path of a file to copy; every rule reads entries through this, or
    current_text, so it takes either."""
    content = overlay.get(relative)
    if content is None:
        return (exported / relative).read_bytes()
    return content.read_bytes() if isinstance(content, Path) else content


def current_text(exported: Path, overlay: dict, relative: Path):
    """current_bytes as text."""
    return current_bytes(exported, overlay, relative).decode('utf-8')


# RubCompat's GUID in the project (pipeline.assembly_overlay writes its .meta with it).
COMPAT_GUID = guid_for('plugin', 'RubCompat')


# IL2CPP strips the class libraries down to what code references. The game's assemblies and plugins
# are kept whole: their scripts and serialized types are found by name. So are, per platform, engine types
# only reflection reaches: the PS Vita's free memory, for the heartbeat (compat/Diag.cs), and the SpriteSkin
# stand-in's SpriteRendererDataAccessExtensions.SetLocalAABB (spriteshape_rules.py, standins/SpriteSkin.cs).
PLATFORM_LINK_PRESERVE = {
    'vita': {
        'UnityEngine.PSVitaModule': ['UnityEngine.PSVita.Diagnostics'],
        'UnityEngine.CoreModule': ['UnityEngine.Experimental.U2D.SpriteRendererDataAccessExtensions'],
    }
}
# Per platform, plugin assemblies left to the linker instead of kept whole: no scripts, no startup hooks,
# nothing in them found by name there.
# mainmem 2: on the PS Vita, Json.NET (the game calls only JsonConvert.SerializeObject/DeserializeObject; its own
# descriptor keeps its converters) and the stubbed Steamworks, DiscordWebhook and Mixpanel and Sirenix's attributes
# (no scripts but Mixpanel's two, which the builder's roots keep): generated C++ -37 MB, -90 with RUB_TRIM_JSON.
PLATFORM_LINKED = {
    'vita': {'Newtonsoft.Json', 'com.rlabrecque.steamworks.net', 'DiscordWebhook', 'Sirenix.OdinInspector.Attributes', 'Mixpanel'},
}


def link_xml(assemblies: list, platform: str):
    """The linker's link.xml for the platform; assemblies: the game's and the plugins' DLLs."""
    kept = PLATFORM_LINK_PRESERVE.get(platform, {})
    linked = PLATFORM_LINKED.get(platform, set())
    lines = ['<linker>']
    lines += [
        f'  <assembly fullname="{dll.stem}" preserve="all"/>' for dll in sorted(assemblies) if dll.stem not in linked
    ]
    for assembly, types in sorted(kept.items()):
        lines.append(f'  <assembly fullname="{assembly}">')
        lines += [f'    <type fullname="{t}" preserve="all"/>' for t in sorted(types)]
        lines.append('  </assembly>')
    return '\n'.join([*lines, '</linker>', ''])


# The audio import settings per platform: the game's load type -> (load type, compression format, quality;
# None keeps the clip's). Load types: 0 decompress on load, 1 compressed in memory, 2 streaming. Formats:
# 1 Vorbis, 3 MP3, 5 HEVAG (the PS Vita's hardware ADPCM). Rubinite plays its sound through FMOD Studio's banks;
# its few AudioClips (the videos' and UI's) stay compressed in memory as HEVAG on the PS Vita. A clip of
# STREAM_SECONDS or more streams, whatever the game had.
PLATFORM_AUDIO = {'vita': {0: (1, 5, None), 1: (1, 5, None), 2: (2, 3, 0.7)}}
DEFAULT_AUDIO = {0: (0, 1, 0.5), 1: (1, 1, 0.5), 2: (2, 1, 0.5)}
STREAM_SECONDS = 45
# Clips the game reads the samples of (AudioClip.GetData), which only works on a clip decompressed on load.
READ_CLIPS = ()
AUDIO_SETTINGS = re.compile(
    r'^(  defaultSettings:\n    loadType: )(\d)(\n(?:    .*\n)*?    compressionFormat: )(\d+)(\n    quality: )([\d.]+)',
    re.MULTILINE,
)


def audio_seconds(path: Path):
    """Length of an exported Ogg Vorbis or WAV clip in seconds, or None."""
    data = path.read_bytes()
    if path.suffix == '.ogg':
        header = data.find(b'\x01vorbis')
        last = data.rfind(b'OggS')
        if header < 0 or last < 0:
            return None
        rate = int.from_bytes(data[header + 12 : header + 16], 'little')
        granule = int.from_bytes(data[last + 6 : last + 14], 'little')
        return granule / rate if rate else None
    if path.suffix == '.wav':
        fmt, chunk = data.find(b'fmt '), data.find(b'data')
        if fmt < 0 or chunk < 0:
            return None
        byte_rate = int.from_bytes(data[fmt + 16 : fmt + 20], 'little')
        return int.from_bytes(data[chunk + 4 : chunk + 8], 'little') / byte_rate if byte_rate else None
    return None


def audio_overlay(exported: Path, platform: str):
    """The audio clips' import settings for the platform (PLATFORM_AUDIO, else DEFAULT_AUDIO)."""
    formats = PLATFORM_AUDIO.get(platform, DEFAULT_AUDIO)
    overlay, counts, streamed, decompressed = {}, collections.Counter(), [], []
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.meta' or relative.suffixes[-2:-1] not in (['.ogg'], ['.wav'], ['.mp3']):
            continue
        meta = exported / 'Assets' / relative
        text = original = meta.read_text(encoding='utf-8')
        if 'AudioImporter:' not in text:
            continue

        read = relative.as_posix().lower().startswith(READ_CLIPS)

        def convert(m, meta=meta, read=read):
            game_type = int(m[2])
            load_type, compression, quality = formats[game_type]
            if load_type != 2 and (audio_seconds(meta.with_suffix('')) or 0) >= STREAM_SECONDS:
                load_type, compression, quality = formats[2]
                streamed.append(meta.with_suffix('').stem)
            elif read:
                load_type = 0
                if compression == 5:  # HEVAG decompressed on load stays HEVAG: GetData still fails
                    compression = 0  # PCM
                decompressed.append(meta.with_suffix('').stem)
            counts[(game_type, load_type)] += 1
            return m[1] + str(load_type) + m[3] + str(compression) + m[5] + (m[6] if quality is None else str(quality))

        text, count = AUDIO_SETTINGS.subn(convert, text, count=1)
        if not count:
            sys.exit(f'{meta}: an AudioImporter whose defaultSettings audio_overlay cannot read')
        streams = re.search(r'^    loadType: 2$', text, re.MULTILINE) is not None
        text = re.sub(
            r'^  preloadAudioData: \d$', f'  preloadAudioData: {0 if streams else 1}', text, flags=re.MULTILINE
        )
        if text != original:
            overlay[Path('Assets') / relative] = text.encode('utf-8')
    log(
        f'{platform} audio import changed for {len(overlay)} clips '
        f'({", ".join(f"{a}->{b}: {n}" for (a, b), n in sorted(counts.items()))}); '
        f'{len(streamed)} long clips stream: {", ".join(sorted(streamed)[:8])}; '
        f'{len(decompressed)} clips the game reads decompress on load'
    )
    return overlay


# Player settings whose 2018 defaults differ from the source version's behaviour.
SETTING_RULES = {
    # Unity 2019.3 removed the launch-time resolution dialog; 2018 shows it unless disabled.
    'displayResolutionDialog': '0',
    # The game ships without a player log (boot.config nolog); the port's test tools read it.
    'usePlayerLog': '1',
}
# Per platform. The PS Vita player starts in power mode A, with the GPU at 111 MHz; mode C (2)
# raises the GPU clock and gives up the camera and full screen brightness (The Drifter's port).
PLATFORM_SETTING_RULES = {
    'vita': {'psp2PowerMode': '2'},
    # Unity keeps PlayerPrefs (the game's display, sound and control settings) under the company and
    # product name, in the registry on Windows: test players get their own, apart from the game's.
    'windows': {'productName': 'Rubinite 2018 port'},
}

# Quality settings per platform, written into every quality level. None: the game's data already has a level
# for each platform (m_PerPlatformDefaultQuality: PSP2 2, Simple; Standalone 5, Fantastic).
PLATFORM_QUALITY_RULES = {}

# Physics settings. Newer Unity says when physics steps with m_SimulationMode, where 2018 has m_AutoSimulation,
# which the export writes as 0 for 2D. The game's Physics2DSettings mode is 0 (in FixedUpdate): 2D physics must
# step, or no Rigidbody2D moves (the player can't walk; input 2026-11-21). Its 3D PhysicsManager mode is 2 (Script),
# and nothing in the game steps 3D physics, so 3D stays off. File -> {key: value}.
PHYSICS_RULES = {
    'Physics2DSettings.asset': {'m_AutoSimulation': '1'},
    'DynamicsManager.asset': {'m_AutoSimulation': '0'},
}


# The export writes the game's productGUID as Unity 2022 does, a mapping of its four 32-bit words, which 2018.2
# doesn't read: the editor then made a new random one at every build, into the project's settings and the
# player's PlayerSettings, so no two builds were the same. Written in 2018's form, 32 hex digits, each word's
# from its lowest four bits up.
PRODUCT_GUID = re.compile(r'^  productGUID:\n((?:    data\[\d\]: \d+\n){4})', re.MULTILINE)


def product_guid(text: str):
    match = PRODUCT_GUID.search(text)
    if not match:
        sys.exit('ProjectSettings has no productGUID in the form the export writes (four data[] words)')
    words = [int(word) for word in re.findall(r': (\d+)', match[1])]
    digits = ''.join(f'{(word >> (4 * i)) & 15:x}' for word in words for i in range(8))
    return text[: match.start()] + f'  productGUID: {digits}\n' + text[match.end() :]


# The game's PlayerSettings, which neither AssetRipper nor UnityPy can read from a 6000.3 player (no type tree in
# globalgamemanagers, and the readers' own layout of it is older): the export has no ProjectSettings.asset. The
# template is a 2018.2 PlayerSettings with the game's company, product name and productGUID (read from the raw
# object: its first 16 bytes, then the two names), and Unity's defaults otherwise.
SETTINGS_TEMPLATE = Path(__file__).resolve().parent / 'templates' / 'ProjectSettings.asset'


def settings_overlay(exported: Path, platform: str):
    relative = Path('ProjectSettings') / 'ProjectSettings.asset'
    source = exported / relative if (exported / relative).exists() else SETTINGS_TEMPLATE
    text = source.read_text(encoding='utf-8')
    text = product_guid(text)
    for key, value in {**SETTING_RULES, **PLATFORM_SETTING_RULES.get(platform, {})}.items():
        text, count = re.subn(rf'^(  {key}:).*$', rf'\g<1> {value}', text, flags=re.MULTILINE)
        if count == 0:
            # Keys the source version no longer has; the file holds one PlayerSettings mapping.
            text = text.rstrip('\n') + f'\n  {key}: {value}\n'
        elif count > 1:
            sys.exit(f'ProjectSettings has {count} entries for {key}')
    overlay = {relative: text.encode('utf-8')}
    quality_rules = PLATFORM_QUALITY_RULES.get(platform, {})
    if quality_rules:
        relative = Path('ProjectSettings') / 'QualitySettings.asset'
        text = (exported / relative).read_text(encoding='utf-8')
        for key, value in quality_rules.items():
            # The levels' entries, indented under m_QualitySettings; the game has one level.
            text, count = re.subn(rf'^(    {key}:).*$', rf'\g<1> {value}', text, flags=re.MULTILINE)
            if count == 0:
                sys.exit(f'QualitySettings has no {key}')
        overlay[relative] = text.encode('utf-8')
    for name, rules in PHYSICS_RULES.items():
        relative = Path('ProjectSettings') / name
        text = (exported / relative).read_text(encoding='utf-8')
        for key, value in rules.items():
            text, count = re.subn(rf'^(  {key}:).*$', rf'\g<1> {value}', text, flags=re.MULTILINE)
            if count != 1:
                sys.exit(f'{name} has {count} entries for {key}')
        overlay[relative] = text.encode('utf-8')
    return overlay


NATIVE_PLUGIN_META = """fileFormatVersion: 2
guid: {guid}
PluginImporter:
  serializedVersion: 2
  iconMap: {{}}
  executionOrder: {{}}
  isPreloaded: 0
  isOverridable: 0
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {{}}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        CPU: x86_64
        OS: Windows
  - first:
      Standalone: Win64
    second:
      enabled: 1
      settings:
        CPU: AnyCPU
  userData:
  assetBundleName:
  assetBundleVariant:
"""


def native_plugin_overlay(game: Path):
    """AssetRipper exports managed code only; carry the game's 64-bit native plugins over (Rewired's
    DirectInput; not Steam's, which the stubbed Steamworks never loads) for Windows players."""
    source = game_data(game) / 'Plugins' / 'x86_64'
    folder = Path('Assets') / 'Plugins' / 'x86_64'
    overlay = folder_meta(folder)
    for dll in sorted(source.glob('*.dll')):
        if dll.stem.startswith('steam_api'):  # Steamworks is stubbed (pipeline.STUBBED_ON)
            continue
        overlay[folder / dll.name] = dll.read_bytes()
        overlay[meta_of(folder / dll.name)] = NATIVE_PLUGIN_META.format(guid=guid_for('native', dll.name)).encode()
    log('Native plugins: ' + ', '.join(p.name for p in overlay if p.suffix == '.dll'))
    return overlay


# Textures on the PS Vita. The game ships 2.8 GB of its 3.8 GB as uncompressed RGBA32 at 1080p sizes (a boss's
# sheet 3168x3552, backgrounds 1920 and wider); the PS Vita's screen is 960x544, and it has 256 MB of main and
# 128 MB of video memory. Each texture gets a PS Vita override: no larger than VITA_MAX_TEXTURE on its longer side,
# compressed (DXT5, or DXT1 without alpha). The builder (tools/builder/textures.py) resamples the image to that size
# and, as the PS Vita compresses only power-of-two textures, to the nearest power of two on each side; sprites keep
# their rects in the image's own pixels and take their UVs from it, so they draw at the same size.
# The game marks 156 textures readable (boss sheets among them, up to 4860x2630) but reads the pixels of none it
# ships (Mirror reads a texture it makes), so they get the same override. Textures the game shipped as Alpha8 (its
# TextMeshPro font atlases, the dithering noise) stay Alpha8, uncompressed, at most VITA_MAX_ALPHA8 on a side.
# On the console (Diag -rub-textures) the textures sit in video memory: the title had 71 MB of them and 40.8 MB of
# the 128 MB free, and GhostLevel had 123 MB and none free, with 18 s frames. So:
# - VITA_MAX_ALPHA8 is 2048: the fallback fonts loaded at the start, Korean (fusion-pixel 4096x4096) and Chinese
#   (Cubic_11, 8192 in the game), were 16 MB each. They are SDF atlases, which keep their distances when resampled;
#   the PS Vita's 544 lines are half the 1080p the game draws its text for.
# - Ruby's finishing moves on each boss (*Execution* sheets, 28 MB over the game) are referenced by her animations in
#   every fight, so a fight loaded every boss's; they get VITA_MAX_EXECUTION.
VITA_MAX_TEXTURE = 1024
VITA_MAX_ALPHA8 = 2048
VITA_MAX_EXECUTION = 512
# Caps on groups of textures, the first whose pattern matches the texture's path (Assets/..., no extension; case
# ignored) and is smaller than its size: (name for the log, pattern, longest side). tools/assess/memory_budget.py
# gives each level's texture memory with them; docs/performance.md (Memory) has why each is there.
VITA_TEXTURE_CAPS = [
    ('execution', r'execution[^/]*$', VITA_MAX_EXECUTION),
    # The witch's challenge-mode finishing move (ExecutionCutScene_Challenge, 6.45 s, also in MasterLevel and the
    # other witch levels) flips through 86 water-splash frames of up to 1514 pixels, 46 MB at 1024: made at 100
    # pixels a unit, twice the game's 50, so at 512 they are as fine as the game's own pixel art.
    ('water-splash', r'/T_Water_Splash_[^/]*$', 512),
]
# Font atlases' caps by texture GUID (perf_rules.font_atlas_caps; texture_overlay fills it).
FONT_ATLAS_CAPS = {}
# RUB_DXT1A (common.BUILD_SWITCHES): {'on': bool}, texture_overlay sets it. On, textures whose alpha is only 0 or 255
# (perf_rules.binary_alpha) get the format DXT1, which the builder writes with one-bit alpha (tools/builder/bc1a.py).
DXT1A = {}
DXT1 = 10
ALPHA8 = 1
PSP2_OVERRIDE = """  - serializedVersion: 2
    buildTarget: PSP2
    maxTextureSize: {size}
    resizeAlgorithm: 0
    textureFormat: -1
    textureCompression: 1
    compressionQuality: 50
    crunchedCompression: 0
    allowsAlphaSplitting: 0
    overridden: 1
    androidETC2FallbackOverride: 0
"""
PLATFORM_SETTINGS = re.compile(r'^  platformSettings:\n((?:  - .*\n(?:    .*\n)*)*)', re.MULTILINE)
MAX_TEXTURE_SIZE = re.compile(r'^  maxTextureSize: (\d+)$', re.MULTILINE)
TEXTURE_FORMAT = re.compile(r'^  textureFormat: (-?\d+)$', re.MULTILINE)


def texture_overlay(exported: Path, overlay: dict, platform: str):
    """The PS Vita's texture size and compression for every texture (see VITA_MAX_TEXTURE)."""
    if platform != 'vita':
        return {}
    result, alpha8, capped = {}, 0, collections.Counter()
    metas = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.meta' or relative.suffixes[-2:-1] not in (['.png'], ['.jpg'], ['.tga']):
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        if 'TextureImporter:' in text:
            metas[path] = text
    import perf_rules  # memperf: the smooth textures' sizes, measured in parallel first (perf_rules.smooth_factor)

    FONT_ATLAS_CAPS.clear()
    FONT_ATLAS_CAPS.update(perf_rules.font_atlas_caps(exported, overlay))
    DXT1A['on'] = build_switches('vita', ('project',))['RUB_DXT1A'] == 'on'

    jobs = [smooth_job(exported / path.with_suffix(''), text, vita_texture(path.with_suffix('').as_posix(), text)[0]) for path, text in metas.items()]
    perf_rules.prepare_smooth([job for job in jobs if job])
    if DXT1A.get('on'):
        perf_rules.prepare_binary([exported / path.with_suffix('') for path, text in metas.items() if smooth_job(exported / path, text, 1)])
    for path, text in metas.items():
        settings = PLATFORM_SETTINGS.search(text)
        if not settings or 'buildTarget: PSP2' in settings[1]:
            sys.exit(f'{path}: a TextureImporter whose platformSettings texture_overlay cannot read')
        size, kind, cap = vita_texture(path.with_suffix('').as_posix(), text, exported / path.with_suffix(''))
        if kind == 'alpha8':
            alpha8 += 1
            override = PSP2_OVERRIDE.format(size=size).replace('textureFormat: -1', f'textureFormat: {ALPHA8}')
            override = override.replace('textureCompression: 1', 'textureCompression: 0')
        else:
            override = PSP2_OVERRIDE.format(size=size)
            if kind == 'raw':
                override = override.replace('textureCompression: 1', 'textureCompression: 0')
            elif kind == 'dxt1a':  # DXT1 asked for an image with alpha: the builder writes one-bit alpha (bc1a.py)
                override = override.replace('textureFormat: -1', f'textureFormat: {DXT1}')
                capped['dxt1a'] += 1
        if cap:
            capped[cap] += 1
        text = text[: settings.end()] + override + text[settings.end() :]
        result[path] = text.encode('utf-8')
    log(
        f'Textures: {len(result) - alpha8} at most {VITA_MAX_TEXTURE} and compressed on the PS Vita (capped: '
        + (', '.join(f'{n} {name}' for name, n in sorted(capped.items())) or 'none')
        + f'); {alpha8} Alpha8 at most {VITA_MAX_ALPHA8}'
    )
    return result


def vita_texture(path: str, text: str, image: Path = None):
    """(longest side, 'dxt' | 'dxt1a' | 'alpha8' | 'raw', the cap that made it smaller or None) of the PS Vita's override for the
    texture at path (project-relative, no extension) with importer meta text (the game's settings): VITA_TEXTURE_CAPS,
    then, given the image file, perf_rules' smooth textures ('smooth/<factor>'). tools/assess/memory_budget.py calls
    this too, for each level's memory with these caps."""
    game_format = TEXTURE_FORMAT.search(text)
    cap = None
    if game_format and int(game_format[1]) == ALPHA8:
        size, kind = VITA_MAX_ALPHA8, 'alpha8'
        guid = re.search(r'^guid: ([0-9a-f]{32})', text, re.MULTILINE)
        if guid and FONT_ATLAS_CAPS.get(guid[1], size) < size:  # perf_rules.font_atlas_caps
            size, cap = FONT_ATLAS_CAPS[guid[1]], 'font'
    else:
        size = min(VITA_MAX_TEXTURE, int(MAX_TEXTURE_SIZE.search(text)[1]) if MAX_TEXTURE_SIZE.search(text) else 2048)
        # Cubemaps stay uncompressed (the builder writes RGB24/RGBA32 ones only): the one there is, Unity's default
        # skybox, is 6 faces of a few KB in a 2D game.
        kind = 'raw' if re.search(r'^  textureShape: 2$', text, re.MULTILINE) else 'dxt'
    for name, pattern, limit in VITA_TEXTURE_CAPS:
        if limit < size and re.search(pattern, path, re.IGNORECASE):
            size, cap = limit, name
            break
    job = smooth_job(image, text, size) if image is not None else None
    if job:
        import perf_rules

        factor = perf_rules.smooth_factor(*job)
        if factor > 1:
            size, cap = size // factor, f'smooth/{factor}'
            if factor >= 4:
                kind = 'raw'
        if kind == 'dxt' and DXT1A.get('on') and perf_rules.binary_alpha(image):
            kind = 'dxt1a'
    return size, kind, cap


def smooth_job(image: Path, text: str, size: int):
    """(image, size, point filter) to measure for perf_rules.smooth_factor, or None: compressed textures only."""
    game_format = TEXTURE_FORMAT.search(text)
    if (game_format and int(game_format[1]) == ALPHA8) or re.search(r'^  textureShape: 2$', text, re.MULTILINE):
        return None
    filter_mode = re.search(r'^    filterMode: (-?\d+)$', text, re.MULTILINE)
    return image, size, bool(filter_mode and filter_mode[1] == '0')


# Components of classes Unity 2018.2 doesn't have, taken out of the scenes and prefabs: 330, ParticleSystemForceField
# (2018.3), which three scenes use to pull particles about (BloodSea, EndingSea, GhostLevel). Each one's document
# goes, its entry in its GameObject's m_Component, and every reference to it (the particle systems' external forces
# lists) points at nothing.
REMOVED_CLASSES = {330: 'ParticleSystemForceField'}
DOCUMENT = re.compile(r'^--- !u!(\d+) &(-?\d+)[^\n]*\n(?:(?!--- ).*\n?)*', re.MULTILINE)


def removed_class_overlay(exported: Path, overlay: dict):
    """The scenes and prefabs without the components of REMOVED_CLASSES."""
    result, removed = {}, collections.Counter()
    heads = tuple(f'--- !u!{cid} &'.encode() for cid in REMOVED_CLASSES)
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix not in ('.unity', '.prefab'):
            continue
        path = Path('Assets') / relative
        data = current_bytes(exported, overlay, path)
        if not any(head in data for head in heads):
            continue
        text = data.decode('utf-8')
        ids = set()

        def drop(match):
            if int(match[1]) not in REMOVED_CLASSES:
                return match[0]
            ids.add(match[2])
            removed[REMOVED_CLASSES[int(match[1])]] += 1
            return ''

        text = DOCUMENT.sub(drop, text)
        for file_id in ids:
            text = re.sub(rf'^  - component: {{fileID: {file_id}}}\n', '', text, flags=re.MULTILINE)
            text = re.sub(rf'{{fileID: {file_id}}}', '{fileID: 0}', text)
        result[path] = text.encode('utf-8')
    log('Removed components: ' + (', '.join(f'{n} {name}' for name, n in sorted(removed.items())) or 'none'))
    return result


# VideoPlayers. The PS Vita's 2018.2 player has no VideoPlayer (class 328): loading one logged "Could not produce
# class with ID 328" and left a null where the game's scripts expect it (the three core prefabs each have one, for the
# skill book's and tutorials' demo videos and the title's trailer). Each becomes RubCompat's VideoPlayer
# (compat/Video.cs), which the rewriter sends the game's calls to, with the fields it reads. Its clip is left out
# for now: the videos (VP8 WebM, 6 to 91 MB) aren't converted yet (Crow Country's video_rules.py turns videos into
# frame atlases), so the players show nothing.
VIDEO_FIELDS = (
    'm_TargetTexture',
    'm_RenderMode',
    'm_Looping',
    'm_PlayOnAwake',
    'm_PlaybackSpeed',
    'm_AudioOutputMode',
    'm_TargetAudioSources',
    'm_DirectAudioVolumes',
)
VIDEO_PLAYER = re.compile(r'^--- !u!328 &(-?\d+)([^\n]*)\n(?:(?!--- ).*\n?)*', re.MULTILINE)
COMPONENT_HEADER = ('m_ObjectHideFlags', 'm_CorrespondingSourceObject', 'm_PrefabInternal', 'm_GameObject', 'm_Enabled')
COMPONENT_FIELD = re.compile(r'^  (\w+):(.*)\n((?:  - .*\n)*)', re.MULTILINE)


def script_file_id(namespace: str, name: str):
    """The fileID of a script class in a managed plugin: the first four bytes of MD4("s" + three NULs + namespace +
    name), little-endian."""
    import struct

    from Crypto.Hash import MD4

    return struct.unpack('<i', MD4.new(('s' + '\0' * 3 + namespace + name).encode()).digest()[:4])[0]


def video_player_overlay(exported: Path, overlay: dict):
    """The scenes and prefabs with each VideoPlayer as RubCompat's (see VIDEO_FIELDS)."""
    result, replaced = {}, 0
    script = script_file_id('RubCompat', 'UnityEngine_Video_VideoPlayer')
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix not in ('.unity', '.prefab'):
            continue
        path = Path('Assets') / relative
        data = current_bytes(exported, overlay, path)
        if b'--- !u!328 &' not in data:
            continue

        def replace(m):
            # A field's value: the rest of its line, and the items of a list on the lines below.
            fields = {key: value + ('\n' + items.rstrip('\n') if items else '') for key, value, items in COMPONENT_FIELD.findall(m[0])}
            lines = [f'--- !u!114 &{m[1]}{m[2]}', 'MonoBehaviour:']
            lines += [f'  {key}:{fields[key]}' for key in COMPONENT_HEADER if key in fields]
            lines += [
                '  m_EditorHideFlags: 0',
                f'  m_Script: {{fileID: {script}, guid: {COMPAT_GUID}, type: 3}}',
                '  m_Name: ',
                '  m_EditorClassIdentifier: ',
                '  m_VideoClip: {fileID: 0}',
            ]
            lines += [f'  {key}:{fields[key]}' for key in VIDEO_FIELDS if key in fields]
            return '\n'.join(lines) + '\n'

        text, count = VIDEO_PLAYER.subn(replace, data.decode('utf-8'))
        replaced += count
        result[path] = text.encode('utf-8')
    log(f'VideoPlayers: {replaced} replaced with RubCompat\'s, without their clips')
    expect(replaced, 32, 'VideoPlayers replaced with RubCompat scripts')
    return result


# FMOD for Unity's settings. Its Platform objects are sub-assets of Resources/FMODStudioSettings.asset in the game,
# and RuntimeManager finds them with Resources.LoadAll<Platform>("FMODStudioSettings"); the export writes each as an
# asset of its own (FMODStudioSettingsPlatform*.asset), so the player found none, the current platform was null and
# FMOD's initialisation threw a NullReferenceException ("[FMOD] Initialization failed"), again on every access to
# RuntimeManager. The settings get them back as sub-assets, fileIDs FMOD_PLATFORM_FILE_ID + 2 * n.
FMOD_SETTINGS = Path('Assets') / 'Resources' / 'FMODStudioSettings.asset'
FMOD_PLATFORM_FILE_ID = 11400002
FMOD_PLATFORM_REF = re.compile(r'^  - \{fileID: 11400000, guid: ([0-9a-f]{32}), type: 2\}$', re.MULTILINE)


def fmod_settings_overlay(exported: Path, overlay: dict):
    """FMODStudioSettings.asset with its Platforms as sub-assets (see FMOD_SETTINGS)."""
    text = current_text(exported, overlay, FMOD_SETTINGS)
    listed = re.search(r'^  Platforms:\n((?:  - .*\n)*)', text, re.MULTILINE)
    guids = FMOD_PLATFORM_REF.findall(listed[1]) if listed else []
    paths = {}
    for meta in (exported / 'Assets' / 'Resources').glob('*.asset.meta'):
        found = re.search(r'^guid: ([0-9a-f]{32})$', meta.read_text(encoding='utf-8'), re.MULTILINE)
        if found and found[1] in guids:
            paths[found[1]] = Path('Assets') / 'Resources' / meta.name.removesuffix('.meta')
    docs, ids = [], {}
    for n, guid in enumerate(guids):
        if guid not in paths:
            sys.exit(f'fmod_settings_overlay: no asset in Resources for the FMOD platform {guid}')
        ids[guid] = FMOD_PLATFORM_FILE_ID + 2 * n
        body = current_text(exported, overlay, paths[guid]).split('--- !u!114 &11400000\n', 1)[1]
        docs.append(f'--- !u!114 &{ids[guid]}\n{body}')
    text = FMOD_PLATFORM_REF.sub(lambda m: f'  - {{fileID: {ids[m[1]]}}}' if m[1] in ids else m[0], text)
    text = text.rstrip('\n') + '\n' + ''.join(d if d.endswith('\n') else d + '\n' for d in docs)
    log(f'FMOD settings: {len(docs)} platforms as sub-assets of {FMOD_SETTINGS.name}')
    expect(len(docs), 13, 'FMOD platforms made sub-assets of the settings')
    return {FMOD_SETTINGS: text.encode('utf-8')}


# Plain YAML scalars the export writes unquoted that start with an indicator character, which no YAML reader takes
# as a plain value: Corridor3's GameObject "|FakePlace" (`m_Name: |FakePlace` reads as a broken block scalar). Each
# is written single-quoted. A block scalar's own header (`|`, `|-`, `>2`, ...) is left alone.
INDICATOR_SCALAR = re.compile(rb'^( *[A-Za-z_][A-Za-z0-9_]*: )([|>@`%][^ \r\n+0-9-][^\r\n]*)$', re.MULTILINE)
INDICATOR_BYTES = (b': |', b': >', b': @', b': `', b': %')
YAML_SUFFIXES = {'.unity', '.prefab', '.asset', '.anim', '.controller', '.overrideController', '.mat', '.playable', '.mask'}


def yaml_scalar_overlay(exported: Path, overlay: dict):
    """The exported YAML with INDICATOR_SCALAR values quoted."""
    result, quoted = {}, 0
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix not in YAML_SUFFIXES:
            continue
        path = Path('Assets') / relative
        data = current_bytes(exported, overlay, path)
        if not any(marker in data for marker in INDICATOR_BYTES):
            continue

        def quote(match):
            nonlocal quoted
            quoted += 1
            return match[1] + b"'" + match[2].replace(b"'", b"''") + b"'"

        new = INDICATOR_SCALAR.sub(quote, data)
        if new != data:
            result[path] = new
    log(f'YAML: {quoted} scalars starting with an indicator quoted in {len(result)} files')
    return result

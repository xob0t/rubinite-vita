"""fonts: the Chinese, Japanese and Korean TextMeshPro fonts' full atlases load only for the languages that need them
(docs/performance.md, Memory).

The game draws all its text but a few titles in Cubic_11_1 (5385 TextMeshPro texts, in every language), a Chinese
pixel font, whose fallbacks are the Korean fusion-pixel, SILVER's Cyrillic set, NotoSansCJKTC and NotJamOldStyle11.
Nothing swaps fonts on a language change (I2 Localization has no font terms): English is drawn through the Chinese
font, which has no Latin letters, so its letters come from the fallbacks and its spaces, quotes, brackets, + _ ... and
em dashes from Cubic itself. So each scene loads Cubic's 8192 atlas and fusion's 4096 one, 4 MB each at the PS Vita's
2048, whatever the language.

For each such font (CJK_FONTS) the rule writes, on every platform:
- The font asset the scenes reference (same file, same GUID), cut down to the glyphs a light language can draw: the
  font's characters that the light languages' text (below) uses, and those another font could otherwise answer for
  (see after_chars). Its atlas (same file and GUID) holds those glyphs only, each copied with its surroundings from
  the game's atlas to a place that keeps its position modulo the PS Vita's downscale factor, so the builder's resampling
  gives the glyphs the same texels as in the full atlas; the PS Vita override keeps the full atlas's factor. The
  materials on that atlas get its size (_TextureWidth/_TextureHeight, which the shaders' underlay offsets read).
- The game's font asset, atlas and material, renamed '<name> Full', in Assets/Resources/RubFonts.
- Assets/Resources/RubFonts/fonts.txt for RubCompat.Fonts (compat/Fonts.cs): the full fonts in the order they go in
  TextMeshPro's global fallback list (TMP_Settings.fallbackFontAssets), each language's code, name and the full fonts
  it needs, and the characters only each full font has (for the missing-glyph safety net).
At run time RubCompat.Fonts, called first in I2's LocalizationManager.SetLanguageAndCode (rewriter/Fonts.cs; the game's
options menu, I2's startup language), loads the full fonts the language needs from Resources and adds them to the
global fallback list, where TextMeshPro looks after a text's own font and its fallbacks. A character outside the cut
font is in no other font (that is what the cut keeps), so it is found in its full font, drawn with the same glyph: a
Chinese text draws as before. The full fonts stay loaded until the player quits. A character found nowhere calls
RubCompat.Fonts.Missing (TMP_Text.DoMissingGlyphCallback, rewriter/Fonts.cs), which loads the full font that has it,
if any, and redraws the text a frame later.

Light text: what a language whose text the cut fonts draw (all but zh-TW, zh-CN, ja and ko, as the game's data has
it; HEAVY_GLYPHS decides) can show: its translations, with I2's fallback for an empty one (a language of the same
base code, then the first enabled one with a translation) and TermWithFilter's (zh-TW); the languages' names; every
TextMeshPro text in a scene or prefab (a Localize text's own too: it shows before its Localize runs, or when its term
has no translation), and their prefab instances' texts; dialogue sentences given as text (TermWithFilter termType 0,
ChoiceNode words); the credits' names and titles (CreditRollSection shows the Chinese names in every language); the punctuation and symbols in the game's code's
strings (its Chinese strings are debug panels and logs); and the characters TextMeshPro draws itself (MISSING_GLYPH,
the ellipsis).
"""

import collections
import json
import re
import sys
from pathlib import Path

from asset_rules import current_bytes, current_text, script_file_id
from common import build_switches, folder_meta, game_data, guid_for, listing, log, meta_of, scan, stable_meta

# The fonts cut down, by m_Name, in the order of the global fallback list their full fonts go in. NotoSansCJKTC (157
# characters, 1 MB) isn't: the light text uses 140 of them.
CJK_FONTS = ['Cubic_11_1', 'fusion-pixel-12px-monospaced-ko SDF']
FOLDER = Path('Assets') / 'Resources' / 'RubFonts'
RESOURCE = 'RubFonts'  # Resources.Load path of FOLDER
DATA = FOLDER / 'fonts.txt'
I2_SOURCE = Path('Assets') / 'Resources' / 'I2Languages.asset'
# A language whose text needs more glyphs than this from the full fonts is heavy: its full fonts load with it. The
# light ones need none today (the cut fonts have their characters); a few would mean an incomplete translation
# falling back to Chinese, which the cut fonts then take in instead.
HEAVY_GLYPHS = 64
# TextMeshPro's own characters: the missing glyph (TMP_Settings.missingGlyphCharacter 0: U+25A1), the overflow
# ellipsis, space and no-break space.
MISSING_GLYPH = 0x25A1
TMP_CHARS = {MISSING_GLYPH, 0x2026, 0x20, 0xA0}
# Ideographs, kana and hangul: the game's code strings that have them are its debug panels and logs.
SCRIPT_RANGES = [(0x2E80, 0x2FDF), (0x3040, 0x30FF), (0x3100, 0x312F), (0x3400, 0x4DBF), (0x4E00, 0x9FFF),
                 (0xAC00, 0xD7AF), (0x1100, 0x11FF), (0x3130, 0x318F), (0xF900, 0xFAFF)]  # fmt: skip
# The assemblies whose strings the game shows (TextMeshPro's own are its error messages).
CODE_ASSEMBLIES = ['Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll', 'Febucci.TextAnimator.Runtime.dll']
YAML = {'.unity', '.prefab', '.asset', '.playable'}
LOCALIZE_SCRIPT = f'fileID: {script_file_id("I2.Loc", "Localize")}, guid: '
DOCUMENT = re.compile(r'^--- !u!\d+ &(-?\d+).*$', re.MULTILINE)
GAME_OBJECT = re.compile(r'^  m_GameObject: \{fileID: (-?\d+)', re.MULTILINE)
# Display strings in data (any indent): dialogue given as text, choices, credits.
SENTENCE = re.compile(r'^([ -]*)termType: 0\n\s*term: [^\n]*\n\s*sentence: ', re.MULTILINE)
DISPLAY_KEY = re.compile(r'^[ -]*(?:words|nameChinese|nameEnglish|titleChinese|titleEnglish): ', re.MULTILINE)
TEXT_MODIFICATION = re.compile(r'^\s*propertyPath: m_text\n\s*value: ', re.MULTILINE)


def in_scripts(c: int) -> bool:
    return any(lo <= c <= hi for lo, hi in SCRIPT_RANGES)


# ---------------------------------------------------------------- YAML


def scalar_at(text: str, start: int) -> str:
    """The YAML scalar that starts at text[start] (after 'key: '), decoded: plain, single- or double-quoted, over
    as many lines as it takes."""
    import yaml

    line_start = text.rfind('\n', 0, start) + 1
    indent = len(text[line_start:start]) - len(text[line_start:start].lstrip(' -'))
    quote = text[start : start + 1]
    if quote == '"':
        i = start + 1
        while i < len(text) and text[i] != '"':
            i += 2 if text[i] == '\\' else 1
        raw = text[start : i + 1]
    elif quote == "'":
        i = start + 1
        while i < len(text):
            if text[i] == "'" and text[i + 1 : i + 2] != "'":
                break
            i += 2 if text[i] == "'" else 1
        raw = text[start : i + 1]
    else:  # plain: the line, and the lines indented under it
        end = text.find('\n', start)
        end = len(text) if end < 0 else end
        while end < len(text):
            following = text.find('\n', end + 1)
            following = len(text) if following < 0 else following
            line = text[end + 1 : following]
            if not line.strip() or len(line) - len(line.lstrip(' ')) <= indent or line.lstrip().startswith('- '):
                break
            end = following
        raw = text[start:end]
    if not raw:
        return ''
    try:
        value = yaml.load('x: ' + raw, Loader=yaml.CBaseLoader)['x']
    except yaml.YAMLError:
        return raw
    return value if isinstance(value, str) else ''


def block(text: str, key: str):
    """(start, end) of a top-level key's lines in a Unity YAML document (the key's line and those under it)."""
    found = re.search(rf'^  {key}:.*\n', text, re.MULTILINE)
    if not found:
        sys.exit(f'font_rules: no {key} in a font asset')
    end = found.end()
    following = re.compile(r'^  [A-Za-z_]', re.MULTILINE).search(text, end)
    return found.start(), following.start() if following else len(text)


def scan_file(path: Path):
    """The text a YAML file can show: {'free': characters of texts no Localize term replaces, 'localized': [[term,
    characters]] of those with a Localize term, 'data': characters of display strings}. JSON for common.scan."""
    data = path.read_bytes()
    if not any(m in data for m in (b'm_text:', b'sentence:', b'words:', b'nameChinese:', b'titleChinese:')):
        return None
    text = data.decode('utf-8', errors='replace')
    free, localized, shown = set(), [], set()
    if '\n  m_text: ' in text:
        parts = DOCUMENT.split(text)
        bodies = parts[2::2]
        terms = {}  # GameObject fileID: Localize's term
        for body in bodies:
            if LOCALIZE_SCRIPT in body:
                go = GAME_OBJECT.search(body)
                term = re.search(r'^  mTerm: ', body, re.MULTILINE)
                if go and term:
                    terms[go[1]] = scalar_at(body, term.end())
        for body in bodies:
            found = re.search(r'^  m_text: ', body, re.MULTILINE)
            if not found or 'm_fontAsset:' not in body:
                continue
            value = scalar_at(body, found.end())
            go = GAME_OBJECT.search(body)
            term = terms.get(go[1]) if go else None
            if term:
                localized.append([term, ''.join(sorted(set(value)))])
            else:
                free.update(value)
    for match in TEXT_MODIFICATION.finditer(text):
        free.update(scalar_at(text, match.end()))
    for pattern in (SENTENCE, DISPLAY_KEY):
        for match in pattern.finditer(text):
            shown.update(scalar_at(text, match.end()))
    return {'free': ''.join(sorted(free)), 'localized': localized, 'data': ''.join(sorted(shown))}


# ---------------------------------------------------------------- fonts


class Font:
    """A TextMeshPro font asset of the export."""

    def __init__(self, path: Path, text: str, guid: str):
        self.path, self.text, self.guid = path, text, guid
        self.name = re.search(r'^  m_Name: (.*)$', text, re.MULTILINE)[1].strip()
        self.fallbacks = re.findall(r'guid: ([0-9a-f]{32})', text[slice(*block(text, 'm_FallbackFontAssetTable'))])
        self.atlas_guids = re.findall(r'guid: ([0-9a-f]{32})', text[slice(*block(text, 'm_AtlasTextures'))])
        material = re.search(r'^  m_Material: \{fileID: \d+, guid: ([0-9a-f]{32})', text, re.MULTILINE)
        self.material_guid = material[1] if material else None
        self.width = int(re.search(r'^  m_AtlasWidth: (\d+)$', text, re.MULTILINE)[1])
        self.height = int(re.search(r'^  m_AtlasHeight: (\d+)$', text, re.MULTILINE)[1])
        self.padding = int(re.search(r'^  m_AtlasPadding: (\d+)$', text, re.MULTILINE)[1])
        characters = text[slice(*block(text, 'm_CharacterTable'))]
        self.chars = {
            int(u): int(g) for u, g in re.findall(r'm_Unicode: (\d+)\n\s*m_GlyphIndex: (\d+)', characters)
        }


def tmp_fonts(exported: Path, overlay: dict):
    """{guid: Font} of the export's TextMeshPro font assets."""
    fonts = {}
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.asset':
            continue
        with open(exported / 'Assets' / relative, 'rb') as f:
            head = f.read(2000)
        if b'm_FaceInfo:' not in head or b'm_Script:' not in head:
            continue
        path = Path('Assets') / relative
        text = current_text(exported, overlay, path)
        if 'm_CharacterTable:' not in text:
            continue
        guid = re.search(r'^guid: ([0-9a-f]{32})', current_text(exported, overlay, meta_of(path)), re.MULTILINE)[1]
        fonts[guid] = Font(path, text, guid)
    return fonts


def search_order(guid: str, fonts: dict, seen=None):
    """The fonts TextMeshPro searches for a character of a text in this font: the font, then each fallback with its
    own fallbacks, depth first (TMP_FontAssetUtilities), each once."""
    seen = set() if seen is None else seen
    if guid in seen or guid not in fonts:
        return []
    seen.add(guid)
    order = [guid]
    for fallback in fonts[guid].fallbacks:
        order += search_order(fallback, fonts, seen)
    return order


def after_chars(guid: str, fonts: dict, default_font: str):
    """The characters a font's cut must keep so that no text draws one of them from another font instead: those of the
    fonts searched after it for any text (every font may be a text's own), of the full fonts before it in the global
    fallback list, and of TextMeshPro's default font (searched after the global list: a character cached from it into
    a text's font would stay drawn from it after a language change)."""
    name = fonts[guid].name
    others = set()
    for root in fonts:
        order = search_order(root, fonts)
        if guid in order:
            others.update(order[order.index(guid) + 1 :])
    others.update(g for g in fonts if fonts[g].name in CJK_FONTS[: CJK_FONTS.index(name)])
    others.update(search_order(default_font, fonts))
    others.discard(guid)
    return set().union(*(fonts[g].chars.keys() for g in others)) if others else set()


# ---------------------------------------------------------------- text


def i2_languages(exported: Path, overlay: dict):
    """([(code, name)] of the enabled languages, {code: characters its text can show})."""
    import yaml

    text = current_text(exported, overlay, I2_SOURCE)
    text = re.sub(r'^--- !u!.*$', '---', text, flags=re.MULTILINE)
    text = re.sub(r'^%TAG.*$', '', text, flags=re.MULTILINE)
    source = next(yaml.load_all(text, Loader=yaml.CBaseLoader))['MonoBehaviour']['mSource']  # noqa: S506 (BaseLoader: strings only)
    languages = source['mLanguages']
    enabled = [i for i, lang in enumerate(languages) if int(lang.get('Flags') or 0) & 1 == 0]
    codes = [lang['Code'] or lang['Name'] for lang in languages]
    zh_tw = next((i for i, code in enumerate(codes) if code.strip().lower() == 'zh-tw'), None)
    shown = {codes[i]: set() for i in enabled}
    for term in source['mTerms']:
        values = term.get('Languages') or []

        def value(i, values=values):
            return values[i] if i < len(values) and values[i] else ''

        for i in enabled:
            if value(i):
                shown[codes[i]].update(value(i))
                continue
            # I2's fallback (LanguageSourceData.TryGetFallbackTranslation): an enabled language of the same base code,
            # then the first enabled one with a translation; and TermWithFilter's, zh-TW.
            base = codes[i].split('-')[0]
            same = [j for j in enabled if j != i and codes[j].startswith(base)]
            rest = [j for j in enabled if j != i and not codes[j].startswith(base)]
            fallback = next((value(j) for j in same + rest if value(j)), '')
            shown[codes[i]].update(fallback)
            if zh_tw is not None:
                shown[codes[i]].update(value(zh_tw))
    terms = {term['Term'] for term in source['mTerms']}
    chars = {c: {ord(x) for x in s} for c, s in shown.items()}
    return [(codes[i], languages[i]['Name']) for i in enabled], chars, terms


def code_strings(game: Path, skip=()):
    """The characters of the game's code's string literals (the assemblies' #US heaps), but those of the strings that
    start with one of skip."""
    import dnfile

    found = set()
    for name in CODE_ASSEMBLIES:
        path = game_data(game) / 'Managed' / name
        if not path.exists():
            continue
        heap = dnfile.dnPE(str(path)).net.user_strings
        raw = heap.get_data_at_offset(0, heap.sizeof())
        i = 1
        while i < len(raw):
            b = raw[i]
            if b & 0x80 == 0:
                n, i = b, i + 1
            elif b & 0xC0 == 0x80:
                n, i = ((b & 0x3F) << 8) | raw[i + 1], i + 2
            else:
                n, i = ((b & 0x1F) << 24) | (raw[i + 1] << 16) | (raw[i + 2] << 8) | raw[i + 3], i + 4
            if n:
                literal = raw[i : i + n - 1].decode('utf-16-le', errors='ignore')
                if not literal.startswith(tuple(skip)):
                    found.update(literal)
            i += n
    return {ord(c) for c in found}


def light_text(exported: Path, overlay: dict, game: Path):
    """(characters any light language can show besides its translations, [(code, name)], {code: characters})."""
    languages, shown, terms = i2_languages(exported, overlay)
    files = scan('fonts', exported / 'Assets', lambda r: r.suffix in YAML and r.name != I2_SOURCE.name, scan_file,
                 version='1', processes=True)  # fmt: skip
    base = set(TMP_CHARS)
    localized = 0
    for result in files.values():
        if not result:
            continue
        base.update(map(ord, result['free'] + result['data']))
        # A Localize text's own text too (its term's translation replaces it on enable, but one with no translation
        # keeps it, and a text regenerated before its Localize ran shows it): 256 glyphs more of Cubic.
        for term, chars in result['localized']:
            localized += term in terms
            base.update(map(ord, chars))
    for _, name in languages:
        base.update(map(ord, name))
    base.update(c for c in code_strings(game) if not in_scripts(c))
    return base, languages, shown, localized


# ---------------------------------------------------------------- atlases


def vita_factor(meta_text: str, side: int):
    """The PS Vita's downscale of an atlas: its side over the override's maxTextureSize (1 without one)."""
    found = re.search(r'buildTarget: PSP2\n    maxTextureSize: (\d+)', meta_text)
    return max(1, side // int(found[1])) if found and int(found[1]) < side else 1


def pack(blocks: list):
    """(width, height, {key: (x, top)}) of a power-of-two atlas holding the blocks ((key, width, height)),
    shelf-packed from the top: the smallest area found, the squarer of two the same."""
    best = None
    tallest_first = sorted(blocks, key=lambda b: (-b[2], -b[1]))
    widest = max(b[1] for b in blocks)
    width = 16
    while width <= 16384:
        if width >= widest:
            places, x, top, shelf = {}, 0, 0, 0
            for key, w, h in tallest_first:
                if x + w > width:
                    x, top, shelf = 0, top + shelf, 0
                places[key] = (x, top)
                x, shelf = x + w, max(shelf, h)
            height = 1 << max(4, (top + shelf - 1).bit_length())
            area = (width * height, abs(width - height))
            if height <= 16384 and (best is None or area < (best[0] * best[1], abs(best[0] - best[1]))):
                best = (width, height, places)
        width *= 2
    return best


def resample(rgba, width: int, height: int):
    """The image (top row first) at width x height as the builder resamples it (tools/builder/textures.resample:
    Lanczos on premultiplied alpha)."""
    import numpy as np
    from PIL import Image

    image = Image.fromarray(np.ascontiguousarray(rgba), 'RGBA').convert('RGBa')
    return np.asarray(image.resize((width, height), Image.Resampling.LANCZOS).convert('RGBA'))


def cut_font(font: Font, keep: set, image, factor: int):
    """(font asset text, atlas image, its width, its height, glyphs kept) of the font cut down to the characters in
    keep. image: the game's atlas (RGBA, top row first); factor: the PS Vita's downscale of it (1 elsewhere). The cut
    atlas is at the size the builder stores the game's at, its texels those of the game's atlas resampled as the
    builder does (which then leaves it as it is), while the font asset keeps the game's units, factor times that, in
    which TextMeshPro reckons the glyphs' UVs (rect / m_AtlasWidth) and the materials their _TextureWidth."""
    import numpy as np

    chars = {u: g for u, g in font.chars.items() if u in keep}
    table_start, table_end = block(font.text, 'm_GlyphTable')
    entries = re.split(r'(?m)^(?=  - m_Index: )', font.text[table_start:table_end])
    header, entries = entries[0], entries[1:]
    rect = re.compile(r'(m_GlyphRect:\n\s*m_X: )(\d+)(\n\s*m_Y: )(\d+)(\n\s*m_Width: )(\d+)(\n\s*m_Height: )(\d+)')
    wanted = set(chars.values())
    glyphs = {}
    for entry in entries:
        index = int(re.match(r'  - m_Index: (\d+)', entry)[1])
        if index in wanted:
            found = rect.search(entry)
            glyphs[index] = (entry, *(int(found[i]) for i in (2, 4, 6, 8)))
    height, width = image.shape[:2]
    if (font.width, font.height) != (width, height) or width % factor or height % factor:
        sys.exit(f'font_rules: {font.name} says its atlas is {font.width}x{font.height}, the image is {width}x{height}')
    stored = resample(image, width // factor, height // factor) if factor > 1 else image
    sh, sw = stored.shape[:2]
    # Each glyph's block, in stored texels (y from the bottom, as the font asset's): the texels bilinear filtering
    # reads for its quad (floor(u * size - 0.5) and the next), which TextMeshPro draws around the rect by the material's
    # padding and the bold style's, together at most the gradient scale, the atlas padding + 1 (TextMeshProUGUI's
    # GenerateTextMesh caps them there; ShaderUtilities.GetPadding alone is at most the gradient scale + 1.25): extent
    # covers both. Neighbours are 2 * extent apart at least, further than in the game's atlas (2 * padding), so a
    # material's underlay offset reads no more of them than in the game. Texels off the game's atlas repeat its edge,
    # as the sampler clamps there.
    extent = font.padding + 3
    blocks, spans = [], {}
    for index, (_, x, y, w, h) in glyphs.items():
        x0 = int(np.floor((x - extent) / factor - 0.5))
        y0 = int(np.floor((y - extent) / factor - 0.5))
        x1 = int(np.floor((x + w + extent) / factor - 0.5)) + 2
        y1 = int(np.floor((y + h + extent) / factor - 0.5)) + 2
        spans[index] = (x0, y0, x1, y1)
        blocks.append((index, x1 - x0, y1 - y0))
    if not blocks:
        blocks, spans = [(-1, 1, 1)], {-1: (0, 0, 1, 1)}
    lite_w, lite_h, places = pack(blocks)
    lite = np.zeros((lite_h, lite_w, image.shape[2]), dtype=image.dtype)
    new_entries = []
    for index, (x0, y0, x1, y1) in spans.items():
        px, top = places[index]
        rows = np.clip(np.arange(sh - y1, sh - y0), 0, sh - 1)
        cols = np.clip(np.arange(x0, x1), 0, sw - 1)
        lite[top : top + y1 - y0, px : px + x1 - x0] = stored[np.ix_(rows, cols)]
        if index < 0:
            continue
        entry, x, y, w, h = glyphs[index]
        nx, ny = x + (px - x0) * factor, y + (lite_h - top - (y1 - y0) - y0) * factor
        new_entries.append(rect.sub(lambda m, nx=nx, ny=ny: f'{m[1]}{nx}{m[3]}{ny}{m[5]}{m[6]}{m[7]}{m[8]}', entry))
    text = font.text[:table_start] + header + ''.join(new_entries) + font.text[table_end:]
    start, end = block(text, 'm_CharacterTable')
    entries = re.split(r'(?m)^(?=  - m_ElementType: )', text[start:end])
    kept = [e for e in entries[1:] if int(re.search(r'm_Unicode: (\d+)', e)[1]) in chars]
    text = text[:start] + (entries[0] + ''.join(kept) if kept else '  m_CharacterTable: []\n') + text[end:]
    # A static font's packing records (TextMeshPro reads them only to add glyphs): the blocks.
    start, end = block(text, 'm_UsedGlyphRects')
    used = ''.join(
        f'  - m_X: {places[i][0] * factor}\n    m_Y: {(lite_h - places[i][1] - (s[3] - s[1])) * factor}\n'
        f'    m_Width: {(s[2] - s[0]) * factor}\n    m_Height: {(s[3] - s[1]) * factor}\n'
        for i, s in spans.items()
    )
    text = text[:start] + '  m_UsedGlyphRects:\n' + used + text[end:]
    start, end = block(text, 'm_FreeGlyphRects')
    text = text[:start] + '  m_FreeGlyphRects: []\n' + text[end:]
    for key, value in (('m_AtlasWidth', lite_w * factor), ('m_AtlasHeight', lite_h * factor)):
        text = re.sub(rf'^  {key}: \d+$', f'  {key}: {value}', text, count=1, flags=re.MULTILINE)
    for key, value in (('atlasWidth', lite_w * factor), ('atlasHeight', lite_h * factor)):
        text = re.sub(rf'^    {key}: \d+$', f'    {key}: {value}', text, count=1, flags=re.MULTILINE)
    return text, lite, lite_w, lite_h, len(glyphs)


def png_bytes(image) -> bytes:
    import io

    from PIL import Image

    out = io.BytesIO()
    Image.fromarray(image).save(out, 'PNG', optimize=False, compress_level=6)
    return out.getvalue()


def ranges(chars) -> str:
    """'4e00-4e05,4e08' of a set of code points."""
    out, run = [], None
    for c in sorted(chars):
        if run and c == run[1] + 1:
            run[1] = c
        else:
            if run:
                out.append(run)
            run = [c, c]
    if run:
        out.append(run)
    return ','.join(f'{a:x}' if a == b else f'{a:x}-{b:x}' for a, b in out)


def font_overlay(exported: Path, game: Path, overlay: dict, platform: str):
    """The cut CJK fonts, their full fonts in Resources/RubFonts and fonts.txt (see the module's text). After
    texture_overlay: it copies the PS Vita overrides that rule wrote. On the PS Vita with RUB_FONTS_ENGLISH=on,
    english_overlay instead."""
    import numpy as np
    from PIL import Image

    if platform == 'vita' and build_switches('vita', ('project',)).get('RUB_FONTS_ENGLISH', 'off') == 'on':
        return english_overlay(exported, game, overlay, platform)
    fonts = tmp_fonts(exported, overlay)
    by_name = {f.name: f for f in fonts.values()}
    missing = [n for n in CJK_FONTS if n not in by_name]
    if missing:
        sys.exit(f'font_rules: no font asset named {", ".join(missing)} in the export')
    settings = current_text(exported, overlay, Path('Assets') / 'Resources' / 'TMP Settings.asset')
    default_font = re.search(r'm_defaultFontAsset: \{fileID: \d+, guid: ([0-9a-f]{32})', settings)[1]
    base, languages, shown, localized = light_text(exported, overlay, game)
    cjk = [by_name[n] for n in CJK_FONTS]
    after = {f.guid: after_chars(f.guid, fonts, default_font) for f in cjk}
    first = {f.guid: set(f.chars) & (base | after[f.guid]) for f in cjk}
    heavy, light = {}, []
    for code, name in languages:
        extra = sum(len((shown[code] & set(f.chars)) - first[f.guid]) for f in cjk)
        if extra <= HEAVY_GLYPHS:
            light.append(code)
        else:
            heavy[code] = name
    keep = {f.guid: first[f.guid] | (set(f.chars) & set().union(*(shown[c] for c in light))) for f in cjk}

    result = folder_meta(FOLDER)
    lines = ['# RubCompat.Fonts (compat/Fonts.cs). Written by tools/downgrade/font_rules.py.']
    full_names, report = {}, []
    for font in cjk:
        atlas_path = next(p for g, p in guid_paths(exported, overlay, font.atlas_guids) if g == font.atlas_guids[0])
        image = np.asarray(Image.open(exported / atlas_path).convert('RGBA'))
        atlas_meta = current_text(exported, overlay, meta_of(atlas_path))
        factor = vita_factor(atlas_meta, max(image.shape[:2])) if platform == 'vita' else 1
        text, lite, lite_w, lite_h, glyphs = cut_font(font, keep[font.guid], image, factor)
        # The cut font and atlas in place (same GUIDs: every scene's reference now loads them), the atlas at its
        # stored size: the PS Vita override's maxTextureSize is its side, so the builder doesn't resample it.
        result[font.path] = text.encode('utf-8')
        result[atlas_path] = png_bytes(lite)
        side = max(lite_w, lite_h)
        if 'buildTarget: PSP2' in atlas_meta:
            atlas_meta = re.sub(r'(buildTarget: PSP2\n    maxTextureSize: )\d+', rf'\g<1>{side}', atlas_meta)
        result[meta_of(atlas_path)] = atlas_meta.encode('utf-8')
        for material_path, material in materials_on(exported, overlay, font.atlas_guids[0]):
            for key, value in (('_TextureWidth', lite_w * factor), ('_TextureHeight', lite_h * factor)):
                material, n = re.subn(rf'^(\s*(?:- )?{key}: )[\d.]+$', rf'\g<1>{value}', material, flags=re.MULTILINE)
                if n != 1:
                    sys.exit(f'font_rules: {material_path} has {n} {key} values, expected 1')
            result[material_path] = material.encode('utf-8')
        # The game's font, atlas and material in Resources, under their own GUIDs.
        full = f'{font.name} Full'
        full_names[font.guid] = f'{RESOURCE}/{full}'
        atlas_guid, material_guid, font_guid = (guid_for(k, f'RubFonts/{full}') for k in ('atlas', 'material', 'font'))
        full_atlas = FOLDER / f'{full} Atlas{atlas_path.suffix}'
        result[full_atlas] = exported / atlas_path  # copied as it is
        game_meta = current_text(exported, overlay, meta_of(atlas_path))
        result[meta_of(full_atlas)] = re.sub(r'^guid: [0-9a-f]{32}', f'guid: {atlas_guid}', game_meta, count=1,
                                             flags=re.MULTILINE).encode('utf-8')  # fmt: skip
        material_path = next(p for g, p in guid_paths(exported, overlay, [font.material_guid]))
        material = current_text(exported, overlay, material_path).replace(font.atlas_guids[0], atlas_guid)
        material = re.sub(r'^  m_Name: .*$', f'  m_Name: {full} Material', material, count=1, flags=re.MULTILINE)
        result[FOLDER / f'{full} Material.mat'] = material.encode('utf-8')
        result[meta_of(FOLDER / f'{full} Material.mat')] = meta_with(material_guid, 'NativeFormatImporter', 2100000)
        full_text = font.text.replace(font.atlas_guids[0], atlas_guid).replace(font.material_guid, material_guid)
        full_text = re.sub(r'^  m_Name: .*$', f'  m_Name: {full}', full_text, count=1, flags=re.MULTILINE)
        start, end = block(full_text, 'm_FallbackFontAssetTable')  # the cut font's fallbacks come after it already
        full_text = full_text[:start] + '  m_FallbackFontAssetTable: []\n' + full_text[end:]
        result[FOLDER / f'{full}.asset'] = full_text.encode('utf-8')
        result[meta_of(FOLDER / f'{full}.asset')] = meta_with(font_guid, 'NativeFormatImporter', 11400000)
        lines.append(f'full\t{full_names[font.guid]}\t{font.name}')
        lines.append(f'only\t{full_names[font.guid]}\t{ranges(set(font.chars) - keep[font.guid])}')
        report.append(f'{font.name} {len(font.chars)} -> {len(keep[font.guid])} characters ({glyphs} glyphs), '
                      f'atlas {font.width // factor}x{font.height // factor} -> {lite_w}x{lite_h}'
                      + (' on the PS Vita' if factor > 1 else ''))  # fmt: skip
    for code, name in languages:
        needs = [full_names[f.guid] for f in cjk if (shown[code] & set(f.chars)) - keep[f.guid]]
        lines.append(f'lang\t{code}\t{name}\t{",".join(needs)}')
    result[DATA] = ('\n'.join(lines) + '\n').encode('utf-8')
    result[meta_of(DATA)] = stable_meta('asset', 'RubFonts/fonts.txt', 'TextScriptImporter').encode()
    log(f'Fonts: {"; ".join(report)}; full fonts for {", ".join(heavy) or "no language"} '
        f'(light: {", ".join(light)}; {localized} Localize texts)')  # fmt: skip
    return result


# ---------------------------------------------------------------- English only (PS Vita)
#
# RUB_FONTS_ENGLISH=on (project switch, the PS Vita's default): the build is English only. RubCompat.Fonts forces
# I2's language to English (fonts.txt's 'english' line: the startup language, whatever the saved choice or the
# system's, and every later change) and the options menu's language button does nothing (rewriter LockLanguageMenu).
# Every TextMeshPro font English can reach is cut to the characters English draws from it, each glyph's texels as in
# the game's atlas (cut_font), and nothing goes to Resources/RubFonts but fonts.txt.
#
# What English draws, per text: the text's font decides, since TextMeshPro looks for a character in the text's font,
# then its fallbacks depth first, then the global fallback list (empty in this game), then the default font
# (TMP Settings: LiberationSans SDF) and its fallbacks; the first that has it draws it (search_order). For each font a
# text can start from (each scene and prefab text's m_fontAsset, and the default font, which texts made at run time
# get), the characters it can show in English:
# - its texts' own text, unless an enabled I2 Localize on the text has a term (mTerm, else the text itself, as I2's
#   GetFinalTerms) with an English translation: Localize replaces it on Awake/OnEnable, before it is drawn. A missing
#   term or a disabled Localize keeps the own text, Chinese in places (the shipped game shows it too);
# - its Localize terms' English translations, with I2's fallback (i2_languages) and the Localize's prefix and suffix;
# - what the game's code can put in any text: every English translation (scripts set texts from terms), the
#   punctuation and symbols of the code's strings (code_strings), digits, the prefab instances' m_text values,
#   TextMeshPro's own characters (TMP_CHARS: the missing glyph, the ellipsis, spaces), and English's name;
# - for Cubic_11_1 (ENGLISH_DATA_FONT: the dialogue boxes', the choices' and the credits' font, no other font draws
#   them), the data shown as given: dialogue sentences given as text (TermWithFilter termType 0), choice words and the
#   credits' names and titles, Chinese ones too (CreditRollSection shows the Chinese names in every language).
# Each character goes to the font that draws it from there, in the game's fonts; keeping exactly those, each font
# draws what it drew, and the fonts before it still lack what they lacked. A font none of them reaches stays as it is.
# Dynamic fonts (SILVER SDF, SILVER SDF BossName) are cut as static ones: RubCompat's FontEngine (compat/TextCore.cs)
# renders no glyph at run time, so the game's dynamic fonts never grow in this port; the cut ones are made static,
# without their source font file.
ENGLISH = 'en-US'
ENGLISH_DATA_FONT = 'Cubic_11_1'
DIGITS = set(range(0x30, 0x3A))
# TextMeshPro's characters for English: TMP_CHARS, and the underscore it draws underlines and strikethroughs with,
# from a text's own font only (TMP_Text.GetUnderlineSpecialCharacter).
ENGLISH_TMP_CHARS = TMP_CHARS | {0x5F}
# Fonts whose texts the game's code writes only numbers into: theirs show their own text and digits, not English's
# other text. LiberationSans SDF: SaveDataTimeDisplay's minutes and seconds ("0" + int), ItemFrame's and
# ItemFrame_Phantom's counts (int.ToString()); none has a Localize (checked).
NUMBER_FONTS = {'LiberationSans SDF'}
NUMBER_CHARS = DIGITS | {ord('-')}
# Code strings never shown: I2's StringObfucator.StringObfuscatorPassword (Latin-1 letters only it has).
CODE_SKIP = ('\u00ddúbUu',)


def english_scan_file(path: Path):
    """The texts of a YAML file, for English: {'texts': [[font guid, own text, Localize term or None, Localize prefix +
    suffix]], 'mods': prefab instances' m_text characters, 'data': display strings' characters}. JSON for scan."""
    data = path.read_bytes()
    if not any(m in data for m in (b'm_text:', b'sentence:', b'words:', b'nameChinese:', b'titleChinese:')):
        return None
    text = data.decode('utf-8', errors='replace')
    texts, mods, shown = [], set(), set()
    if '\n  m_text: ' in text:
        bodies = DOCUMENT.split(text)[2::2]
        terms = {}  # GameObject fileID: (term, prefix + suffix) of its enabled Localize
        for body in bodies:
            if LOCALIZE_SCRIPT not in body or re.search(r'^  m_Enabled: 0', body, re.MULTILINE):
                continue
            go = GAME_OBJECT.search(body)
            if not go:
                continue
            values = {}
            for key in ('mTerm', 'TermPrefix', 'TermSuffix'):
                found = re.search(rf'^  {key}: ', body, re.MULTILINE)
                values[key] = scalar_at(body, found.end()) if found else ''
            terms[go[1]] = (values['mTerm'], values['TermPrefix'] + values['TermSuffix'])
        for body in bodies:
            found = re.search(r'^  m_text: ', body, re.MULTILINE)
            font = re.search(r'^  m_fontAsset: \{fileID: -?\d+, guid: ([0-9a-f]{32})', body, re.MULTILINE)
            if not found or not font:
                continue
            value = scalar_at(body, found.end())
            go = GAME_OBJECT.search(body)
            term, extra = terms.get(go[1], (None, '')) if go else (None, '')
            # RubyTextMeshPro: its m_text is made from _uneditedText (ruby tags made TextMeshPro markup), again by its
            # ForceMeshUpdate when it sizes automatically, whatever I2 put in m_text: its own texts stay shown.
            ruby = re.search(r'^  _uneditedText: ', body, re.MULTILINE)
            if ruby:
                texts.append([font[1], value + scalar_at(body, ruby.end()), None, ''])
                value = ''
            if term is not None and not term.strip():
                term = (value or scalar_at(body, ruby.end()) if ruby else value).strip()  # I2's GetFinalTerms: the text
            texts.append([font[1], value, term, extra])
    for match in TEXT_MODIFICATION.finditer(text):
        mods.update(scalar_at(text, match.end()))
    for pattern in (SENTENCE, DISPLAY_KEY):
        for match in pattern.finditer(text):
            shown.update(scalar_at(text, match.end()))
    return {'texts': texts, 'mods': ''.join(sorted(mods)), 'data': ''.join(sorted(shown))}


def i2_english(exported: Path, overlay: dict):
    """(English's I2 name, {term: its English translation, with I2's and TermWithFilter's fallbacks}) of the
    I2Languages source."""
    import yaml

    text = current_text(exported, overlay, I2_SOURCE)
    text = re.sub(r'^--- !u!.*$', '---', text, flags=re.MULTILINE)
    text = re.sub(r'^%TAG.*$', '', text, flags=re.MULTILINE)
    source = next(yaml.load_all(text, Loader=yaml.CBaseLoader))['MonoBehaviour']['mSource']  # noqa: S506
    languages = source['mLanguages']
    enabled = [i for i, lang in enumerate(languages) if int(lang.get('Flags') or 0) & 1 == 0]
    codes = [lang['Code'] or lang['Name'] for lang in languages]
    english = next((i for i in enabled if codes[i] == ENGLISH), None)
    if english is None:
        sys.exit(f'font_rules: no enabled language {ENGLISH} in {I2_SOURCE}')
    zh_tw = next((i for i, code in enumerate(codes) if code.strip().lower() == 'zh-tw'), None)
    base = ENGLISH.split('-')[0]
    order = [j for j in enabled if j != english and codes[j].startswith(base)]
    order += [j for j in enabled if j != english and not codes[j].startswith(base)]
    values = {}
    for term in source['mTerms']:
        given = term.get('Languages') or []

        def value(i, given=given):
            return given[i] if i is not None and i < len(given) and given[i] else ''

        values[term['Term']] = value(english) or next((value(j) for j in order if value(j)), '') or value(zh_tw)
    return languages[english]['Name'], values


def english_keep(exported: Path, overlay: dict, game: Path, fonts: dict, default_font: str, global_fallbacks: list):
    """({font guid: the characters English draws from it}, {start font guid: its characters}, stats) (see above)."""
    name, values = i2_english(exported, overlay)
    files = scan('fonts-english', exported / 'Assets', lambda r: r.suffix in YAML and r.name != I2_SOURCE.name,
                 english_scan_file, version='2', processes=True)  # fmt: skip
    by_name = {f.name: g for g, f in fonts.items()}
    if ENGLISH_DATA_FONT not in by_name:
        sys.exit(f'font_rules: no font asset named {ENGLISH_DATA_FONT}')
    code = {c for c in code_strings(game, CODE_SKIP) if not in_scripts(c)}
    everywhere = ENGLISH_TMP_CHARS | DIGITS | set(map(ord, name)) | code
    for value in values.values():
        everywhere.update(map(ord, value))
    numbers = {by_name[n] for n in NUMBER_FONTS if n in by_name}
    starts = collections.defaultdict(set)  # start font: what its texts show besides everywhere
    stats = collections.Counter()
    for result in files.values():
        if not result:
            continue
        everywhere.update(map(ord, result['mods']))
        starts[by_name[ENGLISH_DATA_FONT]].update(map(ord, result['data']))
        for font, own, term, extra in result['texts']:
            font = font if font in fonts else default_font  # no font: TextMeshPro gives it the default one
            if font in numbers and term is not None:
                sys.exit(f'font_rules: a text in {fonts[font].name} has a Localize ({term!r}); NUMBER_FONTS says '
                         'its texts show only numbers')  # fmt: skip
            chars = starts[font]
            if term is not None and values.get(term):
                stats['localized'] += 1
                shown = values[term] + extra
                chars.update(map(ord, shown + shown.upper() + shown.lower()))  # Localize's PrimaryTermModifier
            else:
                stats['own text' if term is None else 'own text (Localize term with no English)'] += 1
                chars.update(map(ord, own))
    for start, chars in starts.items():
        chars.update(ENGLISH_TMP_CHARS | NUMBER_CHARS if start in numbers else everywhere)
    keep = collections.defaultdict(set)
    for start, chars in starts.items():
        order = search_order(start, fonts)
        order += [g for g in global_fallbacks if g in fonts] + search_order(default_font, fonts)
        for c in chars | {MISSING_GLYPH}:
            found = next((g for g in order if c in fonts[g].chars), None)
            if found:
                keep[found].add(c)
            else:
                stats['characters in no font'] += 1
        for g in order:
            keep[g].update(())  # reached
    return keep, starts, stats


def english_overlay(exported: Path, game: Path, overlay: dict, platform: str):
    """RUB_FONTS_ENGLISH=on: every font English reaches cut to what English draws from it, and fonts.txt's English
    line (see above)."""
    import numpy as np
    from PIL import Image

    fonts = tmp_fonts(exported, overlay)
    settings = current_text(exported, overlay, Path('Assets') / 'Resources' / 'TMP Settings.asset')
    default_font = re.search(r'm_defaultFontAsset: \{fileID: \d+, guid: ([0-9a-f]{32})', settings)[1]
    found = re.search(r'^  m_fallbackFontAssets:(.*?)^  m_\w', settings, re.MULTILINE | re.DOTALL)
    global_fallbacks = re.findall(r'guid: ([0-9a-f]{32})', found[1]) if found else []
    keep, starts, stats = english_keep(exported, overlay, game, fonts, default_font, global_fallbacks)
    name, _ = i2_english(exported, overlay)
    result, report = {}, []
    for guid in sorted(keep, key=lambda g: fonts[g].name):
        font = fonts[guid]
        kept = keep[guid] & set(font.chars)
        if not font.chars or len(kept) == len(font.chars):
            continue
        atlas = [p for g, p in guid_paths(exported, overlay, font.atlas_guids[:1])]
        if len(font.atlas_guids) != 1 or len(atlas) != 1 or atlas[0].suffix.lower() != '.png':
            sys.exit(f'font_rules: {font.name} has atlases {font.atlas_guids} ({atlas}); expected one PNG')
        atlas_path = atlas[0]
        image = np.asarray(Image.open(exported / atlas_path).convert('RGBA'))
        atlas_meta = current_text(exported, overlay, meta_of(atlas_path))
        factor = vita_factor(atlas_meta, max(image.shape[:2]))
        text, lite, lite_w, lite_h, glyphs = cut_font(font, kept, image, factor)
        # Static, without the source font file (see above).
        text = re.sub(r'^  m_AtlasPopulationMode: \d+$', '  m_AtlasPopulationMode: 0', text, count=1, flags=re.MULTILINE)
        text = re.sub(r'^  m_SourceFontFile: \{[^}]*\}$', '  m_SourceFontFile: {fileID: 0}', text, count=1,
                      flags=re.MULTILINE)  # fmt: skip
        result[font.path] = text.encode('utf-8')
        result[atlas_path] = png_bytes(lite)
        side = max(lite_w, lite_h)
        if 'buildTarget: PSP2' in atlas_meta:
            atlas_meta = re.sub(r'(buildTarget: PSP2\n    maxTextureSize: )\d+', rf'\g<1>{side}', atlas_meta)
        result[meta_of(atlas_path)] = atlas_meta.encode('utf-8')
        for material_path, material in materials_on(exported, overlay, font.atlas_guids[0]):
            for key, value in (('_TextureWidth', lite_w * factor), ('_TextureHeight', lite_h * factor)):
                material, n = re.subn(rf'^(\s*(?:- )?{key}: )[\d.]+$', rf'\g<1>{value}', material, flags=re.MULTILINE)
                if n > 1:
                    sys.exit(f'font_rules: {material_path} has {n} {key} values, expected 1')
            result[material_path] = material.encode('utf-8')
        before = f'{font.width // factor}x{font.height // factor}'
        report.append(f'{font.name} {len(font.chars)} -> {glyphs} ({before} -> {lite_w}x{lite_h})')
    result.update(folder_meta(FOLDER))
    lines = ['# RubCompat.Fonts (compat/Fonts.cs). Written by tools/downgrade/font_rules.py (RUB_FONTS_ENGLISH=on).',
             f'english\t{ENGLISH}\t{name}']  # fmt: skip
    result[DATA] = ('\n'.join(lines) + '\n').encode('utf-8')
    result[meta_of(DATA)] = stable_meta('asset', 'RubFonts/fonts.txt', 'TextScriptImporter').encode()
    log(f'Fonts: English only; {"; ".join(report)}; {len(starts)} start fonts, texts: '
        + ', '.join(f'{k} {v}' for k, v in sorted(stats.items())))  # fmt: skip
    return result


def meta_with(guid: str, importer: str, main_id: int) -> bytes:
    return (f'fileFormatVersion: 2\nguid: {guid}\n{importer}:\n  externalObjects: {{}}\n  mainObjectFileID: {main_id}\n'
            '  userData:\n  assetBundleName:\n  assetBundleVariant:\n').encode()  # fmt: skip


def guid_paths(exported: Path, overlay: dict, guids: list):
    """[(guid, path)] of the export's assets with these GUIDs (by their .meta files)."""
    found = []
    wanted = set(guids)
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.meta':
            continue
        with open(exported / 'Assets' / relative, 'rb') as f:
            guid = re.search(rb'guid: ([0-9a-f]{32})', f.read(200))
        if guid and guid[1].decode() in wanted:
            found.append((guid[1].decode(), (Path('Assets') / relative).with_suffix('')))
    return found


def materials_on(exported: Path, overlay: dict, texture_guid: str):
    """[(path, text)] of the export's materials whose textures include this one."""
    out = []
    needle = texture_guid.encode()
    for relative, stat in listing(exported / 'Assets').items():
        if stat is None or relative.suffix != '.mat':
            continue
        path = Path('Assets') / relative
        data = current_bytes(exported, overlay, path)
        if needle in data:
            out.append((path, data.decode('utf-8')))
    return out


if __name__ == '__main__':
    # Dry run: font_rules.py <exported project> <game> <platform> <out folder>: the overlay written to out.
    import argparse

    ap = argparse.ArgumentParser()
    ap.add_argument('exported', type=Path)
    ap.add_argument('game', type=Path)
    ap.add_argument('platform')
    ap.add_argument('out', type=Path)
    a = ap.parse_args()
    files = font_overlay(a.exported, a.game, {}, a.platform)
    for rel, content in files.items():
        target = a.out / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(content.read_bytes() if isinstance(content, Path) else content)
    print(json.dumps(sorted(str(p) for p in files), indent=1, ensure_ascii=False)[:3000])

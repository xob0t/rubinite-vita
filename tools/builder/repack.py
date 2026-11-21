"""Sprite textures repacked: only the parts of the image the sprites draw, moved closer (memperf; docs/performance.md,
Memory).

Many of the game's sheets are grids of cells far larger than the frames in them (a 1024x1024 texture whose 22 frames
fill a quarter of it), and single sprites often have wide transparent borders. The PS Vita stores each compressed
texture at a power of two on each side, so that empty space costs video memory. For a texture the project stage
marks (repack_rules.repack_overlay writes `userData: rub-repack` into its importer meta), the builder stores instead:

- the image resampled to the density the PS Vita build stores it at now (target_size), never above the image's own:
  a sheet that target_size would have stretched to the next power of two is kept at its own pixels;
- each sprite's drawn part (the bounds of its mesh, which is what textureRect is) with PAD texels around it, from
  that image, sprites whose parts overlap as one box, each box at a multiple of 4 texels (whole DXT blocks: no block
  mixes two boxes), packed (MaxRects, best short side) into the smallest power-of-two texture they fit in, no larger
  than the importer's PS Vita size;
- and each sprite's textureRect and uvTransform moved by its box's offset (sprite()). Its rect, pivot, border and
  mesh stay as they were: the player takes a sprite's UVs from textureRect and uvTransform, as for a texture the
  importer scaled (textures.sprite) or Unity's sprite packer moved.

Only when that is smaller than the texture as target_size stores it; otherwise layout() returns None and the texture
is built as before. The texels between boxes are transparent black.

    lay = layout(asset_path, settings, (width, height), project)   # None: not repacked
    lay.size                     # (width, height) stored
    lay.scale                    # (sx, sy): stored texels per image pixel before the move
    lay.offset(sprite_name)      # (dx, dy) in stored texels
    image = compose(scaled, lay) # the image at lay.scaled (bottom row first) -> the stored image
"""

import math

MARK = 'rub-repack'
PAD = 4  # texels around each sprite's part: bilinear filtering and the shaders' few-texel outlines see what they did


class Layout:
    def __init__(self, size, scaled, scale, boxes, offsets):
        self.size = size  # (W, H) of the stored texture
        self.scaled = scaled  # (SW, SH): the image resampled to this before the boxes are cut
        self.scale = scale  # (SW / W0, SH / H0)
        self.boxes = boxes  # [(x0, y0, w, h, X, Y)] in scaled texels: copied to (X, Y)
        self.offsets = offsets  # {sprite name: (dx, dy)}; a single sprite's name is None
        self.key = (size, scaled, tuple(boxes))

    def offset(self, name):
        return self.offsets[name]


def marked(settings):
    return MARK in str(settings.get('userData') or '')


def sprite_parts(path, settings, image_size):
    """[(name, (left, bottom, right, top) in image pixels)]: each sprite's mesh bounds as textures.sprite has them."""
    import textures

    width0, height0 = image_size
    if str(settings.get('spriteMode')) == '2':
        entries = []
        for e in (settings.get('spriteSheet') or {}).get('sprites') or []:
            r = e['rect']
            entries.append((str(e.get('name')), tuple(float(r[k]) for k in ('x', 'y', 'width', 'height')), e.get('outline') or []))
    else:
        sheet = settings.get('spriteSheet') or {}
        entries = [(None, (0.0, 0.0, float(width0), float(height0)), sheet.get('outline') or [])]
    tight = settings.get('spriteMeshType', '1') != '0'
    out = []
    for name, (x, y, w, h), outline in entries:
        triangles = textures.outline_triangles(outline, path) if tight else []
        if not triangles:
            hw, hh = w / 2, h / 2
            triangles = [(-hw, hh, hw, hh, -hw, -hh), (-hw, -hh, hw, hh, hw, -hh)]
        points = {(t[i], t[i + 1]) for t in triangles for i in range(0, 6, 2)}
        left, bottom, right, top = textures.mesh_bounds(list(points), w, h)
        out.append((name, (x + left, y + bottom, x + right, y + top)))
    return out


def _merge(boxes):
    """Boxes [(x0, y0, x1, y1, [names])] with overlapping ones joined, until none overlap."""
    boxes = [list(b) for b in boxes]
    merged = True
    while merged:
        merged = False
        boxes.sort()
        for i in range(len(boxes)):
            a = boxes[i]
            for j in range(i + 1, len(boxes)):
                b = boxes[j]
                if b[0] >= a[2]:
                    break  # sorted by x0: none further can overlap a
                if a[1] < b[3] and b[1] < a[3]:
                    boxes[i] = [min(a[0], b[0]), min(a[1], b[1]), max(a[2], b[2]), max(a[3], b[3]), a[4] + b[4]]
                    del boxes[j]
                    merged = True
                    break
            if merged:
                break
    return boxes


class _MaxRects:
    def __init__(self, w, h):
        self.free = [(0, 0, w, h)]

    def insert(self, w, h):
        best = None
        for fx, fy, fw, fh in self.free:
            if w <= fw and h <= fh:
                score = (min(fw - w, fh - h), max(fw - w, fh - h), fy, fx)
                if best is None or score < best[0]:
                    best = (score, fx, fy)
        if best is None:
            return None
        _, x, y = best
        pieces = []
        for f in self.free:
            pieces.extend(_split(f, (x, y, w, h)))
        self.free = [f for i, f in enumerate(pieces) if not any(j != i and _contains(g, f) and (g != f or j < i) for j, g in enumerate(pieces))]
        return x, y


def _split(f, u):
    fx, fy, fw, fh = f
    ux, uy, uw, uh = u
    if ux >= fx + fw or ux + uw <= fx or uy >= fy + fh or uy + uh <= fy:
        return [f]
    out = []
    if ux > fx:
        out.append((fx, fy, ux - fx, fh))
    if ux + uw < fx + fw:
        out.append((ux + uw, fy, fx + fw - ux - uw, fh))
    if uy > fy:
        out.append((fx, fy, fw, uy - fy))
    if uy + uh < fy + fh:
        out.append((fx, uy + uh, fw, fy + fh - uy - uh))
    return out


def _contains(a, b):
    return a[0] <= b[0] and a[1] <= b[1] and a[0] + a[2] >= b[0] + b[2] and a[1] + a[3] >= b[1] + b[3]


def _pack(sizes, limit, budget):
    """(W, H, [(X, Y)]) of the smallest power-of-two texture (by area, then the squarer) under budget texels that holds
    the sizes, or None."""
    order = sorted(range(len(sizes)), key=lambda i: (-max(sizes[i]), -min(sizes[i]), i))
    top = int(math.log2(limit))
    candidates = sorted(((1 << a, 1 << b) for a in range(2, top + 1) for b in range(2, top + 1)),
                        key=lambda wh: (wh[0] * wh[1], abs(wh[0] - wh[1]), -wh[0]))
    area = sum(w * h for w, h in sizes)
    for W, H in candidates:
        if W * H >= budget:
            return None
        if W * H < area or any(w > W or h > H for w, h in sizes):
            continue
        packer, places = _MaxRects(W, H), [None] * len(sizes)
        for i in order:
            places[i] = packer.insert(*sizes[i])
            if places[i] is None:
                break
        else:
            return W, H, places
    return None


def _layout(path, settings, image_size):
    import textures

    width0, height0 = image_size
    stored_w, stored_h = textures.target_size(width0, height0, settings)
    if not (textures.is_pot(stored_w) and textures.is_pot(stored_h)) or not textures.wants_compression(settings):
        return None
    density = min(1.0, max(stored_w / width0, stored_h / height0))
    sw, sh = max(1, round(width0 * density)), max(1, round(height0 * density))
    sx, sy = sw / width0, sh / height0
    parts = sprite_parts(path, settings, image_size)
    if len({name for name, _ in parts}) < len(parts):
        return None  # two sprites of one name: the builder finds a sprite by its name
    boxes = []
    for name, (l, b, r, t) in parts:
        x0, y0 = max(0, math.floor(l * sx) - PAD), max(0, math.floor(b * sy) - PAD)
        x1, y1 = min(sw, math.ceil(r * sx) + PAD), min(sh, math.ceil(t * sy) + PAD)
        if x1 > x0 and y1 > y0:
            boxes.append((x0, y0, x1, y1, [name]))
    if not boxes:
        return None
    boxes = _merge(boxes)
    sizes = [((b[2] - b[0] + 3) // 4 * 4, (b[3] - b[1] + 3) // 4 * 4) for b in boxes]
    size = int((textures.platform(settings, textures.BUILD_TARGET) or {}).get('maxTextureSize') or settings.get('maxTextureSize', 2048))
    packed = _pack(sizes, 1 << int(math.log2(size)), stored_w * stored_h)
    if packed is None:
        return None
    W, H, places = packed
    out, offsets = [], {}
    for (x0, y0, x1, y1, names), (w, h), (X, Y) in zip(boxes, sizes, places, strict=True):
        out.append((x0, y0, w, h, X, Y))
        for name in names:
            offsets[name] = (X - x0, Y - y0)
    return Layout((W, H), (sw, sh), (sx, sy), out, offsets)


_CACHE = {}


def layout(path, settings, image_size):
    """The repacked layout of a marked sprite texture (path: its project-relative path, for messages), or None."""
    if not marked(settings) or str(settings.get('textureType')) != '8' or str(settings.get('spriteMode')) not in ('1', '2'):
        return None
    key = (str(path), tuple(image_size))  # a texture's importer settings don't change during a run
    if key not in _CACHE:
        _CACHE[key] = _layout(str(path), settings, tuple(image_size))
    return _CACHE[key]


def compose(scaled, lay):
    """The stored image: scaled (the image at lay.scaled, bottom row first, as textures.pixels resampled and dilated
    it) with its boxes copied into a transparent lay.size texture."""
    import numpy as np

    W, H = lay.size
    out = np.zeros((H, W, 4), np.uint8)
    for x0, y0, w, h, X, Y in lay.boxes:
        part = scaled[y0 : y0 + h, x0 : x0 + w]
        out[Y : Y + part.shape[0], X : X + part.shape[1]] = part
    return out

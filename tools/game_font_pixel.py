"""
Redraws the game's own TextMeshPro fonts as pixel fonts (keeps Hollow Knight's serif look).

  python game_font_pixel.py [--px 16]

Input: Mods/HollowPixels/FontDump/<font>.png + .json (keypad 6 in game). Those atlases are SDF:
each pixel stores the distance to the glyph edge, so sampling them on a coarse grid and keeping
what's inside gives clean pixel glyphs in the original shapes (not a blurry mosaic).

Output, per font: Mods/HollowPixels/Fonts/px_<font>.png + .json (same format as font_atlas.py),
which the mod puts into the game's font in place of its smooth atlas. Also returns the glyph
bitmaps for make_pixel_ttf.py.
"""

import argparse
import json
from pathlib import Path

import numpy as np
from PIL import Image

from font_atlas import ATLAS_W, PAD, SPREAD, distance_field

DUMP = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HollowPixels\FontDump")
OUT = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HollowPixels\Fonts")

FONTS = ["korean_body", "perpetua_tmpro", "Perpetua-SDF", "trajan_bold_tmpro", "TrajanPro-Bold_SDF"]

# Slightly below the edge (0.5), so the thinnest serif strokes survive at small sizes.
THRESHOLD = 0.47


def load(name):
    meta = json.loads((DUMP / f"{name}.json").read_text(encoding="utf-8"))
    alpha = np.asarray(Image.open(DUMP / f"{name}.png").convert("RGBA"), dtype=np.float32)[..., 3] / 255.0
    return meta, alpha


def sample(alpha, x, y):
    h, w = alpha.shape
    x = np.clip(x - 0.5, 0, w - 1.001)
    y = np.clip(y - 0.5, 0, h - 1.001)
    x0, y0 = np.floor(x).astype(int), np.floor(y).astype(int)
    fx, fy = x - x0, y - y0
    a = alpha
    return (a[y0, x0] * (1 - fx) * (1 - fy) + a[y0, x0 + 1] * fx * (1 - fy)
            + a[y0 + 1, x0] * (1 - fx) * fy + a[y0 + 1, x0 + 1] * fx * fy)


def is_hangul(code):
    return 0xAC00 <= code <= 0xD7A3 or 0x3131 <= code <= 0x318E or 0x1100 <= code <= 0x11FF


def drop_specks(bitmap):
    """Remove lone pixels (no neighbour in any of the 8 directions): grid noise where a thin
    stroke just grazed a pixel centre, not part of the letter."""
    padded = np.pad(bitmap, 1)
    neighbours = sum(np.roll(np.roll(padded, dy, 0), dx, 1)
                     for dy in (-1, 0, 1) for dx in (-1, 0, 1) if dy or dx)[1:-1, 1:-1]
    return bitmap & (neighbours > 0)


def pixel_glyphs(name, px):
    """Every glyph of a dumped font as a 0/1 bitmap on a grid where the em is `px` pixels.
    Returns (meta, scale, [(glyph, bitmap or None, left, top)]) with left/top in pixels from
    the pen position / baseline (top is upward)."""
    meta, alpha = load(name)
    s = px / meta["pointSize"]
    out = []
    for g in meta["glyphs"]:
        if g["w"] <= 0 or g["h"] <= 0:
            out.append((g, None, 0, 0))
            continue
        left = int(np.floor(g["xOffset"] * s))
        right = int(np.ceil((g["xOffset"] + g["w"]) * s))
        top = int(np.ceil(g["yOffset"] * s))
        bottom = int(np.floor((g["yOffset"] - g["h"]) * s))
        ys, xs = np.mgrid[0:top - bottom, 0:right - left].astype(np.float32) + 0.5
        ax = g["x"] + (left + xs) / s - g["xOffset"]
        ay = g["y"] + g["yOffset"] - (top - ys) / s
        inside = (ax >= g["x"] - 0.5) & (ax <= g["x"] + g["w"] + 0.5) & (ay >= g["y"] - 0.5) & (ay <= g["y"] + g["h"] + 0.5)
        bitmap = (sample(alpha, ax, ay) >= THRESHOLD) & inside
        if is_hangul(g["id"]):
            bitmap = drop_specks(bitmap)  # Latin keeps its dots: periods, i, j, colons
        if not bitmap.any():
            out.append((g, None, 0, 0))
            continue
        # Trim empty rows/columns so the box hugs the ink.
        rows, cols = np.nonzero(bitmap.any(1))[0], np.nonzero(bitmap.any(0))[0]
        bitmap = bitmap[rows[0]:rows[-1] + 1, cols[0]:cols[-1] + 1]
        out.append((g, bitmap, left + cols[0], top - rows[0]))
    return meta, s, out


def build_atlas(name, px):
    meta, s, glyphs = pixel_glyphs(name, px)
    entries, bitmaps = [], []
    for g, bitmap, left, top in glyphs:
        e = {"id": g["id"], "xAdvance": g["xAdvance"] * s, "xOffset": float(left), "yOffset": float(top)}
        if bitmap is None:
            e.update(w=0, h=0, x=0, y=0)
        else:
            e.update(w=bitmap.shape[1], h=bitmap.shape[0])
        entries.append(e)
        bitmaps.append(bitmap)

    x, y, row_h = PAD, PAD, 0
    for e, b in zip(entries, bitmaps):
        if b is None:
            continue
        if x + e["w"] + PAD > ATLAS_W:
            x, y, row_h = PAD, y + row_h + PAD, 0
        e["x"], e["y"] = x, y
        x += e["w"] + PAD
        row_h = max(row_h, e["h"])
    height = 64
    while height < y + row_h + PAD:
        height *= 2

    alpha = np.zeros((height, ATLAS_W), np.uint8)
    for e, b in zip(entries, bitmaps):
        if b is not None:
            field = distance_field(np.pad(b, SPREAD))
            alpha[e["y"] - SPREAD:e["y"] - SPREAD + field.shape[0], e["x"] - SPREAD:e["x"] - SPREAD + field.shape[1]] = field
    atlas = Image.merge("RGBA", [Image.new("L", (ATLAS_W, height), 255)] * 3 + [Image.fromarray(alpha)])

    OUT.mkdir(parents=True, exist_ok=True)
    stem = f"px_{name}_{px}"
    atlas.save(OUT / f"{stem}.png")
    face = {
        "name": "px " + meta["name"],
        "source": meta["name"],
        "pointSize": px,
        "ascender": meta["ascender"] * s,
        "descender": meta["descender"] * s,
        "lineHeight": meta["lineHeight"] * s,
        "capHeight": meta["ascender"] * s * 0.7,
        "underline": -1,
        "underlineThickness": 1,
        "tabWidth": px * 2,
        "padding": SPREAD,
        "gradientScale": SPREAD + 1,
        "atlasWidth": ATLAS_W,
        "atlasHeight": height,
    }
    (OUT / f"{stem}.json").write_text(json.dumps({"face": face, "glyphs": entries}), encoding="utf-8")
    print(f"{meta['name']}: {len(entries)} glyphs at {px}px em, atlas {ATLAS_W}x{height} -> {stem}.png")


SIZES = [14, 16, 18, 20, 24]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--px", type=int, nargs="+", default=SIZES, help="pixels per em (several = one set each)")
    args = parser.parse_args()
    # Older single-size files would be picked up by mistake.
    for old in OUT.glob("px_*.*"):
        if not old.stem.rsplit("_", 1)[-1].isdigit():
            old.unlink()
    for px in args.px:
        for name in FONTS:
            if (DUMP / f"{name}.json").exists():
                build_atlas(name, px)
            else:
                print(f"{name}: not dumped (press keypad 6 in game)")


if __name__ == "__main__":
    main()

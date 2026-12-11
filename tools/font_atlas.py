"""
Pixel-font atlas for HollowPixels.

  python font_atlas.py [Galmuri9]     # default Galmuri9 at its native 10 px

Renders every character the game's Korean text can need (Hangul syllables, jamo, Latin,
punctuation) from a Galmuri TTF at its native pixel size, with no anti-aliasing, into one
atlas PNG plus a JSON of glyph positions and font metrics. The mod turns these into a
TextMeshPro font at runtime (the game's old TextMeshPro can't build fonts from TTF itself).

Output: Mods/HollowPixels/Fonts/<Name>.png and <Name>.json
"""

import json
import sys
from pathlib import Path

import numpy as np
from fontTools.ttLib import TTFont
from PIL import Image, ImageDraw, ImageFont

HERE = Path(__file__).resolve().parent
FONT_DIR = HERE.parent / "fonts"
OUT_DIR = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HollowPixels\Fonts")

NATIVE_PX = {"Galmuri11": 12, "Galmuri9": 10, "Galmuri7": 8}

RANGES = [
    (0x0020, 0x007E),  # ASCII
    (0x00A0, 0x00FF),  # Latin-1 (·, ×, é ...)
    (0x2010, 0x2027),  # dashes, quotes, ellipsis
    (0x2030, 0x203B),  # ‰ ′ ″ ※
    (0x2190, 0x2199),  # arrows
    (0x2460, 0x2473),  # circled numbers
    (0x25A0, 0x25FF),  # shapes
    (0x2605, 0x2606),  # stars
    (0x2660, 0x266F),  # card suits, notes
    (0x3000, 0x303F),  # CJK punctuation 「」『』〈〉
    (0x3131, 0x318E),  # Hangul compatibility jamo
    (0xAC00, 0xD7A3),  # Hangul syllables
    (0xFF01, 0xFF5E),  # full-width forms
]

SPREAD = 3  # how far (in font pixels) the distance field reaches outside a glyph
PAD = 2 * SPREAD + 1  # gap between glyph boxes, so neighbouring fields never overlap
ATLAS_W = 2048


def distance_field(mask):
    """Signed distance (in pixels, + inside) for every pixel of a padded glyph bitmap, encoded the
    way TextMeshPro's SDF shader reads it: 0.5 at the edge, 0.5 +/- d / (2 * (SPREAD + 1)).
    Read with point filtering, the edge stays on pixel borders, so glyphs keep their square
    pixels while shadows/outlines from the game's materials still work."""
    inside = np.argwhere(mask)
    outside = np.argwhere(~mask)
    grid = np.indices(mask.shape).reshape(2, -1).T.astype(np.float32)
    d_in = np.sqrt(((grid[:, None, :] - inside[None].astype(np.float32)) ** 2).sum(-1)).min(1)
    d_out = np.sqrt(((grid[:, None, :] - outside[None].astype(np.float32)) ** 2).sum(-1)).min(1)
    flat = mask.reshape(-1)
    signed = np.where(flat, d_out - 0.5, -(d_in - 0.5))
    alpha = np.clip(0.5 + signed / (2 * (SPREAD + 1)), 0, 1)
    return (alpha.reshape(mask.shape) * 255 + 0.5).astype(np.uint8)


def main():
    name = sys.argv[1] if len(sys.argv) > 1 else "Galmuri9"
    ttf = FONT_DIR / f"{name}.ttf"
    px = NATIVE_PX.get(name, 12)
    font = ImageFont.truetype(str(ttf), px)
    cmap = TTFont(str(ttf)).getBestCmap()
    ascent, descent = font.getmetrics()

    chars = [c for lo, hi in RANGES for c in range(lo, hi + 1) if c in cmap]

    glyphs, images = [], []
    for code in chars:
        ch = chr(code)
        advance = font.getlength(ch)
        box = font.getbbox(ch)  # relative to the top of the ascender line
        if box[2] <= box[0] or box[3] <= box[1]:
            glyphs.append({"id": code, "w": 0, "h": 0, "xOffset": 0, "yOffset": 0, "xAdvance": advance})
            images.append(None)
            continue
        canvas = Image.new("L", (px * 3, px * 3), 0)
        draw = ImageDraw.Draw(canvas)
        draw.fontmode = "1"  # hard pixels, no anti-aliasing
        draw.text((px, px), ch, font=font, fill=255)
        img = canvas.crop((px + box[0], px + box[1], px + box[2], px + box[3]))
        glyphs.append({
            "id": code,
            "w": img.width,
            "h": img.height,
            "xOffset": box[0],
            "yOffset": ascent - box[1],  # baseline up to the glyph's top
            "xAdvance": advance,
        })
        images.append(img)

    # Shelf-pack glyphs into the atlas (rows of the tallest glyph).
    x, y, row_h = PAD, PAD, 0
    for g, img in zip(glyphs, images):
        if img is None:
            g["x"], g["y"] = 0, 0
            continue
        if x + img.width + PAD > ATLAS_W:
            x, y, row_h = PAD, y + row_h + PAD, 0
        g["x"], g["y"] = x, y
        x += img.width + PAD
        row_h = max(row_h, img.height)
    height = 1
    while height < y + row_h + PAD:
        height *= 2

    alpha = np.zeros((height, ATLAS_W), np.uint8)
    for g, img in zip(glyphs, images):
        if img is not None:
            mask = np.pad(np.asarray(img) > 127, SPREAD)
            x0, y0 = g["x"] - SPREAD, g["y"] - SPREAD
            alpha[y0:y0 + mask.shape[0], x0:x0 + mask.shape[1]] = distance_field(mask)
    atlas = Image.merge("RGBA", [Image.new("L", (ATLAS_W, height), 255)] * 3 + [Image.fromarray(alpha)])

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    atlas.save(OUT_DIR / f"{name}.png")
    face = {
        "name": name,
        "pointSize": px,
        "ascender": ascent,
        "descender": -descent,
        "lineHeight": round(px * 1.35),
        "capHeight": font.getbbox("H")[3] - font.getbbox("H")[1],
        "underline": -1,
        "underlineThickness": 1,
        "tabWidth": font.getlength(" ") * 4,
        "padding": SPREAD,
        "gradientScale": SPREAD + 1,
        "atlasWidth": ATLAS_W,
        "atlasHeight": height,
    }
    (OUT_DIR / f"{name}.json").write_text(json.dumps({"face": face, "glyphs": glyphs}), encoding="utf-8")
    print(f"{name} @ {px}px: {len(glyphs)} characters, atlas {ATLAS_W}x{height} -> {OUT_DIR}")


if __name__ == "__main__":
    main()

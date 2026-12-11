"""
Builds TrueType pixel fonts from the game's own fonts, for the menus (Unity UI text, which
can't use TextMeshPro's SDF atlases):

  HKPixelTitle.ttf  = Trajan (pixel) + Korean (pixel)   for menus that use TrajanPro
  HKPixelBody.ttf   = Perpetua (pixel) + Korean (pixel) for menus that use Perpetua

  python make_pixel_ttf.py [--px 16]

Every lit pixel becomes a square in the outline, so Unity's "Hinted Raster" import draws
crisp pixels. Output goes into the Unity project (Assets/HollowPixels/Fonts), which builds them
into the hp_fonts bundle. Personal use: these are made from the game's own font data.
"""

import argparse
from pathlib import Path

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen

from game_font_pixel import pixel_glyphs

UNITY_FONTS = Path(r"C:\Users\PC\Desktop\HKMods\HollowColors\HollowColorsUnity\Assets\HollowPixels\Fonts")
UNIT = 64  # font units per pixel


def glyph_outline(bitmap, left, top):
    """Pixel squares, one rectangle per horizontal run, in font units (y up from baseline)."""
    pen = TTGlyphPen(None)
    if bitmap is not None:
        for row in range(bitmap.shape[0]):
            y_top = (top - row) * UNIT
            col = 0
            while col < bitmap.shape[1]:
                if not bitmap[row, col]:
                    col += 1
                    continue
                start = col
                while col < bitmap.shape[1] and bitmap[row, col]:
                    col += 1
                x0, x1 = (left + start) * UNIT, (left + col) * UNIT
                pen.moveTo((x0, y_top - UNIT))
                pen.lineTo((x0, y_top))
                pen.lineTo((x1, y_top))
                pen.lineTo((x1, y_top - UNIT))
                pen.closePath()
    return pen.glyph()


def build(family, latin_font, px):
    sources = [pixel_glyphs(latin_font, px), pixel_glyphs("korean_body", px)]
    latin_meta, latin_scale, _ = sources[0]

    glyphs, cmap, advances = {".notdef": glyph_outline(None, 0, 0)}, {}, {".notdef": (px // 2 * UNIT, 0)}
    for meta, s, entries in sources:
        for g, bitmap, left, top in entries:
            code = g["id"]
            if code in cmap:
                continue  # Latin font wins for characters both have
            name = f"uni{code:04X}"
            glyphs[name] = glyph_outline(bitmap, left, top)
            advances[name] = (round(g["xAdvance"] * s) * UNIT, left * UNIT if bitmap is not None else 0)
            cmap[code] = name

    ascent = round(latin_meta["ascender"] * latin_scale) * UNIT
    descent = round(latin_meta["descender"] * latin_scale) * UNIT
    fb = FontBuilder(px * UNIT, isTTF=True)
    fb.setupGlyphOrder(list(glyphs))
    fb.setupCharacterMap(cmap)
    fb.setupGlyf(glyphs)
    fb.setupHorizontalMetrics(advances)
    fb.setupHorizontalHeader(ascent=ascent, descent=descent)
    name = f"{family}{px}"
    fb.setupNameTable({"familyName": name, "styleName": "Regular"})
    fb.setupOS2(sTypoAscender=ascent, sTypoDescender=descent, usWinAscent=ascent, usWinDescent=-descent)
    fb.setupPost()
    UNITY_FONTS.mkdir(parents=True, exist_ok=True)
    out = UNITY_FONTS / f"{name}.ttf"
    fb.save(str(out))
    print(f"{name}: {len(cmap)} characters -> {out}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--px", type=int, nargs="+", default=[14, 16, 18, 20, 24])
    args = parser.parse_args()
    for old in ("HKPixelTitle", "HKPixelBody"):  # unsized files from before
        for ext in (".ttf", ".ttf.meta"):
            (UNITY_FONTS / f"{old}{ext}").unlink(missing_ok=True)
    for px in args.px:
        build("HKPixelTitle", "trajan_bold_tmpro", px)
        build("HKPixelBody", "perpetua_tmpro", px)


if __name__ == "__main__":
    main()

"""
Redraws the game's UI art as pixel art, once for every pixel size, for the HollowPixels mod.

  python ui_art_kit.py                 # all sizes (2 3 4 6 8 12), all UI textures
  python ui_art_kit.py --sizes 4 8     # just some sizes

What it covers: charms and items (UI atlas), map pieces, menu ornaments, journal, shop,
achievements, and the tk2d HUD / inventory / dialogue / area-title atlases.

How: every sprite is shrunk so that one art pixel covers <size> screen pixels at the size the
game draws it (measured in game, layout.json), then blown back up with hard edges into its exact
place in a copy of the atlas. A pixel turns solid once ~30% of it is covered, so thin lines and
ornaments stay connected; its colour comes only from the pixels that cover it (dominant colour,
dark outlines win), so nothing turns muddy.

Input:  Mods/HollowPixels/HudDump (layout.json + PNGs, written by the mod).
Output: Mods/HollowPixels/UiArt/b<size>/<texture key>.png - same size as the game's texture; the
        mod copies it into the texture when that pixel size is active.
"""

import argparse
import re
import time
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

from hud_pixel_kit import DUMP_DIR, Placement, load_layout, safe, sprite_scales

OUT_DIR = DUMP_DIR.parent / "UiArt"
SIZES = [2, 3, 4, 6, 8, 12]

# Unity sprite atlases worth redrawing (by name); others (world sprites, crossroads art) are skipped.
UNITY_TEXTURES = ["-UI-", "Map_Pieces", "Map_Wide", "Pause_fleurs", "-Menu-", "Buttons_Main", "Shop",
                  "Stag_Map", "Achievement_icons", "Bestiary_Icons", "Bestiary_Full", "Save_Art", "Load_Icon"]
TK2D_ATLASES = ["HUD Cln", "HUD_Soulorb_fills", "HUD_Soulorb_Prefab", "UI_inventory_animated", "Dialogue Cln",
                "Prompts Cln", "Area Title Cln", "Charm Blocker Cln", "HUD Extras Cln", "Compass Icon Cln"]
DEFAULT_SCALE = 1.5
L = np.array([0.299, 0.587, 0.114], np.float32)
SUB = 4  # samples per art pixel side when shrinking


# ---------------------------------------------------------------- pixel art conversion

def dominant(blocks, weights, dark_bias=0.3):
    """Per block: split the covering pixels into a dark and a light group; the bigger group's
    colour wins, but a clearly darker group covering >= 30% wins too (outlines)."""
    lum = blocks @ L
    big = 1e9
    dark = np.take_along_axis(blocks, np.where(weights > 0, lum, big).argmin(2)[..., None, None], 2)[:, :, 0]
    light = np.take_along_axis(blocks, np.where(weights > 0, lum, -big).argmax(2)[..., None, None], 2)[:, :, 0]
    nl = nd = None
    for _ in range(3):
        to_l = ((blocks - light[:, :, None]) ** 2).sum(-1) < ((blocks - dark[:, :, None]) ** 2).sum(-1)
        wl, wd = weights * to_l, weights * ~to_l
        nl, nd = wl.sum(2, keepdims=True), wd.sum(2, keepdims=True)
        light = np.where(nl > 0, (blocks * wl[..., None]).sum(2) / np.maximum(nl, 1e-6), light)
        dark = np.where(nd > 0, (blocks * wd[..., None]).sum(2) / np.maximum(nd, 1e-6), dark)
    share = nl[..., 0] / np.maximum(nl[..., 0] + nd[..., 0], 1e-6)
    thr = np.where((nl[..., 0] > 0) & (nd[..., 0] > 0) & ((light @ L) - (dark @ L) > 0.12), 1 - dark_bias, 0.5)
    return np.where((share > thr)[..., None], light, dark)


def pixelate(rgba, texels):
    """rgba: HxWx4 float. Returns the same size image made of art pixels `texels` atlas pixels wide."""
    h, w = rgba.shape[:2]
    out_w, out_h = max(1, round(w / texels)), max(1, round(h / texels))
    big = Image.fromarray((rgba * 255 + 0.5).astype(np.uint8)).resize((out_w * SUB, out_h * SUB), Image.Resampling.BOX)
    a = np.asarray(big, dtype=np.float32) / 255.0
    blocks = a.reshape(out_h, SUB, out_w, SUB, 4).transpose(0, 2, 1, 3, 4).reshape(out_h, out_w, SUB * SUB, 4)
    alpha = blocks[..., 3]
    coverage = alpha.mean(2)
    weights = (alpha > 0.5).astype(np.float32)
    weights = np.where(weights.sum(2, keepdims=True) > 0, weights, alpha)
    colour = dominant(blocks[..., :3], weights)
    # Solid art: on/off at 30% cover. Soft art (glows, shadows that never get opaque): stepped alpha.
    soft = alpha.max(2) < 0.9
    a_out = np.where(soft, np.round(coverage * 4) / 4, (coverage >= 0.3).astype(np.float32))
    small = np.concatenate([colour, a_out[..., None]], -1)
    small = np.where(small[..., 3:4] > 0, small, 0.0)
    up = Image.fromarray((np.clip(small, 0, 1) * 255 + 0.5).astype(np.uint8)).resize((w, h), Image.Resampling.NEAREST)
    return np.asarray(up, dtype=np.float32) / 255.0


def load_rgba(path):
    return np.asarray(Image.open(path).convert("RGBA"), dtype=np.float32) / 255.0


def save_rgba(arr, path):
    path.parent.mkdir(parents=True, exist_ok=True)
    Image.fromarray((np.clip(arr, 0, 1) * 255 + 0.5).astype(np.uint8)).save(path, optimize=False, compress_level=6)


# ---------------------------------------------------------------- Unity sprite atlases

def sprite_mask(sprite, w, h):
    """The sprite's exact area in the atlas, from its mesh UVs and triangles."""
    uv = sprite.get("uv") or []
    tris = [int(t) for t in sprite.get("tris") or []]
    mask = Image.new("L", (w, h), 0)
    draw = ImageDraw.Draw(mask)
    if uv and tris:
        pts = [(uv[i * 2] * w, (1 - uv[i * 2 + 1]) * h) for i in range(len(uv) // 2)]
        for i in range(0, len(tris) - 2, 3):
            draw.polygon([pts[tris[i]], pts[tris[i + 1]], pts[tris[i + 2]]], fill=255)
    else:
        x, y, rw, rh = sprite["rect"]
        draw.rectangle([x, y, x + rw - 1, y + rh - 1], fill=255)
    return np.asarray(mask) > 127


def unity_textures(layout, sizes):
    for tex in layout.get("unityTextures", []):
        if not any(p in tex["name"] for p in UNITY_TEXTURES):
            continue
        src = DUMP_DIR / tex["file"]
        if not src.exists():
            print(f"  {tex['key']}: dump PNG missing, skipped")
            continue
        start = time.time()
        rgba = load_rgba(src)
        h, w = rgba.shape[:2]
        scale = tex.get("screenPxPerTexel") or DEFAULT_SCALE
        if scale > 6 or scale < 0.3:  # not really drawn as UI (measured on something odd)
            scale = DEFAULT_SCALE
        masks = []
        for sp in tex["sprites"]:
            m = sprite_mask(sp, w, h)
            ys, xs = np.nonzero(m)
            if len(ys):
                masks.append((m, ys.min(), ys.max() + 1, xs.min(), xs.max() + 1))
        for size in sizes:
            texels = size / scale
            out = rgba.copy()
            if texels > 1.15:  # finer than the art itself: nothing to redraw
                for m, y0, y1, x0, x1 in masks:
                    crop = rgba[y0:y1, x0:x1] * m[y0:y1, x0:x1, None]
                    art = pixelate(crop, texels)
                    keep = m[y0:y1, x0:x1, None]
                    out[y0:y1, x0:x1] = np.where(keep, art, out[y0:y1, x0:x1])
            save_rgba(out, OUT_DIR / f"b{size}" / f"{tex['key']}.png")
        print(f"  {tex['key']}: {len(masks)} sprites, drawn at {scale:.2f} px/texel, {len(sizes)} sizes ({time.time() - start:.0f}s)")


# ---------------------------------------------------------------- tk2d atlases

def tk2d_atlases(layout, sizes):
    for atlas in layout["collections"]:
        if atlas["name"] not in TK2D_ATLASES:
            continue
        scales, _ = sprite_scales(layout, atlas)
        for t, tex_info in enumerate(atlas["textures"]):
            if not tex_info:
                continue
            start = time.time()
            rgba = load_rgba(DUMP_DIR / tex_info["file"])
            h, w = rgba.shape[:2]
            boxes = []
            for sp in atlas["sprites"]:
                if sp["texture"] != t:
                    continue
                try:
                    box = Placement(sp, w, h).box
                except ValueError:
                    continue
                boxes.append((box, scales[sp["id"]]))
            key = f"tk2d_{safe(atlas['name'])}_{t}"
            for size in sizes:
                out = rgba.copy()
                for (x0, y0, x1, y1), scale in boxes:
                    texels = size / scale
                    if texels > 1.15:
                        out[y0:y1, x0:x1] = pixelate(rgba[y0:y1, x0:x1], texels)
                save_rgba(out, OUT_DIR / f"b{size}" / f"{key}.png")
            print(f"  {key}: {len(boxes)} sprites, {len(sizes)} sizes ({time.time() - start:.0f}s)")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--sizes", type=int, nargs="+", default=SIZES)
    args = parser.parse_args()
    layout = load_layout()
    if layout.get("version", 0) < 4:
        raise SystemExit("layout.json is older than v4; load a save with the current mod first.")
    print("Unity sprite atlases:")
    unity_textures(layout, args.sizes)
    print("tk2d atlases:")
    tk2d_atlases(layout, args.sizes)
    print(f"Done -> {OUT_DIR}")


if __name__ == "__main__":
    main()

"""
HUD pixel-art kit for HollowPixels.

  python hud_pixel_kit.py templates   # cut every HUD sprite out of the dumped atlases and
                                      # shrink it to true pixel-art size (one file per sprite)
  python hud_pixel_kit.py pack        # put your edited sprites back into full-size atlases
                                      # the mod loads (press F3 in game to reload)

Folders (next to this tools folder):
  HudArt/<Atlas>/draw/      <- EDIT THESE. Small PNGs, 1 pixel = 1 big pixel on screen.
                               Drafts you edited are never overwritten; untouched ones are
                               refreshed each run. Delete one to get a fresh draft.
  HudArt/<Atlas>/original/  <- full-resolution originals, upright, for reference
  HudArt/<Atlas>/sheet.png  <- all drafts on one page, enlarged, to see them at a glance

Needs the dump the mod writes (F4 in game): Mods/HollowPixels/HudDump/layout.json + atlases/.
"""

import argparse
import hashlib
import json
import re
import statistics
import sys
from pathlib import Path

import numpy as np
from PIL import Image

GAME_MOD_DIR = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HollowPixels")
DUMP_DIR = GAME_MOD_DIR / "HudDump"
REPLACE_DIR = GAME_MOD_DIR / "Replace"
ART_DIR = Path(__file__).resolve().parent.parent / "HudArt"

# The atlases the in-game HUD is made of. Others (dialogue, inventory, area titles...) can be
# added with --atlas NAME or --atlas all.
DEFAULT_ATLASES = ["HUD Cln", "HUD_Soulorb_fills"]


# ---------------------------------------------------------------- layout

def load_layout():
    path = DUMP_DIR / "layout.json"
    if not path.exists():
        sys.exit(f"No {path}. Start the game with HollowPixels and press F4 first.")
    return json.loads(path.read_text(encoding="utf-8"))


def safe(name):
    return re.sub(r'[<>:"/\\|?*\s]', "_", name) or "unnamed"


class Placement:
    """Where one sprite sits in its atlas and how to turn it upright."""

    def __init__(self, sprite, tex_w, tex_h):
        pos = sprite["positions"]
        uvs = sprite["uvs"]
        if len(pos) != 8 or len(uvs) != 8:
            raise ValueError("not a simple 4-corner sprite")
        verts = [(pos[i * 2], pos[i * 2 + 1]) for i in range(4)]
        pix = [(uvs[i * 2] * tex_w, (1.0 - uvs[i * 2 + 1]) * tex_h) for i in range(4)]
        cx = sum(v[0] for v in verts) / 4
        cy = sum(v[1] for v in verts) / 4

        def corner(right, top):
            for i, (x, y) in enumerate(verts):
                if (x > cx) == right and (y > cy) == top:
                    return pix[i]
            raise ValueError("degenerate sprite")

        tl, tr, bl = corner(False, True), corner(True, True), corner(False, False)
        right = (tr[0] - tl[0], tr[1] - tl[1])
        down = (bl[0] - tl[0], bl[1] - tl[1])

        xs = [p[0] for p in pix]
        ys = [p[1] for p in pix]
        self.box = (round(min(xs)), round(min(ys)), round(max(xs)), round(max(ys)))
        if self.box[2] <= self.box[0] or self.box[3] <= self.box[1]:
            raise ValueError("empty sprite")

        # The atlas may store the sprite rotated or mirrored; work out the steps to undo it.
        self.transpose = abs(right[0]) < abs(right[1])
        if self.transpose:
            right = (right[1], right[0])
            down = (down[1], down[0])
        self.flip_lr = right[0] < 0
        self.flip_tb = down[1] < 0

    def upright(self, atlas):
        img = atlas.crop(self.box)
        if self.transpose:
            img = img.transpose(Image.Transpose.TRANSPOSE)
        if self.flip_lr:
            img = img.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        if self.flip_tb:
            img = img.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
        return img

    def to_atlas(self, img):
        if self.flip_tb:
            img = img.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
        if self.flip_lr:
            img = img.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        if self.transpose:
            img = img.transpose(Image.Transpose.TRANSPOSE)
        return img

    @property
    def upright_size(self):
        w = self.box[2] - self.box[0]
        h = self.box[3] - self.box[1]
        return (h, w) if self.transpose else (w, h)


def screen_scale(layout, atlas_name):
    """Screen pixels covered by one atlas pixel, from where the HUD actually draws this atlas."""
    own = [o["screenPxPerTexel"] for o in layout.get("objects", [])
           if o.get("collection") == atlas_name and o.get("screenPxPerTexel", 0) > 0]
    every = [o["screenPxPerTexel"] for o in layout.get("objects", []) if o.get("screenPxPerTexel", 0) > 0]
    values = own or every
    if not values:
        sys.exit("layout.json has no on-screen sizes; re-dump with F4 while in game.")
    return statistics.median(values), bool(own)


def sprite_scales(layout, atlas):
    """Screen pixels per atlas pixel for every sprite of an atlas.

    One atlas feeds HUD elements drawn at different sizes (masks vs. geo vs. soul orb), so each
    sprite gets the size of the element that shows it. Sprites that play in the same animation
    clip belong to the same element, and an element's clips share a first word ("Health Idle",
    "Health Break"). Sprites in no clip are grouped by name (refill0003 -> refill). Elements are
    kept apart even when they share a sprite (like a blank frame), so sizes don't bleed across.
    """
    name = atlas["name"]
    ids = [s["id"] for s in atlas["sprites"]]

    def stem(n):
        return re.sub(r"[\s_]*\d+(\s+\d+)?$", "", n).lower()

    # element key -> sprite ids in it
    elements = {}
    in_clip = set()
    for clip in layout.get("clips", []):
        members = [f["id"] for f in clip["frames"] if f["collection"] == name]
        if members:
            key = ("clip", clip["library"], re.split(r"[\s_]+", clip["name"].strip())[0].lower())
            elements.setdefault(key, set()).update(members)
            in_clip.update(members)
    for s in atlas["sprites"]:
        if s["id"] not in in_clip:
            elements.setdefault(("name", stem(s["name"])), set()).add(s["id"])

    ids_by_name = {}
    sprite_names = {}
    for s in atlas["sprites"]:
        ids_by_name.setdefault(s["name"], []).append(s["id"])
        sprite_names[s["id"]] = s["name"]
    shown = {}  # sprite id -> sizes it is drawn at right now
    for o in layout.get("objects", []):
        if o.get("collection") == name and o.get("screenPxPerTexel", 0) > 0:
            for i in ids_by_name.get(o["sprite"], []):
                shown.setdefault(i, []).append(o["screenPxPerTexel"])

    element_size = {}
    for key, members in elements.items():
        values = [v for i in members for v in shown.get(i, [])]
        if values:
            element_size[key] = statistics.median(values)

    fallback, _ = screen_scale(layout, name)
    scales, measured = {}, 0
    for i in ids:
        if i in shown:  # drawn on screen right now: use exactly that
            scales[i] = statistics.median(shown[i])
            measured += 1
            continue
        sizes = [element_size[k] for k, members in elements.items() if i in members and k in element_size]
        if not sizes:
            # Not in any clip and not on screen: borrow the size of an animated element whose
            # name appears in this sprite's name (coin_break0003 -> the "Coin ..." clips).
            words = set(re.findall(r"[a-z]+", sprite_names[i].lower()))
            sizes = [v for k, v in element_size.items() if k[0] == "clip" and k[2] in words]
        if sizes:
            scales[i] = statistics.median(sizes)
            measured += 1
        else:
            scales[i] = fallback
    return scales, measured


def pick_atlases(layout, wanted):
    names = [c["name"] for c in layout["collections"]]
    if wanted == ["all"]:
        return layout["collections"]
    chosen = []
    for w in wanted:
        match = [c for c in layout["collections"] if c["name"].lower() == w.lower()]
        if not match:
            sys.exit(f"No atlas named '{w}'. Atlases in the dump: {', '.join(names)}")
        chosen += match
    return chosen


def sprite_file(sprite):
    return f"{sprite['id']:03d}_{safe(sprite['name'])}.png"


# ---------------------------------------------------------------- shrink

def shrink(img, size, hard_alpha, sub=6):
    """Shrink to `size` the same way the in-game filter does (dominant colour, not average):
    each output pixel looks at a sub x sub patch, splits it into a dark and a light group and
    keeps the bigger group's colour. Transparency is the patch's average coverage."""
    w, h = size
    big = img.convert("RGBA").resize((w * sub, h * sub), Image.Resampling.BOX)
    a = np.asarray(big, dtype=np.float32) / 255.0
    blocks = a.reshape(h, sub, w, sub, 4).transpose(0, 2, 1, 3, 4).reshape(h, w, sub * sub, 4)
    rgb, alpha = blocks[..., :3], blocks[..., 3]
    coverage = alpha.mean(axis=2)

    # Only visible pixels vote for the colour.
    weight = (alpha > 0.5).astype(np.float32)
    weight = np.where(weight.sum(axis=2, keepdims=True) > 0, weight, alpha)
    lum = rgb @ np.array([0.299, 0.587, 0.114], np.float32)
    big_num = 1e9
    dark = np.take_along_axis(rgb, np.where(weight > 0, lum, big_num).argmin(2)[..., None, None], 2)[:, :, 0]
    light = np.take_along_axis(rgb, np.where(weight > 0, lum, -big_num).argmax(2)[..., None, None], 2)[:, :, 0]
    for _ in range(3):
        to_light = (((rgb - light[:, :, None]) ** 2).sum(-1) < ((rgb - dark[:, :, None]) ** 2).sum(-1))
        wl = weight * to_light
        wd = weight * ~to_light
        nl = wl.sum(2, keepdims=True)
        nd = wd.sum(2, keepdims=True)
        light = np.where(nl > 0, (rgb * wl[..., None]).sum(2) / np.maximum(nl, 1e-6), light)
        dark = np.where(nd > 0, (rgb * wd[..., None]).sum(2) / np.maximum(nd, 1e-6), dark)
    colour = np.where(nl > nd, light, dark)

    if hard_alpha:
        coverage = (coverage >= 0.5).astype(np.float32)
    out = np.concatenate([colour, coverage[..., None]], axis=-1)
    return Image.fromarray(np.clip(out * 255.0 + 0.5, 0, 255).astype(np.uint8))


# ---------------------------------------------------------------- commands

def cmd_templates(args):
    layout = load_layout()
    block = args.block or layout.get("blockSize", 6)
    if "clips" not in layout:
        print("Note: old dump without animation info; sizes are per atlas. Re-dump with F4 for per-sprite sizes.")
    for atlas in pick_atlases(layout, args.atlas):
        scales, measured = sprite_scales(layout, atlas)
        folder = ART_DIR / atlas["file"]
        (folder / "draw").mkdir(parents=True, exist_ok=True)
        (folder / "original").mkdir(parents=True, exist_ok=True)
        textures = [Image.open(DUMP_DIR / t["file"]).convert("RGBA") if t else None for t in atlas["textures"]]

        made, kept, skipped, drafts = 0, 0, 0, []
        manifest = {}
        previous = {}
        if (folder / "drafts.json").exists():
            previous = json.loads((folder / "drafts.json").read_text(encoding="utf-8")).get("drafts", {})
        for sprite in atlas["sprites"]:
            tex = textures[sprite["texture"]] if 0 <= sprite["texture"] < len(textures) else None
            if tex is None:
                skipped += 1
                continue
            try:
                place = Placement(sprite, tex.width, tex.height)
            except ValueError:
                skipped += 1
                continue
            upright = place.upright(tex)
            name = sprite_file(sprite)
            upright.save(folder / "original" / name)

            w, h = place.upright_size
            texels_per_pixel = block / scales[sprite["id"]]
            size = (max(1, round(w / texels_per_pixel)), max(1, round(h / texels_per_pixel)))
            draft = shrink(upright, size, args.hard_alpha)
            target = folder / "draw" / name
            untouched = target.exists() and previous.get(name) == hashlib.sha1(
                Image.open(target).convert("RGBA").tobytes()).hexdigest()
            if target.exists() and not untouched and not args.overwrite:
                kept += 1  # you edited this one: leave it alone
            else:
                draft.save(target)
                made += 1
            manifest[name] = hashlib.sha1(draft.tobytes()).hexdigest()
            drafts.append(Image.open(target).convert("RGBA"))

        (folder / "drafts.json").write_text(json.dumps({
            "atlas": atlas["name"], "block": block, "drafts": manifest,
            "screenPxPerTexel": {sprite_file(s): scales[s["id"]] for s in atlas["sprites"]}}, indent=1),
            encoding="utf-8")
        make_sheet(drafts, folder / "sheet.png")
        sizes = sorted({round(v, 2) for v in scales.values()})
        print(f"{atlas['name']}: {made} new drafts, {kept} kept (already edited/existing), {skipped} skipped; "
              f"{measured}/{len(scales)} sprites sized from the HUD element that shows them "
              f"(screen px per atlas px: {', '.join(map(str, sizes))}) -> {folder}")


def make_sheet(images, path, zoom=6, width=1800, pad=6):
    """All drafts enlarged on one page, packed in rows (in sprite-id order, so animations sit together)."""
    if not images:
        return
    spots, x, y, row_h = [], pad, pad, 0
    for img in images:
        w, h = img.width * zoom, img.height * zoom
        if x + w + pad > width and x > pad:
            x, y, row_h = pad, y + row_h + pad, 0
        spots.append((x, y))
        x += w + pad
        row_h = max(row_h, h)
    sheet = Image.new("RGBA", (max(width, max(i.width * zoom for i in images) + pad * 2), y + row_h + pad),
                      (40, 40, 48, 255))
    for img, (x, y) in zip(images, spots):
        sheet.alpha_composite(img.resize((img.width * zoom, img.height * zoom), Image.Resampling.NEAREST), (x, y))
    sheet.save(path)


def cmd_pack(args):
    layout = load_layout()
    REPLACE_DIR.mkdir(parents=True, exist_ok=True)
    folders = [p for p in ART_DIR.iterdir() if (p / "draw").is_dir()] if ART_DIR.exists() else []
    if not folders:
        sys.exit(f"Nothing to pack. Run 'templates' first (creates {ART_DIR}).")

    by_file = {c["file"]: c for c in layout["collections"]}
    for folder in folders:
        atlas = by_file.get(folder.name)
        if atlas is None:
            print(f"{folder.name}: not in the current dump, skipped")
            continue
        manifest = {}
        if (folder / "drafts.json").exists():
            manifest = json.loads((folder / "drafts.json").read_text(encoding="utf-8")).get("drafts", {})

        textures = {}
        placed, untouched = 0, 0
        for sprite in atlas["sprites"]:
            name = sprite_file(sprite)
            drawn = folder / "draw" / name
            t = sprite["texture"]
            if not drawn.exists() or not (0 <= t < len(atlas["textures"])) or atlas["textures"][t] is None:
                continue
            img = Image.open(drawn).convert("RGBA")
            if args.only_edited and manifest.get(name) == hashlib.sha1(img.tobytes()).hexdigest():
                untouched += 1
                continue
            if t not in textures:
                textures[t] = Image.open(DUMP_DIR / atlas["textures"][t]["file"]).convert("RGBA")
            tex = textures[t]
            try:
                place = Placement(sprite, tex.width, tex.height)
            except ValueError:
                continue
            big = img.resize(place.upright_size, Image.Resampling.NEAREST)
            tex.paste(place.to_atlas(big), place.box[:2])  # replaces the old pixels, transparency included
            placed += 1

        for t, tex in textures.items():
            out = REPLACE_DIR / f"{atlas['file']}_{t}.png"
            tex.save(out)
            print(f"{atlas['name']}: {placed} sprites packed -> {out}")
        if not textures:
            print(f"{atlas['name']}: nothing packed" + (f" ({untouched} untouched drafts)" if untouched else ""))
    print("In game: press F3 to reload the redrawn HUD.")


def cmd_list(args):
    layout = load_layout()
    for c in layout["collections"]:
        scale, measured = screen_scale(layout, c["name"])
        print(f"{c['name']:28s} {len(c['sprites']):4d} sprites   {scale:.3f} screen px per atlas px"
              + ("" if measured else " (estimated)"))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    t = sub.add_parser("templates", help="make small pixel-art drafts of each HUD sprite")
    t.add_argument("--atlas", nargs="+", default=DEFAULT_ATLASES, help="atlas names, or 'all'")
    t.add_argument("--block", type=int, help="screen pixels per art pixel (default: the dump's block size)")
    t.add_argument("--hard-alpha", action="store_true", help="make every pixel fully opaque or fully clear")
    t.add_argument("--overwrite", action="store_true", help="replace existing drafts (loses your edits!)")
    t.set_defaults(func=cmd_templates)

    p = sub.add_parser("pack", help="build replacement atlases from the drafts for the mod")
    p.add_argument("--only-edited", action="store_true", help="leave sprites you haven't touched as the original art")
    p.set_defaults(func=cmd_pack)

    l = sub.add_parser("list", help="list atlases in the dump")
    l.set_defaults(func=cmd_list)

    args = parser.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()

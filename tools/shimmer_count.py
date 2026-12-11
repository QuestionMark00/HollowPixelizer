"""
Counts shimmer in frames recorded with Ctrl+Shift+8 (Mods/HollowPixels/Frames/<label>/f###.png).

Scenery that moves cleanly in whole big pixels looks, from one frame to the next, like the same
picture slid by a few pixels. So each 16x16 tile of a frame is compared with the previous frame
at every slide up to 4 pixels each way; whatever still doesn't match at the best slide is shimmer
(plus genuinely animated things, which are the same with and without a fix).

  python shimmer_count.py               # every recording
  python shimmer_count.py x8_snap_m0    # some
"""

import sys
from pathlib import Path

import numpy as np
from PIL import Image

FRAMES = Path(r"C:\Users\PC\Desktop\steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HollowPixels\Frames")
TILE = 16
REACH = 4


def load(folder):
    files = sorted(folder.glob("f[0-9]*.png"))
    return [np.asarray(Image.open(f).convert("RGB"), dtype=np.int16) for f in files]


def shimmer(prev, cur):
    h, w = cur.shape[:2]
    bad = 0
    total = 0
    for y in range(REACH, h - TILE - REACH, TILE):
        for x in range(REACH, w - TILE - REACH, TILE):
            tile = cur[y:y + TILE, x:x + TILE]
            if np.array_equal(tile, prev[y:y + TILE, x:x + TILE]):
                total += TILE * TILE
                continue
            best = TILE * TILE
            for dy in range(-REACH, REACH + 1):
                for dx in range(-REACH, REACH + 1):
                    other = prev[y + dy:y + dy + TILE, x + dx:x + dx + TILE]
                    diff = np.count_nonzero(np.abs(tile - other).sum(-1) > 6)
                    if diff < best:
                        best = diff
                        if best == 0:
                            break
                if best == 0:
                    break
            bad += best
            total += TILE * TILE
    return bad / max(total, 1)


def main():
    names = sys.argv[1:] or sorted(p.name for p in FRAMES.iterdir() if p.is_dir())
    for name in names:
        frames = load(FRAMES / name)
        info = (FRAMES / name / "frames.txt").read_text().split("\n")
        rates = [shimmer(a, b) for a, b in zip(frames, frames[1:])]
        # Each line: block x, block y, objects nudged, ms, then text fields (Knight sprite, ...).
        cams = [tuple(map(float, l.split()[:4])) for l in info if l.strip()]
        moving = [r for r, (c0, c1) in zip(rates, zip(cams, cams[1:])) if c0[:2] != c1[:2]]
        ms = [c[3] for c in cams]
        print(f"{name:24s} frames {len(frames):3d}  shimmer {100 * np.mean(rates):5.2f}% of pixels/frame"
              f"  while camera moves {100 * np.mean(moving) if moving else 0:5.2f}% ({len(moving)} frames)"
              f"  objects nudged {np.mean([c[2] for c in cams]):.0f}, {np.mean(ms):.2f} ms")


if __name__ == "__main__":
    main()

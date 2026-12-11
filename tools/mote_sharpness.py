"""How crisp the small bright particles are in a recording (dev check for pixel particles).

Finds moving bright spots in each small frame (a pixel clearly brighter than the area around it
that changed since the last frame, so still scenery is left out; record with the camera still) and
measures the glow around each: the 8 neighbours' brightness above the background, as a share of
the spot's own. Soft motes leave a halo (high share); pixel motes stop at their edge (low share).
usage: python mote_sharpness.py <recording dir> [<recording dir> ...]
"""
import sys, glob
import numpy as np
from PIL import Image

for d in sys.argv[1:]:
    halos, peaks, counts = [], [], []
    prev = None
    for f in sorted(glob.glob(d + '/f[0-9]*.png')):
        a = np.asarray(Image.open(f).convert('RGB'), dtype=np.float32)
        y = a @ np.array([0.299, 0.587, 0.114], dtype=np.float32)
        H, W = y.shape
        if prev is None:
            prev = y
            continue
        moved = np.abs(y - prev) > 30
        prev = y
        n = 0
        for j in range(3, H - 3):
            row = y[j]
            for i in range(3, W - 3):
                if not moved[j, i]:
                    continue
                p = row[i]
                win = y[j - 1:j + 2, i - 1:i + 2]
                if p < win.max():
                    continue
                outer = np.concatenate([y[j - 3, i - 3:i + 4], y[j + 3, i - 3:i + 4], y[j - 2:j + 3, i - 3], y[j - 2:j + 3, i + 3]])
                bg = np.median(outer)
                if p - bg < 40:
                    continue
                ring = (win.sum() - p) / 8.0
                halos.append(max(0.0, ring - bg) / (p - bg))
                peaks.append(p - bg)
                n += 1
        counts.append(n)
    h = np.array(halos)
    print(f'{d.split("/")[-1]:8s} spots/frame {np.mean(counts):6.1f}  contrast {np.mean(peaks):5.1f}  halo share mean {h.mean():.3f} median {np.median(h):.3f}')

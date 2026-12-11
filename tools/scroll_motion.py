"""How far the final picture moves on screen each frame (dev check for smooth scroll).

Reads Frames/<label>/final_strips.png (a band of the full-size output per frame, written by the
recorder) and finds, for each pair of frames, the horizontal shift that best lines them up.
With smooth scroll the shifts follow the camera evenly; without it they come in whole big pixels.
usage: python scroll_motion.py <recording dir> [rows per frame=32]
"""
import sys
import numpy as np
from PIL import Image

d = sys.argv[1]
rows = int(sys.argv[2]) if len(sys.argv) > 2 else 32
img = np.asarray(Image.open(d + '/final_strips.png').convert('RGB'), dtype=np.float32)[::-1]  # row 0 = bottom
n = img.shape[0] // rows
W = img.shape[1]
lines = [img[i * rows + rows // 2] for i in range(n)]
info = [l.split() for l in open(d + '/frames.txt')]
m = 240
shifts = []
for i in range(1, n):
    a, b = lines[i - 1], lines[i]
    best, bd = 1e18, 0
    for s in range(-120, 121):
        e = np.abs(a[m:W - m] - b[m + s:W - m + s]).mean()
        if e < best:
            best, bd = e, s
    shifts.append(bd)
    cam = info[i][:2]
    rem = info[i][-2:] if len(info[i]) >= 7 else ['?', '?']
    print(f'{i:3d} shift {bd:4d}px  err {best:6.2f}  block {cam[0]:>5} {cam[1]:>5}  rem {rem[0]} {rem[1]}')
s = np.array(shifts)
moving = s[s != 0]
print('frames', n, 'mean shift', s.mean().round(2), 'std', s.std().round(2),
      'distinct', sorted(set(shifts))[:20])
if len(moving) > 1:
    print('jerk (mean |change| between frames):', np.abs(np.diff(s)).mean().round(2))

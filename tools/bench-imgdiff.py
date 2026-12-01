#!/usr/bin/env python3
"""Compare two benchmark screenshots (tools/bench.sh --shots), e.g. before and after a shader change.

    tools/bench-imgdiff.py <a.png> <b.png> [<diff.png>]

Prints the mean absolute difference (0-255 per channel), the share of pixels that differ by more
than 2 and by more than 8 levels in any channel, and the largest difference. Optionally writes a
heat map of the differences (amplified 8x). Runs are only comparable with the same run seed (same
spawn and view) and the same settings; frozen game time removes most animation, but particles and
moving enemies can still differ a little between runs, so look at where the differences are.
"""
import sys
from PIL import Image, ImageChops

a = Image.open(sys.argv[1]).convert("RGB")
b = Image.open(sys.argv[2]).convert("RGB")
if a.size != b.size:
    sys.exit("different sizes: %s vs %s" % (a.size, b.size))
d = ImageChops.difference(a, b)
px = d.getdata()
n = len(px)
over2 = over8 = 0
total = 0
mx = 0
for r, g, bl in px:
    m = max(r, g, bl)
    total += r + g + bl
    if m > 2:
        over2 += 1
    if m > 8:
        over8 += 1
    if m > mx:
        mx = m
print("mean abs diff %.3f  pixels >2: %.3f%%  >8: %.3f%%  max %d" % (total / (3.0 * n), 100.0 * over2 / n, 100.0 * over8 / n, mx))
if len(sys.argv) > 3:
    d.point(lambda v: min(255, v * 8)).save(sys.argv[3])

"""Draw src/inventor_mcp/icon.png: an isometric block with lightening pockets, in Shaper's colours.

    uv run python scripts/make_icon.py
"""
import math
from pathlib import Path

from PIL import Image, ImageDraw

OUT = Path(__file__).resolve().parent.parent / "src" / "inventor_mcp" / "icon.png"
SIZE, SS = 256, 8          # final pixels, supersampling
N = SIZE * SS
BG = (18, 21, 29)          # Theme.Bg
FACES = {"top": (134, 239, 172), "left": (34, 197, 94), "right": (21, 128, 61)}   # Theme.Accent, lit and shaded

img = Image.new("RGBA", (N, N))
d = ImageDraw.Draw(img)
d.rounded_rectangle((0, 0, N - 1, N - 1), radius=N * 0.22, fill=BG)

R, C = N * 0.40, N / 2
hexagon = [(C + R * math.sin(math.radians(a)), C - R * math.cos(math.radians(a))) for a in range(0, 360, 60)]
top, ur, lr, bottom, ll, ul = hexagon
quads = {"top": (ul, top, ur, (C, C)), "left": (ul, (C, C), bottom, ll), "right": ((C, C), ur, lr, bottom)}
gap = N * 0.012            # dark seam between faces


def inset(poly, by):
    """Move every edge of a convex polygon inwards by `by`."""
    cx, cy = (sum(p[i] for p in poly) / len(poly) for i in (0, 1))
    lines = []
    for (x1, y1), (x2, y2) in zip(poly, poly[1:] + poly[:1]):
        nx, ny = y2 - y1, x1 - x2
        k = math.hypot(nx, ny)
        nx, ny = nx / k, ny / k
        if (cx - x1) * nx + (cy - y1) * ny < 0:
            nx, ny = -nx, -ny
        lines.append((nx, ny, nx * (x1 + nx * by) + ny * (y1 + ny * by)))
    out = []
    for (a, b, c), (e, f, g) in zip(lines[-1:] + lines[:-1], lines):
        det = a * f - b * e
        out.append(((c * f - b * g) / det, (a * g - c * e) / det))
    return out


def rounded(poly, r, fill):
    core = inset(list(poly), r)
    d.polygon(core, fill=fill)
    d.line(core + core[:2], fill=fill, width=int(2 * r), joint="curve")
    for x, y in core:
        d.ellipse((x - r, y - r, x + r, y + r), fill=fill)


for name, q in quads.items():
    rounded(inset(list(q), gap / 2), N * 0.012, FACES[name])
    a, b, c, e = q
    # two triangular pockets either side of a web along the face's short diagonal
    short = math.dist(a, c) < math.dist(b, e)
    for tri in ((a, b, c), (a, c, e)) if short else ((b, c, e), (b, e, a)):
        rounded(inset(list(tri), N * 0.034), N * 0.014, BG)

img.resize((SIZE, SIZE), Image.LANCZOS).quantize(128, method=Image.Quantize.FASTOCTREE, dither=Image.Dither.NONE).save(OUT, optimize=True)   # small: the server sends it inline
print(OUT, OUT.stat().st_size, "bytes")

"""Lightening pockets for flat plates.

Two halves:
  * pure geometry (shapely, millimetres, in the 2D space of a sketch on the plate's face)
  * Inventor plumbing (COM, centimetres)

How a pocket is built, and why:
  1. A triangular lattice is laid over the plate. Each cell is shrunk by half a web so
     neighbouring pockets are separated by one web width.
  2. Cells are clipped to the "allowed region": the plate inset by an edge margin, minus
     keep-out circles around big openings such as a turret bearing track, and trimmed
     straight around small holes, so each sits in a solid pad.
  3. The clipped shape is eroded by the corner radius and dilated back with *mitre*
     joins. That removes slivers and spikes a cutter couldn't reach, and leaves sharp
     corners that are guaranteed to accept a fillet of that radius.
  4. Inventor gets the sharp outline (lines + exact keep-out arcs), cuts it through, and
     a real 3D fillet feature rounds the vertical pocket corners. Corners stay editable
     in Inventor instead of being baked into the sketch.

This is the "uniform" style. "spokes" (ribs from hole to hole) is only in the Shaper add-in: addin/Ribs.cs.

Lessons baked in from doing this by hand:
  * SurfaceTypeEnum.kPlaneSurface is 5890 (5891 is a cylinder).
  * Chaining sketch entities through existing SketchPoints lets Inventor's solver drag
    geometry around (radii changed by millimetres). Every entity is created from plain
    coordinates; Inventor adds the coincident constraints itself.
  * Arcs are only recovered for circles we know are there (keep-outs); a generic
    circle fit turns long straight edges into huge arcs with a coin-flip direction.
  * Arc direction comes from the run's own midpoint, never from summed turning.
  * Inventor stores clockwise arcs reversed (start/end swapped). Harmless, but don't
    compare endpoints positionally.
"""

import io
import math
import time
import uuid
from dataclasses import asdict, dataclass, field, replace
from typing import Any, Optional

from functools import lru_cache

try:
    import numpy as np
    import shapely
    from shapely import affinity
    from shapely.geometry import LineString, Point, Polygon
    from shapely.geometry.polygon import orient
    from shapely.ops import polygonize, unary_union
    from shapely.prepared import prep
except ImportError as _exc:  # pragma: no cover - reported by the tool
    _SHAPELY_ERROR = _exc
else:
    _SHAPELY_ERROR = None

PLANE_SURFACE = 5890      # SurfaceTypeEnum.kPlaneSurface
K_CUT = 20482             # PartFeatureOperationEnum.kCutOperation
K_SYMMETRIC = 20995       # PartFeatureExtentDirectionEnum.kSymmetricExtentDirection
HEALTH_OK = 11778         # HealthStatusEnum.kUpToDateHealth

POCKET_FEATURE = "Lightening Pockets"
FILLET_FEATURE = "Pocket Fillets"
POCKET_SKETCH = "Lightening Pockets Sketch"

PLANS: dict[str, dict[str, Any]] = {}


def require_shapely() -> None:
    if _SHAPELY_ERROR is not None:
        raise RuntimeError(
            "Pocketing needs shapely (pip install shapely numpy into the server's venv): "
            f"{_SHAPELY_ERROR}"
        )


def items(c):
    for i in range(1, c.Count + 1):
        yield c.Item(i)


@dataclass
class PocketSettings:
    web: float = 6.0                 # material between pockets
    edge_margin: float = 6.0         # material along the outer edge
    hole_margin: float = 8.0         # material around ordinary holes
    opening_margin: float = 15.0     # material around big openings (bearing tracks etc.)
    opening_area: float = 5000.0     # mm^2: holes larger than this count as openings
    corner_radius: float = 3.2       # pocket corner fillet (1/8" bit = 1.59 mm min)
    min_width: float = 12.0          # drop pockets narrower than this
    min_area: float = 200.0          # drop pockets smaller than this (mm^2)
    cell_sizes: Optional[list] = None
    angles: Optional[list] = None    # truss rotations to try (deg); default 0 and 30
    pocket_penalty: float = 25.0     # prefer fewer, larger pockets (mm^2 per pocket)


# =============================================================================
# geometry
# =============================================================================
def _parts(g):
    if g is None or g.is_empty:
        return []
    if g.geom_type == "Polygon":
        return [g]
    return [x for x in getattr(g, "geoms", []) if x.geom_type == "Polygon" and not x.is_empty]


def as_circle(poly, tol: float = 0.02):
    """(cx, cy, r) if the polygon is a circle, else None."""
    c = poly.centroid
    d = [math.hypot(x - c.x, y - c.y) for x, y in poly.exterior.coords]
    if len(d) > 16 and max(d) - min(d) < tol:
        return (c.x, c.y, sum(d) / len(d))
    return None


class Row(tuple):
    """Keep-out for a line of 3+ equal holes: (hull polygon, unit normal of the row)."""
    __slots__ = ()

    def __new__(cls, geom, normal):
        return super().__new__(cls, (geom, normal))

    def __getnewargs__(self):          # so rows survive pickling to worker processes
        return (self[0], self[1])

    geom = property(lambda self: self[0])
    normal = property(lambda self: self[1])


def group_rows(circles, tol=0.05, min_count=3, max_gap=12.0):
    """Split keep-out circles into rows of >= min_count equal, collinear, closely spaced
    circles (returned as Row hulls) and the remaining single circles. Holes count as one
    row only while the gap between neighbouring keep-outs is too small for a pocket."""
    left = list(range(len(circles)))
    rows = []
    while True:
        best = None
        for a in left:
            for b in left:
                if b <= a:
                    continue
                (x1, y1, r1), (x2, y2, r2) = circles[a], circles[b]
                if abs(r1 - r2) > 0.01:
                    continue
                L = math.hypot(x2 - x1, y2 - y1)
                if L < 1e-6:
                    continue
                dx, dy = (x2 - x1) / L, (y2 - y1) / L
                on_line = [k for k in left if abs(circles[k][2] - r1) <= 0.01 and
                           abs((circles[k][0] - x1) * dy - (circles[k][1] - y1) * dx) < tol]
                on_line.sort(key=lambda k: (circles[k][0] - x1) * dx + (circles[k][1] - y1) * dy)
                runs, run = [], [on_line[0]]
                for prev, cur in zip(on_line, on_line[1:]):
                    gap = math.hypot(circles[cur][0] - circles[prev][0], circles[cur][1] - circles[prev][1]) - 2 * r1
                    if gap <= max_gap:
                        run.append(cur)
                    else:
                        runs.append(run); run = [cur]
                runs.append(run)
                for members in runs:
                    if len(members) >= min_count and (best is None or len(members) > len(best[0])):
                        best = (members, (-dy, dx))
        if not best:
            break
        members, n = best
        hull = unary_union([Point(circles[k][0], circles[k][1]).buffer(circles[k][2], quad_segs=32)
                            for k in members]).convex_hull
        rows.append(Row(hull, n))
        left = [k for k in left if k not in members]
    return rows, [circles[k] for k in left]


def keepouts(outer, holes, s: PocketSettings):
    """Allowed region, exact keep-out circles, small keep-outs.

    Small holes are left out of the region: pockets are trimmed around them with straight cuts."""
    region = outer.buffer(-s.edge_margin, join_style="mitre")
    zones, circles, small = [], [], []
    for h in holes:
        big = h.area > s.opening_area
        k = s.opening_margin if big else s.hole_margin
        c = as_circle(h)
        if c:
            R = c[2] + k
            if big:
                zones.append(Point(c[0], c[1]).buffer(R, quad_segs=64))
                circles.append((c[0], c[1], R))
            else:
                small.append((c[0], c[1], R))
        else:
            if big:
                zones.append(h.buffer(k, quad_segs=32))
            else:
                small.append(h.buffer(k, quad_segs=32))   # trimmed straight, like round holes
    if zones:
        region = region.difference(unary_union(zones))
    if small:
        # lines of bolt holes are trimmed against as one band, parallel to the row
        circ = [k for k in small if isinstance(k, tuple)]
        polys = [k for k in small if not isinstance(k, tuple)]
        rows, singles = group_rows(circ, max_gap=s.min_width)
        small = rows + singles + polys
    return region, circles, small


def lattice(bounds, side, angle_deg, ox, oy, cx, cy):
    """Triangular lattice, rotated about (cx, cy)."""
    h = side * math.sqrt(3) / 2
    minx, miny, maxx, maxy = bounds
    R = math.hypot(maxx - minx, maxy - miny) / 2 + 2 * side
    n = int(R / side) + 2
    m = int(R / h) + 2
    ca, sa = math.cos(math.radians(angle_deg)), math.sin(math.radians(angle_deg))

    def P(i, j):
        x = ox + i * side + j * side / 2
        y = oy + j * h
        return (cx + x * ca - y * sa, cy + x * sa + y * ca)

    cells = []
    for j in range(-m, m + 1):
        for i in range(-n - m, n + m + 1):
            a = P(i, j)
            if abs(a[0] - cx) > R + side or abs(a[1] - cy) > R + side:
                continue
            b, c, d = P(i + 1, j), P(i, j + 1), P(i + 1, j + 1)
            cells.append(Polygon((a, b, c)))
            cells.append(Polygon((b, d, c)))
    return cells


def _halfplanes(opts, L=1e5):
    """Polygons for {x : side * (n . x - bound) >= 0}, one per (n, side, bound), built in one
    vectorized call. Cached: every lattice cell near a keep-out asks for the same cuts.
    Same float operations in the same order as building them one at a time."""
    a = np.array([(n[0], n[1], side, bound) for n, side, bound in opts], dtype=float)
    nx, ny, side, bound = a.T
    tx, ty = -ny, nx
    bx, by = nx * bound, ny * bound
    far = side * L
    p0 = np.stack([bx + tx * L, by + ty * L], -1)
    ring = np.stack([p0, np.stack([bx - tx * L, by - ty * L], -1),
                     np.stack([bx - tx * L + nx * far, by - ty * L + ny * far], -1),
                     np.stack([bx + tx * L + nx * far, by + ty * L + ny * far], -1), p0], axis=1)
    return shapely.polygons(ring)


def _bbox_apart(poly, minx, miny, maxx, maxy):
    a = poly.bounds
    return a[2] < minx or maxx < a[0] or a[3] < miny or maxy < a[1]


def _trim_options(poly, k, normals):
    """Half-planes that clear keep-out k, or None when k doesn't touch poly."""
    if isinstance(k, Row):                           # line of holes: may also cut parallel to it
        if _bbox_apart(poly, *k.geom.bounds) or poly.intersection(k.geom).area < 1e-6:
            return None
        pts = list(k.geom.exterior.coords)
        dirs = list(normals) + [k.normal]
    elif isinstance(k, tuple):                       # keep-out circle (cx, cy, R)
        cx, cy, R = k
        minx, miny, maxx, maxy = poly.bounds         # distance to the box is a lower bound
        if (math.hypot(max(minx - cx, 0.0, cx - maxx), max(miny - cy, 0.0, cy - maxy)) >= R - 1e-9
                or poly.distance(Point(cx, cy)) >= R - 1e-9):
            return None
        return [(n, side, n[0] * cx + n[1] * cy + side * R) for n in normals for side in (-1, 1)]
    else:                                            # keep-out polygon (non-round hole)
        if _bbox_apart(poly, *k.bounds) or poly.intersection(k).area < 1e-6:
            return None
        pts = list(k.exterior.coords)
        dirs = list(normals)
    out = []
    for n in dirs:
        proj = [n[0] * x + n[1] * y for x, y in pts]
        out += [(n, -1, min(proj)), (n, 1, max(proj))]
    return out


def _trim_once(poly, k, normals):
    """Largest piece left after any one of k's straight cuts (all cuts in one shapely call)."""
    opts = _trim_options(poly, k, normals)
    if opts is None:
        return poly
    parts = shapely.get_parts(shapely.intersection(poly, _halfplanes(tuple(opts))))
    parts = parts[(shapely.get_type_id(parts) == 3) & ~shapely.is_empty(parts)]   # polygons only, as _parts
    if not len(parts):
        return Polygon()
    return parts[int(np.argmax(shapely.area(parts)))]   # first largest, as the old loop chose


def _trim_straight(poly, small, normals, max_perm: int = 4, radius: float = 0.0, min_width: float = 0.0):
    """Cut a pocket back from each intruding keep-out with one straight line along a
    lattice direction (or along a row of holes), keeping the larger side. Lines in the
    truss's own directions keep it looking regular. When several keep-outs touch one
    pocket the order matters, so every order is tried (up to max_perm keep-outs)."""
    from itertools import permutations

    hits = [k for k in small if _trim_options(poly, k, normals) is not None]
    if not hits:
        return poly
    def usable(g):
        """Area that survives rounding and the minimum-width rule."""
        if g.is_empty:
            return 0.0
        if not radius:
            return g.area
        e = g.buffer(-radius)
        tot = 0.0
        for ep in _parts(e):
            if not ep.buffer(-max(min_width / 2 - radius, 0.0)).is_empty:
                tot += ep.buffer(radius).area
        return tot

    def where(k):
        if isinstance(k, Row):
            return k.geom
        return Point(k[0], k[1]) if isinstance(k, tuple) else k

    nearest_first = sorted(hits, key=lambda k: poly.distance(where(k)))
    orders = [nearest_first] + (list(permutations(hits)) if len(hits) <= max_perm else [])
    best, best_u = None, -1.0
    for order in orders:
        cur = poly
        for k in order:
            if cur.is_empty:
                break
            cur = _trim_once(cur, k, normals)
        u = usable(cur)
        if u > best_u:
            best, best_u = cur, u
    return best if best is not None else Polygon()


def _pockets_for(region, cells, s: PocketSettings, small=(), normals=()):
    """Rounded pockets: cell shrunk by half a web, clipped, then opened by the corner
    radius (erode + dilate) so every convex corner is a radius-r arc and slivers vanish."""
    r = s.corner_radius
    region_p = prep(region)
    out = []
    for cell in cells:
        if not region_p.intersects(cell):
            continue
        q = cell.buffer(-s.web / 2, join_style="mitre").intersection(region)
        for part in _parts(q):
            if small:
                part = _trim_straight(part, small, normals, radius=r, min_width=s.min_width)
                if part.is_empty:
                    continue
            eroded = part.buffer(-r, join_style="round", quad_segs=16)
            for ep in _parts(eroded):
                if ep.buffer(-(s.min_width / 2 - r)).is_empty:
                    continue
                for rounded in _parts(ep.buffer(r, join_style="round", quad_segs=32)):
                    if rounded.area >= s.min_area:
                        out.append(orient(rounded, 1.0))
    return out


def default_sizes(outer):
    minx, miny, maxx, maxy = outer.bounds
    lim = min(maxx - minx, maxy - miny) / 2.5
    sizes = [x for x in (35, 45, 55, 65, 75, 90) if x <= lim]
    return sizes or [max(20.0, lim)]


def _mirror_axes(outer, holes, tol=0.97):
    """Axes ('x' = mirror left/right, 'y' = top/bottom) the plate itself is symmetric about."""
    minx, miny, maxx, maxy = outer.bounds
    cx, cy = (minx + maxx) / 2, (miny + maxy) / 2
    plate = outer.difference(unary_union(holes)) if holes else outer
    axes = []
    for name, (xf, yf) in (("x", (-1, 1)), ("y", (1, -1))):
        m = affinity.scale(plate, xfact=xf, yfact=yf, origin=(cx, cy))
        if plate.intersection(m).area / plate.area >= tol:
            axes.append(name)
    return axes, (cx, cy)


def _symmetry(pockets, axes, center):
    if not axes or not pockets:
        return 1.0
    u = unary_union(pockets)
    scores = []
    for name in axes:
        xf, yf = (-1, 1) if name == "x" else (1, -1)
        m = affinity.scale(u, xfact=xf, yfact=yf, origin=center)
        scores.append(u.intersection(m).area / u.area)
    return max(scores)


# Worker processes for the layout search (0 = run in this process). The MCP server leaves it
# at 0, since a stdio server shouldn't spawn children; tests/pocket_baseline.py can set it.
WORKERS = 0
_CTX: dict = {}


def _init_worker(ctx):
    _CTX.update(ctx)


def _candidate(job):
    """One lattice (size, rotation, offset): its pockets and score. Reads the plate from _CTX."""
    side, angle, ox, oy = job
    c = _CTX
    s, outer = c["s"], c["outer"]
    cells = lattice(outer.bounds, side, angle, ox, oy, c["cx"], c["cy"])
    normals = [(math.cos(math.radians(angle + a + 90)), math.sin(math.radians(angle + a + 90)))
               for a in (0, 60, 120)]
    pk = _pockets_for(c["region"], cells, s, c["small"], normals)
    for axis in c["axes"]:   # symmetric plate: score the mirrored layout, not the raw one
        pk = _mirror_pockets(pk, axis, c["mcenter"], c["region"], c["small"], s)
    area = sum(p.area for p in pk)
    return {"score": area - s.pocket_penalty * len(pk), "area": area, "pockets": pk,
            "params": {"cell_side": side, "angle": angle, "offset": [round(ox, 3), round(oy, 3)]}}


MIRROR_TOL = 0.01   # mm: mirrored pockets may miss the region/keep-outs by float noise, no more


def _hits_keepout(poly, k) -> bool:
    if isinstance(k, Row):
        return poly.intersection(k.geom).area > MIRROR_TOL
    if isinstance(k, tuple):
        return poly.distance(Point(k[0], k[1])) < k[2] - MIRROR_TOL
    return poly.intersection(k).area > MIRROR_TOL


def _mirror_pockets(pockets, axis, center, region, small, s: PocketSettings):
    """Exactly mirrored pockets for a plate that is symmetric about `axis` ("x": left/right).

    Pockets are trimmed one at a time, so small asymmetries in the holes (and ties between
    equally good trims) leave mirrored pairs looking different. Keep one half and mirror it;
    pockets on the axis are cut to their symmetric core and re-rounded. Where a mirrored pocket
    doesn't fit (a hole that isn't mirrored), the other side keeps the pockets the planner made
    there. Both halves are tried as the source; the one that removes more material wins.
    """
    cx, cy = center
    xf, yf = (-1, 1) if axis == "x" else (1, -1)
    c, lo, hi = (cx, 0, 2) if axis == "x" else (cy, 1, 3)

    def mirror(g):
        return orient(affinity.scale(g, xfact=xf, yfact=yf, origin=(cx, cy)), 1.0)

    def crosses(g):
        b = g.bounds
        return b[lo] < c < b[hi]

    def offset(g):
        return (g.centroid.x if axis == "x" else g.centroid.y) - c

    room = prep(region.buffer(MIRROR_TOL))
    r = s.corner_radius
    mid = []
    for p in pockets:
        if crosses(p):
            core = p.intersection(mirror(p))
            for ep in _parts(core.buffer(-r, join_style="round", quad_segs=16)):
                if ep.buffer(-(s.min_width / 2 - r)).is_empty:
                    continue
                for q in _parts(ep.buffer(r, join_style="round", quad_segs=32)):
                    if q.area >= s.min_area:
                        mid.append(orient(q, 1.0))
    best, best_area = pockets, -1.0
    for sign in (-1, 1):
        out = list(mid)
        mirrored = []
        for p in pockets:
            if crosses(p) or sign * offset(p) <= 0:
                continue
            out.append(p)
            m = mirror(p)
            if room.contains(m) and not any(_hits_keepout(m, k) for k in small):
                mirrored.append(m)
        out += mirrored
        # the other half keeps its own pockets wherever no mirrored one landed
        out += [q for q in pockets if not crosses(q) and sign * offset(q) < 0
                and not any(q.intersects(m) for m in mirrored)]
        area = sum(p.area for p in out)
        if area > best_area + 1e-9:
            best, best_area = out, area
    return best


def make_layout(outer, holes, s: PocketSettings, symmetry_weight: float = 0.6, finalists: int = 16,
                outer_arcs=(), stiffness=None):
    """Search lattice size/rotation/offset. Candidates are scored on removed area; the
    best few are re-ranked to favour layouts that share the plate's own mirror symmetry.
    On a symmetric plate each candidate is mirrored before scoring (see _candidate).
    With stiffness (StiffnessSettings), the best few also get a deflection check, which can
    change the pick (see _pick_for_stiffness)."""
    require_shapely()
    base_region, circles, small = keepouts(outer, holes, s)
    axes, mcenter = _mirror_axes(outer, holes)
    c = outer.centroid
    # lattice through the symmetry centre when there is one, so mirrored layouts exist
    cx, cy = (mcenter if axes else (c.x, c.y))
    jobs = []
    for side in (s.cell_sizes or default_sizes(outer)):
        h = side * math.sqrt(3) / 2
        for angle in (s.angles or (0, 30)):
            for ox in (0, side / 2, side / 4):
                for oy in (0, h / 3, h / 2, 2 * h / 3):
                    jobs.append((side, angle, ox, oy))
    ctx = {"s": s, "outer": outer, "region": base_region, "small": small, "cx": cx, "cy": cy,
           "axes": axes, "mcenter": mcenter}
    _init_worker(ctx)
    t0 = time.time()
    cands = [_candidate(jobs[0])]
    rest = jobs[1:]
    workers = min(WORKERS, len(rest))
    # Worker processes take ~0.6 s to start: only worth it when the search would take >1 s here.
    if workers > 1 and (time.time() - t0) * len(rest) > 1.0:
        from concurrent.futures import ProcessPoolExecutor
        with ProcessPoolExecutor(workers, initializer=_init_worker, initargs=(ctx,)) as ex:
            # independent candidates; map keeps their order, so the pick is the same as in-process
            cands += list(ex.map(_candidate, rest, chunksize=max(1, len(rest) // (workers * 3))))
    else:
        cands += [_candidate(j) for j in rest]
    cands.sort(key=lambda d: -d["score"])
    top = cands[:finalists]
    for d in top:
        d["symmetry"] = _symmetry(d["pockets"], axes, mcenter)
        d["final"] = d["score"] * ((1 - symmetry_weight) + symmetry_weight * d["symmetry"])
    best = max(top, key=lambda d: d["final"])
    report = None
    if stiffness is not None:
        best, report = _pick_for_stiffness(outer, holes, s, stiffness, top)
    best["stiffness"] = report
    best["params"]["symmetry"] = round(best["symmetry"], 3)
    best["params"]["plate_mirror_axes"] = axes
    best["circles"] = circles
    # The pocket edge along a curved plate edge is that arc offset by edge_margin (inward
    # for a convex edge, outward for a notch). Listing both lets ring_entities draw it as
    # a real arc instead of the polygon's short chords.
    best["edge_circles"] = [(cx, cy, r + d) for cx, cy, r in outer_arcs
                            for d in (-s.edge_margin, s.edge_margin) if r + d > 0]
    best["small_keepouts"] = small
    best["region"] = base_region
    return best


# =============================================================================
# stiffness (optional): how far a pocketed plate deflects, and the odds it bends too far
# =============================================================================
# Off unless a StiffnessSettings is passed to make_layout/plan; the default plan is unchanged.
#
# Model: the plate (outer minus holes minus pockets) on a square grid. Out of plane: ACM
# Kirchhoff plate rectangles; in plane: bilinear plane-stress quads. A flat plate keeps the
# two apart, so each is its own linear system. Each element's stiffness is scaled by the
# fraction of it that is metal (void = 1e-6), so a web a fraction of an element wider shows.
# Mounting holes (smaller than opening_area) act as rigid rings, like a bolt in them: the
# plate is condensed to 3 dof per hole (u, v, w) with one solve, and every load case after
# that is a tiny system. A load case loads one hole and holds the support holes.
# It can't capture: shear and torsion of webs about as wide as the plate is thick (thin-plate
# theory), bolt slip or bearing (holes are rigid rings), buckling or anything nonlinear, stress,
# and it runs stiff in plane for narrow webs (bilinear quads). Trust it to rank layouts more
# than for the last 20% of an absolute number.


@dataclass
class StiffnessSettings:
    """Stiffness check and Monte Carlo load run. Units: mm, N, MPa."""
    thickness: Optional[float] = None     # plate thickness; plan() reads it from the part
    E: float = 68900.0                    # Young's modulus (6061-T6)
    nu: float = 0.33
    load: float = 50.0                    # mean load at a mounting hole (N)
    load_sd: float = 0.3                  # spread of the load, as a fraction of `load`
    direction: str = "any"                # "any", "normal" (through the plate) or "in_plane"
    load_holes: Optional[list] = None     # indices into stiffness["mounting_holes"]; default all
    support_holes: Optional[list] = None  # held holes; default all. The loaded hole is never held.
    thickness_tol: float = 0.13           # stock thickness +- (uniform); 0.005" on 1/4" plate
    web_tol: float = 0.1                  # machined web and margin width +- (uniform)
    limit: Optional[float] = None         # deflection limit at the loaded hole (mm)
    max_exceed: float = 0.05              # with a limit: highest acceptable chance of passing it
    samples: int = 2000
    element: float = 2.5                  # grid size (mm); webs want ~2 elements across
    finalists: int = 6                    # how many of the top layouts get checked
    seed: int = 0


_CORNERS = ((0, 0), (1, 0), (1, 1), (0, 1))   # element nodes (di, dj), counter-clockwise


@lru_cache(maxsize=8)
def _plate_ke(h, E, nu, t):
    """Stiffness of one h x h element: ACM plate (w, dw/dx, dw/dy per node) and plane stress (u, v)."""
    pw = ((0, 0), (1, 0), (0, 1), (2, 0), (1, 1), (0, 2), (3, 0), (2, 1), (1, 2), (0, 3), (3, 1), (1, 3))

    def mono(x, y, dx, dy):   # d^dx/dx d^dy/dy of each ACM monomial x^a y^b
        return [0.0 if a < dx or b < dy else
                math.prod(range(a - dx + 1, a + 1)) * math.prod(range(b - dy + 1, b + 1)) * x ** (a - dx) * y ** (b - dy)
                for a, b in pw]

    Ci = np.linalg.inv(np.array([mono(di * h, dj * h, *d) for di, dj in _CORNERS for d in ((0, 0), (1, 0), (0, 1))]))
    iso = np.array([[1, nu, 0], [nu, 1, 0], [0, 0, (1 - nu) / 2]])
    Db = E * t ** 3 / (12 * (1 - nu ** 2)) * iso
    Dm = E * t / (1 - nu ** 2) * iso
    kb = np.zeros((12, 12))
    g3, w3 = (-math.sqrt(0.6), 0.0, math.sqrt(0.6)), (5 / 9, 8 / 9, 5 / 9)
    for xi, wi in zip(g3, w3):
        for eta, wj in zip(g3, w3):
            x, y = (xi + 1) * h / 2, (eta + 1) * h / 2
            B = np.array([mono(x, y, 2, 0), mono(x, y, 0, 2), [2 * v for v in mono(x, y, 1, 1)]]) @ Ci
            kb += wi * wj * (h / 2) ** 2 * B.T @ Db @ B
    km = np.zeros((8, 8))
    g2 = 1 / math.sqrt(3)
    for xi in (-g2, g2):
        for eta in (-g2, g2):
            B = np.zeros((3, 8))
            for a, (di, dj) in enumerate(_CORNERS):
                xa, ya = 2 * di - 1, 2 * dj - 1
                dx, dy = xa * (1 + ya * eta) / (2 * h), ya * (1 + xa * xi) / (2 * h)
                B[0, 2 * a], B[1, 2 * a + 1], B[2, 2 * a], B[2, 2 * a + 1] = dx, dy, dy, dx
            km += (h / 2) ** 2 * B.T @ Dm @ B
    return kb, km


def _grid_solve(frac, ke, dof, fixed, presc, loads):
    """K u = f on a grid of square elements. frac: (ny, nx) metal fraction per element, row j at
    y = j*h. Nodes are numbered row by row, so K is block-tridiagonal with one block per row of
    nodes, and block elimination solves it without scipy. fixed: (nnodes*dof,) bool, held at
    presc (ndof, m); loads (ndof, m). Returns (u, K u - loads): displacements and reactions."""
    ny, nx = frac.shape
    n = (nx + 1) * dof
    m = loads.shape[1]
    J, I = np.divmod(np.arange(ny * nx), nx)
    f = np.maximum(frac.ravel(), 1e-6)
    loc = [(dj, di * dof + d) for di, dj in _CORNERS for d in range(dof)]   # local dof -> (row step, offset in row)
    edofs = np.stack([(J + dj) * n + I * dof + o for dj, o in loc], 1)       # (ne, 4*dof) global dofs
    # diagonal blocks (same node row) first, then row j+1 against row j (its transpose is implied)
    idx, val = [], []
    for p, (djp, op) in enumerate(loc):
        for q, (djq, oq) in enumerate(loc):
            if djp == djq or djp == 1:
                base = (J + djp) * n * n if djp == djq else ((ny + 1) + J) * n * n
                idx.append(base + (I * dof + op) * n + I * dof + oq)
                val.append(f * ke[p, q])
    K = np.bincount(np.concatenate(idx), np.concatenate(val), (2 * ny + 1) * n * n).reshape(2 * ny + 1, n, n)
    D, L = K[:ny + 1], K[ny + 1:]

    def apply(u):   # K u, element by element (the blocks get edited below)
        out = np.zeros((len(fixed), u.shape[1]))
        np.add.at(out, edofs.ravel(), (np.einsum("pq,eqm->epm", ke, u[edofs]) * f[:, None, None]).reshape(-1, u.shape[1]))
        return out

    held = np.where(fixed[:, None], presc, 0.0)
    b = loads - apply(held)
    b[fixed] = presc[fixed]
    fx = fixed.reshape(ny + 1, n)
    for j in range(ny + 1):            # held dofs: their rows/columns become identity
        D[j][fx[j], :] = 0
        D[j][:, fx[j]] = 0
        D[j][fx[j], fx[j]] = 1
        if j < ny:
            L[j][fx[j + 1], :] = 0
            L[j][:, fx[j]] = 0
    b = b.reshape(ny + 1, n, m)
    G, z = [], []
    for j in range(ny + 1):
        Dp = D[j] - L[j - 1] @ G[-1] if j else D[0]
        rhs = b[j] - L[j - 1] @ z[-1] if j else b[0]
        sol = np.linalg.solve(Dp, np.hstack([L[j].T, rhs]) if j < ny else rhs)
        if j < ny:
            G.append(sol[:, :n])
        z.append(sol[:, -m:])
    x = [z[-1]]
    for j in range(ny - 1, -1, -1):
        x.append(z[j] - G[j] @ x[-1])
    u = np.concatenate(x[::-1])
    return u, apply(u) - loads


def _metal_fraction(solid, x0, y0, h, nx, ny):
    """Fraction of each grid element that is metal: exact on the boundary, 0/1 elsewhere."""
    X, Y = np.meshgrid(x0 + (np.arange(nx) + 0.5) * h, y0 + (np.arange(ny) + 0.5) * h)
    shapely.prepare(solid)
    frac = shapely.contains_xy(solid, X, Y).astype(float)
    near = shapely.distance(solid.boundary, shapely.points(X, Y)) < h * 0.7072
    boxes = shapely.box(X[near] - h / 2, Y[near] - h / 2, X[near] + h / 2, Y[near] + h / 2)
    frac[near] = shapely.area(shapely.intersection(boxes, solid)) / (h * h)
    return frac


def _hole_compliance(outer, holes, pockets, st: StiffnessSettings, t):
    """Per mounting hole: how far it moves (u, v, w) per newton of (Fx, Fy, Fz) on it, with the
    support holes held: membrane (nh, 2, 2) and bending (nh,) compliances, mm/N."""
    h = st.element
    minx, miny, maxx, maxy = outer.bounds
    swap = maxx - minx > maxy - miny           # blocks run along the short side (smaller, faster)
    if swap:
        flip = lambda g: affinity.affine_transform(g, [0, 1, 1, 0, 0, 0])   # noqa: E731
        outer, holes, pockets = flip(outer), [flip(g) for g in holes], [flip(g) for g in pockets]
        minx, miny, maxx, maxy = outer.bounds
    nx, ny = math.ceil((maxx - minx) / h), math.ceil((maxy - miny) / h)
    solid = outer.difference(unary_union(list(holes) + list(pockets)))
    frac = _metal_fraction(solid, minx, miny, h, nx, ny)
    # rim nodes: touch metal and lie within one element of the hole
    pad = np.pad(frac, 1)
    touch = (np.maximum(np.maximum(pad[:-1, :-1], pad[:-1, 1:]), np.maximum(pad[1:, :-1], pad[1:, 1:])) > 0).ravel()
    NX, NY = np.meshgrid(minx + np.arange(nx + 1) * h, miny + np.arange(ny + 1) * h)
    X, Y = NX.ravel(), NY.ravel()
    owner = np.full(len(X), -1)
    for k, hole in enumerate(holes):
        x0, y0, x1, y1 = hole.bounds
        near = np.flatnonzero((owner < 0) & touch & (X >= x0 - h) & (X <= x1 + h) & (Y >= y0 - h) & (Y <= y1 + h))
        owner[near[shapely.distance(hole, shapely.points(X[near], Y[near])) <= h]] = k
    nh, N = len(holes), len(X)
    kb, km = _plate_ke(h, st.E, st.nu, t)
    S = {}
    for name, ke, dof, comps in (("m", km, 2, (0, 1)), ("b", kb, 3, (0,))):
        fixed = np.zeros((N, dof), bool)
        fixed[owner >= 0, :len(comps)] = True
        presc = np.zeros((N, dof, nh * len(comps)))
        for k in range(nh):
            for ci, c in enumerate(comps):
                presc[owner == k, c, k * len(comps) + ci] = 1.0
        _, r = _grid_solve(frac, ke, dof, fixed.ravel(), presc.reshape(N * dof, -1), np.zeros((N * dof, presc.shape[2])))
        r = r.reshape(N, dof, -1)
        S[name] = np.array([[r[owner == k2, c2, col].sum() for col in range(presc.shape[2])]
                            for k2 in range(nh) for c2 in comps])
    sup = set(range(nh) if st.support_holes is None else st.support_holes)
    Cm, Cb = np.zeros((nh, 2, 2)), np.zeros(nh)
    for k in range(nh):
        free = [i for i in range(nh) if i == k or i not in sup]
        if len(free) == nh:
            raise ValueError("Hold at least one hole other than the loaded one (support_holes).")
        im = [2 * i + c for i in free for c in (0, 1)]
        pos = free.index(k)
        Cm[k] = np.linalg.inv(S["m"][np.ix_(im, im)])[2 * pos:2 * pos + 2, 2 * pos:2 * pos + 2]
        Cb[k] = np.linalg.inv(S["b"][np.ix_(free, free)])[pos, pos]
    if swap:
        Cm = Cm[:, ::-1, ::-1]
    return Cm, Cb


def _deflection_stats(levels, st: StiffnessSettings, t0, load_idx):
    """Monte Carlo over load, direction, hole, plate thickness and web width. levels: compliances
    at web change -web_tol, 0, +web_tol (or one level). Deflection = how far the loaded hole moves."""
    rng = np.random.default_rng(st.seed)
    n = st.samples
    k = rng.choice(load_idx, n)
    mag = np.abs(rng.normal(st.load, st.load_sd * st.load, n))
    if st.direction == "normal":
        d = np.zeros((n, 3))
        d[:, 2] = 1.0
    elif st.direction == "in_plane":
        a = rng.uniform(0, 2 * math.pi, n)
        d = np.stack([np.cos(a), np.sin(a), np.zeros(n)], 1)
    else:
        d = rng.normal(size=(n, 3))
        d /= np.linalg.norm(d, axis=1, keepdims=True)
    F = d * mag[:, None]
    t = t0 + rng.uniform(-st.thickness_tol, st.thickness_tol, n)
    dw = rng.uniform(-st.web_tol, st.web_tol, n) if len(levels) == 3 else np.zeros(n)
    s = dw / st.web_tol if st.web_tol else dw        # -1 .. 1 across the three levels
    lo, hi = np.where(s < 0, 0, 1), np.where(s < 0, 1, 2)
    wgt = np.where(s < 0, s + 1, s)
    Cm = np.array([lv[0] for lv in levels])          # (nl, nh, 2, 2)
    Cb = np.array([lv[1] for lv in levels])          # (nl, nh)
    if len(levels) == 1:
        lo = hi = np.zeros(n, int)
    cm = Cm[lo, k] * (1 - wgt)[:, None, None] + Cm[hi, k] * wgt[:, None, None]
    cb = Cb[lo, k] * (1 - wgt) + Cb[hi, k] * wgt
    uv = np.einsum("nij,nj->ni", cm, F[:, :2]) * (t0 / t)[:, None]
    w = cb * F[:, 2] * (t0 / t) ** 3
    defl = np.sqrt((uv ** 2).sum(1) + w ** 2)
    out = {"mean_mm": round(float(defl.mean()), 4), "worst_mm": round(float(defl.max()), 4),
           "p95_mm": round(float(np.percentile(defl, 95)), 4)}
    if st.limit is not None:
        out["p_exceed"] = round(float((defl > st.limit).mean()), 4)
    return out


def _pick_for_stiffness(outer, holes, s: PocketSettings, st: StiffnessSettings, top):
    """Check the best few layouts by the usual score. With a limit, pick the best-scoring one whose
    chance of passing it is at most max_exceed, else the one least likely to; without a limit the
    pick is unchanged and the numbers are there to compare."""
    checked = sorted(top, key=lambda d: -d["final"])[:max(1, st.finalists)]
    rows = []
    for d in checked:
        d["_stiff"] = check_stiffness(outer, holes, d["pockets"], s, st)
        rows.append({**{k: d["params"][k] for k in ("cell_side", "angle", "offset")},
                     "removed_mm2": round(d["area"], 1), **d["_stiff"]})
    plain = check_stiffness(outer, holes, [], s, st)
    if st.limit is None:
        pick, note = checked[0], "No deflection limit given, so the usual layout is picked; compare the numbers."
    else:
        ok = [d for d in checked if d["_stiff"]["p_exceed"] <= st.max_exceed]
        if ok:
            pick, note = ok[0], f"Best-scoring layout that goes past {st.limit} mm in at most {st.max_exceed:.0%} of load cases."
        else:
            pick = min(checked, key=lambda d: (d["_stiff"]["p_exceed"], d["_stiff"]["mean_mm"]))
            note = (f"No checked layout stays under {st.limit} mm often enough (the plain plate goes past it in "
                    f"{plain['p_exceed']:.0%} of cases); picked the one least likely to.")
    if st.support_holes is None:
        note += (" Every other mounting hole was held, which makes most plates look very stiff: set support_holes"
                 " to the holes that bolt to the robot and load_holes to where the load comes in.")
    mount = [g for g in holes if g.area < s.opening_area]
    report = {"note": note, "picked": checked.index(pick), "layouts": rows, "plain_plate": plain,
              "mounting_holes": [[round(g.centroid.x, 1), round(g.centroid.y, 1)] for g in mount],
              "settings": asdict(st)}
    return pick, report


def check_stiffness(outer, holes, pockets, s: PocketSettings, st: StiffnessSettings) -> dict[str, Any]:
    """Deflection statistics for one layout (pockets=[] for the plain plate)."""
    mount = [g for g in holes if g.area < s.opening_area]
    if len(mount) < 2:
        raise ValueError("The stiffness check needs at least two mounting holes (one loaded, one held).")
    if st.thickness is None:
        raise ValueError("StiffnessSettings.thickness is not set.")
    load_idx = list(range(len(mount))) if st.load_holes is None else list(st.load_holes)
    if any(not 0 <= i < len(mount) for i in load_idx + list(st.support_holes or [])) or not load_idx:
        raise ValueError(f"load_holes and support_holes are indices 0..{len(mount) - 1} into mounting_holes.")
    big = [g for g in holes if g.area >= s.opening_area]     # free edges, not mounting points
    deltas = (-st.web_tol, 0.0, st.web_tol) if pockets and st.web_tol else (0.0,)
    # a web wider by dw means every pocket edge moves in by dw/2
    plate = outer.difference(unary_union(big)) if big else outer
    levels = [_hole_compliance(plate, mount, [p.buffer(-dw / 2, join_style="mitre") if dw else p for p in pockets],
                               st, st.thickness) for dw in deltas]
    return _deflection_stats(levels, st, st.thickness, load_idx)


# ---------------------------------------------------------------- outline -> entities
def _ang(c, q):
    return math.atan2(q[1] - c[1], q[0] - c[0])


def _circle3(p1, p2, p3):
    ax, ay = p1; bx, by = p2; cx, cy = p3
    d = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by))
    if abs(d) < 1e-12:
        return None
    ux = ((ax * ax + ay * ay) * (by - cy) + (bx * bx + by * by) * (cy - ay) + (cx * cx + cy * cy) * (ay - by)) / d
    uy = ((ax * ax + ay * ay) * (cx - bx) + (bx * bx + by * by) * (ax - cx) + (cx * cx + cy * cy) * (bx - ax)) / d
    return ux, uy, math.hypot(ax - ux, ay - uy)


def _center_from_chord(p, q, r, near):
    mx, my = (p[0] + q[0]) / 2, (p[1] + q[1]) / 2
    dx, dy = q[0] - p[0], q[1] - p[1]
    half = math.hypot(dx, dy) / 2
    if half < 1e-12 or half > r:
        return None
    h = math.sqrt(max(r * r - half * half, 0.0))
    ux, uy = -dy / (2 * half), dx / (2 * half)
    c1, c2 = (mx + ux * h, my + uy * h), (mx - ux * h, my - uy * h)
    return c1 if math.dist(c1, near) <= math.dist(c2, near) else c2


# primitives: ('L', point, unit dir) | ('C', centre, R)
def _prim(e):
    if e[0] == "line":
        (x1, y1), (x2, y2) = e[1], e[2]
        L = math.hypot(x2 - x1, y2 - y1)
        return None if L < 1e-9 else ("L", (x1, y1), ((x2 - x1) / L, (y2 - y1) / L))
    if e[0] == "arc" and e[6]:
        return ("C", e[3], e[5])
    return None


def _offset_line(prim, r, toward):
    _, (px, py), (dx, dy) = prim
    nx, ny = -dy, dx
    side = 1.0 if (toward[0] - px) * nx + (toward[1] - py) * ny >= 0 else -1.0
    return (px + nx * r * side, py + ny * r * side), (dx, dy)


def _line_line(p1, d1, p2, d2):
    den = d1[0] * d2[1] - d1[1] * d2[0]
    if abs(den) < 1e-12:
        return []
    t = ((p2[0] - p1[0]) * d2[1] - (p2[1] - p1[1]) * d2[0]) / den
    return [(p1[0] + d1[0] * t, p1[1] + d1[1] * t)]


def _line_circle(p, d, c, R):
    fx, fy = p[0] - c[0], p[1] - c[1]
    bb = fx * d[0] + fy * d[1]
    disc = bb * bb - (fx * fx + fy * fy - R * R)
    if disc < 0:
        return []
    sq = math.sqrt(disc)
    return [(p[0] + d[0] * t, p[1] + d[1] * t) for t in (-bb - sq, -bb + sq)]


def _circle_circle(c1, r1, c2, r2):
    dx, dy = c2[0] - c1[0], c2[1] - c1[1]
    D = math.hypot(dx, dy)
    if D < 1e-12 or D > r1 + r2 or D < abs(r1 - r2):
        return []
    a = (r1 * r1 - r2 * r2 + D * D) / (2 * D)
    h = math.sqrt(max(r1 * r1 - a * a, 0.0))
    mx, my = c1[0] + a * dx / D, c1[1] + a * dy / D
    return [(mx - h * dy / D, my + h * dx / D), (mx + h * dy / D, my - h * dx / D)]


def _intersections(pa, pb):
    if pa[0] == "L" and pb[0] == "L":
        return _line_line(pa[1], pa[2], pb[1], pb[2])
    if pa[0] == "L" or pb[0] == "L":
        lp, cp = (pa, pb) if pa[0] == "L" else (pb, pa)
        return _line_circle(lp[1], lp[2], cp[1], cp[2])
    return _circle_circle(pa[1], pa[2], pb[1], pb[2])


def _tangent_point(prim, ctr):
    if prim[0] == "L":
        _, (px, py), (dx, dy) = prim
        t = (ctr[0] - px) * dx + (ctr[1] - py) * dy
        return (px + dx * t, py + dy * t)
    _, (cx, cy), R = prim
    d = math.hypot(ctr[0] - cx, ctr[1] - cy)
    return (cx + (ctr[0] - cx) * R / d, cy + (ctr[1] - cy) * R / d)


def _exact_fillet(pa, pb, r, approx):
    """Centre of a radius-r fillet tangent to both primitives, near `approx`."""
    def grow(prim):
        _, c, R = prim
        return R + r if math.dist(approx, c) > R else R - r

    if pa[0] == "L" and pb[0] == "L":
        (o1, d1), (o2, d2) = _offset_line(pa, r, approx), _offset_line(pb, r, approx)
        cands = _line_line(o1, d1, o2, d2)
    elif pa[0] == "L" or pb[0] == "L":
        lp, cp = (pa, pb) if pa[0] == "L" else (pb, pa)
        o, d = _offset_line(lp, r, approx)
        cands = _line_circle(o, d, cp[1], grow(cp))
    else:
        cands = _circle_circle(pa[1], grow(pa), pb[1], grow(pb))
    cands = [q for q in cands if math.dist(q, approx) < 0.5]
    return min(cands, key=lambda q: math.dist(q, approx)) if cands else None


def ring_entities(coords, circles, fillet_r, tol: float = 0.02):
    """Rounded ring -> entities ['line', p, q] | ['arc', p, q, centre, ccw, R, known].

    Arcs are only accepted for radii we know exist: keep-out circles (known=True) and
    the corner radius (known=False). Afterwards keep-out arcs are snapped onto their
    circle and every corner arc is re-solved to be exactly tangent to its neighbours.
    """
    pts = []
    for q in list(coords)[:-1]:
        if not pts or math.dist(pts[-1], q) > 1e-4:
            pts.append(tuple(q))
    if len(pts) > 1 and math.dist(pts[0], pts[-1]) <= 1e-4:
        pts.pop()
    n = len(pts)
    k = max(range(n), key=lambda i: math.dist(pts[i], pts[(i + 1) % n]))
    pts = pts[k:] + pts[:k]
    pts.append(pts[0])
    N = len(pts)

    def match(run):
        for cx, cy, R in circles:
            if all(abs(math.hypot(x - cx, y - cy) - R) < tol for x, y in run):
                return (cx, cy), R, True
        c = _circle3(run[0], run[len(run) // 2], run[-1])
        if c and abs(c[2] - fillet_r) < tol and all(
                abs(math.hypot(x - c[0], y - c[1]) - fillet_r) < tol for x, y in run):
            return (c[0], c[1]), fillet_r, False
        return None

    ents, i = [], 0
    while i < N - 1:
        best = None
        j = i + 2
        while j < N:
            m = match(pts[i:j + 1])
            if not m:
                break
            best = (j, m)
            j += 1
        if best:
            j, (ctr, R, known) = best
            run = pts[i:j + 1]
            if not known:
                ctr = _center_from_chord(run[0], run[-1], R, ctr) or ctr
            a0, am, a1 = _ang(ctr, run[0]), _ang(ctr, run[len(run) // 2]), _ang(ctr, run[-1])
            ccw = (am - a0) % (2 * math.pi) < (a1 - a0) % (2 * math.pi)
            ents.append(["arc", run[0], run[-1], ctr, ccw, R, known])
            i = j
            continue
        a, b = pts[i], pts[i + 1]
        if ents and ents[-1][0] == "line":
            p0, p1 = ents[-1][1], ents[-1][2]
            v1 = (p1[0] - p0[0], p1[1] - p0[1]); v2 = (b[0] - a[0], b[1] - a[1])
            if abs(v1[0] * v2[1] - v1[1] * v2[0]) < 1e-5 * math.hypot(*v1) * math.hypot(*v2):
                ents[-1][2] = b
                i += 1
                continue
        ents.append(["line", a, b])
        i += 1

    n = len(ents)
    for k, e in enumerate(ents):          # snap keep-out arcs onto their circle
        if e[0] == "arc" and e[6]:
            (cx, cy), R = e[3], e[5]
            for end in (1, 2):
                x, y = e[end]
                d = math.hypot(x - cx, y - cy)
                q = (cx + (x - cx) * R / d, cy + (y - cy) * R / d)
                e[end] = q
                ents[(k - 1) % n if end == 1 else (k + 1) % n][2 if end == 1 else 1] = q
    for k, e in enumerate(ents):          # exact tangent corner fillets
        if e[0] == "arc" and not e[6]:
            a, b = ents[(k - 1) % n], ents[(k + 1) % n]
            pa, pb = _prim(a), _prim(b)
            ctr = _exact_fillet(pa, pb, e[5], e[3]) if pa and pb else None
            if ctr:
                ta, tb = _tangent_point(pa, ctr), _tangent_point(pb, ctr)
                e[3], e[1], e[2] = ctr, ta, tb
                a[2], b[1] = ta, tb
    return ents


def unfillet(ents, max_setback_factor: float = 3.0):
    """Replace corner arcs by the sharp corner of their neighbours.

    Returns (entities, corner points). A corner is only sharpened when both neighbours
    are exact primitives and the corner isn't so acute that a 3D fillet would struggle
    (setback > max_setback_factor * r); those arcs stay in the sketch.
    """
    ents = [list(e) for e in ents]
    corners = []
    k = 0
    while k < len(ents):
        e = ents[k]
        n = len(ents)
        if e[0] == "arc" and not e[6] and n >= 3:
            a, b = ents[(k - 1) % n], ents[(k + 1) % n]
            pa, pb = _prim(a), _prim(b)
            if pa and pb:
                mid_ang = _ang(e[3], e[1]) + ((_ang(e[3], e[2]) - _ang(e[3], e[1])) % (2 * math.pi)) / 2
                mid = (e[3][0] + e[5] * math.cos(mid_ang), e[3][1] + e[5] * math.sin(mid_ang))
                cands = _intersections(pa, pb)
                if cands:
                    corner = min(cands, key=lambda q: math.dist(q, mid))
                    setback = max(math.dist(corner, e[1]), math.dist(corner, e[2]))
                    if setback <= max_setback_factor * e[5]:
                        a[2] = corner
                        b[1] = corner
                        del ents[k]
                        corners.append(corner)
                        continue
        k += 1
    return ents, corners


def entities_to_polygon(ents, step_deg: float = 0.5):
    pts = []
    for e in ents:
        if e[0] == "line":
            pts += [e[1], e[2]]
        else:
            (sx, sy), (ex, ey), (cx, cy), ccw = e[1], e[2], e[3], e[4]
            r = math.hypot(sx - cx, sy - cy)
            a0 = math.atan2(sy - cy, sx - cx)
            sweep = (math.atan2(ey - cy, ex - cx) - a0) % (2 * math.pi)
            if not ccw:
                sweep -= 2 * math.pi
            k = max(2, int(abs(math.degrees(sweep)) / step_deg))
            arc = [(cx + r * math.cos(a0 + sweep * t / k), cy + r * math.sin(a0 + sweep * t / k))
                   for t in range(k + 1)]
            arc[0], arc[-1] = e[1], e[2]   # exact shared endpoints, no 1e-14 slivers
            pts += arc
    clean = []
    for q in pts:
        if not clean or math.dist(clean[-1], q) > 1e-9:
            clean.append(q)
    return Polygon(clean)


def _round_corners_preview(sharp_ents, corners, r):
    """Approximate the 3D-filleted result in 2D (for verification only)."""
    poly = entities_to_polygon(sharp_ents, 0.25)
    if not corners:
        return poly
    cut = unary_union([Point(c).buffer(r * 4) for c in corners])
    rounded_local = poly.buffer(-r, join_style="round", quad_segs=32).buffer(r, join_style="round", quad_segs=32)
    return poly.difference(cut).union(rounded_local.intersection(cut))


def pocket_drawing(rounded, circles, radius):
    """(entities for the sketch, corner points for 3D fillets, kept sketch arcs, fallback)."""
    ring = rounded.exterior
    ents = ring_entities(ring.coords, circles, radius)
    ok = True
    q = entities_to_polygon(ents, 0.25)
    if not q.is_valid or ring.hausdorff_distance(q.exterior) > 0.05:
        ok = False
    if ok:
        sharp, corners = unfillet(ents)
        sp = entities_to_polygon(sharp, 0.25)
        if sp.is_valid and sp.buffer(0.02).contains(rounded):
            check = _round_corners_preview(sharp, corners, radius)
            if check.symmetric_difference(rounded).area < 0.01 * rounded.area + 1.0:
                kept = sum(1 for e in sharp if e[0] == "arc" and not e[6])
                return [tuple(e[:5]) if e[0] == "arc" else tuple(e) for e in sharp], corners, kept, False
        # sharpening didn't check out: draw the rounded outline as-is
        return [tuple(e[:5]) if e[0] == "arc" else tuple(e) for e in ents], [], len(ents), False
    simple = orient(Polygon(ring.coords).simplify(0.005), 1.0)
    c = list(simple.exterior.coords)
    return [("line", tuple(c[t]), tuple(c[t + 1])) for t in range(len(c) - 1)], [], 0, True


# ---------------------------------------------------------------- preview
def render_preview(outer, holes, layout, title: str = "", size: int = 900) -> bytes:
    from PIL import Image as PILImage, ImageDraw

    minx, miny, maxx, maxy = outer.bounds
    pad = 20
    scale = (size - 2 * pad) / max(maxx - minx, maxy - miny)
    W = int((maxx - minx) * scale) + 2 * pad
    H = int((maxy - miny) * scale) + 2 * pad + 28
    img = PILImage.new("RGB", (W, H), (255, 255, 255))
    dr = ImageDraw.Draw(img)

    def tr(coords):
        return [(pad + (x - minx) * scale, 28 + pad + (maxy - y) * scale) for x, y in coords]

    dr.polygon(tr(outer.exterior.coords), fill=(201, 206, 214), outline=(90, 90, 90))
    for k in layout.get("small_keepouts", []):
        g = k.geom if isinstance(k, Row) else (None if isinstance(k, tuple) else k)
        if g is not None:
            dr.polygon(tr(g.exterior.coords), outline=(225, 140, 0))
    for (cx, cy, R) in list(layout["circles"]) + [k for k in layout.get("small_keepouts", [])
                                                  if isinstance(k, tuple) and not isinstance(k, Row)]:
        dr.ellipse([*tr([(cx - R, cy + R)])[0], *tr([(cx + R, cy - R)])[0]], outline=(225, 140, 0))
    for rounded in layout["pockets"]:
        dr.polygon(tr(rounded.exterior.coords), fill=(43, 108, 176))
    for h in holes:
        dr.polygon(tr(h.exterior.coords), fill=(255, 255, 255), outline=(60, 60, 60))
    dr.text((pad, 8), title, fill=(20, 20, 20))
    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()


# =============================================================================
# Inventor
# =============================================================================
def _vec(v):
    return (v.X, v.Y, v.Z)


def planar_faces(cd):
    faces = []
    for body in items(cd.SurfaceBodies):
        for f in items(body.Faces):
            if f.SurfaceType == PLANE_SURFACE:
                faces.append(f)
    return faces


def plate_faces(cd):
    """Largest planar face, its opposite face, and the plate thickness (cm)."""
    faces = sorted(planar_faces(cd), key=lambda f: -f.Evaluator.Area)
    if len(faces) < 2:
        raise RuntimeError("This part has no pair of large flat faces; it doesn't look like a plate.")
    top = faces[0]
    n = _vec(top.Geometry.Normal)
    p0 = _vec(top.Geometry.RootPoint)
    for f in faces[1:]:
        m = _vec(f.Geometry.Normal)
        if abs(sum(a * b for a, b in zip(n, m))) > 0.9999:  # plane normals ignore face sense
            q = _vec(f.Geometry.RootPoint)
            t = abs(sum((qi - pi) * ni for qi, pi, ni in zip(q, p0, n)))
            if f.Evaluator.Area > 0.5 * top.Evaluator.Area and t > 1e-4:
                return top, f, t
    raise RuntimeError("Couldn't find the plate's opposite face (is it a flat plate of uniform thickness?).")


def _edge_points(faces):
    """A point (cm) on every edge of the plate's faces: moves when a hole or the outline does."""
    return [_vec(e.PointOnEdge) for f in faces for e in items(f.Edges)]


def _same_points(a, b, tol=1e-3):
    """Same points in any order, within tol (cm)."""
    def covered(xs, ys):
        return all(any(math.dist(x, y) < tol for y in ys) for x in xs)
    return len(a) == len(b) and covered(a, b) and covered(b, a)


def _pt(sp):
    g = sp.Geometry
    return (round(g.X * 10, 6), round(g.Y * 10, 6))


def _arc_pts(a):
    c = a.CenterSketchPoint.Geometry
    cx, cy, r = c.X * 10, c.Y * 10, a.Radius * 10
    s, e = _pt(a.StartSketchPoint), _pt(a.EndSketchPoint)
    a0 = math.atan2(s[1] - cy, s[0] - cx)
    sweep = a.SweepAngle
    for sw in (a.SweepAngle, -a.SweepAngle):
        end = (cx + r * math.cos(a0 + sw), cy + r * math.sin(a0 + sw))
        if math.hypot(end[0] - e[0], end[1] - e[1]) < 1e-3:
            sweep = sw
            break
    k = max(8, int(abs(sweep) / (2 * math.pi) * 128))
    pts = [(cx + r * math.cos(a0 + sweep * i / k), cy + r * math.sin(a0 + sweep * i / k)) for i in range(k + 1)]
    pts[0], pts[-1] = s, e
    return pts


def _sketch_frame(app, sk):
    """Model-space (cm) images of sketch points (0,0), (1 mm, 0), (0, 1 mm)."""
    tg = app.TransientGeometry
    out = []
    for x, y in ((0, 0), (0.1, 0), (0, 0.1)):
        p = sk.SketchToModelSpace(tg.CreatePoint2d(x, y))
        out.append((p.X, p.Y, p.Z))
    return out


def _existing_pocket_features(cd):
    feats = []
    for f in items(cd.Features):
        if f.Name.startswith(POCKET_FEATURE) or f.Name.startswith(FILLET_FEATURE):
            feats.append(f)
    return feats


def read_plate(app, doc) -> dict[str, Any]:
    """Outline and holes of a plate (ignoring any existing lightening pockets)."""
    require_shapely()
    cd = doc.ComponentDefinition
    suppressed = []
    for f in _existing_pocket_features(cd):
        if not f.Suppressed:
            f.Suppressed = True
            suppressed.append(f.Name)
    if suppressed:
        doc.Update()
    try:
        top, bottom, thickness = plate_faces(cd)
        edge_points = _edge_points((top, bottom))
        sk = cd.Sketches.Add(top)
        try:
            for face in (top, bottom):
                for e in items(face.Edges):
                    try:
                        sk.AddByProjectingEntity(e)
                    except Exception:
                        pass
            segs, loops, skipped, arcs = [], [], {}, []
            for l in items(sk.SketchLines):
                segs.append(LineString([_pt(l.StartSketchPoint), _pt(l.EndSketchPoint)]))
            for a in items(sk.SketchArcs):
                pts = _arc_pts(a)
                segs.append(LineString(pts))
                g = a.CenterSketchPoint.Geometry
                arcs.append((g.X * 10, g.Y * 10, a.Radius * 10, pts[len(pts) // 2]))
            for c in items(sk.SketchCircles):
                g = c.CenterSketchPoint.Geometry
                loops.append(Point(g.X * 10, g.Y * 10).buffer(c.Radius * 10, quad_segs=64))
                arcs.append((g.X * 10, g.Y * 10, c.Radius * 10, (g.X * 10 + c.Radius * 10, g.Y * 10)))
            for name in ("SketchEllipses", "SketchEllipticalArcs", "SketchSplines"):
                cnt = getattr(sk, name).Count
                if cnt:
                    skipped[name] = cnt
            frame = _sketch_frame(app, sk)
        finally:
            sk.Delete()
        if segs:
            for p in polygonize(unary_union(segs)):
                loops.append(Polygon(p.exterior))
        uniq = []
        for p in sorted(loops, key=lambda p: -p.area):
            if not any(abs(p.area - q.area) < 0.5 and p.centroid.distance(q.centroid) < 0.05 for q in uniq):
                uniq.append(p)
        if not uniq:
            raise RuntimeError("Couldn't read the plate outline.")
        outer = uniq[0]
        holes = [p for p in uniq[1:] if outer.contains(p.representative_point())]
        # true arcs/circles of the outer edge, so pockets that follow it get real arcs
        outer_arcs = [(cx, cy, r) for cx, cy, r, mid in arcs
                      if outer.exterior.distance(Point(mid)) < 0.05]
        mp = cd.MassProperties
        info = {
            "outer": outer, "holes": holes, "outer_arcs": outer_arcs, "skipped": skipped, "frame": frame,
            "normal": _vec(top.Geometry.Normal), "root": _vec(top.Geometry.RootPoint),
            "edge_points": edge_points,
            "thickness_mm": thickness * 10, "face_area_mm2": top.Evaluator.Area * 100,
            "density_g_cm3": mp.Mass * 1000 / mp.Volume if mp.Volume else 2.70,
            "mass_g": mp.Mass * 1000,
        }
    finally:
        for name in suppressed:
            cd.Features.Item(name).Suppressed = False
        if suppressed:
            doc.Update()
    info["had_pockets"] = bool(suppressed) or any(True for _ in _existing_pocket_features(cd))
    if suppressed:
        # the mass we report as "before" should be the unpocketed plate
        pass
    return info


def doc_key(doc) -> str:
    """Full path, or the display name ('Part1') for a part that was never saved."""
    return doc.FullFileName or doc.DisplayName


def plan(app, doc, settings: PocketSettings, stiffness: Optional[StiffnessSettings] = None) -> dict[str, Any]:
    t0 = time.time()
    geo = read_plate(app, doc)
    if stiffness is not None and stiffness.thickness is None:
        stiffness = replace(stiffness, thickness=geo["thickness_mm"])
    layout = make_layout(geo["outer"], geo["holes"], settings, outer_arcs=geo.get("outer_arcs", ()),
                         stiffness=stiffness)
    removed_mm2 = layout["area"]
    est_g = removed_mm2 * geo["thickness_mm"] / 1000.0 * geo["density_g_cm3"]
    corners = fallbacks = kept = 0
    for rounded in layout["pockets"]:
        _, cs, k, fb = pocket_drawing(rounded, _arc_circles(layout), settings.corner_radius)
        corners += len(cs)
        kept += k
        fallbacks += fb
    plan_id = uuid.uuid4().hex[:8]
    unpocketed_g = geo["face_area_mm2"] * geo["thickness_mm"] / 1000.0 * geo["density_g_cm3"]
    stats = {
        "plan_id": plan_id,
        "part": doc.DisplayName,
        "pockets": len(layout["pockets"]),
        "fillet_corners": corners,
        "holes_found": len(geo["holes"]),
        "style": "uniform",
        "thickness_mm": round(geo["thickness_mm"], 3),
        "plate_mass_without_pockets_g": round(unpocketed_g, 1),
        "estimated_removed_g": round(est_g, 1),
        "estimated_mass_after_g": round(unpocketed_g - est_g, 1),
        "lattice": layout["params"],
        "settings": asdict(settings),
        "planning_seconds": round(time.time() - t0, 1),
    }
    if layout["stiffness"]:
        sr = layout["stiffness"]
        for row in sr["layouts"]:
            row["mass_after_g"] = round(unpocketed_g - row["removed_mm2"] * geo["thickness_mm"] / 1000.0 * geo["density_g_cm3"], 1)
        stats["stiffness"] = sr
    if geo["skipped"]:
        stats["warning"] = f"Outline had curves I can't read ({geo['skipped']}); keep-outs around them may be approximate."
    if fallbacks:
        stats["polyline_pockets"] = fallbacks
    if kept:
        stats["corners_rounded_in_sketch"] = kept  # too acute for a 3D fillet
    if geo["had_pockets"]:
        stats["note"] = "This part already has lightening pockets; applying will replace them."
    PLANS[plan_id] = {"path": doc_key(doc), "geo": geo, "layout": layout,
                      "settings": settings, "stats": stats, "created": time.time()}
    for old in sorted(PLANS, key=lambda k: PLANS[k]["created"])[:-20]:  # keep the 20 newest
        PLANS.pop(old, None)
    title = (f"{doc.DisplayName}: {stats['pockets']} pockets, ~{stats['estimated_removed_g']} g removed "
             f"(plan {plan_id})")
    png = render_preview(geo["outer"], geo["holes"], layout, title)
    return {"stats": stats, "png": png}


def remove_pockets(doc) -> list[str]:
    cd = doc.ComponentDefinition
    removed = []
    for prefix in (FILLET_FEATURE, POCKET_FEATURE):
        for f in list(items(cd.Features)):
            if f.Name.startswith(prefix):
                removed.append(f.Name)
                f.Delete()
    for sk in list(items(cd.Sketches)):
        if sk.Name.startswith(POCKET_FEATURE):
            removed.append(sk.Name)
            sk.Delete()
    if removed:
        doc.Update()
    return removed


def _match_face(cd, normal, root):
    best = None
    for f in planar_faces(cd):
        n = _vec(f.Geometry.Normal)
        if abs(sum(a * b for a, b in zip(n, normal))) > 0.9999:
            q = _vec(f.Geometry.RootPoint)
            off = abs(sum((qi - ri) * ni for qi, ri, ni in zip(q, root, normal)))
            if off < 1e-4 and (best is None or f.Evaluator.Area > best.Evaluator.Area):
                best = f
    if best is None:
        raise RuntimeError("The plate's face has moved since planning; plan again.")
    return best


def _frame_affine(app, sk, frame):
    """Affine (shapely order) mapping plan sketch coords (mm) to this sketch's coords (mm)."""
    tg = app.TransientGeometry
    pts = []
    for x, y, z in frame:
        q = sk.ModelToSketchSpace(tg.CreatePoint(x, y, z))
        pts.append((q.X * 10, q.Y * 10))
    (ox, oy), (xx, xy), (yx, yy) = pts
    a, d = xx - ox, xy - oy      # image of +1 mm along x
    b, e = yx - ox, yy - oy      # image of +1 mm along y
    det = a * e - b * d
    if abs(abs(det) - 1) > 1e-3:
        raise RuntimeError("Sketch frame isn't rigid; plan again.")
    return [a, b, d, e, ox, oy]


def _arc_circles(layout):
    """Circles whose arcs may appear in pocket outlines: hole keep-outs + offset edge arcs."""
    return list(layout["circles"]) + list(layout.get("edge_circles", []))


def _transform_layout(layout, A):
    if A == [1, 0, 0, 1, 0, 0] or all(abs(u - v) < 1e-9 for u, v in zip(A, [1, 0, 0, 1, 0, 0])):
        return layout["pockets"], _arc_circles(layout)
    a, b, d, e, xo, yo = A
    pockets = [orient(affinity.affine_transform(r, A), 1.0) for r in layout["pockets"]]
    circles = [(a * x + b * y + xo, d * x + e * y + yo, R) for x, y, R in _arc_circles(layout)]
    return pockets, circles


def _draw(app, sk, drawings):
    """Create every entity from plain coordinates, then merge touching endpoints.

    Identical coordinates are NOT enough for Inventor to treat a loop as closed; the
    endpoints have to be merged. Merging after creation (rather than passing existing
    SketchPoints in) keeps the solver from dragging geometry around.
    """
    tg = app.TransientGeometry
    P = lambda p: tg.CreatePoint2d(p[0] / 10.0, p[1] / 10.0)
    sk.DeferUpdates = True
    lines = arcs = merged = 0
    try:
        for ents, _, _, _ in drawings:
            made = []
            for e in ents:
                if e[0] == "line":
                    made.append(sk.SketchLines.AddByTwoPoints(P(e[1]), P(e[2])))
                    lines += 1
                else:
                    made.append(sk.SketchArcs.AddByCenterStartEndPoint(P(e[3]), P(e[1]), P(e[2]), e[4]))
                    arcs += 1
            for m1, m2 in zip(made, made[1:] + made[:1]):
                # Inventor stores clockwise arcs reversed, so pick whichever ends touch
                best = None
                for pa in (m1.StartSketchPoint, m1.EndSketchPoint):
                    ga = pa.Geometry
                    for pb in (m2.StartSketchPoint, m2.EndSketchPoint):
                        gb = pb.Geometry
                        d = math.hypot(ga.X - gb.X, ga.Y - gb.Y)
                        if best is None or d < best[0]:
                            best = (d, pa, pb)
                if best[0] < 1e-6:
                    try:
                        best[1].Merge(best[2])
                        merged += 1
                    except Exception:
                        pass  # already coincident
    finally:
        sk.DeferUpdates = False
    return lines, arcs, merged


def _vertical_corner_edges(app, cd, sk, feature, corners, thickness_cm, tol_mm=0.05):
    """Edges of the cut that run through the plate at a convex pocket corner."""
    ec = app.TransientObjects.CreateEdgeCollection()
    seen = set()
    hits = 0
    for face in items(feature.Faces):
        for edge in items(face.Edges):
            key = edge.TransientKey
            if key in seen:
                continue
            seen.add(key)
            p1, p2 = edge.StartVertex.Point, edge.StopVertex.Point
            length = math.dist((p1.X, p1.Y, p1.Z), (p2.X, p2.Y, p2.Z))
            if abs(length - thickness_cm) > 1e-3:
                continue
            q1, q2 = sk.ModelToSketchSpace(p1), sk.ModelToSketchSpace(p2)
            a = (q1.X * 10, q1.Y * 10)
            if math.dist(a, (q2.X * 10, q2.Y * 10)) > tol_mm:
                continue
            if any(math.dist(a, c) < tol_mm for c in corners):
                ec.Add(edge)
                hits += 1
    return ec, hits


def _fillet(cd, edges_list, radius_cm):
    """Fillet as many edges as possible; split the set when Inventor refuses a batch."""
    made, failed = [], 0

    def attempt(batch):
        nonlocal failed
        if not batch:
            return
        ec = cd.Application.TransientObjects.CreateEdgeCollection()
        for e in batch:
            ec.Add(e)
        try:
            f = cd.Features.FilletFeatures.AddSimple(ec, radius_cm)
            if f.HealthStatus != HEALTH_OK:
                f.Delete()
                raise RuntimeError("unhealthy fillet")
            made.append(f)
        except Exception:
            if len(batch) == 1:
                failed += 1
                return
            mid = len(batch) // 2
            attempt(batch[:mid])
            attempt(batch[mid:])

    attempt(edges_list)
    for i, f in enumerate(made):
        f.Name = FILLET_FEATURE if i == 0 else f"{FILLET_FEATURE} {i + 1}"
    return made, failed


def apply(app, doc, plan_id: str, replace_existing: bool = True) -> dict[str, Any]:
    if plan_id not in PLANS:
        raise RuntimeError(f"No plan '{plan_id}'. Plans live only while the server runs; plan again.")
    P = PLANS[plan_id]
    if doc_key(doc).lower() != P["path"].lower():
        raise RuntimeError(f"Plan {plan_id} is for {P['path']}, not {doc_key(doc)}.")
    t0 = time.time()
    cd = doc.ComponentDefinition
    s: PocketSettings = P["settings"]
    geo, layout = P["geo"], P["layout"]
    existing = _existing_pocket_features(cd)
    if existing and not replace_existing:
        raise RuntimeError(f"Part already has {[f.Name for f in existing]}; pass replace_existing=True to replace them.")
    # Suppress (don't delete) old pockets until the new ones are in, so a failure leaves
    # the part exactly as it was.
    was_suppressed = {f.Name: bool(f.Suppressed) for f in existing}
    for f in existing:
        f.Suppressed = True
        f.Name = f.Name + " (old)"     # free the names for the new features
    old_sketches = [sk.Name for sk in items(cd.Sketches) if sk.Name.startswith(POCKET_FEATURE)]
    for name in old_sketches:   # free the sketch name for the new one
        cd.Sketches.Item(name).Name = name + " (old)"
    if existing:
        doc.Update()
    mass_before = cd.MassProperties.Mass * 1000

    sk = feature = None
    fillets: list = []
    try:
        face = _match_face(cd, geo["normal"], geo["root"])
        if not _same_points(_edge_points(plate_faces(cd)[:2]), geo["edge_points"]):
            raise RuntimeError("The plate's holes or outline changed since planning; plan again.")
        sk = cd.Sketches.Add(face)
        sk.Name = POCKET_SKETCH
        A = _frame_affine(app, sk, geo["frame"])
        pockets, circles = _transform_layout(layout, A)
        drawings = [pocket_drawing(r, circles, s.corner_radius) for r in pockets]
        lines, arcs, _ = _draw(app, sk, drawings)
        prof = sk.Profiles.AddForSolid()
        if prof.Count != len(drawings):
            raise RuntimeError(
                f"Sketch formed {prof.Count} closed loops instead of {len(drawings)}; nothing was cut.")
        ext = cd.Features.ExtrudeFeatures
        d = ext.CreateExtrudeDefinition(prof, K_CUT)
        d.SetThroughAllExtent(K_SYMMETRIC)
        feature = ext.Add(d)
        feature.Name = POCKET_FEATURE
        if feature.HealthStatus != HEALTH_OK:
            raise RuntimeError(f"Pocket cut is unhealthy (status {feature.HealthStatus}).")

        corner_pts = [c for _, cs, _, _ in drawings for c in cs]
        ec, hits = _vertical_corner_edges(app, cd, sk, feature, corner_pts, geo["thickness_mm"] / 10)
        edge_list = [ec.Item(i) for i in range(1, ec.Count + 1)]
        fillets, failed = _fillet(cd, edge_list, s.corner_radius / 10)
        doc.Update()
    except Exception:
        for f in fillets:
            try:
                f.Delete()
            except Exception:
                pass
        if feature is not None:
            try:
                feature.Delete()
            except Exception:
                pass
        if sk is not None:
            try:
                sk.Delete()
            except Exception:
                pass
        for name in old_sketches:
            try:
                cd.Sketches.Item(name + " (old)").Name = name
            except Exception:
                pass
        for name, sup in was_suppressed.items():
            try:
                f = cd.Features.Item(name + " (old)")
                f.Name = name
                f.Suppressed = sup
            except Exception:
                pass
        doc.Update()
        raise

    # success: now delete the old pockets for real
    removed = []
    for name in list(was_suppressed):
        try:
            cd.Features.Item(name + " (old)").Delete()
            removed.append(name)
        except Exception:
            pass
    for name in old_sketches:
        try:
            cd.Sketches.Item(name + " (old)").Delete()
            removed.append(name)
        except Exception:
            pass
    doc.Update()

    mass_after = cd.MassProperties.Mass * 1000
    expected = P["stats"]["estimated_removed_g"]
    result = {
        "part": doc.DisplayName,
        "pocket_feature": feature.Name,
        "fillet_features": [f.Name for f in fillets],
        "pockets": len(drawings),
        "corners_filleted": hits - failed,
        "corners_planned": len(corner_pts),
        "corners_failed": failed,
        "sketch_entities": {"lines": lines, "arcs": arcs},
        "mass_before_g": round(mass_before, 1),
        "mass_after_g": round(mass_after, 1),
        "removed_g": round(mass_before - mass_after, 1),
        "estimated_removed_g": expected,
        "replaced": removed,
        "seconds": round(time.time() - t0, 1),
    }
    if expected and abs((mass_before - mass_after) - expected) > max(2.0, 0.05 * expected):
        result["warning"] = "Removed mass differs from the plan by more than 5%; check the part."
    if hits < len(corner_pts):
        result["corners_not_found"] = len(corner_pts) - hits
    return result

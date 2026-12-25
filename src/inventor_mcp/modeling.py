"""Structured modeling tools: the jobs scripts used to do, with typed inputs instead of code.

Every function here takes plain data (numbers in mm/degrees, names, point lists), runs in
one Inventor transaction (one undo step, rolled back if anything fails) and reports what
it made. Nothing here evaluates code.

Geometry references
-------------------
Sketch entities are referred to by collection index, the way Inventor numbers them:
``line3``, ``circle1``, ``arc2``, ``point5`` (1-based), plus ``.start``, ``.end`` and
``.center`` for their points, and ``origin`` for the projected origin point. In
create_sketch the entities you are creating can also be referred to by their position in
the input list: ``e0``, ``e1.start``, ``e2.bottom`` (rectangle sides: bottom/top/left/
right; corners: bottom_left, ...), ``e3.c1``/``e3.c2`` (slot end centres).

Points are [x, y] in sketch mm, or [x, y, z] in the part's model mm (projected onto the
sketch plane), which is handy on faces whose sketch axes aren't obvious.
"""

from __future__ import annotations

import contextlib
import math
import os
import re
from typing import Any, Iterable, Optional

from .com_bridge import InventorError

# ---------------------------------------------------------------------------
# enums (numeric so we don't depend on the makepy constants cache)
# ---------------------------------------------------------------------------
K_PART = 12290
K_ASSEMBLY = 12291
K_DRAWING = 12292
K_METRIC = 8962
OPERATIONS = {"join": 20481, "cut": 20482, "intersect": 20483, "new_body": 20485}
DIRECTIONS = {"positive": 20993, "negative": 20994, "symmetric": 20995}
ORIGIN_PLANES = {"YZ": 1, "XZ": 2, "XY": 3}
ORIGIN_AXES = {"X": 1, "Y": 2, "Z": 3}
K_HORIZONTAL_DIM, K_VERTICAL_DIM, K_ALIGNED_DIM = 19201, 19202, 19203
DIM_ORIENTATION = {"horizontal": K_HORIZONTAL_DIM, "vertical": K_VERTICAL_DIM, "aligned": K_ALIGNED_DIM}
SKETCH_STATUS = {51713: "fully_constrained", 51714: "under_constrained", 51715: "over_constrained", 51716: "unknown"}
K_EDGE_OBJECT = 67120176
K_FACE_OBJECT = 67119408
K_PLANE_SURFACE = 5890
K_CYLINDER_SURFACE = 5891
K_NO_INFERENCE = 24833
K_INFERRED_LINE = 24834  # InferredTypeEnum (24835 is kInferredPoint)
# ViewOrientationTypeEnum / DrawingViewStyleEnum
VIEW_ORIENTATIONS = {
    "front": 10764, "top": 10754, "right": 10755, "back": 10756, "bottom": 10757, "left": 10758,
    "iso_top_right": 10759, "iso_top_left": 10760,
}
VIEW_STYLES = {"hidden_lines": 32257, "visible_lines": 32258, "shaded": 32259}

TOL_STEPS_CM = (0.02, 0.05, 0.1, 0.2, 0.5, 1.0)


# ---------------------------------------------------------------------------
# small helpers
# ---------------------------------------------------------------------------
def items(collection: Any):
    for i in range(1, collection.Count + 1):
        yield collection.Item(i)


def safe(fn, default=None):
    try:
        return fn()
    except Exception:
        return default


def cm(mm: float) -> float:
    return float(mm) / 10.0


def mm(cm_value: float) -> float:
    return round(cm_value * 10.0, 4)


UNIT_CM = {"mm": 0.1, "cm": 1.0, "in": 2.54, "m": 100.0}
_LEN_RE = re.compile(r"^\s*([-+]?(?:\d+\.?\d*|\.\d+)(?:\s*/\s*\d+)?)\s*(mm|cm|in|inch|inches|m|\"|)\s*$")


def length(value: Any) -> tuple[float, str]:
    """A length as (centimetres, Inventor expression). Numbers are mm; strings carry their
    unit: '0.5 in', '1/4 in', '0.201"', '12.7 mm'."""
    if isinstance(value, (int, float)):
        return float(value) / 10.0, f"{float(value):g} mm"
    m = _LEN_RE.match(str(value).lower())
    if not m:
        raise InventorError(f"Can't read length {value!r}. Use a number (mm) or e.g. '0.5 in', '12.7 mm'.")
    num_text, unit = m.group(1).replace(" ", ""), m.group(2)
    unit = {"inch": "in", "inches": "in", '"': "in", "": "mm"}.get(unit, unit)
    if "/" in num_text:
        a, b = num_text.split("/")
        num = float(a) / float(b)
    else:
        num = float(num_text)
    return num * UNIT_CM[unit], f"{num:g} {unit}"


def pt_mm(p: Any) -> list[float]:
    return [mm(p.X), mm(p.Y), mm(p.Z)]


@contextlib.contextmanager
def transaction(app: Any, doc: Any, label: str):
    """One undo step; rolled back if the body raises."""
    txn = app.TransactionManager.StartTransaction(doc, label)
    try:
        yield txn
    except BaseException:
        safe(lambda: txn.Abort())
        raise
    txn.End()


def rename(obj: Any, name: Optional[str]) -> None:
    """Inventor browser names must be unique; if the name is taken, add a suffix rather than
    failing the whole call. The tool result reports the name actually used."""
    if not name:
        return
    for candidate in [name] + [f"{name}_{i}" for i in range(1, 10)]:
        try:
            obj.Name = candidate
            return
        except Exception:
            continue


@contextlib.contextmanager
def keep_sketches_unshared(sketches: list[Any]):
    """Inventor sometimes marks a sketch shared when a feature consumes it (loft sections
    especially), which leaves it showing in every feature that uses it. Put back the
    shared state each sketch had before the call; sketches the user shared stay shared."""
    before = [(sk, safe(lambda: bool(sk.Shared), True)) for sk in sketches]
    yield
    for sk, was in before:
        if not was and safe(lambda: bool(sk.Shared), False):
            safe(lambda: setattr(sk, "Shared", False))


def part_definition(doc: Any) -> Any:
    if doc.DocumentType != K_PART:
        raise InventorError(f"'{doc.DisplayName}' isn't a part; this tool works on .ipt files.")
    return doc.ComponentDefinition


def feature_by_name(cd: Any, name: str) -> Any:
    f = safe(lambda: cd.Features.Item(name))
    if f is None:
        names = ", ".join(x.Name for x in items(cd.Features))
        raise InventorError(f"No feature named '{name}'. Features: {names}")
    return f


def sketch_by_name(cd: Any, name: str) -> Any:
    sk = safe(lambda: cd.Sketches.Item(name))
    if sk is None:
        names = ", ".join(s.Name for s in items(cd.Sketches))
        raise InventorError(f"No sketch named '{name}'. Sketches: {names}")
    return sk


def object_collection(app: Any, objs: Iterable[Any]) -> Any:
    coll = app.TransientObjects.CreateObjectCollection()
    for o in objs:
        coll.Add(o)
    return coll


K_UP_TO_DATE = 11778  # HealthStatusEnum.kUpToDateHealth
HEALTH = {
    11777: "unknown", 11778: "ok", 11779: "out of date", 11780: "driver lost (cut/joined nothing)",
    11781: "in error", 11782: "deleted", 11783: "cannot compute", 11784: "suppressed",
    11785: "beyond stop node", 11786: "inconsistent", 11787: "redundant", 11788: "newly added",
    11789: "invalid limits", 11790: "joint DOF locked",
}


def health(obj: Any) -> str:
    h = safe(lambda: obj.HealthStatus)
    return HEALTH.get(h, f"HealthStatus {h}")


def feature_report(f: Any) -> dict[str, Any]:
    return {"feature": f.Name, "health": health(f)}


# ---------------------------------------------------------------------------
# locating geometry by an approximate point (part model space)
# ---------------------------------------------------------------------------
def _kind(entity: Any) -> str:
    st = safe(lambda: entity.SurfaceType)
    if st is not None:
        return {K_PLANE_SURFACE: "plane", K_CYLINDER_SURFACE: "cylinder"}.get(st, "face")
    gt = safe(lambda: entity.GeometryType)
    if gt is not None:
        return {5124: "circle", 5125: "arc", 5122: "line", 5126: "line"}.get(gt, "edge")
    return "unknown"


def locate_in_part(app: Any, cd: Any, near_mm: list[float], pick: str, tolerance_mm: float = 2.0) -> Any:
    """Nearest edge/face of the given kind to a point in part model mm.

    pick: 'edge' (any edge), 'circle' (circular edge), 'face' (any face), 'plane' (planar
    face), 'cylinder' (cylindrical face). Uses SurfaceBody.LocateUsingPoint with widening
    tolerance, never a walk over every edge."""
    if near_mm is None or len(near_mm) != 3:
        raise InventorError("A point needs three numbers: [x, y, z] in mm.")
    tg = app.TransientGeometry
    p = tg.CreatePoint(cm(near_mm[0]), cm(near_mm[1]), cm(near_mm[2]))
    want_edge = pick in ("edge", "circle")
    obj_type = K_EDGE_OBJECT if want_edge else K_FACE_OBJECT
    tol = max(tolerance_mm, 0.01) / 10.0
    steps = [t for t in TOL_STEPS_CM if t < tol] + [tol]
    for step in steps:
        for body in items(cd.SurfaceBodies):
            hit = safe(lambda: body.LocateUsingPoint(obj_type, p, step))
            if hit is None:
                continue
            k = _kind(hit)
            if (pick in ("edge", "face") or k == pick or (pick == "circle" and k == "arc")):
                return hit
    raise InventorError(
        f"No {pick} within {tolerance_mm} mm of {near_mm} in '{cd.Document.DisplayName}'. "
        "Use find_geometry/get_selection for coordinates, or raise tolerance_mm."
    )


def resolve_plane(app: Any, cd: Any, plane: Any) -> tuple[Any, str]:
    """'XY'/'XZ'/'YZ', a work plane name, {'face_near_mm': [x,y,z]} or
    {'offset_from': 'XY', 'offset_mm': 10}."""
    if isinstance(plane, str):
        key = plane.upper()
        if key in ORIGIN_PLANES:
            return cd.WorkPlanes.Item(ORIGIN_PLANES[key]), key
        wp = safe(lambda: cd.WorkPlanes.Item(plane))
        if wp is None:
            raise InventorError(f"No work plane named '{plane}'. Use XY, XZ, YZ, a work plane name, "
                                "{'face_near_mm': [x,y,z]} or {'offset_from': 'XY', 'offset_mm': d}.")
        return wp, plane
    if isinstance(plane, dict):
        if "face_near_mm" in plane:
            face = locate_in_part(app, cd, plane["face_near_mm"], "plane", plane.get("tolerance_mm", 2.0))
            return face, f"face near {plane['face_near_mm']}"
        if "offset_from" in plane:
            base, label = resolve_plane(app, cd, plane["offset_from"])
            wp = cd.WorkPlanes.AddByPlaneAndOffset(base, cm(plane.get("offset_mm", 0.0)))
            rename(wp, plane.get("name"))
            return wp, f"{wp.Name} ({label} offset {plane.get('offset_mm', 0.0)} mm)"
    raise InventorError(f"Can't use {plane!r} as a sketch plane.")


def resolve_axis(app: Any, cd: Any, axis: Any, sketch: Any = None, created: Optional[list] = None) -> Any:
    """'X'/'Y'/'Z', a work axis name, a sketch line ref (with a sketch), or
    {'edge_near_mm': [x,y,z]} / {'cylinder_near_mm': [x,y,z]}."""
    if isinstance(axis, str):
        key = axis.upper()
        if key in ORIGIN_AXES:
            return cd.WorkAxes.Item(ORIGIN_AXES[key])
        if sketch is not None:
            ent = safe(lambda: resolve_ref(sketch, axis, created or [], None))
            if ent is not None:
                return ent
        wa = safe(lambda: cd.WorkAxes.Item(axis))
        if wa is not None:
            return wa
        raise InventorError(f"Unknown axis '{axis}'. Use X, Y, Z, a work axis name or a sketch line ref.")
    if isinstance(axis, dict):
        if "edge_near_mm" in axis:
            return locate_in_part(app, cd, axis["edge_near_mm"], "edge", axis.get("tolerance_mm", 2.0))
        if "cylinder_near_mm" in axis:
            return locate_in_part(app, cd, axis["cylinder_near_mm"], "cylinder", axis.get("tolerance_mm", 2.0))
    raise InventorError(f"Can't use {axis!r} as an axis.")


# ---------------------------------------------------------------------------
# sketches
# ---------------------------------------------------------------------------
def to_sketch_point(sk: Any, tg: Any, p: list[float]) -> Any:
    if len(p) == 2:
        return tg.CreatePoint2d(cm(p[0]), cm(p[1]))
    if len(p) == 3:
        return sk.ModelToSketchSpace(tg.CreatePoint(cm(p[0]), cm(p[1]), cm(p[2])))
    raise InventorError(f"Point {p} needs 2 (sketch mm) or 3 (model mm) numbers.")


def _same(a: Any, b: Any, eps: float = 1e-7) -> bool:
    return abs(a.X - b.X) < eps and abs(a.Y - b.Y) < eps


def _at(sk: Any, tg: Any, origin: Any, p: list[float]) -> Any:
    """Point2d, or the projected origin SketchPoint itself when p lands on it: geometry is
    built on the origin rather than merged into it (merging into a projected point can
    corrupt the sketch)."""
    g = to_sketch_point(sk, tg, p)
    if origin is not None and _same(g, origin.Geometry):
        return origin
    return g


class Created:
    """What create_sketch made for one input entity."""

    def __init__(self, kind: str, objs: dict[str, Any], refs: dict[str, str]):
        self.kind, self.objs, self.refs = kind, objs, refs


def _ref_name(coll_name: str, coll: Any) -> str:
    return f"{coll_name}{coll.Count}"


def _add_entity(sk: Any, tg: Any, origin: Any, spec: dict[str, Any]) -> Created:
    t = spec.get("type")
    lines, arcs, circles, points = sk.SketchLines, sk.SketchArcs, sk.SketchCircles, sk.SketchPoints
    if t == "line":
        ln = lines.AddByTwoPoints(_at(sk, tg, origin, spec["start"]), _at(sk, tg, origin, spec["end"]))
        return Created("line", {"self": ln}, {"self": _ref_name("line", lines)})
    if t == "circle":
        d = spec.get("diameter")
        if d is None:
            d = 2 * spec["radius"]
        c = circles.AddByCenterRadius(_at(sk, tg, origin, spec["center"]), cm(d) / 2)
        return Created("circle", {"self": c}, {"self": _ref_name("circle", circles)})
    if t == "arc" and "through" in spec:
        # three-point arc: unambiguous whichever way the sketch axes point
        a = arcs.AddByThreePoints(
            _at(sk, tg, origin, spec["start"]), to_sketch_point(sk, tg, spec["through"]),
            _at(sk, tg, origin, spec["end"]),
        )
        return Created("arc", {"self": a}, {"self": _ref_name("arc", arcs)})
    if t == "arc":
        a = arcs.AddByCenterStartEndPoint(
            _at(sk, tg, origin, spec["center"]), _at(sk, tg, origin, spec["start"]),
            _at(sk, tg, origin, spec["end"]), bool(spec.get("ccw", True)),
        )
        return Created("arc", {"self": a}, {"self": _ref_name("arc", arcs)})
    if t == "spline":
        pts = spec["points"]
        if len(pts) < 2:
            raise InventorError("A spline needs at least 2 fit points.")
        coll = sk.Application.TransientObjects.CreateObjectCollection()
        for q in pts:
            coll.Add(to_sketch_point(sk, tg, q))
        sp = sk.SketchSplines.Add(coll)
        return Created("spline", {"self": sp}, {"self": _ref_name("spline", sk.SketchSplines)})
    if t == "point":
        p = points.Add(to_sketch_point(sk, tg, spec["at"]), bool(spec.get("hole_center", False)))
        return Created("point", {"self": p}, {"self": _ref_name("point", points)})
    if t == "rectangle":
        if "corner" in spec:
            p1 = to_sketch_point(sk, tg, spec["corner"])
            p2 = to_sketch_point(sk, tg, spec["opposite"])
        else:
            c = to_sketch_point(sk, tg, spec["center"])
            hw, hh = cm(spec["width"]) / 2, cm(spec["height"]) / 2
            p1 = tg.CreatePoint2d(c.X - hw, c.Y - hh)
            p2 = tg.CreatePoint2d(c.X + hw, c.Y + hh)
        # Four lines rather than AddAsTwoPointRectangle, so a corner on the origin is built on
        # the projected origin point (and therefore tied to it).
        corners = [p1, tg.CreatePoint2d(p2.X, p1.Y), p2, tg.CreatePoint2d(p1.X, p2.Y)]
        on = [origin if origin is not None and _same(c, origin.Geometry) else c for c in corners]
        n0 = lines.Count
        for k in range(4):
            lines.AddByTwoPoints(on[k], on[(k + 1) % 4])
        new = [(lines.Item(i), f"line{i}") for i in range(n0 + 1, lines.Count + 1)]
        horiz = sorted([x for x in new if abs(x[0].Geometry.Direction.Y) < 1e-9], key=lambda x: x[0].Geometry.MidPoint.Y)
        vert = sorted([x for x in new if abs(x[0].Geometry.Direction.X) < 1e-9], key=lambda x: x[0].Geometry.MidPoint.X)
        if len(horiz) != 2 or len(vert) != 2:
            raise InventorError("Rectangle came out rotated; draw it with four lines instead.")
        sides = {"bottom": horiz[0], "top": horiz[1], "left": vert[0], "right": vert[1]}
        objs = {k: v[0] for k, v in sides.items()}
        refs = {k: v[1] for k, v in sides.items()}
        return Created("rectangle", objs, refs)
    if t == "polygon":
        pts = spec["points"]
        if len(pts) < 3:
            raise InventorError("A polygon needs at least 3 points.")
        objs, refs = {}, {}
        for i in range(len(pts)):
            ln = lines.AddByTwoPoints(_at(sk, tg, origin, pts[i]), _at(sk, tg, origin, pts[(i + 1) % len(pts)]))
            objs[f"side{i}"] = ln
            refs[f"side{i}"] = _ref_name("line", lines)
        return Created("polygon", objs, refs)
    if t == "slot":
        a = to_sketch_point(sk, tg, spec["start"])
        b = to_sketch_point(sk, tg, spec["end"])
        r = cm(spec["width"]) / 2
        dx, dy = b.X - a.X, b.Y - a.Y
        length = math.hypot(dx, dy)
        if length < 1e-9:
            raise InventorError("Slot start and end are the same point; use a circle.")
        ux, uy = dx / length, dy / length
        nx, ny = -uy, ux
        P = tg.CreatePoint2d
        s1 = lines.AddByTwoPoints(P(a.X + nx * r, a.Y + ny * r), P(b.X + nx * r, b.Y + ny * r))
        r1 = _ref_name("line", lines)
        s2 = lines.AddByTwoPoints(P(b.X - nx * r, b.Y - ny * r), P(a.X - nx * r, a.Y - ny * r))
        r2 = _ref_name("line", lines)
        arc_b = arcs.AddByCenterStartEndPoint(P(b.X, b.Y), P(b.X - nx * r, b.Y - ny * r), P(b.X + nx * r, b.Y + ny * r), True)
        rb = _ref_name("arc", arcs)
        arc_a = arcs.AddByCenterStartEndPoint(P(a.X, a.Y), P(a.X + nx * r, a.Y + ny * r), P(a.X - nx * r, a.Y - ny * r), True)
        ra = _ref_name("arc", arcs)
        objs = {"side1": s1, "side2": s2, "arc1": arc_a, "arc2": arc_b}
        refs = {"side1": r1, "side2": r2, "arc1": ra, "arc2": rb}
        return Created("slot", objs, refs)
    raise InventorError(f"Unknown sketch entity type {t!r}. Use line, circle, arc, rectangle, polygon, slot, spline or point.")


def merge_coincident_points(sk: Any, eps: float = 1e-6) -> int:
    """Join endpoints that sit on the same spot so profiles close. Never merges into a
    projected/reference point."""
    groups: dict[tuple[int, int], list[Any]] = {}
    for p in items(sk.SketchPoints):
        g = p.Geometry
        key = (round(g.X / eps), round(g.Y / eps))
        groups.setdefault(key, []).append(p)
    merged = 0
    for pts in groups.values():
        if len(pts) < 2:
            continue
        if any(safe(lambda: bool(q.Reference), False) for q in pts):
            continue  # leave anything sitting on projected geometry alone
        keep = pts[0]
        for other in pts[1:]:
            if other == keep:
                continue
            try:
                keep.Merge(other)
                merged += 1
            except Exception:
                pass
    return merged


def _point_of(obj: Any, part: str) -> Any:
    attr = {"start": "StartSketchPoint", "end": "EndSketchPoint", "center": "CenterSketchPoint"}.get(part)
    if attr is None:
        raise InventorError(f"Unknown point '{part}'. Use start, end or center.")
    p = safe(lambda: getattr(obj, attr))
    if p is None:
        raise InventorError(f"This entity has no {part} point.")
    return p


CORNERS = {
    "bottom_left": ("bottom", "left"), "bottom_right": ("bottom", "right"),
    "top_left": ("top", "left"), "top_right": ("top", "right"),
}


def _shared_point(a: Any, b: Any) -> Any:
    for pa in (a.StartSketchPoint, a.EndSketchPoint):
        for pb in (b.StartSketchPoint, b.EndSketchPoint):
            if _same(pa.Geometry, pb.Geometry):
                return pa
    raise InventorError("Those rectangle sides don't share a corner.")


def resolve_ref(sk: Any, ref: str, created: list[Created], origin: Any) -> Any:
    ref = ref.strip()
    if ref == "origin":
        if origin is None:
            raise InventorError("This sketch has no projected origin point.")
        return origin
    head, _, tail = ref.partition(".")
    if head.startswith("e") and head[1:].isdigit():
        idx = int(head[1:])
        if idx >= len(created):
            raise InventorError(f"'{ref}': there are only {len(created)} entities (e0..e{len(created) - 1}).")
        c = created[idx]
        if not tail:
            if "self" in c.objs:
                return c.objs["self"]
            raise InventorError(f"'{ref}' is a {c.kind}; name a part of it, e.g. {head}.{next(iter(c.objs))}.")
        if c.kind == "rectangle" and tail in CORNERS:
            s1, s2 = CORNERS[tail]
            return _shared_point(c.objs[s1], c.objs[s2])
        if c.kind == "slot" and tail in ("c1", "c2"):
            return c.objs["arc1" if tail == "c1" else "arc2"].CenterSketchPoint
        if tail in c.objs:
            return c.objs[tail]
        if "self" in c.objs:
            return _point_of(c.objs["self"], tail)
        sub, _, pt = tail.partition(".")
        if sub in c.objs and pt:
            return _point_of(c.objs[sub], pt)
        raise InventorError(f"'{ref}': {c.kind} parts are {', '.join(c.objs)}.")
    colls = {"line": sk.SketchLines, "circle": sk.SketchCircles, "arc": sk.SketchArcs,
             "spline": sk.SketchSplines, "point": sk.SketchPoints}
    for prefix, coll in colls.items():
        if head.startswith(prefix) and head[len(prefix):].isdigit():
            i = int(head[len(prefix):])
            if not 1 <= i <= coll.Count:
                raise InventorError(f"'{ref}': the sketch has {coll.Count} {prefix}s.")
            obj = coll.Item(i)
            return _point_of(obj, tail) if tail else obj
    raise InventorError(f"Can't read reference '{ref}'. Use origin, e0, e0.start, line3, circle1.center, ...")


def _text_point(tg: Any, a: Any, b: Any = None, offset: float = 0.5) -> Any:
    ga = a.Geometry if hasattr(a, "Geometry") else a
    try:
        ax, ay = ga.X, ga.Y
    except Exception:
        ax, ay = ga.MidPoint.X, ga.MidPoint.Y
    if b is None:
        return tg.CreatePoint2d(ax + offset, ay + offset)
    gb = b.Geometry if hasattr(b, "Geometry") else b
    try:
        bx, by = gb.X, gb.Y
    except Exception:
        bx, by = gb.MidPoint.X, gb.MidPoint.Y
    return tg.CreatePoint2d((ax + bx) / 2 + offset, (ay + by) / 2 + offset)


def _set_value(dim: Any, value: Any, is_angle: bool = False) -> None:
    if value is None:
        return
    if isinstance(value, str):
        dim.Parameter.Expression = value
    else:
        dim.Parameter.Expression = f"{value} deg" if is_angle else f"{value} mm"


def apply_constraints(app: Any, sk: Any, specs: list[dict[str, Any]], created: list[Created], origin: Any) -> list[dict[str, Any]]:
    """Dimensions and geometric constraints. Each spec:
    {'type': 'distance', 'a': ref, 'b': ref, 'orientation': 'horizontal'|'vertical'|'aligned', 'value'?}
    {'type': 'length', 'entity': line_ref, 'value'?}
    {'type': 'diameter'|'radius', 'entity': circle_or_arc_ref, 'value'?}
    {'type': 'angle', 'a': line_ref, 'b': line_ref, 'value'?}
    {'type': 'horizontal'|'vertical', 'entity': line_ref}
    {'type': 'parallel'|'perpendicular'|'collinear'|'equal'|'tangent'|'concentric', 'a': ref, 'b': ref}
    {'type': 'coincident', 'a': point_ref, 'b': point_or_curve_ref}
    {'type': 'horizontal_align'|'vertical_align', 'a': point_ref, 'b': point_ref}
    {'type': 'midpoint', 'a': point_ref, 'b': line_ref}
    'value' is a number (mm or degrees) or an Inventor expression such as '3 * 8 mm' or
    'Pitch * 3'; leave it out to keep the size as drawn."""
    tg = app.TransientGeometry
    dc, gc = sk.DimensionConstraints, sk.GeometricConstraints
    done = []

    def over() -> bool:
        safe(lambda: sk.Solve())
        return safe(lambda: sk.ConstraintStatus) == 51715  # over-constrained

    for i, s in enumerate(specs or []):
        t = s.get("type")
        R = lambda key: resolve_ref(sk, s[key], created, origin)  # noqa: E731
        n_dims, n_geo = dc.Count, gc.Count
        try:
            if t == "distance":
                a, b = R("a"), R("b")
                orient = DIM_ORIENTATION[s.get("orientation", "aligned")]
                d = dc.AddTwoPointDistance(a, b, orient, _text_point(tg, a, b))
                _set_value(d, s.get("value"))
            elif t == "length":
                ln = R("entity")
                d = dc.AddTwoPointDistance(ln.StartSketchPoint, ln.EndSketchPoint, K_ALIGNED_DIM, _text_point(tg, ln))
                _set_value(d, s.get("value"))
            elif t in ("diameter", "radius"):
                c = R("entity")
                tp = _text_point(tg, c.CenterSketchPoint, offset=c.Radius * 1.2 + 0.3)
                d = dc.AddDiameter(c, tp) if t == "diameter" else dc.AddRadius(c, tp)
                _set_value(d, s.get("value"))
            elif t == "angle":
                a, b = R("a"), R("b")
                d = dc.AddTwoLineAngle(a, b, _text_point(tg, a, b))
                _set_value(d, s.get("value"), is_angle=True)
            elif t == "horizontal":
                gc.AddHorizontal(R("entity"))
            elif t == "vertical":
                gc.AddVertical(R("entity"))
            elif t in ("parallel", "perpendicular", "collinear", "tangent", "concentric", "horizontal_align", "vertical_align", "midpoint", "coincident"):
                method = {
                    "parallel": "AddParallel", "perpendicular": "AddPerpendicular", "collinear": "AddCollinear",
                    "tangent": "AddTangent", "concentric": "AddConcentric", "horizontal_align": "AddHorizontalAlign",
                    "vertical_align": "AddVerticalAlign", "midpoint": "AddMidpoint", "coincident": "AddCoincident",
                }[t]
                getattr(gc, method)(R("a"), R("b"))
            elif t == "equal":
                a, b = R("a"), R("b")
                if safe(lambda: a.Radius) is not None:
                    gc.AddEqualRadius(a, b)
                else:
                    gc.AddEqualLength(a, b)
            else:
                raise InventorError(f"unknown constraint type {t!r}")
            if over():
                # Redundant: do what the Inventor UI offers. A dimension becomes driven
                # (reference only); a geometric constraint is removed.
                if dc.Count > n_dims:
                    dc.Item(dc.Count).Driven = True
                    done.append({"index": i, "type": t, "ok": True,
                                 "note": "redundant, so added as a driven (reference) dimension"})
                elif gc.Count > n_geo:
                    gc.Item(gc.Count).Delete()
                    done.append({"index": i, "type": t, "ok": False,
                                 "error": "redundant (would over-constrain the sketch), so not added"})
                else:
                    done.append({"index": i, "type": t, "ok": True})
                continue
            done.append({"index": i, "type": t, "ok": True})
        except InventorError:
            raise
        except Exception as exc:  # report and keep going: one redundant constraint shouldn't sink the sketch
            safe(lambda: sk.Solve())
            if safe(lambda: sk.ConstraintStatus) == 51713:
                msg = "Inventor refused it; the sketch is already fully constrained, so it was probably redundant"
            else:
                msg = f"Inventor refused it ({_short(exc)}); check the refs, or it may conflict with existing constraints"
            done.append({"index": i, "type": t, "ok": False, "error": msg})
    return done


def _short(exc: Exception) -> str:
    text = str(exc)
    return text if len(text) < 300 else text[:300] + "..."


def auto_constrain(sk: Any, created: list[Created]) -> int:
    """Horizontal/vertical on drawn lines that are exactly axis-aligned (rectangles already
    have them)."""
    n = 0
    gc = sk.GeometricConstraints
    for c in created:
        for key, obj in c.objs.items():
            d = safe(lambda: obj.Geometry.Direction)
            if d is None or safe(lambda: obj.CenterSketchPoint) is not None:
                continue
            try:
                if abs(d.Y) < 1e-9:
                    gc.AddHorizontal(obj)
                    n += 1
                elif abs(d.X) < 1e-9:
                    gc.AddVertical(obj)
                    n += 1
            except Exception:
                pass
    # slot sides: tangent arcs keep it a slot
    for c in created:
        if c.kind == "slot":
            for line_key in ("side1", "side2"):
                for arc_key in ("arc1", "arc2"):
                    safe(lambda: gc.AddTangent(c.objs[line_key], c.objs[arc_key]))
                    n += 1
    return n


def sketch_report(app: Any, sk: Any) -> dict[str, Any]:
    tg = app.TransientGeometry
    safe(lambda: sk.Solve())  # ConstraintStatus is stale until the sketch re-solves
    o = safe(lambda: sk.SketchToModelSpace(tg.CreatePoint2d(0, 0)))
    x = safe(lambda: sk.SketchToModelSpace(tg.CreatePoint2d(1, 0)))
    y = safe(lambda: sk.SketchToModelSpace(tg.CreatePoint2d(0, 1)))
    out: dict[str, Any] = {
        "sketch": sk.Name,
        "status": SKETCH_STATUS.get(safe(lambda: sk.ConstraintStatus), "unknown"),
        "counts": {
            "lines": sk.SketchLines.Count, "arcs": sk.SketchArcs.Count,
            "circles": sk.SketchCircles.Count, "points": sk.SketchPoints.Count,
            "dimensions": sk.DimensionConstraints.Count,
            "profiles": safe(lambda: sk.Profiles.Count),
        },
    }
    if o is not None and x is not None and y is not None:
        out["sketch_axes_model_mm"] = {
            "origin": pt_mm(o),
            "x_dir": [round(x.X - o.X, 6), round(x.Y - o.Y, 6), round(x.Z - o.Z, 6)],
            "y_dir": [round(y.X - o.X, 6), round(y.Y - o.Y, 6), round(y.Z - o.Z, 6)],
        }
    return out


def create_sketch(
    app: Any, doc: Any, plane: Any, entities: list[dict[str, Any]],
    constraints: Optional[list[dict[str, Any]]] = None, name: Optional[str] = None,
    auto_constraints: bool = True, data_driven: bool = False,
) -> dict[str, Any]:
    cd = part_definition(doc)
    if not entities:
        raise InventorError("Give at least one entity.")
    tg = app.TransientGeometry
    with transaction(app, doc, "MCP create_sketch"):
        planar, plane_label = resolve_plane(app, cd, plane)
        sk = cd.Sketches.Add(planar)
        rename(sk, name)
        origin = safe(lambda: sk.AddByProjectingEntity(cd.WorkPoints.Item(1)))
        created = [_add_entity(sk, tg, origin, spec) for spec in entities]
        merged = merge_coincident_points(sk)
        auto = auto_constrain(sk, created) if auto_constraints else 0
        results = apply_constraints(app, sk, constraints or [], created, origin)
    out = sketch_report(app, sk)
    out["plane"] = plane_label
    out["entities"] = [{"input": f"e{i}", "type": c.kind, "refs": c.refs} for i, c in enumerate(created)]
    out["merged_points"] = merged
    out["auto_constraints"] = auto
    failed = [r for r in results if not r["ok"]]
    out["constraints_added"] = len(results) - len(failed)
    if failed:
        out["constraint_errors"] = failed
    notes = [r for r in results if r.get("note")]
    if notes:
        out["constraint_notes"] = notes
    if data_driven:
        out["data_driven"] = True  # computed geometry (simulation, fitted data): exempt from dimensioning
    elif out["status"] != "fully_constrained":
        out["next"] = "Add dimensions/constraints with constrain_sketch until status is fully_constrained (refs: line3, circle1.center, origin, ...)."
    return out


def constrain_sketch(app: Any, doc: Any, sketch: str, constraints: list[dict[str, Any]]) -> dict[str, Any]:
    cd = part_definition(doc)
    sk = sketch_by_name(cd, sketch)
    origin = None
    for p in items(sk.SketchPoints):
        if safe(lambda: bool(p.Reference)) and abs(p.Geometry.X) < 1e-9 and abs(p.Geometry.Y) < 1e-9:
            origin = p
            break
    with transaction(app, doc, "MCP constrain_sketch"):
        results = apply_constraints(app, sk, constraints, [], origin)
    out = sketch_report(app, sk)
    failed = [r for r in results if not r["ok"]]
    out["constraints_added"] = len(results) - len(failed)
    if failed:
        out["constraint_errors"] = failed
    notes = [r for r in results if r.get("note")]
    if notes:
        out["constraint_notes"] = notes
    return out


def describe_sketch(app: Any, doc: Any, sketch: str) -> dict[str, Any]:
    """Every entity with its ref, coordinates (sketch mm) and whether it's projected."""
    cd = part_definition(doc)
    sk = sketch_by_name(cd, sketch)

    def p2(p):
        return [mm(p.Geometry.X), mm(p.Geometry.Y)]

    out = sketch_report(app, sk)
    out["lines"] = [{"ref": f"line{i}", "start": p2(l.StartSketchPoint), "end": p2(l.EndSketchPoint),
                     "construction": bool(safe(lambda: l.Construction, False)),
                     "projected": bool(safe(lambda: l.Reference, False))}
                    for i, l in enumerate(items(sk.SketchLines), 1)]
    out["circles"] = [{"ref": f"circle{i}", "center": p2(c.CenterSketchPoint), "diameter": mm(c.Radius * 2)}
                      for i, c in enumerate(items(sk.SketchCircles), 1)]
    out["arcs"] = [{"ref": f"arc{i}", "center": p2(a.CenterSketchPoint), "start": p2(a.StartSketchPoint),
                    "end": p2(a.EndSketchPoint), "radius": mm(a.Radius)}
                   for i, a in enumerate(items(sk.SketchArcs), 1)]
    out["points"] = [{"ref": f"point{i}", "at": p2(p), "projected": bool(safe(lambda: p.Reference, False)),
                      "hole_center": bool(safe(lambda: p.HoleCenter, False))}
                     for i, p in enumerate(items(sk.SketchPoints), 1)]
    out["dimensions"] = [{"name": safe(lambda: d.Parameter.Name), "expression": safe(lambda: d.Parameter.Expression)}
                         for d in items(sk.DimensionConstraints)]
    return out


# ---------------------------------------------------------------------------
# sketch-based features
# ---------------------------------------------------------------------------
def _profile(app: Any, sk: Any, profile_entities: Optional[list[str]]) -> Any:
    if profile_entities:
        ents = [resolve_ref(sk, r, [], None) for r in profile_entities]
        return sk.Profiles.AddForSolid(True, object_collection(app, ents))
    try:
        return sk.Profiles.AddForSolid()
    except Exception as exc:
        raise InventorError(
            f"Sketch '{sk.Name}' has no closed profile ({_short(exc)}). Check that its outline is closed "
            "(describe_sketch shows endpoints)."
        ) from exc


def extrude(
    app: Any, doc: Any, sketch: str, distance_mm: Any = None, through_all: bool = False,
    direction: str = "positive", operation: str = "join", profile_entities: Optional[list[str]] = None,
    taper_deg: Optional[float] = None, name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    sk = sketch_by_name(cd, sketch)
    if not through_all and distance_mm is None:
        raise InventorError("Give distance_mm, or through_all=true.")
    with transaction(app, doc, "MCP extrude"), keep_sketches_unshared([sk]):
        prof = _profile(app, sk, profile_entities)
        ext = cd.Features.ExtrudeFeatures
        definition = ext.CreateExtrudeDefinition(prof, OPERATIONS[operation])
        if through_all:
            definition.SetThroughAllExtent(DIRECTIONS[direction])
        else:
            definition.SetDistanceExtent(length(distance_mm)[1], DIRECTIONS[direction])
        if taper_deg:
            definition.TaperAngle = f"{taper_deg} deg"
        f = ext.Add(definition)
        rename(f, name)
        return feature_report(f)


def revolve(
    app: Any, doc: Any, sketch: str, axis: Any, angle_deg: Optional[float] = None,
    direction: str = "positive", operation: str = "join", profile_entities: Optional[list[str]] = None,
    name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    sk = sketch_by_name(cd, sketch)
    with transaction(app, doc, "MCP revolve"), keep_sketches_unshared([sk]):
        prof = _profile(app, sk, profile_entities)
        ax = resolve_axis(app, cd, axis, sketch=sk)
        rev = cd.Features.RevolveFeatures
        if angle_deg is None or abs(angle_deg) >= 360:
            f = rev.AddFull(prof, ax, OPERATIONS[operation])
        else:
            f = rev.AddByAngle(prof, ax, math.radians(angle_deg), DIRECTIONS[direction], OPERATIONS[operation])
        rename(f, name)
        return feature_report(f)


# ---------------------------------------------------------------------------
# 3D sketches, paths, lofts and sweeps
# ---------------------------------------------------------------------------
def find_any_sketch(cd: Any, name: str) -> tuple[Any, bool]:
    """(sketch, is_3d) by name, 2D sketches first."""
    sk = safe(lambda: cd.Sketches.Item(name))
    if sk is not None:
        return sk, False
    sk = safe(lambda: cd.Sketches3D.Item(name))
    if sk is not None:
        return sk, True
    names = [s.Name for s in items(cd.Sketches)] + [s.Name for s in items(cd.Sketches3D)]
    raise InventorError(f"No sketch named '{name}'. Sketches: {', '.join(names)}")


def _first_curve(sk: Any, is_3d: bool) -> Any:
    colls = (("SketchSplines3D", "SketchArcs3D", "SketchLines3D") if is_3d
             else ("SketchSplines", "SketchArcs", "SketchLines"))
    for coll_name in colls:
        coll = safe(lambda: getattr(sk, coll_name))
        if coll is None:
            continue
        for c in items(coll):
            if not safe(lambda: bool(c.Reference), False) and not safe(lambda: bool(c.Construction), False):
                return c
    raise InventorError(f"Sketch '{sk.Name}' has no line, arc or spline to use as a path.")


def make_path(cd: Any, spec: Any) -> Any:
    """A sweep/loft path from a sketch: 'Ball Path' (its first curve; connected curves are
    chained automatically) or {'sketch': 'Ball Path', 'entity': 'spline1'}."""
    if isinstance(spec, str):
        spec = {"sketch": spec}
    sk, is_3d = find_any_sketch(cd, spec["sketch"])
    ref = spec.get("entity")
    if ref is None:
        curve = _first_curve(sk, is_3d)
    elif is_3d:
        head = ref.rstrip("0123456789")
        idx = int(ref[len(head):])
        coll = {"line": "SketchLines3D", "arc": "SketchArcs3D", "spline": "SketchSplines3D"}.get(head)
        if coll is None:
            raise InventorError(f"In a 3D sketch use line<N>, arc<N> or spline<N>, not '{ref}'.")
        curve = getattr(sk, coll).Item(idx)
    else:
        curve = resolve_ref(sk, ref, [], None)
    return cd.Features.SweepFeatures.CreatePath(curve)


def _section_profile(app: Any, cd: Any, section: Any) -> Any:
    if isinstance(section, str):
        section = {"sketch": section}
    sk = sketch_by_name(cd, section["sketch"])
    return _profile(app, sk, section.get("profile_entities"))


def loft(
    app: Any, doc: Any, sections: list[Any], operation: str = "join", closed: bool = False,
    name: Optional[str] = None,
) -> dict[str, Any]:
    """Loft through 2+ closed section profiles, in order. Rails and centerlines aren't
    offered: Inventor 2027's API rejects them from this server (LoftRails.Add answers
    E_INVALIDARG), so shape the transition with more sections or use sweep with a
    guide_rail."""
    cd = part_definition(doc)
    if len(sections) < 2:
        raise InventorError("A loft needs at least 2 sections (sketch names, in order).")
    section_sketches = [sketch_by_name(cd, s if isinstance(s, str) else s["sketch"]) for s in sections]
    with transaction(app, doc, "MCP loft"), keep_sketches_unshared(section_sketches):
        profiles = object_collection(app, [_section_profile(app, cd, s) for s in sections])
        lf = cd.Features.LoftFeatures
        d = lf.CreateLoftDefinition(profiles, OPERATIONS[operation])
        if closed:
            d.Closed = True
        f = lf.Add(d)
        rename(f, name)
    out = feature_report(f)
    out["sections"] = len(sections)
    return out


def sweep(
    app: Any, doc: Any, profile_sketch: str, path: Any, operation: str = "join",
    guide_rail: Any = None, taper_deg: Optional[float] = None,
    profile_entities: Optional[list[str]] = None, name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    involved = [sketch_by_name(cd, profile_sketch)]
    for spec in (path, guide_rail):
        if spec is not None:
            involved.append(find_any_sketch(cd, spec if isinstance(spec, str) else spec["sketch"])[0])
    with transaction(app, doc, "MCP sweep"), keep_sketches_unshared(involved):
        prof = _profile(app, sketch_by_name(cd, profile_sketch), profile_entities)
        pth = make_path(cd, path)
        sf = cd.Features.SweepFeatures
        if guide_rail is not None:
            f = sf.AddUsingPathAndGuideRail(prof, pth, make_path(cd, guide_rail), OPERATIONS[operation], 59393)  # kXYProfileScaling
        else:
            d = sf.CreateSweepDefinition(104449, prof, pth, OPERATIONS[operation])  # kPathSweepType
            if taper_deg:
                d.TaperAngle = f"{taper_deg} deg"
            f = sf.Add(d)
        rename(f, name)
    return feature_report(f)


def create_sketch_3d(
    app: Any, doc: Any, points_mm: list[list[float]], kind: str = "spline",
    name: Optional[str] = None,
) -> dict[str, Any]:
    """A 3D sketch through model-space points (e.g. a simulated ball path): one spline
    through all of them, or a polyline. Data-driven, so it isn't dimensioned."""
    cd = part_definition(doc)
    if len(points_mm) < 2:
        raise InventorError("Give at least 2 points.")
    tg = app.TransientGeometry
    pts = [tg.CreatePoint(cm(p[0]), cm(p[1]), cm(p[2])) for p in points_mm]
    with transaction(app, doc, "MCP create_sketch_3d"):
        sk = cd.Sketches3D.Add()
        rename(sk, name)
        if kind == "spline":
            sk.SketchSplines3D.Add(object_collection(app, pts))
        elif kind == "polyline":
            prev = None
            for a, b in zip(pts, pts[1:]):
                ln = sk.SketchLines3D.AddByTwoPoints(prev if prev is not None else a, b)
                prev = ln.EndSketchPoint
        else:
            raise InventorError("kind must be spline or polyline.")
    return {"sketch": sk.Name, "kind": kind, "points": len(pts), "data_driven": True,
            "use_as": f"path/rail '{sk.Name}' in sweep or loft"}


# ---------------------------------------------------------------------------
# holes
# ---------------------------------------------------------------------------
def _hole_points(app: Any, sk: Any, origin: Any, points: list[list[float]], grid: Optional[dict[str, Any]]):
    """Hole centres plus their dimensioning plan. Returns (points, dims) where dims are
    apply_constraints specs."""
    tg = app.TransientGeometry
    coords: list[Any] = []  # Point2d in sketch space
    exprs: list[tuple[Optional[str], Optional[str]]] = []
    if grid:
        a = to_sketch_point(sk, tg, grid.get("anchor_mm", [0.0, 0.0]))
        pitch_cm, pitch_expr = length(grid.get("pitch", grid.get("pitch_mm", 8.0)))
        for cell in grid["cells"]:
            i, j = cell
            coords.append(tg.CreatePoint2d(a.X + i * pitch_cm, a.Y + j * pitch_cm))
            exprs.append((f"{abs(i)} * {pitch_expr}" if i else None, f"{abs(j)} * {pitch_expr}" if j else None))
    for p in points or []:
        coords.append(to_sketch_point(sk, tg, list(p)))
        exprs.append((None, None))
    if not coords:
        raise InventorError("Give points_mm and/or grid cells.")
    pts = []
    for g in coords:
        if origin is not None and _same(g, origin.Geometry):
            pts.append(origin)  # build on the origin, don't stack a point on it
        else:
            pts.append(sk.SketchPoints.Add(g, True))
    return pts, exprs


def _dimension_holes(app: Any, sk: Any, origin: Any, pts: list[Any], exprs) -> list[dict[str, Any]]:
    """First hole located from the origin (horizontal + vertical), every other hole from
    the first. Grid holes get pitch-multiple expressions."""
    tg = app.TransientGeometry
    dc, gc = sk.DimensionConstraints, sk.GeometricConstraints
    errors = []

    def locate(p, ref, ex):
        dx = p.Geometry.X - ref.Geometry.X
        dy = p.Geometry.Y - ref.Geometry.Y
        try:
            if abs(dx) < 1e-7:
                gc.AddVerticalAlign(ref, p)
            else:
                d = dc.AddTwoPointDistance(ref, p, K_HORIZONTAL_DIM, tg.CreatePoint2d((p.Geometry.X + ref.Geometry.X) / 2, p.Geometry.Y + 0.4))
                if ex and ex[0]:
                    d.Parameter.Expression = ex[0]
            if abs(dy) < 1e-7:
                gc.AddHorizontalAlign(ref, p)
            else:
                d = dc.AddTwoPointDistance(ref, p, K_VERTICAL_DIM, tg.CreatePoint2d(p.Geometry.X + 0.4, (p.Geometry.Y + ref.Geometry.Y) / 2))
                if ex and ex[1]:
                    d.Parameter.Expression = ex[1]
        except Exception as exc:
            errors.append({"point": [mm(p.Geometry.X), mm(p.Geometry.Y)], "error": _short(exc)})

    first = pts[0]
    if first is not origin and origin is not None:
        locate(first, origin, None)
    for p, ex in zip(pts[1:], exprs[1:]):
        if p is origin:
            continue
        # grid expressions are relative to the anchor cell, which is the first point only
        # when the first cell is [0, 0]; otherwise plain distances are used
        locate(p, first, ex if exprs[0] == (None, None) else None)
    return errors


def add_holes(
    app: Any, doc: Any, plane: Any, diameter_mm: Any = None,
    points_mm: Optional[list[list[float]]] = None, grid: Optional[dict[str, Any]] = None,
    depth_mm: Any = None, through_all: bool = True, direction: Optional[str] = None,
    counterbore: Optional[dict[str, Any]] = None, countersink: Optional[dict[str, Any]] = None,
    tapped: Optional[dict[str, Any]] = None, flat_bottom: bool = False, name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    if diameter_mm is None and not tapped:
        raise InventorError("Give diameter_mm (or tapped with a thread designation).")
    with transaction(app, doc, "MCP add_holes"):
        planar, plane_label = resolve_plane(app, cd, plane)
        sk = cd.Sketches.Add(planar)
        origin = safe(lambda: sk.AddByProjectingEntity(cd.WorkPoints.Item(1)))
        pts, exprs = _hole_points(app, sk, origin, points_mm or [], grid)
        dim_errors = _dimension_holes(app, sk, origin, pts, exprs)
        hf = cd.Features.HoleFeatures
        placement = hf.CreateSketchPlacementDefinition(object_collection(app, pts))
        # Lengths go in as expressions ("0.201 in") so the feature shows the unit you gave.
        E = lambda v: length(v)[1]  # noqa: E731
        size: Any = E(diameter_mm) if diameter_mm is not None else None
        if tapped:
            args = [bool(tapped.get("right_handed", True)), tapped.get("thread_type", "ISO Metric profile"),
                    tapped["designation"], tapped.get("class", "6H")]
            if tapped.get("thread_depth_mm"):
                args += [False, E(tapped["thread_depth_mm"])]
            else:
                args += [True]
            size = hf.CreateTapInfo(*args)
        if not through_all and depth_mm is None:
            raise InventorError("Give depth_mm or through_all=true.")
        tip = math.radians(118)

        def make(dirn: int) -> Any:
            if counterbore:
                cb_d = E(counterbore.get("diameter", counterbore.get("diameter_mm")))
                cb_depth = E(counterbore.get("depth", counterbore.get("depth_mm")))
                if through_all:
                    return hf.AddCBoreByThroughAllExtent(placement, size, dirn, cb_d, cb_depth)
                return hf.AddCBoreByDistanceExtent(placement, size, E(depth_mm), dirn, cb_d, cb_depth, flat_bottom, tip)
            if countersink:
                cs_d = E(countersink.get("diameter", countersink.get("diameter_mm")))
                cs_a = f"{countersink.get('angle_deg', 90)} deg"
                if through_all:
                    return hf.AddCSinkByThroughAllExtent(placement, size, dirn, cs_d, cs_a)
                return hf.AddCSinkByDistanceExtent(placement, size, E(depth_mm), dirn, cs_d, cs_a, flat_bottom, tip)
            if through_all:
                return hf.AddDrilledByThroughAllExtent(placement, size, dirn)
            return hf.AddDrilledByDistanceExtent(placement, size, E(depth_mm), dirn, flat_bottom, tip)

        # Which way is "into the material" depends on the face; if the first try cuts
        # nothing (feature in error), drill the other way.
        order = [direction] if direction else ["positive", "negative"]
        f = None
        for i, dname in enumerate(order):
            f = make(DIRECTIONS[dname])
            if safe(lambda: f.HealthStatus) == K_UP_TO_DATE or i == len(order) - 1:
                direction = dname
                break
            f.Delete(True)  # keep the placement sketch for the second try
        rename(f, name)
    out = feature_report(f)
    safe(lambda: sk.Solve())
    out.update({"sketch": sk.Name, "plane": plane_label, "holes": len(pts), "direction": direction,
                "sketch_status": SKETCH_STATUS.get(safe(lambda: sk.ConstraintStatus), "unknown")})
    if dim_errors:
        out["dimension_errors"] = dim_errors
    return out


# ---------------------------------------------------------------------------
# patterns, mirror
# ---------------------------------------------------------------------------
def rectangular_pattern(
    app: Any, doc: Any, features: list[str], x_axis: Any, x_count: int, x_spacing_mm: float,
    y_axis: Any = None, y_count: int = 1, y_spacing_mm: float = 0.0,
    x_reverse: bool = False, y_reverse: bool = False, name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    parents = object_collection(app, [feature_by_name(cd, n) for n in features])
    with transaction(app, doc, "MCP rectangular_pattern"):
        xa = resolve_axis(app, cd, x_axis)
        rp = cd.Features.RectangularPatternFeatures
        d = rp.CreateDefinition(parents, xa, not x_reverse, int(x_count), cm(x_spacing_mm))
        if y_axis is not None and y_count > 1:
            d.YDirectionEntity = resolve_axis(app, cd, y_axis)
            d.NaturalYDirection = not y_reverse
            d.YCount = int(y_count)
            d.YSpacing = cm(y_spacing_mm)
        f = rp.AddByDefinition(d)
        rename(f, name)
        return feature_report(f)


def circular_pattern(
    app: Any, doc: Any, features: list[str], axis: Any, count: int, angle_deg: float = 360.0,
    reverse: bool = False, name: Optional[str] = None,
) -> dict[str, Any]:
    cd = part_definition(doc)
    parents = object_collection(app, [feature_by_name(cd, n) for n in features])
    with transaction(app, doc, "MCP circular_pattern"):
        ax = resolve_axis(app, cd, axis)
        cp = cd.Features.CircularPatternFeatures
        d = cp.CreateDefinition(parents, ax, not reverse, int(count), f"{angle_deg} deg", True)
        f = cp.AddByDefinition(d)
        rename(f, name)
        return feature_report(f)


def mirror_features(app: Any, doc: Any, features: list[str], plane: Any, name: Optional[str] = None) -> dict[str, Any]:
    cd = part_definition(doc)
    parents = object_collection(app, [feature_by_name(cd, n) for n in features])
    with transaction(app, doc, "MCP mirror_features"):
        pl, label = resolve_plane(app, cd, plane)
        mf = cd.Features.MirrorFeatures
        d = mf.CreateDefinition(parents, pl)
        f = mf.AddByDefinition(d)
        rename(f, name)
        out = feature_report(f)
        out["plane"] = label
        return out


# ---------------------------------------------------------------------------
# edge treatments
# ---------------------------------------------------------------------------
def _edges(app: Any, cd: Any, edges_near_mm: list[list[float]], tolerance_mm: float) -> Any:
    coll = app.TransientObjects.CreateEdgeCollection()
    for p in edges_near_mm:
        coll.Add(locate_in_part(app, cd, p, "edge", tolerance_mm))
    return coll


def fillet_edges(app: Any, doc: Any, edges_near_mm: list[list[float]], radius_mm: float,
                 tolerance_mm: float = 2.0, name: Optional[str] = None) -> dict[str, Any]:
    cd = part_definition(doc)
    with transaction(app, doc, "MCP fillet_edges"):
        edges = _edges(app, cd, edges_near_mm, tolerance_mm)
        f = cd.Features.FilletFeatures.AddSimple(edges, cm(radius_mm))
        rename(f, name)
        out = feature_report(f)
        out["edges"] = edges.Count
        return out


def chamfer_edges(app: Any, doc: Any, edges_near_mm: list[list[float]], distance_mm: float,
                  tolerance_mm: float = 2.0, name: Optional[str] = None) -> dict[str, Any]:
    cd = part_definition(doc)
    with transaction(app, doc, "MCP chamfer_edges"):
        edges = _edges(app, cd, edges_near_mm, tolerance_mm)
        f = cd.Features.ChamferFeatures.AddUsingDistance(edges, cm(distance_mm))
        rename(f, name)
        out = feature_report(f)
        out["edges"] = edges.Count
        return out


# ---------------------------------------------------------------------------
# assemblies: constraints on faces and holes
# ---------------------------------------------------------------------------
def _assembly_pick(app: Any, find_occurrence, cd: Any, occurrence: str, near_mm: list[float], pick: str, tol: float):
    from . import joints

    if pick in ("circle", "plane"):
        entity, occ = joints.locate(app, find_occurrence, cd, occurrence, near_mm, pick, tol)
    else:  # cylinder: locate the face in part space
        occ = find_occurrence(cd, occurrence)
        p_part = joints._to_part_space(app, occ, near_mm)
        pdef = occ.Definition
        entity = None
        steps = [t for t in TOL_STEPS_CM if t < tol / 10.0] + [tol / 10.0]
        for step in steps:
            for body in items(pdef.SurfaceBodies):
                hit = safe(lambda: body.LocateUsingPoint(K_FACE_OBJECT, p_part, step))
                if hit is not None and _kind(hit) == "cylinder":
                    entity = hit
                    break
            if entity is not None:
                break
        if entity is None:
            raise InventorError(f"No cylindrical face on '{occurrence}' within {tol} mm of {near_mm}.")
    return joints.proxy(occ, entity), occ


def add_face_constraint(
    app: Any, doc: Any, find_occurrence, kind: str,
    occurrence_one: Optional[str] = None, near_one_mm: Optional[list[float]] = None,
    occurrence_two: Optional[str] = None, near_two_mm: Optional[list[float]] = None,
    offset_mm: float = 0.0, angle_deg: float = 0.0, opposed: bool = True,
    tolerance_mm: float = 5.0, name: Optional[str] = None,
) -> dict[str, Any]:
    """kind: mate / flush / angle (planar faces), axis_mate (cylindrical faces: coaxial),
    insert (circular edges: coaxial + face contact). Without occurrences, uses the two
    items selected in Inventor."""
    if doc.DocumentType != K_ASSEMBLY:
        raise InventorError("This tool works on an assembly.")
    from . import joints

    cd = doc.ComponentDefinition
    pick = {"mate": "plane", "flush": "plane", "angle": "plane", "axis_mate": "cylinder", "insert": "circle"}.get(kind)
    if pick is None:
        raise InventorError("kind must be mate, flush, angle, axis_mate or insert.")
    with transaction(app, doc, f"MCP {kind} constraint"):
        if occurrence_one is None and occurrence_two is None:
            sel = [o for o in items(doc.SelectSet)]
            if len(sel) != 2:
                raise InventorError(f"Select exactly two items in Inventor (found {len(sel)}), or give occurrences and near points.")
            e1, e2 = sel
        else:
            if not (occurrence_one and occurrence_two and near_one_mm and near_two_mm):
                raise InventorError("Give occurrence_one, near_one_mm, occurrence_two and near_two_mm.")
            e1, _ = _assembly_pick(app, find_occurrence, cd, occurrence_one, near_one_mm, pick, tolerance_mm)
            e2, _ = _assembly_pick(app, find_occurrence, cd, occurrence_two, near_two_mm, pick, tolerance_mm)
        cons = cd.Constraints
        if kind == "mate":
            c = cons.AddMateConstraint(e1, e2, cm(offset_mm), K_NO_INFERENCE, K_NO_INFERENCE)
        elif kind == "axis_mate":
            c = cons.AddMateConstraint(e1, e2, 0.0, K_INFERRED_LINE, K_INFERRED_LINE)
        elif kind == "flush":
            c = cons.AddFlushConstraint(e1, e2, cm(offset_mm))
        elif kind == "angle":
            c = cons.AddAngleConstraint(e1, e2, math.radians(angle_deg))
        else:
            c = cons.AddInsertConstraint(e1, e2, bool(opposed), cm(offset_mm))
        rename(c, name)
        doc.Update()
        return {
            "constraint": c.Name, "kind": kind, "health": health(c),
            "one": joints.describe(e1), "two": joints.describe(e2),
        }


# ---------------------------------------------------------------------------
# measuring
# ---------------------------------------------------------------------------
def _measure_target(app: Any, doc: Any, find_occurrence, spec: dict[str, Any]) -> Any:
    tg = app.TransientGeometry
    if "point_mm" in spec:
        p = spec["point_mm"]
        return tg.CreatePoint(cm(p[0]), cm(p[1]), cm(p[2]))
    cd = doc.ComponentDefinition
    pick = spec.get("pick", "face")
    tol = spec.get("tolerance_mm", 2.0)
    if "origin" in spec:
        key = spec["origin"].upper()
        if key in ORIGIN_PLANES:
            ent_of = lambda d: d.WorkPlanes.Item(ORIGIN_PLANES[key])  # noqa: E731
        elif key in ORIGIN_AXES:
            ent_of = lambda d: d.WorkAxes.Item(ORIGIN_AXES[key])  # noqa: E731
        elif key == "POINT":
            ent_of = lambda d: d.WorkPoints.Item(1)  # noqa: E731
        else:
            raise InventorError("origin must be XY, XZ, YZ, X, Y, Z or point.")
        if spec.get("occurrence"):
            from . import joints
            occ = find_occurrence(cd, spec["occurrence"])
            return joints.proxy(occ, ent_of(occ.Definition))
        return ent_of(cd)
    if doc.DocumentType == K_ASSEMBLY:
        if not spec.get("occurrence"):
            raise InventorError("In an assembly, each target needs an occurrence (or point_mm / origin).")
        from . import joints
        occ = find_occurrence(cd, spec["occurrence"])
        p_part = joints._to_part_space(app, occ, spec["near_mm"])
        part_pt = [mm(p_part.X), mm(p_part.Y), mm(p_part.Z)]
        ent = locate_in_part(app, occ.Definition, part_pt, pick, tol)
        return joints.proxy(occ, ent)
    return locate_in_part(app, cd, spec["near_mm"], pick, tol)


def measure(app: Any, doc: Any, find_occurrence, a: dict[str, Any], b: dict[str, Any]) -> dict[str, Any]:
    """Minimum distance (and angle, where it means something) between two targets. Each
    target: {'point_mm': [x,y,z]}, {'origin': 'XY'|'X'|'point', 'occurrence'?}, or
    {'near_mm': [x,y,z], 'pick': 'face'|'plane'|'cylinder'|'edge'|'circle', 'occurrence'?
    (assemblies)}. Changes nothing."""
    ea = _measure_target(app, doc, find_occurrence, a)
    eb = _measure_target(app, doc, find_occurrence, b)
    mt = app.MeasureTools
    out: dict[str, Any] = {}
    d = safe(lambda: mt.GetMinimumDistance(ea, eb))
    if isinstance(d, tuple):  # late binding returns the [out] Context alongside the value
        d = d[0]
    if d is None:
        raise InventorError("Inventor couldn't measure between those two targets.")
    out["min_distance_mm"] = mm(d)
    ang = safe(lambda: mt.GetAngle(ea, eb))
    if isinstance(ang, tuple):
        ang = ang[0]
    if isinstance(ang, (int, float)):
        out["angle_deg"] = round(math.degrees(ang), 4)
    from . import joints
    out["a"] = joints.describe(ea) if not hasattr(ea, "X") else {"point_mm": pt_mm(ea)}
    out["b"] = joints.describe(eb) if not hasattr(eb, "X") else {"point_mm": pt_mm(eb)}
    return out


# ---------------------------------------------------------------------------
# batch export
# ---------------------------------------------------------------------------
EXPORT_EXT = {"step": ".stp", "stl": ".stl", "iges": ".igs", "sat": ".sat", "dxf_flat": ".dxf"}
FLAT_DXF = "FLAT PATTERN DXF?AcadVersion=2018&OuterProfileLayer=Outer&InteriorProfilesLayer=Inner"


def _safe_filename(name: str) -> str:
    bad = '<>:"/\\|?*'
    return "".join("_" if ch in bad else ch for ch in name).strip() or "part"


def export_parts(app: Any, doc: Any, folder: str, fmt: str = "step", name_by: str = "file",
                 overwrite: bool = False, include_suppressed: bool = False) -> dict[str, Any]:
    """Export every distinct part an assembly uses (at any depth) to a folder. dxf_flat
    writes sheet-metal flat patterns (non-sheet-metal parts are skipped). Unsaved
    flat-pattern creation is reported; nothing is saved."""
    if doc.DocumentType != K_ASSEMBLY:
        raise InventorError("export_parts works on an assembly; use export_document for one part.")
    ext = EXPORT_EXT.get(fmt)
    if ext is None:
        raise InventorError(f"fmt must be one of {', '.join(EXPORT_EXT)}.")
    os.makedirs(folder, exist_ok=True)
    seen, taken, written, skipped = set(), set(), [], []
    suppressed_files = set()
    if not include_suppressed:
        for occ in items(doc.ComponentDefinition.Occurrences.AllLeafOccurrences):
            if safe(lambda: occ.Suppressed):
                suppressed_files.add((safe(lambda: occ.ReferencedDocumentDescriptor.FullDocumentName) or "").lower())
    for rd in items(doc.AllReferencedDocuments):
        if rd.DocumentType != K_PART:
            continue
        full = (rd.FullFileName or "").lower()
        if full in seen:
            continue
        seen.add(full)
        if full in suppressed_files:
            skipped.append({"file": rd.FullFileName, "reason": "suppressed"})
            continue
        base = os.path.splitext(os.path.basename(rd.FullFileName))[0]
        if name_by == "part_number":
            pn = safe(lambda: rd.PropertySets.Item("Design Tracking Properties").Item("Part Number").Value)
            base = pn or base
        stem, n = _safe_filename(base), 1
        target = os.path.join(folder, stem + ext)
        while target.lower() in taken:  # two parts with one name (or Part Number) in this run
            n += 1
            target = os.path.join(folder, f"{stem}_{n}{ext}")
        taken.add(target.lower())
        if os.path.exists(target) and not overwrite:
            skipped.append({"file": rd.FullFileName, "reason": f"{target} exists (overwrite=false)"})
            continue
        try:
            if fmt == "dxf_flat":
                cd = rd.ComponentDefinition
                if safe(lambda: cd.HasFlatPattern) is None:  # only sheet-metal definitions have it
                    skipped.append({"file": rd.FullFileName, "reason": "not sheet metal"})
                    continue
                created = False
                if not cd.HasFlatPattern:
                    cd.Unfold()
                    safe(lambda: cd.FlatPattern.ExitEdit())
                    created = True
                cd.DataIO.WriteDataToFile(FLAT_DXF, target)
                entry = {"file": rd.FullFileName, "wrote": target}
                if created:
                    entry["flat_pattern_created"] = True
                written.append(entry)
            else:
                rd.SaveAs(target, True)
                written.append({"file": rd.FullFileName, "wrote": target})
        except Exception as exc:
            skipped.append({"file": rd.FullFileName, "reason": _short(exc)})
    return {"folder": folder, "format": fmt, "written": len(written), "files": written, "skipped": skipped}


# ---------------------------------------------------------------------------
# drawings
# ---------------------------------------------------------------------------
STANDARD_SCALES = [10, 5, 4, 2, 1, 0.5, 0.25, 0.2, 0.1, 0.05, 0.02, 0.01]


def create_drawing(
    app: Any, model_doc: Any, views: Optional[list[str]] = None, base: str = "front",
    scale: Optional[float] = None, style: str = "hidden_lines", template: Optional[str] = None,
    pdf_path: Optional[str] = None,
) -> dict[str, Any]:
    """New drawing of a saved part/assembly: a base view plus projected views ('top',
    'right', 'iso'), auto-scaled to the sheet. Unsaved; optional PDF export."""
    if model_doc.DocumentType not in (K_PART, K_ASSEMBLY):
        raise InventorError("Make drawings of parts or assemblies.")
    if not model_doc.FullFileName:
        raise InventorError("Save the model first; a drawing references the file on disk.")
    views = views if views is not None else ["top", "right", "iso"]
    tpl = template or app.FileManager.GetTemplateFile(K_DRAWING, K_METRIC)
    dwg = app.Documents.Add(K_DRAWING, tpl, True)
    sheet = dwg.ActiveSheet
    W, H = sheet.Width, sheet.Height
    tg = app.TransientGeometry
    box = model_doc.ComponentDefinition.RangeBox
    ext = [box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y, box.MaxPoint.Z - box.MinPoint.Z]
    biggest = max(ext) or 1.0
    if scale is None:
        cell = min(W, H) * 0.35
        scale = next((s for s in STANDARD_SCALES if biggest * s <= cell), STANDARD_SCALES[-1])
    st = VIEW_STYLES.get(style, VIEW_STYLES["hidden_lines"])
    bx, by = W * 0.3, H * 0.62
    base_view = sheet.DrawingViews.AddBaseView(
        model_doc, tg.CreatePoint2d(bx, by), scale, VIEW_ORIENTATIONS[base], st)
    made = [{"view": base_view.Name, "kind": f"base ({base})"}]
    spots = {"right": (W * 0.68, by), "top": (bx, H * 0.24), "iso": (W * 0.72, H * 0.26)}
    for v in views:
        if v not in spots:
            raise InventorError(f"Unknown projected view '{v}'. Use top, right or iso.")
        x, y = spots[v]
        pv = sheet.DrawingViews.AddProjectedView(base_view, tg.CreatePoint2d(x, y), VIEW_STYLES["shaded"] if v == "iso" and style == "shaded" else st)
        made.append({"view": pv.Name, "kind": v})
    out = {"drawing": dwg.DisplayName, "sheet": sheet.Name, "scale": scale,
           "sheet_size_mm": [mm(W), mm(H)], "views": made,
           "note": "Placement is by position; with a first-angle template the view below the base is the top view, "
                   "with third-angle it's the bottom view. The drawing is unsaved: use save_document with save_as."}
    if pdf_path:
        dwg.SaveAs(pdf_path, True)
        out["pdf"] = pdf_path if os.path.exists(pdf_path) else None
    return out

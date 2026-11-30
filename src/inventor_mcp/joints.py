"""Assembly joints: create them from the user's selection or from a hint
(occurrence + an approximate point), and describe the geometry they snap to.

Finding geometry never walks a part's edge list: over COM that costs ~12 ms per edge
(a goBILDA channel has 5000+ edges, so ~1-2 minutes). Instead the hint point is moved
into the part's own coordinates and handed to SurfaceBody.LocateUsingPoint, which
Inventor answers in tens of milliseconds.

Joints work like the Joint dialog: occurrence ONE moves onto occurrence TWO.
"""

import math
from typing import Any, Optional

from .com_bridge import InventorError, early_bound, unwrap

# AssemblyJointTypeEnum
JOINT_TYPES = {
    "rigid": 102401,
    "rotational": 102402,
    "slider": 102403,
    "cylindrical": 102404,
    "planar": 102405,
    "ball": 102406,
}
K_NO_POINT_INTENT = 58117
K_PLANAR_FACE_CENTER_INTENT = 57868
K_EDGE_OBJECT = 67120176  # ObjectTypeEnum.kEdgeObject
K_FACE_OBJECT = 67119408  # ObjectTypeEnum.kFaceObject
K_CIRCLE_CURVE = 5124
K_CIRCULAR_ARC_CURVE = 5125
K_PLANE_SURFACE = 5890
K_CYLINDER_SURFACE = 5891
K_CONE_SURFACE = 5892
K_PART = 12290
K_ASSEMBLY = 12291


def _items(collection: Any):
    for i in range(1, collection.Count + 1):
        yield collection.Item(i)


def _mm(cm: float) -> float:
    return round(cm * 10.0, 4)


def _vec(v: Any) -> list[float]:
    return [round(v.X, 6), round(v.Y, 6), round(v.Z, 6)]


def _pt(p: Any) -> list[float]:
    return [_mm(p.X), _mm(p.Y), _mm(p.Z)]


def _safe(fn, default=None):
    try:
        return fn()
    except Exception:
        return default


def _kind_of(entity: Any) -> str:
    """'circle' | 'arc' | 'edge' | 'plane' | 'cylinder' | 'cone' | 'face' | 'point' | other."""
    gt = _safe(lambda: entity.GeometryType)
    if gt is not None and _safe(lambda: entity.Evaluator.Area) is None:  # an edge
        return {K_CIRCLE_CURVE: "circle", K_CIRCULAR_ARC_CURVE: "arc"}.get(gt, "edge")
    st = _safe(lambda: entity.SurfaceType)
    if st is not None:
        return {K_PLANE_SURFACE: "plane", K_CYLINDER_SURFACE: "cylinder", K_CONE_SURFACE: "cone"}.get(st, "face")
    if _safe(lambda: entity.Point) is not None:
        return "point"
    return "unknown"


def describe(entity: Any) -> dict[str, Any]:
    """Center/radius/axis of a circle, center/normal of a plane, in the entity's own
    space (assembly mm for proxies). Only a few COM calls; safe on big parts."""
    kind = _kind_of(entity)
    out: dict[str, Any] = {"kind": kind}
    occ = _safe(lambda: entity.ContainingOccurrence)
    if occ is not None:
        out["occurrence"] = _safe(lambda: occ.Name)
    g = _safe(lambda: entity.Geometry)
    if kind in ("circle", "arc") and g is not None:
        out["center_mm"] = _pt(g.Center)
        out["radius_mm"] = _mm(g.Radius)
        out["axis"] = _vec(g.Normal)
    elif kind == "cylinder" and g is not None:
        out["axis_point_mm"] = _pt(g.BasePoint)
        out["radius_mm"] = _mm(g.Radius)
        out["axis"] = _vec(g.AxisVector)
    elif kind == "plane":
        if g is not None:
            out["normal"] = _vec(g.Normal)  # Plane.Normal ignores face sense
        box = _safe(lambda: entity.Evaluator.RangeBox) or _safe(lambda: entity.RangeBox)
        if box is not None:
            lo, hi = box.MinPoint, box.MaxPoint
            out["center_mm"] = [_mm((lo.X + hi.X) / 2), _mm((lo.Y + hi.Y) / 2), _mm((lo.Z + hi.Z) / 2)]
        area = _safe(lambda: entity.Evaluator.Area)
        if area is not None:
            out["area_mm2"] = round(area * 100.0, 2)
    elif kind == "point":
        out["point_mm"] = _pt(entity.Point)
    return out


def proxy(occ: Any, entity: Any) -> Any:
    try:
        return occ.CreateGeometryProxy(entity)
    except Exception:
        # late binding can't handle the [out] parameter; fall back to a typed wrapper
        return early_bound(occ).CreateGeometryProxy(unwrap(entity))


def _part_occurrence(find_occurrence, cd: Any, path: str) -> Any:
    occ = find_occurrence(cd, path)
    if occ.DefinitionDocumentType == K_ASSEMBLY:
        subs = ", ".join(o.Name for o in _items(occ.SubOccurrences))
        raise InventorError(
            f"'{path}' is a sub-assembly; joints attach to a part inside it. "
            f"Use a path like '{path}/<part>'. Parts in it: {subs}"
        )
    if occ.Suppressed:
        raise InventorError(f"'{path}' is suppressed.")
    return occ


def _to_part_space(app: Any, occ: Any, near_mm: list[float]) -> Any:
    if len(near_mm) != 3:
        raise InventorError("near_mm needs three numbers: [x, y, z] in assembly millimetres.")
    tg = app.TransientGeometry
    p = tg.CreatePoint(near_mm[0] / 10.0, near_mm[1] / 10.0, near_mm[2] / 10.0)
    m = occ.Transformation
    m.Invert()
    p.TransformBy(m)
    return p


def _locate(body: Any, object_type: int, p: Any, tol_cm: float) -> Any:
    try:
        return body.LocateUsingPoint(object_type, p, tol_cm)
    except Exception:
        return None  # nothing within tolerance


def _nearest_circle_of_face(app: Any, face: Any, p: Any) -> Any:
    """A cylinder/cone face has a handful of edges; pick the circular one nearest p."""
    best, best_d = None, None
    for e in _items(face.Edges):
        if _safe(lambda: e.GeometryType) not in (K_CIRCLE_CURVE, K_CIRCULAR_ARC_CURVE):
            continue
        c = e.Geometry.Center
        d = math.dist((c.X, c.Y, c.Z), (p.X, p.Y, p.Z))
        if best_d is None or d < best_d:
            best, best_d = e, d
    return best


MAX_HOLE_LOOPS = 40  # ~0.15 s each over COM; a goBILDA channel web has hundreds


def _nearest_hole_in_face(face: Any, p: Any, tol_cm: float) -> Any:
    """Circular edge of the hole nearest p among a flat face's inner loops (each hole
    through a plate is one loop). Checks one edge per loop, not every edge."""
    best, best_d = None, None
    for n, loop in enumerate(_items(face.EdgeLoops)):
        if n >= MAX_HOLE_LOOPS:
            break
        if _safe(lambda: loop.IsOuterEdgeLoop):
            continue
        e = _safe(lambda: loop.Edges.Item(1))
        if e is None or _safe(lambda: e.GeometryType) != K_CIRCLE_CURVE:
            continue
        g = e.Geometry
        c = g.Center
        d = math.dist((c.X, c.Y, c.Z), (p.X, p.Y, p.Z)) - g.Radius
        if d <= tol_cm and (best_d is None or d < best_d):
            best, best_d = e, d
    return best


def locate(
    app: Any,
    find_occurrence,
    cd: Any,
    occurrence: str,
    near_mm: list[float],
    pick: str = "circle",
    tolerance_mm: float = 5.0,
) -> tuple[Any, Any]:
    """Find geometry on a part occurrence near a point. Returns (part-space entity, occurrence).

    pick='circle': the circular edge nearest the point (a hole or shaft end); a hint
    on a cylindrical face resolves to that face's nearest end circle.
    pick='plane': the planar face nearest the point (joint origin at its center).
    pick='origin': the part's origin point (near_mm is ignored).
    """
    occ = _part_occurrence(find_occurrence, cd, occurrence)
    pdef = occ.Definition
    if pick == "origin":
        return pdef.WorkPoints.Item(1), occ
    if near_mm is None:
        raise InventorError(f"pick='{pick}' needs near_mm, an approximate point [x, y, z] in assembly mm.")
    p = _to_part_space(app, occ, near_mm)
    if pick not in ("circle", "plane"):
        raise InventorError(f"Unknown pick '{pick}'. Use circle, plane or origin.")
    tol = max(tolerance_mm, 0.01) / 10.0
    bodies = [b for b in _items(pdef.SurfaceBodies)]
    found = None
    # LocateUsingPoint returns *a* hit within the tolerance, not the nearest one, so
    # widen the search in steps; the first step that hits is the closest geometry.
    steps = [t for t in (0.02, 0.05, 0.1, 0.2, 0.5, 1.0, 2.0, 5.0) if t < tol] + [tol]
    flat_face = None  # nearest planar face seen, for the last-resort hole scan
    for step in steps:
        for body in bodies:
            if pick == "circle":
                e = _locate(body, K_EDGE_OBJECT, p, step)
                if e is not None and _kind_of(e) in ("circle", "arc"):
                    found = e
                else:
                    f = _locate(body, K_FACE_OBJECT, p, step)
                    fk = _kind_of(f) if f is not None else None
                    if fk in ("cylinder", "cone"):
                        found = _nearest_circle_of_face(app, f, p)
                    elif fk == "plane" and flat_face is None:
                        flat_face = f
            else:
                f = _locate(body, K_FACE_OBJECT, p, step)
                if f is not None and _kind_of(f) == "plane":
                    found = f
            if found is not None:
                break
        if found is not None:
            break
    if found is None and flat_face is not None:
        # Last resort: the point sits on a flat face with no edge in range; try the
        # holes cut into that face (slow on big plates, hence capped).
        found = _nearest_hole_in_face(flat_face, p, tol)
    if found is None:
        what = "circular edge or cylindrical face" if pick == "circle" else "planar face"
        raise InventorError(
            f"No {what} on '{occ.Name}' within {tolerance_mm} mm of {near_mm}. "
            "Move the point closer (use find_geometry or get_selection to get coordinates) "
            "or raise tolerance_mm."
        )
    return found, occ


def intent_for(cd: Any, geom: Any) -> Any:
    """GeometryIntent the way the Joint dialog makes it: circles by their center,
    planar faces by their center, points as-is."""
    kind = _kind_of(geom)
    if kind in ("circle", "arc", "point"):
        return cd.CreateGeometryIntent(geom)
    if kind == "plane":
        return cd.CreateGeometryIntent(geom, K_PLANAR_FACE_CENTER_INTENT)
    raise InventorError(
        f"Can't put a joint origin on a {kind}. Pick a circular edge, a planar face or a work point."
    )


def selection_pair(doc: Any) -> list[Any]:
    sel = [s for s in _items(doc.SelectSet)]
    if len(sel) != 2:
        raise InventorError(
            f"Selection mode needs exactly 2 selected items in Inventor (an edge, face or "
            f"work point on each part); {len(sel)} selected. The first pick moves onto the second."
        )
    out = []
    for s in sel:
        if _kind_of(s) == "cylinder":
            # The Joint dialog snaps a cylinder pick to an end circle; take the first one.
            circle = next(
                (e for e in _items(s.Edges) if _safe(lambda: e.GeometryType) in (K_CIRCLE_CURVE, K_CIRCULAR_ARC_CURVE)),
                None,
            )
            if circle is None:
                raise InventorError("Selected cylindrical face has no circular edge; select the edge instead.")
            s = circle
        out.append(s)
    return out


def _set(defn: Any, prop: str, value: Any, skipped: list) -> bool:
    try:
        setattr(defn, prop, value)
        return True
    except Exception:
        skipped.append(prop)
        return False


def create_joint(
    app: Any,
    doc: Any,
    find_occurrence,
    kind: str,
    occurrence_one: Optional[str] = None,
    near_one_mm: Optional[list[float]] = None,
    pick_one: str = "circle",
    occurrence_two: Optional[str] = None,
    near_two_mm: Optional[list[float]] = None,
    pick_two: str = "circle",
    tolerance_mm: float = 5.0,
    flip: bool = False,
    flip_alignment: bool = False,
    gap_mm: Optional[float] = None,
    angle_deg: Optional[float] = None,
    angle_limits_deg: Optional[list[float]] = None,
    linear_limits_mm: Optional[list[float]] = None,
    name: Optional[str] = None,
) -> dict[str, Any]:
    if kind not in JOINT_TYPES:
        raise InventorError(f"Unknown joint kind '{kind}'. Use one of: {', '.join(JOINT_TYPES)}.")
    cd = doc.ComponentDefinition

    if occurrence_one is None and occurrence_two is None:
        geom_one, geom_two = selection_pair(doc)
        source = "selection"
    elif occurrence_one and occurrence_two:
        e1, o1 = locate(app, find_occurrence, cd, occurrence_one, near_one_mm, pick_one, tolerance_mm)
        e2, o2 = locate(app, find_occurrence, cd, occurrence_two, near_two_mm, pick_two, tolerance_mm)
        geom_one, geom_two = proxy(o1, e1), proxy(o2, e2)
        source = "hints"
    else:
        raise InventorError(
            "Give both occurrence_one and occurrence_two (hint mode), or neither (uses the "
            "2 items selected in Inventor)."
        )

    one_occ = _safe(lambda: geom_one.ContainingOccurrence.Name)
    two_occ = _safe(lambda: geom_two.ContainingOccurrence.Name)
    if one_occ is not None and one_occ == two_occ:
        raise InventorError(f"Both picks are on '{one_occ}'; a joint needs two different components.")

    defn = cd.Joints.CreateAssemblyJointDefinition(
        JOINT_TYPES[kind], intent_for(cd, geom_one), intent_for(cd, geom_two)
    )
    applied: dict[str, Any] = {}
    skipped: list[str] = []
    if flip and _set(defn, "FlipOriginDirection", True, skipped):
        applied["flip"] = True
    if flip_alignment and _set(defn, "FlipAlignmentDirection", True, skipped):
        applied["flip_alignment"] = True
    if angle_limits_deg:
        if len(angle_limits_deg) != 2:
            raise InventorError("angle_limits_deg needs [start, end] in degrees.")
        if (
            _set(defn, "HasAngularPositionLimits", True, skipped)
            and _set(defn, "AngularPositionStartLimit", math.radians(angle_limits_deg[0]), skipped)
            and _set(defn, "AngularPositionEndLimit", math.radians(angle_limits_deg[1]), skipped)
        ):
            applied["angle_limits_deg"] = list(angle_limits_deg)
    if linear_limits_mm:
        if len(linear_limits_mm) != 2:
            raise InventorError("linear_limits_mm needs [start, end] in mm.")
        if (
            _set(defn, "HasLinearPositionStartLimit", True, skipped)
            and _set(defn, "LinearPositionStartLimit", linear_limits_mm[0] / 10.0, skipped)
            and _set(defn, "HasLinearPositionEndLimit", True, skipped)
            and _set(defn, "LinearPositionEndLimit", linear_limits_mm[1] / 10.0, skipped)
        ):
            applied["linear_limits_mm"] = list(linear_limits_mm)

    joint = cd.Joints.Add(defn)
    if name:
        joint.Name = name
    # Position values are parameters once the joint exists.
    jd = joint.Definition
    if gap_mm is not None:
        try:
            jd.Gap.Expression = f"{gap_mm} mm"
            applied["gap_mm"] = gap_mm
        except Exception:
            skipped.append("gap_mm")
    if angle_deg is not None:
        try:
            jd.AngularPosition.Expression = f"{angle_deg} deg"
            applied["angle_deg"] = angle_deg
        except Exception:
            skipped.append("angle_deg (this joint type has no rotation)")
    doc.Update()

    out = {
        "joint": joint.Name,
        "kind": kind,
        "from": source,
        "moved": one_occ,
        "onto": two_occ,
        "health_status": _safe(lambda: joint.HealthStatus),
        "origin_one": describe(geom_one),
        "origin_two": describe(geom_two),
    }
    if applied:
        out["applied"] = applied
    if skipped:
        out["not_applied"] = skipped
    return out

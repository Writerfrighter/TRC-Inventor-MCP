"""Export an assembly for Blender (one .glb plus a rigged .blend) or AdvantageScope (a robot
asset folder), with moving mechanisms kept separate and parts nobody can see left out.

Each distinct part's mesh is read once and placed many times. A part is dropped only when the
rest of its own mechanism hides it from every side, so moving a mechanism never uncovers a gap.

Units: Inventor's API is in cm. Everything written is in metres, in glTF's axes (Y up), with the
robot facing +Z and its left at +X. "Robot frame" below is WPILib's: X forward, Y left, Z up.
"""

from __future__ import annotations

import json
import math
import os
import re
import struct
import subprocess
import winreg
from pathlib import Path
from typing import Any, Optional

import numpy as np

from .assembly_docs import default_out_dir, is_fastener, items, safe, slug
from .com_bridge import InventorError, early_bound

K_ASSEMBLY = 12291
K_FACE, K_SURFACE_BODY = 67119408, 67118896   # ObjectTypeEnum
COLOURED_IN_ASSEMBLY = (100609, 100615)   # AppearanceSourceTypeEnum: override, component occurrence
FACET_TOLERANCE_CM = 0.01   # 0.05 makes motors look faceted, and saves only a sixth of the triangles
# shortcut: white means the colour is in Inventor's picture; one pale wood for all, until someone exports a dark one
PALE_WOOD = (0.62, 0.40, 0.21)
ALUMINUM = ("Aluminum - Flat", "Metal: Aluminum", (0.9911, 0.9911, 1.0, 1.0))
STEEL = ("Semi-Polished", "Metal: Steel", (0.5149, 0.5029, 0.491, 1.0))
PRINTED = "PETG print"
METAL = re.compile(r"metal|alumin|steel|brass|copper|bronze|titanium|zinc|iron", re.I)
ONLY_A_COLOUR = {"Metal 1400F Hot", "Copper - Satin"}   # the team puts these on aluminum parts to tell them apart
JOINT_KINDS = {102402: "rotational", 102403: "slider", 102404: "rotational"}   # cylindrical: export the turn
Y_UP = np.array([[0, 1, 0], [0, 0, 1], [1, 0, 0]], float)   # robot frame -> glTF
GENERATOR = "inventor-mcp"
SMOOTH_TRIANGLES = 1_000_000   # AdvantageScope draws every copy of a part in full


# ---------------------------------------------------------------------------
# reading the assembly (read-only)
# ---------------------------------------------------------------------------
def _matrix(occ: Any) -> np.ndarray:
    return np.array(occ.Transformation.GetMatrixData([0.0] * 16)).reshape(4, 4)


def _look(appearance: Any, style: Any, made_of: str = "") -> tuple[str, str, tuple[float, ...]]:
    """(name, category, rgba) to export for an Inventor appearance on a part made of this. The colour is linear, 0-1, as glTF wants it."""
    srgb = np.array(style.GetDiffuseColor(0, 0, 0)) / 255.0
    linear = np.where(srgb <= 0.04045, srgb / 12.92, ((srgb + 0.055) / 1.055) ** 2.4)
    return _as_made(appearance.DisplayName, safe(lambda: appearance.CategoryName, ""),
                    (*(round(float(c), 4) for c in linear), round(float(safe(lambda: style.Opacity, 1.0)), 3)), made_of)


def _made_of(doc: Any) -> str:
    """The part's physical material, e.g. 'Metal: Aluminum 6061'."""
    return safe(lambda: f"{doc.ActiveMaterial.CategoryName}: {doc.ActiveMaterial.DisplayName}", "")


def _as_made(name: str, category: str, rgba: tuple[float, ...], made_of: str) -> tuple[str, str, tuple[float, ...]]:
    """What the part really looks like: the team's CAD colours don't always say."""
    metal = METAL.search(made_of)
    bare = ALUMINUM if "alumin" in made_of.lower() else STEEL if "steel" in made_of.lower() else None
    if name in ONLY_A_COLOUR:
        return ALUMINUM
    if name.startswith("Smooth - "):
        if metal:
            return name.replace("Smooth", "Airbrushed"), "Paint", rgba
        if re.search(r"\bPET|Generic|^$", made_of):
            return name.replace("Smooth", "PETG"), PRINTED, rgba
        return name, category, rgba   # vendors' ABS and acetal is moulded
    if bare and (name == "Default" or re.fullmatch(r"[\d,]+", name)) and max(rgba[:3]) - min(rgba[:3]) < 0.1 and min(rgba[:3]) > 0.2:
        return bare   # nobody picked an appearance
    if "wood" in f"{category} {name}".lower() and min(rgba[:3]) > 0.95:
        return name, category, (*PALE_WOOD, rgba[3])
    return name, category, rgba


def _finish(name: str, category: str, rgba: tuple[float, ...]) -> tuple[float, float]:
    """(metallic, roughness) that suits an Inventor appearance."""
    text = f"{category} {name}".lower()
    if rgba[3] <= 0.95:
        return 0.0, 0.05
    if "anodi" in text and max(rgba[:3]) < 0.05:   # a black metal reflects nothing; the dye's own surface does
        return 0.0, 0.4
    if re.search(METAL.pattern + "|anodi|chrome", text) and "paint" not in text:
        return 1.0, 0.15 if re.search(r"(?<!semi-)polished|chrome", text) else 0.3 if re.search(r"semi-polished|satin", text) else 0.45
    return 0.0, 0.9 if re.search(r"rubber|foam|fabric|tread", text) else 0.6 if "wood" in text else 0.5 if "airbrushed" in text else 0.3 if re.search("smooth|petg", text) else 0.4


def _facets(thing: Any) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Vertices (cm), normals and triangles of a body or face."""
    _, _, verts, normals, index = early_bound(thing).CalculateFacets(FACET_TOLERANCE_CM)
    return (np.array(verts, np.float32).reshape(-1, 3), np.array(normals, np.float32).reshape(-1, 3),
            np.array(index, np.uint32).reshape(-1, 3) - 1)


def _triangle_keys(verts: np.ndarray, tris: np.ndarray) -> list[tuple]:
    return [tuple(sorted(map(tuple, t))) for t in np.round(verts[tris].astype(float), 4).tolist()]


def _part_mesh(definition: Any) -> list[tuple]:
    """[(vertices m, normals, triangles, look)], one per body and material, in the part's own axes."""
    # Faces coloured on their own. A face's triangles are the same ones its body's mesh has, so they're found by corners.
    painted: dict[tuple, tuple] = {}
    doc = definition.Document
    made_of = _made_of(doc)
    known: dict[str, tuple] = {}   # vendor parts have thousands of coloured faces in a few colours

    def face_look(face):
        appearance = early_bound(early_bound(face).Appearance)   # late binding looks every face's type up again: 3x slower
        name = appearance.DisplayName
        if name not in known:
            known[name] = _look(appearance, face.GetRenderStyle()[0], made_of)
        return known[name]

    changed = safe(lambda: [(early_bound(o).Type, o) for o in items(definition.AppearanceOverridesObjects)], [])
    for kind, thing in sorted(changed, key=lambda c: c[0] == K_FACE):   # a face's own colour wins over its feature's
        for face in [] if kind == K_SURFACE_BODY else [thing] if kind == K_FACE else safe(lambda: list(items(thing.Faces)), []):
            painted.update(safe(lambda: dict.fromkeys(_triangle_keys(*_facets(face)[::2]), face_look(face)), {}))
    out = []
    for body in items(definition.SurfaceBodies):
        if not safe(lambda: body.Visible, True):
            continue
        verts, normals, tris = _facets(body)
        if not len(tris):
            continue
        base = safe(lambda: _look(body.Appearance, body.GetRenderStyle()[0], made_of)) or _look(doc.ActiveAppearance, doc.ActiveRenderStyle, made_of)
        looks = [painted.get(k, base) for k in _triangle_keys(verts, tris)] if painted else [base]
        for look in dict.fromkeys(looks):
            mine = tris[[k == look for k in looks]] if len(set(looks)) > 1 else tris
            used, index = np.unique(mine, return_inverse=True)
            out.append((verts[used] / 100, normals[used], index.reshape(-1, 3).astype(np.uint32), look))
    return out


def read_parts(asm_doc: Any) -> tuple[list[dict[str, Any]], dict[str, list[tuple]], list[str]]:
    """Every visible part at any depth: (parts, meshes by part file, what couldn't be read).
    A part's path is the tuple of occurrence names leading to it; its matrix is in assembly cm."""
    parts, meshes, unread = [], {}, []

    def walk(occurrences, path):
        for occ in items(occurrences):
            here = path + (occ.Name,)
            try:
                if occ.Suppressed or not occ.Visible:
                    continue
                if occ.DefinitionDocumentType == K_ASSEMBLY:
                    walk(occ.SubOccurrences, here)
                    continue
                definition = occ.Definition
                key = definition.Document.FullDocumentName   # includes the model state
                if key not in meshes:
                    meshes[key] = _part_mesh(definition)
                look = _look(occ.Appearance, occ.GetRenderStyle()[0], _made_of(definition.Document)) if occ.AppearanceSourceType in COLOURED_IN_ASSEMBLY else None
                parts.append({"path": here, "mesh": key, "matrix": _matrix(occ), "look": look})
            except Exception as exc:
                unread.append(f"{'/'.join(here)}: {exc}")

    walk(asm_doc.ComponentDefinition.Occurrences, ())
    return parts, meshes, unread


def view_axes(app: Any, asm_def: Any) -> np.ndarray:
    """Rows: the assembly's forward, left and up, from its own Front and Top views."""
    cam = app.TransientObjects.CreateCamera()
    cam.SceneObject = asm_def
    rows = []
    for view in (10764, 10754):   # kFrontViewOrientation, kTopViewOrientation
        cam.ViewOrientationType = view
        eye, target = cam.Eye, cam.Target
        rows.append(np.array([eye.X - target.X, eye.Y - target.Y, eye.Z - target.Z]))
    front, up = (r / np.linalg.norm(r) for r in rows)
    return np.array([front, np.cross(up, front), up])


# ---------------------------------------------------------------------------
# mechanisms
# ---------------------------------------------------------------------------
def _vec(v: Any) -> np.ndarray:
    return np.array([v.X, v.Y, v.Z], float)


def _freedom(occ: Any) -> Optional[tuple[str, np.ndarray, Optional[np.ndarray]]]:
    """(kind, direction, a point on the axis or None) if the constraints leave one clear motion."""
    got = safe(lambda: early_bound(occ).GetDegreesOfFreedom())
    if got is None:
        return None
    slides, slide_dirs, turns, turn_dirs, center = got
    if turns == 1:
        axis = _vec(turn_dirs.Item(1))
        # Inventor's centre is on the hinge line only if nothing can slide sideways
        on_axis = slides == 0 or (slides == 1 and abs(axis @ _vec(slide_dirs.Item(1))) > 0.999)
        return "rotational", axis, _vec(center) if on_axis else None
    if turns == 0 and slides == 1:
        return "slider", _vec(slide_dirs.Item(1)), _vec(center)
    return None


def _work_axes(definition: Any) -> list[tuple[str, np.ndarray, np.ndarray]]:
    """The axes someone drew (not the origin ones): (name, point, direction)."""
    return [(a.Name, _vec(a.Line.RootPoint), _vec(a.Line.Direction)) for a in items(definition.WorkAxes)
            if not safe(lambda: a.IsCoordinateSystemElement, False)]


def suggest_mechanisms(asm_doc: Any, max_depth: int = 3) -> list[dict[str, Any]]:
    """What probably moves: subassemblies left with one motion, or with a work axis drawn in them, and
    parts on a rotational or slider joint. Screws and bearings are often on such joints too, so it's a list to pick from."""
    out: dict[str, dict[str, Any]] = {}

    def look(definition, path, depth):
        occs = {o.Name: o for o in items(definition.Occurrences) if not o.Suppressed}
        for name, occ in occs.items():
            if occ.DefinitionDocumentType != K_ASSEMBLY:
                continue
            here = "/".join(path + (name,))
            motion, axes = _freedom(occ), safe(lambda: _work_axes(occ.Definition), [])
            if motion or axes:
                out[here] = {"part": here, "kind": motion[0] if motion else None, "work_axes": [a[0] for a in axes]}
            if depth < max_depth:
                look(occ.Definition, path + (name,), depth + 1)
        for joint in items(definition.Joints):
            kind = JOINT_KINDS.get(safe(lambda: joint.Definition.JointType))
            occ = occs.get(safe(lambda: joint.OccurrenceOne.Name))
            if kind and occ is not None and not joint.Suppressed and not is_fastener(occ):
                here = "/".join(path + (occ.Name,))
                out.setdefault(here, {"part": here, "kind": kind, "work_axes": []})["joint"] = joint.Name

    look(asm_doc.ComponentDefinition, (), 1)
    return list(out.values())


def _bounds(parts: list[dict], meshes: dict) -> tuple[np.ndarray, np.ndarray]:
    """Bounding box of these parts, assembly cm."""
    lo, hi = np.full(3, np.inf), np.full(3, -np.inf)
    for p in parts:
        for verts, *_ in meshes[p["mesh"]]:
            world = verts @ (p["matrix"][:3, :3].T * 100) + p["matrix"][:3, 3]
            lo, hi = np.minimum(lo, world.min(0)), np.maximum(hi, world.max(0))
    return lo, hi


def _pivot(asm_def: Any, chain: list[Any], spec: dict[str, Any], own_parts: list[dict], meshes: dict):
    """(kind, point cm, unit direction, where it came from) of a mechanism's motion, in assembly space.
    chain: the occurrences from the top level down to the mechanism's first part."""
    name, kind, wanted = spec["name"], spec.get("kind"), spec.get("axis")
    point = None if spec.get("point_mm") is None else np.array(spec["point_mm"], float) / 10
    letters = {"x": [1, 0, 0], "y": [0, 1, 0], "z": [0, 0, 1]}
    if isinstance(wanted, (list, tuple)) or str(wanted).lower() in letters:
        direction = np.array(letters.get(str(wanted).lower(), wanted), float)
        if direction.shape != (3,) or not np.linalg.norm(direction):
            raise InventorError(f"Mechanism '{name}': axis needs three numbers that aren't all zero.")
        if point is None:
            point, source = sum(_bounds(own_parts, meshes)) / 2, "middle of its parts"
        else:
            source = "point_mm"
        return kind or "rotational", point, direction / np.linalg.norm(direction), source

    # The mechanism's own occurrence, then the assemblies around it; matrices take each one's axes to the top
    levels = [(occ.Definition, _matrix(occ)) for occ in reversed(chain)] + [(asm_def, np.eye(4))]
    motion = None
    parent = levels[1][0]
    native = safe(lambda: parent.Occurrences.ItemByName(chain[-1].Name))
    if native is not None and (found := _freedom(native)):
        m = levels[1][1]
        # In an adaptive subassembly Inventor gives the point in its axes but the direction in those of the assembly around it
        turn = levels[2][1] if len(chain) > 1 and safe(lambda: chain[-2].Adaptive, False) else m
        motion = (found[0], turn[:3, :3] @ found[1], None if found[2] is None else m[:3, :3] @ found[2] + m[:3, 3])
    drawn = [(n, m[:3, :3] @ p + m[:3, 3], m[:3, :3] @ d, i) for i, (definition, m) in enumerate(levels)
             for n, p, d in safe(lambda: _work_axes(definition), [])]
    if wanted:
        drawn = [a for a in drawn if a[0].lower() == str(wanted).lower()]
        if not drawn:
            raise InventorError(f"Mechanism '{name}': no work axis named '{wanted}' in it or the assemblies around it.")
        drawn = [a for a in drawn if a[3] == drawn[0][3]]   # the closest assembly's
    else:   # unasked, trust only an axis drawn in the mechanism itself that fits what the constraints allow
        drawn = [a for a in drawn if a[3] == 0 and (motion is None or abs(a[2] @ motion[1]) > 0.999)]
    if len(drawn) == 1:
        n, p, d, _ = drawn[0]
        return kind or (motion[0] if motion else "rotational"), p, d, f"work axis '{n}'"
    if motion and (motion[2] is not None or point is not None) and kind in (None, motion[0]):
        return motion[0], point if point is not None else motion[2], motion[1], "constraints"
    raise InventorError(
        f"Mechanism '{name}': can't tell where it pivots"
        + (f" (work axes that fit: {', '.join(a[0] for a in drawn)})" if drawn else "")
        + ". Give 'axis' (a work axis's name, 'x', 'y', 'z' or a direction) and, for a direction, 'point_mm' on the axis.")


def resolve_mechanisms(asm_doc: Any, find_occurrence, specs: list[dict[str, Any]], parts: list[dict], meshes: dict) -> list[dict]:
    """Check the mechanisms asked for, give each part its mechanism ('group', -1 for the frame) and find the pivots."""
    asm_def = asm_doc.ComponentDefinition
    mechanisms, owners = [], {}
    for i, spec in enumerate(specs):
        name = str(spec.get("name") or "").strip()
        if not name or not spec.get("parts"):
            raise InventorError("Each mechanism needs a 'name' and 'parts' (occurrence paths).")
        if name.lower() in (m["name"].lower() for m in mechanisms):
            raise InventorError(f"Two mechanisms are named '{name}'.")
        if spec.get("kind") not in (None, "rotational", "slider"):
            raise InventorError(f"Mechanism '{name}': kind is 'rotational' or 'slider'.")
        limits = spec.get("limits")
        if limits is not None and (len(limits) != 2 or not limits[0] <= 0 <= limits[1]):
            raise InventorError(f"Mechanism '{name}': limits are [min, max] from where it is now, so min <= 0 <= max.")
        chains = []
        for ref in spec["parts"]:
            chain, occ = [], find_occurrence(asm_def, ref)
            while occ is not None:
                chain.insert(0, occ)
                occ = safe(lambda: occ.ParentOccurrence)
            path = tuple(o.Name for o in chain)
            if path in owners:
                raise InventorError(f"'{ref}' is in two mechanisms.")
            owners[path] = i
            chains.append(chain)
        mechanisms.append({"name": name, "spec": {**spec, "name": name}, "chain": chains[0], "limits": limits,
                           "path": tuple(o.Name for o in chains[0])})

    def owner(path):
        """The mechanism of the closest named assembly around a path."""
        return next((owners[path[:n]] for n in range(len(path), 0, -1) if path[:n] in owners), -1)

    for p in parts:
        p["group"] = owner(p["path"])
    names = {m["name"].lower(): i for i, m in enumerate(mechanisms)}
    for i, m in enumerate(mechanisms):
        given = m["spec"].get("parent")
        if given and given.lower() not in names:
            raise InventorError(f"Mechanism '{m['name']}': no mechanism named '{given}' to be its parent.")
        m["parent"] = names[given.lower()] if given else owner(m["path"][:-1])
        own = [p for p in parts if p["group"] == i]
        if not own:
            raise InventorError(f"Mechanism '{m['name']}' has no visible parts of its own.")
        m["kind"], m["point"], m["axis"], m["pivot_from"] = _pivot(asm_def, m["chain"], m["spec"], own, meshes)
    for i, m in enumerate(mechanisms):
        seen, up = {i}, m["parent"]
        while up != -1:
            if up in seen:
                raise InventorError(f"Mechanism '{m['name']}' ends up inside itself; check the parents.")
            seen.add(up)
            up = mechanisms[up]["parent"]
    return mechanisms


# ---------------------------------------------------------------------------
# parts nobody can see
# ---------------------------------------------------------------------------
def _surface_points(verts: np.ndarray, tris: np.ndarray, step: float) -> np.ndarray:
    """Points over every triangle, no further apart than step."""
    p = verts[tris].astype(np.float64)
    edge = np.linalg.norm(np.roll(p, -1, 1) - p, axis=2)
    turn = (edge.argmax(1)[:, None] + np.arange(3)) % 3   # longest edge first, so slivers need few rows
    a, b, c = np.take_along_axis(p, turn[..., None], 1).transpose(1, 0, 2)
    base = edge.max(1)
    height = np.linalg.norm(np.cross(b - a, c - a), axis=1) / np.maximum(base, 1e-12)

    def spread(counts):
        source = np.repeat(np.arange(len(counts)), counts)
        return source, (np.arange(len(source)) - np.repeat(np.cumsum(counts) - counts, counts) + 0.5) / counts[source]

    tri, t = spread(np.maximum(np.ceil(height / step), 1).astype(np.int64))
    row, s = spread(np.maximum(np.ceil(base[tri] * (1 - t) / step), 1).astype(np.int64))
    tri, t = tri[row], t[row][:, None]
    return ((1 - t) * (a[tri] + s[:, None] * (b - a)[tri]) + t * c[tri]).astype(np.float32)


def visible_parts(parts: list[dict], meshes: dict, directions: int = 24, max_points: float = 6e6) -> np.ndarray:
    """Which of these parts can be seen from outside, True or False each. Clear parts hide nothing."""
    if not parts:
        return np.zeros(0, bool)
    lo, hi = (b / 100 for b in _bounds(parts, meshes))
    area = 0.0
    for p in parts:
        for v, _, t, _ in meshes[p["mesh"]]:
            a, b, c = v[t].transpose(1, 0, 2)
            area += np.linalg.norm(np.cross(b - a, c - a), axis=1).sum() / 2
    pixel = max(float(np.linalg.norm(hi - lo)) / 800, math.sqrt(2 * area / max_points), 0.0005)
    sampled = {k: [_surface_points(v, t, 0.7 * pixel) for v, _, t, _ in meshes[k]] for k in {p["mesh"] for p in parts}}
    points, owner, solid = [], [], []
    for i, p in enumerate(parts):
        for pts, (*_, look) in zip(sampled[p["mesh"]], meshes[p["mesh"]]):
            points.append(pts @ p["matrix"][:3, :3].T.astype(np.float32) + (p["matrix"][:3, 3] / 100 - lo).astype(np.float32))
            owner.append(np.full(len(pts), i, np.int32))
            solid.append(np.full(len(pts), (p["look"] or look)[2][3] > 0.95))
    points, owner, solid = np.concatenate(points), np.concatenate(owner), np.concatenate(solid)
    seen = np.zeros(len(parts), bool)
    k = np.arange(directions) + 0.5   # evenly spread over half a sphere; each is looked along both ways
    z, turn = k / directions, k * math.pi * (3 - math.sqrt(5))
    flat = np.sqrt(1 - z * z)
    for d in np.vstack([np.eye(3), np.c_[flat * np.cos(turn), flat * np.sin(turn), z]]):
        u = np.cross(d, np.eye(3)[np.abs(d).argmin()])
        u /= np.linalg.norm(u)
        x, y, depth = (points @ np.c_[u, np.cross(d, u), d].astype(np.float32)).T
        col, row = (((v - v.min()) / pixel).astype(np.int64) for v in (x, y))
        cell = row * (col.max() + 1) + col
        for dist in (depth, -depth):
            nearest = np.full(cell.max() + 1, np.inf, np.float32)
            np.minimum.at(nearest, cell[solid], dist[solid])
            seen[owner[dist <= nearest[cell]]] = True
    return seen


def simplify(mesh: list[tuple], cell: float) -> list[tuple]:
    """The same surfaces with every corner in a cell-sized cube (metres) merged, so detail smaller than that goes."""
    out = []
    for verts, normals, tris, look in mesh:
        _, where = np.unique(np.floor(verts / cell).astype(np.int64), axis=0, return_inverse=True)
        where = where.ravel()
        middle = np.stack([np.bincount(where, verts[:, i]) for i in range(3)], 1) / np.bincount(where)[:, None]
        # Corners facing different ways share the place but keep their own normals, so edges stay sharp
        _, first, corner = np.unique(np.c_[where, np.round(normals * 1.5).astype(np.int64)], axis=0, return_index=True, return_inverse=True)
        t, spot = corner.ravel()[tris], where[tris]
        t = t[(spot[:, 0] != spot[:, 1]) & (spot[:, 1] != spot[:, 2]) & (spot[:, 2] != spot[:, 0])]
        if len(t):
            t = np.unique(np.take_along_axis(t, (t.argmin(1)[:, None] + np.arange(3)) % 3, 1), axis=0)
            used, index = np.unique(t, return_inverse=True)
            out.append((middle[where[first[used]]].astype(np.float32), normals[first[used]], index.reshape(-1, 3).astype(np.uint32), look))
    return out


# ---------------------------------------------------------------------------
# files
# ---------------------------------------------------------------------------
def write_glb(path: str, parts: list[dict], meshes: dict, place: np.ndarray, joints: Optional[list[dict]] = None) -> None:
    """parts at place @ their matrix. With joints: one node per mechanism with its origin on the pivot and
    the joint in its extras, its parts and child mechanisms under it, and subassemblies kept as nodes."""
    blob, views, accessors, materials, gltf_meshes = bytearray(), [], [], [], []
    nodes: list[dict] = []
    geometry: dict[str, list] = {}
    looks: dict[tuple, int] = {}
    shared: dict[tuple, int] = {}
    tree: dict[tuple, int] = {}
    roots: list[int] = []

    def accessor(array, target, component, kind, **extra):
        views.append({"buffer": 0, "byteOffset": len(blob), "byteLength": array.nbytes, "target": target})
        blob.extend(array.tobytes())
        accessors.append({"bufferView": len(views) - 1, "componentType": component, "type": kind,
                          "count": array.size if kind == "SCALAR" else len(array), **extra})
        return len(accessors) - 1

    def material(look):
        if look not in looks:
            name, category, rgba = look
            metallic, roughness = _finish(*look)
            looks[look] = len(materials)
            materials.append({"name": name, "doubleSided": True, "alphaMode": "BLEND" if rgba[3] <= 0.95 else "OPAQUE",
                              "pbrMetallicRoughness": {"baseColorFactor": list(rgba), "metallicFactor": metallic, "roughnessFactor": roughness},
                              "extras": {"category": category}})
        return looks[look]

    def mesh(key, override):
        if key not in geometry:
            geometry[key] = [
                {"attributes": {"POSITION": accessor(v.astype("<f4"), 34962, 5126, "VEC3", min=v.min(0).tolist(), max=v.max(0).tolist()),
                                "NORMAL": accessor(n.astype("<f4"), 34962, 5126, "VEC3")},
                 "indices": accessor(t.astype("<u4").ravel(), 34963, 5125, "SCALAR")} for v, n, t, _ in meshes[key]]
        if (key, override) not in shared:
            shared[key, override] = len(gltf_meshes)
            gltf_meshes.append({"name": os.path.splitext(os.path.basename(key))[0], "primitives": [
                {**g, "material": material(override or look)} for g, (*_, look) in zip(geometry[key], meshes[key])]})
        return shared[key, override]

    def add(node, parent):
        nodes.append(node)
        (roots if parent is None else nodes[parent].setdefault("children", [])).append(len(nodes) - 1)
        return len(nodes) - 1

    pivots = [j["pivot"] for j in joints or []]
    joint_nodes: dict[int, int] = {}

    def joint_node(i):
        if i == -1:
            return None
        if i not in joint_nodes:
            j = joints[i]
            origin = pivots[j["parent"]] if j["parent"] != -1 else np.zeros(3)
            joint_nodes[i] = add({"name": j["name"], "translation": (pivots[i] - origin).tolist(),
                                  "extras": {"joint": j["extras"]}}, joint_node(j["parent"]))
        return joint_nodes[i]

    for p in parts:
        if not meshes[p["mesh"]]:
            continue
        m = place @ p["matrix"]
        m[:3, :3] = place[:3, :3] @ p["matrix"][:3, :3] * 100   # vertices are already metres
        parent = None
        if joints is not None:
            parent = joint_node(p["group"])
            if p["group"] != -1:
                m[:3, 3] -= pivots[p["group"]]
            for depth in range(1, len(p["path"])):
                key = (p["group"], p["path"][:depth])
                if key not in tree:
                    tree[key] = add({"name": p["path"][depth - 1]}, parent)
                parent = tree[key]
        add({"name": p["path"][-1], "mesh": mesh(p["mesh"], p["look"]), "matrix": m.T.ravel().tolist()}, parent)
    doc = {"asset": {"version": "2.0", "generator": GENERATOR}, "scene": 0, "scenes": [{"nodes": roots}], "nodes": nodes,
           "meshes": gltf_meshes, "materials": materials, "accessors": accessors, "bufferViews": views,
           "buffers": [{"byteLength": len(blob)}]}
    text = json.dumps(doc).encode()
    text += b" " * (-len(text) % 4)
    tmp = path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(struct.pack("<III", 0x46546C67, 2, 28 + len(text) + len(blob)))
        f.write(struct.pack("<II", len(text), 0x4E4F534A) + text)
        f.write(struct.pack("<II", len(blob), 0x004E4942) + blob)
    os.replace(tmp, path)


def find_blender() -> Optional[Path]:
    """The newest installed blender.exe. (The version folder beside it, 5.2\\, names the version.)"""
    roots = list(Path(os.environ["ProgramFiles"], "Blender Foundation").glob("Blender *"))
    for hive in (winreg.HKEY_LOCAL_MACHINE, winreg.HKEY_CURRENT_USER):
        try:
            key = winreg.OpenKey(hive, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", 0,
                                 winreg.KEY_READ | winreg.KEY_WOW64_64KEY)
        except OSError:
            continue
        with key:
            for i in range(winreg.QueryInfoKey(key)[0]):
                try:
                    with winreg.OpenKey(key, winreg.EnumKey(key, i)) as entry:
                        if winreg.QueryValueEx(entry, "DisplayName")[0].lower().startswith("blender"):
                            roots.append(Path(winreg.QueryValueEx(entry, "InstallLocation")[0]))
                except OSError:
                    pass
    found = []
    for root in roots:
        versions = [tuple(map(int, d.name.split("."))) for d in root.glob("*.*") if re.fullmatch(r"\d+\.\d+", d.name)]
        if versions and (root / "blender.exe").is_file():
            found.append((max(versions), root / "blender.exe"))
    return max(found)[1] if found else None


def make_blend(blender: Path, glb: str, blend: str) -> None:
    done = subprocess.run(
        [str(blender), "--background", "--factory-startup", "--python-exit-code", "1",   # must come before --python
         "--python", os.path.join(os.path.dirname(__file__), "blender_rig.py"), "--", glb, blend],
        stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=600,
        creationflags=subprocess.CREATE_NO_WINDOW)
    if done.returncode or not os.path.exists(blend):
        raise RuntimeError((done.stderr or done.stdout).strip()[-600:] or f"Blender exited with {done.returncode}")


def advantagescope_assets() -> Path:
    """AdvantageScope's assets folder: the one picked in its App menu, or the default."""
    root = Path(os.environ["APPDATA"], "AdvantageScope")
    if not root.is_dir():
        raise InventorError("AdvantageScope hasn't been opened on this PC yet. Open it once, then export again.")
    prefs = safe(lambda: json.loads((root / "prefs.json").read_text("utf-8")), {})
    return Path(prefs.get("userAssetsFolder") or root / "userAssets")


def _mm(metres: np.ndarray) -> list[float]:
    return [round(float(v) * 1000, 2) for v in metres]


def export(app: Any, asm_doc: Any, find_occurrence, target: str, mechanisms: list[dict[str, Any]], name: Optional[str] = None,
           ftc: bool = True, remove_hidden: bool = True, origin_mm: Optional[list[float]] = None,
           overwrite: bool = False) -> dict[str, Any]:
    name = (name or re.sub(r"\.iam$", "", asm_doc.DisplayName, flags=re.I)).strip()
    # Where it goes, and what is in the way, before the slow part
    if target == "blender":
        folder = Path(default_out_dir(asm_doc))
        glb, blend = folder / f"{slug(name)}.glb", folder / f"{slug(name)}.blend"
        taken = [str(f) for f in (glb, blend) if f.exists()]
        if taken and not overwrite:
            raise InventorError(f"{' and '.join(taken)} already there. Anything done in that .blend would be lost: "
                                "give another name, or ask the user and pass overwrite=true.")
    else:
        folder = advantagescope_assets() / f"Robot_{slug(name)}"
        config_path = folder / "config.json"
        old = safe(lambda: json.loads(config_path.read_text("utf-8")), {})
        if folder.exists() and old.get("generator") != GENERATOR and not overwrite:
            raise InventorError(f"{folder} is there already and this tool didn't make it. Give another name, "
                                "or ask the user and pass overwrite=true.")

    parts, meshes, unread = read_parts(asm_doc)
    if not parts:
        raise InventorError("No visible parts to export.")
    joints = resolve_mechanisms(asm_doc, find_occurrence, mechanisms, parts, meshes)
    if target == "advantagescope" and all(p["group"] != -1 for p in parts):
        raise InventorError("Every part is in a mechanism. Leave out the ones that don't move: AdvantageScope needs a robot body.")

    axes = view_axes(app, asm_doc.ComponentDefinition)
    lo, hi = _bounds(parts, meshes)
    corners = np.array([[x, y, z] for x in (lo[0], hi[0]) for y in (lo[1], hi[1]) for z in (lo[2], hi[2])]) @ axes.T
    origin = (corners.min(0) + corners.max(0)) / 2
    if origin_mm is not None:
        origin = axes @ (np.array(origin_mm, float) / 10)
    else:
        origin[2] = corners[:, 2].min()   # the floor
    to_robot = np.eye(4)
    to_robot[:3, :3], to_robot[:3, 3] = axes / 100, -origin / 100
    place = np.eye(4)
    place[:3, :3] = Y_UP
    place = place @ to_robot

    total = len(parts)
    dropped: dict[str, int] = {}
    if remove_hidden:
        keep = []
        for g in range(-1, len(joints)):
            group = [p for p in parts if p["group"] == g]
            for p, seen in zip(group, visible_parts(group, meshes)):
                if seen:
                    keep.append(p)
                else:
                    kind = os.path.splitext(os.path.basename(p["mesh"]))[0]
                    dropped[kind] = dropped.get(kind, 0) + 1
        parts = keep

    report = []
    for j in joints:
        j["pivot"] = place[:3, :3] @ j["point"] + place[:3, 3]
        turn = j["kind"] == "rotational"
        j["extras"] = {"type": "revolute" if turn else "prismatic", "axis": (Y_UP @ axes @ j["axis"]).tolist()}
        if j["limits"] is not None:
            low, high = (math.radians(v) if turn else v / 1000 for v in j["limits"])
            j["extras"].update(min=low, max=high)
        report.append({"name": j["name"], "kind": j["kind"], "pivot_from": j["pivot_from"],
                       "parent": joints[j["parent"]]["name"] if j["parent"] != -1 else None,
                       "pivot_mm": [round(float(v) * 10, 2) for v in j["point"]],
                       "axis": [round(float(v), 4) for v in j["axis"]]})
    def count(using):
        return sum(len(t) for p in parts for _, _, t, _ in using[p["mesh"]])

    triangles, merged_mm, full = count(meshes), 0, meshes
    if target == "advantagescope":
        for step in (0.5, 1, 1.5, 2, 3):
            if triangles <= SMOOTH_TRIANGLES:
                break
            meshes = {p["mesh"]: simplify(full[p["mesh"]], step / 1000) or full[p["mesh"]] for p in parts}
            triangles, merged_mm = count(meshes), step
    result: dict[str, Any] = {"parts": len(parts), "hidden_parts_removed": total - len(parts), "triangles": triangles,
                              "mechanisms": report,
                              "front": f"The assembly's Front view is the robot's front, {_mm(axes[0] / 1000)} in assembly axes."}
    if merged_mm:
        result["simplified"] = f"Detail smaller than about {merged_mm} mm is merged, to keep AdvantageScope smooth ({count(full):,} triangles before)."
    if dropped:
        result["removed"] = dict(sorted(dropped.items(), key=lambda kv: -kv[1])[:25])
    if unread:
        result["not_read"] = unread[:20]

    if target == "blender":
        write_glb(str(glb), parts, meshes, place, joints)
        result["glb"] = str(glb)
        blender = find_blender()
        if blender is None:
            result["note"] = "Blender isn't installed here, so there's no .blend: import the .glb (its mechanisms are parented and pivot correctly, without limits)."
            return result
        try:
            make_blend(blender, str(glb), str(blend))
        except (RuntimeError, OSError, subprocess.SubprocessError) as exc:
            result["note"] = f"Blender couldn't build the rigged .blend, so import the .glb instead. {exc}"
            return result
        result["blend"] = str(blend)
        if joints:
            result["how_to_pose"] = "Select 'Robot rig', Ctrl+Tab for Pose Mode, click a bone, then R Y Y to turn it or G Y Y to slide it. Alt+R and Alt+G put it back."
        return result

    folder.mkdir(parents=True, exist_ok=True)
    for g in range(-1, len(joints)):
        write_glb(str(folder / ("model.glb" if g == -1 else f"model_{g}.glb")), [p for p in parts if p["group"] == g], meshes, place)
    upright = [{"axis": "x", "degrees": 90}, {"axis": "z", "degrees": 90}]   # its frame is Z up; glTF's is Y up
    components = []
    for g, j in enumerate(joints):
        pivot = Y_UP.T @ j["pivot"]
        components.append({"zeroedRotations": upright, "zeroedPosition": [round(float(-v), 6) for v in pivot]})
        report[g].update(component=g, robot_pivot_m=[round(float(v), 4) for v in pivot],
                         robot_axis=[round(float(v), 4) for v in axes @ j["axis"]])
    config = {"name": name, "isFTC": ftc, "disableSimplification": True, "rotations": upright, "position": [0, 0, 0],
              "cameras": old.get("cameras", []), "components": components, "generator": GENERATOR}
    config_path.write_text(json.dumps(config, indent=2), "utf-8")   # last: AdvantageScope reloads when it changes
    result["folder"] = str(folder)
    result["megabytes"] = round(sum(f.stat().st_size for f in folder.glob("*.glb")) / 1e6, 1)
    result["use_it"] = (f"In AdvantageScope's 3D Field, pick '{name}' as the robot ({'FTC' if ftc else 'FRC'} fields only). If it was already "
                        "showing, pick another robot and back to see the new one. To move the mechanisms, publish a Pose3d[] with one "
                        "robot-relative pose per component, in this order: translation robot_pivot_m and no rotation is how it's drawn in CAD; "
                        "turn about robot_axis, or add a slide along it. A child mechanism's pose has to include its parent's motion.")
    if triangles > 2_000_000:
        result["warning"] = "Over 2 million triangles; AdvantageScope draws every copy in full, so this may be slow."
    return result

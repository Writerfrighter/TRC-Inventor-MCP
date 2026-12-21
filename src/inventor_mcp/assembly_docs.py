"""Assembly documentation: part thumbnails, subassembly detection, exploded views
with LEGO-style guide lines, and "You need" parts panels.

Everything is drawn in a hidden scratch assembly that is closed without saving,
so the user's documents are never moved, re-coloured or marked as modified.

Units: Inventor's API is in cm; the public functions take and report mm.
"""

from __future__ import annotations

import math
import os
import re
from typing import Any, Iterable, Optional

K_PART = 12290
K_ASSEMBLY = 12291
VIEWS = {
    "iso_top_right": 10759, "iso_top_left": 10760, "iso_bottom_right": 10761,
    "iso_bottom_left": 10762, "front": 10764, "top": 10754, "right": 10755,
    "left": 10758, "back": 10756, "bottom": 10757, "home": 10753,
}
TRAIL_RGB = (225, 95, 10)
FASTENER_WORDS = re.compile(
    r"(screw|bolt|\bnut\b|washer|shcs|bhcs|fhcs|socket head|button head|countersunk|"
    r"flat head|cap screw|set screw|rivet|locknut|hex nut)", re.I)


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


def default_out_dir(asm_doc: Any) -> str:
    stem = os.path.splitext(os.path.basename(asm_doc.FullFileName or asm_doc.DisplayName))[0]
    root = os.path.join(os.path.expanduser("~"), "Documents", "InventorMCP", stem)
    os.makedirs(root, exist_ok=True)
    return root


def slug(text: str) -> str:
    return re.sub(r"[^A-Za-z0-9_.-]+", "_", text).strip("_")[:80] or "item"


def crop_whitespace(path: str, pad: int = 24, square: Optional[int] = None) -> None:
    """Trim the white border Inventor leaves round a render (optionally centre it in a square)."""
    try:
        from PIL import Image, ImageOps
    except ImportError:
        return
    im = Image.open(path).convert("RGB")
    box = ImageOps.invert(im).getbbox()
    if box:
        box = (max(0, box[0] - pad), max(0, box[1] - pad),
               min(im.width, box[2] + pad), min(im.height, box[3] + pad))
        im = im.crop(box)
    if square:
        im.thumbnail((square, square), Image.LANCZOS)
        canvas = Image.new("RGB", (square, square), "white")
        canvas.paste(im, ((square - im.width) // 2, (square - im.height) // 2))
        im = canvas
    im.save(path)


# ---------------------------------------------------------------------------
# scratch assembly: the only place anything is drawn
# ---------------------------------------------------------------------------
class Scratch:
    """Hidden throwaway assembly. Use as a context manager; it is always closed unsaved."""

    def __init__(self, app: Any):
        self.app = app
        self.doc = None
        self._triad = None

    def __enter__(self) -> "Scratch":
        app = self.app
        self.doc = app.Documents.Add(K_ASSEMBLY, app.FileManager.GetTemplateFile(K_ASSEMBLY), False)
        ov = self.doc.ObjectVisibility
        for name in ("AllWorkFeatures", "Sketches", "Sketches3D", "SketchDimensions",
                     "ConstructionSurfaces", "UCSTriads", "Annotations3D"):
            safe(lambda: setattr(ov, name, False))
        self._triad = safe(lambda: app.DisplayOptions.Show3DIndicator)
        safe(lambda: setattr(app.DisplayOptions, "Show3DIndicator", False))
        return self

    def __exit__(self, *exc) -> None:
        if self._triad is not None:
            safe(lambda: setattr(self.app.DisplayOptions, "Show3DIndicator", self._triad))
        if self.doc is not None:
            safe(lambda: self.doc.Close(True))
        self.doc = None

    @property
    def cdef(self) -> Any:
        return self.doc.ComponentDefinition

    def clear(self) -> None:
        for cg in list(items(self.cdef.ClientGraphicsCollection)):
            safe(cg.Delete)
        for occ in list(items(self.cdef.Occurrences)):
            safe(occ.Delete)

    def place(self, file: str, matrix: Any = None) -> Any:
        if matrix is None:
            matrix = self.app.TransientGeometry.CreateMatrix()
        return self.cdef.Occurrences.Add(file, matrix)

    def lines(self, segments: list[tuple[list[float], list[float]]], rgb=TRAIL_RGB, weight: float = 3.0) -> None:
        if not segments:
            return
        cg = self.cdef.ClientGraphicsCollection.Add("trails")
        node = cg.AddNode(1)
        sets = self.doc.GraphicsDataSetsCollection
        safe(lambda: sets.Item("trails").Delete())
        ds = sets.Add("trails")
        coords = ds.CreateCoordinateSet(1)
        flat: list[float] = []
        for a, b in segments:
            flat += list(a) + list(b)
        coords.PutCoordinates(flat)
        lg = node.AddLineGraphics()
        lg.CoordinateSet = coords
        safe(lambda: setattr(lg, "LineWeight", weight))
        colors = ds.CreateColorSet(2)
        colors.Add(1, *rgb)
        lg.ColorSet = colors

    def render(self, path: str, width: int = 1200, height: int = 900,
               orientation: str = "iso_top_right", crop: bool = True, square: Optional[int] = None) -> str:
        white = self.app.TransientObjects.CreateColor(255, 255, 255)
        cam = self.app.TransientObjects.CreateCamera()
        cam.SceneObject = self.cdef
        cam.ViewOrientationType = VIEWS.get(orientation, VIEWS["iso_top_right"])
        cam.Fit()
        cam.ApplyWithoutTransition()
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        cam.SaveAsBitmap(path, width, height, white, white)
        if crop:
            crop_whitespace(path, square=square)
        return path


# ---------------------------------------------------------------------------
# reading the assembly (read-only)
# ---------------------------------------------------------------------------
def top_occurrence(occ: Any) -> Any:
    while True:
        parent = safe(lambda: occ.ParentOccurrence)
        if parent is None:
            return occ
        occ = parent


def is_fastener(occ: Any) -> bool:
    doc = safe(lambda: occ.Definition.Document)
    if doc is None:
        return False
    if safe(lambda: bool(occ.Definition.IsContentMember), False):
        return True
    desc = safe(lambda: doc.PropertySets.Item("Design Tracking Properties").Item("Description").Value, "") or ""
    text = " ".join([os.path.basename(doc.FullFileName or ""), str(desc), occ.Name])
    return bool(FASTENER_WORDS.search(text))


def head_vector(app: Any, occ: Any) -> tuple[list[float], float]:
    """World direction from a fastener's tip to its head, and its length (cm).

    The head is the heavier end, so the centre of mass sits toward it. Nuts have no
    head; their axis is the thinnest direction."""
    cdef = occ.Definition
    rb = cdef.RangeBox
    mn, mx = rb.MinPoint, rb.MaxPoint
    ext = [mx.X - mn.X, mx.Y - mn.Y, mx.Z - mn.Z]
    mid = [(mn.X + mx.X) / 2, (mn.Y + mx.Y) / 2, (mn.Z + mx.Z) / 2]
    name = (os.path.basename(cdef.Document.FullFileName) + " " + occ.Name).lower()
    if "nut" in name and "screw" not in name:
        axis, sign = ext.index(min(ext)), 1
    else:
        axis = ext.index(max(ext))
        mp = cdef.MassProperties
        safe(lambda: setattr(mp, "CacheResultsOnCompute", False))  # don't mark the part as changed
        com = mp.CenterOfMass
        sign = 1 if [com.X, com.Y, com.Z][axis] > mid[axis] else -1
    v = [0.0, 0.0, 0.0]
    v[axis] = float(sign)
    wv = app.TransientGeometry.CreateVector(*v)
    wv.TransformBy(occ.Transformation)
    return [wv.X, wv.Y, wv.Z], max(ext)


def read_occurrences(app: Any, asm_doc: Any) -> dict[str, dict[str, Any]]:
    """Top-level, unsuppressed, resolvable occurrences: centre/extent (cm), file, fastener flag."""
    out: dict[str, dict[str, Any]] = {}
    for occ in items(asm_doc.ComponentDefinition.Occurrences):
        if safe(lambda: occ.Suppressed, False):
            continue
        file = safe(lambda: occ.Definition.Document.FullFileName)
        rb = safe(lambda: occ.RangeBox)
        if not file or rb is None:
            continue  # unresolved reference
        mn, mx = rb.MinPoint, rb.MaxPoint
        e = {
            "occ": occ, "file": file,
            "c": [(mn.X + mx.X) / 2, (mn.Y + mx.Y) / 2, (mn.Z + mx.Z) / 2],
            "ext": [mx.X - mn.X, mx.Y - mn.Y, mx.Z - mn.Z],
            "fastener": is_fastener(occ),
        }
        e["vol"] = e["ext"][0] * e["ext"][1] * e["ext"][2]
        if e["fastener"]:
            hv = safe(lambda: head_vector(app, occ))
            if hv:
                e["head"], e["len"] = hv
            else:
                e["fastener"] = False
        out[occ.Name] = e
    return out


def unresolved(asm_doc: Any) -> list[str]:
    bad = []
    for occ in items(asm_doc.ComponentDefinition.Occurrences):
        if safe(lambda: occ.Definition.Document.FullFileName) is None and not safe(lambda: occ.Suppressed, False):
            bad.append(occ.Name)
    return bad


def partners(asm_doc: Any) -> dict[str, dict[str, int]]:
    """Top-level occurrence -> {other top-level occurrence: number of constraints/joints between them}."""
    cdef = asm_doc.ComponentDefinition
    out: dict[str, dict[str, int]] = {}
    for coll in (safe(lambda: cdef.Constraints), safe(lambda: cdef.Joints)):
        if coll is None:
            continue
        for c in items(coll):
            a = safe(lambda: top_occurrence(c.OccurrenceOne).Name)
            b = safe(lambda: top_occurrence(c.OccurrenceTwo).Name)
            if not a or not b or a == b:
                continue
            out.setdefault(a, {})[b] = out.setdefault(a, {}).get(b, 0) + 1
            out.setdefault(b, {})[a] = out.setdefault(b, {}).get(a, 0) + 1
    return out


# ---------------------------------------------------------------------------
# BOM thumbnails
# ---------------------------------------------------------------------------
def _props(rdoc: Any) -> dict[str, Any]:
    dt = rdoc.PropertySets.Item("Design Tracking Properties")
    return {
        "part_number": safe(lambda: dt.Item("Part Number").Value, ""),
        "description": safe(lambda: dt.Item("Description").Value, ""),
        "vendor": safe(lambda: dt.Item("Vendor").Value, ""),
        "material": safe(lambda: dt.Item("Material").Value, ""),
        "file": rdoc.FullFileName,
    }


def bom_rows(asm_doc: Any) -> list[dict[str, Any]]:
    """Parts-only rows. Uses Inventor's Parts Only BOM view if it is already on; switching
    it on would mark the assembly as modified, so otherwise the rows are counted from the
    leaf occurrences (same result except for phantom/reference BOM overrides)."""
    bom = asm_doc.ComponentDefinition.BOM
    if safe(lambda: bool(bom.PartsOnlyViewEnabled), False):
        view = None
        for v in items(bom.BOMViews):
            if "part" in (safe(lambda: v.Name, "") or "").lower():
                view = v
        if view is not None:
            rows = []
            for row in items(view.BOMRows):
                r = {"item": safe(lambda: row.ItemNumber), "quantity": safe(lambda: row.ItemQuantity)}
                r.update(_props(row.ComponentDefinitions.Item(1).Document))
                rows.append(r)
            return rows
    counts: dict[str, list[Any]] = {}
    for occ in items(asm_doc.ComponentDefinition.Occurrences.AllLeafOccurrences):
        if safe(lambda: occ.Suppressed, False):
            continue
        rdoc = safe(lambda: occ.Definition.Document)
        if rdoc is None or rdoc.DocumentType != K_PART:
            continue
        entry = counts.setdefault(rdoc.FullFileName, [0, rdoc])
        entry[0] += 1
    rows = []
    for i, (qty, rdoc) in enumerate(counts.values(), 1):
        r = {"item": str(i), "quantity": qty}
        r.update(_props(rdoc))
        rows.append(r)
    return rows


def render_thumbnail(scratch: Scratch, file: str, path: str, size: int = 400) -> str:
    scratch.clear()
    scratch.place(file)
    return scratch.render(path, size * 2, size * 2, crop=True, square=size)


def part_thumbnails(app: Any, asm_doc: Any, out_dir: Optional[str] = None, size: int = 400) -> dict[str, Any]:
    out_dir = out_dir or os.path.join(default_out_dir(asm_doc), "thumbnails")
    os.makedirs(out_dir, exist_ok=True)
    rows = bom_rows(asm_doc)
    with Scratch(app) as s:
        for r in rows:
            name = "%s_%s.png" % (str(r["item"]).zfill(3), slug(os.path.splitext(os.path.basename(r["file"]))[0]))
            r["image"] = safe(lambda: render_thumbnail(s, r["file"], os.path.join(out_dir, name), size))
    return {"assembly": asm_doc.DisplayName, "out_dir": out_dir, "rows": rows}


# ---------------------------------------------------------------------------
# subassembly detection
# ---------------------------------------------------------------------------
def find_groups(app: Any, asm_doc: Any, info: Optional[dict] = None, resolution: float = 1.0,
                min_parts: int = 3) -> dict[str, Any]:
    """Split the assembly into buildable groups from its constraint/joint graph.

    Non-fastener parts are clustered by greedy modularity on the constraint graph
    (fasteners count as links between the parts they join). Parts left on their own
    that touch several groups are the 'final assembly' parts (shafts, belts...).
    Each fastener joins the group of the part its head seats on.

    resolution < 1 gives fewer, bigger groups; > 1 more, smaller ones. Groups with fewer
    than min_parts non-fastener parts fold into the group they are most tied to."""
    info = info or read_occurrences(app, asm_doc)
    links = partners(asm_doc)
    allparts = [n for n, e in info.items() if not e["fastener"]]

    def elongated(n: str) -> bool:
        ext = sorted(info[n]["ext"], reverse=True)
        return ext[0] >= 5.0 and ext[0] / max(ext[1], 1e-6) > 3.5  # shafts, belts (not short standoffs)

    connectors = [n for n in allparts if elongated(n)]
    parts = [n for n in allparts if n not in connectors]
    idx = {n: i for i, n in enumerate(parts)}
    w: dict[tuple[int, int], float] = {}

    def add(a: str, b: str, x: float) -> None:
        if a in idx and b in idx and a != b:
            k = (min(idx[a], idx[b]), max(idx[a], idx[b]))
            w[k] = w.get(k, 0.0) + x

    for a, nb in links.items():
        for b, n in nb.items():
            if a < b:
                add(a, b, float(n))
    for f, e in info.items():
        if e["fastener"]:
            ps = [p for p in links.get(f, {}) if p in idx]
            for i in range(len(ps)):
                for j in range(i + 1, len(ps)):
                    add(ps[i], ps[j], 0.5)
    # mirrored structural pairs (same large file used twice) belong together
    vmax = max((info[n]["vol"] for n in parts), default=1.0)
    by_file: dict[str, list[str]] = {}
    for n in parts:
        by_file.setdefault(info[n]["file"], []).append(n)
    for f, ns in by_file.items():
        if len(ns) == 2 and info[ns[0]]["vol"] >= 0.02 * vmax:
            add(ns[0], ns[1], 4.0)

    # greedy modularity (Clauset-Newman-Moore), fine for a few hundred parts
    total = sum(w.values()) or 1.0
    deg = [0.0] * len(parts)
    for (i, j), x in w.items():
        deg[i] += x
        deg[j] += x
    comm = {i: {i} for i in range(len(parts))}
    a = {i: deg[i] / (2 * total) for i in comm}
    e: dict[tuple[int, int], float] = {k: x / (2 * total) for k, x in w.items()}
    while True:
        best, pair = 0.0, None
        for (i, j), eij in e.items():
            dq = 2 * (eij - resolution * a[i] * a[j])
            if dq > best:
                best, pair = dq, (i, j)
        if pair is None:
            break
        i, j = pair
        comm[i] |= comm.pop(j)
        a[i] += a.pop(j)
        merged: dict[tuple[int, int], float] = {}
        for (p, q), x in e.items():
            p2 = i if p == j else p
            q2 = i if q == j else q
            if p2 == q2:
                continue
            k = (min(p2, q2), max(p2, q2))
            merged[k] = merged.get(k, 0.0) + x
        e = merged

    # fold groups that are too small into their best-connected neighbour
    def tie(c1: set, c2: set) -> float:
        return sum(x for (i, j), x in w.items() if (i in c1 and j in c2) or (i in c2 and j in c1))

    changed = True
    while changed:
        changed = False
        for k in sorted(comm, key=lambda k: len(comm[k])):
            if 1 < len(comm[k]) < min_parts:
                best = max((o for o in comm if o != k), key=lambda o: tie(comm[k], comm[o]), default=None)
                if best is not None and tie(comm[k], comm[best]) > 0:
                    comm[best] |= comm.pop(k)
                    changed = True
                    break

    groups: list[list[str]] = []
    final: list[str] = []
    for members in comm.values():
        names = [parts[i] for i in members]
        if len(names) == 1:
            final.append(names[0])
        else:
            groups.append(names)
    groups.sort(key=lambda g: -max(info[n]["vol"] for n in g))
    owner = {n: gi for gi, g in enumerate(groups) for n in g}
    # a connector joins a group only if everything it touches is in that group
    for n in connectors:
        touched = set(links.get(n, {}))
        for f in [t for t in touched if t in info and info[t]["fastener"]]:
            touched |= set(links.get(f, {}))
        homes = {owner[t] for t in touched if t in owner}
        if len(homes) == 1:
            gi = homes.pop()
            groups[gi].append(n)
            owner[n] = gi
        else:
            final.append(n)

    def contains(p: str, pt: list[float], pad: float = 0.1) -> bool:
        return all(abs(pt[k] - info[p]["c"][k]) <= info[p]["ext"][k] / 2 + pad for k in range(3))

    fast_final: list[str] = []
    for f, fe in info.items():
        if not fe["fastener"]:
            continue
        seat = seat_part(f, info, links, contains)
        if seat in owner:
            groups[owner[seat]].append(f)
        else:
            fast_final.append(f)
    result = []
    for g in groups:
        main = max((n for n in g if not info[n]["fastener"]), key=lambda n: info[n]["vol"])
        result.append({"name": os.path.splitext(os.path.basename(info[main]["file"]))[0],
                       "occurrences": g, "pieces": len(g)})
    return {"groups": result, "final_assembly": final + fast_final,
            "existing_subassemblies": [n for n, e in info.items()
                                       if safe(lambda: e["occ"].DefinitionDocumentType) == K_ASSEMBLY],
            "unresolved": unresolved(asm_doc)}


def seat_part(f: str, info: dict, links: dict, contains) -> Optional[str]:
    """The part a fastener's head sits on: a constraint partner around its head end."""
    fe = info[f]
    h, c, length = fe["head"], fe["c"], fe["len"]
    head_pt = [c[k] + h[k] * length * 0.45 for k in range(3)]
    ps = [p for p in links.get(f, {}) if p in info and not info[p]["fastener"]]
    on_head = [p for p in ps if contains(p, head_pt)]
    pick = on_head or ps
    if pick:
        return min(pick, key=lambda p: info[p]["vol"])
    near = [p for p in info if not info[p]["fastener"] and contains(p, head_pt)]
    return min(near, key=lambda p: info[p]["vol"]) if near else None


# ---------------------------------------------------------------------------
# exploded views
# ---------------------------------------------------------------------------
def pick_axis(names: list[str], info: dict) -> int:
    """Explode along the direction most fasteners point; else the widest spread of parts."""
    votes = [0.0, 0.0, 0.0]
    for n in names:
        if info[n]["fastener"]:
            h = info[n]["head"]
            k = max(range(3), key=lambda i: abs(h[i]))
            votes[k] += 1
    if max(votes) > 0:
        return votes.index(max(votes))
    # no screws to vote: stack along the thinnest direction of the biggest part
    # (plates and gears are thin along the axis they stack on)
    parts = [n for n in names if not info[n]["fastener"]]
    big = max(parts, key=lambda n: info[n]["vol"])
    ext = info[big]["ext"]
    return ext.index(min(ext))


def explode_layout(names: list[str], info: dict, links: dict, axis: int,
                   gap: float = 2.0, fgap: float = 1.0) -> tuple[dict[str, list[float]], list]:
    """Displacement per occurrence (cm) + guide-line segments for an axial explode.

    Parts are stacked in levels along `axis`, spaced so any screws between two levels
    have room. Each screw floats out on its head side, past the part it seats on, with
    a line back to where its tip enters the part it threads into."""
    def contains(p: str, pt: list[float], pad: float = 0.1) -> bool:
        return all(abs(pt[k] - info[p]["c"][k]) <= info[p]["ext"][k] / 2 + pad for k in range(3))

    parts = sorted([n for n in names if not info[n]["fastener"]], key=lambda n: info[n]["c"][axis])
    fasts = [n for n in names if info[n]["fastener"]]
    if not parts:
        raise ValueError("Pick at least one non-fastener part to explode.")
    def overlaps_in_plan(a: str, b: str) -> bool:
        """True if two parts sit on top of each other seen along the explode axis
        (a hub inside a gear): those must never share a level, or one hides the other."""
        return all(abs(info[a]["c"][k] - info[b]["c"][k]) < (info[a]["ext"][k] + info[b]["ext"][k]) / 2 - 0.05
                   for k in range(3) if k != axis)

    levels: list[dict[str, Any]] = []
    for n in parts:
        z = info[n]["c"][axis]
        if (levels and abs(z - levels[-1]["z"]) < 0.25
                and not any(overlaps_in_plan(n, m) for m in levels[-1]["m"])):
            levels[-1]["m"].append(n)
        else:
            levels.append({"z": z, "m": [n]})
    lvl = {}
    for i, L in enumerate(levels):
        L["e"] = max(info[n]["ext"][axis] for n in L["m"])
        for n in L["m"]:
            lvl[n] = i

    plan = {}
    extra = [0.0] * len(levels)
    for f in fasts:
        fe = info[f]
        h, c, length = fe["head"], fe["c"], fe["len"]
        tip = [c[k] - h[k] * length * 0.45 for k in range(3)]
        base = seat_part(f, {n: info[n] for n in parts + [f]}, links, contains)
        thread = [p for p in parts if p != base and contains(p, tip)]
        thread = min(thread, key=lambda p: info[p]["vol"]) if thread else None
        if base is None:
            base = thread or min(parts, key=lambda p: sum((info[p]["c"][k] - c[k]) ** 2 for k in range(3)))
        s = 1 if h[axis] > 0.5 else (-1 if h[axis] < -0.5 else 0)
        i = lvl[base]
        if s == 1 and i + 1 < len(levels):
            extra[i] = max(extra[i], length + 2 * fgap)
        if s == -1 and i > 0:
            extra[i - 1] = max(extra[i - 1], length + 2 * fgap)
        plan[f] = (base, thread, tip)

    pos, newc = 0.0, []
    for i, L in enumerate(levels):
        if i:
            pos += levels[i - 1]["e"] / 2 + L["e"] / 2 + gap + extra[i - 1]
        newc.append(pos)
    shift = sum(L["z"] for L in levels) / len(levels) - sum(newc) / len(newc)
    newc = [x + shift for x in newc]

    disp: dict[str, list[float]] = {}
    for i, L in enumerate(levels):
        for n in L["m"]:
            d = [0.0, 0.0, 0.0]
            d[axis] = newc[i] - L["z"]
            disp[n] = d
    anchor = max(range(len(levels)), key=lambda i: max(info[n]["vol"] for n in levels[i]["m"]))
    segs = []
    for n in parts:
        i = lvl[n]
        if i != anchor:
            j = i + (-1 if i > anchor else 1)
            a = list(info[n]["c"]); a[axis] = newc[i]
            b = list(info[n]["c"]); b[axis] = newc[j]
            segs.append((a, b))
    for f, (base, thread, tip) in plan.items():
        fe = info[f]
        h, c, length = fe["head"], fe["c"], fe["len"]
        db = disp[base]
        new = [c[k] + db[k] + h[k] * (length + fgap) for k in range(3)]
        dt = disp[thread] if thread else db
        disp[f] = [new[k] - c[k] for k in range(3)]
        segs.append((new, [tip[k] + dt[k] for k in range(3)]))
    return disp, segs


def place_displaced(scratch: Scratch, names: Iterable[str], info: dict, disp: dict) -> None:
    tg = scratch.app.TransientGeometry
    for n in names:
        d = disp.get(n, [0.0, 0.0, 0.0])
        m = info[n]["occ"].Transformation
        t = m.Translation
        m.SetTranslation(tg.CreateVector(t.X + d[0], t.Y + d[1], t.Z + d[2]))
        scratch.place(info[n]["file"], m)


def resolve_names(names: Optional[list[str]], info: dict) -> list[str]:
    if not names:
        return list(info)
    out, missing = [], []
    lower = {k.lower(): k for k in info}
    for n in names:
        k = lower.get(n.lower())
        (out if k else missing).append(k or n)
    if missing:
        raise ValueError("Unknown occurrences: " + ", ".join(missing[:10]))
    return out


def exploded_view(app: Any, asm_doc: Any, names: Optional[list[str]], path: str,
                  axis: str = "auto", gap_mm: float = 20.0, trails: bool = True,
                  assembled_path: Optional[str] = None, orientation: str = "iso_top_right",
                  width: int = 1400, height: int = 1000) -> dict[str, Any]:
    info = read_occurrences(app, asm_doc)
    links = partners(asm_doc)
    sel = resolve_names(names, info)
    ax = {"x": 0, "y": 1, "z": 2}.get(axis.lower()) if axis.lower() != "auto" else pick_axis(sel, info)
    disp, segs = explode_layout(sel, info, links, ax, gap=gap_mm / 10.0)
    with Scratch(app) as s:
        if assembled_path:
            place_displaced(s, sel, info, {})
            s.render(assembled_path, width, height, orientation)
            s.clear()
        place_displaced(s, sel, info, disp)
        if trails:
            s.lines(segs)
        s.render(path, width, height, orientation)
    return {"image": path, "assembled_image": assembled_path, "axis": "xyz"[ax],
            "pieces": len(sel), "guide_lines": len(segs) if trails else 0}


def group_exploded_view(app: Any, asm_doc: Any, groups: list[dict[str, Any]], path: str,
                        spread: float = 1.0, trails: bool = True, orientation: str = "iso_top_right",
                        width: int = 1600, height: int = 1200) -> dict[str, Any]:
    """Whole assembly with each group moved out as one block. A group may give offset_mm
    [x, y, z]; otherwise it moves away from the assembly centre. Anything not in a group stays put."""
    info = read_occurrences(app, asm_doc)
    lo = [min(e["c"][k] - e["ext"][k] / 2 for e in info.values()) for k in range(3)]
    hi = [max(e["c"][k] + e["ext"][k] / 2 for e in info.values()) for k in range(3)]
    centre = [(lo[k] + hi[k]) / 2 for k in range(3)]
    size = max(hi[k] - lo[k] for k in range(3))
    disp: dict[str, list[float]] = {}
    segs = []
    for g in groups:
        names = resolve_names(g.get("occurrences"), info)
        if g.get("offset_mm"):
            d = [x / 10.0 for x in g["offset_mm"]]
        else:
            vol = sum(info[n]["vol"] for n in names) or 1.0
            gc = [sum(info[n]["c"][k] * info[n]["vol"] for n in names) / vol for k in range(3)]
            v = [gc[k] - centre[k] for k in range(3)]
            L = math.sqrt(sum(x * x for x in v))
            d = [0.0, 0.0, 0.0] if L < 0.05 * size else [x / L * size * 0.9 * spread for x in v]
        for n in names:
            disp[n] = d
        if trails and any(abs(x) > 1e-6 for x in d):
            big = max(names, key=lambda n: info[n]["vol"])
            c = info[big]["c"]
            segs.append(([c[k] + d[k] for k in range(3)], list(c)))
    with Scratch(app) as s:
        place_displaced(s, list(info), info, disp)
        if trails:
            s.lines(segs)
        s.render(path, width, height, orientation)
    return {"image": path, "groups": len(groups), "guide_lines": len(segs)}


# ---------------------------------------------------------------------------
# "You need" parts panel
# ---------------------------------------------------------------------------
def fastener_label(file: str, desc: str) -> str:
    text = f"{os.path.basename(file)} {desc}"
    m = re.search(r"M(\d+(?:\.\d+)?)\s*x\s*[\d.]+\s*x\s*(\d+(?:\.\d+)?)", text, re.I) or \
        re.search(r"M(\d+(?:\.\d+)?)\s*x\s*(\d+(?:\.\d+)?)", text, re.I)
    low = text.lower()
    kind = ("button head" if "button" in low else "socket head" if "socket head" in low and "button" not in low
            else "countersunk" if ("countersunk" in low or "flat" in low) else
            "locknut" if ("prevailing" in low or "lock" in low) and "nut" in low else
            "nut" if "nut" in low else "set screw" if "set screw" in low else "screw")
    if m and kind not in ("nut", "locknut"):
        return f"M{m.group(1)} × {m.group(2)}\n{kind}"
    if m:
        return f"M{m.group(1)}\n{kind}"
    return os.path.splitext(os.path.basename(file))[0][:28]


def default_label(app: Any, file: str) -> str:
    doc = None
    for d in items(app.Documents):
        if (d.FullFileName or "").lower() == file.lower():
            doc = d
            break
    desc = pn = ""
    if doc is not None:
        dt = doc.PropertySets.Item("Design Tracking Properties")
        desc = str(safe(lambda: dt.Item("Description").Value, "") or "")
        pn = str(safe(lambda: dt.Item("Part Number").Value, "") or "")
    if desc.upper().startswith("STEP AP"):
        desc = ""
    stem = os.path.splitext(os.path.basename(file))[0]
    return wrap2(desc if desc and len(desc) <= 34 else (pn or stem))


def wrap2(text: str, width: int = 17) -> str:
    """At most two short lines, split on a space or '-' near the middle."""
    text = " ".join(str(text).split())
    if len(text) <= width:
        return text
    cut = max((i for i, ch in enumerate(text[: width + 1]) if ch in " -_"), default=width)
    first, rest = text[:cut].rstrip(" -_"), text[cut:].lstrip(" _")
    return first + "\n" + (rest if len(rest) <= width + 3 else rest[: width + 2] + "…")


def parts_panel(app: Any, asm_doc: Any, names: Optional[list[str]], path: str,
                labels: Optional[dict[str, str]] = None, title: str = "You need",
                columns: int = 6) -> dict[str, Any]:
    """LEGO-style panel: a picture of every distinct part in `names`, its count and a short name.
    labels maps file name (or occurrence name) -> label; use '\\n' for a second line."""
    from PIL import Image, ImageDraw, ImageFont

    info = read_occurrences(app, asm_doc)
    sel = resolve_names(names, info)
    labels = {k.lower(): v for k, v in (labels or {}).items()}
    counts: dict[str, list[Any]] = {}
    for n in sel:
        f = info[n]["file"]
        entry = counts.setdefault(f, [0, info[n]["fastener"], n])
        entry[0] += 1
    out_dir = os.path.dirname(path) or "."
    thumbs_dir = os.path.join(out_dir, "_panel_thumbs")
    os.makedirs(thumbs_dir, exist_ok=True)
    rows = []
    with Scratch(app) as s:
        for f, (qty, fast, occ_name) in counts.items():
            tp = os.path.join(thumbs_dir, slug(os.path.splitext(os.path.basename(f))[0]) + ".png")
            if not os.path.exists(tp):
                render_thumbnail(s, f, tp, 240)
            key = os.path.basename(f).lower()
            label = (labels.get(key) or labels.get(os.path.splitext(key)[0]) or labels.get(occ_name.lower()))
            if not label:
                desc = ""
                d = next((d for d in items(app.Documents) if (d.FullFileName or "").lower() == f.lower()), None)
                if d is not None:
                    desc = str(safe(lambda: d.PropertySets.Item("Design Tracking Properties").Item("Description").Value, "") or "")
                label = fastener_label(f, desc + " " + occ_name) if fast else default_label(app, f)
            rows.append((fast, label.lower(), qty, label, tp))
    rows.sort()

    def font(names: list[str], size: int):
        for n in names:
            for d in (r"C:\Windows\Fonts", "/usr/share/fonts/truetype/dejavu"):
                p = os.path.join(d, n)
                if os.path.exists(p):
                    return ImageFont.truetype(p, size)
        return ImageFont.load_default()

    S = 2
    f_title = font(["segoeuisb.ttf", "segoeuib.ttf", "DejaVuSans-Bold.ttf"], 15 * S)
    f_qty = font(["segoeuib.ttf", "DejaVuSans-Bold.ttf"], 20 * S)
    f_name = font(["segoeui.ttf", "DejaVuSans.ttf"], 13 * S)
    cols = max(1, min(columns, len(rows)))
    cw, ch, pad, head = 150 * S, 190 * S, 20 * S, 44 * S
    nrows = (len(rows) + cols - 1) // cols
    W, H = pad * 2 + cols * cw, pad + head + nrows * ch + pad // 2
    im = Image.new("RGB", (W, H), "white")
    d = ImageDraw.Draw(im)
    d.rounded_rectangle([2, 2, W - 3, H - 3], radius=16 * S, outline=(210, 210, 205), width=2 * S, fill=(250, 250, 248))
    d.text((pad, pad - 4 * S), title, font=f_title, fill=(60, 60, 60))
    for i, (_, _, qty, label, tp) in enumerate(rows):
        x, y = pad + (i % cols) * cw, pad + head + (i // cols) * ch
        d.rounded_rectangle([x + 6 * S, y, x + cw - 6 * S, y + 124 * S], radius=10 * S, fill="white",
                            outline=(225, 225, 220), width=S)
        th = Image.open(tp).convert("RGB")
        th.thumbnail((118 * S, 118 * S), Image.LANCZOS)
        im.paste(th, (x + (cw - th.width) // 2, y + 3 * S + (118 * S - th.height) // 2))
        d.text((x + 10 * S, y + 128 * S), f"{qty}x", font=f_qty, fill=TRAIL_RGB)
        d.multiline_text((x + 10 * S, y + 153 * S), label, font=f_name, fill=(70, 70, 70), spacing=2 * S)
    im.save(path)
    return {"image": path, "distinct_parts": len(rows), "pieces": len(sel),
            "labels": {os.path.basename(r[4]): r[3] for r in rows}}

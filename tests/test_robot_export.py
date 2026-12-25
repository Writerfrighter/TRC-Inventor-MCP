"""The parts of export_robot that don't need Inventor: what counts as hidden, who owns which part, and the .glb."""
import json
import struct
import sys
from types import SimpleNamespace as NS

import numpy as np
import pytest

if sys.platform != "win32":
    pytest.skip("COM is Windows only", allow_module_level=True)
from inventor_mcp import robot_export as rx
from inventor_mcp.com_bridge import InventorError

STEEL = ("Steel", "Metal: Steel", (0.5, 0.5, 0.5, 1.0))
CLEAR = ("Polycarbonate - Clear", "Plastic", (0.6, 0.6, 0.6, 0.46))


def box(size, look=STEEL, open_top=False):
    """A box centred on the origin, in metres."""
    corners = np.array([[x, y, z] for x in (-1, 1) for y in (-1, 1) for z in (-1, 1)], np.float32) * np.array(size, np.float32) / 2
    quads = [(0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6), (0, 2, 6, 4)] + ([] if open_top else [(1, 5, 7, 3)])
    tris = np.array([t for a, b, c, d in quads for t in ((a, b, c), (a, c, d))], np.uint32)
    return [(corners, corners / np.linalg.norm(corners, axis=1)[:, None], tris, look)]


def part(name, mesh, at_cm=(0, 0, 0), group=-1):
    m = np.eye(4)
    m[:3, 3] = at_cm
    return {"path": tuple(name.split("/")), "mesh": mesh, "matrix": m, "look": None, "group": group}


@pytest.mark.parametrize("shell, seen", [
    (box((0.2, 0.2, 0.2)), False),
    (box((0.2, 0.2, 0.2), CLEAR), True),
    (box((0.2, 0.2, 0.2), open_top=True), True),
])
def test_a_bolt_is_dropped_only_inside_a_closed_solid_box(shell, seen):
    meshes = {"shell": shell, "bolt": box((0.01, 0.01, 0.03))}
    assert rx.visible_parts([part("Box:1", "shell"), part("Bolt:1", "bolt")], meshes).tolist() == [True, seen]


def test_a_small_flush_part_is_kept():
    """A 4 mm screw head level with the plate around it: only its face shows."""
    meshes = {"plate": box((0.3, 0.3, 0.004)), "head": box((0.004, 0.004, 0.00401))}
    assert rx.visible_parts([part("Plate:1", "plate"), part("Head:1", "head")], meshes).all()


def test_simplifying_merges_small_detail_and_keeps_the_shape():
    a = np.linspace(0, 2 * np.pi, 2000, endpoint=False)
    ring = np.c_[np.cos(a), np.sin(a), 0 * a].astype(np.float32) * 0.02
    verts = np.concatenate([[[0, 0, 0]], ring]).astype(np.float32)
    k = np.arange(2000, dtype=np.uint32)
    disc = [(verts, np.tile(np.float32([0, 0, 1]), (2001, 1)), np.c_[0 * k, k + 1, (k + 1) % 2000 + 1], STEEL)]
    (v, n, t, look), = rx.simplify(disc, 0.001)
    assert len(t) < 200 and look == STEEL and n[:, 2].min() == 1
    assert np.allclose(np.linalg.norm(v, axis=1).max(), 0.02, atol=0.001)
    x, y, z = v[t].transpose(1, 0, 2)
    assert (np.cross(y - x, z - x)[:, 2] > 0).all()   # still facing the same way
    assert sum(len(m[2]) for m in rx.simplify(box((0.1, 0.1, 0.1)), 0.001)) == 12


def assembly():
    """Robot > Arm:1 (hinged, 'Pivot' drawn in it) > Wheel:1 (nested), beside Base:1. Positions in cm."""
    def matrix(at):
        return NS(GetMatrixData=lambda _: [1, 0, 0, at[0], 0, 1, 0, at[1], 0, 0, 1, at[2], 0, 0, 0, 1])

    def xyz(x, y, z):
        return NS(X=x, Y=y, Z=z)

    def definition(axes=()):
        return NS(WorkAxes=NS(Count=len(axes), Item=lambda i: axes[i - 1]), Occurrences=NS(ItemByName=lambda n: None))
    pivot = NS(Name="Pivot", IsCoordinateSystemElement=False, Line=NS(RootPoint=xyz(0, 0, 5), Direction=xyz(0, 1, 0)))
    arm = NS(Name="Arm:1", ParentOccurrence=None, Transformation=matrix((10, 0, 0)), Definition=definition([pivot]))
    wheel = NS(Name="Wheel:1", ParentOccurrence=arm, Transformation=matrix((40, 0, 5)), Definition=definition())
    base = NS(Name="Base:1", ParentOccurrence=None, Transformation=matrix((0, 0, 0)), Definition=definition())
    occs = {"Arm:1": arm, "Arm:1/Wheel:1": wheel, "Base:1": base}
    parts = [part("Base:1", "b"), part("Arm:1/Tube:1", "b", (25, 0, 5)), part("Arm:1/Wheel:1/Tire:1", "b", (40, 0, 5))]
    return NS(ComponentDefinition=definition()), lambda _, ref: occs[ref], parts, {"b": box((0.1, 0.02, 0.02))}


def test_a_nested_mechanism_is_taken_out_of_its_parent_and_follows_it():
    doc, find, parts, meshes = assembly()
    arm, wheel = rx.resolve_mechanisms(doc, find, [
        {"name": "Arm", "parts": ["Arm:1"]}, {"name": "Wheel", "parts": ["Arm:1/Wheel:1"], "axis": "y"}], parts, meshes)
    assert [p["group"] for p in parts] == [-1, 0, 1]
    assert (arm["parent"], wheel["parent"]) == (-1, 0)
    assert arm["pivot_from"] == "work axis 'Pivot'" and arm["point"].tolist() == [10, 0, 5]   # in assembly cm
    assert wheel["pivot_from"] == "middle of its parts" and np.allclose(wheel["point"], [40, 0, 5])


@pytest.mark.parametrize("specs, message", [
    ([{"name": "Base", "parts": ["Base:1"]}], "can't tell where it pivots"),
    ([{"name": "Arm", "parts": ["Arm:1"], "axis": [0, 0, 0]}], "aren't all zero"),
    ([{"name": "Arm", "parts": ["Arm:1"], "limits": [10, 90]}], "min <= 0 <= max"),
    ([{"name": "A", "parts": ["Arm:1"], "parent": "B"}, {"name": "B", "parts": ["Base:1"], "axis": "x", "parent": "A"}], "inside itself"),
])
def test_a_mechanism_that_makes_no_sense_is_refused(specs, message):
    doc, find, parts, meshes = assembly()
    with pytest.raises(InventorError, match=message):
        rx.resolve_mechanisms(doc, find, specs, parts, meshes)


def test_glb_keeps_every_part_in_place_under_its_joint(tmp_path):
    doc, find, parts, meshes = assembly()
    parts.append({**part("Arm:1/Tube:2", "b", (25, 0, 9), 0)})
    joints = rx.resolve_mechanisms(doc, find, [
        {"name": "Arm", "parts": ["Arm:1"]}, {"name": "Wheel", "parts": ["Arm:1/Wheel:1"], "axis": "y"}], parts, meshes)
    place = np.diag([0.01, 0.01, 0.01, 1.0])
    place[:3, 3] = (0.5, 0, 0)
    for j in joints:
        j["pivot"], j["extras"] = place[:3, :3] @ j["point"] + place[:3, 3], {"type": "revolute", "axis": j["axis"].tolist()}
    rx.write_glb(str(tmp_path / "r.glb"), parts, meshes, place, joints)

    data = (tmp_path / "r.glb").read_bytes()
    magic, _, length, text = struct.unpack_from("<IIII", data)
    doc = json.loads(data[20:20 + text])
    assert magic == 0x46546C67 and length == len(data) == 28 + text + doc["buffers"][0]["byteLength"]
    assert len(doc["meshes"]) == 1 and [m["name"] for m in doc["materials"]] == ["Steel"]   # shared, not copied
    assert "COLOR_0" not in doc["meshes"][0]["primitives"][0]["attributes"]
    where = {}

    def visit(i, at, under):
        n = doc["nodes"][i]
        at = at + np.array(n.get("translation") or n.get("matrix", [0.0] * 16)[12:15])
        under = under + (n["name"],)
        where[under] = at
        for c in n.get("children", []):
            visit(c, at, under)
    for root in doc["scenes"][0]["nodes"]:
        visit(root, np.zeros(3), ())
    assert np.allclose(where["Arm",], [0.6, 0, 0.05])
    assert np.allclose(where["Arm", "Arm:1", "Tube:1"], [0.75, 0, 0.05])
    assert np.allclose(where["Arm", "Wheel", "Arm:1", "Wheel:1", "Tire:1"], [0.9, 0, 0.05])
    assert np.allclose(where["Base:1",], [0.5, 0, 0])


def test_finishes_follow_inventors_materials():
    metal = [rx._finish(*look, (0.5, 0.5, 0.5, 1.0)) for look in (("Aluminum - Polished", "Metal: Aluminum"), ("Semi-Polished", "Metal: Steel"), ("Aluminum - Flat", "Metal: Aluminum"))]
    assert all(m == 1 for m, _ in metal) and metal[0][1] < metal[1][1] < metal[2][1]
    assert rx._finish("Smooth - Black", "Plastic", (0, 0, 0, 1.0))[0] == 0
    assert rx._finish(*CLEAR) == (0.0, 0.05)
    assert rx._finish("Anodized - Black", "Metal: Aluminum", (0.003, 0.003, 0.003, 1.0))[0] == 0


def test_colours_that_only_mark_a_part_export_as_aluminum():
    red = NS(GetDiffuseColor=lambda *_: (255, 120, 80), Opacity=1.0)
    assert rx._look(NS(DisplayName="Metal 1400F Hot", CategoryName="Metal"), red) == rx.ALUMINUM
    assert rx._look(NS(DisplayName="Copper - Satin", CategoryName="Metal"), red) == rx.ALUMINUM


@pytest.mark.parametrize("name, made_of, exported, metallic", [
    ("Smooth - Black", "Plastic: PET Plastic", ("PETG - Black", rx.PRINTED), 0),
    ("Smooth - Black", "Plastic: Acetal Resin, Black", ("Smooth - Black", "Plastic"), 0),   # moulded, so no layer lines
    ("Smooth - Black", "Metal: Aluminum 6061", ("Airbrushed - Black", "Paint"), 0),
    ("217,217,217", "Misc: (SS) Stainless Steel AISI 304", rx.STEEL[:2], 1),
    ("Default", "Misc: Aluminum 7075", rx.ALUMINUM[:2], 1),
    ("217,217,217", "Misc: Generic", ("217,217,217", "Plastic"), 0),
    ("Rubber - Black", "Metal: Steel", ("Rubber - Black", "Plastic"), 0),   # a picked appearance wins
])
def test_a_finish_follows_what_the_part_is_made_of(name, made_of, exported, metallic):
    look = rx._as_made(name, "Plastic", (0.7, 0.7, 0.7, 1.0), made_of)
    assert look[:2] == exported and rx._finish(*look)[0] == metallic


def test_wood_whose_colour_is_only_in_a_picture_isnt_white():
    white = NS(GetDiffuseColor=lambda *_: (255, 255, 255), Opacity=1.0)
    assert rx._look(NS(DisplayName="Birch - Natural Polished", CategoryName="Wood"), white)[2] == (*rx.PALE_WOOD, 1.0)
    assert rx._look(NS(DisplayName="Smooth - White", CategoryName="Plastic"), white)[2] == (1.0, 1.0, 1.0, 1.0)


@pytest.mark.parametrize("adaptive, forward", [(False, [1, 0, 0]), (True, [0, 0, 1])])
def test_a_slide_inside_an_adaptive_subassembly_isnt_turned_twice(monkeypatch, adaptive, forward):
    turned = np.array([[0, 0, 1, 5], [0, 1, 0, 0], [-1, 0, 0, 0], [0, 0, 0, 1.0]])
    slide = NS(Name="Slide:1", Definition=None, m=turned)
    hopper = NS(Name="Hopper:1", Adaptive=adaptive, m=turned,
                             Definition=NS(Occurrences=NS(ItemByName=lambda _: slide)))
    monkeypatch.setattr(rx, "_matrix", lambda occ: occ.m)
    monkeypatch.setattr(rx, "_freedom", lambda _: ("slider", np.array([0, 0, 1.0]), np.array([1.0, 2, 3])))
    kind, point, axis, source = rx._pivot(None, [hopper, slide], {"name": "Hopper"}, [], {})
    assert (kind, source, point.tolist(), axis.tolist()) == ("slider", "constraints", [8, 2, -1], forward)

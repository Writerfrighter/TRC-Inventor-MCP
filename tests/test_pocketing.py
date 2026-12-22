"""Pocket planner geometry. Pure shapely: runs without Inventor."""

import pytest

shapely = pytest.importorskip("shapely")
from shapely.geometry import Point, box  # noqa: E402

from inventor_mcp.pocketing import PocketSettings, as_circle, make_layout  # noqa: E402

TOL = 0.05  # mm


def plate():
    outer = box(0, 0, 240, 140)
    holes = [Point(x, y).buffer(4, quad_segs=32) for x in (15, 225) for y in (15, 125)]
    holes.append(Point(120, 70).buffer(20, quad_segs=32))
    return outer, holes


@pytest.fixture(scope="module", params=["uniform", "spokes"])
def layout(request):
    outer, holes = plate()
    s = PocketSettings(style=request.param)
    return outer, holes, s, make_layout(outer, holes, s)


def test_finds_pockets(layout):
    *_, best = layout
    assert len(best["pockets"]) > 0
    assert best["area"] > 0


def test_pockets_keep_edge_margin(layout):
    outer, _, s, best = layout
    inner = outer.buffer(-(s.edge_margin - TOL), join_style="mitre")
    for p in best["pockets"]:
        assert inner.contains(p)


def test_pockets_keep_hole_margin(layout):
    _, holes, s, best = layout
    for p in best["pockets"]:
        for h in holes:
            assert p.distance(h) >= s.hole_margin - TOL


def test_pockets_keep_web(layout):
    *_, s, best = layout
    pk = best["pockets"]
    for i, a in enumerate(pk):
        for b in pk[i + 1:]:
            assert a.distance(b) >= s.web - TOL


def test_pockets_meet_min_size(layout):
    *_, s, best = layout
    for p in best["pockets"]:
        assert p.area >= s.min_area - TOL


def test_symmetric_plate_detects_both_mirror_axes(layout):
    *_, best = layout
    assert sorted(best["params"]["plate_mirror_axes"]) == ["x", "y"]


def test_as_circle():
    cx, cy, r = as_circle(Point(3, 4).buffer(10, quad_segs=32))
    assert (round(cx, 3), round(cy, 3)) == (3, 4)
    assert r == pytest.approx(10, abs=0.01)
    assert as_circle(box(0, 0, 10, 10)) is None

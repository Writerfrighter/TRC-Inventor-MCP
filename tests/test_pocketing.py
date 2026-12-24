"""Pocket planner geometry. Pure shapely: runs without Inventor."""

from types import SimpleNamespace

import pytest

shapely = pytest.importorskip("shapely")
from shapely.geometry import Point, box  # noqa: E402

from inventor_mcp import pocketing  # noqa: E402
from inventor_mcp.pocketing import PocketSettings, as_circle, make_layout  # noqa: E402

TOL = 0.05  # mm


def plate():
    outer = box(0, 0, 240, 140)
    holes = [Point(x, y).buffer(4, quad_segs=32) for x in (15, 225) for y in (15, 125)]
    holes.append(Point(120, 70).buffer(20, quad_segs=32))
    return outer, holes


@pytest.fixture(scope="module")
def layout():
    outer, holes = plate()
    s = PocketSettings()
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


def test_moved_hole_is_noticed_and_order_is_not():
    pts = [(0, 0, 0), (5, 0, 0), (5, 3, 0)]
    assert pocketing._same_points(pts, pts[::-1])
    assert not pocketing._same_points(pts, [(0, 0, 0), (5, 0, 0), (5, 3.06, 0)])   # a hole moved 0.6 mm
    assert not pocketing._same_points(pts, pts + [(1, 1, 0)])
    assert not pocketing._same_points(pts, [pts[0], pts[0], pts[1]])


def test_refusing_a_stale_plan_puts_the_old_pockets_back(monkeypatch):
    class Items(list):
        def Item(self, name):
            return next(x for x in self if x.Name == name)

    feature = SimpleNamespace(Name="Lightening Pockets", Suppressed=False)
    sketch = SimpleNamespace(Name="Lightening Pockets Sketch")
    cd = SimpleNamespace(Features=Items([feature]), Sketches=Items([sketch]), MassProperties=SimpleNamespace(Mass=1))
    doc = SimpleNamespace(ComponentDefinition=cd, FullFileName="p.ipt", DisplayName="p", Update=lambda: None)
    monkeypatch.setattr(pocketing, "items", list)
    monkeypatch.setattr(pocketing, "_match_face", lambda *a: None)
    monkeypatch.setattr(pocketing, "plate_faces", lambda cd: (None, None, 1))
    monkeypatch.setattr(pocketing, "_edge_points", lambda faces: [(1, 0, 0)])
    monkeypatch.setitem(pocketing.PLANS, "old", {"path": "p.ipt", "settings": None, "layout": None,
                                                 "geo": {"normal": 0, "root": 0, "edge_points": [(0, 0, 0)]}})
    with pytest.raises(RuntimeError, match="changed since planning"):
        pocketing.apply(None, doc, "old")
    assert (feature.Name, feature.Suppressed, sketch.Name) == ("Lightening Pockets", False, "Lightening Pockets Sketch")


def test_spokes_go_to_shaper_with_only_the_sizes_given(monkeypatch):
    from inventor_mcp import server

    sent = []
    monkeypatch.setattr(server, "resolve_document", lambda app, part, kinds: SimpleNamespace(FullFileName=f"C:/{part}.ipt", DisplayName=part))
    monkeypatch.setattr(server, "_plan_in_shaper", lambda auto, doc, opts: sent.append(opts))
    monkeypatch.setattr(server, "_shaper", lambda app: "shaper")
    server.plan_lightening_pockets(SimpleNamespace(), "UNO", style="spokes", match_part="TRES", look=2, web_mm=7)
    assert sent == [{"style": "spokes", "web_mm": 7, "large_opening_margin_mm": 15.0, "look": 2, "match_path": "C:/TRES.ipt"}]
    with pytest.raises(server.InventorError, match="only work with style 'spokes'"):
        server.plan_lightening_pockets(SimpleNamespace(), "UNO", match_part="TRES")
    monkeypatch.setattr(server, "_shaper", lambda app: None)
    with pytest.raises(server.InventorError, match="Shaper"):
        server.plan_lightening_pockets(SimpleNamespace(), "UNO", style="spokes")

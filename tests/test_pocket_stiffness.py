"""Stiffness check for pocketed plates. The plate element is checked against textbook formulas
(numpy only); the rest needs shapely and runs without Inventor."""
import math

import numpy as np
import pytest

from inventor_mcp import pocketing
from inventor_mcp.pocketing import PocketSettings, StiffnessSettings

E, NU, T = 68900.0, 0.33, 6.35   # 6061, 1/4" plate


def test_plate_bending_matches_timoshenko():
    """Simply supported square plate, point load at the centre: w = 0.01160 P a^2 / D
    (Timoshenko & Woinowsky-Krieger, table for a/b = 1)."""
    a, n, P = 200.0, 40, 100.0
    kb, _ = pocketing._plate_ke(a / n, E, NU, T)
    N = (n + 1) ** 2
    j, i = np.divmod(np.arange(N), n + 1)
    fixed = np.zeros((N, 3), bool)
    fixed[(i == 0) | (i == n) | (j == 0) | (j == n), 0] = True      # w = 0 on the edges, rotations free
    load = np.zeros((N * 3, 1))
    centre = (n // 2) * (n + 1) + n // 2
    load[centre * 3] = P
    u, r = pocketing._grid_solve(np.ones((n, n)), kb, 3, fixed.ravel(), np.zeros_like(load), load)
    D = E * T ** 3 / (12 * (1 - NU ** 2))
    assert u[centre * 3, 0] == pytest.approx(0.01160 * P * a * a / D, rel=0.01)
    assert r.sum() == pytest.approx(-P)                                # the supports carry the load


def test_in_plane_bending_matches_beam_theory():
    """Plate as a cantilever in its own plane, tip load: PL^3/3EI + PL/(kGA)."""
    L, H, h, P = 200.0, 40.0, 5.0, 100.0
    _, km = pocketing._plate_ke(h, E, NU, T)
    nx, ny = int(L / h), int(H / h)
    N = (nx + 1) * (ny + 1)
    i = np.arange(N) % (nx + 1)
    fixed = np.zeros((N, 2), bool)
    fixed[i == 0] = True
    load = np.zeros((N, 2))
    load[i == nx, 1] = P / (ny + 1)
    u, _ = pocketing._grid_solve(np.ones((ny, nx)), km, 2, fixed.ravel(), np.zeros((N * 2, 1)), load.reshape(-1, 1))
    G = E / (2 * (1 + NU))
    want = P * L ** 3 / (3 * E * T * H ** 3 / 12) + P * L / (5 / 6 * G * T * H)
    assert u.reshape(N, 2)[i == nx, 1].mean() == pytest.approx(want, rel=0.03)


@pytest.fixture(scope="module")
def plate():
    pytest.importorskip("shapely")
    from shapely.geometry import Point, box
    outer = box(0, 0, 240, 140)
    holes = [Point(x, y).buffer(4, quad_segs=32) for x in (15, 225) for y in (15, 125)]
    holes.append(Point(120, 70).buffer(20, quad_segs=32))
    return outer, holes


def quick(**kw):
    return StiffnessSettings(**{"thickness": T, "samples": 400, "finalists": 2, "web_tol": 0.0, **kw})


def test_pockets_soften_the_plate_and_thickness_stiffens_it(plate):
    outer, holes = plate
    s = PocketSettings()
    pockets = pocketing.make_layout(outer, holes, s)["pockets"]
    plain = pocketing.check_stiffness(outer, holes, [], s, quick())
    pocketed = pocketing.check_stiffness(outer, holes, pockets, s, quick())
    thicker = pocketing.check_stiffness(outer, holes, pockets, s, quick(thickness=2 * T))
    assert plain["mean_mm"] < pocketed["mean_mm"]
    assert thicker["mean_mm"] < pocketed["mean_mm"] / 2       # in-plane goes as 1/t, bending as 1/t^3
    fixed = pocketing.check_stiffness(outer, holes, pockets, s, quick(direction="normal", load_sd=0, thickness_tol=0, load_holes=[0]))
    assert fixed["worst_mm"] == pytest.approx(fixed["mean_mm"])     # nothing left to vary


def test_off_by_default_and_a_limit_can_change_the_pick(plate):
    outer, holes = plate
    s = PocketSettings()
    plain = pocketing.make_layout(outer, holes, s)
    assert plain["stiffness"] is None
    loose = pocketing.make_layout(outer, holes, s, stiffness=quick(limit=1e3))
    assert loose["params"] == plain["params"] and loose["stiffness"]["picked"] == 0
    tight = pocketing.make_layout(outer, holes, s, stiffness=quick(limit=1e-6))
    rows = tight["stiffness"]["layouts"]
    assert all(r["p_exceed"] == 1.0 for r in rows) and "least likely" in tight["stiffness"]["note"]
    assert len(tight["stiffness"]["mounting_holes"]) == 5


def test_needs_a_held_hole(plate):
    outer, holes = plate
    with pytest.raises(ValueError, match="support_holes"):
        pocketing.check_stiffness(outer, holes, [], PocketSettings(), quick(support_holes=[]))
    with pytest.raises(ValueError, match="indices 0..4"):
        pocketing.check_stiffness(outer, holes, [], PocketSettings(), quick(load_holes=[5]))


def test_plan_reads_thickness_from_the_part_and_reports_mass(plate, monkeypatch):
    from types import SimpleNamespace
    outer, holes = plate
    geo = {"outer": outer, "holes": holes, "outer_arcs": [], "skipped": {}, "thickness_mm": T,
           "face_area_mm2": outer.area - sum(h.area for h in holes), "density_g_cm3": 2.7, "had_pockets": False}
    monkeypatch.setattr(pocketing, "read_plate", lambda app, doc: geo)
    r = pocketing.plan(None, SimpleNamespace(DisplayName="p", FullFileName="p.ipt"), PocketSettings(),
                       stiffness=StiffnessSettings(samples=200, finalists=1, web_tol=0.0, limit=0.05))
    st = r["stats"]["stiffness"]
    assert st["settings"]["thickness"] == T
    row = st["layouts"][0]
    assert row["mass_after_g"] == pytest.approx(r["stats"]["estimated_mass_after_g"], abs=0.2)
    assert 0 <= row["p_exceed"] <= 1


def test_stiffness_option_runs_here_not_in_shaper(monkeypatch):
    from types import SimpleNamespace

    from inventor_mcp import server

    got = []
    monkeypatch.setattr(server, "resolve_document", lambda app, part, kinds: SimpleNamespace(FullFileName="C:/p.ipt", DisplayName="p"))
    monkeypatch.setattr(server, "_shaper", lambda app: "shaper")
    monkeypatch.setattr(server, "_plan_in_shaper", lambda *a: pytest.fail("went to Shaper"))
    monkeypatch.setattr(pocketing, "plan", lambda app, doc, s, stiffness: got.append(stiffness) or {"stats": {}, "png": b""})
    server.plan_lightening_pockets(SimpleNamespace(), "p", stiffness={"limit_mm": 0.2, "load_n": 80, "direction": "normal"})
    assert (got[0].limit, got[0].load, got[0].direction, got[0].thickness) == (0.2, 80, "normal", None)
    with pytest.raises(server.InventorError, match="Unknown stiffness keys"):
        server.plan_lightening_pockets(SimpleNamespace(), "p", stiffness={"limit": 0.2})
    with pytest.raises(server.InventorError, match="only works with style 'uniform'"):
        server.plan_lightening_pockets(SimpleNamespace(), "p", style="spokes", stiffness={})

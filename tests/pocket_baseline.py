"""Pocket planner regression check: same layouts as a recorded baseline, and how fast.

    python tests/pocket_baseline.py record  [plates.json]   # baseline from the current code
    python tests/pocket_baseline.py check                   # compare + time

Plates: the synthetic ones below, plus real plates exported from Inventor (plates.json:
[{"name", "outer" (WKT), "holes" [WKT], "arcs" [[x, y, r]]}]) when given to `record`.
"""
import json
import math
import os
import sys
import time

from shapely import wkt
from shapely.geometry import Point, Polygon, box

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))
from inventor_mcp import pocketing as P  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
BASE = os.path.join(HERE, "pocket_baseline.json")


def disk(x, y, r):
    return Point(x, y).buffer(r, quad_segs=64)


def synthetic():
    rect = box(0, 0, 300, 200)
    holes = [disk(x, y, 2.6) for x in (10, 290) for y in (10, 190)]
    holes += [disk(60 + 16 * i, 20, 2.6) for i in range(5)]            # a row of bolt holes
    holes += [disk(150, 110, 20)]                                       # bearing bore
    round_plate = disk(0, 0, 125)
    rholes = [disk(100 * math.cos(a), 100 * math.sin(a), 2.6) for a in [k * math.pi / 3 for k in range(6)]]
    rholes += [disk(0, 0, 45)]                                          # big opening
    ell = Polygon([(0, 0), (220, 0), (220, 80), (90, 80), (90, 180), (0, 180)])
    lholes = [disk(15, 15, 2.6), disk(205, 15, 2.6), disk(205, 65, 2.6), disk(15, 165, 2.6), disk(75, 165, 2.6),
              Polygon([(40, 30), (70, 30), (70, 45), (40, 45)])]       # a slot-ish cutout
    return [
        {"name": "rect_uniform", "outer": rect, "holes": holes, "arcs": [], "style": "uniform"},
        {"name": "rect_spokes", "outer": rect, "holes": holes, "arcs": [], "style": "spokes"},
        {"name": "round", "outer": round_plate, "holes": rholes, "arcs": [(0, 0, 125)], "style": "uniform"},
        {"name": "ell", "outer": ell, "holes": lholes, "arcs": [], "style": "uniform"},
    ]


def load_real(path):
    out = []
    for p in json.load(open(path)):
        if "outer" in p:
            out.append({"name": p["name"], "outer": wkt.loads(p["outer"]), "holes": [wkt.loads(h) for h in p["holes"]],
                        "arcs": [tuple(a) for a in p["arcs"]], "style": "uniform"})
    return out


def run(plate):
    s = P.PocketSettings(style=plate["style"], support_holes=plate["style"] == "spokes")
    t = time.time()
    lay = P.make_layout(plate["outer"], plate["holes"], s, outer_arcs=plate["arcs"])
    dt = time.time() - t
    corners = sum(len(P.pocket_drawing(r, P._arc_circles(lay), s.corner_radius)[1]) for r in lay["pockets"])
    return {"pockets": [p.wkt for p in lay["pockets"]], "params": lay["params"], "corners": corners}, dt


def main():
    mode = sys.argv[1]
    P.WORKERS = int(os.environ.get("POCKET_WORKERS", "0"))
    if mode == "record":
        plates = synthetic() + (load_real(sys.argv[2]) if len(sys.argv) > 2 else [])
        rec = []
        for pl in plates:
            res, dt = run(pl)
            rec.append({"name": pl["name"], "outer": pl["outer"].wkt, "holes": [h.wkt for h in pl["holes"]],
                        "arcs": pl["arcs"], "style": pl["style"], "result": res, "seconds": dt})
            print(f"{pl['name']}: {len(res['pockets'])} pockets, {res['corners']} corners, {dt:.2f}s")
        json.dump(rec, open(BASE, "w"))
        return
    bad = 0
    total_old = total_new = 0.0
    for b in json.load(open(BASE)):
        pl = {"name": b["name"], "outer": wkt.loads(b["outer"]), "holes": [wkt.loads(h) for h in b["holes"]],
              "arcs": [tuple(a) for a in b["arcs"]], "style": b["style"]}
        res, dt = run(pl)
        old = [wkt.loads(x) for x in b["result"]["pockets"]]
        new = [wkt.loads(x) for x in res["pockets"]]
        same = (len(old) == len(new) and res["corners"] == b["result"]["corners"]
                and res["params"]["cell_side"] == b["result"]["params"]["cell_side"]
                and res["params"]["angle"] == b["result"]["params"]["angle"]
                and res["params"]["offset"] == b["result"]["params"]["offset"]
                and all(o.symmetric_difference(n).area < 1e-6 for o, n in zip(old, new)))
        bad += not same
        total_old += b["seconds"]
        total_new += dt
        print(f"{'ok  ' if same else 'DIFF'} {b['name']}: {len(new)} pockets (was {len(old)}), "
              f"{res['corners']} corners (was {b['result']['corners']}), {dt:.2f}s (was {b['seconds']:.2f}s)")
    print(f"{'all match' if not bad else f'{bad} differ'}; total {total_new:.1f}s (was {total_old:.1f}s)")
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()

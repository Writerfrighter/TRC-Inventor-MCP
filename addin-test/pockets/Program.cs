// usage: PocketsTest <tests/pocket_baseline.json>
// Same pockets (shape within 0.01 mm²), corners and lattice as the Python planner, and how fast.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using ShaperAddIn;

var wkt = new WKTReader(Pockets.F.GeometryServices);
int bad = 0;
double total = 0, totalPy = 0;
foreach (var b in JsonNode.Parse(File.ReadAllText(args[0])).AsArray())
{
    var outer = (Polygon)wkt.Read(b["outer"].ToString());
    var holes = b["holes"].AsArray().Select(h => (Polygon)wkt.Read(h.ToString())).ToList();
    var arcs = b["arcs"].AsArray().Select(a => ((double)a[0], (double)a[1], (double)a[2])).ToList();
    var s = new PocketSettings { Style = b["style"].ToString() };
    if (Environment.GetEnvironmentVariable("POCKET_THREADS") is string th) Pockets.MaxThreads = int.Parse(th);
    if (Environment.GetEnvironmentVariable("POCKET_WARM") == "1") Pockets.MakeLayout(outer, holes, s, arcs);   // JIT warm-up
    var sw = Stopwatch.StartNew();
    var L = Pockets.MakeLayout(outer, holes, s, arcs);
    var circles = L.ArcCircles.ToList();
    int corners = L.Pockets.Sum(q => Pockets.PocketDrawing(q, circles, s.CornerRadius).Corners.Count);
    double secs = sw.Elapsed.TotalSeconds;
    var r = b["result"];
    var want = r["pockets"].AsArray().Select(x => (Polygon)wkt.Read(x.ToString())).ToList();
    var prm = r["params"];
    var off = prm["offset"].AsArray().Select(x => (double)x).ToArray();
    bool lattice = (double)prm["cell_side"] == L.Side && (double)prm["angle"] == L.Angle &&
                   Math.Abs(off[0] - Math.Round(L.Ox, 3)) < 1e-9 && Math.Abs(off[1] - Math.Round(L.Oy, 3)) < 1e-9;
    // pair each Python pocket with the C# pocket nearest its centroid
    double worst = 0;
    foreach (var w in want)
    {
        var m = L.Pockets.OrderBy(q => q.Centroid.Distance(w.Centroid)).FirstOrDefault();
        worst = Math.Max(worst, m == null ? w.Area : m.SymmetricDifference(w).Area);
    }
    bool same = want.Count == L.Pockets.Count && lattice && corners == (int)r["corners"] && worst < 0.01;
    bad += same ? 0 : 1;
    total += secs;
    totalPy += (double)b["seconds"];
    Console.WriteLine($"{(same ? "ok  " : "DIFF")} {b["name"]}: {L.Pockets.Count} pockets (py {want.Count}), {corners} corners (py {r["corners"]}), " +
                      $"lattice {(lattice ? "same" : $"{L.Side}/{L.Angle}/{L.Ox:0.###},{L.Oy:0.###} vs {prm.ToJsonString()}")}, " +
                      $"worst shape diff {worst:0.####} mm², {secs:0.00}s (py {(double)b["seconds"]:0.00}s)");
}
Console.WriteLine($"{(bad == 0 ? "all match" : $"{bad} differ")}; C# {total:0.0}s, Python {totalPy:0.0}s");
return bad;

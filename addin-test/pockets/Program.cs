// usage: PocketsTest <tests/pocket_baseline.json>
// Same pockets (shape within 0.01 mm²), corners and lattice as the Python planner, and how fast.
// Then the "spokes" ribs (Ribs.cs): margins, ribs and hole support, and one design on two plates.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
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

var all = JsonNode.Parse(File.ReadAllText(args[0])).AsArray().ToDictionary(b => b["name"].ToString());
(Polygon Outer, List<Polygon> Holes, List<(double, double, double)> Arcs) Read(string name) =>
    ((Polygon)wkt.Read(all[name]["outer"].ToString()), all[name]["holes"].AsArray().Select(h => (Polygon)wkt.Read(h.ToString())).ToList(),
     all[name]["arcs"].AsArray().Select(a => ((double)a[0], (double)a[1], (double)a[2])).ToList());
var side = Read("Shooter_SideplateV2");
// the same plate flipped, turned and moved, with a hole missing: the ribs must land in the same places
var place = new AffineTransformation().Scale(-1, 1).Rotate(0.6).Translate(400, -90);
var twin = ((Polygon)place.Transform(side.Outer), side.Holes.Skip(1).Select(h => (Polygon)place.Transform(h)).ToList(),
    side.Arcs.Select(a => { var c = place.Transform(new Coordinate(a.Item1, a.Item2), new Coordinate()); return (c.X, c.Y, a.Item3); }).ToList());
foreach (var (name, plates) in new[] { ("sideplate and mirrored twin", new[] { side, twin }), ("symmetric rectangle", new[] { Read("rect_uniform") }), ("round", new[] { Read("round") }) })
{
    var s = PocketSettings.For("spokes");
    s.Taste.Steps = 600;                        // quicker than the real thing, same rules
    var sw = Stopwatch.StartNew();
    var looks = Ribs.Layouts(s, plates);
    double secs = sw.Elapsed.TotalSeconds;
    var wrong = new List<string>();
    foreach (var (look, n) in looks.Select((l, n) => (l, n + 1)))
        for (int i = 0; i < plates.Length; i++)
        {
            var (outer, holes, _) = plates[i];
            var pk = look[i].Pockets;
            if (pk.Count < 8) wrong.Add($"look {n}: only {pk.Count} pockets");
            if (pk.Any(p => !outer.Contains(p) || p.Distance(outer.ExteriorRing) < s.EdgeMargin - 0.05)) wrong.Add($"look {n}: too close to the edge");
            if (pk.Any(p => holes.Any(h => h.Distance(p) < (h.Area > s.OpeningArea ? s.OpeningMargin : s.HoleMargin) - 0.05))) wrong.Add($"look {n}: too close to a hole");
            if (pk.Any(p => pk.Any(q => q != p && q.Distance(p) < s.Web - 0.1))) wrong.Add($"look {n}: a rib is too thin");
            // Inventor moves an arc's end that isn't on its circle, and the outline is no longer closed
            if (pk.SelectMany(p => Pockets.PocketDrawing(p, look[i].ArcCircles.ToList(), s.CornerRadius).Ents).Any(e => e.Arc && Math.Abs(D(e.C, e.P) - D(e.C, e.Q)) > 1e-5)) wrong.Add($"look {n}: an arc's ends aren't on one circle");
            if (n == 1)                         // no hole hangs into a pocket: look around it just outside its pad
                foreach (var h in holes)
                {
                    double r = Math.Sqrt(h.Area / Math.PI) + s.HoleMargin + 1;
                    var open = Enumerable.Range(0, 72).Select(k => F(h.Centroid.X + r * Math.Cos(k * Math.PI / 36), h.Centroid.Y + r * Math.Sin(k * Math.PI / 36))).Select(c => pk.Any(p => p.Contains(c))).ToList();
                    int run = 0, longest = 0;
                    for (int k = 0; k < 144; k++) longest = Math.Max(longest, run = open[k % 72] ? run + 1 : 0);
                    if (longest * 5 > 230) wrong.Add($"hole at {h.Centroid.X:0},{h.Centroid.Y:0} is loose over {longest * 5} deg");
                }
        }
    if (plates.Length == 2)
    {
        double same = looks[0][1].Pockets.Count(q => looks[0][0].Pockets.Any(p => place.Transform(p).Intersection(q).Area > 0.98 * q.Area)) / (double)looks[0][1].Pockets.Count;
        if (same < 0.8) wrong.Add($"only {same:P0} of the pockets match the other plate");
    }
    if (looks[0][0].Pockets.Count != Ribs.Layouts(s, plates)[0][0].Pockets.Count) wrong.Add("a second run gave another answer");
    bad += wrong.Count > 0 ? 1 : 0;
    Console.WriteLine($"{(wrong.Count == 0 ? "ok  " : "BAD ")} ribs, {name}: {looks.Count} looks, {looks[0][0].Pockets.Count} pockets, {secs:0.0}s {string.Join("; ", wrong)}");
}
try { Ribs.Align(side.Outer, side.Holes, Read("round").Outer, Read("round").Holes); bad++; Console.WriteLine("BAD  unrelated plates were matched"); }
catch (ShaperException) { Console.WriteLine("ok   unrelated plates are refused"); }
return bad;

static double D(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));
static Point F(double x, double y) => Pockets.F.CreatePoint(new Coordinate(x, y));

// Lightening pockets for flat plates: the geometry half (C# port of inventor_mcp/pocketing.py).
// Millimetres, in the 2D space of a sketch on the plate's face. NetTopologySuite is the .NET
// twin of GEOS (what shapely wraps), so buffers and overlays behave as in the Python version.
//
// How a pocket is built:
//   1. A triangular lattice is laid over the plate. Each cell is shrunk by half a web so
//      neighbouring pockets are separated by one web width.
//   2. Cells are clipped to the allowed region: the plate inset by an edge margin, minus
//      keep-outs around holes (wider around big openings). "uniform" style trims pockets
//      around small holes with one straight cut along a truss direction; "spokes" style
//      wraps them and ties each hole into the truss with spokes.
//   3. The shape is eroded by the corner radius and dilated back, which removes slivers and
//      leaves every convex corner a radius-r arc.
//   4. Inventor gets the sharp outline (lines + exact keep-out arcs) and a real 3D fillet
//      rounds the vertical corners (PocketsInventor.cs).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading.Tasks;
using NetTopologySuite.Algorithm.Distance;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Simplify;

namespace ShaperAddIn
{
    public sealed class PocketSettings
    {
        public double Web = 6, EdgeMargin = 6, HoleMargin = 8;
        public double OpeningMargin = 15;     // around big openings (bearing tracks etc.)
        public double OpeningArea = 5000;     // mm²: holes larger than this count as openings
        public double CornerRadius = 3.2;     // pocket corner fillet
        public double MinWidth = 12, MinArea = 200;
        public string Style = "uniform";      // "uniform": straight trims around holes; "spokes"
        public int SpokesPerHole = 3;
        public double[] CellSizes, Angles;    // null: defaults
        public double PocketPenalty = 25;     // prefer fewer, larger pockets (mm² per pocket)
        public bool Uniform => Style != "spokes";
    }

    // Keep-out around a small hole: a circle, a polygon, or a row of equal holes (hull + normal).
    public sealed class Keepout
    {
        public double X, Y, R;        // circle
        public Geometry Geom;         // polygon or row hull; null for a circle
        public double[] Normal;       // row direction normal; null otherwise
        public bool IsCircle => Geom == null;
    }

    public sealed class Layout
    {
        public List<Polygon> Pockets = new();
        public Geometry Spokes;
        public double Area, Score, Symmetry = 1, Side, Angle, Ox, Oy;
        public List<string> Axes = new();
        public List<(double X, double Y, double R)> Circles = new(), EdgeCircles = new();
        public List<Keepout> Small = new();
        public IEnumerable<(double X, double Y, double R)> ArcCircles => Circles.Concat(EdgeCircles);
    }

    // Sketch entity: a line P->Q, or an arc P->Q about C (Ccw), radius R; Known = keep-out arc.
    public sealed class Ent
    {
        public bool Arc;
        public double[] P, Q, C;
        public bool Ccw, Known;
        public double R;
        public Ent Clone() => (Ent)MemberwiseClone();
    }

    public sealed class Drawing
    {
        public List<Ent> Ents;
        public List<double[]> Corners;   // sharp corners that get a 3D fillet
        public int Kept;                 // corner arcs left in the sketch
        public bool Fallback;            // drawn as a polyline
    }

    public static class Pockets
    {
        // OverlayNG: the robust overlay engine shapely 2 / GEOS uses. NTS's legacy default throws
        // TopologyException on near-degenerate edges that the lattice clipping produces.
        public static int MaxThreads = -1;   // -1 = all cores (tests can set 1)

        public static readonly GeometryFactory F = new NetTopologySuite.NtsGeometryServices(GeometryOverlay.NG).CreateGeometryFactory();

        // ------------------------------------------------------------------ helpers
        static BufferParameters BP(int quad, JoinStyle join = JoinStyle.Round, EndCapStyle cap = EndCapStyle.Round) =>
            new() { QuadrantSegments = quad, JoinStyle = join, EndCapStyle = cap, MitreLimit = 5.0 };

        public static Geometry Buf(Geometry g, double d, int quad = 16, JoinStyle join = JoinStyle.Round, EndCapStyle cap = EndCapStyle.Round) =>
            g.Buffer(d, BP(quad, join, cap));

        public static Polygon Disk(double x, double y, double r, int quad) => (Polygon)F.CreatePoint(new Coordinate(x, y)).Buffer(r, quad);

        public static List<Polygon> Parts(Geometry g)
        {
            var o = new List<Polygon>();
            if (g == null || g.IsEmpty) return o;
            if (g is Polygon p) { o.Add(p); return o; }
            for (int i = 0; i < g.NumGeometries; i++)
                if (g.GetGeometryN(i) is Polygon q && !q.IsEmpty) o.Add(q);
            return o;
        }

        public static Geometry Union(IEnumerable<Geometry> gs)
        {
            var l = gs.ToList();
            return l.Count == 0 ? F.CreatePolygon() : UnaryUnionOp.Union(l);
        }

        public static Polygon Orient(Polygon p) => p.Shell.IsCCW ? p : (Polygon)p.Reverse();

        static double Dist(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));
        static double[] Pt(Coordinate c) => new[] { c.X, c.Y };

        // (cx, cy, r) if the polygon is a circle, else null.
        public static (double, double, double)? AsCircle(Polygon poly, double tol = 0.02)
        {
            var c = poly.Centroid;
            var d = poly.ExteriorRing.Coordinates.Select(q => Math.Sqrt((q.X - c.X) * (q.X - c.X) + (q.Y - c.Y) * (q.Y - c.Y))).ToList();
            if (d.Count > 16 && d.Max() - d.Min() < tol) return (c.X, c.Y, d.Average());
            return null;
        }

        // Rows of >= minCount equal, collinear, closely spaced circles become one hull keep-out.
        static (List<Keepout> Rows, List<(double X, double Y, double R)> Singles) GroupRows(
            List<(double X, double Y, double R)> circles, double tol = 0.05, int minCount = 3, double maxGap = 12.0)
        {
            var left = Enumerable.Range(0, circles.Count).ToList();
            var rows = new List<Keepout>();
            while (true)
            {
                (List<int> Members, double[] N)? best = null;
                foreach (int a in left)
                    foreach (int b in left)
                    {
                        if (b <= a) continue;
                        var (x1, y1, r1) = circles[a];
                        var (x2, y2, r2) = circles[b];
                        if (Math.Abs(r1 - r2) > 0.01) continue;
                        double L = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
                        if (L < 1e-6) continue;
                        double dx = (x2 - x1) / L, dy = (y2 - y1) / L;
                        var onLine = left.Where(k => Math.Abs(circles[k].R - r1) <= 0.01 &&
                                                     Math.Abs((circles[k].X - x1) * dy - (circles[k].Y - y1) * dx) < tol)
                                         .OrderBy(k => (circles[k].X - x1) * dx + (circles[k].Y - y1) * dy).ToList();
                        var runs = new List<List<int>>();
                        var run = new List<int> { onLine[0] };
                        for (int i = 1; i < onLine.Count; i++)
                        {
                            int prev = onLine[i - 1], cur = onLine[i];
                            double gap = Math.Sqrt(Math.Pow(circles[cur].X - circles[prev].X, 2) + Math.Pow(circles[cur].Y - circles[prev].Y, 2)) - 2 * r1;
                            if (gap <= maxGap) run.Add(cur);
                            else { runs.Add(run); run = new List<int> { cur }; }
                        }
                        runs.Add(run);
                        foreach (var members in runs)
                            if (members.Count >= minCount && (best == null || members.Count > best.Value.Members.Count))
                                best = (members, new[] { -dy, dx });
                    }
                if (best == null) break;
                var (mem, n) = best.Value;
                var hull = Union(mem.Select(k => (Geometry)Disk(circles[k].X, circles[k].Y, circles[k].R, 32))).ConvexHull();
                rows.Add(new Keepout { Geom = hull, Normal = n });
                left = left.Where(k => !mem.Contains(k)).ToList();
            }
            return (rows, left.Select(k => circles[k]).ToList());
        }

        // Allowed region, exact keep-out circles, holes needing support, small keep-outs.
        static (Geometry Region, List<(double, double, double)> Circles, List<(double X, double Y, double R)> Anchors, List<Keepout> Small)
            Keepouts(Polygon outer, List<Polygon> holes, PocketSettings s, bool subtractSmallCircles)
        {
            Geometry region = Buf(outer, -s.EdgeMargin, join: JoinStyle.Mitre);
            var zones = new List<Geometry>();
            var circles = new List<(double, double, double)>();
            var anchors = new List<(double, double, double)>();
            var smallCircles = new List<(double X, double Y, double R)>();
            var smallPolys = new List<Keepout>();
            foreach (var h in holes)
            {
                bool big = h.Area > s.OpeningArea;
                double k = big ? s.OpeningMargin : s.HoleMargin;
                var c = AsCircle(h);
                if (c is var (cx, cy, cr))
                {
                    double R = cr + k;
                    if (big || subtractSmallCircles) { zones.Add(Disk(cx, cy, R, 64)); circles.Add((cx, cy, R)); }
                    else smallCircles.Add((cx, cy, R));
                    if (!big) anchors.Add((cx, cy, R));
                }
                else
                {
                    if (big || subtractSmallCircles) zones.Add(Buf(h, k, 32));
                    else smallPolys.Add(new Keepout { Geom = Buf(h, k, 32) });
                    if (!big) { var cc = h.Centroid; anchors.Add((cc.X, cc.Y, Math.Sqrt(h.Area / Math.PI) + k)); }
                }
            }
            if (zones.Count > 0) region = region.Difference(Union(zones));
            var small = new List<Keepout>();
            if (smallCircles.Count > 0 || smallPolys.Count > 0)
            {
                var (rows, singles) = GroupRows(smallCircles, maxGap: s.MinWidth);
                small.AddRange(rows);
                small.AddRange(singles.Select(t => new Keepout { X = t.X, Y = t.Y, R = t.R }));
                small.AddRange(smallPolys);
            }
            return (region, circles, anchors, small);
        }

        // Triangular lattice (cells, nodes), rotated about (cx, cy).
        static (List<Polygon> Cells, List<(double X, double Y)> Nodes) Lattice(Envelope b, double side, double angleDeg,
            double ox, double oy, double cx, double cy)
        {
            double h = side * Math.Sqrt(3) / 2;
            double R = Math.Sqrt(b.Width * b.Width + b.Height * b.Height) / 2 + 2 * side;
            int n = (int)(R / side) + 2, m = (int)(R / h) + 2;
            double ca = Math.Cos(angleDeg * Math.PI / 180), sa = Math.Sin(angleDeg * Math.PI / 180);
            Coordinate P(int i, int j)
            {
                double x = ox + i * side + j * side / 2, y = oy + j * h;
                return new Coordinate(cx + x * ca - y * sa, cy + x * sa + y * ca);
            }
            var cells = new List<Polygon>();
            var nodes = new List<(double, double)>();
            for (int j = -m; j <= m; j++)
                for (int i = -n - m; i <= n + m; i++)
                {
                    var a = P(i, j);
                    if (Math.Abs(a.X - cx) > R + side || Math.Abs(a.Y - cy) > R + side) continue;
                    nodes.Add((a.X, a.Y));
                    Coordinate bb = P(i + 1, j), c = P(i, j + 1), d = P(i + 1, j + 1);
                    cells.Add(F.CreatePolygon(new[] { a, bb, c, a.Copy() }));
                    cells.Add(F.CreatePolygon(new[] { bb.Copy(), d, c.Copy(), bb.Copy() }));
                }
            return (cells, nodes);
        }

        // Strips from each hole to its nearest lattice nodes, spread at least 75 deg apart.
        static Geometry Spokes(List<(double X, double Y, double R)> anchors, List<(double X, double Y)> nodes, Polygon outer, double side, PocketSettings s)
        {
            if (anchors.Count == 0) return null;
            var inside = PreparedGeometryFactory.Prepare(outer);
            var ins = nodes.Where(q => inside.Contains(F.CreatePoint(new Coordinate(q.X, q.Y)))).ToList();
            var strips = new List<Geometry>();
            foreach (var (hx, hy, rk) in anchors)
            {
                var chosen = new List<double>();
                foreach (var (nx, ny) in ins.OrderBy(q => Math.Sqrt((q.X - hx) * (q.X - hx) + (q.Y - hy) * (q.Y - hy))))
                {
                    double d = Math.Sqrt((nx - hx) * (nx - hx) + (ny - hy) * (ny - hy));
                    if (d > 1.6 * side + rk) break;
                    double ang = Math.Atan2(ny - hy, nx - hx);
                    if (chosen.Any(a => Math.Abs(Mod(ang - a + Math.PI, 2 * Math.PI) - Math.PI) < 75 * Math.PI / 180)) continue;
                    chosen.Add(ang);
                    if (d > rk * 0.8)
                        strips.Add(Buf(F.CreateLineString(new[] { new Coordinate(hx, hy), new Coordinate(nx, ny) }), s.Web / 2, cap: EndCapStyle.Flat));
                    if (chosen.Count >= s.SpokesPerHole) break;
                }
            }
            return strips.Count > 0 ? Union(strips) : null;
        }

        static double Mod(double a, double m) => ((a % m) + m) % m;   // Python's %

        // {x : side * (n.x - bound) >= 0} as a big quad.
        static Polygon HalfPlane(double[] n, double bound, int side, double L = 1e5)
        {
            double nx = n[0], ny = n[1], tx = -ny, ty = nx, bx = nx * bound, by = ny * bound, far = side * L;
            var a = new Coordinate(bx + tx * L, by + ty * L);
            return F.CreatePolygon(new[]
            {
                a, new Coordinate(bx - tx * L, by - ty * L),
                new Coordinate(bx - tx * L + nx * far, by - ty * L + ny * far),
                new Coordinate(bx + tx * L + nx * far, by + ty * L + ny * far), a.Copy(),
            });
        }

        // Half-planes that clear keep-out k, or null when k doesn't touch poly.
        static List<(double[] N, int Side, double Bound)> TrimOptions(Geometry poly, Keepout k, List<double[]> normals)
        {
            IEnumerable<Coordinate> pts;
            List<double[]> dirs;
            if (k.IsCircle)
            {
                if (poly.Distance(F.CreatePoint(new Coordinate(k.X, k.Y))) >= k.R - 1e-9) return null;
                var o = new List<(double[], int, double)>();
                foreach (var n in normals)
                    foreach (int side in new[] { -1, 1 })
                        o.Add((n, side, n[0] * k.X + n[1] * k.Y + side * k.R));
                return o;
            }
            if (poly.Intersection(k.Geom).Area < 1e-6) return null;
            pts = ((Polygon)k.Geom).ExteriorRing.Coordinates;
            dirs = k.Normal != null ? normals.Append(k.Normal).ToList() : normals;
            var outp = new List<(double[], int, double)>();
            foreach (var n in dirs)
            {
                var proj = pts.Select(p => n[0] * p.X + n[1] * p.Y).ToList();
                outp.Add((n, -1, proj.Min()));
                outp.Add((n, 1, proj.Max()));
            }
            return outp;
        }

        // Convex polygon (no holes) cut by a straight line, keeping {x : side * (n.x - bound) >= 0}:
        // Sutherland-Hodgman, exact for convex input. Null when poly isn't a convex hole-free polygon
        // (the caller falls back to a general overlay); an empty polygon when nothing is kept.
        static Polygon ClipConvex(Geometry poly, double[] n, double bound, int side)
        {
            if (poly is not Polygon p || p.NumInteriorRings > 0) return null;
            var c = p.Shell.Coordinates;
            int m = c.Length - 1;
            if (m < 3) return null;
            double turn = 0;
            for (int i = 0; i < m; i++)   // convex: every turn the same way
            {
                Coordinate a = c[i], b = c[(i + 1) % m], d = c[(i + 2) % m];
                double cr = (b.X - a.X) * (d.Y - b.Y) - (b.Y - a.Y) * (d.X - b.X);
                if (Math.Abs(cr) < 1e-12) continue;
                if (turn == 0) turn = Math.Sign(cr);
                else if (Math.Sign(cr) != turn) return null;
            }
            double F0(Coordinate q) => side * (n[0] * q.X + n[1] * q.Y - bound);
            var outp = new List<Coordinate>();
            for (int i = 0; i < m; i++)
            {
                Coordinate a = c[i], b = c[i + 1];
                double fa = F0(a), fb = F0(b);
                if (fa >= 0) outp.Add(a.Copy());
                if ((fa >= 0) != (fb >= 0))
                {
                    double t = fa / (fa - fb);
                    outp.Add(new Coordinate(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                }
            }
            for (int i = outp.Count - 1; i > 0; i--)   // drop repeated points
                if (outp[i].Equals2D(outp[i - 1], 1e-12)) outp.RemoveAt(i);
            if (outp.Count > 1 && outp[0].Equals2D(outp[^1], 1e-12)) outp.RemoveAt(outp.Count - 1);
            if (outp.Count < 3) return F.CreatePolygon();
            outp.Add(outp[0].Copy());
            var r = F.CreatePolygon(outp.ToArray());
            return r.Area > 1e-12 ? r : F.CreatePolygon();
        }

        static Geometry TrimOnce(Geometry poly, Keepout k, List<double[]> normals)
        {
            var opts = TrimOptions(poly, k, normals);
            if (opts == null) return poly;
            // half-planes just big enough to cover the pocket: 1e5-long ones push OverlayNG into slow paths
            var env = poly.EnvelopeInternal;
            double reach = 2 * (Math.Sqrt(env.Width * env.Width + env.Height * env.Height) + Math.Abs(env.Centre.X) + Math.Abs(env.Centre.Y)) + 10;
            Polygon best = null;
            foreach (var (n, side, bound) in opts)
            {
                var fast = ClipConvex(poly, n, bound, side);   // convex pockets: exact line cut, no overlay
                var parts = fast != null ? Parts(fast) : Parts(poly.Intersection(HalfPlane(n, bound, side, reach)));
                if (parts.Count == 0) continue;
                var cand = parts.OrderByDescending(g => g.Area).First();
                if (best == null || cand.Area > best.Area) best = cand;
            }
            return best ?? (Geometry)F.CreatePolygon();
        }

        static IEnumerable<List<T>> Permutations<T>(List<T> items)
        {
            if (items.Count <= 1) { yield return new List<T>(items); yield break; }
            for (int i = 0; i < items.Count; i++)
            {
                var rest = items.Where((_, j) => j != i).ToList();
                foreach (var p in Permutations(rest)) { p.Insert(0, items[i]); yield return p; }
            }
        }

        // Cut a pocket back from each intruding keep-out with one straight line along a lattice
        // direction (or along a row of holes), keeping the larger side. Every order is tried
        // when up to maxPerm keep-outs touch one pocket.
        static Geometry TrimStraight(Geometry poly, List<Keepout> small, List<double[]> normals, double radius, double minWidth, int maxPerm = 4)
        {
            var hits = small.Where(k => TrimOptions(poly, k, normals) != null).ToList();
            if (hits.Count == 0) return poly;
            double Usable(Geometry g)
            {
                if (g.IsEmpty) return 0;
                if (radius == 0) return g.Area;
                double tot = 0;
                foreach (var ep in Parts(Buf(g, -radius)))
                    if (!Buf(ep, -Math.Max(minWidth / 2 - radius, 0)).IsEmpty) tot += Buf(ep, radius).Area;
                return tot;
            }
            Geometry Where(Keepout k) => k.IsCircle ? F.CreatePoint(new Coordinate(k.X, k.Y)) : k.Geom;
            var orders = new List<List<Keepout>> { hits.OrderBy(k => poly.Distance(Where(k))).ToList() };
            if (hits.Count <= maxPerm) orders.AddRange(Permutations(hits));
            Geometry best = null;
            double bestU = -1;
            foreach (var order in orders)
            {
                var cur = poly;
                foreach (var k in order)
                {
                    if (cur.IsEmpty) break;
                    cur = TrimOnce(cur, k, normals);
                }
                double u = Usable(cur);
                if (u > bestU) { best = cur; bestU = u; }
            }
            return best ?? F.CreatePolygon();
        }

        // Rounded pockets: cell shrunk by half a web, clipped, opened by the corner radius.
        static List<Polygon> PocketsFor(Geometry region, List<Polygon> cells, PocketSettings s, List<Keepout> small, List<double[]> normals)
        {
            double r = s.CornerRadius;
            var regionP = PreparedGeometryFactory.Prepare(region);
            var outp = new List<Polygon>();
            foreach (var cell in cells)
            {
                if (!regionP.Intersects(cell)) continue;
                var inset = Inset(cell, s.Web / 2);
                if (inset == null) continue;
                var q = regionP.Contains(inset) ? inset : inset.Intersection(region);   // most cells lie wholly inside
                foreach (var p0 in Parts(q))
                {
                    Geometry part = p0;
                    if (small != null && small.Count > 0)
                    {
                        part = TrimStraight(part, small, normals, r, s.MinWidth);
                        if (part.IsEmpty) continue;
                    }
                    foreach (var ep in Parts(Buf(part, -r, 16)))
                    {
                        if (Buf(ep, -(s.MinWidth / 2 - r)).IsEmpty) continue;
                        foreach (var rounded in Parts(Buf(ep, r, 32)))
                            if (rounded.Area >= s.MinArea) outp.Add(Orient(rounded));
                    }
                }
            }
            return outp;
        }

        // A lattice triangle shrunk by d on every side: the same triangle scaled about its incenter
        // (what a mitred inward buffer gives, without the buffer). Null when nothing is left.
        static Polygon Inset(Polygon tri, double d)
        {
            var c = tri.Shell.Coordinates;
            Coordinate a = c[0], b = c[1], e = c[2];
            double la = b.Distance(e), lb = e.Distance(a), lc = a.Distance(b), p = la + lb + lc;
            double rin = 2 * tri.Area / p;
            if (d >= rin) return null;
            double ix = (la * a.X + lb * b.X + lc * e.X) / p, iy = (la * a.Y + lb * b.Y + lc * e.Y) / p, k = (rin - d) / rin;
            Coordinate S(Coordinate q) => new(ix + (q.X - ix) * k, iy + (q.Y - iy) * k);
            var s0 = S(a);
            return F.CreatePolygon(new[] { s0, S(b), S(e), s0.Copy() });
        }

        static double[] DefaultSizes(Polygon outer)
        {
            var e = outer.EnvelopeInternal;
            double lim = Math.Min(e.Width, e.Height) / 2.5;
            var sizes = new double[] { 35, 45, 55, 65, 75, 90 }.Where(x => x <= lim).ToArray();
            return sizes.Length > 0 ? sizes : new[] { Math.Max(20.0, lim) };
        }

        static Geometry Mirror(Geometry g, string axis, double cx, double cy) =>
            AffineTransformation.ScaleInstance(axis == "x" ? -1 : 1, axis == "x" ? 1 : -1, cx, cy).Transform(g);

        // Axes ("x" = left/right, "y" = top/bottom) the plate itself is symmetric about.
        static (List<string> Axes, double Cx, double Cy) MirrorAxes(Polygon outer, List<Polygon> holes, double tol = 0.97)
        {
            var e = outer.EnvelopeInternal;
            double cx = (e.MinX + e.MaxX) / 2, cy = (e.MinY + e.MaxY) / 2;
            Geometry plate = holes.Count > 0 ? outer.Difference(Union(holes)) : outer;
            var axes = new List<string>();
            foreach (var a in new[] { "x", "y" })
                if (plate.Intersection(Mirror(plate, a, cx, cy)).Area / plate.Area >= tol) axes.Add(a);
            return (axes, cx, cy);
        }

        // Share of the pocket area that its mirror image covers. Pockets never overlap (webs keep them
        // apart), so this is a sum over nearby pocket pairs: no union of the whole layout needed.
        static double SymmetryOf(List<Polygon> pockets, List<string> axes, double cx, double cy)
        {
            if (axes.Count == 0 || pockets.Count == 0) return 1.0;
            double total = pockets.Sum(p => p.Area);
            var index = new NetTopologySuite.Index.Strtree.STRtree<Polygon>();
            foreach (var p in pockets) index.Insert(p.EnvelopeInternal, p);
            return axes.Max(a =>
            {
                double shared = 0;
                foreach (var p in pockets)
                {
                    var m = Mirror(p, a, cx, cy);
                    foreach (var q in index.Query(m.EnvelopeInternal)) shared += m.Intersection(q).Area;
                }
                return shared / total;
            });
        }

        const double MirrorTol = 0.01;   // mm: mirrored pockets may miss the region/keep-outs by float noise, no more

        static bool HitsKeepout(Geometry poly, Keepout k) => k.IsCircle
            ? poly.Distance(F.CreatePoint(new Coordinate(k.X, k.Y))) < k.R - MirrorTol
            : poly.Intersection(k.Geom).Area > MirrorTol;

        // Exactly mirrored pockets for a plate symmetric about `axis` ("x": left/right). Pockets are
        // trimmed one at a time, so small asymmetries in the holes (and ties between equally good
        // trims) leave mirrored pairs looking different. Keep one half and mirror it; pockets on the
        // axis are cut to their symmetric core and re-rounded. Where a mirrored pocket doesn't fit (a
        // hole that isn't mirrored), the other side keeps the pockets the planner made there. Both
        // halves are tried as the source; the one that removes more wins. (= pocketing._mirror_pockets)
        static List<Polygon> MirrorPockets(List<Polygon> pockets, string axis, double cx, double cy, Geometry region, List<Keepout> small, PocketSettings s)
        {
            double c = axis == "x" ? cx : cy;
            Polygon M(Polygon g) => Orient((Polygon)Mirror(g, axis, cx, cy));
            bool Crosses(Geometry g) { var e = g.EnvelopeInternal; return axis == "x" ? e.MinX < c && c < e.MaxX : e.MinY < c && c < e.MaxY; }
            double Off(Geometry g) => (axis == "x" ? g.Centroid.X : g.Centroid.Y) - c;
            var room = PreparedGeometryFactory.Prepare(Buf(region, MirrorTol));
            double r = s.CornerRadius;
            var mid = new List<Polygon>();
            foreach (var p in pockets.Where(Crosses))
                foreach (var ep in Parts(Buf(p.Intersection(M(p)), -r, 16)))
                {
                    if (Buf(ep, -(s.MinWidth / 2 - r)).IsEmpty) continue;
                    foreach (var q in Parts(Buf(ep, r, 32)))
                        if (q.Area >= s.MinArea) mid.Add(Orient(q));
                }
            List<Polygon> best = pockets;
            double bestArea = -1;
            foreach (int sign in new[] { -1, 1 })
            {
                var outp = new List<Polygon>(mid);
                var mirrored = new List<Polygon>();
                foreach (var p in pockets)
                {
                    if (Crosses(p) || sign * Off(p) <= 0) continue;
                    outp.Add(p);
                    var m = M(p);
                    if (room.Contains(m) && !small.Any(k => HitsKeepout(m, k))) mirrored.Add(m);
                }
                outp.AddRange(mirrored);
                // the other half keeps its own pockets wherever no mirrored one landed
                outp.AddRange(pockets.Where(q => !Crosses(q) && sign * Off(q) < 0 && !mirrored.Any(m => q.Intersects(m))));
                double area = outp.Sum(p => p.Area);
                if (area > bestArea + 1e-9) { best = outp; bestArea = area; }
            }
            return best;
        }

        // Search lattice size / rotation / offset. Candidates are scored on removed area; the best
        // few are re-ranked to favour layouts that share the plate's own mirror symmetry. On a
        // symmetric plate every candidate is mirrored before it is scored, so the pick is the best
        // mirrored layout, not the best raw one that then loses pockets to mirroring.
        public static Layout MakeLayout(Polygon outer, List<Polygon> holes, PocketSettings s,
            List<(double X, double Y, double R)> outerArcs, double symmetryWeight = 0.6, int finalists = 16)
        {
            var (baseRegion, circles, anchors, small) = Keepouts(outer, holes, s, !s.Uniform);
            var (axes, mx, my) = MirrorAxes(outer, holes);
            var c = outer.Centroid;
            double cx = axes.Count > 0 ? mx : c.X, cy = axes.Count > 0 ? my : c.Y;  // lattice through the symmetry centre
            var jobs = new List<(double Side, double Angle, double Ox, double Oy)>();
            foreach (double side in s.CellSizes ?? DefaultSizes(outer))
            {
                double h = side * Math.Sqrt(3) / 2;
                foreach (double angle in s.Angles ?? new double[] { 0, 30 })
                    foreach (double ox in new[] { 0, side / 2, side / 4 })
                        foreach (double oy in new[] { 0, h / 3, h / 2, 2 * h / 3 })
                            jobs.Add((side, angle, ox, oy));
            }
            var cands = new Layout[jobs.Count];
            var env = outer.EnvelopeInternal;
            Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = MaxThreads }, i =>   // independent candidates: every core
            {
                var (side, angle, ox, oy) = jobs[i];
                var (cells, nodes) = Lattice(env, side, angle, ox, oy, cx, cy);
                var L = new Layout { Side = side, Angle = angle, Ox = ox, Oy = oy };
                Geometry allowed = baseRegion;
                if (s.Uniform)
                {
                    var normals = new[] { 0.0, 60, 120 }.Select(a => new[] { Math.Cos((angle + a + 90) * Math.PI / 180), Math.Sin((angle + a + 90) * Math.PI / 180) }).ToList();
                    L.Pockets = PocketsFor(baseRegion, cells, s, small, normals);
                }
                else
                {
                    L.Spokes = Spokes(anchors, nodes, outer, side, s);
                    if (L.Spokes != null) allowed = baseRegion.Difference(L.Spokes);
                    L.Pockets = PocketsFor(allowed, cells, s, null, null);
                }
                foreach (var axis in axes) L.Pockets = MirrorPockets(L.Pockets, axis, mx, my, allowed, small, s);
                L.Area = L.Pockets.Sum(p => p.Area);
                L.Score = L.Area - s.PocketPenalty * L.Pockets.Count;
                cands[i] = L;
            });
            var top = cands.Select((L, i) => (L, i)).OrderByDescending(t => t.L.Score).ThenBy(t => t.i).Take(finalists).Select(t => t.L).ToList();
            Parallel.ForEach(top, L => L.Symmetry = SymmetryOf(L.Pockets, axes, mx, my));
            var best = top.OrderByDescending(L => L.Score * ((1 - symmetryWeight) + symmetryWeight * L.Symmetry)).First();
            best.Axes = axes;
            best.Circles = circles;
            // A pocket edge along a curved plate edge is that arc offset by edge_margin (inward for a
            // convex edge, outward for a notch); listing both lets RingEntities draw a real arc.
            best.EdgeCircles = outerArcs.SelectMany(a => new[] { -s.EdgeMargin, s.EdgeMargin }.Where(d => a.R + d > 0).Select(d => (a.X, a.Y, a.R + d))).ToList();
            best.Small = small;
            return best;
        }

        // ---------------------------------------------------------- outline -> sketch entities
        static double Ang(double[] c, double[] q) => Math.Atan2(q[1] - c[1], q[0] - c[0]);

        static (double X, double Y, double R)? Circle3(double[] p1, double[] p2, double[] p3)
        {
            double ax = p1[0], ay = p1[1], bx = p2[0], by = p2[1], cx = p3[0], cy = p3[1];
            double d = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
            if (Math.Abs(d) < 1e-12) return null;
            double ux = ((ax * ax + ay * ay) * (by - cy) + (bx * bx + by * by) * (cy - ay) + (cx * cx + cy * cy) * (ay - by)) / d;
            double uy = ((ax * ax + ay * ay) * (cx - bx) + (bx * bx + by * by) * (ax - cx) + (cx * cx + cy * cy) * (bx - ax)) / d;
            return (ux, uy, Math.Sqrt((ax - ux) * (ax - ux) + (ay - uy) * (ay - uy)));
        }

        static double[] CenterFromChord(double[] p, double[] q, double r, double[] near)
        {
            double mx = (p[0] + q[0]) / 2, my = (p[1] + q[1]) / 2, dx = q[0] - p[0], dy = q[1] - p[1];
            double half = Math.Sqrt(dx * dx + dy * dy) / 2;
            if (half < 1e-12 || half > r) return null;
            double h = Math.Sqrt(Math.Max(r * r - half * half, 0));
            double ux = -dy / (2 * half), uy = dx / (2 * half);
            var c1 = new[] { mx + ux * h, my + uy * h };
            var c2 = new[] { mx - ux * h, my - uy * h };
            return Dist(c1, near) <= Dist(c2, near) ? c1 : c2;
        }

        // Primitive under an entity: a line (point, unit dir) or a known circle (centre, R).
        sealed class Prim { public bool Line; public double[] P, D; public double R; }

        static Prim PrimOf(Ent e)
        {
            if (!e.Arc)
            {
                double L = Dist(e.P, e.Q);
                return L < 1e-9 ? null : new Prim { Line = true, P = e.P, D = new[] { (e.Q[0] - e.P[0]) / L, (e.Q[1] - e.P[1]) / L } };
            }
            return e.Known ? new Prim { P = e.C, R = e.R } : null;
        }

        static (double[] P, double[] D) OffsetLine(Prim pr, double r, double[] toward)
        {
            double nx = -pr.D[1], ny = pr.D[0];
            double side = (toward[0] - pr.P[0]) * nx + (toward[1] - pr.P[1]) * ny >= 0 ? 1 : -1;
            return (new[] { pr.P[0] + nx * r * side, pr.P[1] + ny * r * side }, pr.D);
        }

        static List<double[]> LineLine(double[] p1, double[] d1, double[] p2, double[] d2)
        {
            double den = d1[0] * d2[1] - d1[1] * d2[0];
            if (Math.Abs(den) < 1e-12) return new();
            double t = ((p2[0] - p1[0]) * d2[1] - (p2[1] - p1[1]) * d2[0]) / den;
            return new() { new[] { p1[0] + d1[0] * t, p1[1] + d1[1] * t } };
        }

        static List<double[]> LineCircle(double[] p, double[] d, double[] c, double R)
        {
            double fx = p[0] - c[0], fy = p[1] - c[1], bb = fx * d[0] + fy * d[1];
            double disc = bb * bb - (fx * fx + fy * fy - R * R);
            if (disc < 0) return new();
            double sq = Math.Sqrt(disc);
            return new[] { -bb - sq, -bb + sq }.Select(t => new[] { p[0] + d[0] * t, p[1] + d[1] * t }).ToList();
        }

        static List<double[]> CircleCircle(double[] c1, double r1, double[] c2, double r2)
        {
            double dx = c2[0] - c1[0], dy = c2[1] - c1[1], D = Math.Sqrt(dx * dx + dy * dy);
            if (D < 1e-12 || D > r1 + r2 || D < Math.Abs(r1 - r2)) return new();
            double a = (r1 * r1 - r2 * r2 + D * D) / (2 * D), h = Math.Sqrt(Math.Max(r1 * r1 - a * a, 0));
            double mx = c1[0] + a * dx / D, my = c1[1] + a * dy / D;
            return new() { new[] { mx - h * dy / D, my + h * dx / D }, new[] { mx + h * dy / D, my - h * dx / D } };
        }

        static List<double[]> Intersections(Prim a, Prim b)
        {
            if (a.Line && b.Line) return LineLine(a.P, a.D, b.P, b.D);
            if (a.Line || b.Line) { var (l, c) = a.Line ? (a, b) : (b, a); return LineCircle(l.P, l.D, c.P, c.R); }
            return CircleCircle(a.P, a.R, b.P, b.R);
        }

        static double[] TangentPoint(Prim pr, double[] ctr)
        {
            if (pr.Line)
            {
                double t = (ctr[0] - pr.P[0]) * pr.D[0] + (ctr[1] - pr.P[1]) * pr.D[1];
                return new[] { pr.P[0] + pr.D[0] * t, pr.P[1] + pr.D[1] * t };
            }
            double d = Dist(ctr, pr.P);
            return new[] { pr.P[0] + (ctr[0] - pr.P[0]) * pr.R / d, pr.P[1] + (ctr[1] - pr.P[1]) * pr.R / d };
        }

        // Centre of a radius-r fillet tangent to both primitives, near `approx`.
        static double[] ExactFillet(Prim a, Prim b, double r, double[] approx)
        {
            double Grow(Prim p) => Dist(approx, p.P) > p.R ? p.R + r : p.R - r;
            List<double[]> cands;
            if (a.Line && b.Line)
            {
                var (o1, d1) = OffsetLine(a, r, approx);
                var (o2, d2) = OffsetLine(b, r, approx);
                cands = LineLine(o1, d1, o2, d2);
            }
            else if (a.Line || b.Line)
            {
                var (l, c) = a.Line ? (a, b) : (b, a);
                var (o, d) = OffsetLine(l, r, approx);
                cands = LineCircle(o, d, c.P, Grow(c));
            }
            else cands = CircleCircle(a.P, Grow(a), b.P, Grow(b));
            return cands.Where(q => Dist(q, approx) < 0.5).OrderBy(q => Dist(q, approx)).FirstOrDefault();
        }

        // Rounded ring -> lines and arcs. Arcs are only accepted for radii known to exist:
        // keep-out circles (Known) and the corner radius. Then keep-out arcs are snapped onto
        // their circle and every corner arc is re-solved to be exactly tangent to its neighbours.
        static List<Ent> RingEntities(Coordinate[] coords, List<(double X, double Y, double R)> circles, double filletR, double tol = 0.02)
        {
            var pts = new List<double[]>();
            foreach (var c in coords.Take(coords.Length - 1))
                if (pts.Count == 0 || Dist(pts[^1], Pt(c)) > 1e-4) pts.Add(Pt(c));
            if (pts.Count > 1 && Dist(pts[0], pts[^1]) <= 1e-4) pts.RemoveAt(pts.Count - 1);
            int n0 = pts.Count;
            int kStart = Enumerable.Range(0, n0).OrderByDescending(i => Dist(pts[i], pts[(i + 1) % n0])).First();
            pts = pts.Skip(kStart).Concat(pts.Take(kStart)).ToList();
            pts.Add(pts[0]);
            int N = pts.Count;

            (double[] C, double R, bool Known)? Match(List<double[]> run)
            {
                foreach (var (cx, cy, R) in circles)
                    if (run.All(p => Math.Abs(Math.Sqrt((p[0] - cx) * (p[0] - cx) + (p[1] - cy) * (p[1] - cy)) - R) < tol))
                        return (new[] { cx, cy }, R, true);
                var c = Circle3(run[0], run[run.Count / 2], run[^1]);
                if (c is var (x, y, cr) && Math.Abs(cr - filletR) < tol &&
                    run.All(p => Math.Abs(Math.Sqrt((p[0] - x) * (p[0] - x) + (p[1] - y) * (p[1] - y)) - filletR) < tol))
                    return (new[] { x, y }, filletR, false);
                return null;
            }

            var ents = new List<Ent>();
            int i = 0;
            while (i < N - 1)
            {
                (int J, (double[] C, double R, bool Known) M)? best = null;
                for (int j = i + 2; j < N; j++)
                {
                    var m = Match(pts.GetRange(i, j - i + 1));
                    if (m == null) break;
                    best = (j, m.Value);
                }
                if (best is var (bj, (ctr0, R0, known)))
                {
                    var run = pts.GetRange(i, bj - i + 1);
                    var ctr = known ? ctr0 : CenterFromChord(run[0], run[^1], R0, ctr0) ?? ctr0;
                    double a0 = Ang(ctr, run[0]), am = Ang(ctr, run[run.Count / 2]), a1 = Ang(ctr, run[^1]);
                    bool ccw = Mod(am - a0, 2 * Math.PI) < Mod(a1 - a0, 2 * Math.PI);
                    ents.Add(new Ent { Arc = true, P = run[0], Q = run[^1], C = ctr, Ccw = ccw, R = R0, Known = known });
                    i = bj;
                    continue;
                }
                double[] a = pts[i], b = pts[i + 1];
                if (ents.Count > 0 && !ents[^1].Arc)
                {
                    var last = ents[^1];
                    double v1x = last.Q[0] - last.P[0], v1y = last.Q[1] - last.P[1], v2x = b[0] - a[0], v2y = b[1] - a[1];
                    if (Math.Abs(v1x * v2y - v1y * v2x) < 1e-5 * Math.Sqrt(v1x * v1x + v1y * v1y) * Math.Sqrt(v2x * v2x + v2y * v2y))
                    {
                        last.Q = b;
                        i++;
                        continue;
                    }
                }
                ents.Add(new Ent { P = a, Q = b });
                i++;
            }

            int n = ents.Count;
            for (int k = 0; k < n; k++)   // snap keep-out arcs onto their circle
            {
                var e = ents[k];
                if (!e.Arc || !e.Known) continue;
                foreach (bool start in new[] { true, false })
                {
                    var p = start ? e.P : e.Q;
                    double d = Dist(p, e.C);
                    var q = new[] { e.C[0] + (p[0] - e.C[0]) * e.R / d, e.C[1] + (p[1] - e.C[1]) * e.R / d };
                    if (start) { e.P = q; ents[(k - 1 + n) % n].Q = q; }
                    else { e.Q = q; ents[(k + 1) % n].P = q; }
                }
            }
            for (int k = 0; k < n; k++)   // exact tangent corner fillets
            {
                var e = ents[k];
                if (!e.Arc || e.Known) continue;
                Ent a = ents[(k - 1 + n) % n], b = ents[(k + 1) % n];
                Prim pa = PrimOf(a), pb = PrimOf(b);
                var ctr = pa != null && pb != null ? ExactFillet(pa, pb, e.R, e.C) : null;
                if (ctr != null)
                {
                    double[] ta = TangentPoint(pa, ctr), tb = TangentPoint(pb, ctr);
                    e.C = ctr; e.P = ta; e.Q = tb;
                    a.Q = ta; b.P = tb;
                }
            }
            return ents;
        }

        // Replace corner arcs by the sharp corner of their neighbours (when both neighbours are
        // exact primitives and the corner isn't too acute for a 3D fillet).
        static (List<Ent> Ents, List<double[]> Corners) Unfillet(List<Ent> src, double maxSetbackFactor = 3.0)
        {
            var ents = src.Select(e => e.Clone()).ToList();
            var corners = new List<double[]>();
            int k = 0;
            while (k < ents.Count)
            {
                var e = ents[k];
                int n = ents.Count;
                if (e.Arc && !e.Known && n >= 3)
                {
                    Ent a = ents[(k - 1 + n) % n], b = ents[(k + 1) % n];
                    Prim pa = PrimOf(a), pb = PrimOf(b);
                    if (pa != null && pb != null)
                    {
                        double midAng = Ang(e.C, e.P) + Mod(Ang(e.C, e.Q) - Ang(e.C, e.P), 2 * Math.PI) / 2;
                        var mid = new[] { e.C[0] + e.R * Math.Cos(midAng), e.C[1] + e.R * Math.Sin(midAng) };
                        var cands = Intersections(pa, pb);
                        if (cands.Count > 0)
                        {
                            var corner = cands.OrderBy(q => Dist(q, mid)).First();
                            if (Math.Max(Dist(corner, e.P), Dist(corner, e.Q)) <= maxSetbackFactor * e.R)
                            {
                                a.Q = corner; b.P = corner;
                                ents.RemoveAt(k);
                                corners.Add(corner);
                                continue;
                            }
                        }
                    }
                }
                k++;
            }
            return (ents, corners);
        }

        static Polygon ToPolygon(List<Ent> ents, double stepDeg = 0.5)
        {
            var pts = new List<double[]>();
            foreach (var e in ents)
            {
                if (!e.Arc) { pts.Add(e.P); pts.Add(e.Q); continue; }
                double r = Dist(e.P, e.C), a0 = Ang(e.C, e.P);
                double sweep = Mod(Ang(e.C, e.Q) - a0, 2 * Math.PI);
                if (!e.Ccw) sweep -= 2 * Math.PI;
                int k = Math.Max(2, (int)(Math.Abs(sweep * 180 / Math.PI) / stepDeg));
                for (int t = 0; t <= k; t++)
                    pts.Add(t == 0 ? e.P : t == k ? e.Q : new[] { e.C[0] + r * Math.Cos(a0 + sweep * t / k), e.C[1] + r * Math.Sin(a0 + sweep * t / k) });
            }
            var clean = new List<Coordinate>();
            foreach (var q in pts)
                if (clean.Count == 0 || Math.Sqrt(Math.Pow(clean[^1].X - q[0], 2) + Math.Pow(clean[^1].Y - q[1], 2)) > 1e-9)
                    clean.Add(new Coordinate(q[0], q[1]));
            if (!clean[0].Equals2D(clean[^1])) clean.Add(clean[0].Copy());
            return clean.Count >= 4 ? F.CreatePolygon(clean.ToArray()) : F.CreatePolygon();
        }

        // Approximate the 3D-filleted result in 2D (verification only).
        static Geometry RoundCornersPreview(List<Ent> sharp, List<double[]> corners, double r)
        {
            var poly = ToPolygon(sharp, 0.25);
            if (corners.Count == 0) return poly;
            var cut = Union(corners.Select(c => (Geometry)Disk(c[0], c[1], r * 4, 16)));
            var roundedLocal = Buf(Buf(poly, -r, 32), r, 32);
            return poly.Difference(cut).Union(roundedLocal.Intersection(cut));
        }

        public static Drawing PocketDrawing(Polygon rounded, List<(double X, double Y, double R)> circles, double radius)
        {
            var ring = rounded.ExteriorRing;
            var ents = RingEntities(ring.Coordinates, circles, radius);
            var q = ToPolygon(ents, 0.25);
            if (q.IsValid && !q.IsEmpty && DiscreteHausdorffDistance.Distance(ring, q.ExteriorRing) <= 0.05)
            {
                var (sharp, corners) = Unfillet(ents);
                var sp = ToPolygon(sharp, 0.25);
                if (sp.IsValid && !sp.IsEmpty && Buf(sp, 0.02).Contains(rounded))
                {
                    var check = RoundCornersPreview(sharp, corners, radius);
                    if (check.SymmetricDifference(rounded).Area < 0.01 * rounded.Area + 1.0)
                        return new Drawing { Ents = sharp, Corners = corners, Kept = sharp.Count(e => e.Arc && !e.Known) };
                }
                // sharpening didn't check out: draw the rounded outline as-is
                return new Drawing { Ents = ents, Corners = new(), Kept = ents.Count };
            }
            var simple = Orient((Polygon)TopologyPreservingSimplifier.Simplify(F.CreatePolygon(ring.Coordinates), 0.005));
            var c = simple.ExteriorRing.Coordinates;
            return new Drawing
            {
                Ents = Enumerable.Range(0, c.Length - 1).Select(t => new Ent { P = Pt(c[t]), Q = Pt(c[t + 1]) }).ToList(),
                Corners = new(), Fallback = true,
            };
        }

        // ------------------------------------------------------------------ preview image
        public static Bitmap Render(Polygon outer, List<Polygon> holes, Layout layout, string title, int size = 900)
        {
            var e = outer.EnvelopeInternal;
            int pad = 20;
            double scale = (size - 2 * pad) / Math.Max(e.Width, e.Height);
            int W = (int)(e.Width * scale) + 2 * pad, H = (int)(e.Height * scale) + 2 * pad + 28;
            var bmp = new Bitmap(W, H);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.White);
            PointF T(double x, double y) => new((float)(pad + (x - e.MinX) * scale), (float)(28 + pad + (e.MaxY - y) * scale));
            PointF[] Ring(Geometry poly) => ((Polygon)poly).ExteriorRing.Coordinates.Select(c => T(c.X, c.Y)).ToArray();
            using var plate = new SolidBrush(System.Drawing.Color.FromArgb(201, 206, 214));
            using var pocket = new SolidBrush(System.Drawing.Color.FromArgb(43, 108, 176));
            using var edge = new Pen(System.Drawing.Color.FromArgb(90, 90, 90));
            using var keep = new Pen(System.Drawing.Color.FromArgb(225, 140, 0));
            using var holeEdge = new Pen(System.Drawing.Color.FromArgb(60, 60, 60));
            g.FillPolygon(plate, Ring(outer));
            g.DrawPolygon(edge, Ring(outer));
            foreach (var k in layout.Small)
                if (k.IsCircle) Circ(k.X, k.Y, k.R);
                else foreach (var p in Parts(k.Geom)) g.DrawPolygon(keep, Ring(p));
            foreach (var (x, y, R) in layout.Circles) Circ(x, y, R);
            foreach (var p in layout.Pockets) g.FillPolygon(pocket, Ring(p));
            foreach (var h in holes) { g.FillPolygon(Brushes.White, Ring(h)); g.DrawPolygon(holeEdge, Ring(h)); }
            using var font = new Font("Segoe UI", 10f);
            g.DrawString(title, font, Brushes.Black, pad, 6);
            return bmp;

            void Circ(double x, double y, double R)
            {
                var a = T(x - R, y + R);
                g.DrawEllipse(keep, a.X, a.Y, (float)(2 * R * scale), (float)(2 * R * scale));
            }
        }
    }
}

// "Spokes" pockets: ribs drawn the way the team hand-pockets a sideplate, picked for looks.
//   - every hole is a hub: a round pad with ribs aimed at its centre, held from all sides
//   - ribs meet in pairs on the plate's edge, so bare stretches become a zigzag of triangles
//   - ribs carry on straight through hubs where they can; crowded holes stay solid
//   - plates that pair up (a left and a right sideplate) get one set of ribs, judged on both
// A set of ribs is a graph (hubs, junctions on the edge, junctions in open metal). Simulated
// annealing edits it one rib or junction at a time, then the best results are crossed with each other
// (half of one, half of another) and touched up; Look() scores it all. The scoring was fitted to the
// 2026 shooter sideplates (plate UNO, DOS, TRES); RibTaste is what can be turned up or down.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Clipper2Lib;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.LinearReferencing;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Simplify;

namespace ShaperAddIn
{
    // What makes ribs look good. Shaper reads these from ribs.json (Pockets page, "Edit look"); 1 is the
    // tuned amount, 2 makes that rule matter twice as much, 0 ignores it.
    public sealed class RibTaste
    {
        public double Openness = -1;        // 0 = tight zigzag, 1 = few large pockets, -1 = by how wide the plate is
        public double Triangles = 1;        // triangles over four-sided pockets
        public double FewerRibs = 1;        // every rib has to earn its place
        public double HoleSupport = 1;      // no hole left hanging into a pocket
        public double StraightThrough = 1;  // ribs that carry on straight through a hole
        public double EvenZigzag = 1;       // two ribs meeting at the edge lean the same amount
        public double PairsAtEdge = 1;      // ribs reach the edge in twos, not alone or in bunches
        public double SharpAngles = 1;      // avoid narrow angles between ribs
        public double ShallowEnds = 1;      // avoid ribs that meet the edge at a slant
        public double Crowding = 1;         // avoid rib ends close to a hole or to each other
        public double Corners = 1;          // aim ribs into the plate's corners
        public double Ragged = 0.8;         // leave a pocket solid when less than this share of its outline is filled (0-1)
        public int Tries = 8, Steps = 1500, Rounds = 4;   // search effort: more is slower and slightly better
    }

    public sealed class Ribs
    {
        enum Kind { Hub, Rim, Free }
        sealed record Node(Kind K, double X, double Y, double R, Geometry Pad = null);   // R: hub pad radius; Pad: set when it isn't round

        readonly PocketSettings S;
        readonly RibTaste T;
        readonly double W;
        readonly Polygon _plate;                     // what all the plates have in common
        readonly List<Side> _sides = new();

        // One plate of the set: where its pockets may go (coarse for the search, exact for the result),
        // which hubs are holes in it, and the directions each is already held from (edge, touching pads).
        sealed class Side
        {
            public Geometry Region, Exact;
            public Paths64 Path;                         // Region, for Clipper
            public LineString Edge;
            public bool[] Hole;
            public List<double>[] Held;
        }

        readonly IPreparedGeometry _room, _open;
        readonly LengthIndexedLine _rim;
        readonly double _len;
        readonly List<double> _corners = new();
        readonly List<string> _axes;
        readonly double _mx, _my;
        readonly List<Node> _hubs = new();           // every pad on any of the plates
        readonly double _big, _cost, _acute, _loose; // how large a pocket still gets better (webs²); what a rib, a sharp angle, a loose hole cost
        readonly bool[] _free;                       // hub stands on its own (not inside a bigger pad)

        Ribs(IReadOnlyList<(Polygon Outer, List<Polygon> Holes, Geometry Exact)> plates, PocketSettings s, List<string> axes, double mx, double my)
        {
            S = s; T = s.Taste; W = s.Web; _axes = axes; _mx = mx; _my = my;
            Geometry common = plates[0].Outer;
            foreach (var o in plates.Skip(1)) common = common.Intersection(o.Outer);
            _plate = (Polygon)TopologyPreservingSimplifier.Simplify(Pockets.Parts(common).MaxBy(g => g.Area), 0.1);
            var pads = plates.Select(pl => pl.Holes.Select(h =>
            {
                double k = h.Area > s.OpeningArea ? s.OpeningMargin : s.HoleMargin;
                return Pockets.AsCircle(h) is var (x, y, r) ? new Node(Kind.Hub, x, y, r + k)
                    : new Node(Kind.Hub, h.Centroid.X, h.Centroid.Y, Math.Sqrt(h.Area / Math.PI) + k, Pockets.Buf(h, k, 4));
            }).ToList()).ToList();
            foreach (var h in pads.SelectMany(l => l).OrderByDescending(h => h.R))
                if (!_hubs.Any(o => D(o, h) < 0.3)) _hubs.Add(h);
            for (int i = 0; i < plates.Count; i++)
            {
                var mine = pads[i];
                var plate = (Polygon)TopologyPreservingSimplifier.Simplify(plates[i].Outer, 0.1);
                var edge = new LengthIndexedLine(plate.ExteriorRing);
                _sides.Add(new Side
                {
                    Exact = plates[i].Exact, Edge = plate.ExteriorRing,
                    Region = TopologyPreservingSimplifier.Simplify(Pockets.Buf(plate, -s.EdgeMargin, join: JoinStyle.Mitre)
                        .Difference(Pockets.Union(mine.Select(h => h.Pad ?? Pockets.Disk(h.X, h.Y, h.R, 6)))), 0.08),
                    Hole = _hubs.Select(h => mine.Any(m => D(m, h) < 0.3)).ToArray(),
                    Held = _hubs.Select(a =>
                    {
                        double R = mine.FirstOrDefault(m => D(m, a) < 0.3)?.R ?? W / 2;
                        var d = mine.Where(b => D(a, b) >= 0.3 && D(a, b) < R + b.R).Select(b => Dir(a, b)).ToList();
                        var c = edge.ExtractPoint(edge.Project(new Coordinate(a.X, a.Y)));
                        var e = new Node(Kind.Rim, c.X, c.Y, 0);
                        if (D(a, e) < R + s.EdgeMargin) d.Add(Dir(a, e));
                        return d;
                    }).ToArray(),
                });
                _sides[i].Path = Outline(_sides[i].Region);
            }
            _room = PreparedGeometryFactory.Prepare(Pockets.Buf(_plate, -s.EdgeMargin * 0.45, join: JoinStyle.Mitre));
            Geometry open = _sides[0].Region;
            foreach (var x in _sides.Skip(1)) open = open.Intersection(x.Region);
            _open = PreparedGeometryFactory.Prepare(Pockets.Buf(open, -W, 4));
            // Wide open metal gets few, large pockets; a narrow arm gets a tight zigzag. Measured over the plate's
            // typical width (area / half the outline), in webs: 6.1 on the team's shooter arm, 7.4 on its sideplates.
            double wide = T.Openness >= 0 ? Math.Min(1, T.Openness) : Math.Clamp(2 * _plate.Area / _plate.Length / W - 6.2, 0, 1);
            (_big, _cost, _acute, _loose) = (11 + 14 * wide, 0.35 + 0.85 * wide, 1 - 0.4 * wide, 6 + 4 * wide);
            _rim = new LengthIndexedLine(_plate.ExteriorRing);
            _len = _plate.ExteriorRing.Length;
            _free = _hubs.Select(a => !_hubs.Any(b => b != a && b.R > a.R * 1.3 && D(a, b) < b.R)).ToArray();
            // tight outside corners of the plate are good places to aim a rib at
            int n = Math.Max(24, (int)_len), step = Math.Max(1, (int)Math.Round(6 * n / _len));
            var p = Enumerable.Range(0, n).Select(i => Rim(i * _len / n)).ToArray();
            int turn = _plate.Shell.IsCCW ? 1 : -1;
            var bend = Enumerable.Range(0, n).Select(i => turn * Wrap(Dir(p[i], p[(i + step) % n]) - Dir(p[(i - step + n) % n], p[i]))).ToArray();
            for (int i = 0; i < n; i++)
                if (bend[i] > 0.8 && Enumerable.Range(-8, 17).All(j => bend[((i + j) % n + n) % n] <= bend[i])) _corners.Add(i * _len / n);
        }

        static double D(Node a, Node b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        static double Dir(Node a, Node b) => Math.Atan2(b.Y - a.Y, b.X - a.X);
        static double Wrap(double a) => a - 2 * Math.PI * Math.Floor((a + Math.PI) / (2 * Math.PI));   // -pi..pi
        static double Rad(double deg) => deg * Math.PI / 180;

        // widest angle with no rib in it
        static double Gap(List<double> dirs)
        {
            if (dirs.Count < 2) return 2 * Math.PI;
            var d = dirs.OrderBy(x => x).ToList();
            return Enumerable.Range(0, d.Count).Max(j => j + 1 < d.Count ? d[j + 1] - d[j] : d[0] + 2 * Math.PI - d[j]);
        }

        Node Rim(double t)
        {
            t -= _len * Math.Floor(t / _len);
            var c = _rim.ExtractPoint(t);
            return new Node(Kind.Rim, c.X, c.Y, t);      // R holds the position along the edge
        }

        // ------------------------------------------------------------------ the graph
        // Scores already worked out. One per run, not shared between threads, so a run never depends on timing.
        internal sealed class Memo
        {
            public readonly Dictionary<(long, long, long), double> Pocket = new();
            public readonly Dictionary<((long, long), (long, long)), bool> Seen = new();
            public readonly Dictionary<(long, long), (double At, double Along, double Short)> Rim = new();
        }

        sealed class Graph
        {
            public List<Node> N = new();
            public HashSet<(Node, Node)> E = new();
            // What the last Look() worked out, so the next one only redoes the gaps next to a changed rib.
            internal Dictionary<((long, long), (long, long)), Rib> Drawn;
            internal List<(Polygon Gap, double Value)>[] Gaps;
            internal Memo Known = new();
            public Graph Copy() => new() { N = new(N), E = new(E), Drawn = Drawn, Gaps = Gaps, Known = Known };
            public bool Has(Node a, Node b) => E.Contains((a, b)) || E.Contains((b, a));
            public List<Node> At(Node n) => E.Where(e => e.Item1 == n || e.Item2 == n).Select(e => e.Item1 == n ? e.Item2 : e.Item1).ToList();
            public void Drop(Node n) { N.Remove(n); E.RemoveWhere(e => e.Item1 == n || e.Item2 == n); }
        }

        Graph Start() { var g = new Graph(); g.N.AddRange(_hubs.Where((h, i) => _free[i])); return g; }


        IEnumerable<Node> Images(Node n)
        {
            yield return n;
            bool x = _axes.Contains("x"), y = _axes.Contains("y");
            if (x) yield return n with { X = 2 * _mx - n.X };
            if (y) yield return n with { Y = 2 * _my - n.Y };
            if (x && y) yield return n with { X = 2 * _mx - n.X, Y = 2 * _my - n.Y };
        }

        // Every rib with its mirror images (a symmetric plate gets symmetric ribs).
        List<(Node A, Node B)> All(Graph g)
        {
            if (_axes.Count == 0) return g.E.ToList();
            var o = new Dictionary<(long, long, long, long), (Node, Node)>();
            foreach (var (a, b) in g.E)
                foreach (var (p, q) in Images(a).Zip(Images(b)))
                {
                    var (u, v) = Key(p).CompareTo(Key(q)) < 0 ? (p, q) : (q, p);
                    o[(Key(u).Item1, Key(u).Item2, Key(v).Item1, Key(v).Item2)] = (u, v);
                }
            return o.Values.ToList();
        }

        static (long, long) Fine(Node n) => ((long)Math.Round(n.X * 1e4), (long)Math.Round(n.Y * 1e4));
        static (long, long) Key(Node n) => ((long)Math.Round(n.X * 5), (long)Math.Round(n.Y * 5));

        bool Fits(Graph g, Node a, Node b)
        {
            double L = D(a, b);
            if (a == b || g.Has(a, b) || L < W * 1.2) return false;
            if (a.K == Kind.Rim && b.K == Kind.Rim && Math.Min(Math.Abs(a.R - b.R), _len - Math.Abs(a.R - b.R)) < L * 1.05) return false;   // runs along the edge
            double ux = (b.X - a.X) / L, uy = (b.Y - a.Y) / L, inset = Math.Min(S.EdgeMargin * 1.6, L * 0.4);
            double ia = a.K == Kind.Rim ? inset : 0, ib = b.K == Kind.Rim ? inset : 0;
            var line = Pockets.F.CreateLineString(new[] { new Coordinate(a.X + ux * ia, a.Y + uy * ia), new Coordinate(b.X - ux * ib, b.Y - uy * ib) });
            if (!_room.Covers(line)) return false;
            foreach (var n in g.N)      // must not clip another hub's pad
            {
                if (n == a || n == b || n.K == Kind.Rim) continue;
                if (n.Pad != null) { if (n.Pad.Intersects(line)) return false; continue; }
                double m = (n.X - a.X) * ux + (n.Y - a.Y) * uy;
                if (m > 0 && m < L && Math.Abs((n.X - a.X) * uy - (n.Y - a.Y) * ux) < (n.K == Kind.Hub ? n.R * 0.95 + W * 0.35 : W * 1.5)) return false;
            }
            static double Side(Node p, Node q, Node r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
            foreach (var (c, d) in _axes.Count == 0 ? g.E : (IEnumerable<(Node, Node)>)All(g))    // (it may cross its own mirror image: an X)
            {
                double s1 = Side(a, b, c), s2 = Side(a, b, d), s3 = Side(c, d, a), s4 = Side(c, d, b);
                if (s1 * s2 < -1e-6 && s3 * s4 < -1e-6 && D(a, c) > 1e-3 && D(a, d) > 1e-3 && D(b, c) > 1e-3 && D(b, d) > 1e-3) return false;
            }
            return true;
        }

        // The search cuts and shrinks pockets with Clipper2, which is many times faster than NTS here (whole numbers, no
        // retries). The finished pockets are cut by NTS, like the uniform style's.
        const double Unit = 1e4;                         // 0.1 micron

        static Paths64 Outline(Geometry g)               // outlines counterclockwise, holes clockwise
        {
            var o = new Paths64();
            void Ring(LinearRing r, bool ccw)
            {
                var seq = r.CoordinateSequence;
                var p = new Path64(seq.Count);
                for (int i = 0; i + 1 < seq.Count; i++) p.Add(new Point64(seq.GetX(i) * Unit, seq.GetY(i) * Unit));
                if (Clipper.IsPositive(p) != ccw) p.Reverse();
                o.Add(p);
            }
            foreach (var p in Pockets.Parts(g))
            {
                Ring(p.Shell, true);
                foreach (var h in p.Holes) Ring(h, false);
            }
            return o;
        }

        static List<Polygon> Polygons(PolyTree64 tree)
        {
            var o = new List<Polygon>();
            static LinearRing Ring(PolyPath64 n)
            {
                var c = new Coordinate[n.Polygon.Count + 1];
                for (int i = 0; i < c.Length - 1; i++) c[i] = new Coordinate(n.Polygon[i].X / Unit, n.Polygon[i].Y / Unit);
                c[^1] = c[0];
                return Pockets.F.CreateLinearRing(c);
            }
            void Add(PolyPath64 outer)
            {
                var holes = Enumerable.Range(0, outer.Count).Select(i => outer[i]).ToList();
                o.Add(Pockets.F.CreatePolygon(Ring(outer), holes.Select(Ring).ToArray()));
                foreach (var h in holes) for (int i = 0; i < h.Count; i++) Add(h[i]);     // islands
            }
            for (int i = 0; i < tree.Count; i++) Add(tree[i]);
            return o;
        }

        static List<Polygon> Minus(Paths64 from, IEnumerable<Rib> ribs)
        {
            var c = new Clipper64 { PreserveCollinear = false };
            c.AddSubject(from);
            foreach (var r in ribs) c.AddClip(r.Path);
            var tree = new PolyTree64();
            c.Execute(ClipType.Difference, FillRule.NonZero, tree);
            return Polygons(tree);
        }

        static List<Polygon> Shrink(Polygon g, double r)
        {
            var c = new ClipperOffset(2, 0.08 * r * Unit);
            c.AddPaths(Outline(g), JoinType.Round, EndType.Polygon);
            var tree = new PolyTree64();
            c.Execute(-r * Unit, tree);
            return Polygons(tree);
        }

        static LineString Line(Node a, Node b) => Pockets.F.CreateLineString(new[] { new Coordinate(a.X, a.Y), new Coordinate(b.X, b.Y) });

        // A rib as a plain box, so the search stays fast. Between() draws the real one.
        sealed class Rib
        {
            public readonly double X, Y, Ux, Uy, L, H;   // middle, direction, half length, half width
            public readonly Polygon Strip;
            public readonly Paths64 Path;
            public readonly Paths64[] Under;             // per plate: the pocket area it covers, worked out when it's first removed
            const double Hair = 0.01;                    // that area is a hair wider, so it overlaps the gaps beside it and joins them cleanly

            public Rib(Node a, Node b, double w, int sides)
            {
                L = D(a, b) / 2; H = w / 2; X = (a.X + b.X) / 2; Y = (a.Y + b.Y) / 2; Ux = (b.X - a.X) / L / 2; Uy = (b.Y - a.Y) / L / 2;
                Strip = Box(a, b, w);
                Path = Outline(Strip);
                Under = new Paths64[sides];
            }

            public Paths64 Covers(int side, Paths64 region) => Under[side] ??= Clipper.Intersect(region, Outline(Box(
                new Node(Kind.Free, X - Ux * (L + Hair), Y - Uy * (L + Hair), 0), new Node(Kind.Free, X + Ux * (L + Hair), Y + Uy * (L + Hair), 0), 2 * (H + Hair))), FillRule.NonZero);

            // Two boxes overlap unless a line along one of their sides separates them.
            public bool Touches(Rib o)
            {
                double dx = o.X - X, dy = o.Y - Y, c = Math.Abs(Ux * o.Ux + Uy * o.Uy), s = Math.Abs(Ux * o.Uy - Uy * o.Ux), e = 2 * Hair;
                return Math.Abs(dx * Ux + dy * Uy) < L + o.L * c + o.H * s + e && Math.Abs(dy * Ux - dx * Uy) < H + o.L * s + o.H * c + e
                    && Math.Abs(dx * o.Ux + dy * o.Uy) < o.L + L * c + H * s + e && Math.Abs(dy * o.Ux - dx * o.Uy) < o.H + L * s + H * c + e;
            }

            // Area of a polygon inside this box grown by `grow`. Clips one box side at a time; the search asks this
            // so often that a general polygon overlay would be most of its time.
            public double Shared(Geometry g, double grow = 0)
            {
                double sum = 0;
                var env = Strip.EnvelopeInternal;
                foreach (var p in Pockets.Parts(g))
                {
                    if (p.EnvelopeInternal.Distance(env) > 2 * grow) continue;
                    sum += Clip(p.Shell, grow);
                    for (int i = 0; i < p.NumInteriorRings; i++)
                        if (p.Holes[i].EnvelopeInternal.Distance(env) <= 2 * grow) sum -= Clip(p.Holes[i], grow);
                }
                return sum;
            }

            [ThreadStatic] static List<(double, double)> _in, _out;

            double Clip(LinearRing ring, double grow)
            {
                var (p, q) = (_in ??= new(), _out ??= new());
                p.Clear();
                var seq = ring.CoordinateSequence;
                for (int i = 0; i + 1 < seq.Count; i++)
                {
                    double dx = seq.GetX(i) - X, dy = seq.GetY(i) - Y;
                    p.Add((dx * Ux + dy * Uy, dy * Ux - dx * Uy));       // along and across the rib
                }
                for (int side = 0; side < 4 && p.Count > 0; side++)      // keep u < edge, then turn a quarter
                {
                    double edge = (side % 2 == 0 ? L : H) + grow;
                    q.Clear();
                    var (au, av) = p[^1];
                    foreach (var (bu, bv) in p)
                    {
                        if (au < edge != bu < edge) { double v = av + (bv - av) * (edge - au) / (bu - au); q.Add((v, -edge)); }
                        if (bu < edge) q.Add((bv, -bu));
                        (au, av) = (bu, bv);
                    }
                    (p, q) = (q, p);
                }
                double a = 0;
                for (int i = 0, j = p.Count - 1; i < p.Count; j = i++) a += p[j].Item1 * p[i].Item2 - p[i].Item1 * p[j].Item2;
                return Math.Abs(a) / 2;
            }
        }

        static Polygon Box(Node a, Node b, double w)
        {
            double L = D(a, b), ux = (b.X - a.X) / L * w / 2, uy = (b.Y - a.Y) / L * w / 2;
            var c = new[] { new Coordinate(a.X - uy, a.Y + ux), new Coordinate(a.X + uy, a.Y - ux), new Coordinate(b.X + uy, b.Y - ux), new Coordinate(b.X - uy, b.Y + ux), null };
            c[4] = c[0];
            return Pockets.F.CreatePolygon(c);
        }

        // ------------------------------------------------------------------ how good it looks
        // Areas are in webs², so the same numbers suit thin and thick ribs.
        const double Compact = 0.58;

        // Ribs running through solid metal hold a hole but can't be seen.
        bool Seen((Node A, Node B) e, Rib rib, Memo known)
        {
            var k = (Fine(e.A), Fine(e.B));
            return known.Seen.TryGetValue(k, out bool v) ? v : known.Seen[k] = _sides.Any(s => rib.Shared(s.Region) > 0.25 * W * W);
        }

        // Two pads can pinch a gap in two. Halves (still shrunk by the corner radius) with less than a rib's
        // width between them would leave a paper-thin wall, so only the larger is cut.
        IEnumerable<Polygon> Apart(IEnumerable<Polygon> halves)
        {
            var o = new List<Polygon>();
            foreach (var e in halves.OrderByDescending(e => e.Area))
                if (!o.Any(k => k.IsWithinDistance(e, W + 2 * S.CornerRadius))) o.Add(e);
            return o;
        }

        // Where a junction sits along the plate's edge, which way the edge runs there, and how far it stops short (0-1)
        // of the plates that don't share that edge.
        (double At, double Along, double Short) AtRim(Node n, Memo known)
        {
            if (known.Rim.TryGetValue(Fine(n), out var v)) return v;
            var c = new Coordinate(n.X, n.Y);
            double t = _rim.Project(c), off = _sides.Count < 2 ? 0 : _sides.Count(s => s.Edge.Distance(Pockets.F.CreatePoint(c)) > S.EdgeMargin);
            return known.Rim[Fine(n)] = (t, Dir(Rim(t - 0.5), Rim(t + 0.5)), off / _sides.Count);
        }

        double Pocket(Polygon g, Memo known)
        {
            if (g.Area < S.MinArea) return 0;
            var c = g.Centroid;
            double cx = _axes.Contains("x") ? Math.Abs(c.X - _mx) : c.X, cy = _axes.Contains("y") ? Math.Abs(c.Y - _my) : c.Y;   // mirror images score the same
            var key = ((long)Math.Round(g.Area * 100), (long)Math.Round(cx * 100), (long)Math.Round(cy * 100));
            if (known.Pocket.TryGetValue(key, out double v)) return v;
            double r = S.CornerRadius;
            foreach (var e in Apart(Shrink(g, r).Where(e => 2 * e.Area / e.Length >= S.MinWidth / 2 - r)))
            {
                double area = e.Area + r * e.Length + Math.PI * r * r, len = e.Length + 2 * Math.PI * r;   // rounded back out
                if (area < S.MinArea) continue;
                var h = e.ConvexHull();
                double full = area / (h.Area + r * h.Length + Math.PI * r * r);                            // 1 = no bites out of it
                if (full < T.Ragged) continue;                                                             // left solid
                double a = area / (W * W), round = Math.Min(1, 4 * Math.PI * area / (len * len) / Compact);
                if (a > 3) round *= 1 - Math.Clamp(T.Triangles * (4 * Math.PI * e.Area / (e.Length * e.Length) - 0.64), 0, 0.15 * T.Triangles);                             // triangles over boxes
                double worth = _big * (1 - Math.Exp(-1.6 * a / _big)) - 1.5 * Math.Max(0, a - 1.5 * _big);   // several good pockets beat one huge one
                v += worth > 0 ? worth * round * round * full * full * full : worth;
            }
            return known.Pocket[key] = v;
        }

        double Look(Graph g)
        {
            var ribs = All(g);
            var drawn = new Dictionary<((long, long), (long, long)), Rib>();
            foreach (var (a, b) in ribs)
            {
                var k = (Fine(a), Fine(b));
                drawn[k] = g.Drawn != null && g.Drawn.TryGetValue(k, out var old) ? old : new Rib(a, b, W, _sides.Count);
            }
            double acute = 0, single = 0, many = 0, vee = 0, graze = 0, straight = 0, corner = 0, close = 0, loose = 0;
            var at = new Dictionary<(long, long), (Node N, List<double> Dirs)>();
            var holds = new Dictionary<(long, long), List<double>>();
            foreach (var e in ribs)
            {
                bool seen = Seen(e, drawn[(Fine(e.A), Fine(e.B))], g.Known);
                foreach (var (p, q) in new[] { e, (e.B, e.A) })
                {
                    if (!holds.TryGetValue(Key(p), out var h)) holds[Key(p)] = h = new();
                    h.Add(Dir(p, q));
                    if (!seen) continue;
                    if (!at.TryGetValue(Key(p), out var l)) at[Key(p)] = l = (p, new());
                    l.Dirs.Add(Dir(p, q));
                }
            }
            foreach (var (n, dirs) in at.Values)
            {
                dirs.Sort();
                int m = dirs.Count;
                for (int i = 0; i < m; i++)
                    for (int j = 0; j < i; j++)
                    {
                        double d = Math.Abs(Wrap(dirs[i] - dirs[j]));
                        if (d < Rad(48)) acute += 2 * (1 - d / Rad(48));
                        if (n.K != Kind.Rim) straight += Math.Max(0, 1 - (Math.PI - d) / Rad(12));
                    }
                if (n.K == Kind.Free) loose += Math.Max(0, Gap(dirs) - Rad(180)) / Rad(30);
                if (n.K != Kind.Rim) continue;
                if (m == 1) single++;
                many += Math.Max(0, m - 2);
                var (t, along, tooShort) = AtRim(n, g.Known);
                loose += tooShort;       // the edge it ends on isn't every plate's edge
                if (m == 2) vee += Math.Max(0, 1 - Math.Abs(Wrap(dirs[0] + dirs[1] - 2 * along - Math.PI)) / Rad(30));   // both ribs at the same slope
                foreach (double d in dirs)
                {
                    double x = Math.Abs(Wrap(2 * (d - along))) / 2;
                    graze += Math.Max(0, 1 - x / Rad(45));
                }
                if (_corners.Any(c => Math.Abs(c - t) < 4)) corner++;
                foreach (var h in _hubs) close += Math.Max(0, D(n, h) < h.R ? 0 : 1 - (D(n, h) - h.R) / (1.2 * W));
            }
            var rim = at.Values.Where(v => v.N.K == Kind.Rim).Select(v => AtRim(v.N, g.Known).At).OrderBy(t => t).ToList();
            for (int i = 0; i < rim.Count && rim.Count > 1; i++)
            {
                double gap = i + 1 < rim.Count ? rim[i + 1] - rim[i] : rim[0] + _len - rim[i];
                close += Math.Max(0, 1 - gap / (3 * W));
            }
            foreach (var side in _sides)
            {
                for (int i = 0; i < _hubs.Count; i++)       // a hole hanging into a pocket: nothing holds it on one side
                {
                    if (!_free[i]) continue;
                    var d = new List<double>(side.Held[i]);
                    if (holds.TryGetValue(Key(_hubs[i]), out var l)) d.AddRange(l);
                    else if (!side.Hole[i]) continue;
                    double g1 = side.Hole[i] ? Math.Max(0, Gap(d) - Rad(200)) / Rad(60) : Math.Max(0, Gap(d) - Rad(180)) / Rad(30);
                    loose += g1 / _sides.Count;
                }
            }
            double rest = -T.FewerRibs * _cost * ribs.Count - T.SharpAngles * _acute * acute - T.PairsAtEdge * (0.8 * single + 0.6 * many)
                - T.ShallowEnds * 1.5 * graze + T.StraightThrough * 1.6 * straight + T.Corners * 0.6 * corner + T.EvenZigzag * 1.2 * vee
                - T.Crowding * 2 * close - T.HoleSupport * _loose * loose;
            var gaps = new List<(Polygon Gap, double Value)>[_sides.Count];
            var gone = new List<Rib>();
            var added = new List<Rib>();
            if (g.Drawn != null)
            {
                gone.AddRange(g.Drawn.Where(d => !drawn.ContainsKey(d.Key)).Select(d => d.Value));
                added.AddRange(drawn.Where(d => !g.Drawn.ContainsKey(d.Key)).Select(d => d.Value));
            }
            for (int i = 0; i < _sides.Count; i++)
            {
                var side = _sides[i];
                if (g.Drawn == null)
                {
                    gaps[i] = Minus(side.Path, drawn.Values).Select(p => (p, Pocket(p, g.Known))).ToList();
                    continue;
                }
                var near = g.Gaps[i].ToLookup(c => gone.Any(s => s.Shared(c.Gap, 0.02) > 1e-7) || added.Any(s => s.Shared(c.Gap, 0.02) > 1e-7));
                gaps[i] = near[false].ToList();
                var open = new Paths64();
                foreach (var c in near[true]) open.AddRange(Outline(c.Gap));
                // put back what the removed ribs covered, and cut the ribs beside them again
                foreach (var s in gone) open.AddRange(s.Covers(i, side.Path));
                gaps[i].AddRange(Minus(open, drawn.Values.Where(d => added.Contains(d) || gone.Any(s => s.Touches(d)))).Select(p => (p, Pocket(p, g.Known))));
            }
            (g.Drawn, g.Gaps) = (drawn, gaps);
            double pockets = gaps.Average(l => l.Sum(c => c.Value));
            return pockets + rest;
        }

        // ------------------------------------------------------------------ the search
        Graph Move(Graph from, Random rnd)
        {
            var g = from.Copy();
            double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
            T Any<T>(IReadOnlyList<T> l) => l[rnd.Next(l.Count)];
            List<Node> Near(Node n) => g.N.Where(m => m != n).OrderBy(m => D(n, m)).Take(9).ToList();
            bool Add(Node a, Node b) { if (!Fits(g, a, b)) return false; g.E.Add((a, b)); return true; }
            double r = rnd.NextDouble();
            if (g.N.Count == 0 || r >= 0.55 && r < 0.82)     // a junction on the edge, new or moved
            {
                var rims = g.N.Where(n => n.K == Kind.Rim).ToList();
                if (rims.Count > 0 && rnd.NextDouble() < 0.65)
                {
                    var n = Any(rims);
                    var old = g.At(n);
                    g.Drop(n);
                    var m = Rim(_corners.Count > 0 && rnd.NextDouble() < 0.15 ? _corners.MinBy(c => Math.Abs(c - n.R)) : n.R + Gauss() * W);
                    g.N.Add(m);
                    foreach (var o in old) Add(m, o);
                }
                else
                {
                    var m = Rim(_corners.Count > 0 && rnd.NextDouble() < 0.2 ? Any(_corners) : rnd.NextDouble() * _len);
                    g.N.Add(m);
                    var to = Near(m).Where(o => Fits(g, m, o)).OrderBy(_ => rnd.Next()).Take(2).ToList();
                    foreach (var o in to) Add(m, o);
                }
            }
            else if (r < 0.2)
            {
                if (g.E.Count == 0) return null;
                g.E.Remove(Any(g.E.ToList()));
            }
            else if (r < 0.55)                               // a new rib, half the time in place of another
            {
                Node a = Any(g.N);
                if (r > 0.4 && g.E.Count > 0) { var e = Any(g.E.ToList()); g.E.Remove(e); a = rnd.Next(2) == 0 ? e.Item1 : e.Item2; }
                if (g.N.Count < 2 || !Add(a, Any(Near(a)))) return null;
            }
            else                                             // a junction in open metal
            {
                var free = g.N.Where(n => n.K == Kind.Free).ToList();
                var old = new List<Node>();
                double x, y;
                if (free.Count > 0 && rnd.NextDouble() < 0.7)
                {
                    var n = Any(free);
                    old = g.At(n);
                    g.Drop(n);
                    if (rnd.NextDouble() < 0.15) return Clean(g);
                    (x, y) = (n.X + Gauss() * W * 0.7, n.Y + Gauss() * W * 0.7);
                }
                else { var b = _plate.EnvelopeInternal; (x, y) = (b.MinX + rnd.NextDouble() * b.Width, b.MinY + rnd.NextDouble() * b.Height); }
                var m = new Node(Kind.Free, x, y, 0);
                if (!_open.Contains(Pockets.F.CreatePoint(new Coordinate(x, y))) || g.N.Any(n => D(n, m) < 3 * W)) return null;
                g.E.RemoveWhere(e => Math.Abs((e.Item2.X - e.Item1.X) * (y - e.Item1.Y) - (e.Item2.Y - e.Item1.Y) * (x - e.Item1.X)) / D(e.Item1, e.Item2) < 1.5 * W
                                     && D(e.Item1, m) < D(e.Item1, e.Item2) && D(e.Item2, m) < D(e.Item1, e.Item2));
                var to = old.Count > 0 ? old : Near(m);
                g.N.Add(m);
                foreach (var o in to) Add(m, o);
            }
            return Clean(g);
        }

        static Graph Clean(Graph g)
        {
            foreach (var n in g.N.Where(n => n.K != Kind.Hub && g.E.Count(e => e.Item1 == n || e.Item2 == n) < (n.K == Kind.Rim ? 1 : 3)).ToList()) g.Drop(n);
            return g;
        }

        // Where a run starts: junctions evenly along the edge, joined up shortest rib first (a rough zigzag).
        Graph Truss(Random rnd, double spacing)
        {
            var g = Start();
            int n = Math.Max(3, (int)Math.Round(_len / spacing));
            double t = rnd.NextDouble() * _len;
            for (int i = 0; i < n; i++) g.N.Add(Rim(t + i * _len / n));
            var pairs = from i in Enumerable.Range(0, g.N.Count) from j in Enumerable.Range(0, i)
                        let d = D(g.N[i], g.N[j]) where d < 12 * W orderby d select (g.N[i], g.N[j]);
            foreach (var (a, b) in pairs.ToList()) if (Fits(g, a, b)) g.E.Add((a, b));
            return Clean(g);
        }

        (double Score, Graph G) Anneal(Graph g, Random rnd, int steps, double heat)
        {
            g = g.Copy();
            g.Known = new();
            g.Drawn = null;
            double cur = Look(g), best = cur;
            var top = g;
            for (int i = 0; i < steps; i++)
            {
                double f = 1 - (double)i / steps, temp = heat * f * f + 0.02;
                Graph t = null;
                for (int k = 0; t == null && k < 20; k++) t = Move(g, rnd);
                if (t == null) continue;
                if (i % 100 == 99) t.Drawn = null;      // from scratch now and then, so rounding can't pile up
                double v = Look(t);
                if (v > best) { t.Drawn = null; v = Look(t); }   // about 1 in 10,000 quick scores is wrong, so a new best is scored in full
                if (v <= cur && rnd.NextDouble() >= Math.Exp((v - cur) / temp)) continue;
                (g, cur) = (t, v);
                if (v > best) (top, best) = (t, v);
            }
            return (best, top);
        }

        // Half of one layout and the other half of another, split along a random line through the plate.
        Graph Cross(Graph a, Graph b, Random rnd)
        {
            var env = _plate.EnvelopeInternal;
            double x = env.MinX + rnd.NextDouble() * env.Width, y = env.MinY + rnd.NextDouble() * env.Height, t = rnd.NextDouble() * 2 * Math.PI;
            bool InA((Node A, Node B) e) => ((e.A.X + e.B.X) / 2 - x) * Math.Cos(t) + ((e.A.Y + e.B.Y) / 2 - y) * Math.Sin(t) > 0;
            var g = Start();
            foreach (var e in a.E.Where(e => InA(e)).Concat(b.E.Where(e => !InA(e))))
            {
                foreach (var n in new[] { e.Item1, e.Item2 }) if (!g.N.Contains(n)) g.N.Add(n);
                if (Fits(g, e.Item1, e.Item2)) g.E.Add(e);
            }
            return Clean(g);
        }

        // Best layouts first. Fixed seeds and step counts, so the same plate always gets the same ribs.
        List<(double Score, Graph G)> Design(int want = 4)
        {
            int runs = Math.Clamp(T.Tries, 1, 64), steps = Math.Clamp(T.Steps, 4, 100000) / (1 + _axes.Count),   // mirrored plates have less to decide
                 rounds = Math.Clamp(T.Rounds, 0, 50);
            var par = new ParallelOptions { MaxDegreeOfParallelism = Pockets.MaxThreads };
            var pool = new (double Score, Graph G)[runs];
            Parallel.For(0, runs, par, i => { var rnd = new Random(i); pool[i] = Anneal(Truss(rnd, W * (3.5 + 0.5 * (i % 8))), rnd, steps, 1.8); });
            var first = pool;
            for (int r = 1; r <= rounds; r++)
            {
                var kids = new (double Score, Graph G)[runs];
                var from = pool = pool.OrderByDescending(p => p.Score).ToArray();
                Parallel.For(0, runs, par, i =>
                {
                    var rnd = new Random(1000 * r + i);
                    int a = i % 4 % from.Length, b = rnd.Next(from.Length);
                    kids[i] = Anneal(Cross(from[a].G, from[b].G, rnd), rnd, steps / 4, 0.6);
                });
                pool = pool.Concat(kids).OrderByDescending(p => p.Score).DistinctBy(p => Math.Round(p.Score, 1)).Take(runs).ToArray();
            }
            // The crossed layouts end up alike, so the other choices are the next best that look different.
            var pick = new List<(double Score, Graph G)>();
            foreach (var p in pool.Concat(first).OrderByDescending(p => p.Score))
                if (pick.Count < want && pick.All(q => Unlike(p.G, q.G) > 0.2)) pick.Add(p);
            return pick;
        }

        double Unlike(Graph a, Graph b)
        {
            Geometry A = Pockets.Union(a.Gaps[0].Select(c => c.Gap)), B = Pockets.Union(b.Gaps[0].Select(c => c.Gap));
            return A.SymmetricDifference(B).Area / Math.Max(1, A.Area + B.Area);
        }

        // The finished pockets of one plate, corners rounded.
        List<Polygon> Cut(Graph g, int plate)
        {
            double r = S.CornerRadius;
            var o = new List<Polygon>();
            foreach (var gap in Pockets.Parts(Between(g, plate)))
                foreach (var e in Apart(Pockets.Parts(Pockets.Buf(gap, -r, 16)).Where(e => !Pockets.Buf(e, -(S.MinWidth / 2 - r)).IsEmpty)))
                    foreach (var q in Pockets.Parts(Pockets.Buf(e, r, 32)))
                        if (q.Area >= S.MinArea && q.Area / q.ConvexHull().Area >= T.Ragged) o.Add(Pockets.Orient(q));
            return o;
        }

        // Layouts for a plate, best first; each has one entry per plate (two when `match` shares the ribs).
        public static List<Layout[]> Layouts(PocketSettings s, params (Polygon Outer, List<Polygon> Holes, List<(double X, double Y, double R)> Arcs)[] plates)
        {
            var place = plates.Select((p, i) => i == 0 ? new AffineTransformation() : Align(plates[0].Outer, plates[0].Holes, p.Outer, p.Holes)).ToList();
            var moved = plates.Select((p, i) =>
            {
                var outer = (Polygon)place[i].Transform(p.Outer);
                var holes = p.Holes.Select(h => (Polygon)place[i].Transform(h)).ToList();
                return (outer, holes, Pockets.Keepouts(outer, holes, s, true).Region);
            }).ToList();
            // shortcut: a matched pair isn't made symmetric, add it if someone matches two symmetric plates
            var (axes, mx, my) = plates.Length == 1 ? Pockets.MirrorAxes(plates[0].Outer, plates[0].Holes) : (new List<string>(), 0, 0);
            // A long narrow plate mirrored along its length could only have a spine or X's; a zigzag looks better.
            var size = plates[0].Outer.EnvelopeInternal;
            axes = axes.Where(a => a == "x" ? size.Height < 3 * size.Width : size.Width < 3 * size.Height).ToList();
            var ribs = new Ribs(moved, s, axes, mx, my);
            return ribs.Design().Select(d => plates.Select((p, i) =>
            {
                var back = place[i].GetInverse();
                var cut = ribs.Cut(d.G, i).Select(q => Pockets.Orient((Polygon)back.Transform(q))).ToList();
                return new Layout
                {
                    Pockets = cut, Area = cut.Sum(q => q.Area), Score = d.Score, Axes = axes,
                    Circles = Pockets.Keepouts(p.Outer, p.Holes, s, true).Circles, EdgeCircles = Pockets.EdgeCircles(p.Arcs, s),
                };
            }).ToArray()).ToList();
        }

        // How to lay plate B over plate A (turned, shifted or flipped) so the most holes line up.
        public static AffineTransformation Align(Polygon outerA, List<Polygon> holesA, Polygon outerB, List<Polygon> holesB)
        {
            const double Tol = 0.1;
            var a = holesA.Select(h => h.Centroid.Coordinate).ToList();
            var b = holesB.Select(h => h.Centroid.Coordinate).ToList();
            var pairs = (from i in Enumerable.Range(0, a.Count) from j in Enumerable.Range(0, i) let d = a[i].Distance(a[j]) orderby d descending select (P: a[i], Q: a[j], D: d)).Take(60).ToList();
            AffineTransformation best = null;
            double most = 0;
            foreach (var (p, q, d) in pairs)
                foreach (var u in b)
                    foreach (var v in b)
                    {
                        if (Math.Abs(u.Distance(v) - d) > Tol || d < 1) continue;
                        foreach (int flip in new[] { 1, -1 })
                        {
                            double t = Math.Atan2(q.Y - p.Y, q.X - p.X) - Math.Atan2(flip * (v.Y - u.Y), v.X - u.X), c = Math.Cos(t), s = Math.Sin(t);
                            // x' = c x - flip s y, y' = s x + flip c y, then u lands on p
                            var m = new AffineTransformation(c, -flip * s, p.X - (c * u.X - flip * s * u.Y), s, flip * c, p.Y - (s * u.X + flip * c * u.Y));
                            int hit = b.Count(h => { var w = m.Transform(h, new Coordinate()); return a.Any(k => k.Distance(w) < Tol); });
                            if (hit < 3 || hit < most - 0.5) continue;
                            var laid = m.Transform(outerB);
                            double same = outerA.Intersection(laid).Area / Math.Max(outerA.Area, laid.Area);
                            if (same < 0.6 || hit + same <= most + 1e-9) continue;       // the outline settles ties
                            (best, most) = (m, hit + same);
                        }
                    }
            return best ?? throw new ShaperException("These two plates don't line up: they need at least 3 holes in the same places and a similar outline.");
        }

        Geometry Between(Graph g, int plate) => _sides[plate].Exact.Difference(Pockets.Union(All(g).Select(e => Pockets.Buf(Line(e.A, e.B), W / 2, 16))));
    }
}

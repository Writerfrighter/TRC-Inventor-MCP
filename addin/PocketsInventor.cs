// Lightening pockets: the Inventor half (C# port of the COM side of inventor_mcp/pocketing.py).
// Reading the plate runs on Inventor's thread (COM); the layout search runs on worker threads
// (pure geometry); the cut is one transaction, so a single Ctrl+Z undoes it.
//
// Lessons carried over from the Python version:
//   * Chaining sketch entities through existing SketchPoints lets the solver drag geometry
//     around, so every entity is made from plain coordinates and endpoints merged afterwards.
//   * Identical coordinates are not enough for a closed loop; the endpoints must be merged.
//   * Inventor stores clockwise arcs reversed (start/end swapped): match ends by distance.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Inventor;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Polygonize;
using IOPath = System.IO.Path;
using Point = Inventor.Point;

namespace ShaperAddIn
{
    public sealed class Plate
    {
        public string Path, Name;
        public Polygon Outer;
        public List<Polygon> Holes;
        public List<(double X, double Y, double R)> OuterArcs;
        public string Skipped;          // curve types we couldn't read
        public double[][] Frame;        // model-space images of sketch (0,0), (1mm,0), (0,1mm)
        public double[] Normal, Root;
        public List<double[]> EdgePoints;   // a point (cm) on every edge of both faces, to notice a moved hole
        public double ThicknessMm, FaceAreaMm2, Density, MassG;
        public bool HadPockets;
    }

    public sealed class PocketPlan
    {
        public Plate Plate;
        public PocketSettings S;
        public Layout Layout;
        public List<Drawing> Drawings;
        public double Seconds;
        public PocketPlan Match;        // the other plate of a matched pair, sharing these ribs
        public double RemovedG => Layout.Area * Plate.ThicknessMm / 1000 * Plate.Density;
        public double PlateG => Plate.FaceAreaMm2 * Plate.ThicknessMm / 1000 * Plate.Density;
    }

    public sealed class PocketResult
    {
        public int Pockets, Corners, CornersFilleted, CornersFailed, Lines, Arcs;
        public double MassBeforeG, MassAfterG, Seconds;
        public string Warning;
    }

    public static class PocketCad
    {
        public const string PocketFeature = "Lightening Pockets", FilletFeature = "Pocket Fillets", PocketSketch = "Lightening Pockets Sketch";

        internal static double[] V(UnitVector v) => new[] { v.X, v.Y, v.Z };
        internal static double[] V(Point p) => new[] { p.X, p.Y, p.Z };
        internal static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };

        static List<PartFeature> Existing(PartComponentDefinition cd) =>
            cd.Features.Cast<PartFeature>().Where(f => f.Name.StartsWith(PocketFeature) || f.Name.StartsWith(FilletFeature)).ToList();

        static List<Face> PlanarFaces(PartComponentDefinition cd)
        {
            var o = new List<Face>();
            foreach (SurfaceBody b in cd.SurfaceBodies)
                foreach (Face f in b.Faces)
                    if (f.SurfaceType == SurfaceTypeEnum.kPlaneSurface) o.Add(f);
            return o;
        }

        // Largest planar face, its opposite face and the plate thickness (cm).
        internal static (Face Top, Face Bottom, double T) PlateFaces(PartComponentDefinition cd)
        {
            var faces = PlanarFaces(cd).OrderByDescending(f => f.Evaluator.Area).ToList();
            if (faces.Count < 2) throw new ShaperException("This part has no pair of large flat faces; it doesn't look like a plate.");
            var top = faces[0];
            var pl = (Plane)top.Geometry;
            double[] n = V(pl.Normal), p0 = V(pl.RootPoint);
            foreach (var f in faces.Skip(1))
            {
                var q = (Plane)f.Geometry;
                if (Math.Abs(Dot(n, V(q.Normal))) > 0.9999)   // plane normals ignore face sense
                {
                    double t = Math.Abs(Dot(Sub(V(q.RootPoint), p0), n));
                    if (f.Evaluator.Area > 0.5 * top.Evaluator.Area && t > 1e-4) return (top, f, t);
                }
            }
            throw new ShaperException("Couldn't find the plate's opposite face (is it a flat plate of uniform thickness?).");
        }

        static List<double[]> EdgePoints(params Face[] faces) =>
            faces.SelectMany(f => f.Edges.Cast<Edge>()).Select(e => V(e.PointOnEdge)).ToList();

        // Same points in any order, within 0.01 mm.
        static bool SamePoints(List<double[]> a, List<double[]> b)
        {
            static bool Covered(List<double[]> xs, List<double[]> ys) =>
                xs.All(x => ys.Any(y => { var d = Sub(x, y); return Dot(d, d) < 1e-6; }));
            return a.Count == b.Count && Covered(a, b) && Covered(b, a);
        }

        static double[] Pt(double x, double y) => new[] { Math.Round(x, 6), Math.Round(y, 6) };
        static double[] Pt(SketchPoint sp) => Pt(sp.Geometry.X * 10, sp.Geometry.Y * 10);

        // Points along an arc (mm). A sweep that doesn't lead from s to e is taken the other way round.
        static List<Coordinate> ArcPts(double cx, double cy, double r, double[] s, double[] e, double sweep)
        {
            double a0 = Math.Atan2(s[1] - cy, s[0] - cx);
            foreach (double sw in new[] { sweep, -sweep })
            {
                double ex = cx + r * Math.Cos(a0 + sw), ey = cy + r * Math.Sin(a0 + sw);
                if (Math.Sqrt((ex - e[0]) * (ex - e[0]) + (ey - e[1]) * (ey - e[1])) < 1e-3) { sweep = sw; break; }
            }
            int k = Math.Max(8, (int)(Math.Abs(sweep) / (2 * Math.PI) * 128));
            var pts = Enumerable.Range(0, k + 1).Select(i => new Coordinate(cx + r * Math.Cos(a0 + sweep * i / k), cy + r * Math.Sin(a0 + sweep * i / k))).ToList();
            pts[0] = new Coordinate(s[0], s[1]);
            pts[^1] = new Coordinate(e[0], e[1]);
            return pts;
        }

        public static PartDocument Find(Inventor.Application app, string path)
        {
            foreach (Document d in app.Documents)
                if (string.Equals(d.FullFileName, path, StringComparison.OrdinalIgnoreCase) && d is PartDocument pd) return pd;
            return (PartDocument)app.Documents.Open(path, false);
        }

        // Outline and holes of a plate, ignoring any existing lightening pockets. Inventor thread.
        public static Plate ReadPlate(Inventor.Application app, PartDocument doc)
        {
            // Reading adds and deletes a sketch; an aborted transaction leaves no trace or undo step.
            var suppressed = Existing(doc.ComponentDefinition).Where(f => !f.Suppressed).ToList();
            var tx = app.TransactionManager.StartTransaction((_Document)doc, "Shaper: read plate");
            try { return Read(app, doc, suppressed); }
            finally
            {
                try { tx.Abort(); }     // brings the suppressed pockets back too
                catch (Exception)
                {
                    foreach (var f in suppressed) f.Suppressed = false;
                    if (suppressed.Count > 0) doc.Update();
                }
            }
        }

        static Plate Read(Inventor.Application app, PartDocument doc, List<PartFeature> suppressed)
        {
            var cd = doc.ComponentDefinition;
            foreach (var f in suppressed) f.Suppressed = true;
            if (suppressed.Count > 0) doc.Update();
            var (top, bottom, thickness) = PlateFaces(cd);
            var edgePoints = EdgePoints(top, bottom);
            var F = Pockets.F;
            var segs = new List<Geometry>();
            var loops = new List<Polygon>();
            var arcs = new List<(double X, double Y, double R, Coordinate Mid)>();
            var skipped = new List<string>();
            double[][] frame;
            var edges = new[] { top, bottom }.SelectMany(f => f.Edges.Cast<Edge>()).ToList();
            bool plain = edges.All(e => e.GeometryType is CurveTypeEnum.kLineSegmentCurve or CurveTypeEnum.kCircularArcCurve or CurveTypeEnum.kCircleCurve);
            // The bottom face repeats most of the top's edges, a rounding error away; both would leave slivers that look like holes.
            // (Projecting takes care of that itself.)
            var seen = new List<double[]>();
            bool Again(double x, double y, double size)
            {
                if (!plain) return false;
                if (seen.Any(q => Math.Abs(q[0] - x) < 2e-3 && Math.Abs(q[1] - y) < 2e-3 && Math.Abs(q[2] - size) < 2e-3)) return true;
                seen.Add(new[] { x, y, size });
                return false;
            }
            void Line(double[] a, double[] b)
            {
                if (!Again((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, -Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2))))
                    segs.Add(F.CreateLineString(new[] { new Coordinate(a[0], a[1]), new Coordinate(b[0], b[1]) }));
            }
            void Arc(double[] c, double r, double[] a, double[] b, double sweep)
            {
                var pts = ArcPts(c[0], c[1], r, a, b, sweep);
                if (Again((pts[(pts.Count - 1) / 2].X + pts[pts.Count / 2].X) / 2, (pts[(pts.Count - 1) / 2].Y + pts[pts.Count / 2].Y) / 2, r)) return;     // middle, from either end
                segs.Add(F.CreateLineString(pts.ToArray()));
                arcs.Add((c[0], c[1], r, pts[pts.Count / 2]));
            }
            void Circle(double[] c, double r)
            {
                if (Again(c[0], c[1], r)) return;
                loops.Add(Pockets.Disk(c[0], c[1], r, 64));
                arcs.Add((c[0], c[1], r, new Coordinate(c[0] + r, c[1])));
            }
            var sk = cd.Sketches.Add(top);
            try
            {
                var tg = app.TransientGeometry;
                frame = new[] { (0.0, 0.0), (0.1, 0.0), (0.0, 0.1) }
                    .Select(p => V(sk.SketchToModelSpace(tg.CreatePoint2d(p.Item1, p.Item2)))).ToArray();
                double[] ax = Sub(frame[1], frame[0]), ay = Sub(frame[2], frame[0]);      // 0.1 cm long
                double[] To(Point p) { var d = Sub(V(p), frame[0]); return Pt(Dot(d, ax) * 100, Dot(d, ay) * 100); }
                // Projecting an edge into the sketch takes Inventor about 40 ms, so a plate of plain lines, arcs and circles
                // is read straight from its edges. Ends come from the vertices, which the edges on both sides share exactly.
                foreach (var e in edges)
                {
                    if (!plain) { try { sk.AddByProjectingEntity(e); } catch (Exception) { } continue; }
                    if (e.GeometryType == CurveTypeEnum.kCircleCurve) { var c = (Inventor.Circle)e.Geometry; Circle(To(c.Center), c.Radius * 10); continue; }
                    double[] s = To(e.StartVertex.Point), t = To(e.StopVertex.Point);
                    if (e.GeometryType == CurveTypeEnum.kLineSegmentCurve) { Line(s, t); continue; }
                    var arc = (Arc3d)e.Geometry;
                    double[] m = To(arc.Center), on = To(e.PointOnEdge);
                    double Turn(double[] p) { double w = Math.Atan2(p[1] - m[1], p[0] - m[0]) - Math.Atan2(s[1] - m[1], s[0] - m[0]); return w < 0 ? w + 2 * Math.PI : w; }
                    Arc(m, arc.Radius * 10, s, t, Turn(on) < Turn(t) ? Turn(t) : Turn(t) - 2 * Math.PI);     // the way round that passes `on`
                }
                foreach (SketchLine l in sk.SketchLines) Line(Pt(l.StartSketchPoint), Pt(l.EndSketchPoint));
                foreach (SketchArc a in sk.SketchArcs) Arc(Pt(a.CenterSketchPoint), a.Radius * 10, Pt(a.StartSketchPoint), Pt(a.EndSketchPoint), a.SweepAngle);
                foreach (SketchCircle c in sk.SketchCircles) Circle(Pt(c.CenterSketchPoint), c.Radius * 10);
                if (sk.SketchEllipses.Count > 0) skipped.Add($"{sk.SketchEllipses.Count} ellipse(s)");
                if (sk.SketchEllipticalArcs.Count > 0) skipped.Add($"{sk.SketchEllipticalArcs.Count} elliptical arc(s)");
                if (sk.SketchSplines.Count > 0) skipped.Add($"{sk.SketchSplines.Count} spline(s)");
            }
            finally { sk.Delete(); }

            if (segs.Count > 0)
            {
                var pg = new Polygonizer();
                pg.Add(Pockets.Union(segs));   // the union nodes the linework
                foreach (Polygon p in pg.GetPolygons()) loops.Add(F.CreatePolygon(p.Shell));
            }
            var uniq = new List<Polygon>();
            foreach (var p in loops.Where(p => p.Area > 0.05).OrderByDescending(p => p.Area))     // smaller is a sliver between two nearly equal arcs
                if (!uniq.Any(q => Math.Abs(p.Area - q.Area) < 0.5 && p.Centroid.Distance(q.Centroid) < 0.05)) uniq.Add(p);
            if (uniq.Count == 0) throw new ShaperException("Couldn't read the plate outline.");
            var outer = uniq[0];
            var mp = cd.MassProperties;
            return new Plate
            {
                Path = ((Document)doc).FullFileName, Name = ((Document)doc).DisplayName,
                Outer = outer,
                Holes = uniq.Skip(1).Where(p => outer.Contains(p.InteriorPoint)).ToList(),
                // true arcs/circles of the outer edge, so pockets that follow it get real arcs
                OuterArcs = arcs.Where(a => outer.ExteriorRing.Distance(F.CreatePoint(a.Mid)) < 0.05).Select(a => (a.X, a.Y, a.R)).ToList(),
                Skipped = skipped.Count > 0 ? string.Join(", ", skipped) : null,
                Frame = frame,
                Normal = V(((Plane)top.Geometry).Normal), Root = V(((Plane)top.Geometry).RootPoint),
                EdgePoints = edgePoints,
                ThicknessMm = thickness * 10, FaceAreaMm2 = top.Evaluator.Area * 100,
                Density = mp.Volume > 0 ? mp.Mass * 1000 / mp.Volume : 2.70,
                MassG = mp.Mass * 1000,
                HadPockets = suppressed.Count > 0 || Existing(cd).Count > 0,
            };
        }

        // The layout search and sketch outlines: pure geometry, safe off Inventor's thread. Best first;
        // "uniform" has one answer, "spokes" a few to choose from. `match`: a second plate to share the ribs.
        public static List<PocketPlan> Compute(Plate plate, PocketSettings s, Plate match = null)
        {
            var sw = Stopwatch.StartNew();
            var plates = match == null ? new[] { plate } : new[] { plate, match };
            var options = s.Uniform ? new List<Layout[]> { new[] { Pockets.MakeLayout(plate.Outer, plate.Holes, s, plate.OuterArcs) } }
                : Ribs.Layouts(s, plates.Select(p => (p.Outer, p.Holes, p.OuterArcs)).ToArray());
            return options.Select(o =>
            {
                var plans = o.Select((layout, i) =>
                {
                    var circles = layout.ArcCircles.ToList();
                    var drawings = layout.Pockets.AsParallel().AsOrdered().Select(p => Pockets.PocketDrawing(p, circles, s.CornerRadius)).ToList();
                    return new PocketPlan { Plate = plates[i], S = s, Layout = layout, Drawings = drawings, Seconds = sw.Elapsed.TotalSeconds };
                }).ToList();
                if (plans.Count > 1) plans[0].Match = plans[1];
                return plans[0];
            }).ToList();
        }

        // Preview picture; a matched pair is stacked, first plate on top.
        public static System.Drawing.Bitmap Picture(PocketPlan plan, string note = "")
        {
            static System.Drawing.Bitmap One(PocketPlan p, string note) => Pockets.Render(p.Plate.Outer, p.Plate.Holes, p.Layout,
                $"{p.Plate.Name}: {p.Layout.Pockets.Count} pockets, ~{p.RemovedG:0.0} g removed{note}");
            var a = One(plan, note);
            if (plan.Match == null) return a;
            using (a)
            using (var b = One(plan.Match, ""))
            {
                var both = new System.Drawing.Bitmap(Math.Max(a.Width, b.Width), a.Height + b.Height);
                using var g = System.Drawing.Graphics.FromImage(both);
                g.Clear(System.Drawing.Color.White);
                g.DrawImage(a, 0, 0, a.Width, a.Height);
                g.DrawImage(b, 0, a.Height, b.Width, b.Height);
                return both;
            }
        }

        static Face MatchFace(PartComponentDefinition cd, double[] normal, double[] root)
        {
            Face best = null;
            foreach (var f in PlanarFaces(cd))
            {
                var pl = (Plane)f.Geometry;
                if (Math.Abs(Dot(V(pl.Normal), normal)) > 0.9999 && Math.Abs(Dot(Sub(V(pl.RootPoint), root), normal)) < 1e-4 &&
                    (best == null || f.Evaluator.Area > best.Evaluator.Area))
                    best = f;
            }
            return best ?? throw new ShaperException("The plate's face has moved since the preview; preview again.");
        }

        // Affine map from plan sketch coords (mm) to this sketch's coords (mm).
        static AffineTransformation FrameAffine(Inventor.Application app, PlanarSketch sk, double[][] frame)
        {
            var tg = app.TransientGeometry;
            var p = frame.Select(f => { var q = sk.ModelToSketchSpace(tg.CreatePoint(f[0], f[1], f[2])); return new[] { q.X * 10, q.Y * 10 }; }).ToArray();
            double a = p[1][0] - p[0][0], d = p[1][1] - p[0][1], b = p[2][0] - p[0][0], e = p[2][1] - p[0][1];
            if (Math.Abs(Math.Abs(a * e - b * d) - 1) > 1e-3) throw new ShaperException("Sketch frame isn't rigid; preview again.");
            return new AffineTransformation(a, b, p[0][0], d, e, p[0][1]);
        }

        static (int Lines, int Arcs) Draw(Inventor.Application app, PlanarSketch sk, List<Drawing> drawings)
        {
            var tg = app.TransientGeometry;
            Point2d P(double[] q) => tg.CreatePoint2d(q[0] / 10.0, q[1] / 10.0);
            int lines = 0, arcs = 0;
            sk.DeferUpdates = true;
            try
            {
                foreach (var dr in drawings)
                {
                    var made = new List<SketchEntity>();
                    foreach (var e in dr.Ents)
                    {
                        if (!e.Arc) { made.Add((SketchEntity)sk.SketchLines.AddByTwoPoints(P(e.P), P(e.Q))); lines++; }
                        else { made.Add((SketchEntity)sk.SketchArcs.AddByCenterStartEndPoint(P(e.C), P(e.P), P(e.Q), e.Ccw)); arcs++; }
                    }
                    for (int i = 0; i < made.Count; i++)
                    {
                        var (s1, e1) = Ends(made[i]);
                        var (s2, e2) = Ends(made[(i + 1) % made.Count]);
                        (double D, SketchPoint A, SketchPoint B) best = (double.MaxValue, null, null);
                        foreach (var pa in new[] { s1, e1 })
                            foreach (var pb in new[] { s2, e2 })
                            {
                                double d = Math.Sqrt(Math.Pow(pa.Geometry.X - pb.Geometry.X, 2) + Math.Pow(pa.Geometry.Y - pb.Geometry.Y, 2));
                                if (d < best.D) best = (d, pa, pb);
                            }
                        if (best.D < 1e-6) try { best.A.Merge(best.B); } catch (Exception) { }  // already coincident
                    }
                }
            }
            finally { sk.DeferUpdates = false; }
            return (lines, arcs);

            static (SketchPoint, SketchPoint) Ends(SketchEntity e) => e is SketchLine l
                ? (l.StartSketchPoint, l.EndSketchPoint)
                : (((SketchArc)e).StartSketchPoint, ((SketchArc)e).EndSketchPoint);
        }

        // Edges of the cut that run through the plate at a sharpened pocket corner.
        static List<Edge> CornerEdges(PlanarSketch sk, PartFeature feature, List<double[]> corners, double thicknessCm, double tolMm = 0.05)
        {
            var o = new List<Edge>();
            var seen = new HashSet<int>();
            foreach (Face face in feature.Faces)
                foreach (Edge edge in face.Edges)
                {
                    if (!seen.Add(edge.TransientKey)) continue;
                    Point p1 = edge.StartVertex.Point, p2 = edge.StopVertex.Point;
                    if (Math.Abs(p1.DistanceTo(p2) - thicknessCm) > 1e-3) continue;
                    Point2d q1 = sk.ModelToSketchSpace(p1), q2 = sk.ModelToSketchSpace(p2);
                    double ax = q1.X * 10, ay = q1.Y * 10;
                    if (Math.Sqrt(Math.Pow(ax - q2.X * 10, 2) + Math.Pow(ay - q2.Y * 10, 2)) > tolMm) continue;
                    if (corners.Any(c => Math.Sqrt((ax - c[0]) * (ax - c[0]) + (ay - c[1]) * (ay - c[1])) < tolMm)) o.Add(edge);
                }
            return o;
        }

        // Fillet as many edges as possible; split a batch Inventor refuses.
        static (List<FilletFeature> Made, int Failed) Fillet(Inventor.Application app, PartComponentDefinition cd, List<Edge> edges, double radiusCm)
        {
            var made = new List<FilletFeature>();
            int failed = 0;
            void Attempt(List<Edge> batch)
            {
                if (batch.Count == 0) return;
                var ec = app.TransientObjects.CreateEdgeCollection();
                foreach (var e in batch) ec.Add(e);
                try
                {
                    var f = cd.Features.FilletFeatures.AddSimple(ec, radiusCm);
                    if (f.HealthStatus != HealthStatusEnum.kUpToDateHealth) { f.Delete(); throw new Exception("unhealthy fillet"); }
                    made.Add(f);
                }
                catch (Exception)
                {
                    if (batch.Count == 1) { failed++; return; }
                    int mid = batch.Count / 2;
                    Attempt(batch.Take(mid).ToList());
                    Attempt(batch.Skip(mid).ToList());
                }
            }
            Attempt(edges);
            for (int i = 0; i < made.Count; i++) made[i].Name = i == 0 ? FilletFeature : $"{FilletFeature} {i + 1}";
            return (made, failed);
        }

        static List<string> DeletePockets(PartComponentDefinition cd)
        {
            var removed = new List<string>();
            foreach (var prefix in new[] { FilletFeature, PocketFeature })
                foreach (var f in cd.Features.Cast<PartFeature>().Where(f => f.Name.StartsWith(prefix)).ToList())
                {
                    removed.Add(f.Name);
                    f.Delete();
                }
            foreach (var sk in cd.Sketches.Cast<PlanarSketch>().Where(s => s.Name.StartsWith(PocketFeature)).ToList())
            {
                removed.Add(sk.Name);
                sk.Delete();
            }
            return removed;
        }

        // Edit a part the way the UI does (its own window), as one undo step, then go back.
        static T Edit<T>(Inventor.Application app, string path, string what, Func<PartDocument, T> fn)
        {
            var previous = app.ActiveDocument;
            var doc = (PartDocument)app.Documents.Open(path, true);
            var tx = app.TransactionManager.StartTransaction((_Document)doc, what);
            try
            {
                var r = fn(doc);
                tx.End();
                return r;
            }
            catch (Exception)
            {
                tx.Abort();   // the part goes back exactly as it was
                throw;
            }
            finally
            {
                if (previous != null && previous != (Document)doc) try { previous.Activate(); } catch (Exception) { }
            }
        }

        public static List<string> Remove(Inventor.Application app, string path) =>
            Edit(app, path, "Shaper: remove pockets", doc =>
            {
                var removed = DeletePockets(doc.ComponentDefinition);
                if (removed.Count > 0) doc.Update();
                return removed;
            });

        public static PocketResult Apply(Inventor.Application app, PocketPlan plan) =>
            Edit(app, plan.Plate.Path, "Shaper: lightening pockets", doc =>
            {
                var sw = Stopwatch.StartNew();
                var cd = doc.ComponentDefinition;
                var geo = plan.Plate;
                if (DeletePockets(cd).Count > 0) doc.Update();   // replaced; the transaction keeps them if this fails
                double massBefore = cd.MassProperties.Mass * 1000;
                var face = MatchFace(cd, geo.Normal, geo.Root);
                var (top, bottom, _) = PlateFaces(cd);
                if (!SamePoints(EdgePoints(top, bottom), geo.EdgePoints))
                    throw new ShaperException("The plate's holes or outline changed since the preview; preview again.");

                var sk = cd.Sketches.Add(face);
                sk.Name = PocketSketch;
                var A = FrameAffine(app, sk, geo.Frame);
                var drawings = plan.Drawings;
                var m = A.MatrixEntries;
                bool same = new[] { m[0] - 1, m[1], m[2], m[3], m[4] - 1, m[5] }.All(x => Math.Abs(x) < 1e-9);
                if (!same)   // a different sketch frame: redraw the transformed pockets
                {
                    var circles = plan.Layout.ArcCircles.Select(c =>
                    {
                        var q = A.Transform(new Coordinate(c.X, c.Y), new Coordinate());
                        return (q.X, q.Y, c.R);
                    }).ToList();
                    drawings = plan.Layout.Pockets.Select(p => Pockets.PocketDrawing(Pockets.Orient((Polygon)A.Transform(p)), circles, plan.S.CornerRadius)).ToList();
                }
                var (lines, arcs) = Draw(app, sk, drawings);
                var prof = sk.Profiles.AddForSolid();
                if (prof.Count != drawings.Count)
                    throw new ShaperException($"The sketch formed {prof.Count} closed loops instead of {drawings.Count}; nothing was cut.");
                var ext = cd.Features.ExtrudeFeatures;
                var def = ext.CreateExtrudeDefinition(prof, PartFeatureOperationEnum.kCutOperation);
                def.SetThroughAllExtent(PartFeatureExtentDirectionEnum.kSymmetricExtentDirection);
                var feature = ext.Add(def);
                feature.Name = PocketFeature;
                if (feature.HealthStatus != HealthStatusEnum.kUpToDateHealth)
                    throw new ShaperException($"The pocket cut came out unhealthy ({feature.HealthStatus}); nothing was cut.");

                var corners = drawings.SelectMany(d => d.Corners).ToList();
                var edges = CornerEdges(sk, (PartFeature)feature, corners, geo.ThicknessMm / 10);
                var (fillets, failed) = Fillet(app, cd, edges, plan.S.CornerRadius / 10);
                doc.Update();
                double massAfter = cd.MassProperties.Mass * 1000;
                var r = new PocketResult
                {
                    Pockets = drawings.Count, Corners = corners.Count, CornersFilleted = edges.Count - failed, CornersFailed = failed,
                    Lines = lines, Arcs = arcs, MassBeforeG = massBefore, MassAfterG = massAfter, Seconds = sw.Elapsed.TotalSeconds,
                };
                double expected = plan.RemovedG;
                if (expected > 0 && Math.Abs((massBefore - massAfter) - expected) > Math.Max(2.0, 0.05 * expected))
                    r.Warning = "Removed mass differs from the preview by more than 5%; check the part.";
                if (edges.Count < corners.Count) r.Warning = (r.Warning + $" {corners.Count - edges.Count} corner(s) not found for filleting.").Trim();
                return r;
            });
    }
}

// Auto-assembly, step 2: gears and belts from the layout sketch. Pitch circles are construction
// circles centred on a hole stack, in a plate's sketches or the assembly's own. Two on different
// stacks are a belt when a sketch line is tangent to both, and meshing gears when their centres
// are exactly the sum of the radii apart. The belt type or gear pitch is the one that gives both
// a whole number of teeth.

using System;
using System.Collections.Generic;
using System.Linq;
using Inventor;
using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace ShaperAddIn
{
    public class PitchCircle
    {
        public Stack S;
        public double R;          // cm
        public int Plate;         // the plate whose sketch has it; 0 = an assembly sketch
        public double[] Q;        // its centre on the sketch plane (assembly space): how far out the part goes
    }

    public class Drive
    {
        public string Kind;       // "belt" or "gear"
        public PitchCircle A, B;
        public string Type;       // belt profile or gear pitch name; null when nothing fits whole teeth
        public double Module;     // gears: mm
        public int ZA, ZB;
        public double CenterMm;
        // Kind "pulleys": one belt around three or more pulleys (in order around the belt)
        public List<PitchCircle> Circles;
        public List<int> Teeth;
        public double LengthMm;   // belt pitch length around them
    }

    public partial class Core
    {
        public static readonly (string Name, double Module)[] GearPitches =
            { ("20 DP", 1.27), ("MOD 0.8", 0.8), ("32 DP", 0.79375), ("MOD 1", 1.0), ("24 DP", 25.4 / 24), ("MOD 1.5", 1.5) };

        // A whole tooth count (8 or more) when x is within 0.03 of one.
        public static int? Whole(double x) => Math.Abs(x - Math.Round(x)) < 0.03 && Math.Round(x) >= 8 ? (int)Math.Round(x) : null;

        // Belt type for two pitch diameters (mm): the first profile giving both whole teeth.
        public static (string Type, int ZA, int ZB)? BeltFor(double pdA, double pdB)
        {
            foreach (var b in BeltProfiles)
                if (Whole(pdA * Math.PI / b.Pitch) is int a && Whole(pdB * Math.PI / b.Pitch) is int z) return (b.Name, a, z);
            return null;
        }

        public static (string Type, double Module, int ZA, int ZB)? GearFor(double pdA, double pdB)
        {
            foreach (var (name, m) in GearPitches)
                if (Whole(pdA / m) is int a && Whole(pdB / m) is int z) return (name, m, a, z);
            return null;
        }

        // Pitch length of a belt around circles given counter-clockwise (x, y, r in mm): outer
        // tangent between each pair in turn plus the arc it wraps on each circle.
        public static double BeltLength(IList<(double X, double Y, double R)> c)
        {
            int n = c.Count;
            var alpha = new double[n];   // outward normal of the tangent leaving circle i
            double len = 0;
            for (int i = 0; i < n; i++)
            {
                var (a, b) = (c[i], c[(i + 1) % n]);
                double dx = b.X - a.X, dy = b.Y - a.Y, d = Math.Sqrt(dx * dx + dy * dy);
                alpha[i] = Math.Atan2(dy, dx) - Math.PI / 2 + Math.Asin((a.R - b.R) / d);
                len += Math.Sqrt(d * d - (a.R - b.R) * (a.R - b.R));
            }
            for (int i = 0; i < n; i++)
            {
                double turn = alpha[(i + 1) % n] - alpha[i];
                turn = ((turn % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);
                len += c[(i + 1) % n].R * turn;
            }
            return len;
        }

        static double Dist2d(Point2d p, Point2d a, Point2d b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, l = Math.Sqrt(dx * dx + dy * dy);
            return l < 1e-9 ? double.MaxValue : Math.Abs(dx * (a.Y - p.Y) - (a.X - p.X) * dy) / l;
        }

        // Call after FindStacks (it collects the plates). Drives whose stacks already carry a part
        // of about that size are left out.
        public List<Drive> FindDrives(List<Stack> stacks)
        {
            var (_, asm) = ActiveAssembly();
            var circles = new List<PitchCircle>();
            var belts = new List<(PitchCircle A, PitchCircle B, int Lines)>();   // Lines: sketch lines tangent to both

            void Read(PlanarSketch sk, Matrix toAsm, int plate)
            {
                double[] skN;
                try
                {
                    var n = ((Plane)sk.PlanarEntityGeometry).Normal;
                    if (toAsm != null) n.TransformBy(toAsm);
                    skN = U(n);
                }
                catch (System.Exception) { return; }
                var local = new List<(Point2d O, double R, PitchCircle P)>();   // centre read once: the line loop below asked for it per line
                foreach (SketchCircle c in sk.SketchCircles)
                {
                    if (!c.Construction) continue;
                    var o2 = c.CenterSketchPoint.Geometry;
                    var p = sk.SketchToModelSpace(o2);
                    if (toAsm != null) p.TransformBy(toAsm);
                    var q = P(p);
                    // not a hole's own outline (a pinion's pitch circle can be smaller than its motor's hole)
                    var s = stacks.FirstOrDefault(x => Math.Abs(Dot(x.N, skN)) > 0.9999 && LineDist(x.P, x.N, q) < StackTol
                                                       && x.Holes.All(h => Math.Abs(h.R - c.Radius) > 0.005));
                    if (s == null) continue;
                    var pc = circles.FirstOrDefault(x => x.S == s && Math.Abs(x.R - c.Radius) < 1e-3);
                    if (pc == null) circles.Add(pc = new PitchCircle { S = s, R = c.Radius, Plate = plate, Q = q });
                    local.Add((o2, c.Radius, pc));
                }
                if (local.Count < 2) return;   // no belt without two pitch circles: skip reading every line of the sketch
                foreach (SketchLine l in sk.SketchLines)
                {
                    Point2d a = l.StartSketchPoint.Geometry, b = l.EndSketchPoint.Geometry;
                    var t = local.Where(x => Math.Abs(Dist2d(x.O, a, b) - x.R) < 0.005)
                        .Select(x => x.P).Distinct().ToList();
                    if (t.Count != 2 || t[0].S == t[1].S) continue;
                    int k = belts.FindIndex(x => (x.A == t[0] && x.B == t[1]) || (x.A == t[1] && x.B == t[0]));
                    if (k < 0) belts.Add((t[0], t[1], 1));
                    else belts[k] = (belts[k].A, belts[k].B, belts[k].Lines + 1);
                }
            }

            foreach (var (o, plate) in _plates.Concat(_others.Select(x => (x, 0))))   // 0: not a plate (as an assembly sketch)
                foreach (PlanarSketch sk in ((PartComponentDefinition)o.Definition).Sketches)
                    try { Read(sk, o.Transformation, plate); } catch (System.Exception e) { Log.Write($"sketch {sk.Name}: {e.Message}"); }
            foreach (PlanarSketch sk in asm.Sketches)
                try { Read(sk, null, 0); } catch (System.Exception e) { Log.Write($"sketch {sk.Name}: {e.Message}"); }

            double Center(PitchCircle a, PitchCircle b) => LineDist(a.S.P, a.S.N, b.S.P) * 10;
            var drives = new List<Drive>();
            // A belt drawn with both sides wins; a single tangent line only counts when neither circle
            // already has a two-sided belt (a line can graze another circle at the same distance).
            var sided = belts.Where(x => x.Lines >= 2).SelectMany(x => new[] { x.A, x.B }).ToHashSet();
            var kept = belts.Where(x => x.Lines >= 2 || !(sided.Contains(x.A) || sided.Contains(x.B))).ToList();
            // circles joined by belt lines are one belt: two pulleys go through the belt card, three or
            // more (motor -> two rollers -> back) get their pulleys and the belt size
            var groups = new List<List<PitchCircle>>();
            foreach (var (a, b, _) in kept)
            {
                var ga = groups.FirstOrDefault(g => g.Contains(a));
                var gb = groups.FirstOrDefault(g => g.Contains(b));
                if (ga == null && gb == null) groups.Add(new List<PitchCircle> { a, b });
                else if (ga == null) gb.Add(a);
                else if (gb == null) ga.Add(b);
                else if (ga != gb) { ga.AddRange(gb); groups.Remove(gb); }
            }
            foreach (var g in groups)
            {
                if (g.Count == 2)
                {
                    PitchCircle a = g[0], b = g[1];
                    var fit = BeltFor(a.R * 20, b.R * 20);
                    drives.Add(new Drive { Kind = "belt", A = a, B = b, CenterMm = Center(a, b), Type = fit?.Type, ZA = fit?.ZA ?? 0, ZB = fit?.ZB ?? 0 });
                    continue;
                }
                // counter-clockwise around their middle, in the plane across the axes
                var n = g[0].S.N;
                var u = Perp(n);
                var v = Cross(n, u);
                var pts = g.Select(x => (C: x, X: Dot(x.S.P, u) * 10, Y: Dot(x.S.P, v) * 10)).ToList();
                double mx = pts.Average(q => q.X), my = pts.Average(q => q.Y);
                pts = pts.OrderBy(q => Math.Atan2(q.Y - my, q.X - mx)).ToList();
                var prof = BeltProfiles.FirstOrDefault(b => g.All(x => Whole(x.R * 20 * Math.PI / b.Pitch) != null));
                drives.Add(new Drive
                {
                    Kind = "pulleys", A = pts[0].C, B = pts[1].C, Circles = pts.Select(q => q.C).ToList(), Type = prof?.Name,
                    Teeth = prof == null ? null : pts.Select(q => Whole(q.C.R * 20 * Math.PI / prof.Pitch).Value).ToList(),
                    LengthMm = BeltLength(pts.Select(q => (q.X, q.Y, q.C.R * 10)).ToList()),
                });
            }
            for (int i = 0; i < circles.Count; i++)
                for (int j = i + 1; j < circles.Count; j++)
                {
                    PitchCircle a = circles[i], b = circles[j];
                    if (a.S == b.S || Math.Abs(Dot(a.S.N, b.S.N)) < 0.9999) continue;
                    double c = Center(a, b);
                    if (Math.Abs(c - (a.R + b.R) * 10) > 0.1) continue;
                    // the first pitch with whole teeth that the library has both gears for, else the first with whole teeth
                    var fit = GearPitches.Select(g => (g.Name, g.Module, A: Whole(a.R * 20 / g.Module), B: Whole(b.R * 20 / g.Module)))
                                  .Where(g => g.A != null && g.B != null)
                                  .Select(g => ((string Type, double Module, int ZA, int ZB)?)(g.Name, g.Module, g.A.Value, g.B.Value))
                                  .OrderBy(g => LibraryGears(g.Value.Module, g.Value.ZA).Count > 0 && LibraryGears(g.Value.Module, g.Value.ZB).Count > 0 ? 0 : 1)
                                  .FirstOrDefault() ?? GearFor(a.R * 20, b.R * 20);
                    drives.Add(new Drive { Kind = "gear", A = a, B = b, CenterMm = c, Type = fit?.Type, Module = fit?.Module ?? 0, ZA = fit?.ZA ?? 0, ZB = fit?.ZB ?? 0 });
                }
            return drives.Where(d => !(d.Circles ?? new List<PitchCircle> { d.A, d.B }).Any(HasDisc)).ToList();
        }

        // Hardware centred on the circle's axis and at least 60% as wide: already there.
        bool HasDisc(PitchCircle c)
        {
            foreach (var (lo, hi) in _hardware)
            {
                var mid = Mul(Add(lo, hi), 0.5);
                if (LineDist(c.S.P, c.S.N, mid) > 0.1) continue;
                double across = Enumerable.Range(0, 3).Max(i => (hi[i] - lo[i]) / 2 * (1 - Math.Abs(c.S.N[i])));
                if (across >= 0.6 * c.R) return true;
            }
            return false;
        }

        // Where a drive's pulley or gear goes on its stack: the plate whose sketch drew it (else
        // the stack's first plate), on that plate's face toward the other plates.
        public Edge DriveRim(PitchCircle c, int plate = -1)
        {
            var plates = c.S.Plates();
            int want = plate >= 0 ? plate : c.Plate;
            int k = plates.FindIndex(p => p[0].Plate == want);
            if (k < 0) k = 0;
            var h = plates[k][0];
            return k == plates.Count - 1 && plates.Count > 1 ? h.Low : h.High;
        }

        // --- gears ----------------------------------------------------------------------------------
        // Library gears with this tooth count whose measured outside diameter is module x (teeth + 2).
        public List<Part> LibraryGears(double module, int teeth, string bore = null)
        {
            if (Lib == null) return new List<Part>();
            EnsureMeasured("gear");
            double od = module * (teeth + 2);
            // a name without a tooth count (WCP-0683) is matched by its measured outside diameter alone
            return Lib.OfType("gear").Where(p => (Calc.Teeth(p.name.Replace('_', ' ') + " " + p.Title) ?? teeth) == teeth
                    && p.dims?.box is { Count: 3 } b && Math.Abs(b[2] - od) < 0.6 && (bore == null || Names.Bore(p) == bore))
                .OrderBy(p => p.Title.Length).ToList();
        }

        // A spur gear along +Z from the origin: straight-flanked (20 degree) tooth spaces cut into a
        // disc. Right pitch, outside and root diameters; not a true involute.
        public string GearFile(double module, int teeth, Bore bore, double widthMm)
        {
            string path = IOPath.Combine(GeneratedDir, Safe($"Gear m{module:0.###} {teeth}T {bore.Name} {widthMm:0.#}mm") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double rp = module * teeth / 20, ro = rp + module / 10, rr = rp - 1.25 * module / 10, w = widthMm / 10;
            double boreR = bore.Size / 20 * (bore.Hex ? 2 / Math.Sqrt(3) : 1);
            if (boreR > rr - 0.1) throw new ShaperException($"A {bore.Name} bore doesn't fit a {teeth}T gear.");
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var xy = cd.WorkPlanes[3];
                var o = _tg.CreatePoint2d(0, 0);
                var sk = SketchOn(cd, xy);
                sk.SketchCircles.AddByCenterRadius(o, ro);
                Extrude(cd, sk, w, PartFeatureOperationEnum.kNewBodyOperation);
                // a tooth space is half the circular pitch wide on the pitch circle, flanks at 20 degrees
                double half = Math.PI * module / 4 / 10, tan = Math.Tan(20 * Math.PI / 180), rOut = ro + 0.05;
                double W(double r) => half + (r - rp) * tan;
                sk = SketchOn(cd, xy);
                for (int i = 0; i < teeth; i++)
                {
                    double a = 2 * Math.PI * (i + 0.5) / teeth, ca = Math.Cos(a), sa = Math.Sin(a);
                    Point2d Q(double r, double w) => _tg.CreatePoint2d(r * ca - w * sa, r * sa + w * ca);
                    var l1 = sk.SketchLines.AddByTwoPoints(Q(rr, -W(rr)), Q(rOut, -W(rOut)));
                    var l2 = sk.SketchLines.AddByTwoPoints(l1.EndSketchPoint, Q(rOut, W(rOut)));
                    var l3 = sk.SketchLines.AddByTwoPoints(l2.EndSketchPoint, Q(rr, W(rr)));
                    sk.SketchLines.AddByTwoPoints(l3.EndSketchPoint, l1.StartSketchPoint);
                }
                Extrude(cd, sk, w, PartFeatureOperationEnum.kCutOperation);
                sk = SketchOn(cd, xy);
                if (bore.Hex) sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(bore.Size / 20, 0), false);
                else sk.SketchCircles.AddByCenterRadius(o, bore.Size / 20);
                Extrude(cd, sk, 0, PartFeatureOperationEnum.kCutOperation);
                SetLook(doc, "Aluminum 6061", null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"{teeth}T spur gear, module {module:0.###}, {widthMm:0.#} mm, {bore.Name} bore (Shaper)");
            return path;
        }

        // midAt: cm out from the plate face to the gear's middle (its layout sketch); NaN: back on the face
        Placed PlaceGear(string libPath, double module, int teeth, Bore bore, double widthMm, HoleInfo h, double midAt = double.NaN)
        {
            if (libPath != null) return Lifted(PlaceLibraryDisc(libPath, h), h, bore, midAt);
            var outward = Mul(h.Dir, -1);
            return Lifted(new Placed { Path = GearFile(module, teeth, bore, widthMm), M = Frame(h.Center, Perp(outward), outward), MidCm = widthMm / 20 }, h, bore, midAt);
        }

        public List<(string Path, Matrix M)> PreviewGear(Edge rim, string libPath, double module, int teeth, Bore bore, double widthMm, double midAt = double.NaN) =>
            Items(PlaceGear(libPath, module, teeth, bore, widthMm, Hole(rim), midAt)).ToList();

        public ComponentOccurrence CommitGear(Edge rim, string libPath, double module, int teeth, Bore bore, double widthMm, double midAt = double.NaN) =>
            CommitDisc(rim, PlaceGear(libPath, module, teeth, bore, widthMm, Hole(rim), midAt), libPath);

        // How far out from the rim's plate face a pitch circle's sketch is (cm), NaN when on the face or behind it.
        public double MidAt(PitchCircle c, Edge rim)
        {
            if (c?.Q == null) return double.NaN;
            var h = Hole(rim);
            double d = Dot(Sub(c.Q, h.Center), Mul(h.Dir, -1));
            return d > 0.05 ? d : double.NaN;
        }

        static string PointKey(double[] p) => string.Join(",", p.Select(v => v.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)));

        // A single pulley (for belts around three or more): library part, or generated.
        Placed PlaceOnePulley(Edge rim, BeltProfile b, int teeth, Bore bore, double widthMm, string libPath, double midAt = double.NaN)
        {
            var h = Hole(rim);
            return Lifted(PlacePulley(libPath, new BeltPlan { Belt = b, Bore = bore, WidthMm = widthMm }, teeth, h), h, bore, midAt);
        }

        public List<(string Path, Matrix M)> PreviewPulley(Edge rim, BeltProfile b, int teeth, Bore bore, double widthMm, string libPath)
        {
            return Items(PlaceOnePulley(rim, b, teeth, bore, widthMm, libPath)).ToList();
        }

        public void CommitPulley(Edge rim, BeltProfile b, int teeth, Bore bore, double widthMm, string libPath) =>
            CommitDisc(rim, PlaceOnePulley(rim, b, teeth, bore, widthMm, libPath), libPath);

        // The belt around pulleys on these rims (all on one plate face), centred on the pulleys' teeth.
        // libs: each pulley's library file or null (generated), as the pulleys were placed.
        (string Path, Matrix M) LoopBelt(List<Edge> rims, BeltProfile b, List<int> teeth, List<Bore> bores, double widthMm, List<string> libs, double lengthMm, List<double> mids)
        {
            var h0 = Hole(rims[0]);
            var outward = Mul(h0.Dir, -1);
            var u = Perp(outward);
            var v = Cross(outward, u);
            var pts = rims.Select((r, i) => { var c = Sub(Hole(r).Center, h0.Center); return (X: Dot(c, u) * 10, Y: Dot(c, v) * 10, Teeth: teeth[i]); }).ToList();
            double mx = pts.Average(q => q.X), my = pts.Average(q => q.Y);
            pts = pts.OrderBy(q => Math.Atan2(q.Y - my, q.X - mx)).ToList();   // counter-clockwise
            var first = PlaceOnePulley(rims[0], b, teeth[0], bores[0], widthMm, libs[0], mids[0]);
            double mid = first.Lift + first.MidCm;   // the first pulley's tooth middle
            return (LoopBeltFile(b, pts, widthMm, lengthMm), Frame(Add(h0.Center, Mul(outward, mid - widthMm / 20)), u, outward));
        }

        // bores: each pulley's (a motor shaft's differs from the others)
        public List<(string Path, Matrix M)> PreviewPulleys(List<Edge> rims, BeltProfile b, List<int> teeth, List<Bore> bores, double widthMm, List<string> libs, double lengthMm, List<double> mids = null)
        {
            mids ??= rims.Select(_ => double.NaN).ToList();
            return rims.SelectMany((r, i) => Items(PlaceOnePulley(r, b, teeth[i], bores[i], widthMm, libs[i], mids[i])))
                .Append(LoopBelt(rims, b, teeth, bores, widthMm, libs, lengthMm, mids)).ToList();
        }

        public void CommitPulleys(List<Edge> rims, BeltProfile b, List<int> teeth, List<Bore> bores, double widthMm, List<string> libs, double lengthMm, List<double> mids = null)
        {
            mids ??= rims.Select(_ => double.NaN).ToList();
            for (int i = 0; i < rims.Count; i++) CommitDisc(rims[i], PlaceOnePulley(rims[i], b, teeth[i], bores[i], widthMm, libs[i], mids[i]), libs[i]);
            var (path, m) = LoopBelt(rims, b, teeth, bores, widthMm, libs, lengthMm, mids);
            var (doc, asm) = ActiveAssembly();
            Tx(doc, "Shaper: belt", () => asm.Occurrences.Add(Keep(doc, path), m));   // placed exactly where the pulleys put it
        }

        // Coaxial with the hole; a generated part's back also flush on the plate face.
        ComponentOccurrence CommitDisc(Edge rim, Placed g, string libPath)
        {
            var (doc, asm) = ActiveAssembly();
            var h = Hole(rim);
            var plate = PlateFace(rim);
            ComponentOccurrence placed = null;
            Tx(doc, "Shaper: gear or pulley", () =>
            {
                var occ = placed = asm.Occurrences.Add(Keep(doc, g.Path), g.M);
                Anchored(doc, new object[] { h.Face, plate }.Where(x => x != null), () =>
                {
                    var cons = asm.Constraints;
                    if (g.AxisIndex >= 0 && h.Face != null)
                        cons.AddMateConstraint(AxisProxy(occ, g.AxisIndex), h.Face, 0.0, InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);
                    if (libPath == null && plate != null && g.Lift <= 0)
                    {
                        occ.CreateGeometryProxy(((PartComponentDefinition)occ.Definition).WorkPlanes[3], out object xy);
                        cons.AddFlushConstraint(xy, plate, 0.0);
                    }
                    else occ.Transformation = g.M;   // the axis mate slides its origin onto the hole: put it back (on the plate, or out at its sketch)
                    if (g.Twin != null)   // a pulley's second end, back to back with the first
                    {
                        var ot = asm.Occurrences.Add(Keep(doc, g.Path), g.Twin);
                        if (g.AxisIndex >= 0 && h.Face != null)
                            cons.AddMateConstraint(AxisProxy(ot, g.AxisIndex), h.Face, 0.0, InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);
                        ot.Transformation = g.Twin;
                    }
                });
            });
            if (libPath != null) AddRecent(libPath);
            return placed;
        }

        // Meshing gears: the models' tooth phases are arbitrary, so the teeth overlap. Turn gear B by eighths of
        // a tooth to the phase that overlaps least, and everything else on its shaft with it (the hex bores stay
        // lined up); a motor's pinion turns alone. Run after the shaft's spacers are in.
        public void ClockMesh(ComponentOccurrence a, ComponentOccurrence b, Stack s, int teethB)
        {
            var (doc, asm) = ActiveAssembly();
            double Overlap()
            {
                var c1 = App.TransientObjects.CreateObjectCollection(); c1.Add(a);
                var c2 = App.TransientObjects.CreateObjectCollection(); c2.Add(b);
                try { return asm.AnalyzeInterference(c1, c2).Cast<InterferenceResult>().Sum(r => r.Volume); }
                catch (Exception) { return 0; }
            }
            Matrix Turn(double ang) { var m = _tg.CreateMatrix(); m.SetToRotation(ang, Vec(s.N), Pt(s.P)); return m; }
            double best = Overlap(), pick = 0;
            if (best < 1e-6) return;
            var start = b.Transformation;
            for (int k = 1; k < 8 && best > 1e-6; k++)
            {
                double ang = k * 2 * Math.PI / teethB / 8;
                var t = start.Copy();
                t.TransformBy(Turn(ang));
                b.Transformation = t;
                double v = Overlap();
                if (v < best) (best, pick) = (v, ang);
            }
            b.Transformation = start;
            if (pick == 0) return;
            var on = new List<ComponentOccurrence> { b };
            if (s.ShaftBore == null)
                foreach (ComponentOccurrence o in asm.Occurrences)
                {
                    if (o.Grounded || on.Contains(o)) continue;
                    var box = o.RangeBox;
                    if (LineDist(s.P, s.N, Mul(Add(P(box.MinPoint), P(box.MaxPoint)), 0.5)) < 0.05) on.Add(o);
                }
            Tx(doc, "Shaper: clock gears", () =>
            {
                foreach (var o in on) { var t = o.Transformation; t.TransformBy(Turn(pick)); o.Transformation = t; }
            });
            Log.Write($"clock: {b.Name} turned {pick * 180 / Math.PI:0.00} deg with {on.Count - 1} parts on its shaft; overlap {best * 1000:0.#} mm3");
        }
    }
}

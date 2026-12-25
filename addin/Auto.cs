// Auto-assembly, step 1: find the hole stacks that the plates in an assembly line up for, so
// the card can offer a bearing + shaft for each bearing-sized stack and a bolt through each
// small one, all inserted in one go (one undo).
//
// A stack is holes in two or more different plates on one axis (within 0.25 mm). Plates are
// the assembly's own parts: library, Content Center and Shaper-generated parts are hardware,
// and a stack that already has hardware on its axis is skipped, so running it again only
// offers what is still empty.

using System;
using System.Collections.Generic;
using System.Linq;
using Inventor;
using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace ShaperAddIn
{
    // One plate's hole on a stack's axis. T runs along the stack's axis (cm).
    public class StackHole
    {
        public int Plate;                // index of the plate occurrence, for grouping
        public string PlateName;
        public double R, TLow, THigh;    // cm
        public Edge Low, High;           // rims at TLow and THigh
        public Face Face;
    }

    public class Stack
    {
        public double[] P, N;            // a point on the axis and its direction
        public List<StackHole> Holes = new();
        public bool Filled;              // hardware already on its axis
        public string ShaftBore;         // a motor's shaft (one plate, its pulley's or pinion's bore); null for holes
        public string Motor;             // that motor's name, for speeds
        // per plate along the axis: its narrowest and widest hole on this axis
        public List<List<StackHole>> Plates() => Holes.GroupBy(h => h.Plate).Select(g => g.OrderBy(h => h.R).ToList())
            .OrderBy(g => g.Min(h => h.TLow)).ToList();
        public double T(double[] p) => Core.Dot(Core.Sub(p, P), N);
    }

    public partial class Core
    {
        const double StackTol = 0.025;   // cm: holes this close to one axis are one stack

        public bool IsHardware(string file) =>
            (Lib != null && file.StartsWith(Lib.Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            || file.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase)
            || file.IndexOf("\\Content Center Files\\", StringComparison.OrdinalIgnoreCase) >= 0
            // directly in it: a plate in Hardware\Shooter is still a plate
            || IOPath.GetFileName(IOPath.GetDirectoryName(file)) is string dir
                && (dir.Equals(PartsDir, StringComparison.OrdinalIgnoreCase) || dir.Equals(OldPartsDir, StringComparison.OrdinalIgnoreCase));

        static double[] Canonical(double[] n)
        {
            for (int i = 0; i < 3; i++)
                if (Math.Abs(n[i]) > 1e-6) return n[i] < 0 ? Mul(n, -1) : n;
            return n;
        }

        // A plate: flat (thinnest side under 40 mm, the next at least four times that; a 33 mm filler block
        // between plates is one too). Only plates'
        // holes make stacks: the team's rollers and stub axles had become "plates" (640 mm shafts through the
        // intake's rollers), and reading them cost seconds each (Inventor loads a part's geometry when first asked).
        static bool ThinFlat(ComponentOccurrence o)
        {
            try
            {
                var b = ((PartComponentDefinition)o.Definition).RangeBox;
                var e = new[] { b.MaxPoint.X - b.MinPoint.X, b.MaxPoint.Y - b.MinPoint.Y, b.MaxPoint.Z - b.MinPoint.Z }.OrderBy(x => x).ToArray();
                return e[0] <= 4.0 && e[1] >= 4 * e[0];
            }
            catch (System.Exception) { return true; }
        }

        // The assembly's own parts (plates, numbered from 1) and the boxes of its hardware.
        (List<(ComponentOccurrence O, int Plate)> Plates, List<(double[] Lo, double[] Hi)> Hardware) Parts(AssemblyComponentDefinition asm)
        {
            var plates = new List<(ComponentOccurrence, int)>();
            var hardware = new List<(double[] Lo, double[] Hi)>();
            foreach (ComponentOccurrence o in asm.Occurrences.AllLeafOccurrences)
            {
                string file;
                try
                {
                    if (o.Suppressed || !o.Visible) continue;
                    file = ((Document)o.Definition.Document).FullFileName;
                }
                catch (System.Exception) { continue; }
                string kind = Library.Classify(IOPath.GetFileNameWithoutExtension(file), "").Kind;
                if (IsHardware(file) || o.DefinitionDocumentType != DocumentTypeEnum.kPartDocumentObject || (kind != "other" && kind != "bracket"))
                {   // library hardware, and the team's own pulleys, spacers, stub axles...: already on their axis
                    try { hardware.Add((P(o.RangeBox.MinPoint), P(o.RangeBox.MaxPoint))); } catch (System.Exception) { }
                    continue;
                }
                if (!ThinFlat(o)) { _others.Add(o); continue; }   // rollers, filler blocks: no stacks from their holes; their sketches still count
                plates.Add((o, plates.Count + 1));
            }
            return (plates, hardware);
        }

        List<(double[] Lo, double[] Hi)> _hardware = new();
        List<(ComponentOccurrence O, int Plate)> _plates = new();
        List<ComponentOccurrence> _others = new();   // the assembly's own thick parts: not plates, but may hold layout sketches
        // A part's round holes in its own space, read once per saved version of the file: reading through an
        // occurrence costs a proxy per face and edge, and a plate used twice (left and right) is read once.
        sealed class PartHoles
        {
            public object Doc;   // the open document its faces belong to: closed and reopened, they're stale
            public List<(Face F, List<(Edge E, double[] C, double R)> Rims)> Faces = new();   // flat faces, their inner-loop circles
            public List<(Face F, Edge A, Edge B, double[] CA, double[] CB, double[] N, double R)> Through = new();   // round through holes
        }
        readonly Dictionary<string, PartHoles> _partHoles = new(StringComparer.OrdinalIgnoreCase);

        PartHoles HolesOf(ComponentOccurrence o)
        {
            var doc = (PartDocument)o.Definition.Document;
            string file = ((Document)doc).FullFileName;
            string key = file + "|" + (IOFile.Exists(file) ? IOFile.GetLastWriteTimeUtc(file).Ticks : 0);
            bool dirty = ((Document)doc).Dirty;   // unsaved edits: read it fresh
            if (!dirty && _partHoles.TryGetValue(key, out var known) && ReferenceEquals(known.Doc, doc)) return known;
            var ph = new PartHoles { Doc = doc };
            var cyls = new List<Face>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int faces = 0;
            foreach (SurfaceBody b in doc.ComponentDefinition.SurfaceBodies)
                foreach (Face f in b.Faces)
                {
                    faces++;
                    var type = f.SurfaceType;
                    if (type == SurfaceTypeEnum.kCylinderSurface) { cyls.Add(f); continue; }
                    if (type != SurfaceTypeEnum.kPlaneSurface) continue;
                    var rims = new List<(Edge, double[], double)>();
                    foreach (EdgeLoop loop in f.EdgeLoops)
                    {
                        if (loop.IsOuterEdgeLoop) continue;
                        foreach (Edge e in loop.Edges)
                            if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out _, out var r)) rims.Add((e, c, r));
                    }
                    if (rims.Count > 0) ph.Faces.Add((f, rims));
                }
            var holeRims = ph.Faces.SelectMany(x => x.Rims).ToList();
            foreach (var face in cyls)
            {
                double r = ((Cylinder)face.Geometry).Radius;
                if (r < 0.1 || r > 3.5) continue;   // 2 to 70 mm holes
                if (!holeRims.Any(x => Math.Abs(x.R - r) < 1e-4)) continue;   // pocket corner fillets: skip before reading their edges
                var rims = new List<(Edge E, double[] C, double[] N)>();
                foreach (Edge e in face.Edges)
                    if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out var n, out var er) && Math.Abs(er - r) < 1e-4)
                        rims.Add((e, c, n));
                if (rims.Count != 2 || !holeRims.Any(x => Math.Abs(x.R - r) < 1e-4 && Len(Sub(x.C, rims[0].C)) < 1e-4)) continue;   // a whole, through, round hole
                ph.Through.Add((face, rims[0].E, rims[1].E, rims[0].C, rims[1].C, rims[0].N, r));
            }
            if (!dirty) _partHoles[key] = ph;
            if (sw.Elapsed.TotalSeconds > 0.5)
                Log.Write($"holes of {IOPath.GetFileName(file)}: {faces} faces, {cyls.Count} cylinders, {ph.Through.Count} through holes in {sw.Elapsed.TotalSeconds:0.0} s");
            return ph;
        }

        // An occurrence's placement as plain numbers: points and directions to assembly space.
        static Func<double[], bool, double[]> Placement(ComponentOccurrence o)
        {
            var m = o.Transformation;
            var t = new double[3, 4];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 4; j++) t[i, j] = m.Cell[i + 1, j + 1];
            return (v, point) => Enumerable.Range(0, 3).Select(i => t[i, 0] * v[0] + t[i, 1] * v[1] + t[i, 2] * v[2] + (point ? t[i, 3] : 0)).ToArray();
        }

        static T Px<T>(ComponentOccurrence o, object native) { o.CreateGeometryProxy(native, out object p); return (T)p; }

        // per plate: its flat faces and the round holes in them (each face's inner-loop circles), centres in
        // assembly space; the faces and edges are the part's own (Px makes the assembly proxy)
        Dictionary<int, List<(Face F, List<(Edge E, double[] C, double R)> Rims)>> _faceHoles = new();

        List<(Face F, List<(Edge E, double[] C, double R)> Rims)> FaceHoles(ComponentOccurrence o, int plate)
        {
            if (_faceHoles.TryGetValue(plate, out var known)) return known;
            var place = Placement(o);
            return _faceHoles[plate] = HolesOf(o).Faces.Select(x => (x.F, x.Rims.Select(r => (r.E, place(r.C, true), r.R)).ToList())).ToList();
        }

        // Every stack through two or more plates; Filled when hardware is already on its axis.
        public List<Stack> FindStacks()
        {
            var (_, asm) = ActiveAssembly();
            var stacks = new List<Stack>();
            _others.Clear();
            (_plates, _hardware) = Parts(asm);
            _faceHoles.Clear();
            var native = new Dictionary<StackHole, (ComponentOccurrence O, Face F, Edge Low, Edge High)>();
            foreach (var (o, plate) in _plates)
            {
                var place = Placement(o);
                foreach (var th in HolesOf(o).Through)
                {
                    double[] ca = place(th.CA, true), cb = place(th.CB, true), dir = Canonical(Unit(place(th.N, false)));
                    var s = stacks.FirstOrDefault(x => Math.Abs(Dot(x.N, dir)) > 0.9999 && LineDist(x.P, x.N, ca) < StackTol);
                    if (s == null) stacks.Add(s = new Stack { P = ca, N = dir });
                    var h = new StackHole { Plate = plate, PlateName = o.Name, R = th.R };
                    double t0 = s.T(ca), t1 = s.T(cb);
                    (h.TLow, h.THigh) = (Math.Min(t0, t1), Math.Max(t0, t1));
                    native[h] = (o, th.F, t0 <= t1 ? th.A : th.B, t0 <= t1 ? th.B : th.A);
                    s.Holes.Add(h);
                }
            }
            stacks = stacks.Where(s => s.Holes.Select(h => h.Plate).Distinct().Count() >= 2).ToList();
            foreach (var h in stacks.SelectMany(s => s.Holes))   // assembly proxies only for holes that are in a stack
            {
                var (o, f, lo, hi) = native[h];
                (h.Face, h.Low, h.High) = (Px<Face>(o, f), Px<Edge>(o, lo), Px<Edge>(o, hi));
            }
            foreach (var s in stacks) s.Filled = Filled(s, _hardware);
            return stacks;
        }

        public static double LineDist(double[] p, double[] n, double[] q)
        {
            var off = Sub(q, p);
            return Len(Sub(off, Mul(n, Dot(off, n))));
        }

        // Hardware whose box is centred on the axis and covers a point of it inside a plate or in
        // a gap between plates (a spacer).
        // A stack through a motor mount's centre hole: the motor's own shaft runs there, so no bearing or shaft.
        public static bool OnMotorAxis(Stack s, IEnumerable<MotorMount> mounts) =>
            mounts.Any(m => Math.Abs(Dot(s.N, m.Out)) > 0.999 && LineDist(s.P, s.N, m.C) < 0.05);

        static bool Filled(Stack s, List<(double[] Lo, double[] Hi)> hardware)
        {
            double rMax = s.Holes.Max(h => h.R);
            var plates = s.Plates();
            var ts = plates.Select(p => (p.Min(h => h.TLow) + p.Max(h => h.THigh)) / 2).ToList();
            for (int i = 0; i + 1 < plates.Count; i++) ts.Add((plates[i].Max(h => h.THigh) + plates[i + 1].Min(h => h.TLow)) / 2);
            foreach (var (lo, hi) in hardware)
            {
                var mid = Mul(Add(lo, hi), 0.5);
                if (LineDist(s.P, s.N, mid) > rMax + 0.1) continue;
                foreach (double t in ts)
                {
                    var q = Add(s.P, Mul(s.N, t));
                    if (Enumerable.Range(0, 3).All(i => q[i] >= lo[i] - 0.01 && q[i] <= hi[i] + 0.01)) return true;
                }
            }
            return false;
        }

        // --- spacers between plates ---------------------------------------------------------------
        // Spacer outside diameter for a bolt hole: 3/8" for inch bolts (the FRC standard), about
        // twice the hole for metric (8 mm for M4).
        public static double SpacerOd(double holeMm, string sys) =>
            sys == "inch" ? (holeMm < 6.5 ? 9.525 : 12.7) : Math.Round(holeMm * 4) / 2;

        // A round spacer (or washer) along +Z from the origin.
        public string SpacerFile(double idMm, double odMm, double lenMm, string kind = "Spacer", string material = "Aluminum 6061")
        {
            string path = IOPath.Combine(GeneratedDir, Safe($"{kind} {idMm:0.##} x {odMm:0.##} x {lenMm:0.##}mm") + ".ipt");
            if (IOFile.Exists(path)) return path;
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var sk = SketchOn(cd, cd.WorkPlanes[3]);
                var o = _tg.CreatePoint2d(0, 0);
                sk.SketchCircles.AddByCenterRadius(o, odMm / 20);
                sk.SketchCircles.AddByCenterRadius(o, idMm / 20);
                Extrude(cd, sk, lenMm / 10, PartFeatureOperationEnum.kNewBodyOperation);
                SetLook(doc, material, null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"{kind}, {idMm:0.##} mm ID x {odMm:0.##} mm OD x {lenMm:0.##} mm (Shaper)");
            return path;
        }

        // --- shaft ends: a flanged button head into each tapped end, its flange on the bearing's
        // inner race, so the shaft and what's on it can't slide out (1/2" hex: 1/4-20, 3/8" hex: #10-32).
        (ThreadSpec Thread, string Screw, Seat Seat) EndParts(Bore hex)
        {
            bool half = hex.Name.StartsWith("1/2");
            var t = Fasteners.Inch.First(x => x.Name == (half ? "1/4-20 UNC" : "#10-32 UNF"));
            string file = FlangedButtonFile(t, half);
            var seat = GetSeat(file, t.Nominal / 20, true) ?? throw new ShaperException("Couldn't find the screw's head seat.");
            return (t, file, seat);
        }

        // A flanged button head hex drive screw, 3/8" long (the tap is 1/2" deep), shank along +Z from the
        // origin, head above. Content Center has no inch flanged button head; sizes are close to McMaster's.
        string FlangedButtonFile(ThreadSpec t, bool quarter)
        {
            string path = IOPath.Combine(LibraryDir(@"Fasteners\Flanged Button Head"), Safe($"Flanged button head {t.Name} x 0.375in") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double L = 0.9525, ft = 0.1, h = quarter ? 0.4 : 0.32;                     // cm: shank, flange, whole head
            double rf = quarter ? 0.875 : 0.65, rb = quarter ? 0.555 : 0.475;          // flange and button radii
            double hexAf = quarter ? 0.397 : 0.3175, depth = quarter ? 0.22 : 0.18;    // socket: 5/32" or 1/8" key
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var xy = cd.WorkPlanes[3];
                PlanarSketch At(double z, double r)
                {
                    object plane = xy;
                    if (z > 0) { var wp = cd.WorkPlanes.AddByPlaneAndOffset(xy, z); wp.Visible = false; plane = wp; }
                    var k = SketchOn(cd, plane);
                    if (r > 0) k.SketchCircles.AddByCenterRadius(k.ModelToSketchSpace(_tg.CreatePoint(0, 0, z)), r);
                    return k;
                }
                Extrude(cd, At(0, t.Nominal / 20), L, PartFeatureOperationEnum.kNewBodyOperation);
                Extrude(cd, At(L, rf), ft, PartFeatureOperationEnum.kJoinOperation);
                Extrude(cd, At(L + ft, rb), h - ft, PartFeatureOperationEnum.kJoinOperation);
                var top = App.TransientObjects.CreateEdgeCollection();   // dome: round the button's top edge
                foreach (Edge e in cd.SurfaceBodies[1].Edges)
                    if (e.Geometry is Circle c && Math.Abs(c.Radius - rb) < 1e-4 && Math.Abs(c.Center.Z - (L + h)) < 1e-4) top.Add(e);
                if (top.Count > 0) cd.Features.FilletFeatures.AddSimple(top, (h - ft) * 0.7);
                var sk = At(L + h - depth, 0);
                var o = sk.ModelToSketchSpace(_tg.CreatePoint(0, 0, L + h - depth));
                sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(o.X + hexAf / 2, o.Y), false);
                Extrude(cd, sk, depth, PartFeatureOperationEnum.kCutOperation);
                SetLook(doc, "Steel", null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"Flanged button head screw, {t.Name} x 3/8 in (Shaper)");
            return path;
        }

        // Each end: its centre and the outward direction (mid +- dir * half the length).
        static IEnumerable<(double[] End, double[] Out)> Ends(double[] mid, double[] dir, double lenMm)
        {
            yield return (Add(mid, Mul(dir, -lenMm / 20)), Mul(dir, -1));
            yield return (Add(mid, Mul(dir, lenMm / 20)), dir);
        }

        public List<(string Path, Matrix M)> PreviewShaftEnds(double[] mid, double[] dir, double lenMm, Bore hex)
        {
            var e = EndParts(hex);
            return Ends(mid, dir, lenMm).Select(x => (e.Screw, SeatMatrix(e.Seat, x.End, Mul(x.Out, -1)))).ToList();
        }

        public void CommitShaftEnds(ComponentOccurrence shaft, double[] mid, double[] dir, double lenMm, Bore hex)
        {
            var e = EndParts(hex);
            var (doc, asm) = ActiveAssembly();
            foreach (var (end, o) in Ends(mid, dir, lenMm))
            {
                var hole = CircleAt(shaft, end, 0.4) ?? throw new ShaperException("The shaft's end has no tapped hole.");
                Tx(doc, "Shaper: shaft end", () => Anchored(doc, new object[] { hole }, () =>
                    AddSeated(asm, e.Screw, e.Seat, end, Mul(o, -1), hole)));
            }
        }

        // The smallest circular edge of an occurrence centred at a point (cm), up to radius rMax.
        static Edge CircleAt(ComponentOccurrence occ, double[] at, double rMax)
        {
            Edge best = null;
            double bestR = double.MaxValue;
            foreach (SurfaceBody b in occ.SurfaceBodies)
                foreach (Edge e in b.Edges)
                    if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out _, out var r)
                        && Len(Sub(c, at)) < 0.005 && r <= rMax && r < bestR) (best, bestR) = (e, r);
            return best;
        }

        // A hex shaft along +Z from the origin, as FRC cuts it from stock: rounded (ThunderHex)
        // or sharp hex, ends chamfered and tapped (1/2" hex: 1/4-20, 3/8" hex: #10-32, 1/2" deep).
        public string ShaftFile(Bore hex, double lenMm, bool rounded)
        {
            bool half = hex.Name.StartsWith("1/2");
            double flats = half ? 12.7 : 9.525, roundD = half ? 13.75 : 10.25;   // nominal stock; ThunderHex corner circle
            string tap = half ? "1/4-20 UNC" : "10-32 UNF";
            string path = IOPath.Combine(GeneratedDir, Safe($"Shaft {hex.Name}{(rounded ? " rounded" : "")} x {lenMm:0.#}mm tapped v2") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double L = lenMm / 10;
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var xy = cd.WorkPlanes[3];
                var o = _tg.CreatePoint2d(0, 0);
                var sk = SketchOn(cd, xy);
                // flats square to Y: placed with Align (part Y on Perp(axis)) they line up with the bores of
                // spacers and pulleys, which are placed with their X there
                sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(0, flats / 20), false);
                var body = Extrude(cd, sk, L, PartFeatureOperationEnum.kNewBodyOperation);
                if (rounded)
                {
                    sk = SketchOn(cd, xy);
                    sk.SketchCircles.AddByCenterRadius(o, roundD / 20);
                    Extrude(cd, sk, L, PartFeatureOperationEnum.kIntersectOperation);
                }
                var ends = App.TransientObjects.CreateEdgeCollection();
                foreach (Edge e in cd.SurfaceBodies[1].Edges)
                {
                    var rb = e.Evaluator.RangeBox;   // an end edge lies flat at z = 0 or z = L
                    double z1 = rb.MinPoint.Z, z2 = rb.MaxPoint.Z;
                    if (z2 - z1 < 1e-4 && (Math.Abs(z1) < 1e-4 || Math.Abs(z1 - L) < 1e-4) && !Contains(ends, e)) ends.Add(e);
                }
                if (ends.Count > 0) cd.Features.ChamferFeatures.AddUsingDistance(ends, 0.05);
                TapEnds(cd, L, ("ANSI Unified Screw Threads", tap, "2B"), 1.27, false);
                SetLook(doc, "Aluminum 6061", null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"Shaft, {hex.Name}{(rounded ? " rounded (ThunderHex)" : "")}, {lenMm:0.#} mm, ends tapped {tap} (Shaper)");
            return path;
        }

        // Tapped holes in both ends (z = 0 and z = L, cm) of a part along +Z: a point on each end plane, drilled in.
        // through: one hole from end to end.
        void TapEnds(PartComponentDefinition cd, double L, (string Type, string Name, string Class) tap, double deep, bool through)
        {
            var xy = cd.WorkPlanes[3];
            var holes = cd.Features.HoleFeatures;
            var tapInfo = holes.CreateTapInfo(true, tap.Type, tap.Name, tap.Class, through, through ? Type.Missing : deep);
            foreach (var (z, dir) in new[] { (0.0, PartFeatureExtentDirectionEnum.kNegativeExtentDirection), (L, PartFeatureExtentDirectionEnum.kPositiveExtentDirection) })
            {
                object plane = xy;
                if (z > 0) { var wp = cd.WorkPlanes.AddByPlaneAndOffset(xy, z); wp.Visible = false; plane = wp; }
                var ps = SketchOn(cd, plane);
                var pts = App.TransientObjects.CreateObjectCollection();
                pts.Add(ps.SketchPoints.Add(ps.ModelToSketchSpace(_tg.CreatePoint(0, 0, z)), true));
                var place = holes.CreateSketchPlacementDefinition(pts);
                if (through) { holes.AddDrilledByThroughAllExtent(place, tapInfo, dir); return; }
                holes.AddDrilledByDistanceExtent(place, tapInfo, deep, dir);
            }
        }

        // A round standoff along +Z from the origin, tapped at both ends.
        public string StandoffFile(StandoffPlan s)
        {
            var tap = Fasteners.Tap(s.A.Thread);
            string path = IOPath.Combine(GeneratedDir, Safe($"Standoff {tap.Name} x {s.OdMm:0.##} x {s.LenMm:0.##}mm tapped") + ".ipt");
            if (IOFile.Exists(path)) return path;
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var sk = SketchOn(cd, cd.WorkPlanes[3]);
                sk.SketchCircles.AddByCenterRadius(_tg.CreatePoint2d(0, 0), s.OdMm / 20);
                Extrude(cd, sk, s.LenMm / 10, PartFeatureOperationEnum.kNewBodyOperation);
                TapEnds(cd, s.LenMm / 10, tap, s.TapMm / 10, s.Through);
                SetLook(doc, "Aluminum 6061", null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"Standoff, {s.OdMm:0.##} mm OD x {s.LenMm:0.##} mm, tapped {tap.Name} {(s.Through ? "through" : $"{s.TapMm:0.#} mm deep each end")} (Shaper)");
            return path;
        }

        // From the rim on a plate's inside face, along dir to the next plate.
        public List<(string Path, Matrix M)> PreviewSpacer(Edge rim, double[] dir, double idMm, double odMm, double lenMm)
        {
            TryCircle(rim, out var c, out _, out _);
            return new List<(string, Matrix)> { (SpacerFile(idMm, odMm, lenMm), Frame(c, Perp(dir), dir)) };
        }

        public List<(string Path, Matrix M)> PreviewSpacerAt(Edge rim, double[] dir, string path, double atCm)
        {
            TryCircle(rim, out var c, out _, out _);
            return new List<(string, Matrix)> { (path, Frame(Add(c, Mul(dir, atCm)), Perp(dir), dir)) };
        }

        public void CommitSpacer(Edge rim, double[] dir, double idMm, double odMm, double lenMm) =>
            CommitSpacer(rim, dir, SpacerFile(idMm, odMm, lenMm));

        // atCm: start that far out along dir (held by the axis and where it's put, not on the face)
        public void CommitSpacer(Edge rim, double[] dir, string path, double atCm = 0)
        {
            var (doc, asm) = ActiveAssembly();
            TryCircle(rim, out var c, out _, out var r);
            var hole = CylinderFace(rim, r);
            var plate = PlateFace(rim);
            Tx(doc, "Shaper: spacer", () =>
            {
                var m = Frame(Add(c, Mul(dir, atCm)), Perp(dir), dir);
                var occ = asm.Occurrences.Add(Keep(doc, path), m);
                Anchored(doc, new object[] { hole, plate }.Where(x => x != null), () =>
                {
                    var cons = asm.Constraints;
                    if (hole != null)
                        cons.AddMateConstraint(AxisProxy(occ, 2), hole, 0.0, InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);
                    if (plate != null && atCm == 0)
                    {
                        occ.CreateGeometryProxy(((PartComponentDefinition)occ.Definition).WorkPlanes[3], out object xy);
                        cons.AddFlushConstraint(xy, plate, 0.0);   // the spacer's end on the plate's inside face
                    }
                    else occ.Transformation = m;   // the axis mate slides its origin onto the hole: put it back
                });
            });
        }

        // Overlaps between what an insert added (occurrences after the first `before`) and the parts around it,
        // worst first; screws and nuts are left out (their threads aren't modeled, so they always overlap).
        public List<string> Overlaps(int before)
        {
            var (_, asm) = ActiveAssembly();
            var added = new List<ComponentOccurrence>();
            var old = new List<ComponentOccurrence>();
            int i = 0;
            foreach (ComponentOccurrence o in asm.Occurrences)
            {
                i++;
                if (o.Suppressed) continue;
                (i > before ? added : old).Add(o);
            }
            if (added.Count == 0) return new List<string>();
            double[] lo = { 1e9, 1e9, 1e9 }, hi = { -1e9, -1e9, -1e9 };
            foreach (var o in added)
            {
                var b = o.RangeBox;
                double[] a0 = P(b.MinPoint), a1 = P(b.MaxPoint);
                for (int k = 0; k < 3; k++) { lo[k] = Math.Min(lo[k], a0[k]); hi[k] = Math.Max(hi[k], a1[k]); }
            }
            bool Near(ComponentOccurrence o)   // only parts whose box meets the added parts' box: a whole robot is slow
            {
                var b = o.RangeBox;
                double[] a0 = P(b.MinPoint), a1 = P(b.MaxPoint);
                return Enumerable.Range(0, 3).All(k => a0[k] <= hi[k] && a1[k] >= lo[k]);
            }
            bool Threaded(ComponentOccurrence o)
            {
                try
                {
                    string f = ((Document)o.Definition.Document).FullFileName;
                    return System.Text.RegularExpressions.Regex.IsMatch(f, @"content ?center|\\flanged button head\\", System.Text.RegularExpressions.RegexOptions.IgnoreCase);   // the team's is CADLibrary\ContentCenter
                }
                catch (System.Exception) { return false; }
            }
            ObjectCollection Set(IEnumerable<ComponentOccurrence> os) { var c = App.TransientObjects.CreateObjectCollection(); foreach (var o in os) c.Add(o); return c; }
            var found = new List<InterferenceResult>();
            var mine = added.Where(o => !Threaded(o)).ToList();
            var around = old.Where(o => !Threaded(o) && Near(o)).ToList();
            try
            {
                if (mine.Count > 1) found.AddRange(asm.AnalyzeInterference(Set(mine)).Cast<InterferenceResult>());
                if (mine.Count > 0 && around.Count > 0) found.AddRange(asm.AnalyzeInterference(Set(mine), Set(around)).Cast<InterferenceResult>());
            }
            catch (System.Exception e) { Log.Write("overlaps: " + e.Message); }
            return found.Where(r => r.Volume * 1000 > 0.5).OrderByDescending(r => r.Volume)
                .Select(r => $"{r.OccurrenceOne.Name} x {r.OccurrenceTwo.Name} ({r.Volume * 1000:0.#} mm3)").ToList();
        }

        // Several inserts as one undo step (the inserts' own transactions nest inside it).
        public void OneUndo(string name, Action body)
        {
            var (doc, _) = ActiveAssembly();
            Tx(doc, name, body);
        }
    }
}

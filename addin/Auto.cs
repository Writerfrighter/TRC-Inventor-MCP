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
        // per plate along the axis: its narrowest and widest hole on this axis
        public List<List<StackHole>> Plates() => Holes.GroupBy(h => h.Plate).Select(g => g.OrderBy(h => h.R).ToList())
            .OrderBy(g => g.Min(h => h.TLow)).ToList();
        public double T(double[] p) => Core.Dot(Core.Sub(p, P), N);
    }

    public partial class Core
    {
        const double StackTol = 0.025;   // cm: holes this close to one axis are one stack

        bool IsHardware(string file) =>
            (Lib != null && file.StartsWith(Lib.Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            || file.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase)
            || file.IndexOf("\\Content Center Files\\", StringComparison.OrdinalIgnoreCase) >= 0
            || file.IndexOf("\\Shaper Parts\\", StringComparison.OrdinalIgnoreCase) >= 0;

        static double[] Canonical(double[] n)
        {
            for (int i = 0; i < 3; i++)
                if (Math.Abs(n[i]) > 1e-6) return n[i] < 0 ? Mul(n, -1) : n;
            return n;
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
                if (IsHardware(file) || o.DefinitionDocumentType != DocumentTypeEnum.kPartDocumentObject)
                {
                    try { hardware.Add((P(o.RangeBox.MinPoint), P(o.RangeBox.MaxPoint))); } catch (System.Exception) { }
                    continue;
                }
                plates.Add((o, plates.Count + 1));
            }
            return (plates, hardware);
        }

        List<(double[] Lo, double[] Hi)> _hardware = new();
        List<(ComponentOccurrence O, int Plate)> _plates = new();
        // per plate: its flat faces and the round holes in them (each face's inner-loop circles),
        // read once per auto run; checking rims face by face was quadratic in COM calls
        Dictionary<int, List<(Face F, List<(Edge E, double[] C, double R)> Rims)>> _faceHoles = new();

        List<(Face F, List<(Edge E, double[] C, double R)> Rims)> FaceHoles(ComponentOccurrence o, int plate)
        {
            if (_faceHoles.TryGetValue(plate, out var known)) return known;
            var list = new List<(Face, List<(Edge, double[], double)>)>();
            foreach (SurfaceBody b in o.SurfaceBodies)
                foreach (Face f in b.Faces)
                {
                    if (f.SurfaceType != SurfaceTypeEnum.kPlaneSurface) continue;
                    var rims = new List<(Edge, double[], double)>();
                    foreach (EdgeLoop loop in f.EdgeLoops)
                    {
                        if (loop.IsOuterEdgeLoop) continue;
                        foreach (Edge e in loop.Edges)
                            if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out _, out var r)) rims.Add((e, c, r));
                    }
                    if (rims.Count > 0) list.Add((f, rims));
                }
            return _faceHoles[plate] = list;
        }

        // Every stack through two or more plates; Filled when hardware is already on its axis.
        public List<Stack> FindStacks()
        {
            var (_, asm) = ActiveAssembly();
            var stacks = new List<Stack>();
            (_plates, _hardware) = Parts(asm);
            _faceHoles.Clear();
            foreach (var (o, plate) in _plates)
            {
                var holeRims = FaceHoles(o, plate).SelectMany(x => x.Rims).ToList();
                foreach (SurfaceBody b in o.SurfaceBodies)
                    foreach (Face face in b.Faces)
                    {
                        if (face.SurfaceType != SurfaceTypeEnum.kCylinderSurface) continue;
                        double r = ((Cylinder)face.Geometry).Radius;
                        if (r < 0.1 || r > 3.5) continue;   // 2 to 70 mm holes
                        var rims = new List<(Edge E, double[] C, double[] N)>();
                        foreach (Edge e in face.Edges)
                            if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out var n, out var er) && Math.Abs(er - r) < 1e-4)
                                rims.Add((e, c, n));
                        if (rims.Count != 2 || !holeRims.Any(x => Math.Abs(x.R - r) < 1e-4 && Len(Sub(x.C, rims[0].C)) < 1e-4)) continue;   // a whole, through, round hole
                        var dir = Canonical(rims[0].N);
                        var h = new StackHole { Plate = plate, PlateName = o.Name, R = r, Face = face };
                        var s = stacks.FirstOrDefault(x => Math.Abs(Dot(x.N, dir)) > 0.9999 && LineDist(x.P, x.N, rims[0].C) < StackTol);
                        if (s == null) stacks.Add(s = new Stack { P = rims[0].C, N = dir });
                        double t0 = s.T(rims[0].C), t1 = s.T(rims[1].C);
                        (h.Low, h.TLow, h.High, h.THigh) = t0 <= t1 ? (rims[0].E, t0, rims[1].E, t1) : (rims[1].E, t1, rims[0].E, t0);
                        s.Holes.Add(h);
                    }
            }
            stacks = stacks.Where(s => s.Holes.Select(h => h.Plate).Distinct().Count() >= 2).ToList();
            foreach (var s in stacks) s.Filled = Filled(s, _hardware);
            return stacks;
        }

        static double LineDist(double[] p, double[] n, double[] q)
        {
            var off = Sub(q, p);
            return Len(Sub(off, Mul(n, Dot(off, n))));
        }

        // Hardware whose box is centred on the axis and covers a point of it inside a plate or in
        // a gap between plates (a spacer).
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

        // --- shaft ends: a washer on each end face and a button head screw into the tapped hole -----
        // (1/2" hex: 1/4-20 x 1/2" and a 3/4" washer; 3/8" hex: #10-32 x 3/8" and a 5/8" washer),
        // so what's on the shaft can't slide off.
        const double WasherT = 1.6;   // mm

        (ThreadSpec Thread, double WasherId, double WasherOd, string Screw, Seat Seat) EndParts(Bore hex)
        {
            bool half = hex.Name.StartsWith("1/2");
            var t = Fasteners.Inch.First(x => x.Name == (half ? "1/4-20 UNC" : "#10-32 UNF"));
            double want = half ? 12.7 : 9.525;
            string head = "button";
            var rows = Rows(head, t).Where(r => r.Len.HasValue).ToList();
            if (rows.Count == 0) { head = "screw"; rows = Rows(head, t).Where(r => r.Len.HasValue).ToList(); }
            if (rows.Count == 0) throw new ShaperException($"No {t.Name} screws in Content Center.");
            var row = rows.OrderBy(r => Math.Abs(r.Len.Value - want)).First();
            string file = MemberFile(head, "inch", row.Row);
            var seat = GetSeat(file, t.Nominal / 20, true) ?? throw new ShaperException("Couldn't find the screw's head seat.");
            return (t, t.Nominal + 0.5, half ? 19.05 : 15.875, file, seat);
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
            string washer = SpacerFile(e.WasherId, e.WasherOd, WasherT, "Washer", "Steel");
            var items = new List<(string, Matrix)>();
            foreach (var (end, o) in Ends(mid, dir, lenMm))
            {
                items.Add((washer, Frame(end, Perp(o), o)));
                items.Add((e.Screw, SeatMatrix(e.Seat, Add(end, Mul(o, WasherT / 10)), Mul(o, -1))));
            }
            return items;
        }

        public void CommitShaftEnds(ComponentOccurrence shaft, double[] mid, double[] dir, double lenMm, Bore hex)
        {
            var e = EndParts(hex);
            string washer = SpacerFile(e.WasherId, e.WasherOd, WasherT, "Washer", "Steel");
            var wSeat = GetSeat(washer, e.WasherId / 20, false, 0.01) ?? throw new ShaperException("Couldn't find the washer's face.");
            var (doc, asm) = ActiveAssembly();
            foreach (var (end, o) in Ends(mid, dir, lenMm))
            {
                var hole = CircleAt(shaft, end, 0.4) ?? throw new ShaperException("The shaft's end has no tapped hole.");
                Tx(doc, "Shaper: shaft end", () => Anchored(doc, new object[] { hole }, () =>
                {
                    var w = AddSeated(asm, Keep(doc, washer), wSeat, end, o, hole);
                    var top = CircleAt(w, Add(end, Mul(o, WasherT / 10)), e.WasherId / 20 + 0.01);
                    if (top != null) AddSeated(asm, e.Screw, e.Seat, Add(end, Mul(o, WasherT / 10)), Mul(o, -1), top);
                }));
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
            string path = IOPath.Combine(GeneratedDir, Safe($"Shaft {hex.Name}{(rounded ? " rounded" : "")} x {lenMm:0.#}mm tapped") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double L = lenMm / 10;
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var xy = cd.WorkPlanes[3];
                var o = _tg.CreatePoint2d(0, 0);
                var sk = SketchOn(cd, xy);
                sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(flats / 20, 0), false);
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
                // tapped ends: a point on each end plane, drilled into the shaft
                var holes = cd.Features.HoleFeatures;
                var tapInfo = holes.CreateTapInfo(true, "ANSI Unified Screw Threads", tap, "2B", false, 1.27);
                foreach (var (z, dir) in new[] { (0.0, PartFeatureExtentDirectionEnum.kNegativeExtentDirection), (L, PartFeatureExtentDirectionEnum.kPositiveExtentDirection) })
                {
                    object plane = xy;
                    if (z > 0) { var wp = cd.WorkPlanes.AddByPlaneAndOffset(xy, z); wp.Visible = false; plane = wp; }
                    var ps = SketchOn(cd, plane);
                    var pts = App.TransientObjects.CreateObjectCollection();
                    pts.Add(ps.SketchPoints.Add(ps.ModelToSketchSpace(_tg.CreatePoint(0, 0, z)), true));
                    holes.AddDrilledByDistanceExtent(holes.CreateSketchPlacementDefinition(pts), tapInfo, 1.27, dir);
                }
                SetLook(doc, "Aluminum 6061", null);
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"Shaft, {hex.Name}{(rounded ? " rounded (ThunderHex)" : "")}, {lenMm:0.#} mm, ends tapped {tap} (Shaper)");
            return path;
        }

        // From the rim on a plate's inside face, along dir to the next plate.
        public List<(string Path, Matrix M)> PreviewSpacer(Edge rim, double[] dir, double idMm, double odMm, double lenMm)
        {
            TryCircle(rim, out var c, out _, out _);
            return new List<(string, Matrix)> { (SpacerFile(idMm, odMm, lenMm), Frame(c, Perp(dir), dir)) };
        }

        public void CommitSpacer(Edge rim, double[] dir, double idMm, double odMm, double lenMm)
        {
            var (doc, asm) = ActiveAssembly();
            string path = SpacerFile(idMm, odMm, lenMm);
            TryCircle(rim, out var c, out _, out var r);
            var hole = CylinderFace(rim, r);
            var plate = PlateFace(rim);
            Tx(doc, "Shaper: spacer", () =>
            {
                var occ = asm.Occurrences.Add(Keep(doc, path), Frame(c, Perp(dir), dir));
                Anchored(doc, new object[] { hole, plate }.Where(x => x != null), () =>
                {
                    var cons = asm.Constraints;
                    if (hole != null)
                        cons.AddMateConstraint(AxisProxy(occ, 2), hole, 0.0, InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);
                    if (plate != null)
                    {
                        occ.CreateGeometryProxy(((PartComponentDefinition)occ.Definition).WorkPlanes[3], out object xy);
                        cons.AddFlushConstraint(xy, plate, 0.0);   // the spacer's end on the plate's inside face
                    }
                });
            });
        }

        // Several inserts as one undo step (the inserts' own transactions nest inside it).
        public void OneUndo(string name, Action body)
        {
            var (doc, _) = ActiveAssembly();
            Tx(doc, name, body);
        }
    }
}

// Auto-assembly, step 3: motors. A library motor's front face is found by measuring it: the flat
// face with the most small holes on one circle around a centre circle (pilot or shaft). A plate's
// motor mount is the same thing in reverse: a centre hole with small holes around it. A motor
// fits a mount when its bolt circle matches and every plate hole lands on one of its holes at some
// rotation (which also gives the clocking). The motor body goes on the plate's outside face.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Inventor;
using IOPath = System.IO.Path;
using IOFile = System.IO.File;

namespace ShaperAddIn
{
    // Front face in the motor file's space: centre, outward normal, reference X, bolt circle radius
    // (cm), centre circle radius, hole angles about N from X. Body/Face: indices in a part file (0 = assembly).
    public record MotorFace(double[] C, double[] N, double[] X, double R, double CenterR, double[] Angles, int Body, int Face);

    public class MotorMount
    {
        public string PlateName;
        public Edge Center;                   // the centre hole's rim on the face the motor sits on
        public Face PlateFace;
        public double[] C, Out;               // rim centre; normal out of the plate on that side (cm)
        public double R, CenterR;
        public List<(Edge E, double[] C)> Holes = new();
        public bool Flipped;                  // the motor goes on the other face
        public bool Taken;                    // a motor is already on it
    }

    public record MotorFit(Part Motor, MotorFace F, double Rot, int HoleIndex, int Score);   // Score: plate holes on motor holes

    public partial class Core
    {
        const double SmallHole = 0.33;   // cm radius: bolt holes up to 6.6 mm

        static double[] Arr(JsonNode n) => n.AsArray().Select(x => (double)x).ToArray();
        static JsonArray Json(double[] a) => new(a.Select(x => (JsonNode)x).ToArray());

        public MotorFace MotorFaceOf(string path)
        {
            string key = string.Format(CultureInfo.InvariantCulture, "v2|{0}|{1}", path, IOFile.GetLastWriteTimeUtc(path).Ticks);
            var cache = Store.Obj(_cc, "motors");
            if (cache[key] is JsonObject o)
                return o["none"] != null ? null
                    : new MotorFace(Arr(o["c"]), Arr(o["n"]), Arr(o["x"]), (double)o["r"], (double)o["cr"], Arr(o["a"]), (int)o["b"], (int)o["f"]);
            var f = MeasureMotor(path);
            cache[key] = f == null ? new JsonObject { ["none"] = true } : new JsonObject
            {
                ["c"] = Json(f.C), ["n"] = Json(f.N), ["x"] = Json(f.X), ["r"] = f.R, ["cr"] = f.CenterR,
                ["a"] = Json(f.Angles), ["b"] = f.Body, ["f"] = f.Face,
            };
            SaveCc();
            return f;
        }

        // Each centre circle on one flat face with each ring of small holes around it (min or more).
        static List<(double[] C, double CenterR, double R, List<double[]> Holes)> FacePatterns(IEnumerable<(double[] C, double R)> circles, int min)
        {
            var list = circles.ToList();
            var found = new List<(double[] C, double CenterR, double R, List<double[]> Holes)>();
            foreach (var big in list.Where(c => c.R > SmallHole))
                foreach (var g in list.Where(c => c.R <= SmallHole && Len(Sub(c.C, big.C)) is > 0.3 and < 5)   // motor bolt circles: under 100 mm
                             .GroupBy(c => Math.Round(Len(Sub(c.C, big.C)) * 50)))   // 0.2 mm bins
                    if (g.Count() >= min)
                        found.Add((big.C, big.R, g.Average(c => Len(Sub(c.C, big.C))), g.Select(c => c.C).ToList()));
            return found;
        }

        MotorFace MeasureMotor(string path)
        {
            var doc = OpenDoc(path);
            // a gearbox with a motor in it (MAXPlanetary, VersaPlanetary) isn't what a plate's motor mount takes
            if (doc is AssemblyDocument big && big.ComponentDefinition.Occurrences.AllLeafOccurrences.Count > 25) return null;
            var bodies = doc is PartDocument pd
                ? pd.ComponentDefinition.SurfaceBodies.Cast<SurfaceBody>().Select((b, i) => (B: b, I: i + 1)).ToList()
                : BodiesOf(path).Select(b => (B: b, I: 0)).ToList();
            var box = RangeOf(path);
            var mid = Mul(Add(P(box.MinPoint), P(box.MaxPoint)), 0.5);
            MotorFace best = null;
            int bestN = 0;
            foreach (var (b, bi) in bodies)
            {
                int fi = 0;
                foreach (Face f in b.Faces)
                {
                    fi++;
                    if (f.SurfaceType != SurfaceTypeEnum.kPlaneSurface) continue;
                    var circles = new List<(double[] C, double R)>();
                    foreach (Edge e in f.Edges)
                        if (e.GeometryType == CurveTypeEnum.kCircleCurve && TryCircle(e, out var c, out _, out var r)) circles.Add((c, r));
                    var fps = FacePatterns(circles, 2);
                    if (fps.Count == 0) continue;
                    var (pc, _, R, holes) = fps.OrderByDescending(x => x.Holes.Count).First();
                    if (holes.Count <= bestN) continue;
                    // the pilot: the smallest circle around the axis, not the housing's outline
                    double cr = circles.Where(c => c.R > SmallHole && Len(Sub(c.C, pc)) < 1e-3).Min(c => c.R);
                    var n = U(((Plane)f.Geometry).Normal);
                    if (Dot(Sub(pc, mid), n) < 0) n = Mul(n, -1);   // out of the motor, whatever the face's sense
                    var x = Perp(n);
                    var y = Cross(n, x);
                    var ang = holes.Select(h => { var v = Sub(h, pc); return Math.Atan2(Dot(v, y), Dot(v, x)); }).ToArray();
                    best = new MotorFace(pc, n, x, R, cr, ang, bi, bi > 0 ? fi : 0);
                    bestN = holes.Count;
                }
            }
            return best;
        }

        // Motor mounts in the plates found by FindStacks (three or more bolt holes around a centre
        // hole), with nothing there yet. Whether a motor really fits is MotorsFor's job.
        // withTaken: also mounts that already have a motor (their shafts can still drive a belt or gear)
        public List<MotorMount> FindMotorMounts(List<Stack> stacks, bool withTaken = false)
        {
            var mounts = new List<MotorMount>();
            var mids = _plates.Select(p => (p.Plate, Mid: Mul(Add(P(p.O.RangeBox.MinPoint), P(p.O.RangeBox.MaxPoint)), 0.5))).ToList();
            foreach (var (o, plate) in _plates)
                foreach (var (f, rims) in FaceHoles(o, plate))   // read by FindStacks already
                    {
                        foreach (var (pc, cr, R, holes) in FacePatterns(rims.Select(x => (x.C, x.R)), 3))
                        {
                        if (mounts.Any(m => LineDist(m.C, m.Out, pc) < 0.01 && Len(Sub(m.C, pc)) < 2 && Math.Abs(m.R - R) < 0.02)) continue;   // the same ring seen from the plate's other face
                        var center = Px<Edge>(o, rims.First(x => Len(Sub(x.C, pc)) < 1e-6 && Math.Abs(x.R - cr) < 1e-6).E);
                        HoleInfo ch;
                        try { ch = Hole(center); }
                        catch (ShaperException) { continue; }   // the centre circle isn't a through hole (a counterbore or boss edge)
                        var m = new MotorMount
                        {
                            PlateName = o.Name, Center = center, PlateFace = Px<Face>(o, f), C = pc, R = R, CenterR = cr,
                            Out = Mul(ch.Dir, -1),
                            Holes = holes.Select(h => rims.First(x => Len(Sub(x.C, h)) < 1e-6)).Select(x => (Px<Edge>(o, x.E), x.C)).ToList(),
                        };
                        // the motor body goes away from the other plates
                        var others = mids.Where(x => x.Plate != plate).ToList();
                        if (others.Count > 0 && Dot(Sub(Mul(others.Aggregate(new double[3], (a, x) => Add(a, x.Mid)), 1.0 / others.Count), pc), m.Out) > 0)
                            Flip(m);
                        m.Taken = HasMotor(m);
                        if (withTaken || !m.Taken) mounts.Add(m);
                        }
                    }
            // two mounts on one plate closer than a motor is wide (alternate or slotted patterns): one motor,
            // on the one with the most holes (the spindexer plate got two NEOs inside each other)
            // the same goes for mounts on one axis in two plates (the spindexer's top and bottom plates both have a NEO pattern)
            bool Clash(MotorMount o, MotorMount m) =>
                (o.PlateName == m.PlateName && Len(Sub(o.C, m.C)) < 2.4 * Math.Max(o.R, m.R))
                || (Dot(o.Out, m.Out) > 0.999 && LineDist(o.C, o.Out, m.C) < 0.05);   // facing the same way: inside each other (opposite ways is a motor each side)
            return mounts.Where(m => !mounts.Any(o => o != m && Clash(o, m)
                && (o.Holes.Count > m.Holes.Count || (o.Holes.Count == m.Holes.Count && mounts.IndexOf(o) < mounts.IndexOf(m))))).ToList();
        }

        // A motor's shaft as a stack through its one plate, so a pitch circle sketched on it makes a
        // drive: its pulley or pinion goes on the face away from the motor (DriveRim takes High).
        public Stack MotorShaft(MotorMount m)
        {
            var far = Hole(m.Center).FarEdge;
            TryCircle(far, out var fc, out _, out _);
            var s = new Stack { P = m.C, N = Canonical(m.Out), ShaftBore = MotorShaftBore(m), Motor = (MotorsFor(m).FirstOrDefault() as MotorFit)?.Motor.Title };
            double t0 = s.T(m.C), t1 = s.T(fc);
            s.Holes.Add(new StackHole { Plate = -1, PlateName = m.PlateName, R = m.CenterR, Low = m.Center, High = far, TLow = Math.Min(t0, t1), THigh = Math.Max(t0, t1) });
            return s;
        }

        // The bore for a motor's pulley or pinion: goBILDA 8 mm REX, REV HD Hex / Core Hex 5 mm hex,
        // FRC motors (NEO, CIM, Kraken, Falcon) an 8 mm round bore (their key or spline isn't modelled).
        string MotorShaftBore(MotorMount m)
        {
            string t = MotorsFor(m).FirstOrDefault() is MotorFit f ? (f.Motor.Title + " " + IOPath.GetFileName(f.Motor.path ?? "")).ToLowerInvariant() : "";
            if (Regex.IsMatch(t, @"\b52\d\d-\d{4}|gobilda|yellow jacket")) return "8mm REX";
            if (Regex.IsMatch(t, @"rev-41-1[36]00|hd hex|core hex")) return "5mm hex";
            return "Round 8mm";
        }

        // The same mount, seen from the plate's other face.
        public void Flip(MotorMount m)
        {
            var h = Hole(m.Center);
            var far = h.FarEdge;
            TryCircle(far, out var fc, out _, out _);
            var shift = Sub(fc, m.C);
            m.Center = far;
            m.C = fc;
            m.Out = Mul(m.Out, -1);
            m.PlateFace = PlateFace(far);
            m.Holes = m.Holes.Select(x => (Hole(x.E).FarEdge, Add(x.C, shift))).ToList();
            m.Flipped = !m.Flipped;
        }

        bool HasMotor(MotorMount m)
        {
            foreach (var (lo, hi) in _hardware)
            {
                var mid = Mul(Add(lo, hi), 0.5);
                if (LineDist(m.C, m.Out, mid) < 0.3 && Math.Abs(Dot(Sub(mid, m.C), m.Out)) < 15) return true;
            }
            return false;
        }

        // Library motors that fit: same bolt circle, pilot no wider than the centre hole, every plate
        // hole on a motor hole. Exact hole count first.
        public List<MotorFit> MotorsFor(MotorMount m)
        {
            var fits = new List<MotorFit>();
            if (Lib == null) return fits;
            var a = Mul(m.Out, -1);              // the motor's front normal, once placed
            var px = Perp(a);
            var py = Cross(a, px);
            var phi = m.Holes.Select(h => { var v = Sub(h.C, m.C); return Math.Atan2(Dot(v, py), Dot(v, px)); }).ToList();
            static double Diff(double x) { x %= 2 * Math.PI; if (x < -Math.PI) x += 2 * Math.PI; if (x > Math.PI) x -= 2 * Math.PI; return Math.Abs(x); }
            foreach (var p in Lib.OfType("motor"))
            {
                MotorFace f;
                try { f = MotorFaceOf(Lib.AbsPath(p)); } catch (System.Exception e) { Log.Write($"motor {p.name}: {e.Message}"); continue; }
                if (f == null || Math.Abs(f.R - m.R) > 0.02 || f.CenterR > m.CenterR + 0.03) continue;
                // the rotation that puts the most plate holes on motor holes; a model can miss a hole
                // (a Kraken X44 has 11 of its 12), so up to a quarter may miss, but never fewer than 3 match
                MotorFit best = null;
                for (int k = 0; k < f.Angles.Length; k++)
                {
                    double rot = phi[0] - f.Angles[k];
                    int hit = phi.Count(t => f.Angles.Any(th => Diff(t - rot - th) < 1.5 * Math.PI / 180));
                    if (hit < 3 || hit < 0.75 * phi.Count || (best != null && hit <= best.Score)) continue;
                    best = new MotorFit(p, f, rot, k, hit);
                }
                if (best != null) fits.Add(best);
            }
            // most holes matched, then the motor whose hole count is closest to the plate's
            return fits.OrderByDescending(x => x.Score).ThenBy(x => Math.Abs(x.F.Angles.Length - m.Holes.Count)).ThenBy(x => x.Motor.Title.Length).ToList();
        }

        Matrix MotorMatrix(MotorMount m, MotorFit fit)
        {
            var a = Mul(m.Out, -1);
            var px = Perp(a);
            var py = Cross(a, px);
            var tx = Add(Mul(px, Math.Cos(fit.Rot)), Mul(py, Math.Sin(fit.Rot)));
            var f = fit.F;
            var mat = _tg.CreateMatrix();
            mat.SetToAlignCoordinateSystems(Pt(f.C), Vec(f.X), Vec(Cross(f.N, f.X)), Vec(f.N), Pt(m.C), Vec(tx), Vec(Cross(a, tx)), Vec(a));
            return mat;
        }

        public List<(string Path, Matrix M)> PreviewMotor(MotorMount m, MotorFit fit) =>
            new() { (Lib.AbsPath(fit.Motor), MotorMatrix(m, fit)) };

        // Placed against the plate, centred and clocked. A part-file motor is also constrained: face to
        // face, coaxial with the centre hole, and one bolt hole lined up; an assembly motor is placed only.
        public string CommitMotor(MotorMount m, MotorFit fit)
        {
            var (doc, asm) = ActiveAssembly();
            string path = Lib.AbsPath(fit.Motor), note = "";
            var plateCenter = CylinderFace(m.Center, Radius(m.Center));
            Tx(doc, "Shaper: motor", () =>
            {
                var occ = asm.Occurrences.Add(path, MotorMatrix(m, fit));
                if (fit.F.Body == 0) { note = " (placed; assembly motors aren't constrained)"; return; }
                var face = occ.SurfaceBodies[fit.F.Body].Faces[fit.F.Face];
                Anchored(doc, new object[] { m.PlateFace, plateCenter }, () =>
                {
                    var cons = asm.Constraints;
                    int made = 0;
                    string failed = "";
                    void Try(string what, Action add) { try { add(); made++; } catch (System.Exception e) { failed += ", " + what + " failed"; Log.Write("motor constraint: " + what + ": " + e.Message); } }
                    // centre and one bolt hole: the motor face's circles, now in assembly space
                    Edge Near(double[] at, double r) { foreach (Edge e in face.Edges) if (TryCircle(e, out var c, out _, out var er) && Len(Sub(c, at)) < 0.02 && (r <= 0 || Math.Abs(er - r) < 1e-3)) return e; return null; }
                    var tf = occ.Transformation;
                    double[] Moved(double[] p) { var q = Pt(p); q.TransformBy(tf); return P(q); }
                    double[] HoleAt(double a) => Add(fit.F.C, Mul(Add(Mul(fit.F.X, Math.Cos(a)), Mul(Cross(fit.F.N, fit.F.X), Math.Sin(a))), fit.F.R));
                    var mc = Near(Moved(fit.F.C), fit.F.CenterR);   // the pilot, not the housing outline around it
                    // the first motor hole that has an edge on the face and sits on a plate hole (some models leave one out)
                    Edge mh = null, plateHole = null;
                    foreach (var a in fit.F.Angles.Skip(fit.HoleIndex).Concat(fit.F.Angles.Take(fit.HoleIndex)))
                    {
                        var at = Moved(HoleAt(a));
                        var ph = m.Holes.OrderBy(h => Len(Sub(h.C, at))).First();
                        if (Len(Sub(ph.C, at)) > 0.05 || (mh = Near(at, 0)) == null) continue;
                        plateHole = ph.E; break;
                    }
                    // edges are looked up first: the face mate can swing the motor away before the axes pull it back
                    Try("face", () => cons.AddMateConstraint(face, m.PlateFace, 0.0));
                    if (mc != null && CylinderFace(mc, Radius(mc)) == null) failed += ", pilot has no cylinder";
                    if (plateHole != null && CylinderFace(plateHole, Radius(plateHole)) == null) failed += ", plate hole has no cylinder";
                    if (mc != null && plateCenter != null && CylinderFace(mc, Radius(mc)) is Face mcf)
                        Try("pilot", () => cons.AddMateConstraint(mcf, plateCenter, 0.0, InferredTypeEnum.kInferredLine, InferredTypeEnum.kInferredLine));
                    // a chamfered or countersunk motor hole has no cylinder at the rim: put its rim's centre on the plate hole's axis
                    if (mh != null && CylinderFace(plateHole, Radius(plateHole)) is Face phf)
                        Try("bolt hole", () => { if (CylinderFace(mh, Radius(mh)) is Face mhf) cons.AddMateConstraint(mhf, phf, 0.0, InferredTypeEnum.kInferredLine, InferredTypeEnum.kInferredLine);
                                                 else cons.AddMateConstraint(mh, phf, 0.0, InferredTypeEnum.kInferredPoint, InferredTypeEnum.kInferredLine); });
                    if (made < 3) note = $" ({made} of 3 constraints{(mc == null ? ", no pilot edge" : "")}{(mh == null ? ", no bolt hole edge" : "")}{failed})";
                });
            });
            AddRecent(path);
            return note;
        }
    }
}

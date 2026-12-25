// Pulleys and belts for the belt card: click two parallel bore rims, pick the belt type and
// tooth counts, and Shaper inserts a pulley on each and a belt between them.
//
// Pulleys come from the library (matched by belt type and tooth count from the part name) or
// are generated. Generated pulleys have the exact pitch and outside diameter (OD = teeth *
// pitch / pi - 2 * pitch line offset) and approximate round-bottomed grooves; the belt is a
// plain ring on the pulley ODs. Generated parts are kept in %LOCALAPPDATA%\Shaper\generated
// and copied next to the assembly (in "Hardware") when inserted, so teammates get them.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Inventor;
using IODir = System.IO.Directory;
using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace ShaperAddIn
{
    // Pitch, pitch line offset, tooth height, belt thickness and usual width, all mm.
    public record BeltProfile(string Name, double Pitch, double Plo, double ToothH, double Thick, double Width);

    // Hex bores by width across flats, round by diameter (mm, with clearance).
    public record Bore(string Name, bool Hex, double Size);

    public class BeltPlan
    {
        public Edge EA, EB;
        public BeltProfile Belt;
        public int ZA, ZB;
        public double WidthMm, CenterMm;
        public Bore Bore;
        public double SpacerMm;        // generated pulleys: a boss this tall on both faces, around the bore
        public string LibA, LibB;      // library pulley file, or null to generate
        public double MidA = double.NaN, MidB = double.NaN;   // cm out from each rim's plate face to the pulley's middle (its layout sketch); NaN: back on the face
        public Bore BoreA, BoreB;      // a pulley's own bore when it differs from Bore (one on a motor shaft)
    }

    public partial class Core
    {
        public static readonly BeltProfile[] BeltProfiles =
        {
            new("GT2 3mm", 3, 0.381, 1.14, 2.41, 9), new("HTD 5mm", 5, 0.5715, 2.06, 3.60, 15),
            new("GT2 2mm", 2, 0.254, 0.75, 1.38, 6), new("GT2 5mm", 5, 0.5715, 1.91, 3.81, 15),
            new("HTD 3mm", 3, 0.381, 1.17, 2.40, 9), new("HTD 8mm", 8, 0.6858, 3.36, 5.60, 20),
        };

        public static readonly Bore[] Bores =
        {
            new("1/2\" hex", true, 12.8), new("3/8\" hex", true, 9.6), new("8mm REX", true, 7.05), new("5mm hex", true, 5.1),
            new("Round 1/2\"", false, 12.8), new("Round 3/8\"", false, 9.6), new("Round 8mm", false, 8.1),
            new("Round 6mm", false, 6.1), new("Round 5mm", false, 5.1),
        };

        const double FlangeT = 1.5, FlangeLip = 1.5;   // mm: flange thickness and how far it stands above the teeth
        const double BoreChamfer = 0.5;                  // mm, both ends of the bore
        public static readonly double[] Spacers = { 0, 0.5, 1, 2 };   // mm

        // Material and look by display name from Inventor's libraries; a missing one is skipped.
        void SetLook(PartDocument doc, string material, string appearance)   // appearance null: the material's own
        {
            foreach (AssetLibrary lib in App.AssetLibraries)
            {
                try
                {
                    foreach (MaterialAsset m in lib.MaterialAssets)
                        if (m.DisplayName == material) { doc.ActiveMaterial = (Asset)m; material = null; break; }
                    if (appearance != null)
                    foreach (Asset a in lib.AppearanceAssets)
                        if (a.DisplayName == appearance) { doc.ActiveAppearance = a; appearance = null; break; }
                }
                catch (Exception e) { Log.Write($"look {lib.DisplayName}: {e.Message}"); }
                if (material == null && appearance == null) return;
            }
            Log.Write($"look: not found {material} {appearance}");
        }

        public static double OuterDiameter(BeltProfile b, int teeth) => teeth * b.Pitch / Math.PI - 2 * b.Plo;

        static string GeneratedDir => IOPath.Combine(Store.Dir, "generated");
        // Catalog parts Shaper models itself (WCP spacers, flanged screws) live in the team library, made on first use.
        string LibraryDir(string sub) => Lib != null ? IOPath.Combine(Lib.Root, sub) : GeneratedDir;

        static string Safe(string s) => Regex.Replace(s.Replace("\"", "in").Replace("/", "-"), @"[^\w .-]", "");

        // ------------------------------------------------------------------ library pulleys
        static (string Type, int Teeth)? Size(Part p) => Calc.PulleySize(p.name.Replace('_', ' ') + " " + p.Title);
        static bool Contains(EdgeCollection c, Edge e)
        {
            foreach (Edge x in c) if (x == e) return true;
            return false;
        }

        // Tooth counts the library has a pulley for, for this belt type.
        public List<int> LibraryTeeth(BeltProfile b)
        {
            if (Lib == null) return new List<int>();
            var teeth = new SortedSet<int>();
            foreach (var p in Lib.OfType("pulley"))
                if (Size(p) is (string type, int z) && type == b.Name) teeth.Add(z);
            return teeth.ToList();
        }

        // Library pulleys whose name says this belt type and tooth count.
        // bore: only pulleys that fit that shaft (null: any)
        public List<Part> LibraryPulleys(BeltProfile b, int teeth, string bore = null)
        {
            if (Lib == null) return new List<Part>();
            return Lib.OfType("pulley").Where(p => Size(p) is (string type, int z) && z == teeth && type == b.Name && (bore == null || Names.Bore(p) == bore))
                .OrderBy(p => p.Title.Length).ToList();
        }

        // REV DUO GT2 pulleys (REV-41-1669/71/73/75/77) are one flanged end of a pulley: two ends,
        // the second flipped back to back, make a whole one (the set's insert only widens it).
        static readonly Regex DuoEnd = new(@"REV-41-16(69|71|73|75|77)\b", RegexOptions.IgnoreCase);
        public static bool IsTwinEnd(string path) => DuoEnd.IsMatch(IOPath.GetFileName(path ?? ""));

        // Every occurrence a placed part needs: itself and, for a pulley end, its twin.
        static IEnumerable<(string Path, Matrix M)> Items(Placed g)
        {
            yield return (g.Path, g.M);
            if (g.Twin != null) yield return (g.Path, g.Twin);
        }

        // ------------------------------------------------------------------ generated parts
        static PlanarSketch SketchOn(PartComponentDefinition cd, object plane) => cd.Sketches.Add(plane);

        static PartFeature Extrude(PartComponentDefinition cd, PlanarSketch sk, double distCm, PartFeatureOperationEnum op)
        {
            var d = cd.Features.ExtrudeFeatures.CreateExtrudeDefinition(sk.Profiles.AddForSolid(), op);
            if (distCm > 0) d.SetDistanceExtent(distCm, PartFeatureExtentDirectionEnum.kPositiveExtentDirection);
            else d.SetThroughAllExtent(PartFeatureExtentDirectionEnum.kPositiveExtentDirection);
            return (PartFeature)cd.Features.ExtrudeFeatures.Add(d);
        }

        PartDocument NewPart() => (PartDocument)App.Documents.Add(DocumentTypeEnum.kPartDocumentObject,
            App.FileManager.GetTemplateFile(DocumentTypeEnum.kPartDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), false);

        void SaveNew(PartDocument doc, string path, string description)
        {
            try
            {
                doc.PropertySets["Design Tracking Properties"]["Description"].Value = description;
                IODir.CreateDirectory(IOPath.GetDirectoryName(path));
                doc.SaveAs(path, false);
            }
            finally { doc.Close(true); }
        }

        // A pulley along +Z from the origin: flange, toothed width, flange. "Belt plane" is where
        // the belt starts (z = flange thickness).
        public string PulleyFile(BeltProfile b, int teeth, Bore bore, double widthMm, double spacerMm = 0)
        {
            string spacer = spacerMm > 0 ? $" spacer {spacerMm:0.#}mm" : "";
            string path = IOPath.Combine(GeneratedDir, Safe($"Pulley {b.Name} {teeth}T {bore.Name} {widthMm:0.#}mm{spacer} v2") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double ro = OuterDiameter(b, teeth) / 20, rf = ro + FlangeLip / 10, ft = FlangeT / 10, w = widthMm / 10, s = spacerMm / 10;
            double boreR = bore.Size / 20 * (bore.Hex ? 2 / Math.Sqrt(3) : 1);   // across corners
            if (boreR > ro - b.ToothH / 10 - 0.05)
                throw new ShaperException($"A {bore.Name} bore doesn't fit a {teeth}T {b.Name} pulley; use more teeth or a smaller bore.");
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var xy = cd.WorkPlanes[3];
                // A sketch on the plane at height z (cm), with the circles given as (centre is the Z axis).
                PlanarSketch At(double z, params double[] radii)
                {
                    object plane = xy;
                    if (z > 0) { var wp = cd.WorkPlanes.AddByPlaneAndOffset(xy, z); wp.Visible = false; plane = wp; }
                    var k = SketchOn(cd, plane);
                    var c = k.ModelToSketchSpace(_tg.CreatePoint(0, 0, z));
                    foreach (double r in radii) k.SketchCircles.AddByCenterRadius(c, r);
                    return k;
                }
                double top = s + 2 * ft + w;                                 // spacers sit at 0..s and top..top+s
                Extrude(cd, At(s, ro), 2 * ft + w, PartFeatureOperationEnum.kNewBodyOperation);   // core
                Extrude(cd, At(s, ro, rf), ft, PartFeatureOperationEnum.kJoinOperation);             // flanges
                Extrude(cd, At(s + ft + w, ro, rf), ft, PartFeatureOperationEnum.kJoinOperation);
                if (s > 0)
                {
                    double rs = Math.Min(boreR + 0.25, ro - b.ToothH / 10);   // a 2.5 mm wall around the bore
                    Extrude(cd, At(0, rs), s, PartFeatureOperationEnum.kJoinOperation);
                    Extrude(cd, At(top, rs), s, PartFeatureOperationEnum.kJoinOperation);
                }

                // grooves: a circle through the two groove edges on the OD and the groove bottom
                var beltPlane = cd.WorkPlanes.AddByPlaneAndOffset(xy, s + ft);
                beltPlane.Name = "Belt plane";
                beltPlane.Visible = false;
                double d = b.ToothH / 10, gw = 0.62 * b.Pitch / 10;
                double rg = (gw * gw / 4 + d * d) / (2 * d), rc = ro - d + rg;
                var sk = SketchOn(cd, beltPlane);
                var c0 = sk.ModelToSketchSpace(_tg.CreatePoint(0, 0, s + ft));
                for (int i = 0; i < teeth; i++)
                {
                    double a = 2 * Math.PI * i / teeth;
                    sk.SketchCircles.AddByCenterRadius(_tg.CreatePoint2d(c0.X + rc * Math.Cos(a), c0.Y + rc * Math.Sin(a)), rg);
                }
                Extrude(cd, sk, w, PartFeatureOperationEnum.kCutOperation);

                sk = SketchOn(cd, xy);                                       // bore
                var o = _tg.CreatePoint2d(0, 0);
                if (bore.Hex) sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(bore.Size / 20, 0), false);
                else sk.SketchCircles.AddByCenterRadius(o, bore.Size / 20);
                var cut = Extrude(cd, sk, 0, PartFeatureOperationEnum.kCutOperation);

                // chamfer the bore where it meets the two outer faces, so the pulley slides onto a shaft
                var ends = App.TransientObjects.CreateEdgeCollection();
                foreach (Face f in cut.Faces)
                    foreach (Edge e in f.Edges)
                    {
                        double z1 = e.StartVertex.Point.Z, z2 = e.StopVertex.Point.Z;
                        bool end = Math.Abs(z1 - z2) < 1e-6 && (Math.Abs(z1) < 1e-6 || Math.Abs(z1 - (top + s)) < 1e-6);
                        if (end && !Contains(ends, e)) ends.Add(e);
                    }
                if (ends.Count > 0) cd.Features.ChamferFeatures.AddUsingDistance(ends, BoreChamfer / 10);
                SetLook(doc, "PET Plastic", "Smooth - Black");
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"{teeth}T {b.Name} pulley, {widthMm:0.#} mm, {bore.Name} bore{spacer} (Shaper)");
            return path;
        }

        // Outline of two circles joined by their outer tangents (ra at the origin, rb at (c, 0)), cm.
        void Hull(PlanarSketch sk, double ra, double rb, double c)
        {
            double al = Math.Asin((ra - rb) / c), s = Math.Sin(al), k = Math.Cos(al);
            Point2d P(double x, double y) => _tg.CreatePoint2d(x, y);
            var arcA = sk.SketchArcs.AddByCenterStartEndPoint(P(0, 0), P(ra * s, ra * k), P(ra * s, -ra * k), true);
            var arcB = sk.SketchArcs.AddByCenterStartEndPoint(P(c, 0), P(c + rb * s, -rb * k), P(c + rb * s, rb * k), true);
            sk.SketchLines.AddByTwoPoints(arcA.StartSketchPoint, arcB.EndSketchPoint);
            sk.SketchLines.AddByTwoPoints(arcA.EndSketchPoint, arcB.StartSketchPoint);
        }

        // Outline around circles given counter-clockwise (x, y, r in cm): the outer tangent from each
        // circle to the next and the arc it wraps on each (as Core.BeltLength measures it).
        void Loop(PlanarSketch sk, IList<(double X, double Y, double R)> c)
        {
            int n = c.Count;
            var alpha = new double[n];   // outward normal of the tangent leaving circle i
            for (int i = 0; i < n; i++)
            {
                var (a, b) = (c[i], c[(i + 1) % n]);
                double dx = b.X - a.X, dy = b.Y - a.Y, d = Math.Sqrt(dx * dx + dy * dy);
                alpha[i] = Math.Atan2(dy, dx) - Math.PI / 2 + Math.Asin((a.R - b.R) / d);
            }
            Point2d On((double X, double Y, double R) q, double t) => _tg.CreatePoint2d(q.X + q.R * Math.Cos(t), q.Y + q.R * Math.Sin(t));
            var arcs = new SketchArc[n];
            for (int j = 0; j < n; j++)   // on circle j: from where the incoming tangent lands to where the next leaves
                arcs[j] = sk.SketchArcs.AddByCenterStartEndPoint(_tg.CreatePoint2d(c[j].X, c[j].Y), On(c[j], alpha[(j + n - 1) % n]), On(c[j], alpha[j]), true);
            for (int j = 0; j < n; j++)
                sk.SketchLines.AddByTwoPoints(arcs[j].EndSketchPoint, arcs[(j + 1) % n].StartSketchPoint);
        }

        // A belt around three or more pulleys, along +Z from the origin; pulley centres (mm, in the
        // part's XY plane) given counter-clockwise.
        public string LoopBeltFile(BeltProfile b, IList<(double X, double Y, int Teeth)> c, double widthMm, double lengthMm)
        {
            string key = string.Join(";", c.Select(q => $"{q.Teeth}:{q.X:0.00},{q.Y:0.00}"));
            uint h = 2166136261;   // FNV-1a: a short, stable name for this layout
            foreach (char ch in key) h = (h ^ ch) * 16777619;
            string path = IOPath.Combine(GeneratedDir, Safe($"Belt {b.Name} {string.Join("-", c.Select(q => q.Teeth + "T"))} {widthMm:0.#}mm {h:x8}") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double t = (b.Thick - b.ToothH) / 10;
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var sk = SketchOn(cd, cd.WorkPlanes[3]);
                Loop(sk, c.Select(q => (q.X / 10, q.Y / 10, OuterDiameter(b, q.Teeth) / 20 + t)).ToList());
                Loop(sk, c.Select(q => (q.X / 10, q.Y / 10, OuterDiameter(b, q.Teeth) / 20)).ToList());
                Extrude(cd, sk, widthMm / 10, PartFeatureOperationEnum.kNewBodyOperation);
                SetLook(doc, "Rubber, Black", "Rubber - Black");
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"{Math.Round(lengthMm / b.Pitch)}T {b.Name} belt, {widthMm:0.#} mm, around {string.Join(" + ", c.Select(q => q.Teeth + "T"))} (Shaper)");
            return path;
        }

        // The belt as a ring sitting on both pulley ODs, along +Z from the origin; pulley A's axis
        // is the Z axis, pulley B's is the work axis "Pulley B axis" at (center, 0).
        public string BeltFile(BeltProfile b, int za, int zb, double centerMm, double widthMm)
        {
            string path = IOPath.Combine(GeneratedDir, Safe($"Belt {b.Name} {za}T-{zb}T C{centerMm:0.00} {widthMm:0.#}mm v2") + ".ipt");
            if (IOFile.Exists(path)) return path;
            double ra = OuterDiameter(b, za) / 20, rb = OuterDiameter(b, zb) / 20, c = centerMm / 10, t = (b.Thick - b.ToothH) / 10;
            if (c <= Math.Abs(ra - rb) + 2 * t) throw new ShaperException("The pulleys overlap at that center distance.");
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var sk = SketchOn(cd, cd.WorkPlanes[3]);
                Hull(sk, ra + t, rb + t, c);
                Hull(sk, ra, rb, c);
                Extrude(cd, sk, widthMm / 10, PartFeatureOperationEnum.kNewBodyOperation);
                var wp = cd.WorkPoints.AddFixed(_tg.CreatePoint(c, 0, 0));
                wp.Visible = false;
                var ax = cd.WorkAxes.AddByNormalToSurface(cd.WorkPlanes[3], wp);
                ax.Name = "Pulley B axis";
                ax.Visible = false;
                SetLook(doc, "Rubber, Black", "Rubber - Black");   // real belts are neoprene; Inventor has no neoprene
            }
            catch { doc.Close(true); throw; }
            var loops = Calc.SizeLoop(centerMm, za, zb, b.Pitch, false);
            string size = loops.Count > 0 ? $"{loops.OrderBy(l => Math.Abs(l.Delta)).First().Count}T " : "";
            SaveNew(doc, path, $"{size}{b.Name} belt, {widthMm:0.#} mm, {za}T-{zb}T at {centerMm:0.00} mm (Shaper)");
            return path;
        }

        // ------------------------------------------------------------------ placement
        static Face PlateFace(Edge rim)
        {
            foreach (Face f in rim.Faces)
                if (f.SurfaceType == SurfaceTypeEnum.kPlaneSurface) return f;
            return null;
        }

        Matrix Frame(double[] origin, double[] x, double[] z)
        {
            var m = _tg.CreateMatrix();
            m.SetCoordinateSystem(Pt(origin), Vec(x), Vec(Cross(z, x)), Vec(z));
            return m;
        }

        sealed class Placed
        {
            public string Path;
            public Matrix M;
            public double MidCm;           // pulley middle, along its axis from the plate face
            public int AxisIndex = 2;      // the part's own axis (work axis index - 1); -1 = not through its origin
            public Matrix Twin;            // a second, flipped copy (a pulley made of two ends), or null
            public double Lift;            // cm off the plate face (out to its layout sketch)
        }

        // Pulleys, gears and bearings placed on shafts (this auto run): back face, outward direction, width (cm).
        // Not readonly: a plan made from chat has its own (McpAuto).
        public Dictionary<string, (double[] Back, double[] Dir, double Len, bool Bearing)> OnShaft = new();

        // Spacers filling a shaft between its two plates around the pulleys and gears on it: plate to part
        // and part to part, so nothing slides. Measured from the low plate's inside rim along s.N.
        public (Edge Rim, List<(string Path, double AtCm)> Spacers) ShaftSpacers(Stack s, Bore bore)
        {
            var none = ((Edge)null, new List<(string, double)>());
            var parts = OnShaft.Values.Where(p => Len(Sub(Sub(p.Back, s.P), Mul(s.N, s.T(p.Back)))) < 0.05)
                .Select(p => { double t = s.T(p.Back), e = t + p.Len * Math.Sign(Dot(p.Dir, s.N)); return (Lo: Math.Min(t, e), Hi: Math.Max(t, e), p.Bearing); })
                .OrderBy(p => p.Lo).ToList();
            var drives = parts.Where(p => !p.Bearing).ToList();
            var plates = s.Plates();
            if (drives.Count == 0 || plates.Count < 2) return none;
            var low = plates.LastOrDefault(p => p.Max(h => h.THigh) <= drives.Min(x => x.Lo) + 0.01);
            var high = plates.FirstOrDefault(p => p.Min(h => h.TLow) >= drives.Max(x => x.Hi) - 0.01);
            if (low == null || high == null) return none;
            var rim = low.OrderByDescending(h => h.THigh).First();
            double f0 = rim.THigh, f1 = high.Min(h => h.TLow), at = f0;
            var spacers = new List<(string, double)>();
            // bearings standing into the gap count too: the stack starts and ends at them
            foreach (var p in parts.Where(p => p.Hi > f0 && p.Lo < f1).Append((Lo: f1, Hi: 0.0, Bearing: false)))
            {
                if (p.Lo - at >= 0.03)
                    foreach (var (path, len) in SpacerStack(bore, p.Lo - at)) { spacers.Add((path, at - f0)); at += len; }
                at = Math.Max(at, p.Hi);
            }
            return (rim.High, spacers);
        }

        // WCP acetal spacers (wcproducts.com/products/plastic-washers), thickest first:
        // thickness (in), its label, and the SKU for 1/2" hex x 3/4" OD and 3/8" hex x 5/8" OD.
        static readonly (double In, string Label, string Half, string ThreeEighths)[] WcpSpacers =
        {
            (2, "2\"", "WCP-0792", "WCP-0961"), (1, "1\"", "WCP-0791", "WCP-0960"), (0.5, "1/2\"", "WCP-0790", "WCP-0959"),
            (0.25, "1/4\"", "WCP-0789", "WCP-0958"), (0.125, "1/8\"", "WCP-0788", "WCP-0957"),
            (1 / 16.0, "1/16\"", "WCP-0787", "WCP-0956"), (1 / 32.0, "1/32\"", "WCP-0786", "WCP-0955"),
        };

        // Spacers filling lenCm (path, length cm). 1/2" and 3/8" hex: a stack of WCP spacers, thickest
        // first, what's left under 1/32" as play. Other bores: one spacer cut to length.
        IEnumerable<(string Path, double LenCm)> SpacerStack(Bore bore, double lenCm)
        {
            bool half = bore?.Name == "1/2\" hex";
            if (!half && bore?.Name != "3/8\" hex")
            {
                var (id, od) = ShaftSpacer(bore);
                yield return (SpacerFile(id, od, Math.Round(lenCm * 10, 2)), lenCm);
                yield break;
            }
            foreach (var w in WcpSpacers)
                for (double t = w.In * 2.54; lenCm >= t - 1e-4; lenCm -= t) yield return (WcpSpacerFile(w, half), t);
        }

        // Every catalog part Shaper models into the library, made at once (so a full set can be committed)
        internal List<string> MakeLibraryParts()
        {
            var made = WcpSpacers.SelectMany(w => new[] { WcpSpacerFile(w, true), WcpSpacerFile(w, false) }).ToList();
            foreach (var (name, quarter) in new[] { ("1/4-20 UNC", true), ("#10-32 UNF", false) })
                made.Add(FlangedButtonFile(Fasteners.Inch.First(x => x.Name == name), quarter));
            return made;
        }

        string WcpSpacerFile((double In, string Label, string Half, string ThreeEighths) w, bool half)
        {
            string sku = half ? w.Half : w.ThreeEighths;
            string path = IOPath.Combine(LibraryDir(@"WCP\Plastic Spacers"), sku + " Plastic Spacer.ipt");
            if (IOFile.Exists(path)) return path;
            double ro = half ? 0.9525 : 0.79375, af = half ? 1.283 : 0.965;   // cm: OD radius; hex bore a hair over the shaft
            var doc = NewPart();
            try
            {
                var cd = doc.ComponentDefinition;
                var sk = SketchOn(cd, cd.WorkPlanes[3]);
                var o = _tg.CreatePoint2d(0, 0);
                sk.SketchCircles.AddByCenterRadius(o, ro);
                sk.SketchLines.AddAsPolygon(6, o, _tg.CreatePoint2d(af / 2, 0), false);
                Extrude(cd, sk, w.In * 2.54, PartFeatureOperationEnum.kNewBodyOperation);
                SetLook(doc, "Acetal Resin, Black", null);
                doc.PropertySets["Design Tracking Properties"]["Part Number"].Value = sku;
            }
            catch { doc.Close(true); throw; }
            SaveNew(doc, path, $"{w.Label} WD x {(half ? "1/2\" Hex ID x 3/4\"" : "3/8\" Hex ID x 5/8\"")} OD Plastic Spacer ({sku})");
            return path;
        }

        // Spacer on a shaft between a plate and a pulley or gear: clears the shaft (ID), mm.
        static (double Id, double Od) ShaftSpacer(Bore bore) => bore?.Name switch
        {
            "1/2\" hex" => (14.8, 19.05), "3/8\" hex" => (11.2, 15.875), "8mm REX" => (8.2, 14), "5mm hex" => (5.9, 10),
            _ => (bore?.Size + 0.2 ?? 13, (bore?.Size ?? 12.8) + 6),
        };

        // A pulley or gear whose layout sketch is out in the gap: its middle on the sketch plane
        // (midAt cm out from the plate face). Where it sits goes in OnShaft, for its shaft's spacer line.
        Placed Lifted(Placed g, HoleInfo h, Bore bore, double midAt)
        {
            var outward = Mul(h.Dir, -1);
            double lift = double.IsNaN(midAt) ? 0 : midAt - g.MidCm;
            if (lift < 0.03) lift = 0;   // the sketch is within the part: back on the face, as without one
            MoveTo(g, h, lift + (_drive?.Shift ?? 0));
            string key = PointKey(h.Center) + "|" + midAt.ToString("F3", CultureInfo.InvariantCulture) + "|" + _drive?.Id;
            Register(key, g, h);
            if (_drive == null) return g;
            // Another drive's pulley or gear already where this one goes (both sketched on the plate face, say):
            // this whole drive moves out along its shafts past it, every part together, so a belt or mesh stays in plane.
            _drive.Members[key] = (g, h);
            for (int pass = 0; pass < 6; pass++)
            {
                double need = _drive.Members.Max(m => Clearance(m.Value.G, m.Value.H));
                if (need < 1e-4) break;
                _drive.Shift += need;
                foreach (var m in _drive.Members) { MoveTo(m.Value.G, m.Value.H, m.Value.G.Lift + need); Register(m.Key, m.Value.G, m.Value.H); }
                Log.Write($"drive moved {need * 10:0.0} mm out along its shaft to clear another drive's part");
            }
            return g;
        }

        // Out from the plate face to `lift` (cm): the part (and a REV pair's other end) slides along its axis.
        void MoveTo(Placed g, HoleInfo h, double lift)
        {
            double d = lift - g.Lift;
            if (Math.Abs(d) < 1e-9) return;
            var t = _tg.CreateMatrix();
            t.SetTranslation(Vec(Mul(h.Dir, -d)));
            g.M.TransformBy(t);
            g.Twin?.TransformBy(t);
            g.Lift = lift;
        }

        void Register(string key, Placed g, HoleInfo h) =>
            OnShaft[key] = (Add(h.Center, Mul(h.Dir, -g.Lift)), Mul(h.Dir, -1), 2 * g.MidCm, false);   // a REV pair: MidCm already spans both ends

        // How far (cm) this part must move out to clear other drives' parts on its shaft; 0 when clear.
        double Clearance(Placed g, HoleInfo h)
        {
            var outward = Mul(h.Dir, -1);
            double lo = g.Lift, hi = g.Lift + 2 * g.MidCm, need = 0;
            foreach (var (k, p) in OnShaft)
            {
                if (p.Bearing || k.EndsWith("|" + _drive.Id)) continue;
                var off = Sub(p.Back, h.Center);
                if (Len(Sub(off, Mul(outward, Dot(off, outward)))) > 0.05 || Math.Abs(Dot(p.Dir, outward)) < 0.999) continue;   // another shaft
                double a = Dot(off, outward), b = a + p.Len * Math.Sign(Dot(p.Dir, outward));
                (a, b) = (Math.Min(a, b), Math.Max(a, b));
                if (a < hi - 1e-3 && b > lo + 1e-3) need = Math.Max(need, b - lo);
            }
            return need;
        }

        // One drive's planning: its parts, and how far they've all moved out to clear other drives.
        sealed class DriveCtx
        {
            public string Id;
            public double Shift;
            public Dictionary<string, (Placed G, HoleInfo H)> Members = new();
        }
        DriveCtx _drive;

        // A drive line plans between these: its old places on the shafts are forgotten (it's re-planning).
        public void BeginDrive(object line)
        {
            string id = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(line).ToString(CultureInfo.InvariantCulture);
            foreach (var k in OnShaft.Keys.Where(k => k.EndsWith("|" + id)).ToList()) OnShaft.Remove(k);
            _drive = new DriveCtx { Id = id };
        }

        public void EndDrive() => _drive = null;

        // Where a pulley sits on a rim: its back against the plate face, axis out of the hole.
        Placed PlacePulley(string libPath, BeltPlan p, int teeth, HoleInfo h, Bore bore = null)
        {
            var outward = Mul(h.Dir, -1);
            if (libPath == null)
            {
                string path = PulleyFile(p.Belt, teeth, bore ?? p.Bore, p.WidthMm, p.SpacerMm);
                return new Placed { Path = path, M = Frame(h.Center, Perp(outward), outward), MidCm = (2 * p.SpacerMm + 2 * FlangeT + p.WidthMm) / 20 };
            }
            return PlaceLibraryDisc(libPath, h);
        }

        // Angle (rad, about axis) from Perp(axis) to the normal of a bore flat (the nearest flat face within
        // 10 mm of the axis), or null for a round bore. Every hex Shaper places has a flat normal on
        // Perp(axis): turning a library part by -angle lines its bore up with the shaft.
        readonly Dictionary<string, double?> _boreFlat = new(StringComparer.OrdinalIgnoreCase);
        double? BoreFlat(string path, double[] c, double[] axis)
        {
            if (_boreFlat.TryGetValue(path, out var known)) return known;
            double[] px = Perp(axis), py = Cross(axis, px);
            double best = 1.0;
            double? turn = null;
            foreach (var b in BodiesOf(path))
                foreach (Face f in b.Faces)
                    if (f.SurfaceType == SurfaceTypeEnum.kPlaneSurface && f.Geometry is Plane pl)
                    {
                        var n = new[] { pl.Normal.X, pl.Normal.Y, pl.Normal.Z };
                        if (Math.Abs(Dot(n, axis)) > 0.01) continue;
                        double d = Math.Abs(Dot(n, Sub(P(pl.RootPoint), c)));
                        if (d > 0.1 && d < best) (best, turn) = (d, Math.Atan2(Dot(n, py), Dot(n, px)));
                    }
            return _boreFlat[path] = turn;
        }

        // A library pulley or gear on a rim: its thinnest box direction is its axis; its back on
        // the plate face, the rest out of the hole.
        Placed PlaceLibraryDisc(string libPath, HoleInfo h)
        {
            var outward = Mul(h.Dir, -1);
            var box = RangeOf(libPath);
            double[] lo = P(box.MinPoint), hi = P(box.MaxPoint), ext = Sub(hi, lo);
            int i = ext[0] <= ext[1] && ext[0] <= ext[2] ? 0 : ext[1] <= ext[2] ? 1 : 2;
            int j = (i + 1) % 3, k = (i + 2) % 3;
            bool twin = IsTwinEnd(libPath);
            if (twin)   // the pair spans the end and its mirror through the origin
            {
                (lo[i], hi[i]) = (Math.Min(lo[i], -hi[i]), Math.Max(hi[i], -lo[i]));
                ext = Sub(hi, lo);
            }
            var axis = new double[3];
            axis[i] = 1;
            var c = Mul(Add(lo, hi), 0.5);
            var back = Sub(c, Mul(axis, ext[i] / 2));
            var m = Align(back, axis, h.Center, outward);
            if (BoreFlat(libPath, c, axis) is double turn)   // a hex bore: its flats turned to the shaft's
            {
                var rot = _tg.CreateMatrix();
                rot.SetToRotation(-turn, Vec(outward), Pt(h.Center));
                m.TransformBy(rot);
            }
            Matrix second = null;
            if (twin)   // 180 degrees about a j-direction line through the pulley's axis at the end's boss face
            {           // (i = 0): back to back, its half-ring bosses between the first's. REV's axis isn't the origin.
                var jv = new double[3];
                jv[j] = 1;
                var pivot = (double[])c.Clone();
                pivot[i] = 0;
                second = _tg.CreateMatrix();
                second.SetToRotation(Math.PI, Vec(jv), Pt(pivot));
                second.TransformBy(m);
            }
            return new Placed
            {
                Path = libPath, M = m, MidCm = ext[i] / 2, Twin = second,
                AxisIndex = Math.Abs(c[j]) < 0.005 && Math.Abs(c[k]) < 0.005 ? i : -1,
            };
        }

        (Placed A, Placed B, Placed Belt, HoleInfo HA, HoleInfo HB, string Warn) Layout(BeltPlan p)
        {
            var ha = Hole(p.EA);
            var hb = Hole(p.EB);
            var outward = Mul(ha.Dir, -1);
            string warn = "";
            if (Math.Abs(Dot(Sub(hb.Center, ha.Center), outward)) > 0.05)
                warn = "The two rims aren't on the same plane; the belt follows the first one.";
            var a = Lifted(PlacePulley(p.LibA, p, p.ZA, ha, p.BoreA), ha, p.BoreA ?? p.Bore, p.MidA);
            var b = Lifted(PlacePulley(p.LibB, p, p.ZB, hb, p.BoreB), hb, p.BoreB ?? p.Bore, p.MidB);
            var toB = Sub(hb.Center, ha.Center);
            var x = Sub(toB, Mul(outward, Dot(toB, outward)));
            double center = Len(x) * 10;
            var beltOrigin = Add(ha.Center, Mul(outward, a.Lift + a.MidCm - p.WidthMm / 20));
            var belt = new Placed { Path = BeltFile(p.Belt, p.ZA, p.ZB, center, p.WidthMm), M = Frame(beltOrigin, Mul(x, 1 / Len(x)), outward) };
            return (a, b, belt, ha, hb, warn);
        }

        public List<(string Path, Matrix M)> PreviewBelt(BeltPlan p)
        {
            var (a, b, belt, _, _, _) = Layout(p);
            return Items(a).Concat(Items(b)).Append((belt.Path, belt.M)).ToList();
        }

        const string PartsDir = "Hardware", OldPartsDir = "Shaper Parts";   // its name up to 0.8.0

        // Generated parts go next to the assembly ("Hardware"), so the assembly can find them
        // on every computer; without a saved assembly they stay in the generated folder.
        string Keep(AssemblyDocument doc, string path)
        {
            if (!path.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(((Document)doc).FullFileName)) return path;
            string home = IOPath.GetDirectoryName(((Document)doc).FullFileName), name = IOPath.GetFileName(path);
            string old = IOPath.Combine(home, OldPartsDir, name);
            if (IOFile.Exists(old)) return old;   // a second copy would clash: projects use unique file names
            string dir = IOPath.Combine(home, PartsDir), dest = IOPath.Combine(dir, name);
            if (!IOFile.Exists(dest))
            {
                IODir.CreateDirectory(dir);
                IOFile.Copy(path, dest);
            }
            return dest;
        }

        object AxisProxy(ComponentOccurrence occ, int index)
        {
            var axes = occ.Definition is PartComponentDefinition pd ? pd.WorkAxes : ((AssemblyComponentDefinition)occ.Definition).WorkAxes;
            occ.CreateGeometryProxy(axes[index + 1], out object proxy);
            return proxy;
        }

        public string CommitBelt(BeltPlan p)
        {
            var (doc, asm) = ActiveAssembly();
            var (a, b, belt, ha, hb, warn) = Layout(p);
            var faceA = PlateFace(p.EA);
            Tx(doc, "Shaper: pulleys and belt", () =>
            {
                var oa = asm.Occurrences.Add(Keep(doc, a.Path), a.M);
                var ob = asm.Occurrences.Add(Keep(doc, b.Path), b.M);
                var obelt = asm.Occurrences.Add(Keep(doc, belt.Path), belt.M);
                var plateFaces = new object[] { ha.Face, hb.Face, faceA, PlateFace(p.EB) }.Where(f => f != null).ToArray();
                Anchored(doc, plateFaces, () =>
                {
                    var cons = asm.Constraints;
                    void Pulley(ComponentOccurrence occ, Placed pl, HoleInfo h, Edge rim)
                    {
                        if (pl.AxisIndex >= 0 && h.Face != null) cons.AddMateConstraint(AxisProxy(occ, pl.AxisIndex), h.Face, 0.0,
                                InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);   // the hole's axis, not its surface
                        if (pl.Lift > 0) occ.Transformation = pl.M;   // out at its sketch: held there, the spacer fills the gap
                        else if (pl.Path.StartsWith(GeneratedDir, StringComparison.OrdinalIgnoreCase) && PlateFace(rim) is Face plate)
                        {
                            occ.CreateGeometryProxy(((PartComponentDefinition)occ.Definition).WorkPlanes[3], out object xy);
                            cons.AddFlushConstraint(xy, plate, 0.0);   // back of the pulley on the plate
                        }
                    }
                    Pulley(oa, a, ha, p.EA);
                    Pulley(ob, b, hb, p.EB);
                    var bd = (PartComponentDefinition)obelt.Definition;
                    if (a.AxisIndex >= 0) cons.AddMateConstraint(AxisProxy(obelt, 2), AxisProxy(oa, a.AxisIndex), 0.0);
                    if (b.AxisIndex >= 0)
                    {
                        obelt.CreateGeometryProxy(bd.WorkAxes["Pulley B axis"], out object bAxis);
                        cons.AddMateConstraint(bAxis, AxisProxy(ob, b.AxisIndex), 0.0);
                    }
                    if (p.LibA == null)   // belt on pulley A's belt plane
                    {
                        obelt.CreateGeometryProxy(bd.WorkPlanes[3], out object bxy);
                        oa.CreateGeometryProxy(((PartComponentDefinition)oa.Definition).WorkPlanes["Belt plane"], out object ap);
                        cons.AddFlushConstraint(bxy, ap, 0.0);
                    }
                    // axis mates slide a library pulley's origin (and the belt with it) onto the hole: put them back
                    // and lifted ones are held only by the axis, so the belt's flush slid one along it: put them back too
                    if (p.LibA != null || a.Lift > 0) { oa.Transformation = a.M; obelt.Transformation = belt.M; }
                    if (p.LibB != null || b.Lift > 0) ob.Transformation = b.M;
                    foreach (var (pl, h) in new[] { (a, ha), (b, hb) })   // a pulley's second end, back to back with the first
                        if (pl.Twin != null)
                        {
                            var ot = asm.Occurrences.Add(Keep(doc, pl.Path), pl.Twin);
                            if (pl.AxisIndex >= 0 && h.Face != null)
                                cons.AddMateConstraint(AxisProxy(ot, pl.AxisIndex), h.Face, 0.0, InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine);
                            ot.Transformation = pl.Twin;
                        }
                });
            });
            if (p.LibA != null) AddRecent(p.LibA);
            if (p.LibB != null) AddRecent(p.LibB);
            return warn;
        }
    }
}

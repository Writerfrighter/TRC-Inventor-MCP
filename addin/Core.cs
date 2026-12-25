// Everything that reads or changes the model. Runs on Inventor's UI thread (in-process).
// Inventor's internal units are cm; everything shown to the user is mm.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Inventor;
using IOFile = System.IO.File;
using IOPath = System.IO.Path;

namespace ShaperAddIn
{
    public record CcRow(int Row, double? Len, double? Height, string Size);

    // Seat of a part, in the part's own space: the edge (by index) that goes on the hole rim,
    // where it is, and which side of it the part's body is (+1 = along the edge normal).
    public record Seat(int Body, int Face, int Edge, int Side, double[] C, double[] N, bool Shoulder);

    public class HoleInfo
    {
        public double[] Center, Normal, Dir, FarCenter;
        public double Radius, Depth;   // cm
        public Edge FarEdge;
        public Face Face;
    }

    public class Issue
    {
        public string Name, Kind, Detail;
    }

    public class BoltPlan
    {
        public Edge E1, E2;
        public HoleInfo H1;
        public bool Two;
        public double Grip;            // cm
        public double[] C2, N2;
        public double? GapMm;
        public ThreadSpec Thread;
        public List<string> Threads;   // every thread that fits, for the card's Thread pill
        public bool Tapped, Nut;
        public double? ThreadMm;       // into the tapped part (null: no tapped part known)
        public string Head;
        public bool HeadSwapped;       // button asked for, none long enough: socket head
        public List<CcRow> Screws;
        public CcRow Screw, NutRow;
        public double NeedMm;
        public Func<string, int, string> Member;   // Content Center writes a new size's file into the library, so only when it's shown or inserted
        public string ScrewFile => Member(Head, Screw.Row);
        public string NutFile => Member("nut", NutRow.Row);

        public string Size => Thread.Sys == "metric"
            ? $"{Thread.Name} x {Screw.Len:0.#} mm"
            : $"{Thread.Name} x {Screw.Len / 25.4:0.###}\"";
    }

    public class StandoffPlan
    {
        public BoltPlan A, B;          // the screw through each plate
        public double LenMm, OdMm, TapMm;
        public bool Through;           // tapped all the way through
    }

    public partial class Core
    {
        public readonly Inventor.Application App;
        readonly TransientGeometry _tg;
        readonly JsonObject _cc;
        public readonly JsonObject Settings;
        public Library Lib;
        readonly Dictionary<string, Document> _open = new(StringComparer.OrdinalIgnoreCase);

        static readonly Dictionary<string, (string[] Path, string Name)> Families = new()
        {
            ["screw/metric"] = (new[] { "Fasteners", "Bolts", "Socket Head" }, "Broached Socket Head Cap Screw - Metric"),  // ANSI B18.3.1M, the team's standard
            ["screw/inch"] = (new[] { "Fasteners", "Bolts", "Socket Head" }, "Hexagon Socket Head Cap Screw - Inch"),
            ["button/metric"] = (new[] { "Fasteners", "Bolts", "Round Head" }, "Broached Hexagon Socket Button Head Cap Screw - Metric"),  // ANSI B18.3.4M
            ["button/inch"] = (new[] { "Fasteners", "Bolts", "Round Head" }, "Hexagon Socket Button Head Cap Screw - Inch"),
            ["nut/metric"] = (new[] { "Fasteners", "Nuts", "Hex" }, "Prevailing Torque Type Hex Nut - Steel Metric"),  // like the inch IFI nut
            ["nut/inch"] = (new[] { "Fasteners", "Nuts", "Hex" }, "Prevailing Torque Type Hex Nut - Inch (IFI)"),
        };

        public static readonly Dictionary<string, string> Generators = new()
        {
            ["Spur gears"] = "FDGearSpurButton", ["Belts"] = "FDSBeltsButton", ["Chains"] = "FDRChainsButton",
            ["Bolted conn."] = "FDBoltConButton", ["Shaft"] = "FDShaftButton", ["Bearing"] = "FDBearingButton",
        };

        public Core(Inventor.Application app)
        {
            App = app;
            _tg = app.TransientGeometry;
            _cc = Store.ReadObject("content_center.json");
            Settings = Store.ReadObject("settings.json");
        }

        void SaveCc() => Store.Write("content_center.json", _cc.ToJsonString());
        public void SaveSettings() => Store.Write("settings.json", Settings.ToJsonString());

        public string Setting(string key, string def) =>
            Settings[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;

        public bool Flag(string key, bool def) =>
            Settings[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;

        // The saved library folder, else <project folder>\CADLibrary.
        public string LibraryRoot()
        {
            string saved = Setting("library", "");
            if (saved != "" && System.IO.Directory.Exists(saved)) return saved;
            try
            {
                string proj = IOPath.GetDirectoryName(App.DesignProjectManager.ActiveDesignProject.FullFileName);
                string guess = IOPath.Combine(proj, "CADLibrary");
                if (System.IO.Directory.Exists(guess)) return guess;
            }
            catch (System.Exception) { }
            return "";
        }

        // --- vectors (cm, plain arrays) ---------------------------------------------------------
        static double[] P(Point p) => new[] { p.X, p.Y, p.Z };
        static double[] U(UnitVector u) => new[] { u.X, u.Y, u.Z };
        public static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        public static double[] Add(double[] a, double[] b) => new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
        public static double[] Mul(double[] a, double k) => new[] { a[0] * k, a[1] * k, a[2] * k };
        public static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        public static double Len(double[] a) => Math.Sqrt(Dot(a, a));
        static double[] Unit(double[] a) => Mul(a, 1 / Len(a));
        internal static double[] Cross(double[] a, double[] b) =>
            new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
        static double[] Perp(double[] v) => Unit(Cross(v, Math.Abs(v[0]) < 0.9 ? new[] { 1.0, 0, 0 } : new[] { 0, 1.0, 0 }));
        Point Pt(double[] a) => _tg.CreatePoint(a[0], a[1], a[2]);
        Vector Vec(double[] a) => _tg.CreateVector(a[0], a[1], a[2]);

        public static bool TryCircle(object o, out double[] c, out double[] n, out double r)
        {
            c = n = null;
            r = 0;
            if (o is not Edge e) return false;
            try
            {
                switch (e.GeometryType)
                {
                    case CurveTypeEnum.kCircleCurve:
                        var g = (Circle)e.Geometry;
                        c = P(g.Center); n = Unit(U(g.Normal)); r = g.Radius;
                        return true;
                    case CurveTypeEnum.kCircularArcCurve:
                        var a = (Arc3d)e.Geometry;
                        c = P(a.Center); n = Unit(U(a.Normal)); r = a.Radius;
                        return true;
                }
            }
            catch (System.Exception) { }
            return false;
        }

        // --- document helpers -------------------------------------------------------------------
        public (AssemblyDocument Doc, AssemblyComponentDefinition Def) ActiveAssembly()
        {
            if (ActiveAssemblyOrNull() is AssemblyDocument doc) return (doc, doc.ComponentDefinition);
            throw new ShaperException("Open (or edit in place) an assembly first.");
        }

        public AssemblyDocument ActiveAssemblyOrNull()
        {
            try { return (App.ActiveEditDocument ?? App.ActiveDocument) as AssemblyDocument; }
            catch (System.Exception) { return null; }
        }

        // One undo step; screen updates paused so Inventor redraws once at the end.
        void Tx(object doc, string name, Action body)
        {
            var t = App.TransactionManager.StartTransaction((_Document)doc, name);
            bool screen = App.ScreenUpdating;
            App.ScreenUpdating = false;
            try { body(); t.End(); }
            catch { t.Abort(); throw; }
            finally
            {
                App.ScreenUpdating = screen;
                try { App.ActiveView?.Update(); } catch (System.Exception) { }
            }
        }

        public Edge PickEdge(string prompt)
        {
            try { return App.CommandManager.Pick(SelectionFilterEnum.kPartEdgeCircularFilter, prompt) as Edge; }
            catch (System.Exception) { return null; }
        }

        // Hole rims among what's selected (edges, hole faces), for the ribbon buttons.
        public List<Edge> SelectedHoles()
        {
            var outp = new List<Edge>();
            if (ActiveAssemblyOrNull() is AssemblyDocument doc)
                foreach (object o in doc.SelectSet)
                    if (ResolveHole(o, null, outp.Count > 0 ? EdgeCenter(outp[0]) : null) is Edge e) outp.Add(e);
            return outp;
        }

        // The part to pocket: the active part, or the part picked (or a face of it) in an assembly.
        // The open part, or the plates selected in the assembly (two different ones share their ribs).
        public List<string> PocketParts()
        {
            var docs = new List<Document>();
            if (App.ActiveDocument is AssemblyDocument asm)
            {
                foreach (object o in asm.SelectSet)
                {
                    var occ = o switch
                    {
                        ComponentOccurrence c => c,
                        FaceProxy f => f.ContainingOccurrence,
                        EdgeProxy e => e.ContainingOccurrence,
                        _ => null,
                    };
                    if (occ?.Definition is PartComponentDefinition pd) docs.Add((Document)pd.Document);
                }
                if (docs.Count == 0) throw new ShaperException("Select the plate in the assembly first.");
            }
            else if (App.ActiveDocument is PartDocument p) docs.Add((Document)p);
            else throw new ShaperException("Open a part, or select one in an assembly.");
            if (docs.Any(d => string.IsNullOrEmpty(d.FullFileName))) throw new ShaperException("Save the part first.");
            return docs.Select(d => d.FullFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        }

        public static double[] EdgeCenter(Edge e) => TryCircle(e, out var c, out _, out _) ? c : null;

        public static double[] ToArray(Point p) => p == null ? null : P(p);

        // What was clicked, as a hole rim: a circular edge as is; a hole's face -> its rim
        // nearest the click (or, for the second hole of a stack, the rim farthest from the
        // first one); anything else (a whole part, with component-priority selection) -> the
        // hole rim or hole face at the click point.
        public Edge ResolveHole(object entity, double[] click, double[] farFrom)
        {
            try
            {
                if (TryCircle(entity, out _, out _, out _)) return (Edge)entity;
                if (entity is Face f && f.SurfaceType == SurfaceTypeEnum.kCylinderSurface) return Rim(f, click, farFrom);
                if (click == null || ActiveAssemblyOrNull() is not AssemblyDocument doc) return null;
                var asm = doc.ComponentDefinition;
                var pt = Pt(click);
                var types = new[] { SelectionFilterEnum.kPartEdgeCircularFilter };
                Edge best = null;
                double bestD = 0.25;  // cm: clicks within 2.5 mm of a rim count
                foreach (object o in asm.FindUsingPoint(pt, ref types, 0.25, true))
                {
                    if (!TryCircle(o, out var c, out var n, out var r) || r > 3) continue;
                    var off = Sub(click, c);
                    double axial = Dot(off, n);
                    double d = Math.Abs(Len(Sub(off, Mul(n, axial))) - r) + Math.Abs(axial);
                    if (d < bestD) { bestD = d; best = (Edge)o; }
                }
                if (best != null) return farFrom != null ? Rim(CylinderFace(best, Radius(best)), click, farFrom) ?? best : best;
                types = new[] { SelectionFilterEnum.kPartFaceCylindricalFilter };
                foreach (object o in asm.FindUsingPoint(pt, ref types, 0.02, true))
                    if (o is Face face && ((Cylinder)face.Geometry).Radius < 3 && Rim(face, click, farFrom) is Edge rim) return rim;
            }
            catch (System.Exception e) { Log.Write("resolve: " + e.Message); }
            return null;
        }

        static double Radius(Edge e) => TryCircle(e, out _, out _, out var r) ? r : 0;

        static Edge Rim(Face face, double[] click, double[] farFrom)
        {
            if (face == null) return null;
            double r = ((Cylinder)face.Geometry).Radius;
            Edge best = null;
            double bestScore = double.MaxValue;
            if (farFrom == null && CounterboreRim(face, r) is Edge floor) return floor;  // the head goes in the counterbore
            foreach (Edge e in face.Edges)
            {
                if (!TryCircle(e, out var c, out _, out var er) || Math.Abs(er - r) > 1e-4) continue;
                double score = farFrom != null ? -Len(Sub(c, farFrom)) : click != null ? Len(Sub(c, click)) : 0;
                if (score < bestScore) { bestScore = score; best = e; }
            }
            return best;
        }

        // The rim of a hole that opens onto a counterbore floor: a flat ring whose outer circle
        // is coaxial, wider, and continues into another cylinder (the counterbore wall).
        public static Edge CounterboreRimOf(Face hole) => CounterboreRim(hole, ((Cylinder)hole.Geometry).Radius);

        static Edge CounterboreRim(Face hole, double r)
        {
            foreach (Edge e in hole.Edges)
            {
                if (!TryCircle(e, out var c, out var n, out var er) || Math.Abs(er - r) > 1e-4) continue;
                foreach (Face floor in e.Faces)
                {
                    if (floor.SurfaceType != SurfaceTypeEnum.kPlaneSurface) continue;
                    foreach (Edge o in floor.Edges)
                    {
                        if (!TryCircle(o, out var c2, out _, out var r2) || r2 < r * 1.2 || Len(Sub(c2, c)) > 1e-3) continue;
                        foreach (Face wall in o.Faces)
                            if (wall.SurfaceType == SurfaceTypeEnum.kCylinderSurface && Math.Abs(((Cylinder)wall.Geometry).Radius - r2) < 1e-4)
                                return e;
                    }
                }
            }
            return null;
        }

        public static Face CylinderFace(Edge e, double r)
        {
            foreach (Face f in e.Faces)
                if (f.SurfaceType == SurfaceTypeEnum.kCylinderSurface && Math.Abs(((Cylinder)f.Geometry).Radius - r) < 1e-4)
                    return f;
            return null;
        }

        public HoleInfo Hole(Edge edge)
        {
            if (!TryCircle(edge, out var c, out var n, out var r))
                throw new ShaperException("Pick the circular edge where the hole meets the face.");
            foreach (Face face in edge.Faces)
            {
                if (face.SurfaceType != SurfaceTypeEnum.kCylinderSurface) continue;
                if (Math.Abs(((Cylinder)face.Geometry).Radius - r) > 1e-4) continue;
                double bestDist = 0;
                Edge bestEdge = null;
                double[] bestC = null;
                foreach (Edge e2 in face.Edges)
                {
                    if (!TryCircle(e2, out var c2, out _, out var r2)) continue;
                    double dist = Dot(Sub(c2, c), n);
                    if (Math.Abs(r2 - r) < 1e-4 && Math.Abs(dist) > 1e-4 && Math.Abs(dist) > Math.Abs(bestDist))
                    {
                        bestDist = dist; bestEdge = e2; bestC = c2;
                    }
                }
                if (bestEdge != null)
                    return new HoleInfo
                    {
                        Center = c, Normal = n, Radius = r, Dir = bestDist > 0 ? n : Mul(n, -1),
                        Depth = Math.Abs(bestDist), FarEdge = bestEdge, FarCenter = bestC, Face = face,
                    };
            }
            throw new ShaperException("That edge isn't the rim of a round hole.");
        }

        // --- Content Center -----------------------------------------------------------------------
        // Cache keys name the family, so changing a family never reuses another family's rows or files.
        static string Key(string kind, string sys) => $"{kind}/{sys}/{Families[$"{kind}/{sys}"].Name}";

        ContentFamily Family(string kind, string sys)
        {
            string key = Key(kind, sys);
            var ids = Store.Obj(_cc, "ids");
            if (ids[key] is JsonValue idv && idv.TryGetValue<string>(out var id))
            {
                try { if (App.ContentCenter.GetContentObject($"v3#{id}#") is ContentFamily cached) return cached; }
                catch (System.Exception) { }
            }
            var (path, name) = Families[$"{kind}/{sys}"];
            ContentTreeViewNode node = App.ContentCenter.TreeViewTopNode;
            foreach (var step in path)
            {
                node = node.ChildNodes.Cast<ContentTreeViewNode>().FirstOrDefault(c => c.DisplayName == step)
                    ?? throw new ShaperException($"Content Center has no '{string.Join("/", path)}'. Is the library in your project?");
            }
            var fam = node.Families.Cast<ContentFamily>().FirstOrDefault(f => f.DisplayName == name)
                ?? throw new ShaperException($"Content Center family '{name}' isn't in your libraries.");
            ids[key] = fam.InternalName;
            SaveCc();
            return fam;
        }

        public List<CcRow> Rows(string kind, ThreadSpec t)
        {
            string key = $"{Key(kind, t.Sys)}/{t.Name}";
            var rows = Store.Obj(_cc, "rows");
            // nylock: the nylon-insert rows ("Nylon Insert", "Top Insert Type") over all-metal ones
            static bool Nylon(CcRow r) => r.Size.ToLowerInvariant() is var z && (z.Contains("nylon") || z.Contains("insert"));
            static List<CcRow> Pick(string kind, List<CcRow> all) => kind == "nut" && all.Any(Nylon) ? all.Where(Nylon).ToList() : all;
            if (rows[key] is JsonArray cached)
                return Pick(kind, cached.Select(r => new CcRow((int)r[0], (double?)r[1], (double?)r[2], (string)r[3])).ToList());

            var fam = Family(kind, t.Sys);
            var col = new Dictionary<string, int>();
            int ci = 1;
            foreach (ContentTableColumn c in fam.TableColumns) col[c.InternalName] = ci++;
            double scale = t.Sys == "metric" ? 1.0 : 25.4;
            var inv = CultureInfo.InvariantCulture;
            var outp = new List<CcRow>();
            int ri = 0;
            foreach (ContentTableRow row in fam.TableRows)
            {
                ri++;
                string Cell(string n) => col.TryGetValue(n, out var i) ? row[i].Value : null;
                if (!double.TryParse(Cell("THREADDIA"), NumberStyles.Float, inv, out var dia) ||
                    !double.TryParse(Cell("PTC"), NumberStyles.Float, inv, out var pitch)) continue;
                if (Math.Abs(dia * scale - t.Nominal) > 0.05 || Math.Abs(pitch * scale - t.Pitch) > 0.01) continue;
                double? len = double.TryParse(Cell("NLG"), NumberStyles.Float, inv, out var l) ? l * scale : null;
                double? h = kind == "nut" && double.TryParse(Cell("KOH"), NumberStyles.Float, inv, out var k) ? k * scale : null;
                outp.Add(new CcRow(ri, len, h, Cell("SIZE") ?? ""));
            }
            rows[key] = new JsonArray(outp.Select(r => (JsonNode)new JsonArray(r.Row, r.Len, r.Height, r.Size)).ToArray());   // all rows; Pick chooses
            SaveCc();
            return Pick(kind, outp);
        }

        // Generates the part on first use; later calls return the same file.
        public string MemberFile(string kind, string sys, int row)
        {
            string key = $"{Key(kind, sys)}/{row}";
            var files = Store.Obj(_cc, "files");
            if (files[key] is JsonValue v && v.TryGetValue<string>(out var known) && IOFile.Exists(known)) return known;
            string path = Family(kind, sys).CreateMember(row, out _, out string msg);
            if (string.IsNullOrEmpty(path)) throw new ShaperException($"Content Center couldn't create that part: {msg}");
            files[key] = path;
            SaveCc();
            return path;
        }

        // --- part files, seats, matrices ----------------------------------------------------------
        // Parts stay open (invisibly) once used, so previews and inserts don't wait on loading.
        public PartDocument OpenPart(string path) => (PartDocument)OpenDoc(path);

        public Document OpenDoc(string path)
        {
            if (_open.TryGetValue(path, out var d))
            {
                try { _ = d.FullFileName; return d; } catch (System.Exception) { _open.Remove(path); }
            }
            foreach (Document doc in App.Documents)
                if (string.Equals(doc.FullFileName, path, StringComparison.OrdinalIgnoreCase))
                    return _open[path] = doc;
            bool silent = App.SilentOperation;
            App.SilentOperation = true;   // a library part with a broken reference would otherwise stop Shaper behind a modal message
            try { return _open[path] = App.Documents.Open(path, false); }
            finally { App.SilentOperation = silent; }
        }

        // A part's or assembly's bounding box (library pulleys can be assemblies: pulley + set screws).
        public Box RangeOf(string path) => OpenDoc(path) is AssemblyDocument a ? a.ComponentDefinition.RangeBox : ((PartDocument)OpenDoc(path)).ComponentDefinition.RangeBox;

        // Every solid in a part or assembly file, in that file's coordinates (for previews).
        public IEnumerable<SurfaceBody> BodiesOf(string path)
        {
            if (OpenDoc(path) is PartDocument p)
            {
                foreach (SurfaceBody b in p.ComponentDefinition.SurfaceBodies) yield return b;
                yield break;
            }
            foreach (ComponentOccurrence o in ((AssemblyDocument)OpenDoc(path)).ComponentDefinition.Occurrences.AllLeafOccurrences)
                if (!o.Suppressed && o.Visible)
                    foreach (SurfaceBody b in o.SurfaceBodies) yield return b;   // proxies: already in assembly space
        }

        // Shoulder = the seat's face sits against the hole's face (head, flange, nut); otherwise
        // it is a plain rim that ends up flush with it.
        static (int, int, int, Edge, bool)? FindSeat(SurfaceBodies bodies, double radius, bool larger, double tol)
        {
            if (!larger && NutFace(bodies, radius, tol) is { } nut) return nut;
            (int, int, int, Edge, bool)? fallback = null, loose = null;
            int bi = 0;
            foreach (SurfaceBody body in bodies)
            {
                bi++;
                int fi = 0;
                foreach (Face face in body.Faces)
                {
                    fi++;
                    if (face.SurfaceType != SurfaceTypeEnum.kCylinderSurface) continue;
                    if (Math.Abs(((Cylinder)face.Geometry).Radius - radius) > tol) continue;
                    if (larger && Shoulder(body, face, tol) is (int sf, int sk, Edge se)) return (bi, sf, sk, se, true);
                    int ki = 0;
                    foreach (Edge e in face.Edges)
                    {
                        ki++;
                        if (!TryCircle(e, out _, out _, out var r)) continue;
                        loose ??= (bi, fi, ki, e, false);  // chamfered/filleted rim: no flat neighbour
                        foreach (Face nb in e.Faces)
                        {
                            if (nb.SurfaceType != SurfaceTypeEnum.kPlaneSurface) continue;
                            fallback ??= (bi, fi, ki, e, false);
                            if (!larger) return (bi, fi, ki, e, true);
                            foreach (Edge e2 in nb.Edges)
                                if (TryCircle(e2, out _, out _, out var r2) && r2 > r * 1.2) return (bi, fi, ki, e, true);
                        }
                    }
                }
            }
            return fallback ?? loose;
        }

        // A nut's bearing face: its biggest flat face square to the thread, seated on that face's
        // innermost circle (the rim of the entry chamfer), so the face lands flush on the plate. The
        // other face can be a nylon insert's dome, and the thread's own rim sits up inside the chamfer.
        static (int, int, int, Edge, bool)? NutFace(SurfaceBodies bodies, double radius, double tol)
        {
            int bi = 0;
            foreach (SurfaceBody body in bodies)
            {
                bi++;
                var thread = body.Faces.Cast<Face>().FirstOrDefault(f => f.SurfaceType == SurfaceTypeEnum.kCylinderSurface
                                                                     && Math.Abs(((Cylinder)f.Geometry).Radius - radius) <= tol);
                if (thread == null) continue;
                var cyl = (Cylinder)thread.Geometry;
                double[] axis = U(cyl.AxisVector), basePt = P(cyl.BasePoint);
                (int Fi, int Ki, Edge E, double Area)? best = null;
                int fi = 0;
                foreach (Face f in body.Faces)
                {
                    fi++;
                    if (f.SurfaceType != SurfaceTypeEnum.kPlaneSurface || Math.Abs(Dot(U(((Plane)f.Geometry).Normal), axis)) < 0.999) continue;
                    double area = f.Evaluator.Area;
                    if (best != null && area <= best.Value.Area) continue;
                    int ki = 0, kBest = 0;
                    Edge inner = null;
                    double rIn = double.MaxValue;
                    foreach (Edge e in f.Edges)
                    {
                        ki++;
                        if (!TryCircle(e, out var c, out _, out var r) || LineDist(basePt, axis, c) > 0.005 || r >= rIn) continue;
                        (inner, rIn, kBest) = (e, r, ki);
                    }
                    if (inner != null) best = (fi, kBest, inner, area);
                }
                if (best is { } b) return (bi, b.Fi, b.Ki, b.E, false);
            }
            return null;
        }

        // The flat face a head or flange sits on: perpendicular to the cylinder, just past one of
        // its rims (a relief groove or chamfer may sit between, up to 1.5 mm), coaxial, and wider
        // than the cylinder. goBILDA flanged bearings are only 1 mm wider with a 0.3 mm groove.
        // Seats on that face's innermost circle, which lies in the shoulder plane.
        static (int, int, Edge)? Shoulder(SurfaceBody body, Face cyl, double tol)
        {
            double r = ((Cylinder)cyl.Geometry).Radius;
            var rims = new List<(double[] C, double[] N)>();
            foreach (Edge e in cyl.Edges)
                if (TryCircle(e, out var c, out var n, out _)) rims.Add((c, n));
            if (rims.Count < 2) return null;
            (int, int, Edge)? best = null;
            double bestD = double.MaxValue;
            for (int i = 0; i < rims.Count; i++)
            {
                var (c, n) = rims[i];
                var other = rims[(i + 1) % rims.Count].C;
                var u = Dot(Sub(c, other), n) >= 0 ? n : Mul(n, -1);  // away from the cylinder
                int fi = 0;
                foreach (Face f in body.Faces)
                {
                    fi++;
                    if (f.SurfaceType != SurfaceTypeEnum.kPlaneSurface) continue;
                    double rMin = double.MaxValue, rMax = 0, d = double.NaN;
                    int ki = 0, kMin = 0;
                    Edge eMin = null;
                    bool ok = true;
                    foreach (Edge e in f.Edges)
                    {
                        ki++;
                        if (!TryCircle(e, out var c2, out var n2, out var r2)) continue;
                        if (Math.Abs(Math.Abs(Dot(n, n2)) - 1) > 1e-3 || Len(Cross(n, Sub(c2, c))) > 1e-3) { ok = false; break; }
                        d = Dot(Sub(c2, c), u);
                        if (r2 < rMin) { rMin = r2; kMin = ki; eMin = e; }
                        rMax = Math.Max(rMax, r2);
                    }
                    if (!ok || eMin == null || d < -1e-4 || d > 0.15) continue;
                    if (rMax < r + 0.03 || rMin > r + 0.05) continue;  // must stick out, and start at the cylinder
                    if (d < bestD) { bestD = d; best = (fi, kMin, eMin); }
                }
            }
            return best;
        }

        // The rim of radius `radius` (cm, +-tol) where a cylinder meets a wider flat shoulder
        // (screw head underside, bearing flange); larger=false takes any planar rim (nut face).
        public Seat GetSeat(string path, double radius, bool larger, double? tol = null)
        {
            double t = tol ?? Math.Max(0.002, radius * 0.08);  // screw shanks are modeled loosely
            string key = string.Format(CultureInfo.InvariantCulture, "cs5|{0}|{1}|{2}|{3:F4}|{4:F4}",
                path, IOFile.GetLastWriteTimeUtc(path).Ticks, larger, radius, t);
            var seats = Store.Obj(_cc, "seats");
            if (seats[key] is JsonArray s)
                return new Seat((int)s[0], (int)s[1], (int)s[2], (int)s[3],
                    new[] { (double)s[4], (double)s[5], (double)s[6] }, new[] { (double)s[7], (double)s[8], (double)s[9] }, (int)s[10] == 1);
            var def = OpenPart(path).ComponentDefinition;
            var found = FindSeat(def.SurfaceBodies, radius, larger, t);
            if (found == null) return null;
            var (bi, fi, ki, e, shoulder) = found.Value;
            TryCircle(e, out var c, out var n, out _);
            var box = def.RangeBox;
            var mid = Mul(new[] { box.MinPoint.X + box.MaxPoint.X, box.MinPoint.Y + box.MaxPoint.Y, box.MinPoint.Z + box.MaxPoint.Z }, 0.5);
            int side = Dot(Sub(mid, c), n) > 0 ? 1 : -1;
            seats[key] = new JsonArray(bi, fi, ki, side, c[0], c[1], c[2], n[0], n[1], n[2], shoulder ? 1 : 0);
            SaveCc();
            return new Seat(bi, fi, ki, side, c, n, shoulder);
        }

        Matrix Align(double[] fromOrigin, double[] fromZ, double[] toOrigin, double[] toZ)
        {
            double[] fx = Perp(fromZ), tx = Perp(toZ);
            var m = _tg.CreateMatrix();
            m.SetToAlignCoordinateSystems(Pt(fromOrigin), Vec(fx), Vec(Cross(fromZ, fx)), Vec(fromZ),
                                          Pt(toOrigin), Vec(tx), Vec(Cross(toZ, tx)), Vec(toZ));
            return m;
        }

        // Seat on `at`, body pointing along d.
        public Matrix SeatMatrix(Seat s, double[] at, double[] d) => Align(s.C, Mul(s.N, s.Side), at, d);

        // The top-level occurrence an edge or face belongs to (what the solver would move).
        static ComponentOccurrence TopOf(object entity)
        {
            ComponentOccurrence occ = entity switch
            {
                EdgeProxy e => e.ContainingOccurrence,
                FaceProxy f => f.ContainingOccurrence,
                _ => null,
            };
            while (occ?.ParentOccurrence != null) occ = occ.ParentOccurrence;
            return occ;
        }

        // Hold the parts that already exist still while new constraints solve, so only the new
        // part moves; then one update, and their grounding goes back to how it was.
        static void Anchored(AssemblyDocument doc, IEnumerable<object> existing, Action addConstraints)
        {
            var held = new List<ComponentOccurrence>();
            foreach (var top in existing.Select(TopOf).Where(o => o != null).Distinct())
                if (!top.Grounded) { top.Grounded = true; held.Add(top); }
            try
            {
                addConstraints();
                doc.Update2(true);
            }
            finally
            {
                foreach (var o in held) o.Grounded = false;
            }
        }

        // Add the part already seated and insert-constrain its seat (first, so it's the one that
        // moves) to the hole rim. A shoulder against the face (head, flange, nut) is "opposed",
        // a flush rim "aligned".
        ComponentOccurrence AddSeated(AssemblyComponentDefinition asm, string path, Seat s, double[] at, double[] d, Edge holeEdge)
        {
            var occ = asm.Occurrences.Add(path, SeatMatrix(s, at, d));
            Edge seat = occ.SurfaceBodies[s.Body].Faces[s.Face].Edges[s.Edge];
            var c = asm.Constraints.AddInsertConstraint2(seat, holeEdge, s.Shoulder, 0.0);
            // the part's body must stay on the +d side of the seat (a nut outside the plate, not in it);
            // which "opposed" does that depends on how the edges run, so check and flip if needed
            ((AssemblyDocument)asm.Document).Update();
            var box = occ.RangeBox;
            var mid = Mul(Add(P(box.MinPoint), P(box.MaxPoint)), 0.5);
            if (Dot(Sub(mid, at), d) < 0)
            {
                c.Delete();
                occ.Transformation = SeatMatrix(s, at, d);
                asm.Constraints.AddInsertConstraint2(seat, holeEdge, !s.Shoulder, 0.0);
            }
            return occ;
        }

        // --- bolts ----------------------------------------------------------------------------------
        // e2 null = through the plate of e1. sys is a preference: the other system is used if
        // only it fits the hole. length null = shortest stock length that works.
        // The Hole feature that made this hole edge (directly or through a pattern/mirror):
        // its thread designation if tapped, else its clearance fastener size. Null for plain holes.
        (string Spec, bool Tapped, double? ThreadMm)? HoleSpec(Edge e)
        {
            try
            {
                Edge n = e is EdgeProxy px ? (Edge)px.NativeObject : e;
                foreach (Face f in n.Faces)
                {
                    if (f.SurfaceType != SurfaceTypeEnum.kCylinderSurface) continue;
                    object feat = f.CreatedByFeature;
                    ObjectCollection parents = feat switch
                    {
                        RectangularPatternFeature r => r.ParentFeatures,
                        CircularPatternFeature c => c.ParentFeatures,
                        MirrorFeature m => m.ParentFeatures,
                        _ => null,
                    };
                    if (parents != null)
                        foreach (object o in parents) if (o is HoleFeature) { feat = o; break; }
                    if (feat is not HoleFeature h) continue;
                    if (h.Tapped && h.TapInfo is HoleTapInfo ti)
                        return (ti.ThreadDesignation, true, ti.FullTapDepth ? null : Convert.ToDouble(((Parameter)ti.ThreadDepth).Value) * 10);
                    try { if (h.ClearanceInfo is HoleClearanceInfo ci && !string.IsNullOrEmpty(ci.FastenerSize)) return (ci.FastenerSize, false, null); }
                    catch (System.Exception) { }  // not a clearance hole
                    return null;
                }
            }
            catch (System.Exception e2) { Log.Write("hole spec: " + e2.Message); }
            return null;
        }

        // Is this hole in a part from the vendor library (a COTS part) rather than one of ours?
        // The fastener system for a hole: the season folder (Frc... = inch, Ftc... = metric), else a
        // hole drilled to a standard clearance of one system, else the saved setting.
        static readonly Regex Season = new(@"\\(frc|ftc)[^\\]*\\", RegexOptions.IgnoreCase);
        public string BoltSystem(Edge e)
        {
            try
            {
                if (TopOf(e) is ComponentOccurrence o && Season.Match(((Document)o.Definition.Document).FullFileName) is { Success: true } m)
                    return m.Groups[1].Value.ToLowerInvariant() == "frc" ? "inch" : "metric";
                if (Fasteners.SystemOfHole(Hole(e).Radius * 20) is string sys) return sys;
            }
            catch (System.Exception) { }
            return Setting("system", "metric");
        }

        bool InLibrary(Edge e)
        {
            if (Lib == null || e is not EdgeProxy px) return false;
            try
            {
                string f = ((Document)px.ContainingOccurrence.Definition.Document).FullFileName;
                return f.StartsWith(Lib.Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch (System.Exception) { return false; }
        }

        // Of a hole's two rims, the one on its far side seen from a point: the outside of a stack.
        Edge Outer(Edge e, double[] from)
        {
            try { var h = Hole(e); return Dot(h.Dir, Sub(from, h.Center)) < -1e-4 ? h.FarEdge : e; }
            catch (ShaperException) { return e; }
        }

        // Does this rim open to the air (or a chamfer)? A blind hole's bottom is a face with no other edge.
        static bool Open(Edge rim) =>
            rim.Faces.Cast<Face>().Where(f => f.SurfaceType != SurfaceTypeEnum.kCylinderSurface).All(f => f.Edges.Count > 1);

        public BoltPlan PlanBolt(Edge e1, Edge e2, string sys, string head, bool useNut, double? length, string thread = null)
        {
            if (e2 != null && TryCircle(e1, out var at1, out _, out _) && TryCircle(e2, out var at2, out _, out _))
                (e1, e2) = (Outer(e1, at2), Outer(e2, at1));   // an inside rim was picked: the screw still goes through the whole plate
            var p = new BoltPlan { E1 = e1, E2 = e2, H1 = Hole(e1), Two = e2 != null, Head = head };
            HoleInfo h2 = null;
            if (p.Two) try { h2 = Hole(e2); } catch (ShaperException) { }
            if (!p.Two)
            {
                p.E2 = p.H1.FarEdge; p.Grip = p.H1.Depth; p.C2 = p.H1.FarCenter; p.N2 = p.H1.Normal;
            }
            else
            {
                TryCircle(e2, out p.C2, out p.N2, out _);
                var off = Sub(p.C2, p.H1.Center);
                p.Grip = Dot(off, p.H1.Dir);
                if (p.Grip <= 0) throw new ShaperException("Pick the holes' edges on the two outer faces of the stack.");
                double radial = Len(Sub(off, Mul(p.H1.Dir, p.Grip)));
                if (radial > 0.02) throw new ShaperException($"Those holes aren't lined up ({radial * 10:0.00} mm off axis).");
                if (h2 != null) p.GapMm = p.Grip * 10 - p.H1.Depth * 10 - h2.Depth * 10;
                if (p.GapMm < 0.3) p.GapMm = null;
            }
            // past any screw's length (Content Center's longest are about 6"): say so before searching
            // every thread's lengths, which took seconds a stack across the intake
            if (p.Grip * 10 > 160) throw new ShaperException($"{p.Grip * 10:0} mm through: longer than any screw. Use threaded rod or a standoff.");
            double holeMm = p.H1.Radius * 20;
            var fits = Fasteners.Fits(holeMm, sys);
            if (fits.Count == 0) throw new ShaperException($"No screw fits a {holeMm:0.00} mm hole.");
            // The part's Hole feature knows what it was made for: a tapped thread on either hole
            // wins (screw into it, no nut), else the clearance hole's fastener size narrows the list.
            var (spec1, spec2) = (HoleSpec(e1), p.Two ? HoleSpec(p.E2) : null);
            var specs = new[] { spec1, spec2 }.Where(x => x != null).Select(x => x.Value).ToList();
            // the screw goes in from the clearance side, whichever was picked first
            if (h2 != null && spec2?.Tapped != true && (spec1?.Tapped == true || spec1 == null && Fasteners.TapFor(holeMm, h2.Radius * 20, sys) != null))
                return PlanBolt(e2, e1, sys, head, useNut, length, thread);
            var tapSpec = specs.FirstOrDefault(x => x.Tapped).Spec;
            if (tapSpec != null && Fasteners.Metric.Concat(Fasteners.Inch).FirstOrDefault(t => Fasteners.Names(tapSpec, t)) is ThreadSpec tt)
            {
                fits.RemoveAll(f => f.Thread == tt);
                fits.Insert(0, (tt, true));
            }
            else if (h2 != null && spec2 == null && Fasteners.TapFor(h2.Radius * 20, holeMm, sys) is ThreadSpec guess)
            {
                fits.RemoveAll(f => f.Thread == guess);
                fits.Insert(0, (guess, true));
                fits.AddRange(Fasteners.Fits(h2.Radius * 20, sys).Where(f => !f.Tapped && fits.All(x => x.Thread != f.Thread)).ToList());   // not tapped after all: what goes through both
            }
            else if (specs.FirstOrDefault(x => !x.Tapped).Spec is string size && fits.Any(f => !f.Tapped && Fasteners.Names(size, f.Thread)))
            {
                var sized = fits.Where(f => !f.Tapped && Fasteners.Names(size, f.Thread)).ToList();
                fits = sized.Concat(fits.Except(sized)).ToList();
            }
            p.Threads = fits.Select(f => f.Thread.Name).ToList();
            int pick = thread != null ? p.Threads.IndexOf(thread) : -1;
            // A clearance hole in a vendor part (COTS) gets the fine pitch: #10-32 rather than #10-24.
            if (pick < 0 && !fits[0].Tapped && fits.Count > 1 && !fits[1].Tapped && fits[1].Thread.Nominal == fits[0].Thread.Nominal && InLibrary(e1))
                pick = 1;
            (p.Thread, p.Tapped) = fits[Math.Max(pick, 0)];
            p.Nut = useNut && !p.Tapped;
            if (p.Nut)
            {
                var nuts = Rows("nut", p.Thread);
                if (nuts.Count == 0) throw new ShaperException($"No {p.Thread.Name} nut in Content Center.");
                p.NutRow = nuts[0];
            }
            double hold = 0, max = double.MaxValue;   // mm: thread in the tapped part, and the longest screw that doesn't hit its bottom
            if (p.Tapped && h2 != null)
            {
                p.Grip -= h2.Depth;   // from the head to where the thread starts
                hold = Math.Min(h2.Depth * 10, spec2?.ThreadMm ?? double.MaxValue);
                if (!Open(e2)) max = p.Grip * 10 + hold - p.Thread.Pitch;   // blind: stop a turn short
                else if (spec2?.ThreadMm != null) max = p.Grip * 10 + hold;
            }
            p.NeedMm = hold > 0 ? p.Grip * 10 + Math.Min(p.Thread.Nominal, hold) : Fasteners.RequiredLength(p.Grip * 10, p.Thread, p.NutRow?.Height);
            List<CcRow> Stock(string kind) => Rows(kind, p.Thread).Where(r => r.Len <= max + 1e-6).OrderBy(r => r.Len).ToList();
            p.Screws = Stock(head);
            // button heads stop short (metric: 60 mm): a longer stack gets a socket head instead
            if (length == null && head == "button" && Fasteners.PickLength(p.Screws.Select(r => r.Len.Value), p.NeedMm) == null)
            {
                var socket = Stock("screw");
                if (Fasteners.PickLength(socket.Select(r => r.Len.Value), p.NeedMm) != null) { p.Screws = socket; p.Head = head = "screw"; p.HeadSwapped = true; }
            }
            // stock lengths either side of a full diameter in a blind hole: the longest that fits, down to three turns
            if (hold > 0 && p.Screws.Count > 0 && p.Screws[^1].Len < p.NeedMm - 1e-6 && p.Screws[^1].Len >= p.Grip * 10 + 3 * p.Thread.Pitch) length ??= p.Screws[^1].Len;
            double len = length ?? Fasteners.PickLength(p.Screws.Select(r => r.Len.Value), p.NeedMm)
                ?? throw new ShaperException($"No {p.Thread.Name} screw{(max < double.MaxValue ? $" of up to {max:0.#} mm (the tapped hole's end)" : "")} is long enough ({p.NeedMm:0.0} mm needed: {p.Grip * 10:0.##} mm grip, "
                    + (p.Nut ? $"nut {p.NutRow?.Height:0.##} mm" : p.Tapped ? "tapped, no nut" : "no nut") + $"; {head} lengths "
                    + (p.Screws.Count == 0 ? "none" : string.Join("/", p.Screws.Select(r => $"{r.Len:0.#}"))) + ").");
            p.Screw = p.Screws.FirstOrDefault(r => Math.Abs(r.Len.Value - len) < 1e-6) ?? p.Screws.Last();
            p.Member = (kind, row) => MemberFile(kind, p.Thread.Sys, row);
            if (hold > 0) p.ThreadMm = Math.Min(p.Screw.Len.Value - p.Grip * 10, hold);
            return p;
        }

        // Instead of a through bolt, nut and spacer: a standoff tapped at both ends in the gap, and a screw from
        // outside each plate. Null when there's no room for one; throws when the screws don't work out.
        public StandoffPlan PlanStandoff(Edge e1, Edge e2, string sys, string head, string thread = null)
        {
            if (!TryCircle(e1, out var at1, out _, out _) || !TryCircle(e2, out var at2, out _, out _)) return null;
            (e1, e2) = (Outer(e1, at2), Outer(e2, at1));
            HoleInfo h1 = Hole(e1), h2 = Hole(e2);
            double gap = Len(Sub(h2.FarCenter, h1.FarCenter)) * 10;
            if (Dot(Sub(h2.FarCenter, h1.FarCenter), h1.Dir) <= 0) return null;   // the plates touch
            var a = PlanBolt(e1, null, sys, head, false, null, thread);
            if (a.Tapped || !Fasteners.StandoffFits(gap, a.Thread)) return null;
            var b = PlanBolt(e2, null, sys, head, false, null, a.Thread.Name);
            if (b.Thread != a.Thread || b.Tapped) return null;   // the plates' holes are for different screws
            var (deep, through) = Fasteners.StandoffTap(gap, a.Thread);
            foreach (var p in new[] { a, b })
                if (p.Screw.Len > p.Grip * 10 + deep - 1)
                    throw new ShaperException($"No {p.Thread.Name} screw is short enough for a {gap:0.##} mm standoff ({p.NeedMm:0.#} to {p.Grip * 10 + deep - 1:0.#} mm).");
            return new StandoffPlan { A = a, B = b, LenMm = gap, OdMm = SpacerOd(h1.Radius * 20, a.Thread.Sys), TapMm = deep, Through = through };
        }

        public List<(string Path, Matrix M)> PreviewStandoff(StandoffPlan s) =>
            PreviewSpacerAt(s.A.H1.FarEdge, s.A.H1.Dir, StandoffFile(s), 0).Concat(PreviewBolt(s.A)).Concat(PreviewBolt(s.B)).ToList();

        public void CommitStandoff(StandoffPlan s) => OneUndo("Shaper: standoff", () =>
        {
            CommitSpacer(s.A.H1.FarEdge, s.A.H1.Dir, StandoffFile(s));
            CommitBolt(s.A);
            CommitBolt(s.B);
        });

        public List<(string Path, Matrix M)> PreviewBolt(BoltPlan p)
        {
            var items = new List<(string, Matrix)>();
            var s = GetSeat(p.ScrewFile, p.Thread.Nominal / 20, true) ?? throw new ShaperException("Couldn't find the screw's head seat.");
            items.Add((p.ScrewFile, SeatMatrix(s, p.H1.Center, p.H1.Dir)));
            if (p.Nut)
            {
                var n = NutSeat(p);
                items.Add((p.NutFile, SeatMatrix(n, p.C2, p.H1.Dir)));
            }
            return items;
        }

        // A nut's hole is modeled near the thread's minor diameter (M4: about 3.3 mm), so it is
        // matched to the nominal size more loosely than a screw's shank.
        Seat NutSeat(BoltPlan p) =>
            GetSeat(p.NutFile, p.Thread.Nominal / 20, false, Math.Max(0.002, p.Thread.Nominal / 20 * 0.3))
            ?? throw new ShaperException("Couldn't find the nut's face.");

        public string CommitBolt(BoltPlan p)
        {
            var (doc, asm) = ActiveAssembly();
            var s = GetSeat(p.ScrewFile, p.Thread.Nominal / 20, true) ?? throw new ShaperException("Couldn't find the screw's head seat.");
            var n = p.Nut ? NutSeat(p) : null;
            Tx(doc, "Shaper: bolt", () => Anchored(doc, new object[] { p.E1, p.E2 }, () =>
            {
                AddSeated(asm, p.ScrewFile, s, p.H1.Center, p.H1.Dir, p.E1);
                if (p.Nut) AddSeated(asm, p.NutFile, n, p.C2, p.H1.Dir, p.E2);
            }));
            return "";
        }

        // --- bearings -------------------------------------------------------------------------------
        public Dims Measure(string path)
        {
            Document open = null;
            foreach (Document d in App.Documents)
                if (string.Equals(d.FullFileName, path, StringComparison.OrdinalIgnoreCase)) { open = d; break; }
            var doc = open ?? App.Documents.Open(path, false);
            try
            {
                var def = ((PartDocument)doc).ComponentDefinition;
                var cyl = new SortedSet<double>();
                foreach (SurfaceBody b in def.SurfaceBodies)
                    foreach (Face f in b.Faces)
                        if (f.SurfaceType == SurfaceTypeEnum.kCylinderSurface)
                            cyl.Add(Math.Round(((Cylinder)f.Geometry).Radius * 20, 3));
                var box = def.RangeBox;
                var size = new[] { box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y, box.MaxPoint.Z - box.MinPoint.Z }
                    .Select(x => Math.Round(Math.Abs(x) * 10, 2)).OrderBy(x => x).ToList();
                return new Dims { cyl = cyl.ToList(), box = size };
            }
            finally
            {
                if (open == null) doc.Close(true);  // never close a file the user has open
            }
        }

        public void EnsureMeasured(string kind)
        {
            if (Lib == null) return;
            var todo = Lib.OfType(kind).Where(p => !p.Measured && p.path.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var p in todo)
            {
                try { p.dims = Measure(Lib.AbsPath(p)); }
                catch (System.Exception) { p.dims = new Dims { cyl = new(), box = new(), error = true }; }
            }
            if (todo.Count > 0) Lib.Save();
        }

        // Seat = largest cylinder (plain bearing) or second largest (flanged).
        public List<Part> BearingsForHole(double holeMm)
        {
            if (Lib == null) return new List<Part>();
            EnsureMeasured("bearing");
            return Lib.OfType("bearing")
                .Where(p => p.dims?.cyl != null && p.dims.cyl.TakeLast(2).Any(c => Math.Abs(c - holeMm) < 0.1))
                .OrderBy(p => p.name).ToList();
        }

        public List<(string Path, Matrix M)> PreviewBearing(string path, HoleInfo h)
        {
            var s = GetSeat(path, h.Radius, true, 0.01) ?? throw new ShaperException("That bearing has no edge matching the hole.");
            var m = SeatMatrix(s, h.Center, h.Dir);
            NoteBearing(path, m, h);
            return new List<(string, Matrix)> { (path, m) };
        }

        // A bearing's extent along its hole's axis, for the shaft spacers: on a thin plate a flanged
        // bearing stands into the gap, and the spacers start where it ends, not at the plate face.
        void NoteBearing(string path, Matrix m, HoleInfo h)
        {
            var box = RangeOf(path);
            double[] lo = P(box.MinPoint), hi = P(box.MaxPoint);
            double tMin = double.MaxValue, tMax = double.MinValue;
            for (int i = 0; i < 8; i++)
            {
                var p = Pt(new[] { (i & 1) == 0 ? lo[0] : hi[0], (i & 2) == 0 ? lo[1] : hi[1], (i & 4) == 0 ? lo[2] : hi[2] });
                p.TransformBy(m);
                double t = Dot(Sub(P(p), h.Center), h.Dir);
                (tMin, tMax) = (Math.Min(tMin, t), Math.Max(tMax, t));
            }
            OnShaft["bearing|" + PointKey(h.Center)] = (Add(h.Center, Mul(h.Dir, tMin)), h.Dir, tMax - tMin, true);
        }

        public string CommitBearing(string path, Edge holeEdge)
        {
            var (doc, asm) = ActiveAssembly();
            var h = Hole(holeEdge);
            var s = GetSeat(path, h.Radius, true, 0.01) ?? throw new ShaperException("That bearing has no edge matching the hole.");
            NoteBearing(path, SeatMatrix(s, h.Center, h.Dir), h);
            Tx(doc, "Shaper: bearing", () => Anchored(doc, new object[] { holeEdge }, () =>
                AddSeated(asm, path, s, h.Center, h.Dir, holeEdge)));
            AddRecent(path);
            return "";
        }

        // --- shafts -----------------------------------------------------------------------------------
        public List<Part> ShaftsForSpan(double spanMm)
        {
            if (Lib == null) return new List<Part>();
            EnsureMeasured("shaft");
            return Lib.OfType("shaft")
                .Where(p => p.path.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase) && p.dims?.box is { Count: 3 } b && b[2] >= spanMm - 0.01)
                .OrderBy(p => p.dims.box[2]).ToList();
        }

        public static string Profile(Part p) => Names.Profile(p);

        // Shaft's long axis in its own space: center of its box and the axis direction.
        (double[] C, double[] Axis, int AxisIndex) ShaftAxis(string path)
        {
            var box = OpenPart(path).ComponentDefinition.RangeBox;
            double[] lo = P(box.MinPoint), hi = P(box.MaxPoint);
            var ext = Sub(hi, lo);
            int i = ext[0] >= ext[1] && ext[0] >= ext[2] ? 0 : ext[1] >= ext[2] ? 1 : 2;
            var axis = new double[3];
            axis[i] = 1;
            return (Mul(Add(lo, hi), 0.5), axis, i);
        }

        public List<(string Path, Matrix M)> PreviewShaft(string path, double[] mid, double[] dir)
        {
            var (c, axis, _) = ShaftAxis(path);
            return new List<(string, Matrix)> { (path, Align(c, axis, mid, dir)) };
        }

        // Placed centered between the bores; if the shaft's axis is one of its origin axes it is
        // also mated coaxial with the first bore (it can still be dragged along it).
        public bool CommitShaft(string path, double[] mid, double[] dir, Edge bore) => CommitShaft(path, mid, dir, bore, out _);

        public bool CommitShaft(string path, double[] mid, double[] dir, Edge bore, out ComponentOccurrence placed)
        {
            var (doc, asm) = ActiveAssembly();
            var (c, axis, i) = ShaftAxis(path);
            bool mated = false;
            ComponentOccurrence occ = null;
            Tx(doc, "Shaper: shaft", () =>
            {
                var m = Align(c, axis, mid, dir);
                occ = asm.Occurrences.Add(Keep(doc, path), m);   // a cut shaft goes to "Shaper Parts" like other generated parts
                int j = (i + 1) % 3, k = (i + 2) % 3;
                TryCircle(bore, out _, out _, out var r);
                var face = CylinderFace(bore, r);
                if (face != null && Math.Abs(c[j]) < 0.005 && Math.Abs(c[k]) < 0.005)
                {
                    var workAxis = ((PartComponentDefinition)occ.Definition).WorkAxes[i + 1];
                    occ.CreateGeometryProxy(workAxis, out object proxy);
                    Anchored(doc, new object[] { face }, () => asm.Constraints.AddMateConstraint(proxy, face, 0.0,
                        InferredTypeEnum.kNoInference, InferredTypeEnum.kInferredLine));   // the bore's axis, not its surface
                    occ.Transformation = m;   // the mate slides the part's origin onto the bore; centre it again
                    mated = true;
                }
            });
            AddRecent(path);
            placed = occ;
            return mated;
        }

        // --- recent parts ----------------------------------------------------------------------------
        public void AddRecent(string absPath)
        {
            if (Lib == null) return;
            string rel = IOPath.GetRelativePath(Lib.Root, absPath);
            var list = Recent().Select(p => p.path).Where(p => !string.Equals(p, rel, StringComparison.OrdinalIgnoreCase)).Prepend(rel).Take(30).ToList();
            Settings["recent"] = new JsonArray(list.Select(x => (JsonNode)x).ToArray());
            SaveSettings();
        }

        public List<Part> Recent()
        {
            if (Lib == null || Settings["recent"] is not JsonArray arr) return new List<Part>();
            var byPath = Lib.Parts.GroupBy(p => p.path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            return arr.Select(n => (string)n).Where(byPath.ContainsKey).Select(k => byPath[k]).ToList();
        }

        // --- other ------------------------------------------------------------------------------------
        // Inventor's own Place Component with the file pre-chosen: the part follows the cursor.
        public void NativePlace(string path)
        {
            ActiveAssembly();
            AddRecent(path);
            App.CommandManager.PostPrivateEvent(PrivateEventTypeEnum.kFileNameEvent, path);
            App.CommandManager.ControlDefinitions["AssemblyPlaceComponentCmd"].Execute();
        }

        public void RunGenerator(string label) => App.CommandManager.ControlDefinitions[Generators[label]].Execute();

        public List<Issue> Check()
        {
            var (_, asm) = ActiveAssembly();
            var issues = new List<Issue>();
            void Health(string kind, Func<string> name, Func<HealthStatusEnum> health)
            {
                HealthStatusEnum h;
                try { h = health(); } catch (System.Exception) { return; }
                if (h != HealthStatusEnum.kUpToDateHealth && h != HealthStatusEnum.kSuppressedHealth)
                    issues.Add(new Issue { Name = name(), Kind = kind, Detail = h.ToString().Substring(1).Replace("Health", "") });
            }
            foreach (AssemblyConstraint con in asm.Constraints) Health("Constraint", () => con.Name, () => con.HealthStatus);
            foreach (AssemblyJoint j in asm.Joints) Health("Joint", () => j.Name, () => j.HealthStatus);
            foreach (ComponentOccurrence occ in asm.Occurrences)
            {
                string path;
                try { path = occ.ReferencedDocumentDescriptor.FullDocumentName.ToLowerInvariant(); }
                catch (System.Exception) { continue; }
                string name = IOPath.GetFileName(path);
                bool fastener = (path.Contains("\\contentcenter\\") && new[] { "iso 4762", "iso 7380", "b18.3", "10511", "screw", "nut", "bolt" }.Any(path.Contains))
                    || new[] { "screw", "shcs", "bhcs", "nut", "2800-0004", "2802-0004" }.Any(name.Contains);
                if (fastener && !occ.Grounded && occ.Constraints.Count == 0 && occ.Joints.Count == 0)
                    issues.Add(new Issue { Name = occ.Name, Kind = "Loose fastener", Detail = "no constraints or joints" });
            }
            return issues;
        }

        public void SelectByName(string name)
        {
            var (doc, asm) = ActiveAssembly();
            doc.SelectSet.Clear();
            foreach (ComponentOccurrence occ in asm.Occurrences)
                if (occ.Name == name) { doc.SelectSet.Select(occ); return; }
            foreach (AssemblyConstraint con in asm.Constraints)
                if (con.Name == name) { doc.SelectSet.Select(con); return; }
            foreach (AssemblyJoint j in asm.Joints)
                if (j.Name == name) { doc.SelectSet.Select(j); return; }
        }
    }
}

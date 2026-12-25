// The team's Omio router programs, put on a flat plate: the half that doesn't touch Inventor.
// Inventor CAM has no API for creating operations, so the program is written as Inventor CAM's own XML
// (the file's IronDoc/Operations stream, undocumented) from a recipe in cam/*.xml: one of the team's programs with its
// geometry picks removed. Inventor CAM then calculates the toolpaths, and Check reads those back and
// compares them with the plate, because Inventor CAM reports "valid" even when a path cuts into the part.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;

namespace ShaperAddIn
{
    public sealed record CamRecipe(string Name, string File, string DrillOp, string HolesOp, string OutlineOp, double MaxDrill, double MaxThickness)
    {
        // Drill sizes and thickness: the most the team's own programs with each set use.
        public static readonly CamRecipe Aluminum = new("aluminum", "aluminum.xml", "3", "4", "5", 5.08, 6.4);
        public static readonly CamRecipe Poly = new("poly", "poly.xml", "5", "3", "6", 4.6, 12.7);

        // The program for a part's material; null: none of these is meant for it. ("Poly" alone could be polyethylene.)
        public static CamRecipe For(string material) =>
            material.Contains("Alumin", StringComparison.OrdinalIgnoreCase) ? Aluminum
            : new[] { "Polycarb", "Lexan", "Makrolon" }.Any(n => material.Contains(n, StringComparison.OrdinalIgnoreCase)) ? Poly : null;
    }

    public sealed class CamHole { public Polygon Shape; public double Diameter; public Coordinate Centre; }   // Diameter 0: not round

    // The plate as the machine sees it, in mm: X/Y along the setup's axes, seen from the top.
    public sealed class CamPlate
    {
        public Polygon Outer;
        public List<CamHole> Holes = new();
        public double Thickness;
    }

    // Reference numbers into Refs (key, type), plus where Inventor CAM should drill (model space, mm).
    public sealed class CamPicks
    {
        public string Context;
        public List<(string Key, string Type)> Refs = new();
        public int Body, TopFace, XEdge;                       // TopFace 0: the plate already lies flat in XY
        public double[] Z, X;
        public List<List<int>> Holes = new();
        public List<int> Outline = new();
        public List<(int Ref, double[] P)> Drill = new();
    }

    public static class Cam
    {
        public const double Cutter = 3.175, MinDrill = 3.1;    // every recipe uses one 1/8" bit
        static readonly XNamespace N = "http://www.autodesk.com/namespace/iron/document";

        public static bool Drilled(CamRecipe r, double d) => d >= MinDrill && d <= r.MaxDrill;
        // Measured (3.3 to 4.5 mm holes, both recipes' lead-in): below 4.3 the lead-in doesn't fit and Inventor CAM skips the hole.
        public static bool Contoured(double d) => d == 0 || d > 4.29;

        static string S(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        static XElement Op(XDocument x, string id) => x.Descendants(N + "object").First(o => (string)o.Attribute("id") == id);

        static XElement Param(XElement op, string name)
        {
            var ps = op.Element(N + "Parameters");
            var p = ps.Elements(N + "Parameter").FirstOrDefault(e => (string)e.Attribute("name") == name);
            if (p == null) ps.Add(p = new XElement(N + "Parameter", new XAttribute("name", name)));
            return p;
        }

        static void Set(XElement op, string name, string expression, string value) =>
            Param(op, name).ReplaceWith(new XElement(N + "Parameter", new XAttribute("expression", expression), new XAttribute("name", name), new XAttribute("value", value)));

        static void Pick(XElement op, string name, string kind, params object[] content) =>
            Param(op, name).ReplaceWith(new XElement(N + "Parameter", new XAttribute("name", name), new XAttribute("value", "true"),
                new XElement(N + kind, new XAttribute("name", "cadobject"), content)));

        static XElement Vector(double[] v) => new(N + "Vector3D", new XAttribute("name", "value"), new XAttribute("x", S(v[0])), new XAttribute("y", S(v[1])), new XAttribute("z", S(v[2])));

        static XElement Chain(List<int> edges) => new(N + "CadChain", new XAttribute("chain_mode", "0"), new XAttribute("reverse", "false"),
            new XElement(N + "Input", new XAttribute("inputType", "5"), new XAttribute("refId", edges[0])),
            edges.Select(e => new XElement(N + "Result", new XAttribute("refId", e))));

        static XElement Direction(int refId, double[] v) => new(N + "CadDirection", new XAttribute("name", "cadobject"), new XAttribute("refId", refId), new XAttribute("reverse", "false"), Vector(v));

        static void Aim(XElement setup, string axis, int refId, double[] v)
        {
            Param(setup, "wcs_orientation_axis" + axis).ReplaceWith(new XElement(N + "Parameter", new XAttribute("name", "wcs_orientation_axis" + axis), new XAttribute("value", "true"), Direction(refId, v)));
            Set(setup, "wcs_orientation_flip" + axis, "false", "false");
        }

        // The recipe with this plate's geometry in it. ops: id -> name of every operation it contains.
        public static byte[] Program(CamRecipe r, CamPicks g, string name, double thickness, out Dictionary<string, string> ops)
        {
            XDocument x;
            using (var s = typeof(Cam).Assembly.GetManifestResourceStream("cam." + r.File)) x = XDocument.Load(s);
            var setup = Op(x, "2");
            Pick(setup, "job_model", "CadMultiModel", new XElement(N + "CadModel", new XAttribute("height", "0"), new XAttribute("refId", g.Body)));
            Set(setup, "job_stockFixedZ", S(thickness) + " mm", S(thickness));
            string clean = new(name.Where(c => char.IsLetterOrDigit(c) || "-_ ".Contains(c)).ToArray());
            Set(setup, "job_programName", $"'{clean}'", clean);
            if (g.TopFace > 0)
            {
                Set(setup, "wcs_orientation_mode", "'axesZX'", "axesZX");
                Aim(setup, "Z", g.TopFace, g.Z);
                Aim(setup, "X", g.XEdge, g.X);
            }
            if (g.Holes.Count > 0) Pick(Op(x, r.HolesOp), "contours", "CadContours2D", g.Holes.Select(Chain)); else Op(x, r.HolesOp).Remove();
            Pick(Op(x, r.OutlineOp), "contours", "CadContours2D", Chain(g.Outline));
            if (g.Drill.Count > 0)
            {
                Set(Op(x, r.DrillOp), "holeMode", "'selection-points'", "selection-points");
                Pick(Op(x, r.DrillOp), "holePoints", "CadPoints", g.Drill.Select(d => new XElement(N + "CadPoint",
                    new XAttribute("center", "true"), new XAttribute("position", "0.5"), new XAttribute("refId", d.Ref), new XAttribute("version", "3"), Vector(d.P))));
            }
            else Op(x, r.DrillOp).Remove();
            x.Root.Element(N + "CadRefs").ReplaceWith(new XElement(N + "CadRefs", new XAttribute("keycontext", g.Context),
                g.Refs.Select((k, i) => new XElement(N + "CadRef", new XAttribute("displayName", ""), new XAttribute("key", k.Key), new XAttribute("refId", i + 1), new XAttribute("type", k.Type)))));
            ops = new[] { r.DrillOp, r.HolesOp, r.OutlineOp }.Select(id => x.Descendants(N + "object").FirstOrDefault(o => (string)o.Attribute("id") == id))
                .Where(o => o != null).ToDictionary(o => (string)o.Attribute("id"), o => (string)o.Attribute("displayName"));
            using var m = new MemoryStream();
            using (var w = new StreamWriter(m, new UTF8Encoding(false), 4096, true)) x.Save(w);
            return m.ToArray();
        }

        // Whether a part's CAM stream already holds a program (an empty one is left behind by just opening the CAM tab).
        public static bool HasProgram(byte[] operations) => operations != null &&
            XDocument.Load(new MemoryStream(operations)).Descendants(N + "object").Any(o => (string)o.Attribute("strategy") == "setup");

        // --- toolpaths ----------------------------------------------------------------------------
        // A Toolpath.N stream: one-letter records of floats. Anything unknown throws, so a changed format
        // fails the check instead of passing it.
        public static List<CoordinateZ> Path(byte[] b)
        {
            var o = new List<CoordinateZ>();
            double x = 0, y = 0, z = 0;
            int p = 1;
            double F(int i) => BitConverter.ToSingle(b, p + 1 + 4 * i);
            int Skip(int head)   // a length-prefixed record; a bad length would loop forever on Inventor's UI thread
            {
                int n = BitConverter.ToInt32(b, p + 1);
                if (n < 0 || n > b.Length - p - head) throw new InvalidDataException($"Inventor CAM's toolpath has a record with a bad length ({n}).");
                return head + n;
            }
            void To(double nx, double ny, double nz) { x = nx; y = ny; z = nz; o.Add(new CoordinateZ(x, y, z)); }
            void Arc(double ex, double ey, double ez, double cx, double cy, bool ccw)
            {
                double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)), a = Math.Atan2(y - cy, x - cx), d = Math.Atan2(ey - cy, ex - cx) - a, z0 = z;
                while (ccw && d <= 1e-6) d += 2 * Math.PI;
                while (!ccw && d >= -1e-6) d -= 2 * Math.PI;
                int n = (int)(Math.Abs(d) / 0.1) + 2;
                for (int i = 1; i < n; i++) To(cx + r * Math.Cos(a + d * i / n), cy + r * Math.Sin(a + d * i / n), z0 + (ez - z0) * i / n);
                To(ex, ey, ez);
            }
            while (p < b.Length)
                switch (b[p])
                {
                    case (byte)'d': To(F(0), F(1), F(2)); p += 17; break;
                    case (byte)'k': To(F(0), F(1), F(2)); p += 13; break;
                    case (byte)'o': To(F(0), F(1), z); p += 9; break;
                    case (byte)'l':
                    case (byte)'e':
                        if (Math.Abs(F(8)) > 0.9) Arc(F(0), F(1), F(2), F(3), F(4), F(8) > 0); else To(F(0), F(1), F(2));
                        p += b[p] == 'e' ? 41 : 37;
                        break;
                    case (byte)'p': Arc(F(0), F(1), z, F(2), F(3), true); p += 17; break;
                    case (byte)'q': Arc(F(0), F(1), z, F(2), F(3), false); p += 17; break;
                    case 0xc9:
                    case 0xcb: p += Skip(9); break;
                    case 0x0f: p += Skip(5); break;
                    case 0x10:
                    case 0x11: p++; break;
                    case 0x0b: return o;
                    default: throw new InvalidDataException($"Inventor CAM's toolpath has a record Shaper doesn't know (0x{b[p]:x2}).");
                }
            return o;
        }

        // Problem: why the program must not be used (null: fine). Notes: things to finish by hand.
        public static (string Problem, List<string> Notes) Check(CamPlate plate, List<CoordinateZ> drill, List<CoordinateZ> holes, List<CoordinateZ> outline, CamRecipe r)
        {
            // The program's zero is the low corner of the stock: the plate's size rounded up to 1/2", centred.
            // Seen from the other end of the X edge, everything is turned half way round.
            var box = plate.Outer.EnvelopeInternal;
            double Half(double v) => Math.Ceiling(v / 12.7 - 1e-6) * 12.7 / 2;
            (string Problem, List<string>) Turned(int s)
            {
                List<CoordinateZ> M(List<CoordinateZ> p) => p?.Select(q => new CoordinateZ(box.Centre.X + s * (q.X - Half(box.Width)), box.Centre.Y + s * (q.Y - Half(box.Height)), q.Z)).ToList();
                return Compare(plate, M(drill), M(holes), M(outline), r);
            }
            var first = Turned(1);
            if (first.Problem == null) return first;
            var second = Turned(-1);
            return second.Problem == null ? second : first;
        }

        // Everything the bit touches while it is lower than z.
        static Geometry Swept(List<CoordinateZ> p, double z)
        {
            var near = new List<Geometry>();
            for (int i = 1; i < p.Count; i++)
                if (p[i - 1].Z < z || p[i].Z < z)
                    near.Add(Pockets.F.CreateLineString(new Coordinate[] { new(p[i - 1].X, p[i - 1].Y), new(p[i].X, p[i].Y) }).Buffer(Cutter / 2, 16));
            return near.Count > 0 ? UnaryUnionOp.Union(near) : Pockets.F.CreatePolygon();
        }

        static (string, List<string>) Compare(CamPlate plate, List<CoordinateZ> drill, List<CoordinateZ> holes, List<CoordinateZ> outline, CamRecipe r)
        {
            var notes = new List<string>();
            Geometry part = plate.Outer;
            foreach (var h in plate.Holes) part = part.Difference(h.Shape);
            var keep = part.Buffer(-0.1);                       // 0.1 mm for rounding and the arcs' straight pieces
            double through = -plate.Thickness - 0.1;
            foreach (var (name, path) in new[] { ("holes", holes), ("outline", outline) })
            {
                if (path == null) continue;
                double gouge = Swept(path, -0.01).Intersection(keep).Area;
                if (gouge > 0.5) return ($"the {name} toolpath cuts {gouge:0.#} mm² into the part", notes);
            }
            foreach (var (name, path) in new[] { ("drill", drill), ("holes", holes), ("outline", outline) })
                if (path != null && path.Min(q => q.Z) < -plate.Thickness - 1.0) return ($"the {name} toolpath goes {-path.Min(q => q.Z) - plate.Thickness:0.0} mm below the plate", notes);

            var want = plate.Holes.Where(h => h.Diameter > 0 && Drilled(r, h.Diameter)).Select(h => h.Centre).ToList();
            var hits = (drill ?? new()).Where(q => q.Z < -0.01).ToList();
            if (hits.Any(q => !want.Any(c => c.Distance(q) < 0.1))) return ("a drill point isn't on a hole's centre", notes);
            if (want.Any(c => !hits.Any(q => c.Distance(q) < 0.1 && q.Z < -plate.Thickness + 0.1))) return ("a hole isn't drilled through", notes);

            var low = holes == null ? null : Swept(holes, through);
            var cut = plate.Holes.Where(h => Contoured(h.Diameter)).ToList();
            int partly = cut.Count(h => low == null || !low.Buffer(0.15).Covers(h.Shape.ExteriorRing));
            if (cut.Count > 0 && partly == cut.Count) return ("the holes aren't cut through", notes);
            if (partly > 0) notes.Add($"{partly} opening{(partly > 1 ? "s aren't" : " isn't")} fully cut (corners or slots tighter than the 1/8\" bit)");
            int pilot = plate.Holes.Count(h => !Contoured(h.Diameter) && Drilled(r, h.Diameter) && h.Diameter > Cutter * 1.02);
            if (pilot > 0) notes.Add($"{pilot} hole{(pilot > 1 ? "s" : "")} under 4.3 mm only get{(pilot > 1 ? "" : "s")} a 1/8\" pilot hole: drill to size by hand");
            int skipped = plate.Holes.Count(h => !Contoured(h.Diameter) && !Drilled(r, h.Diameter));
            if (skipped > 0) notes.Add($"{skipped} hole{(skipped > 1 ? "s" : "")} smaller than the 1/8\" bit left out: drill by hand");

            double left = plate.Outer.ExteriorRing.Difference(Swept(outline, through).Buffer(0.15)).Length, all = plate.Outer.ExteriorRing.Length;
            if (left > 0.25 * all) return ("the outline isn't cut through", notes);
            if (left > 0.5) notes.Add($"{left:0} mm of the outline isn't fully cut (inside corners tighter than the 1/8\" bit)");
            return (null, notes);
        }
    }
}

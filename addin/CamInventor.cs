// The team's Omio programs, the Inventor half: read the plate, put the program in the file, have Inventor CAM
// calculate it, check the result, and put the original file back if anything is wrong.
// The program has to be written while the part is closed: Document.GetPrivateStorage keeps its data in
// RSeStorage/RSeEmbeddings/ThirdPartyStorages, and Inventor CAM only reads the file's top-level IronDoc.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Inventor;
using NetTopologySuite.Geometries;
using ComTypes = System.Runtime.InteropServices.ComTypes;
using File = System.IO.File;
using Path = System.IO.Path;

namespace ShaperAddIn
{
    // Named streams inside an .ipt (an OLE compound file).
    static class IptFile
    {
        [ComImport, Guid("0000000b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IStorage
        {
            void CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode, uint r1, uint r2, out ComTypes.IStream s);
            [PreserveSig] int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr r1, uint mode, uint r2, out ComTypes.IStream s);
            void CreateStorage([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode, uint r1, uint r2, out IStorage s);
            [PreserveSig] int OpenStorage([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr priority, uint mode, IntPtr exclude, uint r, out IStorage s);
            void CopyTo(uint n, IntPtr iids, IntPtr exclude, IStorage dest);
            void MoveElementTo([MarshalAs(UnmanagedType.LPWStr)] string name, IStorage dest, [MarshalAs(UnmanagedType.LPWStr)] string newName, uint flags);
            void Commit(uint flags);
            void Revert();
            void EnumElements(uint r1, IntPtr r2, uint r3, out IntPtr e);
            [PreserveSig] int DestroyElement([MarshalAs(UnmanagedType.LPWStr)] string name);
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void StgOpenStorage(string name, IntPtr priority, uint mode, IntPtr exclude, uint r, out IStorage s);

        const uint Read = 0x10, ReadWrite = 0x12, Create = 0x1000;   // STGM_, all SHARE_EXCLUSIVE
        const string Cam = "IronDoc";

        static void Free(object o) { if (o != null) Marshal.FinalReleaseComObject(o); }

        // One of Inventor CAM's streams, or null. The file must not be open anywhere: pass a copy.
        public static byte[] ReadCam(string path, string stream)
        {
            IStorage root = null, cam = null;
            ComTypes.IStream s = null;
            try
            {
                StgOpenStorage(path, IntPtr.Zero, Read, IntPtr.Zero, 0, out root);
                if (root.OpenStorage(Cam, IntPtr.Zero, Read, IntPtr.Zero, 0, out cam) != 0) return null;
                if (cam.OpenStream(stream, IntPtr.Zero, Read, 0, out s) != 0) return null;
                s.Stat(out var st, 1);
                var b = new byte[st.cbSize];
                s.Read(b, b.Length, IntPtr.Zero);
                return b;
            }
            finally { Free(s); Free(cam); Free(root); }
        }

        public static void WriteCam(string path, byte[] operations)
        {
            IStorage root = null, cam = null;
            ComTypes.IStream s = null;
            try
            {
                StgOpenStorage(path, IntPtr.Zero, ReadWrite, IntPtr.Zero, 0, out root);
                root.DestroyElement(Cam);   // an empty one, or none
                root.CreateStorage(Cam, ReadWrite | Create, 0, 0, out cam);
                cam.CreateStream("Operations", ReadWrite | Create, 0, 0, out s);
                s.Write(operations, operations.Length, IntPtr.Zero);
                s.Commit(0); cam.Commit(0); root.Commit(0);
            }
            finally { Free(s); Free(cam); Free(root); }
        }
    }

    static class CamInventor
    {
        const string Generate = "INVCAM_COMMAND_GENERATETOOLPATHALL";
        static bool _busy;

        // Checks and reads the part now (throws what's wrong with it), then works on a timer so Inventor stays alive.
        public static void Start(Inventor.Application app, Action<string> say)
        {
            if (_busy) throw new ShaperException("Still working on the last CAM program.");
            if (app.ActiveEditDocument is not PartDocument doc) throw new ShaperException("Open the plate's own part first (not an assembly).");
            string path = doc.FullFileName;
            if (path == "" || doc.Dirty) throw new ShaperException("Save the part first.");
            if (new FileInfo(path).IsReadOnly) throw new ShaperException("This part's file is read-only.");
            if (doc.ReferencingDocuments.Count > 0) throw new ShaperException("Close the assemblies and drawings that use this part first.");
            try { _ = app.CommandManager.ControlDefinitions[Generate]; }
            catch (Exception) { throw new ShaperException("Inventor CAM isn't installed or is turned off (Tools > Add-Ins)."); }
            string material = doc.ComponentDefinition.Material.Name;
            var r = CamRecipe.For(material) ?? throw new ShaperException($"This part's material is {material}, and there are only programs for aluminum and polycarbonate. If it's one of those, set the part's material, save and try again.");

            string work = Path.Combine(Path.GetTempPath(), "shaper_cam_" + Guid.NewGuid().ToString("N")[..8] + ".ipt"), backup = Path.ChangeExtension(work, ".original.ipt");
            Dictionary<string, string> ops;
            CamPlate plate;
            try
            {
                File.Copy(path, work);
                if (Cam.HasProgram(IptFile.ReadCam(work, "Operations"))) throw new ShaperException("This part already has a CAM setup. Delete it in the CAM browser and save, then try again.");
                CamPicks picks;
                (plate, picks) = Read(doc, r);
                IptFile.WriteCam(work, Cam.Program(r, picks, Path.GetFileNameWithoutExtension(path), plate.Thickness, out ops));   // the copy: the part's own file isn't touched yet
                File.Copy(path, backup);
            }
            catch (Exception) { Delete(work, backup); throw; }

            _busy = true;
            say($"Adding the {r.Name} CAM program... leave the part alone for a few seconds.");
            bool swapped = false, inTick = false, seen = false;
            int idle = 0;
            var sw = Stopwatch.StartNew();
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) =>
            {
                if (inTick) return;   // Inventor pumps messages while it opens a part
                inTick = true;
                bool done = true;
                try
                {
                    if (!swapped)
                    {
                        PocketCad.Find(app, path).Close(true);
                        swapped = true;
                        File.Copy(work, path, true);
                        app.Documents.Open(path, true).Activate();
                        app.CommandManager.ControlDefinitions[Generate].Execute();
                        sw.Restart();
                        done = false;
                        return;
                    }
                    bool running = Process.GetProcessesByName("camkernel-x64").Length > 0;
                    seen |= running;
                    idle = running ? 0 : idle + 1;
                    if (sw.Elapsed.TotalSeconds > 180) throw new ShaperException("Inventor CAM took longer than 3 minutes");
                    if (idle < (seen ? 5 : 20)) { done = false; return; }

                    PocketCad.Find(app, path).Save();
                    File.Copy(path, work, true);
                    var paths = new Dictionary<string, List<CoordinateZ>>();
                    foreach (var (id, name) in ops)
                    {
                        var b = IptFile.ReadCam(work, "Toolpath." + id);
                        if (b == null) throw new ShaperException($"Inventor CAM made no toolpath for \"{name}\": {LastLine(IptFile.ReadCam(work, "MessageLog." + id))}");
                        paths[id] = Cam.Path(b);
                    }
                    var (problem, notes) = Cam.Check(plate, paths.GetValueOrDefault(r.DrillOp), paths.GetValueOrDefault(r.HolesOp), paths[r.OutlineOp], r);
                    if (problem != null) throw new ShaperException(problem);
                    string text = $"Added {r.Name} CAM: {string.Join(", ", ops.Values)}. {string.Concat(notes.Select(n => char.ToUpper(n[0]) + n[1..] + ". "))}Simulate it before you cut.";
                    Log.Write($"cam {path}: {text}");
                    say(text);
                }
                catch (Exception e)
                {
                    Log.Write($"cam {path}: {e}");
                    try
                    {
                        if (swapped) PutBack(app, path, backup);
                        say($"No CAM added, the part is as it was: {e.Message.TrimEnd('.')}.");
                    }
                    catch (Exception x)
                    {
                        Log.Write($"cam restore {path}: {x}");
                        say($"CAM failed and the part couldn't be put back ({x.Message}). Your original is {backup}");
                        backup = null;   // keep it
                    }
                }
                finally
                {
                    inTick = false;
                    if (done) { timer.Dispose(); _busy = false; Delete(work, backup); }
                }
            };
            timer.Start();
        }

        static void PutBack(Inventor.Application app, string path, string backup)
        {
            foreach (Document d in app.Documents.Cast<Document>().Where(d => string.Equals(d.FullFileName, path, StringComparison.OrdinalIgnoreCase)).ToList()) d.Close(true);
            File.Copy(backup, path, true);
            app.Documents.Open(path, true);
        }

        static void Delete(params string[] files)
        {
            foreach (var f in files)
                try { if (f != null) File.Delete(f); } catch (Exception) { }
        }

        static string LastLine(byte[] log) =>
            // "<timestamp> W Empty toolpath." -> "Empty toolpath."
            System.Text.RegularExpressions.Regex.Replace(Encoding.UTF8.GetString(log ?? Array.Empty<byte>()).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "no reason given", @"^\d+ \w ", "").Trim();

        // --- reading the plate ----------------------------------------------------------------------
        static double[] Unit(double[] v) { double n = Math.Sqrt(PocketCad.Dot(v, v)); return new[] { v[0] / n, v[1] / n, v[2] / n }; }
        static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

        // Model-space points (mm) along an edge, start to end.
        static List<double[]> Points(Edge e)
        {
            var ev = e.Evaluator;
            ev.GetParamExtents(out double a, out double b);
            var xyz = Array.Empty<double>();
            ev.GetStrokes(a, b, 0.0002, out int n, out xyz);
            return Enumerable.Range(0, n).Select(i => new[] { xyz[3 * i] * 10, xyz[3 * i + 1] * 10, xyz[3 * i + 2] * 10 }).ToList();
        }

        static bool Same(double[] a, double[] b) => Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]) < 0.003;

        // A loop's edges in order round it (Inventor lists them in any order), with the points along them.
        static (List<Edge> Edges, List<double[]> Points) Walk(EdgeLoop loop)
        {
            var left = loop.Edges.Cast<Edge>().Select(e => (Edge: e, Pts: Points(e))).ToList();
            var edges = new List<Edge> { left[0].Edge };
            var pts = left[0].Pts;
            left.RemoveAt(0);
            while (left.Count > 0)
            {
                int i = left.FindIndex(e => Same(e.Pts[0], pts[^1]) || Same(e.Pts[^1], pts[^1]));
                if (i < 0) throw new ShaperException("Couldn't follow the edge of one of the openings.");
                var next = left[i].Pts;
                if (!Same(next[0], pts[^1])) next.Reverse();
                edges.Add(left[i].Edge);
                pts.AddRange(next.Skip(1));
                left.RemoveAt(i);
            }
            return (edges, pts);
        }

        static (CamPlate, CamPicks) Read(PartDocument doc, CamRecipe r)
        {
            var cd = doc.ComponentDefinition;
            if (cd.SurfaceBodies.Count != 1) throw new ShaperException("This only works on a part with one solid body.");
            var (top, bottom, t) = PocketCad.PlateFaces(cd);
            double[] Out(Face f) { var n = PocketCad.V(((Plane)f.Geometry).Normal); return f.IsParamReversed ? new[] { -n[0], -n[1], -n[2] } : n; }
            double[] z = Out(top);
            bool flat = Math.Abs(z[2]) > 0.99999;
            if (flat && z[2] < 0) { (top, bottom) = (bottom, top); z = Out(top); }
            double thickness = t * 10;
            if (thickness > r.MaxThickness) throw new ShaperException($"This plate is {thickness:0.##} mm thick; the {r.Name} program is for up to {r.MaxThickness:0.#} mm.");

            // Everything is cut straight through from the top, so the part has to be the same shape all the way down.
            foreach (Face f in cd.SurfaceBodies[1].Faces)
            {
                if (f.InternalName == top.InternalName || f.InternalName == bottom.InternalName) continue;
                double[] n = f.Geometry switch
                {
                    Plane p => PocketCad.V(p.Normal),
                    Cylinder c => Math.Abs(PocketCad.Dot(PocketCad.V(c.AxisVector), z)) > 0.9999 ? null : z,
                    Cone or Sphere or Torus => z,
                    _ => NormalOf(f),
                };
                if (n != null && Math.Abs(PocketCad.Dot(n, z)) > 0.001)
                    throw new ShaperException("This part isn't a plain flat plate (a countersink, chamfer, step, blind pocket, bend or side hole), so these programs would cut it wrong.");
            }

            var g = new CamPicks { Z = z };
            var keys = doc.ReferenceKeyManager;
            int context = keys.CreateKeyContext();
            int Ref(dynamic o, string type)
            {
                var key = Array.Empty<byte>();
                o.GetReferenceKey(ref key, context);
                g.Refs.Add((Convert.ToBase64String(key), type));
                return g.Refs.Count;
            }
            g.Body = Ref(cd.SurfaceBodies[1], "Unknown");

            var loops = bottom.EdgeLoops.Cast<EdgeLoop>().Select(l => (l.IsOuterEdgeLoop, Loop: Walk(l))).ToList();
            var outer = loops.Single(l => l.IsOuterEdgeLoop).Loop;
            double[] x = { 1, 0, 0 };
            if (!flat)
            {
                var line = outer.Edges.Where(e => e.GeometryType == CurveTypeEnum.kLineSegmentCurve).Select(e => (e, p: Points(e)))
                    .OrderByDescending(e => Math.Round(Distance(e.p[0], e.p[^1]), 3)).FirstOrDefault();
                if (line.e == null) throw new ShaperException("This plate isn't lying flat in XY and has no straight edge to line the machine up with.");
                x = Unit(new[] { line.p[^1][0] - line.p[0][0], line.p[^1][1] - line.p[0][1], line.p[^1][2] - line.p[0][2] });
                g.X = x;
                g.TopFace = Ref(top, "Face");
                g.XEdge = Ref(line.e, "Edge");
            }
            double[] y = Cross(z, x);
            Coordinate Flat(double[] p) => new(PocketCad.Dot(p, x), PocketCad.Dot(p, y));
            Polygon Shape(List<double[]> pts)
            {
                var c = pts.Select(Flat).ToList();
                c[^1] = c[0].Copy();
                return Pockets.F.CreatePolygon(c.ToArray());
            }

            var plate = new CamPlate { Outer = Shape(outer.Points), Thickness = thickness };
            foreach (var (_, loop) in loops.Where(l => !l.IsOuterEdgeLoop))
            {
                var h = new CamHole { Shape = Shape(loop.Points) };
                double[] centre = null;
                if (loop.Edges.Count == 1 && loop.Edges[0].Geometry is Circle c)
                {
                    h.Diameter = c.Radius * 20;
                    centre = PocketCad.V(c.Center).Select(v => v * 10).ToArray();
                    h.Centre = Flat(centre);
                }
                plate.Holes.Add(h);
                var refs = loop.Edges.Select(e => Ref(e, "Edge")).ToList();
                if (Cam.Contoured(h.Diameter)) g.Holes.Add(refs);
                if (h.Diameter > 0 && Cam.Drilled(r, h.Diameter)) g.Drill.Add((refs[0], centre));
            }
            g.Outline = outer.Edges.Select(e => Ref(e, "Edge")).ToList();
            var saved = Array.Empty<byte>();
            keys.SaveContextToArray(context, ref saved);
            g.Context = Convert.ToBase64String(saved);
            return (plate, g);
        }

        static double Distance(double[] a, double[] b) { var d = new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; return Math.Sqrt(PocketCad.Dot(d, d)); }

        static double[] NormalOf(Face f)
        {
            double[] p = PocketCad.V(f.PointOnFace), n = new double[3];
            f.Evaluator.GetNormalAtPoint(ref p, ref n);
            return n;
        }
    }
}

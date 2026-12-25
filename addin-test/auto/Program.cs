// usage: AutoTest <plate.ipt|gear-test|motor-test> <gap mm> [commit] [kind]   or   AutoTest demo <folder> [commit|preview|rebuild|twin]   or   AutoTest shaft <folder>   or   AutoTest report <assembly>
// Makes an unsaved assembly with the plate twice (the copy moved along the plate's thin axis),
// prints the hole stacks and the lines the auto-assembler would offer, optionally inserts them,
// then closes the scratch assembly without saving.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Inventor;
using ShaperAddIn;

static class Program
{
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) System.Environment.ExitCode = 1; }

    [DllImport("oleaut32.dll", PreserveSig = false)]
    static extern void GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    // A test plate in %TEMP%: 120 x 70 x 6.35 mm, two 1.125" bearing holes 35.56 mm apart, and a
    // layout sketch with construction pitch circles for 20 DP 16T + 40T (16 + 40 = 2 x 35.56 / 1.27).
    static string GearPlate(Inventor.Application app)
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test");
        System.IO.Directory.CreateDirectory(dir);
        string path = System.IO.Path.Combine(dir, "gear_plate.ipt");
        if (System.IO.File.Exists(path)) return path;
        var tg = app.TransientGeometry;
        var doc = (PartDocument)app.Documents.Add(DocumentTypeEnum.kPartDocumentObject,
            app.FileManager.GetTemplateFile(DocumentTypeEnum.kPartDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), false);
        var cd = doc.ComponentDefinition;
        var sk = cd.Sketches.Add(cd.WorkPlanes[3]);
        sk.SketchLines.AddAsTwoPointRectangle(tg.CreatePoint2d(0, 0), tg.CreatePoint2d(12, 7));
        sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(3.5, 3.5), 2.8575 / 2);
        sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(3.5 + 3.556, 3.5), 2.8575 / 2);
        var ext = cd.Features.ExtrudeFeatures.CreateExtrudeDefinition(sk.Profiles.AddForSolid(), PartFeatureOperationEnum.kNewBodyOperation);
        ext.SetDistanceExtent(0.635, PartFeatureExtentDirectionEnum.kPositiveExtentDirection);
        cd.Features.ExtrudeFeatures.Add(ext);
        var layout = cd.Sketches.Add(cd.WorkPlanes[3]);
        layout.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(3.5, 3.5), 1.27 * 16 / 20).Construction = true;
        layout.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(3.5 + 3.556, 3.5), 1.27 * 40 / 20).Construction = true;
        doc.SaveAs(path, false);
        doc.Close(true);
        return path;
    }

    // A test plate in %TEMP%: 120 x 80 x 6.35 mm, a 1.125" centre hole and four #10 clearance holes
    // at 90 degrees on a 2" circle (the NEO's pattern).
    static string MotorPlate(Inventor.Application app)
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test");
        System.IO.Directory.CreateDirectory(dir);
        string path = System.IO.Path.Combine(dir, "motor_plate.ipt");
        if (System.IO.File.Exists(path)) return path;
        var tg = app.TransientGeometry;
        var doc = (PartDocument)app.Documents.Add(DocumentTypeEnum.kPartDocumentObject,
            app.FileManager.GetTemplateFile(DocumentTypeEnum.kPartDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), false);
        var cd = doc.ComponentDefinition;
        var sk = cd.Sketches.Add(cd.WorkPlanes[3]);
        sk.SketchLines.AddAsTwoPointRectangle(tg.CreatePoint2d(0, 0), tg.CreatePoint2d(12, 8));
        sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(4, 4), 2.8575 / 2);
        for (int i = 0; i < 4; i++)
            sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(4 + 2.54 * Math.Cos(i * Math.PI / 2), 4 + 2.54 * Math.Sin(i * Math.PI / 2)), 0.511 / 2);
        var ext = cd.Features.ExtrudeFeatures.CreateExtrudeDefinition(sk.Profiles.AddForSolid(), PartFeatureOperationEnum.kNewBodyOperation);
        ext.SetDistanceExtent(0.635, PartFeatureExtentDirectionEnum.kPositiveExtentDirection);
        cd.Features.ExtrudeFeatures.Add(ext);
        doc.SaveAs(path, false);
        doc.Close(true);
        return path;
    }


    // Demo for Ctrl+Shift+A (usage: AutoTest demo <folder>): front + back plate, 2" apart, saved as
    // ShaperDemo.iam. Holes: #10 standoffs (bolt + spacers), 1.125" bearing holes for a 20 DP 30T/48T
    // gear mesh, a two-pulley HTD 5mm 20T/28T belt and a three-pulley GT2 3mm 24/24/36T belt (layout
    // sketch on the front plate), and a NEO mount on the front plate only.
    static string Demo(Inventor.Application app, string dir, bool rebuild)
    {
        string ap = System.IO.Path.Combine(dir, "ShaperDemo.iam");
        if (System.IO.File.Exists(ap) && !rebuild) return ap;   // built once; "rebuild" overwrites (files must not be open)
        System.IO.Directory.CreateDirectory(dir);
        var tg = app.TransientGeometry;
        static double Gt2(int n) => 3.0 * n / (2 * Math.PI) / 10;   // pitch radius, cm
        static double Htd(int n) => 5.0 * n / (2 * Math.PI) / 10;
        var bearings = new[] { (5.0, 7.5), (5.0 + 4.953, 7.5), (14.0, 3.5), (22.0, 3.5), (14.0, 11.5), (21.0, 11.5), (25.5, 8.0), (31.0, 12.8) };
        var bolts = new[] { (1.5, 1.5), (34.5, 1.5), (1.5, 13.5), (34.5, 13.5), (18.0, 7.5) };
        (double, double) neo = (31.0, 7.5);
        string Plate(string name, bool front)
        {
            string path = System.IO.Path.Combine(dir, name + ".ipt");
            var doc = (PartDocument)app.Documents.Add(DocumentTypeEnum.kPartDocumentObject,
                app.FileManager.GetTemplateFile(DocumentTypeEnum.kPartDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), false);
            var cd = doc.ComponentDefinition;
            var sk = cd.Sketches.Add(cd.WorkPlanes[3]);
            sk.SketchLines.AddAsTwoPointRectangle(tg.CreatePoint2d(0, 0), tg.CreatePoint2d(36, 15));
            foreach (var (x, y) in bearings) sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(x, y), 2.8575 / 2);
            foreach (var (x, y) in bolts) sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(x, y), 0.511 / 2);
            if (front)
            {
                sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(neo.Item1, neo.Item2), 2.8575 / 2);
                for (int i = 0; i < 4; i++)
                    sk.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(neo.Item1 + 2.54 * Math.Cos(i * Math.PI / 2), neo.Item2 + 2.54 * Math.Sin(i * Math.PI / 2)), 0.511 / 2);
            }
            var ext = cd.Features.ExtrudeFeatures.CreateExtrudeDefinition(sk.Profiles.AddForSolid(), PartFeatureOperationEnum.kNewBodyOperation);
            ext.SetDistanceExtent(0.635, PartFeatureExtentDirectionEnum.kPositiveExtentDirection);
            cd.Features.ExtrudeFeatures.Add(ext);
            if (front)
            {
                var lay = cd.Sketches.Add(cd.WorkPlanes[3]);
                lay.Name = "Layout";
                var on = lay;   // the sketch Circle and Tangent draw in
                void Circle((double X, double Y) c, double r) => on.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(c.X, c.Y), r).Construction = true;
                // outer tangent of two circles on the side of `side` (+1 / -1)
                void Tangent((double X, double Y) a, double ra, (double X, double Y) b, double rb, int side)
                {
                    double dx = b.X - a.X, dy = b.Y - a.Y, d = Math.Sqrt(dx * dx + dy * dy), k = (ra - rb) / d, h = side * Math.Sqrt(1 - k * k);
                    double ux = k * dx / d - h * dy / d, uy = k * dy / d + h * dx / d;
                    on.SketchLines.AddByTwoPoints(tg.CreatePoint2d(a.X + ra * ux, a.Y + ra * uy), tg.CreatePoint2d(b.X + rb * ux, b.Y + rb * uy));
                }
                // the gears' sketch is on a plane 20 mm out from the plate's inside face: they go there, spacers behind
                var gwp = cd.WorkPlanes.AddByPlaneAndOffset(cd.WorkPlanes[3], 0.635 + 2.0);
                gwp.Visible = false;
                var glay = cd.Sketches.Add(gwp);
                glay.Name = "Gear layout";
                glay.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(bearings[0].Item1, bearings[0].Item2), 1.27 * 30 / 20).Construction = true;   // 20 DP 30T + 48T (WCP)
                glay.SketchCircles.AddByCenterRadius(tg.CreatePoint2d(bearings[1].Item1, bearings[1].Item2), 1.27 * 48 / 20).Construction = true;
                Circle(bearings[2], Htd(20)); Circle(bearings[3], Htd(28));                           // belt, both sides
                Tangent(bearings[2], Htd(20), bearings[3], Htd(28), 1); Tangent(bearings[2], Htd(20), bearings[3], Htd(28), -1);
                var tri = new[] { (bearings[4], Gt2(24)), (bearings[6], Gt2(36)), (bearings[5], Gt2(24)) };   // counter-clockwise: the right side (-1) is outside
                // the NEO's 18T pulley belted to a 36T on the shaft above it (a motor shaft: one plate)
                Circle(neo, Gt2(18)); Circle(bearings[7], Gt2(36));
                Tangent(neo, Gt2(18), bearings[7], Gt2(36), 1); Tangent(neo, Gt2(18), bearings[7], Gt2(36), -1);
                foreach (var (c, r) in tri) Circle(c, r);
                for (int i = 0; i < 3; i++) Tangent(tri[i].Item1, tri[i].Item2, tri[(i + 1) % 3].Item1, tri[(i + 1) % 3].Item2, -1);
                // stacked: a GT2 22T + 22T belt 36 mm out, on the shafts of the 30T gear and the HTD 20T pulley
                // (22T: a 24T belt passes 1 mm from the 48T gear's shaft spacers; 18T has no room for a 1/2" hex)
                var bwp = cd.WorkPlanes.AddByPlaneAndOffset(cd.WorkPlanes[3], 0.635 + 3.6);
                bwp.Visible = false;
                on = cd.Sketches.Add(bwp);
                on.Name = "Belt layout 2";
                Circle(bearings[0], Gt2(22)); Circle(bearings[2], Gt2(22));
                Tangent(bearings[0], Gt2(22), bearings[2], Gt2(22), 1); Tangent(bearings[0], Gt2(22), bearings[2], Gt2(22), -1);
            }
            doc.SaveAs(path, false);
            doc.Close(true);
            return path;
        }
        string fp = Plate("Demo_FrontPlate", true), bp = Plate("Demo_BackPlate", false);
        var asm = (AssemblyDocument)app.Documents.Add(DocumentTypeEnum.kAssemblyDocumentObject,
            app.FileManager.GetTemplateFile(DocumentTypeEnum.kAssemblyDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), false);
        var def = asm.ComponentDefinition;
        def.Occurrences.Add(fp, tg.CreateMatrix()).Grounded = true;
        var m = tg.CreateMatrix();
        m.SetTranslation(tg.CreateVector(0, 0, 0.635 + 5.08));
        def.Occurrences.Add(bp, m).Grounded = true;
        asm.SaveAs(ap, false);
        asm.Close(true);
        return ap;
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    static uint GetPid(Inventor.Application app) { GetWindowThreadProcessId((IntPtr)app.MainFrameHWND, out var pid); return pid; }

    [STAThread]
    static int Main(string[] args)
    {
        // tooth-count math
        Check(Core.BeltFor(23.876, 40.106) == ("GT2 3mm", 25, 42), "belt 23.876 + 40.106 mm = GT2 3mm 25T/42T");
        Check(Core.GearFor(17.78, 35.56) is { Type: "20 DP", ZA: 14, ZB: 28 }, "gears 17.78 + 35.56 mm = 20 DP 14T/28T");
        Check(Core.GearFor(17.5, 33.3) == null, "no pitch for 17.5 + 33.3 mm");
        Check(Math.Abs(Core.BeltLength(new[] { (0.0, 0.0, 10.0), (50.0, 0.0, 10.0) }) - (100 + 20 * Math.PI)) < 1e-6, "belt around two 20 mm pulleys 50 mm apart = 162.83 mm");
        Check(Math.Abs(Core.BeltLength(new[] { (0.0, 0.0, 10.0), (60.0, 0.0, 10.0), (0.0, 80.0, 10.0) }) - (60 + 100 + 80 + 20 * Math.PI)) < 1e-6, "belt around a 60-80-100 triangle of 20 mm pulleys");
        foreach (var (name, want) in new[] { ("Bearing Flanged 500 Hex 217-3875", "1/2\" hex"), (".5 Hex ID 1.125 OD Flanged Bearing", "1/2\" hex"),
            ("0 500 flanged thunderhex bearing", "1/2\" hex"), ("0.375 Hex ID x 1.125 OD x 0.313 WD", "3/8\" hex"),
            ("217-2731 0 500 flanged bearing", null), ("Flanged Ball Bearing, 8 mm REX ID x 14 mm OD", "8 mm REX") })
            Check(Cards.BoreProfile(name) == want, $"bore of '{name}' = {want ?? "round"}");
        var clsid = Type.GetTypeFromProgID("Inventor.Application").GUID;
        GetActiveObject(ref clsid, IntPtr.Zero, out var o);
        var app = (Inventor.Application)o;
        if (args[0] == "replace")   // AutoTest replace <assembly> <old file name> <new path>: Replace every occurrence of it, report constraint health, save only if all healthy
        {
            app.SilentOperation = true;
            try
            {
                var doc = (AssemblyDocument)app.Documents.Open(args[1], false);
                int n = 0;
                foreach (ComponentOccurrence oc in doc.ComponentDefinition.Occurrences.AllLeafOccurrences)
                    if (string.Equals(System.IO.Path.GetFileName(oc.ReferencedDocumentDescriptor.FullDocumentName), args[2], StringComparison.OrdinalIgnoreCase))
                    { oc.Replace(args[3], false); n++; }
                doc.Update2(true);
                int bad = doc.ComponentDefinition.Constraints.Cast<AssemblyConstraint>().Count(c => c.HealthStatus != HealthStatusEnum.kUpToDateHealth && c.HealthStatus != HealthStatusEnum.kSuppressedHealth);
                Console.WriteLine($"replaced {n}; constraints {doc.ComponentDefinition.Constraints.Count}, unhealthy {bad}");
                if (n > 0 && bad == 0) { doc.Save2(true); Console.WriteLine("saved"); } else Console.WriteLine("not saved");
                doc.Close(true);
            }
            finally { app.SilentOperation = false; }
            return 0;
        }
        if (args[0] == "movedir")   // AutoTest movedir <list.txt> <CADLibrary root> <old rel path> <new rel path>: references into a moved folder (or file) go to the new place
        {
            string libRoot = args[2], oldRel = args[3].TrimEnd('\\'), newRel = args[4].TrimEnd('\\');
            int total = 0;
            foreach (var f in System.IO.File.ReadAllLines(args[1]).Where(x => x.Trim() != ""))
            {
                app.SilentOperation = true;
                try
                {
                    var doc = app.Documents.Open(f, false);
                    int swaps = 0;
                    foreach (var d in new[] { doc }.Concat(doc.AllReferencedDocuments.Cast<Document>()))
                        foreach (FileDescriptor fd in d.File.ReferencedFileDescriptors)
                        {
                            string p = fd.FullFileName;
                            int k = p.IndexOf("\\CADLibrary\\", StringComparison.OrdinalIgnoreCase);
                            if (k < 0) continue;
                            string rel = p.Substring(k + 12);
                            bool hit = string.Equals(rel, oldRel, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(oldRel + "\\", StringComparison.OrdinalIgnoreCase);
                            if (!hit) continue;
                            string np = System.IO.Path.Combine(libRoot, newRel + rel.Substring(oldRel.Length));
                            if (!System.IO.File.Exists(np)) { Console.WriteLine("  NO FILE " + np); continue; }
                            fd.ReplaceReference(np);
                            swaps++;
                        }
                    if (swaps > 0) doc.Save2(true);
                    Console.WriteLine($"{swaps,3} swapped in {f}");
                    total += swaps;
                    doc.Close(true);
                }
                catch (Exception e) { Console.WriteLine($"ERROR {f}: {e.Message}"); }
                finally { app.SilentOperation = false; }
            }
            Console.WriteLine($"total {total}");
            return 0;
        }
        if (args[0] == "repoint")   // AutoTest repoint <file> <old name> <new path> [<old name> <new path>...]: swap references, save
        {
            var f = args[1];
            app.SilentOperation = true;
            try
            {
                var doc = app.Documents.Open(f, false);
                int swapped = 0;
                foreach (var d in new[] { doc }.Concat(doc.AllReferencedDocuments.Cast<Document>()))
                    foreach (FileDescriptor fd in d.File.ReferencedFileDescriptors)
                        for (int i = 2; i + 1 < args.Length; i += 2)
                            if (string.Equals(System.IO.Path.GetFileName(fd.FullFileName), args[i], StringComparison.OrdinalIgnoreCase))
                            {
                                Console.WriteLine($"  {d.DisplayName}: {fd.FullFileName} -> {args[i + 1]}");
                                fd.ReplaceReference(args[i + 1]);
                                swapped++;
                            }
                if (swapped > 0) doc.Save2(true);   // true: save the changed sub-documents too
                Console.WriteLine($"repointed {swapped} in {f}");
                doc.Close(true);
            }
            finally { app.SilentOperation = false; }
            return 0;
        }
        if (args[0] == "refs")   // AutoTest refs <list.txt> [root]: open each file silently, print the references Inventor can't find
        {
            int bad = 0;
            foreach (var f in System.IO.File.ReadAllLines(args[1]).Where(x => x.Trim() != ""))
            {
                bool wasOpen = app.Documents.Cast<Document>().Any(d => string.Equals(d.FullFileName, f, StringComparison.OrdinalIgnoreCase));
                app.SilentOperation = true;
                Document doc = null;
                try
                {
                    doc = app.Documents.Open(f, false);
                    // its own references and every loaded sub-document's
                    var fds = new[] { doc }.Concat(doc.AllReferencedDocuments.Cast<Document>())
                        .SelectMany(d => d.File.ReferencedFileDescriptors.Cast<FileDescriptor>()).ToList();
                    // a library file resolved to a copy outside the library (by name, after a rename) counts too
                    string root = args.Length > 2 ? args[2] : null;
                    var missing = fds.Where(fd => fd.ReferenceMissing || root != null && !fd.FullFileName.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        .Select(fd => (fd.ReferenceMissing ? "" : "WRONG ") + fd.FullFileName).Distinct().ToList();
                    Console.WriteLine($"{(missing.Count == 0 ? "ok     " : "MISSING")} {f} ({fds.Count} refs)");
                    foreach (var m in missing) Console.WriteLine("        -> " + m);
                    if (missing.Count > 0) bad++;
                }
                catch (Exception e) { Console.WriteLine($"ERROR   {f}: {e.Message}"); bad++; }
                finally { app.SilentOperation = false; if (!wasOpen) try { doc?.Close(true); } catch (Exception) { } }
            }
            Console.WriteLine($"files with missing references: {bad}");
            return 0;
        }
        if (args[0] == "report")   // AutoTest report <assembly>: the installed add-in's in-process plan for it
        {
            Console.WriteLine($"Inventor pid {GetPid(app)}, visible {app.Visible}");
            var addin = app.ApplicationAddIns.Cast<ApplicationAddIn>().First(x => x.DisplayName == "Shaper");
            bool wasOpen = app.Documents.Cast<Document>().Any(d => string.Equals(d.FullFileName, args[1], StringComparison.OrdinalIgnoreCase));
            var rep = app.Documents.Open(args[1], true);
            try
            {
                dynamic auto = addin.Automation;
                Console.WriteLine(auto == null ? "no Automation (old add-in build loaded?)" : (string)auto.AutoReport());
            }
            finally { if (!wasOpen) rep.Close(true); }
            return 0;
        }
        var core = new Core(app);
        var lib = new Library(@"C:\Users\NoahJ\Documents\GitHub\Inventor\CADLibrary", Store.PathOf("library_index.json"));
        lib.Load();
        core.Lib = lib;
        if (args[0] == "libparts")   // AutoTest libparts: every catalog part Shaper models, made into the CAD library
        {
            foreach (var f in core.MakeLibraryParts()) Console.WriteLine("part " + f);
            return 0;
        }
        if (args[0] == "gear-test") args[0] = GearPlate(app);
        if (args[0] == "motor-test") args[0] = MotorPlate(app);
        bool demo = args[0] == "demo";
        if (demo) args[0] = Demo(app, args[1], args.Length > 2 && args[2] == "rebuild");
        if (args[0] == "shaft")   // AutoTest shaft <folder>: cut shafts go to "Hardware" beside the demo assembly, or stay in an old "Shaper Parts"
        {
            var sdoc = (AssemblyDocument)app.Documents.Open(Demo(app, args[1], false), true);
            try
            {
                var s = core.FindStacks().First(x => x.Plates().Count == 2 && x.Holes[0].R > 1);   // a bearing bore through both plates
                Core.TryCircle(s.Holes[0].Low, out var c, out _, out _);
                foreach (var (len, dir) in new[] { (63.5, "Hardware"), (70.0, "Shaper Parts") })
                {
                    string file = core.ShaftFile(Core.Bores.First(b => b.Name == "1/2\" hex"), len, false);
                    string want = System.IO.Path.Combine(args[1], dir, System.IO.Path.GetFileName(file));
                    if (dir == "Shaper Parts")
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(want));
                        System.IO.File.Copy(file, want, true);
                    }
                    core.CommitShaft(file, c, s.N, s.Holes[0].Low, out var placed);
                    string at = ((Document)placed.Definition.Document).FullFileName;
                    Check(string.Equals(at, want, StringComparison.OrdinalIgnoreCase) && core.IsHardware(at), $"{len} mm shaft is in {at}");
                }
                Check(!core.IsHardware(System.IO.Path.Combine(args[1], "Hardware", "Shooter", "Side Plate.ipt")), "a plate in a folder under Hardware is still a plate");
            }
            finally { sdoc.Close(true); }
            return System.Environment.ExitCode;
        }
        if (args[0] == "pill")   // AutoTest pill <assembly>: open auto, change the Shafts group's first shared pill twice, time it
        {
            var pdoc = (AssemblyDocument)app.Documents.Open(args[1], true);
            try
            {
                var cc = new Cards(core, s => Console.WriteLine("SAY " + s));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                cc.OpenAuto();
                Console.WriteLine($"open + first preview {sw.Elapsed.TotalSeconds:0.00} s");
                cc.Key(System.Windows.Forms.Keys.Down, false);                         // Shafts row
                cc.Key(System.Windows.Forms.Keys.Right, true); cc.Key(System.Windows.Forms.Keys.Right, true);   // its first shared pill
                foreach (var dir in new[] { System.Windows.Forms.Keys.Right, System.Windows.Forms.Keys.Left })
                {
                    sw.Restart();
                    cc.Key(dir, false);
                    Console.WriteLine($"pill change {sw.Elapsed.TotalSeconds:0.00} s, still open: {cc.IsOpen}");
                }
                cc.Close();
            }
            finally { pdoc.Close(true); }
            return 0;
        }
        if (args[0] == "esc")   // AutoTest esc <assembly>: open the auto card (preview on), Esc, picture before and after
        {
            var edoc = (AssemblyDocument)app.Documents.Open(args[1], true);
            try
            {
                var cc = new Cards(core, s => Console.WriteLine("SAY " + s));
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test");
                var view = edoc.Views[1];
                void Shot(string name)
                {
                    for (int i = 0; i < 20; i++) { System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(50); }
                    var cam = view.Camera;
                    cam.Target = app.TransientGeometry.CreatePoint(18, 7.5, 3); cam.Eye = app.TransientGeometry.CreatePoint(48, -32.5, 53);
                    cam.UpVector = app.TransientGeometry.CreateUnitVector(0, 1, 0); cam.SetExtents(42, 26); cam.Apply();
                    view.SaveAsBitmap(System.IO.Path.Combine(dir, $"esc_{name}.png"), 900, 560);
                }
                cc.OpenAuto();
                Console.WriteLine($"open: {cc.IsOpen}");
                Shot("before");
                cc.Key(System.Windows.Forms.Keys.Escape, false);
                Console.WriteLine($"after Esc open: {cc.IsOpen}");
                Shot("after");
            }
            finally { edoc.Close(true); }
            return 0;
        }
        if (args[0] == "card")   // AutoTest card <assembly>: the grouped auto card, drawn to %TEMP%\shaper-test\card_*.png
        {
            var cdoc = app.Documents.Open(args[1], true);
            try
            {
                var cc = new Cards(core, s => Console.WriteLine("SAY " + s));
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test");
                cc.DrawAutoCard(null).Save(System.IO.Path.Combine(dir, "card_groups.png"));
                cc.DrawAutoCard("Bolts").Save(System.IO.Path.Combine(dir, "card_bolts.png"));
                Console.WriteLine("card drawn");
            }
            finally { cdoc.Close(true); }
            return 0;
        }
        var before = app.ActiveDocument;
        var asm = demo ? (AssemblyDocument)app.Documents.Open(args[0], true)
            : (AssemblyDocument)app.Documents.Add(DocumentTypeEnum.kAssemblyDocumentObject,
                app.FileManager.GetTemplateFile(DocumentTypeEnum.kAssemblyDocumentObject, SystemOfMeasureEnum.kMetricSystemOfMeasure), true);
        try
        {
            var def = asm.ComponentDefinition;
            var tg = app.TransientGeometry;
            if (!demo && args[0].EndsWith(".iam", StringComparison.OrdinalIgnoreCase))
            {   // AutoTest <assembly.iam> - [commit]: its own parts (plates etc.), where they are, without its
                // library and Content Center hardware, in this scratch assembly, for Shaper to put the hardware back
                // (inserting into the real one would write a "Hardware" folder into the team's repo)
                bool wasOpen = app.Documents.Cast<Document>().Any(d => string.Equals(d.FullFileName, args[0], StringComparison.OrdinalIgnoreCase));
                app.SilentOperation = true;   // no Resolve Link or migration dialogs: they'd wait for a click
                AssemblyDocument src;
                try { src = (AssemblyDocument)app.Documents.Open(args[0], false); }
                finally { app.SilentOperation = false; }
                int copied = 0, hardware = 0, missing = 0;
                foreach (ComponentOccurrence so in src.ComponentDefinition.Occurrences.AllLeafOccurrences)
                {
                    string f;
                    try { if (so.Suppressed) continue; f = ((Document)so.Definition.Document).FullFileName; }
                    catch (Exception) { missing++; continue; }   // a part Inventor can't find
                    if (System.Text.RegularExpressions.Regex.IsMatch(f, @"\\CADLibrary\\|Content Center|\\(Shaper Parts|Hardware)\\[^\\]+$|\\Shaper\\generated\\", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    { hardware++; continue; }
                    def.Occurrences.Add(f, so.Transformation);
                    copied++;
                }
                Console.WriteLine($"copied {copied} parts of {System.IO.Path.GetFileName(args[0])}; left out {hardware} hardware, {missing} missing");
                if (!wasOpen) src.Close(true);
                if (args.Length > 2 && args[2] == "save")   // keep the stripped copy in %TEMP%, for `report` in-process timing
                {
                    string keep = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test", "stripped_" + System.IO.Path.GetFileName(args[0]));
                    asm.SaveAs(keep, false);
                    Console.WriteLine("saved " + keep);
                    return 0;
                }
            }
            else if (!demo) {
            var a = def.Occurrences.Add(args[0], tg.CreateMatrix());
            var box = a.RangeBox;
            double[] ext = { box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y, box.MaxPoint.Z - box.MinPoint.Z };
            int thin = Array.IndexOf(ext, ext.Min());
            var m = tg.CreateMatrix();
            var v = new double[3];
            v[thin] = ext[thin] + double.Parse(args[1]) / 10;
            m.SetTranslation(tg.CreateVector(v[0], v[1], v[2]));
            def.Occurrences.Add(args[0], m);
            Console.WriteLine($"plate {ext[thin] * 10:0.##} mm thick, copy {v[thin] * 10:0.##} mm along axis {thin}");
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var all = core.FindStacks();
            Console.WriteLine($"time: stacks {sw.Elapsed.TotalSeconds:0.0} s"); sw.Restart();
            var allMounts = core.FindMotorMounts(all, withTaken: true);
            Console.WriteLine($"time: mounts {sw.Elapsed.TotalSeconds:0.0} s"); sw.Restart();
            var drives = core.FindDrives(all.Where(s => !Core.OnMotorAxis(s, allMounts)).Concat(allMounts.Select(core.MotorShaft)).ToList());   // as the add-in: motor shafts drive too
            Console.WriteLine($"time: drives {sw.Elapsed.TotalSeconds:0.0} s"); sw.Restart();
            var mounts = allMounts.Where(m => !m.Taken).ToList();
            var stacks = all.Where(s => !s.Filled && !Core.OnMotorAxis(s, allMounts)).ToList();
            Console.WriteLine($"{all.Count} stacks found, {all.Count - stacks.Count} already filled");
            Console.WriteLine($"{stacks.Count} stacks, {drives.Count} drives in {sw.Elapsed.TotalSeconds:0.0} s");
            var cards = new Cards(core, s => Console.WriteLine("SAY " + s));
            core.OnShaft.Clear();
            var lines = stacks.SelectMany(s =>
            {
                var t0 = System.Diagnostics.Stopwatch.StartNew();
                var made = cards.StackLines(s);
                if (args.Contains("standoffs"))   // AutoTest <plate> <gap> commit standoffs
                {
                    Cards.UseStandoffs(made);
                    if (made.Any(l => l.Title.StartsWith("Tapped standoff"))) made.RemoveAll(l => l.Kind == "spacer");
                }
                if (t0.Elapsed.TotalSeconds > 0.5)
                    Console.WriteLine($"slow stack ({t0.Elapsed.TotalSeconds:0.0} s): {s.Holes.Count} holes of {s.Holes.Max(h => h.R) * 20:0.##} mm, {s.Plates().Count} plates, span {(s.Holes.Max(h => h.THigh) - s.Holes.Min(h => h.TLow)) * 10:0} mm: "
                        + string.Join("; ", made.Select(l => l.Kind + (l.Error != null ? " ERROR" : ""))));
                return made.Select(l => (s, l));
            }).ToList();
            Console.WriteLine($"time: stack lines {sw.Elapsed.TotalSeconds:0.0} s"); sw.Restart();
            foreach (var mm in mounts)
            {
                var l = cards.MotorLine(mm);
                Console.WriteLine($"mount: {mm.PlateName} {mm.Holes.Count} holes R {mm.R * 10:0.##} mm, centre {mm.CenterR * 20:0.##} mm"
                    + (l == null ? " | no motor fits" : $" | [{l.Kind}] {l.Title} | {l.Note} | {string.Join(", ", l.Pills.Select(p => p.Label + "=" + p.Value))}"));
                if (l != null) lines.Add((all.FirstOrDefault(), l));
                if (l != null && cards.MotorScrewLine(mm) is CardLine sl)
                {
                    Console.WriteLine($"   [{sl.Kind}] {sl.Title} | {sl.Note}" + (sl.Error != null ? " | ERROR " + sl.Error : ""));
                    lines.Add((all.FirstOrDefault(), sl));
                }
            }
            foreach (var d in drives)
            {
                Console.WriteLine($"drive: {d.Kind} {d.Type} {d.ZA}T/{d.ZB}T C {d.CenterMm:0.00} mm, pitch circles "
                    + string.Join("/", (d.Circles ?? new System.Collections.Generic.List<PitchCircle> { d.A, d.B }).Select(c => $"{c.R * 20:0.###}")) + " mm"
                    + (d.Circles != null ? $", belt {d.LengthMm:0.#} mm" : ""));
                var l = cards.DriveLine(d);
                Console.WriteLine("   clash: " + (cards.DriveClash(d, all, stacks) ?? "none"));
                Console.WriteLine("   ratio: " + (Cards.RatioNote(d, Cards.Speeds(drives)) ?? "none"));
                Console.WriteLine($"   [{l.Kind}] {l.Title} | {l.Note} | {string.Join(", ", l.Pills.Select(p => p.Label + "=" + p.Value))}" + (l.Error != null ? " | ERROR " + l.Error : ""));
                lines.Add((d.A.S, l));
            }
            // as the add-in: a spacer line per driven shaft, after its drives
            foreach (var s in drives.SelectMany(d => d.Circles ?? new System.Collections.Generic.List<PitchCircle> { d.A, d.B }).Select(c => c.S).Distinct().Where(s => s.ShaftBore == null))
                lines.Add((s, cards.ShaftSpacerLine(s)));
            foreach (var g in lines.GroupBy(x => x.s))
            {
                var s = g.Key;
                Console.WriteLine(s == null ? "no stack:" : $"stack: {s.Holes.Count} holes, {string.Join("/", s.Holes.Select(h => $"{h.R * 20:0.##}").Distinct())} mm");
                foreach (var (_, l) in g)
                    Console.WriteLine($"   [{l.Kind}] {l.Title} | {l.Note} | {string.Join(", ", l.Pills.Select(p => p.Label + "=" + p.Value))}" + (l.Error != null ? " | ERROR " + l.Error : ""));
            }
            if (demo && args.Length > 2 && args[2] == "twin")   // the 3-pulley group as REV DUO pulleys (two ends each)
            {
                var d = drives.First(x => x.Kind == "pulleys");
                var prof = Core.BeltProfiles.First(x => x.Name == d.Type);
                int plate = d.A.Plate > 0 ? d.A.Plate : d.A.S.Plates()[0][0].Plate;
                var rims = d.Circles.Select(c => core.DriveRim(c, plate)).ToList();
                var libs = d.Teeth.Select(z => core.LibraryPulleys(prof, z, "5mm hex").FirstOrDefault() is Part pp ? core.Lib.AbsPath(pp) : null).ToList();
                Console.WriteLine("twin libs: " + string.Join(", ", libs.Select(x => x == null ? "none" : System.IO.Path.GetFileName(x))));
                core.CommitPulleys(rims, prof, d.Teeth, rims.Select(_ => Core.Bores.First(x => x.Name == "5mm hex")).ToList(), 9, libs, d.LengthMm);
                var revs = def.Occurrences.Cast<ComponentOccurrence>().Where(x => x.Name.StartsWith("REV-41")).ToList();
                foreach (var ro in revs)
                {
                    var rb = ro.RangeBox;
                    Console.WriteLine($"   occ {ro.Name}: {rb.MinPoint.X * 10:0.#},{rb.MinPoint.Y * 10:0.#},{rb.MinPoint.Z * 10:0.#} .. {rb.MaxPoint.X * 10:0.#},{rb.MaxPoint.Y * 10:0.#},{rb.MaxPoint.Z * 10:0.#} mm");
                }
                for (int i = 0; i + 1 < revs.Count; i += 2)
                {
                    var s1 = app.TransientObjects.CreateObjectCollection(); s1.Add(revs[i]);
                    var s2 = app.TransientObjects.CreateObjectCollection(); s2.Add(revs[i + 1]);
                    var res = def.AnalyzeInterference(s1, s2);
                    Console.WriteLine($"   {revs[i].Name} vs {revs[i + 1].Name}: overlap {Enumerable.Range(1, res.Count).Sum(k => res[k].Volume) * 1000:0.#} mm3");
                }
                Console.WriteLine($"constraints {def.Constraints.Count}, unhealthy {def.Constraints.Cast<AssemblyConstraint>().Count(c => c.HealthStatus != HealthStatusEnum.kUpToDateHealth)}");
                var view = asm.Views[1];
                var cam = view.Camera;
                cam.Target = tg.CreatePoint(20, 10.5, 1.5); cam.Eye = tg.CreatePoint(20, -20, 31.5); cam.UpVector = tg.CreateUnitVector(0, 1, 0);
                cam.Perspective = false; cam.SetExtents(18, 11.25); cam.Apply(); view.Update();
                view.SaveAsBitmap(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test", "demo_twin.png"), 1200, 750);
            }
            if (args.Length > 2 && args[2] == "preview")
                foreach (var (_, l) in lines.Where(x => x.l.Error == null))
                {
                    Console.WriteLine($"preview [{l.Kind}] {l.Title}");
                    try
                    {
                        var items = l.Preview?.Invoke();
                        if (items == null) { Console.WriteLine("   (nothing)"); continue; }
                        foreach (var (path, pm) in items)
                        {
                            var bs = core.BodiesOf(path).Cast<SurfaceBody>().ToList();
                            var copy = app.TransientBRep.Copy(bs[0]);
                            app.TransientBRep.Transform(copy, pm);
                            var rb = copy.RangeBox;
                            Console.WriteLine($"   {System.IO.Path.GetFileName(path)}: {rb.MinPoint.X * 10:0.#},{rb.MinPoint.Y * 10:0.#},{rb.MinPoint.Z * 10:0.#} .. {rb.MaxPoint.X * 10:0.#},{rb.MaxPoint.Y * 10:0.#},{rb.MaxPoint.Z * 10:0.#} mm");
                        }
                    }
                    catch (Exception e) { Console.WriteLine("   PREVIEW FAIL " + e); }
                }
            if (args.Length > 2 && args[2] == "commit")
            {
                int n0 = def.Occurrences.Count, ok = 0, fails = 0;
                if (args.Length > 3 && args[3] != "standoffs") lines = lines.Where(x => x.l.Kind == args[3]).Take(2).ToList();   // e.g. only "bolt"
                sw.Restart();
                core.OneUndo("Shaper: auto-assemble", () =>
                {
                    foreach (var (_, l) in lines.Where(x => x.l.Commit != null && x.l.Error == null))
                        try { Console.WriteLine("   done: " + l.Commit()); ok++; } catch (Exception e) { Console.WriteLine($"   FAIL {l.Title}: " + (fails++ == 0 ? e.ToString() : e.Message)); }
                    foreach (var (_, l) in lines.Where(x => x.l.AfterAll != null))   // as the add-in: gears clock after everything
                        try { l.AfterAll(); Console.WriteLine("   after: " + l.Title); } catch (Exception e) { Console.WriteLine($"   AFTER FAIL {l.Title}: {e.Message}"); }
                });
                var after = core.FindStacks();
                Console.WriteLine($"inserted {ok} lines, {def.Occurrences.Count - n0} occurrences in {sw.Elapsed.TotalSeconds:0.0} s; stacks left empty: {after.Count(s => !s.Filled)}, drives left: {core.FindDrives(after).Count}");
                int bad = def.Constraints.Cast<AssemblyConstraint>().Count(c => c.HealthStatus != HealthStatusEnum.kUpToDateHealth);
                foreach (ComponentOccurrence occ in def.Occurrences)
                    if (occ.Name.IndexOf("motor", StringComparison.OrdinalIgnoreCase) >= 0 || occ.Name.StartsWith("REV-21") || occ.Name.StartsWith("Neo"))
                    {
                        var rb = occ.RangeBox;
                        Console.WriteLine($"   {occ.Name}: box {rb.MinPoint.X * 10:0.#},{rb.MinPoint.Y * 10:0.#},{rb.MinPoint.Z * 10:0.#} .. {rb.MaxPoint.X * 10:0.#},{rb.MaxPoint.Y * 10:0.#},{rb.MaxPoint.Z * 10:0.#} mm");
                    }
                Console.WriteLine($"constraints {def.Constraints.Count}, unhealthy {bad}");
                var ov = core.Overlaps(n0);   // the add-in's own check after Enter
                Console.WriteLine($"Core.Overlaps: {ov.Count}");
                foreach (var ovl in ov.Take(20)) Console.WriteLine("   CORE " + ovl);
                {   // overlaps, except threaded parts (threads aren't modeled, so a screw always overlaps its hole)
                    var everything = app.TransientObjects.CreateObjectCollection();
                    foreach (ComponentOccurrence occ in def.Occurrences) everything.Add(occ);
                    static bool Threaded(string n) => System.Text.RegularExpressions.Regex.IsMatch(n, "screw|nut|bolt|button head|motor|neo", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var hits = new System.Collections.Generic.List<InterferenceResult>();
                    try
                    {
                        hits = def.AnalyzeInterference(everything).Cast<InterferenceResult>()
                            .Where(r => !Threaded(r.OccurrenceOne.Name) && !Threaded(r.OccurrenceTwo.Name) && r.Volume * 1000 > 0.5).ToList();
                    }
                    catch (Exception e) { Console.WriteLine("overlap check failed: " + e.Message); }
                    Console.WriteLine($"overlaps over 0.5 mm3 (not screws): {hits.Count}");
                    foreach (var r in hits.Take(40)) Console.WriteLine($"   OVERLAP {r.OccurrenceOne.Name} x {r.OccurrenceTwo.Name}: {r.Volume * 1000:0.#} mm3");
                }
                if (demo)
                {
                    foreach (ComponentOccurrence occ in def.Occurrences)
                    {
                        var rb = occ.RangeBox;
                        Console.WriteLine($"   occ {occ.Name}: {rb.MinPoint.X * 10:0.#},{rb.MinPoint.Y * 10:0.#},{rb.MinPoint.Z * 10:0.#} .. {rb.MaxPoint.X * 10:0.#},{rb.MaxPoint.Y * 10:0.#},{rb.MaxPoint.Z * 10:0.#} mm");
                        if (occ.Name.IndexOf("nut", StringComparison.OrdinalIgnoreCase) >= 0)   // which face is on the plate
                            foreach (SurfaceBody sb in occ.SurfaceBodies)
                                foreach (Face f in sb.Faces)
                                    if (f.SurfaceType == SurfaceTypeEnum.kPlaneSurface)
                                        Console.WriteLine($"      plane z {f.PointOnFace.Z * 10:0.##} mm, area {f.Evaluator.Area * 100:0.#} mm2");
                    }
                    // pictures of the result, for checking placement by eye: back plate hidden, camera set
                    // explicitly (orientation presets saved the same image each time), mm coordinates
                    string pics = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper-test");
                    System.IO.Directory.CreateDirectory(pics);
                    foreach (ComponentOccurrence occ in def.Occurrences) if (occ.Name.StartsWith("Demo_BackPlate")) occ.Visible = false;
                    var view = asm.Views[1];
                    void Pic(string name, double tx, double ty, double tz, double ex, double ey, double ez, double size)
                    {
                        var cam = view.Camera;
                        cam.Target = tg.CreatePoint(tx / 10, ty / 10, tz / 10);
                        cam.Eye = tg.CreatePoint((tx + ex) / 10, (ty + ey) / 10, (tz + ez) / 10);
                        cam.UpVector = tg.CreateUnitVector(0, 1, 0);
                        cam.Perspective = false;
                        cam.SetExtents(size / 10, size * 0.625 / 10);
                        cam.Apply();
                        view.Update();
                        view.SaveAsBitmap(System.IO.Path.Combine(pics, $"demo_{name}.png"), 1200, 750);
                    }
                    Pic("all", 180, 75, 30, 300, -400, 500, 420);
                    Pic("htd", 180, 35, 15, 0, -300, 300, 160);
                    Pic("gt2", 200, 105, 15, 0, -300, 300, 180);
                    Pic("gears", 75, 75, 15, 0, -300, 300, 140);
                    Pic("bolt", 15, 15, 30, 0, -400, 0, 110);
                    Pic("motor", 310, 75, -40, 300, -300, -300, 260);
                }
            }
            return 0;
        }
        finally
        {
            asm.Close(true);   // scratch: never saved (the demo is saved before this and left untouched)
            try { before?.Activate(); } catch (Exception) { }
        }
    }
}

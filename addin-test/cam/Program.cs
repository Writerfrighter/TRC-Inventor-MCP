// The toolpath check has to refuse a program that would ruin the part; Inventor CAM calls those "valid" too.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NetTopologySuite.Geometries;
using ShaperAddIn;

int bad = 0;
void Is(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) bad++; }

// 50 x 30 x 3 plate with a 10 mm hole at (20, 15) and a 4.5 mm screw hole at (40, 15). Stock: 50.8 x 38.1.
const double Ox = -0.4, Oy = -4.05, T = 3;
var plate = new CamPlate { Outer = (Polygon)Pockets.F.ToGeometry(new Envelope(0, 50, 0, 30)), Thickness = T };
void Hole(double x, double y, double d) => plate.Holes.Add(new CamHole { Diameter = d, Centre = new Coordinate(x, y), Shape = Pockets.Disk(x, y, d / 2, 64) });
Hole(20, 15, 10); Hole(40, 15, 4.5);

// A toolpath stream in Inventor CAM's format, in stock coordinates.
byte[] Stream(Action<BinaryWriter> moves) { var m = new MemoryStream(); var w = new BinaryWriter(m); w.Write((byte)1); moves(w); w.Write((byte)0x0b); return m.ToArray(); }
void D(BinaryWriter w, double x, double y, double z) { w.Write((byte)'d'); w.Write((float)(x - Ox)); w.Write((float)(y - Oy)); w.Write((float)z); w.Write(1); }
void Turn(BinaryWriter w, double x, double y, double cx, double cy) { w.Write((byte)'p'); foreach (var v in new[] { x - Ox, y - Oy, cx - Ox, cy - Oy }) w.Write((float)v); }
void Ring(BinaryWriter w, double x, double y, double r, double z) { D(w, x + r, y, 5); D(w, x + r, y, z); Turn(w, x + r, y, x, y); D(w, x + r, y, 5); }
List<CoordinateZ> Holes(double big, double z = -3.8) => Cam.Path(Stream(w => { Ring(w, 20, 15, big, z); Ring(w, 40, 15, 2.25 - 1.5875, z); }));
List<CoordinateZ> Outline(double off, double z = -3.8) => Cam.Path(Stream(w =>
{
    D(w, -off, -off, 5);
    foreach (var (x, y) in new[] { (-off, -off), (50 + off, -off), (50 + off, 30 + off), (-off, 30 + off), (-off, -off) }) D(w, x, y, z);
}));
List<CoordinateZ> Drill(double x, double z = -3.8) => Cam.Path(Stream(w => { D(w, x, 15, 5); D(w, x, 15, z); D(w, x, 15, 5); }));

const double R = 1.5875;
var r = CamRecipe.Aluminum;
var good = Cam.Check(plate, Drill(40), Holes(5 - R), Outline(R), r);
Is(good.Problem == null && good.Notes.Count == 0, $"a correct program passes ({good.Problem}{string.Join("; ", good.Notes ?? new())})");
void Refused(string what, string why, List<CoordinateZ> d, List<CoordinateZ> h, List<CoordinateZ> o) { var c = Cam.Check(plate, d, h, o, r); Is(c.Problem?.Contains(why) == true, $"refused: {what} ({c.Problem})"); }
Refused("outline on the wrong side", "outline toolpath cuts", Drill(40), Holes(5 - R), Outline(-R));
Refused("hole cut 1 mm too big", "holes toolpath cuts", Drill(40), Holes(5.5 - R), Outline(R));
Refused("outline not through", "outline isn't cut through", Drill(40), Holes(5 - R), Outline(R, -2.5));
Refused("holes not through", "holes aren't cut through", Drill(40), Holes(5 - R, -2.5), Outline(R));
Refused("drill off centre", "isn't on a hole's centre", Drill(41), Holes(5 - R), Outline(R));
Refused("drill missing", "isn't drilled through", null, Holes(5 - R), Outline(R));
Refused("5 mm into the table", "5.0 mm below", Drill(40), Holes(5 - R, -8), Outline(R));
try { Cam.Path(new byte[] { 1, 0x7a, 0, 0 }); Is(false, "unknown record refused"); } catch (InvalidDataException) { Is(true, "unknown record refused"); }
foreach (var len in new[] { -9, 1000 })
    try { Cam.Path(new byte[] { 1, 0xcb }.Concat(BitConverter.GetBytes(len)).ToArray()); Is(false, $"record length {len} refused"); }
    catch (InvalidDataException) { Is(true, $"record length {len} refused"); }

Hole(5, 5, 2.5);
Is(Cam.Check(plate, Drill(40), Holes(5 - R), Outline(R), r) is (null, { Count: 1 }), "a hole smaller than the bit is reported");

plate.Holes[1] = new CamHole { Diameter = 4, Centre = new Coordinate(40, 15), Shape = Pockets.Disk(40, 15, 2, 64) };
var pilot = Cam.Check(plate, Drill(40), Cam.Path(Stream(w => Ring(w, 20, 15, 5 - R, -3.8))), Outline(R), r);
Is(pilot.Problem == null && pilot.Notes[0].Contains("pilot"), "a 4 mm hole is reported as only a pilot hole");

foreach (var (recipe, names) in new[] { (CamRecipe.Aluminum, "Drill1,holes,outline"), (CamRecipe.Poly, "poly-pickup-drill,poly-holes,poly-outline") })
{
    CamPicks Picks(bool holes) => new() { Context = "Q1RY", Body = 1, Refs = { ("a", "Unknown"), ("b", "Edge"), ("c", "Edge") }, Outline = { 2 }, Holes = holes ? new() { new() { 3 } } : new(), Drill = holes ? new() { (3, new double[] { 1, 2, 3 }) } : new() };
    string xml = Encoding.UTF8.GetString(Cam.Program(recipe, Picks(true), "It's a <plate>", 3.175, out var ops));
    Is(string.Join(",", ops.Values) == names, $"{recipe.Name}: {string.Join(",", ops.Values)}");
    Is(Cam.HasProgram(Encoding.UTF8.GetBytes(xml)) && xml.Contains("'Its a plate'") && !xml.Contains("<suppress"), $"{recipe.Name}: program written");
    Cam.Program(recipe, Picks(false), "x", 3, out ops);
    Is(ops.Count == 1, $"{recipe.Name}: a plate without holes only gets the outline");
}
Is(!Cam.HasProgram(null), "no CAM data, no program");
Is(CamRecipe.For("Aluminum 6061") == CamRecipe.Aluminum && CamRecipe.For("Polycarbonate, Clear") == CamRecipe.Poly, "the material picks the program");
Is(new[] { "Steel", "Generic", "Polyethylene, High Density", "Acetal Resin, White" }.All(m => CamRecipe.For(m) == null), "other materials get none");
Console.WriteLine(bad == 0 ? "All CAM checks passed." : $"{bad} FAILED");
return bad;

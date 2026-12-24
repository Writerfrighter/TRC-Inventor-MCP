// Self-check for names, the sub-part filter, search and the calculator, against the library folder given,
// or without one against a small sample (SampleLibrary.cs), as CI does.
using System;
using System.Diagnostics;
using System.Linq;
using ShaperAddIn;

var root = args.Length > 0 ? args[0] : SampleLibrary.Create();
var sw = Stopwatch.StartNew();
var lib = new Library(root, System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shaper_names_test.json"));
lib.Parts = lib.Scan();
Console.WriteLine($"scan {sw.Elapsed.TotalSeconds:0.0}s, {lib.Parts.Count} parts, {lib.Parts.Count(p => !p.component)} shown");
string T(string rel) => lib.Parts.First(p => p.path.EndsWith(rel, StringComparison.OrdinalIgnoreCase)).Title;
bool Hidden(string rel) => lib.Parts.First(p => p.path.EndsWith(rel, StringComparison.OrdinalIgnoreCase)).component;
void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) Environment.ExitCode = 1; }
Check(Calc.FreeRpm("NEO Brushless Motor V1.1") == 5676 && Calc.FreeRpm("NEO 550") == 11000 && Calc.FreeRpm("REV-21-1652 NEO Vortex") == 6784, "free rpm of NEO, NEO 550, Vortex");
Check(Calc.FreeRpm("Yellow Jacket Planetary Motor, 19.2:1") == 6000 / 19.2 && Calc.FreeRpm("5203 Series, 312 RPM") == 312 && Calc.FreeRpm("Bracket") == null, "free rpm of goBILDA motors; none for a bracket");
Check(T(@"1611-0514-0006.ipt") == "Flanged Ball Bearing, 6 mm ID x 14 mm OD, 5 mm thick", T(@"1611-0514-0006.ipt"));
Check(T(@"2800-0004-0010.ipt") == "M4 Socket Head Screw, 10 mm", T(@"2800-0004-0010.ipt"));
Check(T(@"2106-4008-0400.ipt") == "8 mm REX Shaft, 40 mm", T(@"2106-4008-0400.ipt"));
Check(T(@"1501-0006-0050.ipt") == "M4 Standoff, 6 mm OD, 5 mm", T(@"1501-0006-0050.ipt"));
Check(T(@"Neo_motor_REV-21-1650.ipt") == "Neo motor", T(@"Neo_motor_REV-21-1650.ipt"));
Check(T(@"REV\REV-41-1305.ipt") == "15mm Plastic 90 Degree Bracket", T(@"REV\REV-41-1305.ipt"));
Check(lib.Search("90 degree bracket").Any(p => p.sku == "REV-41-1305"), "'90 degree bracket' finds REV-41-1305");
string F(double d, string sys) => string.Join(",", Fasteners.Fits(d, sys).Select(f => f.Thread.Name + (f.Tapped ? "(t)" : "")));
Check(F(5.1, "inch").StartsWith("#10-24 UNC,#10-32 UNF,"), "#10 clearance: " + F(5.1, "inch"));
Check(F(4.04, "inch").StartsWith("#6-32 UNC,#10-32 UNF(t)"), "#21 drill: " + F(4.04, "inch"));
Check(F(3.8, "inch").StartsWith("#6-32 UNC,#10-24 UNC(t)"), "#25 drill: " + F(3.8, "inch"));
Check(F(3.4, "metric").StartsWith("M3,"), "M3 clearance: " + F(3.4, "metric"));
ThreadSpec Th(string n) => Fasteners.Metric.Concat(Fasteners.Inch).First(t => t.Name == n);
Check(Fasteners.Names("10-24 UNC", Th("#10-24 UNC")) && !Fasteners.Names("10-24 UNC", Th("#10-32 UNF")), "tap 10-24 UNC");
Check(Fasteners.Names("10-32 UNF", Th("#10-32 UNF")), "tap 10-32 UNF");
Check(Fasteners.Names("#10", Th("#10-24 UNC")) && Fasteners.Names("#10", Th("#10-32 UNF")) && !Fasteners.Names("#10", Th("1/4-20 UNC")), "clearance #10");
Check(Fasteners.Names("M5x0.8", Th("M5")) && Fasteners.Names("M3", Th("M3")) && !Fasteners.Names("M3", Th("M4")), "metric specs");
string Tap(double tap, double clear, string sys) => Fasteners.TapFor(tap, clear, sys)?.Name ?? "none";
Check(Tap(3.797, 5.11, "inch") == "#10-24 UNC" && Tap(4.04, 5.11, "inch") == "#10-32 UNF" && Tap(5.105, 6.53, "inch") == "1/4-20 UNC" && Tap(4.2, 5.5, "metric") == "M5", "a tap drill under a clearance hole is tapped");
Check(Tap(4.3, 5.5, "metric") == "none" && Tap(5.11, 5.11, "inch") == "none" && Tap(5.11, 3.797, "inch") == "none" && Tap(2.5, 6.5, "metric") == "none", "two clearance holes, or the wrong way round, aren't");
Check(Fasteners.StandoffTap(38.1, Th("#10-24 UNC")) == (12.7, false) && Fasteners.StandoffTap(20, Th("#10-24 UNC")) == (10, true), "standoff thread depth");
Check(Fasteners.StandoffFits(12, Th("#10-24 UNC")) && !Fasteners.StandoffFits(11, Th("#10-24 UNC")), "a short gap has no room for a standoff");
Check(Fasteners.Tap(Th("M4")) == ("ISO Metric profile", "M4x0.7", "6H") && Fasteners.Tap(Th("#10-32 UNF")).Name == "10-32 UNF", "thread names for Inventor");
Check(Fasteners.Names("1/4", Th("1/4-20 UNC")) && !Fasteners.Names("#4", Th("1/4-20 UNC")), "1/4 vs #4");
Check(Hidden(@"REV\A.ipt"), "REV\\A.ipt hidden");
Check(Hidden(@"Gobilda\3626-0014-0072\Tire.ipt"), "goBILDA wheel tire hidden");
Check(!Hidden(@"Gobilda\1611-0514-0006\1611-0514-0006.ipt"), "1611 bearing shown");
Check(!Hidden(@"PCM.ipt"), "PCM shown");
Check(lib.Search("6mm bearing").Any(p => p.sku == "1611-0514-0006"), "'6mm bearing' finds 1611-0514-0006");
Check(lib.Search("rex shaft 40").Any(p => p.sku == "2106-4008-0400"), "'rex shaft 40' finds 2106-4008-0400");
Check(lib.Search("m4 screw 10").Any(p => p.sku == "2800-0004-0010"), "'m4 screw 10' finds 2800-0004-0010");
// what people type -> a word of the first result
foreach (var (query, first) in new[] { ("kraken x60", "WCP-0940"), ("wcp0940", "WCP-0940"), ("211650", "REV-21-1650"), ("pdh", "REV-11-1850"),
    ("control hub", "REV-31-1595"), ("312 rpm", "19.2:1"), ("yellowjacket", "Yellow Jacket"), ("1/2\" hex bearing", "217-3875"), ("0.5 hex bearing", "217-3875"),
    ("1/2 hex shaft", "Hex 500"), ("4 inch wheel", "4 in Wheel"), ("4\" wheel", "4 in Wheel"), ("36 tooth pulley", "36T"), ("gt2 pulley", "GT2 2mm Pulley"),
    ("uchannel", "Channel"), ("bearings", "Bearing"), ("nyloc", "Nyloc"), ("krakn", "Kraken"), ("sproket", "Sprocket"), ("mecanun", "Mecanum") })
{
    var hit = lib.Search(query).FirstOrDefault();
    Check(hit != null && !lib.ClosestOnly && (hit.Title + " " + hit.sku).Contains(first), $"'{query}' -> {hit?.Title} {hit?.sku}");
}
Check(lib.Search("m4x10 screw").Take(2).All(p => p.Title.EndsWith("Screw, 10 mm")), "'m4x10 screw' finds the 10 mm M4 screws");
Check(lib.Search("neo vortex").Count > 0 && lib.ClosestOnly, "'neo vortex' (not in the library) offers the closest");
Check(lib.Search("zzqqx").Count == 0 && lib.Search("99999").Count == 0, "nonsense finds nothing");
foreach (var (n, want) in new[] { ("36t x 9mm Wide Aluminum Pulley (GT2 3mm, 1/2\" Hex Bore)", ("GT2 3mm", 36)),
    ("5mm HTD Pitch Aluminum Hub Mount Timing Belt Pulley (14mm Bore, 24 Tooth)", ("HTD 5mm", 24)),
    ("12 Tooth GT2 3mm Pitch Pulley", ("GT2 3mm", 12)), ("Pulley_GT2_3mm_15T_8mm REX", ("GT2 3mm", 15)) })
    Check(Calc.PulleySize(n) == want, $"pulley size: {n}");
Check(Math.Abs(Calc.GearCenter(18, 36, "20 DP") - 34.29) < 1e-9 && Math.Abs(Calc.GearCenter(18, 36, "Module 1.5") - 40.5) < 1e-9, "gear centers");
Console.WriteLine("--- library pulleys by belt type");
foreach (var g in lib.OfType("pulley").Select(p => Calc.PulleySize(p.name.Replace('_', ' ') + " " + p.Title)).Where(x => x != null)
    .GroupBy(x => x.Value.Type).OrderBy(g => g.Key))
    Console.WriteLine($"  {g.Key}: {string.Join(" ", g.Select(x => x.Value.Teeth).Distinct().OrderBy(z => z))}");
Console.WriteLine("  unmatched: " + string.Join(" | ", lib.OfType("pulley").Where(p => Calc.PulleySize(p.name.Replace('_', ' ') + " " + p.Title) == null).Select(p => p.Title).Take(15)));
Console.WriteLine("--- shown parts named only by SKU, by vendor");
var bare = lib.Parts.Where(p => !p.component && p.Title == p.sku).ToList();
foreach (var g in bare.GroupBy(p => p.vendor).OrderByDescending(g => g.Count()).Take(12)) Console.WriteLine($"  {g.Key}: {g.Count()}");
Console.WriteLine("--- goBILDA series without a name rule (shown parts)");
foreach (var g in lib.Parts.Where(p => !p.component && p.vendor == "Gobilda" && System.Text.RegularExpressions.Regex.IsMatch(p.sku, @"^\d{4}-\d{4}-\d{4}$") && p.Title == p.sku)
    .GroupBy(p => p.sku[..4]).OrderByDescending(g => g.Count())) Console.Write($"{g.Key}({g.Count()}) ");
Console.WriteLine();
Console.WriteLine("--- REV SKUs needing names");
Console.WriteLine(string.Join(" ", bare.Where(p => p.sku.StartsWith("REV-")).Select(p => p.sku).Distinct().OrderBy(x => x)));
if (args.Length > 1) System.IO.File.WriteAllLines(args[1], bare.Select(p => $"{p.vendor}\t{p.sku}\t{p.path}"));   // full list for naming work
return;
Console.WriteLine("--- sample of shown titles");
var rnd = new Random(4);
foreach (var p in lib.Parts.Where(p => !p.component).OrderBy(_ => rnd.Next()).Take(40)) Console.WriteLine($"  {p.Title,-60} | {p.path}");

// Human-readable part names. goBILDA SKUs encode the product (series-AAAA-BBBB), so most of
// the goBILDA library gets a real name from the SKU alone; everything else gets a cleaned-up
// file name, plus the measured size for bearings and shafts.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShaperAddIn
{
    static partial class Names
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static string Mm(int tenths) => (tenths / 10.0).ToString("0.#", Inv);

        static readonly Dictionary<int, string> Ratios = new()
        {
            [1] = "1:1", [3] = "3.7:1", [5] = "5.2:1", [14] = "13.7:1", [19] = "19.2:1", [27] = "26.9:1",
            [51] = "50.9:1", [71] = "71.2:1", [100] = "99.5:1", [139] = "139:1", [188] = "188:1",
        };

        // Output speeds as goBILDA lists them, so "312 rpm" finds the 19.2:1 motors.
        static readonly Dictionary<int, int> Rpms = new()
        {
            [1] = 6000, [3] = 1620, [5] = 1150, [14] = 435, [19] = 312, [27] = 223, [51] = 117, [71] = 84, [100] = 60, [139] = 43, [188] = 30,
        };

        public static string Rpm(string sku) =>
            Regex.Match(sku ?? "", @"^520[234]-\d{4}-(\d{4})$") is { Success: true } m && Rpms.TryGetValue(int.Parse(m.Groups[1].Value, Inv), out var r) ? $"{r} rpm" : "";

        // series -> name from the two number groups (a = middle, b = last). Series names from
        // goBILDA's own parts lists; the groups' meaning from their SKUs (e.g. 2106-4008-0400 is a
        // 40 mm 8 mm REX shaft, 1611-0514-0006 a 6 mm ID x 14 mm OD x 5 mm flanged bearing).
        static readonly Dictionary<string, Func<int, int, string>> GoBilda = new()
        {
            ["1101"] = (a, b) => $"U-Beam, {b} mm",
            ["1112"] = (a, b) => $"Low-Side L-Channel, {b} mm",
            ["1120"] = (a, b) => $"U-Channel, {b} mm",
            ["1121"] = (a, b) => $"Low-Side U-Channel, {b} mm",
            ["1143"] = (a, b) => $"Mini Low-Side U-Channel, {b} mm",
            ["1116"] = (a, b) => "Grid Plate",
            ["1117"] = (a, b) => "Polycarbonate Grid Plate",
            ["1126"] = (a, b) => "Steel Flat Bracket",
            ["1201"] = (a, b) => "Quad Block Pattern Mount",
            ["1205"] = (a, b) => "Dual Block Mount",
            ["1209"] = (a, b) => "Battery Mount",
            ["1309"] = (a, b) => "Sonic Hub" + Bore(b),
            ["1310"] = (a, b) => "Hyper Hub" + Bore(b),
            ["1501"] = (a, b) => $"M4 Standoff, {a} mm OD, {Mm(b)} mm",
            ["1502"] = (a, b) => $"4 mm ID Spacer, {a} mm OD, {Mm(b)} mm",
            ["1505"] = (a, b) => $"Pattern Spacer, {Mm(b)} mm",
            ["1522"] = (a, b) => $"8 mm ID Spacer, {Mm(b)} mm",
            ["1526"] = (a, b) => $"Plastic Pattern Spacer, {Mm(b)} mm",
            ["1600"] = (a, b) => $"Ball Bearing, {b} mm ID x {a % 100} mm OD, {a / 100} mm thick",   // 1600-0722-0008: 8 x 22 x 7
            ["1602"] = (a, b) => "Pillow Block" + Bore(b),
            ["1611"] = (a, b) => $"Flanged Ball Bearing, {(b >= 4000 ? $"{b % 100} mm REX" : $"{b} mm")} ID x {a % 100} mm OD, {a / 100} mm thick",
            ["1613"] = (a, b) => "Thrust Bearing" + Bore(b),
            ["1802"] = (a, b) => "Servo Frame",
            ["1900"] = (a, b) => "Servo Arm",
            ["2000"] = (a, b) => "Servo",
            ["2100"] = (a, b) => $"{a} mm Stainless Shaft, {b} mm",
            ["2102"] = (a, b) => $"{a} mm Stainless REX Shaft, {b} mm",
            ["2106"] = (a, b) => $"8 mm REX Shaft, {Mm(b)} mm",
            ["2110"] = (a, b) => "Hub-Shaft",
            ["2302"] = (a, b) => $"Hub-Mount Gear, {b}T",
            ["2320"] = (a, b) => $"Steel Miter Gear, {b}T",
            ["2322"] = (a, b) => $"Pinion Gear, {b}T" + Bore(a),
            ["2800"] = (a, b) => $"M{a} Socket Head Screw, {b} mm",
            ["2801"] = (a, b) => $"M{a} Washer",
            ["2802"] = (a, b) => $"M{a} Button Head Screw, {b} mm",
            ["2807"] = (a, b) => $"Shim, {(b / 1000.0).ToString("0.###", Inv)} mm",
            ["2812"] = (a, b) => $"M{a} Nylock Nut",
            ["2815"] = (a, b) => $"Thread-Forming Screw, {b} mm",
            ["2909"] = (a, b) => $"Zip Tie, {b} mm",
            ["2910"] = (a, b) => "Clamping Collar" + Bore(b),
            ["3100"] = (a, b) => "12V NiMH Battery",
            ["3302"] = (a, b) => $"Clamping Sprocket, {b}T",
            ["3307"] = (a, b) => $"Set-Screw Sprocket, {b}T",
            ["3309"] = (a, b) => $"Plastic Chain, {b} links",
            ["3310"] = (a, b) => $"Hub-Mount Sprocket, {b}T",
            ["3311"] = (a, b) => $"Acetal Hub-Mount Sprocket, {b}T" + Bore(a),
            ["3422"] = (a, b) => $"GT2 2mm Pulley, {b}T",   // goBILDA GT2 is 2 mm pitch
            ["3423"] = (a, b) => $"GT2 2mm Timing Belt, {b} mm",
            ["3613"] = (a, b) => $"Gecko Wheel, {b} mm",
            ["3615"] = (a, b) => $"Boot Wheel, {b} mm",
            ["3618"] = (a, b) => "Intake Roller Wheel",
            ["3624"] = (a, b) => $"Omni Wheel, {b} mm",
            ["3625"] = (a, b) => $"Mecanum Wheel, {b} mm",
            ["3626"] = (a, b) => $"Traction Wheel, {b} mm",
            ["3628"] = (a, b) => $"Flywheel, {b} mm",
            ["4007"] = (a, b) => "Hyper Coupler",
            ["5202"] = (a, b) => "Yellow Jacket Motor" + Ratio(b),
            ["5203"] = (a, b) => "Yellow Jacket Planetary Motor" + Ratio(b),
            ["5204"] = (a, b) => "Yellow Jacket Motor" + Ratio(b),
        };

        // goBILDA bore codes: 4008 = 8 mm REX, 0008 = 8 mm, 0006 = 6 mm …
        static string Bore(int code) =>
            code >= 4000 && code < 5000 ? $" ({code % 100} mm REX)" : code > 0 && code < 40 ? $" ({code} mm)" : "";

        static string Ratio(int b) => Ratios.TryGetValue(b, out var r) ? $", {r}" : "";

        // A COTS pulley's or gear's bore, named as Core.Bores names it ("1/2\" hex", "8mm REX", ...):
        // from its name, else the vendor's system (REV-41 = DUO 5 mm hex, goBILDA = 8 mm REX,
        // WCP / VEX 217- / AndyMark = 1/2" hex). Null when it can't tell.
        public static string Bore(Part p)
        {
            string n = (System.IO.Path.GetFileNameWithoutExtension(p.path ?? "") + " " + p.Title).ToLowerInvariant().Replace('_', ' ');
            if (n.Contains("rex")) return "8mm REX";
            if (Regex.IsMatch(n, @"spline|falcon|kraken|neo\b")) return "spline";
            if (Regex.IsMatch(n, @"3/8|3-8|\.375|0 375")) return "3/8\" hex";
            if (Regex.IsMatch(n, @"1/2|1-2|\bhalf\b|\.5\s*(in\s*)?hex|0 500|\b500\b|thunderhex|1/2in")) return "1/2\" hex";
            if (Regex.IsMatch(n, @"5\s*mm\s*hex")) return "5mm hex";
            if (Regex.IsMatch(n, @"\brev-41-|\brev 41 ")) return "5mm hex";
            if (Regex.IsMatch(n, @"pitsco|tetrix")) return "TETRIX";   // FTC TETRIX hubs: fits no FRC or REX shaft
            if (Sku.IsMatch(System.IO.Path.GetFileNameWithoutExtension(p.path ?? "").Split(' ')[0])) return "8mm REX";   // goBILDA SKU
            if (Regex.IsMatch(n, @"\b217-|\bwcp|\bam-\d")) return "1/2\" hex";
            return null;
        }

        public static string Profile(Part p)
        {
            var b = p.dims.box;
            double a = b[0], c = b[1];
            if (Math.Abs(a - 7.0) < 0.2 && Math.Abs(c - 8.0) < 0.2) return "8 mm REX";   // before hex: 7 x 8 also looks like a hex
            if (a > 0 && (Math.Abs(c / a - 1.1547) < 0.03 || Math.Abs(c / a - 1.077) < 0.03))  // hex: corners/flats
            {
                foreach (var (mm, name) in new[] { (12.7, "1/2\" hex"), (9.525, "3/8\" hex"), (5.0, "5 mm hex"), (8.0, "8 mm hex") })
                    if (Math.Abs(a - mm) < 0.35) return name;
                return $"{a:0.##} mm hex";
            }
            if (Math.Abs(c - a) < 0.05) return $"{a:0.##} mm round";
            return $"{a:0.##} x {c:0.##}";
        }

        static readonly Regex Sku = new(@"^(\d{4})-(\d{4})-(\d{4})$");
        static readonly Regex Junk = new(
            @"\((\d+)\)|\bRev\s*\d+\b|_Public|\.stp|\.step|-REV\d|\bSTEP\b|\bassembly\b|_MIR|\bnewVer\b|\bv\d+(_\d+)?\b",
            RegexOptions.IgnoreCase);

        // Team overrides: "<file name without extension, or SKU>,<name>" lines (a SKU key applies where the file name is just that SKU) in shaper_names.csv at the library root.
        public static void LoadOverrides(string root)
        {
            string f = Path.Combine(root ?? "", "shaper_names.csv");
            if (!File.Exists(f)) return;
            foreach (var line in File.ReadAllLines(f))
            {
                int i = line.IndexOf(',');
                if (i > 0 && !line.StartsWith('#') && line[(i + 1)..].Trim().Length > 0)
                    Known[line[..i].Trim()] = line[(i + 1)..].Trim().Trim('"');
            }
        }

        public static string Title(Part p)
        {
            string name = Known.TryGetValue(p.name, out var k) ? k : FromSku(p) ?? Clean(p);
            if (p.dims?.box is { Count: 3 } box && box[2] > 0)
            {
                if (p.type == "shaft" && !name.Contains("Shaft, ")) name += $" ({Profile(p)}, {box[2]:0.#} mm)";
                else if (p.type == "bearing" && !name.Contains(" OD") && p.dims.cyl is { Count: > 0 } cyl) name += $" ({cyl[^1]:0.##} mm OD)";
            }
            return name;
        }

        static string FromSku(Part p)
        {
            var m = Sku.Match(p.sku ?? "");
            if (!m.Success || !p.name.StartsWith(p.sku, StringComparison.OrdinalIgnoreCase)) return null;
            if (!GoBilda.TryGetValue(m.Groups[1].Value, out var f)) return null;
            return f(int.Parse(m.Groups[2].Value, Inv), int.Parse(m.Groups[3].Value, Inv));
        }

        // "Neo_motor_REV-21-1650" -> "Neo motor"; "Shaft_Hex_500_VexPro_217-4002_5000" -> "Shaft Hex 500 VexPro 5000"
        static string Clean(Part p)
        {
            string s = p.name;
            if (!string.IsNullOrEmpty(p.sku)) s = s.Replace(p.sku, " ", StringComparison.OrdinalIgnoreCase);
            s = Junk.Replace(s, " ");
            s = Regex.Replace(s, @"\(\s*\)|\[\s*\]", " ");   // brackets the SKU was removed from
            s = Regex.Replace(s, @"[_]+|(?<=[A-Za-z])-(?=[A-Za-z])|\s-\s|^-|-$", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '_', ',');
            if (s.Length >= 3) return Capital(s);
            // Only a SKU in the file name: known product, else the folder it sits in, else the bare SKU.
            if (string.IsNullOrEmpty(p.sku)) return p.name;
            if (Known.TryGetValue(p.sku, out var k)) return k;
            string dir = Path.GetFileName(Path.GetDirectoryName(p.path) ?? "");
            bool useful = dir.Length > 2 && FindSkuless(dir) && !dir.Equals(p.vendor, StringComparison.OrdinalIgnoreCase)
                          && !dir.Contains("version", StringComparison.OrdinalIgnoreCase) && !dir.Contains("step", StringComparison.OrdinalIgnoreCase);
            s = useful ? $"{dir} {p.sku}" : p.sku;
            return Capital(s);
        }

        static bool FindSkuless(string dir) => string.IsNullOrEmpty(Library.FindSku(dir));

        static string Capital(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }
}

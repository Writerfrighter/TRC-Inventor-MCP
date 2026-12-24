// Fastener sizing and belt/chain/gear math. No Inventor; lengths in mm.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShaperAddIn
{
    public record ThreadSpec(string Name, double Nominal, double Pitch, string Sys);

    public static class Fasteners
    {
        public static readonly ThreadSpec[] Metric =
        {
            new("M2.5", 2.5, 0.45, "metric"), new("M3", 3.0, 0.5, "metric"), new("M4", 4.0, 0.7, "metric"),
            new("M5", 5.0, 0.8, "metric"), new("M6", 6.0, 1.0, "metric"), new("M8", 8.0, 1.25, "metric"),
        };

        public static readonly ThreadSpec[] Inch =
        {
            new("#4-40 UNC", 0.112 * 25.4, 25.4 / 40, "inch"), new("#6-32 UNC", 0.138 * 25.4, 25.4 / 32, "inch"),
            new("#8-32 UNC", 0.164 * 25.4, 25.4 / 32, "inch"), new("#10-24 UNC", 0.190 * 25.4, 25.4 / 24, "inch"),
            new("#10-32 UNF", 0.190 * 25.4, 25.4 / 32, "inch"),
            new("1/4-20 UNC", 0.250 * 25.4, 25.4 / 20, "inch"),
        };

        // Standard clearance drills (mm): close and free fit. A hole drilled to one of these says
        // which system it was made for (0.201" = 5.11 mm is the #10 free fit; M5 is 5.3 / 5.5).
        static readonly double[] InchClearance = { 0.120, 0.1285, 0.144, 0.1495, 0.1695, 0.177, 0.196, 0.201, 0.221, 0.257, 0.266 };
        static readonly double[] MetricClearance = { 2.7, 2.9, 3.2, 3.4, 4.3, 4.5, 5.3, 5.5, 6.4, 6.6, 8.4, 9.0 };

        // "inch" or "metric" when the hole is exactly a standard clearance drill of that system, else null.
        public static string SystemOfHole(double holeMm)
        {
            if (InchClearance.Any(d => Math.Abs(d * 25.4 - holeMm) < 0.03)) return "inch";
            if (MetricClearance.Any(d => Math.Abs(d - holeMm) < 0.03)) return "metric";
            return null;
        }

        // Every thread that fits the hole, for the card's Thread pill. Preferred system first:
        // its clearance fit (smallest size, coarse pitch first), then its tapped fit (tap drill
        // ~ nominal - pitch, closest first), then the other system's clearance fit. Diameter
        // alone can't tell "#6 clearance" from "10-24 tapped" (same #25 drill), so clearance wins
        // the default and the tapped thread is one click away.
        public static List<(ThreadSpec Thread, bool Tapped)> Fits(double holeDia, string sys)
        {
            var all = new List<(ThreadSpec, bool)>();
            var systems = sys == "metric" ? new[] { "metric", "inch" } : new[] { "inch", "metric" };
            foreach (var s in systems)
            {
                var list = s == "metric" ? Metric : Inch;
                var clear = list.Where(t => holeDia >= t.Nominal - 0.01 && holeDia <= t.Nominal * 1.1 + 0.3).ToList();
                if (clear.Count > 0) all.AddRange(clear.Where(t => t.Nominal == clear[0].Nominal).Select(t => (t, false)));
                if (s != systems[0]) continue;
                var tapped = list.Where(t => holeDia >= 0.75 * t.Nominal && holeDia < t.Nominal - 0.01)
                    .OrderBy(t => Math.Abs(t.Nominal - t.Pitch - holeDia)).ToList();
                if (tapped.Count > 0) all.AddRange(tapped.Where(t => t.Nominal == tapped[0].Nominal).Select(t => (t, true)));
            }
            return all;
        }

        // Does a Hole feature's spec name this thread? Tapped: "10-24 UNC", "M5x0.8".
        // Clearance: a size only ("#10", "M3", "1/4"), which every pitch of that size matches.
        public static bool Names(string spec, ThreadSpec t)
        {
            static string N(string s) => s.ToLowerInvariant().Replace("#", "").Replace(" ", "");
            string a = N(spec), b = N(t.Name);
            return a == b
                || b.StartsWith(a + "-")                     // size "10" vs "10-24unc"
                || a.Contains('-') && b.StartsWith(a)         // "10-24" vs "10-24unc"
                || a.StartsWith(b + "x");                     // "m5x0.8" vs "m5"
        }

        // Clearance hole: nominal .. nominal*1.1+0.3 (first match wins, so the smaller screw).
        // Tap drill: 0.75*nominal .. nominal, only when no clearance band matches.
        public static (ThreadSpec Thread, bool Tapped)? ForHole(double holeDia, string sys)
        {
            var list = sys == "metric" ? Metric : Inch;
            foreach (var t in list)
                if (holeDia >= t.Nominal - 0.01 && holeDia <= t.Nominal * 1.1 + 0.3) return (t, false);
            foreach (var t in list)
                if (holeDia >= 0.75 * t.Nominal && holeDia < t.Nominal - 0.01) return (t, true);
            return null;
        }

        // Through the grip plus a full nut and one pitch, or one diameter of engagement if tapped.
        public static double RequiredLength(double grip, ThreadSpec t, double? nutHeight) =>
            nutHeight.HasValue ? grip + nutHeight.Value + t.Pitch : grip + t.Nominal;

        // Two plain holes in line, the smaller one at the tap drill of a screw that fits through the other: that screw.
        // (Drills are tapped at nominal - pitch; M4's close clearance is only 0.1 mm off M5's tap drill.)
        public static ThreadSpec TapFor(double tapMm, double clearMm, string sys) =>
            Fits(clearMm, sys).Where(f => !f.Tapped).Select(f => f.Thread).FirstOrDefault(t => Math.Abs(t.Nominal - t.Pitch - tapMm) < 0.09);

        // How deep a tapped standoff is threaded from each end; true: all the way through (short ones).
        public static (double Mm, bool Through) StandoffTap(double lenMm, ThreadSpec t)
        {
            double deep = Math.Max(12.7, 2.5 * t.Nominal);
            return lenMm < 2 * deep + 5 ? (lenMm / 2, true) : (deep, false);
        }

        // Room for a full diameter of thread from each end, with the screws' tips apart.
        public static bool StandoffFits(double lenMm, ThreadSpec t) => lenMm >= 2 * t.Nominal + 2;

        // The thread as Inventor's hole tables name it: (type, designation, class).
        public static (string Type, string Name, string Class) Tap(ThreadSpec t) => t.Sys == "metric"
            ? ("ISO Metric profile", FormattableString.Invariant($"{t.Name}x{t.Pitch:0.##}"), "6H")
            : ("ANSI Unified Screw Threads", t.Name.Replace("#", ""), "2B");

        public static double? PickLength(IEnumerable<double> available, double needed)
        {
            var fits = available.Where(x => x >= needed - 1e-6).ToList();
            return fits.Count > 0 ? fits.Min() : null;
        }
    }

    public static class Calc
    {
        // Free speed (rpm) of a motor from its name; geared motors by the ratio in their name. Null when unknown.
        static readonly (string Pattern, double Rpm)[] Motors =
        {
            (@"neo ?550|rev-21-1651", 11000), (@"vortex|rev-21-1652", 6784), (@"\bneo\b|rev-21-1650", 5676),
            (@"kraken ?x44", 7530), (@"kraken", 6000), (@"falcon", 6380), (@"mini ?cim", 5840), (@"\bcim\b", 5330),
            (@"775 ?pro", 18730), (@"core hex|rev-41-1300", 125),
            (@"yellow jacket|\b52\d\d-\d{4}|hd hex|rev-41-1600", 6000),   // bare; their gearboxes divide below
        };

        public static double? FreeRpm(string motor)
        {
            if (string.IsNullOrEmpty(motor)) return null;
            if (Regex.Match(motor, @"(\d+)\s*rpm", RegexOptions.IgnoreCase) is { Success: true } r) return double.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture);
            foreach (var (pat, rpm) in Motors)
                if (Regex.IsMatch(motor, pat, RegexOptions.IgnoreCase))
                {
                    var g = Regex.Match(motor, @"(\d+(?:\.\d+)?)\s*:\s*1\b");
                    return pat.StartsWith("yellow") && g.Success ? rpm / double.Parse(g.Groups[1].Value, CultureInfo.InvariantCulture) : rpm;
                }
            return null;
        }

        // Belt type and tooth count from a pulley's name: "GT2 3mm 36T", "36t ... (GT2 3mm",
        // "5mm HTD Pitch ... (24 Tooth)", "12 Tooth GT2 3mm Pitch Pulley". Null when either is missing.
        static readonly Regex PulleyType = new(@"(GT2|HTD)[\s_-]*(\d)\s*mm|(\d)\s*mm[\s_-]*(GT2|HTD)", RegexOptions.IgnoreCase);
        static readonly Regex PulleyTeeth = new(@"(?<![\d.])(\d{1,3})\s*(?:t(?![a-z])|tooth|teeth)", RegexOptions.IgnoreCase);

        public static int? Teeth(string name) => PulleyTeeth.Match(name) is { Success: true } z ? int.Parse(z.Groups[1].Value) : null;

        public static (string Type, int Teeth)? PulleySize(string name)
        {
            var t = PulleyType.Match(name);
            var z = PulleyTeeth.Match(name);
            if (!t.Success || !z.Success) return null;
            string type = t.Groups[1].Success ? $"{t.Groups[1].Value.ToUpperInvariant()} {t.Groups[2].Value}mm" : $"{t.Groups[4].Value.ToUpperInvariant()} {t.Groups[3].Value}mm";
            return (type, int.Parse(z.Groups[1].Value));
        }

        public static readonly Dictionary<string, double> Belts = new()
            { ["HTD 5mm"] = 5.0, ["HTD 3mm"] = 3.0, ["GT2 3mm"] = 3.0, ["GT2 2mm"] = 2.0 };
        public static readonly Dictionary<string, double> Chains = new() { ["#25"] = 6.35, ["#35"] = 9.525 };

        public static double PitchDiameter(int teeth, double pitch) => teeth * pitch / Math.PI;

        public static double LoopLength(double center, int z1, int z2, double pitch)
        {
            double d1 = PitchDiameter(z1, pitch), d2 = PitchDiameter(z2, pitch);
            return 2 * center + Math.PI * (d1 + d2) / 2 + (d2 - d1) * (d2 - d1) / (4 * center);
        }

        public static double? CenterForLength(double length, int z1, int z2, double pitch)
        {
            double d1 = PitchDiameter(z1, pitch), d2 = PitchDiameter(z2, pitch);
            double b = length - Math.PI * (d1 + d2) / 2;
            double disc = b * b - 2 * (d2 - d1) * (d2 - d1);
            return disc < 0 ? null : (b + Math.Sqrt(disc)) / 4;
        }

        // Nearest shorter and longer belt (tooth count) or chain (even link count).
        public static List<(int Count, double Center, double Delta)> SizeLoop(double center, int z1, int z2, double pitch, bool even)
        {
            double exact = LoopLength(center, z1, z2, pitch) / pitch;
            int step = even ? 2 : 1;
            int lo = (int)Math.Floor(exact / step) * step;
            var outp = new List<(int, double, double)>();
            foreach (int n in new[] { lo, lo + step })
                if (CenterForLength(n * pitch, z1, z2, pitch) is double c) outp.Add((n, c, c - center));
            return outp;
        }

        public static readonly string[] Gears = { "20 DP", "32 DP", "Module 0.8", "Module 1", "Module 1.5" };

        public static double GearCenter(int z1, int z2, string gears)
        {
            var p = gears.Split(' ');
            return p[1] == "DP" ? (z1 + z2) / (2 * double.Parse(p[0], CultureInfo.InvariantCulture)) * 25.4
                                : double.Parse(p[1], CultureInfo.InvariantCulture) * (z1 + z2) / 2;
        }
    }
}

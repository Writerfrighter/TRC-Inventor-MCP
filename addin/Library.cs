// Index a folder of vendor CAD by SKU, vendor and part type, and search it.
// Everything comes from file and folder names; measured sizes (bearing seats, shaft
// lengths) are added by Core.Measure and kept in the same index file.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ShaperAddIn
{
    public class Dims
    {
        public List<double> cyl { get; set; }   // cylinder diameters, mm
        public List<double> box { get; set; }   // bounding box, mm, sorted
        public bool? error { get; set; }
    }

    public class Part
    {
        public string path { get; set; } = "";   // relative to the library root
        public string name { get; set; } = "";
        public string vendor { get; set; } = "";
        public string sku { get; set; } = "";
        public string type { get; set; } = "other";
        public bool component { get; set; }      // used inside a vendor assembly in its folder (hidden by default)
        public string words { get; set; } = "";  // extra search words from the SKU family
        Dims _dims = new Dims();
        public Dims dims
        {
            get => _dims;
            set { _dims = value; _title = null; _text = null; }
        }

        string _title;
        SearchText _text;
        [JsonIgnore] public string Title => _title ??= Names.Title(this);

        [JsonIgnore] internal SearchText Text => _text ??= new SearchText(this);
        [JsonIgnore] public bool Measured => dims?.box != null;
    }

    // What a search looks through: the title's words first, then file name, SKU, vendor, type and folder.
    class SearchText
    {
        public readonly string Title, Sku;
        public readonly string[] InTitle, Elsewhere;

        public SearchText(Part p)
        {
            Title = Norm(p.Title);
            Sku = Compact(p.sku);
            InTitle = Split(Title);
            Elsewhere = Split(Norm($"{p.sku} {p.name} {p.vendor} {p.type} {p.words} {Names.Rpm(p.sku)} {p.path}"));
        }

        public static string Compact(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");
        public static string[] Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        static string Number(double d) => d.ToString("0.####", CultureInfo.InvariantCulture);
        static double Num(string s) => double.Parse("0" + s, CultureInfo.InvariantCulture);

        // One spelling for sizes, however they were typed: 1/2" = 0.500 in = .5in, 36 Tooth = 36T, M4 x 10 = m4 10.
        public static string Norm(string s)
        {
            s = Regex.Replace(s, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant().Replace('_', ' ');
            s = Regex.Replace(s, @"(?:(?<![\w.-])([1-9])[- ])?(?<![\w./])(\d{1,2})/(2|4|8|16|32|64)(?![\d/])",
                m => Number(Num(m.Groups[1].Value) + Num(m.Groups[2].Value) / Num(m.Groups[3].Value)));
            s = Regex.Replace(s, @"(?<![\w.])\d*\.\d+(?!\.?\d)", m => Number(Num(m.Value)));
            s = Regex.Replace(s, @"(?<![\d.])0?(500|375)(?=\s*hex)|(?<=hex\s*)0?(500|375)(?!\d)", m => m.Value.EndsWith("500") ? "0.5" : "0.375");   // AndyMark, VEX: "500 Hex"
            s = Regex.Replace(s, @"(?<=\d)\s*(?:inches|inch|in|""|\u201d)(?![a-z])", "in ");
            s = Regex.Replace(s, @"(?<=\d)[\s-]*(?:tooth|teeth|t)(?![a-z])", "t ");
            s = Regex.Replace(s, @"(?<=\d)[\s-]*(mm|dp|rpm)(?![a-z])", "$1 ");
            s = Regex.Replace(s, @"(?<=\d(?:mm|in|t)?)\s*x\s*(?=[\d#])", " ");
            s = Regex.Replace(s, @"[^a-z0-9.]+|(?<!\d)\.|\.(?!\d)", " ");
            return Regex.Replace(s, " +", " ").Trim();
        }

        // 0 (no match) to 1. A word matches from its start: "neo" finds NEO, not "connector".
        public double Score(string q) => Math.Max(Best(InTitle, q), 0.4 * Best(Elsewhere, q));

        static double Best(string[] words, string q)
        {
            double best = 0;
            for (int i = 0; i < words.Length && best < 1; i++)
            {
                string w = words[i];
                if (w.StartsWith(q, StringComparison.Ordinal))
                    // "14" is all of "14mm", but only the start of "144"
                    best = Math.Max(best, w.Length == q.Length ? 1 : !char.IsDigit(q[^1]) ? 0.8 : char.IsLetter(w[q.Length]) ? 1 : 0.3);
                else if (q.EndsWith("in") && q.Contains('.') && w.Length == q.Length - 2 && q.StartsWith(w, StringComparison.Ordinal))
                    best = Math.Max(best, 0.8);   // 1/2" finds "1/2 hex"
                else if (i > 0 && best < 0.7 && q.Length > words[i - 1].Length && q.StartsWith(words[i - 1], StringComparison.Ordinal)
                         && (words[i - 1] + w).StartsWith(q, StringComparison.Ordinal))
                    best = 0.7;   // "uchannel", "neo550"
            }
            return best;
        }

        // A typo: one letter wrong, missing, extra or swapped (two in long words).
        public double Typo(string q) => Math.Max(InTitle.Any(w => Near(w, q)) ? 0.5 : 0, Elsewhere.Any(w => Near(w, q)) ? 0.2 : 0);

        static bool Near(string a, string b)
        {
            int max = b.Length >= 8 ? 2 : 1;
            if (Math.Abs(a.Length - b.Length) > max || a[0] != b[0]) return false;
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                {
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]) + 1, d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            return d[a.Length, b.Length] <= max;
        }
    }

    class IndexFile
    {
        public int version { get; set; }
        public string root { get; set; }
        public List<Part> parts { get; set; }
    }

    public class Library
    {
        static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
            { ".git", "oldversions", "contentcenter", "backup", "backups" };

        // Lookarounds instead of \b: file names use "_" as a separator, which \b ignores.
        static readonly Regex[] SkuPatterns =
        {
            new(@"(?<![A-Za-z0-9])\d{4}-\d{4}-\d{4}(?![0-9])"),                       // goBILDA
            new(@"(?<![A-Za-z0-9])REV-\d{2}-\d{4}(?![0-9])", RegexOptions.IgnoreCase),  // REV
            new(@"(?<![A-Za-z0-9])WCP-\d{4}(?![0-9])", RegexOptions.IgnoreCase),        // WCP
            new(@"(?<![A-Za-z0-9])217-\d{4}(?![0-9])"),                                 // VEXpro
            new(@"(?<![A-Za-z0-9])am-\d{3,4}[a-z]?(?![0-9])", RegexOptions.IgnoreCase), // AndyMark
            new(@"(?<![A-Za-z0-9])TTB-\d{4}(?![0-9])", RegexOptions.IgnoreCase),        // ThriftyBot
            new(@"(?<![A-Za-z0-9])\d{4,5}[A-Z]\d{1,4}(?![0-9])"),                      // McMaster-Carr
        };

        // The LAST keyword in the text wins (the noun comes last: "motor shaft" is a shaft).
        // Ties go to the earlier entry here.
        static readonly (string Kind, string[] Words)[] TypeKeywords =
        {
            ("motor", new[] { "motor", "kraken", "falcon", "neo", "minion", "vortex", "cim", "775", "redline", "yellow jacket" }),
            ("servo", new[] { "servo" }),
            ("bearing", new[] { "bearing", "bushing", "zz" }),
            ("nut", new[] { "nut", "nylock", "locknut" }),
            ("screw", new[] { "screw", "bolt", "shcs", "bhcs", "shoulder" }),
            ("spacer", new[] { "spacer" }),
            ("standoff", new[] { "standoff" }),
            ("collar", new[] { "collar" }),
            ("shaft", new[] { "shaft", "axle" }),
            ("gear", new[] { "gear", "pinion", "rack" }),
            ("pulley", new[] { "pulley" }),
            ("sprocket", new[] { "sprocket" }),
            ("belt", new[] { "belt" }),
            ("chain", new[] { "chain" }),
            ("wheel", new[] { "wheel", "omni", "mecanum", "traction", "flywheel", "tread" }),
            ("hub", new[] { "hub" }),
            ("channel", new[] { "channel", "tube", "extrusion", "8020" }),
            ("electronics", new[] { "sensor", "camera", "encoder", "switch", "pdh", "pdp", "roborio", "controller", "battery", "led", "limelight" }),
            ("bracket", new[] { "plate", "bracket", "gusset", "mount" }),
        };

        static readonly (string Kind, Regex Re)[] KeywordRes = TypeKeywords
            .SelectMany(k => k.Words.Select(w => (k.Kind, new Regex("(?<![a-z])" + Regex.Escape(w)))))
            .ToArray();

        // goBILDA SKU families: type, plus search words the file names lack.
        public static readonly Dictionary<string, (string Kind, string Words)> Prefixes = new()
        {
            ["1120"] = ("channel", "u-channel"), ["1121"] = ("channel", "low-side u-channel"),
            ["1501"] = ("standoff", "m4 hex standoff"),
            ["1600"] = ("bearing", ""), ["1606"] = ("bearing", ""), ["1611"] = ("bearing", "flanged ball bearing"),
            ["1613"] = ("bearing", "thrust bearing"),
            ["2100"] = ("shaft", ""), ["2101"] = ("shaft", ""), ["2102"] = ("shaft", ""), ["2104"] = ("shaft", ""),
            ["2106"] = ("shaft", ""),
            ["2322"] = ("gear", "pinion"),
            ["2800"] = ("screw", "m4 socket head cap screw shcs"), ["2802"] = ("screw", "m4 button head screw bhcs"),
            ["3624"] = ("wheel", "omni"), ["3625"] = ("wheel", "mecanum"), ["3628"] = ("wheel", "flywheel"),
            ["5202"] = ("motor", "yellow jacket"), ["5203"] = ("motor", "yellow jacket planetary"),
            ["5204"] = ("motor", "yellow jacket"),
        };

        static readonly Regex GoBilda = new(@"^\d{4}-\d{4}-\d{4}$");
        static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public readonly string Root;
        readonly string _cache;
        public List<Part> Parts = new();

        public Library(string root, string cachePath)
        {
            Root = root;
            _cache = cachePath;
            Names.LoadOverrides(root);
        }

        public static string FindSku(string text)
        {
            foreach (var re in SkuPatterns)
            {
                var m = re.Match(text);
                if (m.Success) return m.Value;
            }
            return "";
        }

        static string KeywordType(string text)
        {
            text = text.ToLowerInvariant();
            string best = "other";
            int bestPos = -1;
            foreach (var (kind, re) in KeywordRes)
                foreach (Match m in re.Matches(text))
                    if (m.Index > bestPos) { best = kind; bestPos = m.Index; }
            return best;
        }

        // The file's own name decides first (its SKU family, then keywords); the folder only
        // when the name says nothing.
        public static (string Kind, string Words) Classify(string name, string folder)
        {
            string own = FindSku(name);
            if (GoBilda.IsMatch(own) && Prefixes.TryGetValue(own[..4], out var p)) return p;
            string kind = KeywordType(name);
            if (kind != "other") return (kind, "");
            string fsku = FindSku(folder);
            if (GoBilda.IsMatch(fsku) && Prefixes.TryGetValue(fsku[..4], out p)) return p;
            return (KeywordType(folder), "");
        }

        const int IndexVersion = 3;   // 2: sub-parts found from assembly references; 3: types from store names

        public List<Part> Scan()
        {
            var parts = new List<Part>();
            var refs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);  // dir -> files its assemblies use
            Walk(Root, 0, false, parts, refs);
            // A part (or sub-assembly) is a sub-part when an assembly in its own folder or a folder
            // above it (below the vendor level) uses it, unless it is the folder's own product.
            foreach (var p in parts)
            {
                string dir = Path.GetDirectoryName(Path.Combine(Root, p.path));
                string file = Path.GetFileName(p.path);
                string folder = Path.GetFileName(dir).ToLowerInvariant(), stem = p.name.ToLowerInvariant();
                bool own = folder.StartsWith(stem) || stem.StartsWith(folder);
                bool used = false;
                for (string d = dir; d != null && d.Length > Root.Length; d = Path.GetDirectoryName(d))
                    if (refs.TryGetValue(d, out var set) && set.Contains(file)) { used = true; break; }
                p.component = used && !own;
            }
            return parts;
        }

        // File names an assembly refers to, read straight from the .iam: Inventor stores them as
        // UTF-16 text, so scan for ".ipt"/".iam" and walk back over printable characters.
        static IEnumerable<string> References(string iam)
        {
            byte[] b;
            try { b = File.ReadAllBytes(iam); } catch (Exception) { yield break; }
            for (int i = 2; i + 7 < b.Length; i += 2)
            {
                if (b[i] != '.' || b[i + 1] != 0 || b[i + 3] != 0 || b[i + 5] != 0 || b[i + 7] != 0) continue;
                char c1 = char.ToLowerInvariant((char)b[i + 2]), c2 = char.ToLowerInvariant((char)b[i + 4]), c3 = char.ToLowerInvariant((char)b[i + 6]);
                if (!(c1 == 'i' && ((c2 == 'p' && c3 == 't') || (c2 == 'a' && c3 == 'm')))) continue;
                int start = i;
                while (start >= 2 && b[start - 1] == 0 && b[start - 2] >= 0x20 && b[start - 2] < 0x7f && b[start - 2] != '\\' && b[start - 2] != '/' && i - start < 400)
                    start -= 2;
                if (start == i) continue;
                yield return System.Text.Encoding.Unicode.GetString(b, start, i + 8 - start);
            }
        }

        void Walk(string dir, int depth, bool parentInAsm, List<Part> outp, Dictionary<string, HashSet<string>> refs)
        {
            string[] files, dirs;
            try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
            catch (Exception) { return; }
            // depth >= 2: a product folder, not a vendor folder (REV\ may hold a loose .iam)
            bool inAsm = parentInAsm || (depth >= 2 && files.Any(f => f.EndsWith(".iam", StringComparison.OrdinalIgnoreCase)));
            string folder = Path.GetFileName(dir);
            string folderLower = folder.ToLowerInvariant();
            foreach (var f in files)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".ipt" && ext != ".iam") continue;
                if (ext == ".iam" && depth >= 1)
                {
                    if (!refs.TryGetValue(dir, out var set)) refs[dir] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in References(f)) set.Add(r);
                }
                string stem = Path.GetFileNameWithoutExtension(f);
                string rel = Path.GetRelativePath(Root, f);
                string vendor = rel.Contains('\\') ? rel.Split('\\')[0] : "";
                string sku = FindSku(stem);
                if (sku == "") sku = FindSku(rel);
                bool component;
                if (ext == ".iam") component = parentInAsm;
                else
                {
                    string s = stem.ToLowerInvariant();
                    bool own = folderLower.StartsWith(s) || s.StartsWith(folderLower);
                    component = inAsm && !own;
                }
                var (kind, words) = Classify(stem, folder);
                var part = new Part { path = rel, name = stem, vendor = vendor, sku = sku, type = kind, component = component, words = words };
                if (kind == "other") part.type = KeywordType(Names.Title(part));   // "WCP-0663" says nothing; its store name says "Pulley"
                outp.Add(part);
            }
            foreach (var d in dirs)
                if (!SkipDirs.Contains(Path.GetFileName(d)))
                    Walk(d, depth + 1, inAsm, outp, refs);
        }

        public void Load(bool rebuild = false)
        {
            List<Part> cached = null;
            try
            {
                var data = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(_cache), Json);
                if (data != null && string.Equals(data.root, Root, StringComparison.OrdinalIgnoreCase))
                    cached = data.parts;
                if (data?.version != IndexVersion) rebuild = true;  // older index: re-scan once, keeping measurements
                if (cached != null && cached.Any(p => !File.Exists(Path.Combine(Root, p.path)))) rebuild = true;   // a pull moved or deleted parts
                if (File.GetLastWriteTimeUtc(Path.Combine(Root, "shaper_names.csv")) > File.GetLastWriteTimeUtc(_cache)) rebuild = true;   // names decide part types
            }
            catch (Exception) { }
            if (cached != null && !rebuild) { Parts = cached; return; }
            // Re-indexing keeps measurements (they need Inventor to redo).
            var old = new Dictionary<string, Dims>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in (cached ?? new List<Part>()).Concat(Parts))
                if (p.Measured) old[p.path] = p.dims;
            Parts = Scan();
            foreach (var p in Parts)
                if (old.TryGetValue(p.path, out var d)) p.dims = d;
            Save();
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cache));
            string tmp = _cache + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new IndexFile { version = IndexVersion, root = Root, parts = Parts }, Json));
            File.Move(tmp, _cache, true);
        }

        public string AbsPath(Part p) => Path.Combine(Root, p.path);

        // Other names for a word; one with spaces needs all its words.
        static readonly Dictionary<string, string[]> Also = new()
        {
            ["bolt"] = new[] { "screw" }, ["shcs"] = new[] { "socket head" }, ["bhcs"] = new[] { "button head" },
            ["locknut"] = new[] { "nylock", "nyloc" }, ["nylock"] = new[] { "nyloc", "locknut" }, ["nyloc"] = new[] { "nylock", "locknut" },
            ["x60"] = new[] { "60" }, ["x44"] = new[] { "44" }, ["coupler"] = new[] { "coupling" }, ["axle"] = new[] { "shaft" },
            ["compliant"] = new[] { "gecko" }, ["pdh"] = new[] { "power distribution hub" }, ["pdp"] = new[] { "power distribution panel" },
        };

        static double Score(SearchText t, string word)
        {
            double s = t.Score(word);
            if (s < 0.4 && word.Length > 3 && word[^1] == 's' && word[^2] != 's') s = Math.Max(s, 0.9 * t.Score(word[..^1]));   // plural
            if (s < 0.8 && Also.TryGetValue(word, out var others))
                foreach (var o in others) s = Math.Max(s, 0.8 * SearchText.Split(o).Min(t.Score));
            return s;
        }

        // True when the last search had no part with every word, so it returned the closest ones.
        public bool ClosestOnly { get; private set; }

        // Every word must match (sizes in any spelling, part numbers with or without dashes, other names,
        // then typos). If no part has them all, the parts with the most. Best match first.
        public List<Part> Search(string query, string kind = "", int limit = 200, bool components = false)
        {
            ClosestOnly = false;
            var shown = Parts.Where(p => (components || !p.component) && (kind == "" || p.type == kind)).ToList();
            string q = SearchText.Norm(query), sku = SearchText.Compact(query), wants = KeywordType(query);
            var words = SearchText.Split(q);
            if (words.Length == 0) return shown.OrderBy(p => p.Title.Length).Take(limit).ToList();

            var total = new double[shown.Count];
            var matched = new int[shown.Count];
            bool named = false;   // some word other than a number was found
            foreach (var w in words)
            {
                var s = shown.Select(p => Score(p.Text, w)).ToArray();
                if (w.Length > 3 && w.All(char.IsLetter) && !s.Any(x => x > 0)) s = shown.Select(p => p.Text.Typo(w)).ToArray();
                named |= !char.IsDigit(w[0]) && s.Any(x => x > 0);
                for (int i = 0; i < s.Length; i++)
                    if (s[i] > 0) { total[i] += s[i]; matched[i]++; }
            }
            bool sizes = words.Any(w => char.IsDigit(w[0]));
            bool isSku = sku.Length >= 4 && sku.Count(char.IsDigit) >= 4;
            for (int i = 0; i < shown.Count; i++)
            {
                var t = shown[i].Text;
                if (isSku && t.Sku.Contains(sku)) { matched[i] = words.Length; total[i] += t.Sku == sku ? 100 : 50; }
                if (t.Title.StartsWith(q)) total[i] += 2;
                else if (sizes && (" " + t.Title).Contains(" " + q)) total[i] += 1;   // "10-32", not a 10 and a 32
                if (wants != "other" && shown[i].type == wants) total[i] += 0;
            }
            int need = matched.DefaultIfEmpty(0).Max();
            if (need == 0 || (need < words.Length && !named)) return new List<Part>();
            ClosestOnly = need < words.Length;
            return Enumerable.Range(0, shown.Count).Where(i => matched[i] == need)
                .OrderByDescending(i => Math.Round(total[i], 2)).ThenBy(i => shown[i].Title.Length).ThenBy(i => shown[i].Title, StringComparer.Ordinal).ThenBy(i => shown[i].path.Length)
                .Select(i => shown[i])
                .DistinctBy(p => p.sku == "" ? p.path : p.sku + "|" + p.name + "|" + p.Title, StringComparer.OrdinalIgnoreCase)   // copies of one product in several folders
                .Take(limit).ToList();
        }

        public IEnumerable<Part> OfType(string kind) => Parts.Where(p => p.type == kind && !p.component);
    }
}

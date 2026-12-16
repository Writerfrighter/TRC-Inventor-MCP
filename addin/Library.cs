// Index a folder of vendor CAD by SKU, vendor and part type, and search it.
// Everything comes from file and folder names; measured sizes (bearing seats, shaft
// lengths) are added by Core.Measure and kept in the same index file.

using System;
using System.Collections.Generic;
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
            set { _dims = value; _title = null; _hay = null; }
        }

        string _hay, _title;
        [JsonIgnore] public string Title => _title ??= Names.Title(this);

        // Search text: readable name, file name, SKU, vendor, type, folder; "14 mm" also as "14mm".
        [JsonIgnore]
        public string Haystack => _hay ??= Hay();

        string Hay()
        {
            string s = $"{Title} {sku} {name} {vendor} {type} {words} {path}".ToLowerInvariant();
            s = Regex.Replace(s, @"[_\\/,()]", " ");
            return " " + s + " " + Regex.Replace(s, @"(\d)\s+(mm|t|in)\b", "$1$2");
        }
        [JsonIgnore] public bool Measured => dims?.box != null;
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

        // Every word must start a word somewhere ("neo" finds NEO, not "connector").
        // Exact SKU first, then names starting with the query, then shorter names.
        public List<Part> Search(string query, string kind = "", int limit = 200, bool components = false)
        {
            var pats = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => new Regex("[^a-z0-9]" + Regex.Escape(w))).ToList();
            string q = query.Trim().ToLowerInvariant();
            return Parts
                .Where(p => (components || !p.component) && (kind == "" || p.type == kind)
                            && pats.All(r => r.IsMatch(p.Haystack)))
                .OrderBy(p => p.sku.ToLowerInvariant() != q)
                .ThenBy(p => !p.Title.ToLowerInvariant().StartsWith(q) && !p.name.ToLowerInvariant().StartsWith(q))
                .ThenBy(p => p.Title.Length)
                .Take(limit).ToList();
        }

        public IEnumerable<Part> OfType(string kind) => Parts.Where(p => p.type == kind && !p.component);
    }
}

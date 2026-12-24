// The MCP server's part tools: search the library, insert what a card offers for a hole, size a belt, chain
// or gears, and check the assembly. The same code as the panel and the cards, with JSON for the chat. Called
// through ShaperAutomation on Inventor's thread; errors come back as {"error": ...}, like McpPockets.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Inventor;

namespace ShaperAddIn
{
    partial class Cards
    {
        static string Answer(string what, Func<JsonObject> f)
        {
            try { return f().ToJsonString(); }
            catch (Exception e) { Log.Write($"mcp {what}: " + e); return McpPockets.Err(e); }
        }

        static JsonArray Rows(IEnumerable<JsonNode> rows) => new(rows.ToArray());

        Library LoadedLibrary() => _core.Lib
            ?? throw new ShaperException("Shaper's CAD library isn't loaded. Choose its folder in the Shaper panel, or wait for it to load, then try again.");

        public string SearchParts(string query, string kind, int limit) => Answer("search", () =>
        {
            var lib = LoadedLibrary();
            var kinds = lib.Parts.Where(p => !p.component).Select(p => p.type).Distinct().Order().ToList();
            if (kind != "" && !kinds.Contains(kind)) throw new ShaperException($"The library has no parts of kind '{kind}'. It has: {string.Join(", ", kinds)}.");
            var hits = lib.Search(query, kind, limit + 1);
            return new JsonObject
            {
                ["library"] = lib.Root, ["closest_only"] = lib.ClosestOnly, ["more"] = hits.Count > limit,
                ["parts"] = Rows(hits.Take(limit).Select(p => new JsonObject
                {
                    ["title"] = p.Title, ["sku"] = p.sku, ["vendor"] = p.vendor, ["kind"] = p.type, ["path"] = lib.AbsPath(p),
                })),
            };
        });

        // a, b: hole rims in the active assembly; none: the open card's, else the selected ones.
        // json: {"kind", "part", "options"}. Without a kind, says what fits and inserts nothing.
        public string InsertPart(object a, object b, string json) => Answer("insert", () =>
        {
            var want = JsonNode.Parse(json).AsObject();
            string kind = (string)want["kind"], part = (string)want["part"];
            var asm = _core.ActiveAssembly().Def;
            var edges = new[] { a, b }.OfType<Edge>().ToList();
            if (edges.Count == 0) edges = (IsOpen ? _edges : _core.SelectedHoles()).Take(2).ToList();
            if (edges.Count == 0) throw new ShaperException("Say which holes, or select one or two hole edges in Inventor first.");
            var bearing = part == null ? null : LibraryBearing(part);
            if (kind != null)
            {
                if (!IsOpen && !Idle()) throw new ShaperException("Inventor is in the middle of a command. Finish or cancel it, then try again.");
                Close();   // a card's interaction has to end before the model changes
            }
            return ForHoles(edges, bearing, () =>
            {
                var lines = BuildLines();
                if (kind == null) return new JsonObject { ["inserted"] = null, ["fits"] = Rows(lines.Select(Row)) };
                var line = lines.FirstOrDefault(l => l.Kind == kind)
                    ?? throw new ShaperException($"No {kind} fits there. Shaper offers: {string.Join("; ", lines.Select(l => l.Title))}.");
                KeepSettings(() => SetOptions(line, want["options"] as JsonObject));
                if (line.Error != null) throw new ShaperException(line.Error);
                if (line.Preview?.Invoke() is not { Count: > 0 }) throw new ShaperException($"{line.Title}: size information only, there is no part to insert.");
                int before = asm.Occurrences.Count;
                string what = null;
                _core.OneUndo("Shaper: " + kind, () => what = line.Commit());   // all of it or nothing
                var row = Row(line);
                row.Remove("error");   // at the top level it would mean the call failed
                row["inserted"] = what;
                row["parts_added"] = Rows(asm.Occurrences.Cast<ComponentOccurrence>().Skip(before).Select(o => (JsonNode)o.Name));
                row["overlaps"] = Rows(_core.Overlaps(before).Select(o => (JsonNode)o));
                row["undo"] = "one Ctrl+Z undoes it";
                return row;
            });
        });

        static JsonObject Row(CardLine l)
        {
            var options = new JsonObject();
            foreach (var p in l.Pills)
                options[p.Label] = new JsonObject
                {
                    ["value"] = p.Value,
                    ["choices"] = p.Options.Count > 30 ? $"{p.Options.Count}, from {p.Options[0]} to {p.Options[^1]}" : Rows(p.Options.Select(o => (JsonNode)o)),
                };
            return new JsonObject { ["kind"] = l.Kind, ["title"] = l.Title, ["note"] = l.Note, ["error"] = l.Error, ["options"] = options };
        }

        Part LibraryBearing(string part)
        {
            var lib = LoadedLibrary();
            var found = lib.Parts.Where(p => string.Equals(p.sku, part, StringComparison.OrdinalIgnoreCase) || string.Equals(lib.AbsPath(p), part, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.component).ToList();
            if (found.Count == 0) throw new ShaperException($"The library has no part '{part}'. Use a sku or path from search_parts.");
            return found.FirstOrDefault(p => p.type == "bearing" && p.path.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
                ?? throw new ShaperException($"{found[0].Title} isn't a bearing part file, the only kind picked with `part`. Shafts and pulleys are picked in `options`; place anything else with place_component.");
        }

        // Runs f as if these holes had been clicked, so an open card keeps its own.
        T ForHoles<T>(List<Edge> edges, Part bearing, Func<T> f)
        {
            var (clicked, picked, onShaft) = (_edges.ToList(), _bearing, _core.OnShaft);
            void Use(List<Edge> e) { _edges.Clear(); _edges.AddRange(e); }
            Use(edges);
            (_bearing, _core.OnShaft) = (bearing, new());
            try { return f(); }
            finally { Use(clicked); (_bearing, _core.OnShaft) = (picked, onShaft); }
        }

        // Changing a card's pill also makes it the user's default for the next card; a choice made in chat shouldn't.
        void KeepSettings(Action a)
        {
            var saved = _core.Settings.DeepClone().AsObject();
            try { a(); }
            finally
            {
                if (!JsonNode.DeepEquals(saved, _core.Settings))
                {
                    _core.Settings.Clear();
                    foreach (var (k, v) in saved) _core.Settings[k] = v?.DeepClone();
                    _core.SaveSettings();
                }
            }
        }

        static void SetOptions(CardLine line, JsonObject options)
        {
            if (options == null) return;
            // "16" is "16 mm", "36" is "36T", 1/2 hex is 1/2" hex
            static string Norm(string s) => s.ToLowerInvariant().Replace(" ", "").Replace("\"", "").TrimEnd('t', 'm');
            Pill Find(string label) => line.Pills.FirstOrDefault(p => Norm(p.Label) == Norm(label));
            static int At(Pill p, JsonNode value) => p.Options.FindIndex(o => Norm(o) == Norm(value?.ToString() ?? ""));
            // one choice can reset another or bring it up (a new thread resets the length), so go round until all hold
            for (int round = 0; round < 4; round++)
                foreach (var (label, value) in options)
                    if (Find(label) is Pill p && At(p, value) is int i && i >= 0 && i != p.Index)
                    {
                        p.Index = i;
                        line.Error = null;
                        line.Changed?.Invoke(p);
                    }
            foreach (var (label, value) in options)
            {
                var p = Find(label) ?? throw new ShaperException($"There is no option '{label}' here. Options: {string.Join(", ", line.Pills.Select(x => x.Label))}.");
                if (At(p, value) is var i && (i < 0 || i != p.Index))
                    throw new ShaperException($"{p.Label} can't be '{value}' here. Choices: {string.Join(", ", p.Options)}.");
            }
        }

        // centerMm 0: gears only. drive "": every belt, chain and gear pitch.
        public static string SizeDrive(double centerMm, int a, int b, string drive) => Answer("size", () =>
        {
            if (a < 4 || b < 4) throw new ShaperException("Both tooth counts must be at least 4.");
            var loops = Calc.Belts.Concat(Calc.Chains).ToDictionary(x => x.Key, x => x.Value);
            var names = loops.Keys.Concat(Calc.Gears).ToList();
            if (drive != "") names = names.Where(n => string.Equals(n, drive, StringComparison.OrdinalIgnoreCase)).ToList();
            if (names.Count == 0) throw new ShaperException($"No drive '{drive}'. Use one of: {string.Join(", ", loops.Keys.Concat(Calc.Gears))}.");
            var rows = new List<JsonNode>();
            foreach (string n in names)
            {
                var row = new JsonObject { ["drive"] = n };
                if (!loops.TryGetValue(n, out double pitch))
                {
                    double c = Calc.GearCenter(a, b, n);
                    row["center_mm"] = Math.Round(c, 3);
                    if (centerMm > 0) row["change_mm"] = Math.Round(c - centerMm, 3);
                }
                else if (centerMm <= 0)
                {
                    if (drive == "") continue;
                    throw new ShaperException("A belt or chain needs a center distance.");
                }
                else if (centerMm <= (Calc.PitchDiameter(a, pitch) + Calc.PitchDiameter(b, pitch)) / 2)
                    row["error"] = "too close: the pulleys or sprockets would overlap";
                else
                {
                    bool chain = Calc.Chains.ContainsKey(n);
                    row["fits"] = Rows(Calc.SizeLoop(centerMm, a, b, pitch, chain).Select(o => new JsonObject
                    {
                        [chain ? "links" : "belt_teeth"] = o.Count, ["length_mm"] = Math.Round(o.Count * pitch, 2),
                        ["center_mm"] = Math.Round(o.Center, 2), ["change_mm"] = Math.Round(o.Delta, 2),
                    }));
                }
                rows.Add(row);
            }
            return new JsonObject { ["teeth"] = Rows(new JsonNode[] { a, b }), ["wanted_center_mm"] = centerMm > 0 ? centerMm : null, ["sizes"] = Rows(rows) };
        });

        public string CheckHardware() => Answer("check", () => new JsonObject
        {
            ["assembly"] = _core.ActiveAssembly().Doc.DisplayName,
            ["issues"] = Rows(_core.Check().Select(i => new JsonObject { ["name"] = i.Name, ["kind"] = i.Kind, ["detail"] = i.Detail })),
        });
    }
}

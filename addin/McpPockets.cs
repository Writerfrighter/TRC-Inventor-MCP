// The MCP server's lightening-pocket tools, run in-process: the plate is read here (thousands of
// COM calls that cost ~17 s from Python on a 52-hole plate) and laid out on a worker thread, so
// Inventor keeps responding. Called through ShaperAutomation; every answer is JSON, with
// {"error": ...} instead of a COM exception so the MCP can show the message.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ShaperAddIn
{
    static class McpPockets
    {
        sealed class Job
        {
            public string Id, Png;
            public int Looks;
            public Plate Plate;
            public Task<PocketPlan> Plan;
            public double ReadS;
            public DateTime At = DateTime.Now;
        }

        static readonly ConcurrentDictionary<string, Job> Jobs = new();

        internal static string Err(object e) => new JsonObject { ["error"] = e is Exception x ? x.GetBaseException().Message : e.ToString() }.ToJsonString();

        const string TasteFile = "ribs.json";
        static readonly JsonSerializerOptions TasteJson = new()
        {
            IncludeFields = true, WriteIndented = true, PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        };

        // How "spokes" pockets should look; what ribs.json leaves out keeps its default.
        public static RibTaste Taste()
        {
            if (!File.Exists(Store.PathOf(TasteFile))) return new RibTaste();
            try { return JsonSerializer.Deserialize<RibTaste>(File.ReadAllText(Store.PathOf(TasteFile)), TasteJson) ?? new RibTaste(); }
            catch (JsonException e) { throw new ShaperException($"{Store.PathOf(TasteFile)} has a mistake on line {e.LineNumber + 1}. Fix it, or delete the file to go back to the defaults."); }
        }

        // Path of the file to edit, made with the defaults the first time.
        public static string TastePath()
        {
            if (!File.Exists(Store.PathOf(TasteFile))) Store.Write(TasteFile, JsonSerializer.Serialize(new RibTaste(), TasteJson));
            return Store.PathOf(TasteFile);
        }

        // settings JSON uses the MCP tool's names (web_mm, style, cell_sizes_mm, ...)
        static PocketSettings Settings(string json)
        {
            var o = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json).AsObject();
            var s = PocketSettings.For(o["style"]?.GetValue<string>() ?? "uniform");
            s.Taste = Taste();
            double D(string k, double d) => o[k] is JsonNode n ? n.GetValue<double>() : d;
            s.Web = D("web_mm", s.Web);
            s.EdgeMargin = D("edge_margin_mm", s.EdgeMargin);
            s.HoleMargin = D("hole_margin_mm", s.HoleMargin);
            s.OpeningMargin = D("large_opening_margin_mm", s.OpeningMargin);
            s.CornerRadius = D("corner_radius_mm", s.CornerRadius);
            s.MinWidth = D("min_pocket_width_mm", s.MinWidth);
            s.MinArea = D("min_pocket_area_mm2", s.MinArea);
            s.Taste.Openness = D("openness", s.Taste.Openness);
            s.MinWidth = Math.Max(s.MinWidth, 2 * s.CornerRadius);   // a pocket must fit two corner radii
            if (o["cell_sizes_mm"] is JsonArray cs) s.CellSizes = cs.Select(x => x.GetValue<double>()).ToArray();
            if (o["truss_angle_deg"] is JsonNode a) s.Angles = new[] { a.GetValue<double>() };
            return s;
        }

        public static string Start(Inventor.Application app, string path, string settingsJson)
        {
            try
            {
                var s = Settings(settingsJson);
                var sw = Stopwatch.StartNew();
                var o = string.IsNullOrWhiteSpace(settingsJson) ? new JsonObject() : JsonNode.Parse(settingsJson).AsObject();
                string match = o["match_path"]?.GetValue<string>();
                int look = o["look"]?.GetValue<int>() ?? 1;
                if (match != null && s.Uniform) return Err("Matching two plates needs style 'spokes'.");
                if (match != null && string.Equals(match, path, StringComparison.OrdinalIgnoreCase)) return Err("The plate to match is the same part.");
                var plate = PocketCad.ReadPlate(app, PocketCad.Find(app, path));   // Inventor's thread
                var other = match == null ? null : PocketCad.ReadPlate(app, PocketCad.Find(app, match));
                var job = new Job { Id = Guid.NewGuid().ToString("N")[..8], Plate = plate, ReadS = sw.Elapsed.TotalSeconds };
                job.Plan = Task.Run(() =>
                {
                    var plans = PocketCad.Compute(plate, s, other);
                    job.Looks = plans.Count;
                    if (look < 1 || look > plans.Count) throw new ShaperException($"There are {plans.Count} looks for this plate; pick 1 to {plans.Count}.");
                    var plan = plans[look - 1];
                    using var img = PocketCad.Picture(plan, $" (plan {job.Id})");
                    job.Png = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shaper_pockets_{job.Id}.png");
                    img.Save(job.Png, ImageFormat.Png);
                    return plan;
                });
                Jobs[job.Id] = job;
                foreach (var old in Jobs.Values.OrderByDescending(j => j.At).Skip(20).ToList()) Jobs.TryRemove(old.Id, out _);
                return new JsonObject { ["plan_id"] = job.Id }.ToJsonString();
            }
            catch (Exception e) { Log.Write("mcp pockets: " + e); return Err(e); }
        }

        // "" while planning; then the stats (as the Python planner reports them) and the preview PNG's path
        public static string Poll(string id)
        {
            if (!Jobs.TryGetValue(id, out var j)) return Err($"No plan '{id}'. Plan again.");
            if (!j.Plan.IsCompleted) return "";
            if (j.Plan.IsFaulted) { Log.Write("mcp pockets: " + j.Plan.Exception); return Err(j.Plan.Exception); }
            var p = j.Plan.Result;
            var L = p.Layout;
            var stats = new JsonObject
            {
                ["plan_id"] = j.Id,
                ["part"] = j.Plate.Name,
                ["pockets"] = L.Pockets.Count,
                ["fillet_corners"] = p.Drawings.Sum(d => d.Corners.Count),
                ["holes_found"] = j.Plate.Holes.Count,
                ["style"] = p.S.Style,
                ["thickness_mm"] = Math.Round(j.Plate.ThicknessMm, 3),
                ["plate_mass_without_pockets_g"] = Math.Round(p.PlateG, 1),
                ["estimated_removed_g"] = Math.Round(p.RemovedG, 1),
                ["estimated_mass_after_g"] = Math.Round(p.PlateG - p.RemovedG, 1),
                ["read_seconds"] = Math.Round(j.ReadS, 1),
                ["planning_seconds"] = Math.Round(j.ReadS + p.Seconds, 1),
                ["engine"] = "Shaper add-in (in Inventor)",
                ["preview_png"] = j.Png,
            };
            if (p.S.Uniform)
                stats["lattice"] = new JsonObject
                {
                    ["cell_side"] = L.Side, ["angle"] = L.Angle, ["offset"] = new JsonArray(L.Ox, L.Oy),
                    ["symmetry"] = Math.Round(L.Symmetry, 3), ["plate_mirror_axes"] = new JsonArray(L.Axes.Select(a => (JsonNode)a).ToArray()),
                };
            else stats["looks_available"] = j.Looks;
            if (p.Match is PocketPlan mate)
                stats["matched_plate"] = new JsonObject
                {
                    ["part"] = mate.Plate.Name, ["pockets"] = mate.Layout.Pockets.Count, ["estimated_removed_g"] = Math.Round(mate.RemovedG, 1),
                };
            if (j.Plate.Skipped != null) stats["warning"] = $"Outline had curves I can't read ({j.Plate.Skipped}); keep-outs around them may be approximate.";
            if (p.Drawings.Count(d => d.Fallback) is int fb && fb > 0) stats["polyline_pockets"] = fb;
            if (p.Drawings.Sum(d => d.Kept) is int kept && kept > 0) stats["corners_rounded_in_sketch"] = kept;
            if (j.Plate.HadPockets) stats["note"] = "This part already has lightening pockets; applying will replace them.";
            return stats.ToJsonString();
        }

        public static string Apply(Inventor.Application app, string id)
        {
            try
            {
                if (!Jobs.TryGetValue(id, out var j)) return Err($"No plan '{id}'. Plan again.");
                if (!j.Plan.IsCompleted) return Err("That plan is still being worked out; wait for plan_lightening_pockets to finish.");
                var p = j.Plan.Result;
                var r = PocketCad.Apply(app, p);
                var o = new JsonObject
                {
                    ["part"] = j.Plate.Name,
                    ["pockets"] = r.Pockets,
                    ["corners_filleted"] = r.CornersFilleted,
                    ["corners_planned"] = r.Corners,
                    ["corners_failed"] = r.CornersFailed,
                    ["sketch_entities"] = new JsonObject { ["lines"] = r.Lines, ["arcs"] = r.Arcs },
                    ["mass_before_g"] = Math.Round(r.MassBeforeG, 1),
                    ["mass_after_g"] = Math.Round(r.MassAfterG, 1),
                    ["removed_g"] = Math.Round(r.MassBeforeG - r.MassAfterG, 1),
                    ["estimated_removed_g"] = Math.Round(p.RemovedG, 1),
                    ["seconds"] = Math.Round(r.Seconds, 1),
                    ["undo"] = "one Ctrl+Z undoes the whole cut",
                };
                if (r.Warning != null) o["warning"] = r.Warning;
                if (p.Match is PocketPlan mate)
                    try
                    {
                        var m = PocketCad.Apply(app, mate);
                        o["matched_plate"] = new JsonObject
                        {
                            ["part"] = mate.Plate.Name, ["pockets"] = m.Pockets, ["corners_filleted"] = m.CornersFilleted, ["corners_planned"] = m.Corners,
                            ["removed_g"] = Math.Round(m.MassBeforeG - m.MassAfterG, 1), ["warning"] = m.Warning,
                        };
                        o["undo"] = "one Ctrl+Z in each part undoes its cut";
                    }
                    catch (Exception e)
                    {
                        Log.Write("mcp pockets apply (matched): " + e);
                        o["warning"] = $"{j.Plate.Name} was cut, but {mate.Plate.Name} was not: {e.GetBaseException().Message}";
                    }
                return o.ToJsonString();
            }
            catch (Exception e) { Log.Write("mcp pockets apply: " + e); return Err(e); }
        }

        public static string Remove(Inventor.Application app, string path)
        {
            try { return JsonSerializer.Serialize(PocketCad.Remove(app, path)); }
            catch (Exception e) { return Err(e); }
        }
    }
}

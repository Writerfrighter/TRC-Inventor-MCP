// The MCP server's lightening-pocket tools, run in-process: the plate is read here (thousands of
// COM calls that cost ~17 s from Python on a 52-hole plate) and laid out on a worker thread, so
// Inventor keeps responding. Called through ShaperAutomation; every answer is JSON, with
// {"error": ...} instead of a COM exception so the MCP can show the message.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Imaging;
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
            public Plate Plate;
            public Task<PocketPlan> Plan;
            public double ReadS;
            public DateTime At = DateTime.Now;
        }

        static readonly ConcurrentDictionary<string, Job> Jobs = new();

        internal static string Err(object e) => new JsonObject { ["error"] = e is Exception x ? x.GetBaseException().Message : e.ToString() }.ToJsonString();

        // settings JSON uses the MCP tool's names (web_mm, style, cell_sizes_mm, ...)
        static PocketSettings Settings(string json)
        {
            var s = new PocketSettings();
            var o = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json).AsObject();
            double D(string k, double d) => o[k] is JsonNode n ? n.GetValue<double>() : d;
            s.Web = D("web_mm", s.Web);
            s.EdgeMargin = D("edge_margin_mm", s.EdgeMargin);
            s.HoleMargin = D("hole_margin_mm", s.HoleMargin);
            s.OpeningMargin = D("large_opening_margin_mm", s.OpeningMargin);
            s.CornerRadius = D("corner_radius_mm", s.CornerRadius);
            s.MinWidth = D("min_pocket_width_mm", s.MinWidth);
            s.MinArea = D("min_pocket_area_mm2", s.MinArea);
            if (o["style"] is JsonNode st) s.Style = st.GetValue<string>();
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
                var plate = PocketCad.ReadPlate(app, PocketCad.Find(app, path));   // Inventor's thread
                var job = new Job { Id = Guid.NewGuid().ToString("N")[..8], Plate = plate, ReadS = sw.Elapsed.TotalSeconds };
                job.Plan = Task.Run(() =>
                {
                    var plan = PocketCad.Compute(plate, s);
                    var title = $"{plate.Name}: {plan.Layout.Pockets.Count} pockets, ~{plan.RemovedG:0.0} g removed (plan {job.Id})";
                    using var img = Pockets.Render(plate.Outer, plate.Holes, plan.Layout, title);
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
                ["lattice"] = new JsonObject
                {
                    ["cell_side"] = L.Side, ["angle"] = L.Angle, ["offset"] = new JsonArray(L.Ox, L.Oy),
                    ["symmetry"] = Math.Round(L.Symmetry, 3), ["plate_mirror_axes"] = new JsonArray(L.Axes.Select(a => (JsonNode)a).ToArray()),
                },
                ["read_seconds"] = Math.Round(j.ReadS, 1),
                ["planning_seconds"] = Math.Round(j.ReadS + p.Seconds, 1),
                ["engine"] = "Shaper add-in (in Inventor)",
                ["preview_png"] = j.Png,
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

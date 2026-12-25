// The MCP server's auto-assembly tools: the plan Ctrl+Shift+A makes, as JSON for the chat, and its insert
// once the user agreed there. Called through ShaperAutomation on Inventor's thread; errors come back
// as {"error": ...}, like the pocket tools (McpPockets).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Inventor;

namespace ShaperAddIn
{
    partial class Cards
    {
        sealed class ChatPlan
        {
            public string Id, State;            // State: Core.PlanState when it was planned
            public AssemblyDocument Doc;
            public List<CardLine> Lines;
            public Dictionary<string, (double[] Back, double[] Dir, double Len, bool Bearing)> OnShaft = new();
        }

        ChatPlan _chat;   // only the newest: its lines hold live references into the assembly

        // Runs f with the chat plan's own shaft record and no bearing picked, so an open card keeps its own.
        T ForChat<T>(ChatPlan plan, Func<T> f)
        {
            var (onShaft, bearing) = (_core.OnShaft, _bearing);
            (_core.OnShaft, _bearing) = (plan.OnShaft, null);
            try { return f(); }
            finally { (_core.OnShaft, _bearing) = (onShaft, bearing); }
        }

        // Plans the active assembly and inserts nothing. Previews make or open the part files the lines
        // need (as the card's do), and some lines only find out there that they can't be made.
        public string PlanAuto(bool standoffs = false)
        {
            try
            {
                _chat = null;
                var plan = new ChatPlan { Id = Guid.NewGuid().ToString("N")[..8], Doc = _core.ActiveAssembly().Doc };
                var o = ForChat(plan, () =>
                {
                    var (lines, stacks, drives, mounts, skipped) = AutoLines();
                    if (standoffs) KeepSettings(() => UseStandoffs(lines));
                    plan.Lines = lines;
                    var rows = new JsonArray();
                    foreach (var l in lines)   // in order: shaft spacers fill around what the lines before them placed
                    {
                        int parts = 0;
                        if (l.Error == null)
                            try
                            {
                                if (l.Preview?.Invoke() is { } items) parts = items.Count;
                                else l.Error = "Size information only: there is no part to insert.";   // a chain
                            }
                            catch (Exception e)
                            {
                                l.Error = e is ShaperException ? e.Message : "Preview failed: " + e.Message;
                                Log.Write($"mcp auto preview {l.Title}: " + e);
                            }
                        rows.Add(new JsonObject
                        {
                            ["index"] = rows.Count + 1, ["kind"] = l.Kind, ["title"] = l.Title, ["note"] = l.Note,
                            ["used_by_default"] = Used(l) && l.Error == null, ["parts"] = parts, ["error"] = l.Error,
                        });
                    }
                    return new JsonObject
                    {
                        ["plan_id"] = plan.Id, ["assembly"] = plan.Doc.DisplayName,
                        ["hole_stacks"] = stacks, ["drives"] = drives, ["motor_mounts"] = mounts, ["skipped_nothing_fits"] = skipped,
                        ["lines"] = rows,
                    };
                });
                if (_core.Lib == null) o["warning"] = "Shaper's CAD library isn't loaded, so bearings, motors and other library parts are missing. Choose its folder in the Shaper panel, or wait for it to load, then plan again.";
                plan.State = _core.PlanState(plan.Doc);
                _chat = plan;
                return o.ToJsonString();
            }
            catch (Exception e) { Log.Write("mcp auto plan: " + e); return McpPockets.Err(e); }
        }

        // linesJson: the indexes to insert, or "null" for every line used by default.
        public string ApplyAuto(string id, string linesJson)
        {
            try
            {
                var plan = _chat;
                if (plan == null || plan.Id != id) return McpPockets.Err($"No plan '{id}': it was already applied, or a newer plan replaced it. Plan again.");
                if (!ReferenceEquals(_core.ActiveAssemblyOrNull(), plan.Doc)) return McpPockets.Err("The assembly this plan was made for isn't the active one. Plan again.");
                if (!IsOpen && !Idle()) return McpPockets.Err("Inventor is in the middle of a command. Finish or cancel it, then apply again.");
                if (_core.PlanState(plan.Doc) != plan.State)
                {
                    _chat = null;
                    return McpPockets.Err("The assembly changed since this plan was made, so nothing was inserted. Plan again.");
                }
                var want = JsonNode.Parse(linesJson)?.AsArray().Select(n => n.GetValue<int>()).ToHashSet();
                if (want?.Count == 0) return McpPockets.Err("No lines were chosen, so nothing was inserted.");
                var unknown = want?.Where(i => i < 1 || i > plan.Lines.Count).ToList();
                if (unknown?.Count > 0) return McpPockets.Err($"This plan has no line {string.Join(", ", unknown)} (it has {plan.Lines.Count}). Nothing was inserted.");

                int Index(CardLine l) => plan.Lines.IndexOf(l) + 1;
                var lines = plan.Lines.Where(l => l.Error == null && l.Commit != null && (want?.Contains(Index(l)) ?? Used(l))).ToList();
                if (lines.Count == 0) return McpPockets.Err("None of those lines can be made, so nothing was inserted. The plan gives each line's reason.");

                _chat = null;   // used up before anything goes in: applying it again can't insert twice
                Close();        // a card's own plan would be out of date; also ends its interaction before the model changes
                var parts = plan.Doc.ComponentDefinition.Occurrences;
                int before = parts.Count;
                try
                {
                    var (done, failed, overlaps, seconds) = ForChat(plan, () => InsertLines(lines));
                    JsonArray Rows(IEnumerable<JsonObject> rows) => new(rows.ToArray<JsonNode>());
                    return new JsonObject
                    {
                        ["assembly"] = plan.Doc.DisplayName,
                        ["inserted"] = Rows(done.Select(d => new JsonObject { ["index"] = Index(d.Line), ["what"] = d.What })),
                        ["parts_added"] = parts.Count - before,
                        ["failed"] = Rows(failed.Select(f => new JsonObject { ["index"] = Index(f.Line), ["title"] = f.Line.Title, ["reason"] = f.Why })),
                        ["left_out"] = Rows(plan.Lines.Except(lines).Select(l => new JsonObject { ["index"] = Index(l), ["title"] = l.Title, ["reason"] = l.Error ?? "not chosen" })),
                        ["overlaps"] = new JsonArray(overlaps.Select(x => (JsonNode)x).ToArray()),
                        ["seconds"] = Math.Round(seconds, 1),
                        ["undo"] = "one Ctrl+Z undoes the whole insert",
                    }.ToJsonString();
                }
                catch (Exception e)
                {
                    Log.Write("mcp auto apply: " + e);
                    return McpPockets.Err($"The insert stopped: {e.GetBaseException().Message} Shaper undoes a stopped insert, but check the assembly before planning again.");
                }
            }
            catch (Exception e) { Log.Write("mcp auto apply: " + e); return McpPockets.Err(e); }
        }
    }

    public partial class Core
    {
        // What a plan is read from, as text to compare later: every part's place, visibility and revision, and
        // the layout sketches' pitch circles and lines (a sketch edit may not count as a change of the model's geometry).
        internal string PlanState(AssemblyDocument doc)
        {
            var sb = new System.Text.StringBuilder();
            void Add(params object[] values) => sb.AppendJoin('|', values).Append('\n');
            void Layout(PlanarSketches sketches)
            {
                foreach (PlanarSketch sk in sketches)
                    try
                    {
                        var circles = sk.SketchCircles.Cast<SketchCircle>().Where(c => c.Construction).ToList();
                        foreach (var c in circles)
                        {
                            var p = P(sk.SketchToModelSpace(c.CenterSketchPoint.Geometry));
                            Add(p[0], p[1], p[2], c.Radius);
                        }
                        if (circles.Count < 2) continue;   // no belt without two pitch circles, as in FindDrives
                        foreach (SketchLine l in sk.SketchLines)
                        {
                            Point2d a = l.StartSketchPoint.Geometry, b = l.EndSketchPoint.Geometry;
                            Add(a.X, a.Y, b.X, b.Y);
                        }
                    }
                    catch (System.Exception) { Add("unreadable sketch"); }   // the planner skips it too
            }
            var asm = doc.ComponentDefinition;
            Add(asm.ModelGeometryVersion);
            Layout(asm.Sketches);
            var read = new HashSet<string>();
            foreach (ComponentOccurrence o in asm.Occurrences.AllLeafOccurrences)
                try
                {
                    if (o.Suppressed) { Add(o.Name, "suppressed"); continue; }
                    var d = (Document)o.Definition.Document;
                    var m = o.Transformation;
                    Add(o.Name, o.Visible, d.FullFileName);
                    for (int i = 1; i <= 3; i++) Add(m.Cell[i, 1], m.Cell[i, 2], m.Cell[i, 3], m.Cell[i, 4]);
                    if (o.Definition is not PartComponentDefinition part) continue;
                    Add(part.ModelGeometryVersion);
                    if (!IsHardware(d.FullFileName) && read.Add(d.FullFileName + "|" + d.DisplayName)) Layout(part.Sketches);
                }
                catch (System.Exception) { Add("unreadable part"); }   // a missing file: the planner skips it too
            return sb.ToString();
        }
    }
}

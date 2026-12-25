// The docked Shaper panel, in the same style as the cards: Library (thumbnail tiles),
// Calculator, Check and Settings. Inserting happens on the cards in the model.

using System;
using System.Text.Json;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ShaperAddIn
{
    public class ShaperPanel : UserControl
    {
        public enum Page { Library, Pockets, Calculator, Check, Settings }

        static readonly (string Label, string Type)[] Types =
        {
            ("All", ""), ("Bearings", "bearing"), ("Screws", "screw"), ("Nuts", "nut"), ("Spacers", "spacer"),
            ("Standoffs", "standoff"), ("Shafts", "shaft"), ("Gears", "gear"), ("Pulleys", "pulley"),
            ("Sprockets", "sprocket"), ("Wheels", "wheel"), ("Motors", "motor"), ("Channel", "channel"),
            ("Brackets", "bracket"), ("Electronics", "electronics"), ("Other", "other"),
        };

        static readonly (string Name, string Hex)[] Accents =
            { ("Green", "#22C55E"), ("Red", "#FF3B3B"), ("Blue", "#3B82F6"), ("Orange", "#F97316"), ("Purple", "#A855F7") };

        readonly Core _core;
        readonly ChipBar _tabs = new(Enum.GetNames(typeof(Page)), tabs: true);
        readonly Panel _body = new() { Dock = DockStyle.Fill, BackColor = Theme.Panel };
        readonly TextLine _status = new("", true, 8f);
        readonly Dictionary<Page, Control> _pages = new();
        readonly Dictionary<string, Image> _thumbs = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _loading = new(StringComparer.OrdinalIgnoreCase);
        readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 150 };

        Field _query;
        ChipBar _types;
        TextLine _count;
        TileGrid _grid;
        Field _center, _z1, _z2;
        PillPicker _loop, _gear;
        InfoCard _calcOut;
        CardList _issues;
        Field _web, _edge, _hole, _corner;
        PillPicker _style, _open, _look;
        TextLine _pocketPart;
        PictureBox _pocketPic;
        InfoCard _pocketOut;
        List<string> _pocketPaths;      // the plate, and the one to match
        List<PocketPlan> _plans;        // what the preview found, best first
        PocketPlan Plan => _plans?[Math.Min(_look.Index, _plans.Count - 1)];
        bool _busy;
        List<Issue> _issueList = new();

        public event Action CardsToggled;
        public Action<Part> Place;

        public ShaperPanel(Core core)
        {
            _core = core;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Font = Theme.F(9f);

            var header = Stack(Theme.Bg, new Padding(12, 10, 12, 10),
                new TextLine("Shaper", false, 12f, FontStyle.Bold),
                _tabs);
            _tabs.Changed += () => Show((Page)_tabs.Selected);

            _pages[Page.Library] = LibraryPage();
            _pages[Page.Pockets] = PocketsPage();
            _pages[Page.Calculator] = CalculatorPage();
            _pages[Page.Check] = CheckPage();
            _pages[Page.Settings] = SettingsPage();
            foreach (var c in _pages.Values) { c.Dock = DockStyle.Fill; c.Visible = false; _body.Controls.Add(c); }

            var footer = Stack(Theme.Bg, new Padding(12, 6, 12, 6), _status);
            footer.Dock = DockStyle.Bottom;
            header.Dock = DockStyle.Top;
            Controls.Add(_body);
            Controls.Add(header);
            Controls.Add(footer);

            _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); Search(); };
            Show(Page.Library);
            LoadLibrary(false);
        }

        public void Show(Page page)
        {
            _tabs.Selected = (int)page;
            foreach (var (p, c) in _pages) c.Visible = p == page;
        }

        public void Say(string text)
        {
            _status.Text = text;
            try { _core.App.StatusBarText = text; } catch (Exception) { }
        }

        // Rows stacked top to bottom that size themselves; `fill` (if any) takes the rest.
        static TableLayoutPanel Stack(Color back, Padding pad, params Control[] rows) => StackFill(back, pad, null, rows);

        static TableLayoutPanel StackFill(Color back, Padding pad, Control fill, params Control[] rows)
        {
            var t = new TableLayoutPanel { ColumnCount = 1, BackColor = back, Padding = pad, AutoSize = fill == null, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var c in rows)
            {
                bool isFill = c == fill;
                t.RowStyles.Add(isFill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                c.Margin = new Padding(0, 0, 0, 8);
                if (isFill) c.Dock = DockStyle.Fill;
                else c.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
                t.Controls.Add(c);
            }
            return t;
        }

        static FlowLayoutPanel Row(params Control[] cs)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = true, BackColor = Theme.Panel, Margin = Padding.Empty };
            f.Controls.AddRange(cs);
            return f;
        }

        // --- library ------------------------------------------------------------------------------
        Control LibraryPage()
        {
            _query = new Field("Search: SKU, name, type…");
            _query.Box.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
            _query.Box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; PlaceCurrent(); } };
            _types = new ChipBar(Types.Select(t => t.Label));
            _types.Changed += Search;
            _count = new TextLine("");
            _grid = new TileGrid { Thumb = ThumbFor };
            _grid.Activated += p => PlacePart(p);
            var tools = Row(new PillButton("Folder…", ChooseLibrary), new PillButton("Re-index", () => LoadLibrary(true)));
            return StackFill(Theme.Panel, new Padding(12), _grid,
                _query, _types, _count, _grid, tools,
                new TextLine("Double-click to place. Bearings go into the hole you click next."));
        }

        Image ThumbFor(Part p)
        {
            string path = _core.Lib.AbsPath(p);
            if (_thumbs.TryGetValue(path, out var img)) return img;
            if (_loading.Add(path)) LoadThumb(path);
            return null;
        }

        void LoadThumb(string path)
        {
            var th = new Thread(() =>
            {
                Image img = null;
                try { img = Thumbs.Get(path, 192); } catch (Exception) { }
                if (IsHandleCreated) BeginInvoke(() => { _thumbs[path] = img; _grid.Invalidate(); });
            }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        void ChooseLibrary()
        {
            using var dlg = new FolderBrowserDialog { Description = "Your CAD library folder" };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            _core.Settings["library"] = dlg.SelectedPath;
            _core.SaveSettings();
            LoadLibrary(true);
        }

        // File-system only, so it runs off the UI thread.
        void LoadLibrary(bool rebuild)
        {
            string root = _core.LibraryRoot();
            if (root == "") { Say("Choose your CAD library folder (Library → Folder…)."); return; }
            var lib = new Library(root, Store.PathOf("library_index.json"));
            if (_core.Lib != null && string.Equals(_core.Lib.Root, root, StringComparison.OrdinalIgnoreCase)) lib.Parts = _core.Lib.Parts;
            Say(rebuild ? "Indexing library…" : "Loading library…");
            var th = new Thread(() =>
            {
                string err = null;
                try { lib.Load(rebuild); } catch (Exception e) { err = e.Message; }
                void Done()
                {
                    _core.Lib = lib;
                    Say(err ?? $"{lib.Parts.Count} parts in {root}");
                    Search();
                }
                if (IsHandleCreated) BeginInvoke(Done); else _core.Lib = lib;
            }) { IsBackground = true };
            th.Start();
        }

        public void Search()
        {
            if (_core.Lib == null) return;
            string q = _query.Box.Text.Trim(), type = Types[_types.Selected].Type;
            List<Part> hits;
            if (q == "" && type == "")
            {
                hits = _core.Recent();
                _count.Text = hits.Count > 0 ? "Recent" : "Type to search, or pick a type.";
            }
            else
            {
                hits = _core.Lib.Search(q, type, 150);
                _count.Text = _core.Lib.ClosestOnly ? "No exact match. Closest parts:"
                    : hits.Count == 150 ? "150+ parts" : $"{hits.Count} part{(hits.Count == 1 ? "" : "s")}";
            }
            _grid.SetItems(hits);
        }

        void PlaceCurrent()
        {
            if (_grid.Current is Part p) PlacePart(p);
        }

        void PlacePart(Part p)
        {
            try { Place?.Invoke(p); }
            catch (Exception e) { Say(e.Message); }
        }

        // --- pockets ----------------------------------------------------------------------------
        // Triangle-truss lightening pockets, planned and cut by the inventor-mcp Python code.
        Control PocketsPage()
        {
            Field Num(string v) { var f = new Field("") { Width = 70 }; f.Box.Text = v; f.Anchor = AnchorStyles.Left | AnchorStyles.Top; return f; }
            _web = Num("6"); _edge = Num("6"); _hole = Num("8"); _corner = Num("3.2");
            _style = new PillPicker("Style", new[] { "Uniform", "Spokes" });
            _open = new PillPicker("Openness", new[] { "Auto", "Tight", "Medium", "Open" }) { Visible = false };
            _look = new PillPicker("Look", new[] { "1" }) { Visible = false };
            var edit = new PillButton("Edit look", () =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{McpPockets.TastePath()}\"")); Say("Save the file, then Preview."); }
                catch (Exception e) { Say(e.Message); }
            }) { Visible = false };
            _style.Changed += () =>
            {
                var s = PocketSettings.For(_style.Index == 0 ? "uniform" : "spokes");
                string T(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
                (_web.Box.Text, _edge.Box.Text, _hole.Box.Text, _corner.Box.Text) = (T(s.Web), T(s.EdgeMargin), T(s.HoleMargin), T(s.CornerRadius));
                _open.Visible = edit.Visible = !s.Uniform;
                _look.Visible = false;
            };
            _look.Changed += () => { if (_plans != null) ShowPlan(); };
            _pocketPart = new TextLine("Select a plate (or two that pair up), then Preview.", false, 9f, FontStyle.Bold);
            _pocketOut = new InfoCard();
            _pocketPic = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Bg, MinimumSize = new Size(0, 160) };
            return StackFill(Theme.Panel, new Padding(12), _pocketPic,
                _pocketPart,
                Row(Labeled("Web (mm)", _web), Labeled("Edge", _edge), Labeled("Holes", _hole), Labeled("Corner R", _corner)),
                Row(_style, _open, _look, edit),
                Row(new PillButton("Preview", () => Pockets("plan", true), accent: true),
                    new PillButton("Apply", () => Pockets("apply", false)),
                    new PillButton("Remove", () => Pockets("remove", false))),
                _pocketOut,
                _pocketPic);
        }

        void Pockets(string action, bool fromSelection)
        {
            try
            {
                if (_busy) { Say("Still working on the last one."); return; }
                var app = _core.App;
                if (action == "remove")
                {
                    var removed = (_pocketPaths ?? _core.PocketParts()).SelectMany(p => PocketCad.Remove(app, p)).ToList();
                    _pocketOut.SetLines(removed.Count > 0 ? $"Removed {string.Join(", ", removed)}" : "No Shaper pockets on this part.");
                    Say(removed.Count > 0 ? "Pockets removed. Ctrl+Z brings them back." : "Nothing to remove.");
                    return;
                }
                if (action == "apply")
                {
                    if (_plans == null || !SameSettings(Plan.S, Settings()))
                    {
                        Say("Preview first (the settings changed since the last preview).");
                        return;
                    }
                    var lines = new List<string>();
                    foreach (var p in new[] { Plan, Plan.Match })
                    {
                        if (p == null) continue;
                        var r = PocketCad.Apply(app, p);
                        if (Plan.Match != null) lines.Add(p.Plate.Name);
                        lines.Add($"Cut {r.Pockets} pockets: {r.MassBeforeG - r.MassAfterG:0.0} g removed ({r.MassBeforeG:0.0} -> {r.MassAfterG:0.0} g)");
                        lines.Add($"{r.CornersFilleted}/{r.Corners} corners filleted, {r.Lines} lines + {r.Arcs} arcs, {r.Seconds:0.0} s");
                        if (r.Warning != null) lines.Add(r.Warning);
                        _pocketOut.SetLines(lines.ToArray());       // after each plate, in case the second one fails
                    }
                    Say(Plan.Match == null ? "Pockets cut. Ctrl+Z undoes the whole cut." : "Both plates cut. Ctrl+Z in each part undoes its cut.");
                    return;
                }
                // preview: read on Inventor's thread, search on worker threads, show here
                var settings = Settings();
                if (fromSelection || _pocketPaths == null) _pocketPaths = _core.PocketParts();
                if (settings.Uniform) _pocketPaths = _pocketPaths.Take(1).ToList();
                _pocketPart.Text = string.Join(" + ", _pocketPaths.Select(System.IO.Path.GetFileName));
                _pocketPart.Invalidate();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var plates = _pocketPaths.Select(p => PocketCad.ReadPlate(app, PocketCad.Find(app, p))).ToList();
                double readS = sw.Elapsed.TotalSeconds;
                Say(settings.Uniform ? "Planning pockets…" : "Planning pockets… (a few seconds)");
                _busy = true;
                System.Threading.Tasks.Task.Run(() => PocketCad.Compute(plates[0], settings, plates.Count > 1 ? plates[1] : null))
                    .ContinueWith(t => BeginInvoke(new Action(() =>
                {
                    _busy = false;
                    if (t.IsFaulted) { var e = t.Exception.GetBaseException(); Say("Pockets failed: " + e.Message); Log.Write("pockets: " + e); return; }
                    _plans = t.Result;
                    _look.Options = Enumerable.Range(1, _plans.Count).Select(i => $"{i} of {_plans.Count}").ToList();
                    _look.Index = 0;
                    _look.Visible = _plans.Count > 1;
                    ShowPlan();
                    Say($"Preview ready in {sw.Elapsed.TotalSeconds:0.0} s (read {readS:0.0} s, layout {Plan.Seconds:0.0} s).");
                })));
            }
            catch (Exception e) { _busy = false; Say(e.Message); Log.Write("pockets: " + e); }
        }

        void ShowPlan()
        {
            var old = _pocketPic.Image;
            _pocketPic.Image = PocketCad.Picture(Plan);
            old?.Dispose();
            var lines = new List<string>();
            foreach (var p in new[] { Plan, Plan.Match })
            {
                if (p == null) continue;
                if (Plan.Match != null) lines.Add(p.Plate.Name);
                lines.Add($"{p.Layout.Pockets.Count} pockets, about {p.RemovedG:0.0} g off ({p.PlateG:0.0} -> {p.PlateG - p.RemovedG:0.0} g)");
                lines.Add($"{p.Plate.ThicknessMm:0.###} mm plate, {p.Plate.Holes.Count} holes kept solid");
                if (p.Plate.Skipped != null) lines.Add($"Outline had curves I can't read ({p.Plate.Skipped}); keep-outs near them are approximate.");
                if (p.Plate.HadPockets) lines.Add("This part already has pockets; Apply replaces them.");
            }
            _pocketOut.SetLines(lines.ToArray());
        }

        PocketSettings Settings()
        {
            var inv = CultureInfo.InvariantCulture;
            double N(Field f, double def) => double.TryParse(f.Box.Text, NumberStyles.Float, inv, out var v) && v > 0 ? v : def;
            var s = PocketSettings.For(_style.Index == 0 ? "uniform" : "spokes");
            (s.Web, s.EdgeMargin, s.HoleMargin, s.CornerRadius) = (N(_web, s.Web), N(_edge, s.EdgeMargin), N(_hole, s.HoleMargin), N(_corner, s.CornerRadius));
            s.Taste = McpPockets.Taste();
            if (_open.Index > 0) s.Taste.Openness = (_open.Index - 1) / 2.0;
            s.MinWidth = Math.Max(s.MinWidth, 2 * s.CornerRadius);   // a pocket must fit two corner radii
            return s;
        }

        static bool SameSettings(PocketSettings a, PocketSettings b) =>
            a.Web == b.Web && a.EdgeMargin == b.EdgeMargin && a.HoleMargin == b.HoleMargin && a.CornerRadius == b.CornerRadius && a.Style == b.Style &&
            JsonSerializer.Serialize(a.Taste, new JsonSerializerOptions { IncludeFields = true }) == JsonSerializer.Serialize(b.Taste, new JsonSerializerOptions { IncludeFields = true });

        // --- calculator ---------------------------------------------------------------------------
        Control CalculatorPage()
        {
            _center = new Field("Center distance (mm)") { Width = 160 };
            _center.Box.Text = "100";
            _z1 = new Field("Teeth A") { Width = 80 };
            _z1.Box.Text = "18";
            _z2 = new Field("Teeth B") { Width = 80 };
            _z2.Box.Text = "36";
            _loop = new PillPicker("Belt", Calc.Belts.Keys.Concat(Calc.Chains.Keys));
            _gear = new PillPicker("Gears", Calc.Gears);
            _calcOut = new InfoCard();
            foreach (var f in new[] { _center, _z1, _z2 }) { f.Box.TextChanged += (_, _) => Calculate(); f.Anchor = AnchorStyles.Left | AnchorStyles.Top; }
            _loop.Changed += Calculate;
            _gear.Changed += Calculate;
            var gens = Row(Core.Generators.Keys.Select(g => (Control)new PillButton(g, () =>
            {
                try { _core.RunGenerator(g); } catch (Exception e) { Say(e.Message); }
            })).ToArray());
            var fields = Row(Labeled("Center (mm)", _center), Labeled("Teeth A", _z1), Labeled("Teeth B", _z2));
            var page = StackFill(Theme.Panel, new Padding(12), null,
                fields, Row(_loop, _gear), _calcOut,
                new TextLine("Click two parallel rims in the model for a belt card."),
                new TextLine("Inventor's generators", false, 8.5f, FontStyle.Bold), gens);
            Calculate();
            return page;
        }

        static Control Labeled(string label, Control c)
        {
            var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, BackColor = Theme.Panel, Margin = new Padding(0, 0, 8, 0) };
            var l = new TextLine(label) { Width = c.Width };
            t.Controls.Add(l);
            t.Controls.Add(c);
            return t;
        }

        void Calculate()
        {
            var inv = CultureInfo.InvariantCulture;
            if (!double.TryParse(_center.Box.Text, NumberStyles.Float, inv, out double c) || c <= 0 ||
                !int.TryParse(_z1.Box.Text, out int z1) || !int.TryParse(_z2.Box.Text, out int z2) || z1 < 4 || z2 < 4)
            {
                _calcOut.SetLines("Enter a center distance and two tooth counts.");
                return;
            }
            string name = _loop.Value;
            bool chain = Calc.Chains.ContainsKey(name);
            double pitch = chain ? Calc.Chains[name] : Calc.Belts[name];
            var lines = new List<string> { $"{name}, {z1}T : {z2}T at {c:0.00} mm" };
            foreach (var (count, center, delta) in Calc.SizeLoop(c, z1, z2, pitch, chain))
                lines.Add($"  {count}{(chain ? " links" : "T belt")} -> C {center:0.00} mm ({delta:+0.00;-0.00})");
            lines.Add($"Gears {z1}T + {z2}T, {_gear.Value}: C {Calc.GearCenter(z1, z2, _gear.Value):0.000} mm");
            _calcOut.SetLines(lines.ToArray());
        }

        // --- check --------------------------------------------------------------------------------
        Control CheckPage()
        {
            _issues = new CardList();
            _issues.Activated += i =>
            {
                try { _core.SelectByName(_issueList[i].Name); } catch (Exception e) { Say(e.Message); }
            };
            return StackFill(Theme.Panel, new Padding(12), _issues,
                Row(new PillButton("Check active assembly", Check, accent: true)),
                _issues,
                new TextLine("Broken constraints and fasteners with no constraints. Double-click to select it."));
        }

        public void Check()
        {
            try
            {
                _issueList = _core.Check();
                _issues.SetItems(_issueList.Select(i => (i.Name, $"{i.Kind}: {i.Detail}", true)).ToList());
                Say(_issueList.Count > 0 ? $"{_issueList.Count} issue(s)." : "No problems found.");
            }
            catch (Exception e) { Say(e.Message); }
        }

        // --- settings -----------------------------------------------------------------------------
        Control SettingsPage()
        {
            var cards = new PillPicker("Cards", new[] { "On", "Off" }, _core.Flag("cards", true) ? 0 : 1);
            cards.Changed += () => { _core.Settings["cards"] = cards.Index == 0; _core.SaveSettings(); CardsToggled?.Invoke(); };
            var sys = new PillPicker("Thread", new[] { "Metric", "Inch" }, _core.Setting("system", "metric") == "metric" ? 0 : 1);
            sys.Changed += () => { _core.Settings["system"] = sys.Index == 0 ? "metric" : "inch"; _core.SaveSettings(); };
            var head = new PillPicker("Head", new[] { "Socket", "Button" }, _core.Setting("head", "screw") == "screw" ? 0 : 1);
            head.Changed += () => { _core.Settings["head"] = head.Index == 0 ? "screw" : "button"; _core.SaveSettings(); };
            var nut = new PillPicker("Nut", new[] { "Nylock", "None" }, _core.Flag("nut", true) ? 0 : 1);
            nut.Changed += () => { _core.Settings["nut"] = nut.Index == 0; _core.SaveSettings(); };
            int ai = Math.Max(0, Array.FindIndex(Accents, a => a.Hex.Equals(_core.Setting("accent", "#22C55E"), StringComparison.OrdinalIgnoreCase)));
            var accent = new PillPicker("Accent", Accents.Select(a => a.Name), ai);
            accent.Changed += () =>
            {
                _core.Settings["accent"] = Accents[accent.Index].Hex;
                _core.SaveSettings();
                Theme.SetAccent(Accents[accent.Index].Hex);
                Repaint(this);
            };
            var keys = new InfoCard();
            keys.SetLines("Keys in the model",
                "Click a hole         card with what fits",
                "Enter                insert",
                "← →  /  Shift+← →    change a pill / pick one",
                "Tab, 1-9             another line",
                "Esc                  close the card",
                "Any letter           Inventor's own shortcut",
                "Ctrl+Shift+G         part search",
                "Ctrl+Shift+A         auto-assemble",
                "Ctrl+Shift+B         bolt",
                "Ctrl+Z               undo the whole insert");
            return StackFill(Theme.Panel, new Padding(12), null,
                new TextLine("Defaults", false, 8.5f, FontStyle.Bold),
                Row(cards, sys, head, nut, accent),
                keys);
        }

        static void Repaint(Control c)
        {
            c.Invalidate();
            foreach (Control ch in c.Controls) Repaint(ch);
        }
    }
}

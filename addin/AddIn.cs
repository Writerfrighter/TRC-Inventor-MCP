// Shaper: FRC/FTC assembly tools inside Inventor. Click hole edges in an assembly and a card
// by the pointer offers what fits, previewed in place; Enter inserts. A "Shaper" ribbon tab
// and a docked panel hold the library, calculator, check and settings.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Inventor;

namespace ShaperAddIn
{
    [ComVisible(true)]
    [Guid("92ED01A1-D11A-48AB-8AC5-AFBDB551466E")]
    public class AddIn : ApplicationAddInServer
    {
        const string ClientId = "{92ED01A1-D11A-48AB-8AC5-AFBDB551466E}";

        Inventor.Application _app;
        Core _core;
        ShaperPanel _panel;
        DockableWindow _dock;
        Cards _cards;
        SearchPopup _search;
        KeyHook _keys;
        UserInputEvents _input;
        ApplicationEvents _appEvents;
        readonly List<ButtonDefinition> _buttons = new();

        // Each step is separate, so one failing piece (logged to %LOCALAPPDATA%\Shaper\addin.log)
        // doesn't stop the rest of Shaper from loading.
        public void Activate(ApplicationAddInSite site, bool firstTime)
        {
            _app = site.Application;
            // Libraries Shaper ships (NetTopologySuite) sit next to it; Inventor doesn't look there.
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            {
                string f = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(AddIn).Assembly.Location) ?? "",
                    new System.Reflection.AssemblyName(e.Name).Name + ".dll");
                return System.IO.File.Exists(f) ? System.Reflection.Assembly.LoadFrom(f) : null;
            };
            Step("core", () =>
            {
                _core = new Core(_app);
                Theme.SetAccent(_core.Setting("accent", ""));
            });
            Step("panel", () =>
            {
                _panel = new ShaperPanel(_core);
                _panel.CardsToggled += () => { if (!_cards.Enabled) _cards.Close(); };
                var windows = _app.UserInterfaceManager.DockableWindows;
                try { _dock = windows["Shaper.Dock"]; }
                catch (Exception) { _dock = windows.Add(ClientId, "Shaper.Dock", "Shaper"); }
                _dock.AddChild(_panel.Handle);
                _dock.ShowVisibilityCheckBox = true;
                if (firstTime) Try(() => _dock.SetDockingState(DockingStateEnum.kDockRight));
            });
            Step("cards", () =>
            {
                _cards = new Cards(_core, Say);
                _search = new SearchPopup(_core, Say) { Place = PlacePart };
                if (_panel != null) _panel.Place = PlacePart;
                _input = _app.CommandManager.UserInputEvents;
                _input.OnSelect += OnSelect;
                _input.OnUnSelect += OnUnSelect;
                _appEvents = _app.ApplicationEvents;
                _appEvents.OnActivateDocument += OnDocumentEvent;
                _appEvents.OnSaveDocument += OnDocumentEvent;
                _keys = new KeyHook((IntPtr)_app.MainFrameHWND) { OnKey = OnKey };
            });
            Step("ribbon", () =>
            {
                var tab = Tab(_app.UserInterfaceManager.Ribbons["Assembly"]);
                Add(tab, "Insert", "Part Search", "Shaper.Search", "library", "Search your CAD library and place a part (A)", OpenSearch);
                Add(tab, "Insert", "Bolt", "Shaper.Bolt", "bolt", "Bolt a hole or a stack: click the hole edges (Ctrl+Shift+B)", () => OpenCard("bolt"), "Ctrl+Shift+B");
                Add(tab, "Insert", "Bearing", "Shaper.Bearing", "bearing", "Bearings that fit a hole: click its edge", () => OpenCard("bearing"));
                Add(tab, "Insert", "Shaft", "Shaper.Shaft", "shaft", "Shafts for two bores: click both bore edges", () => OpenCard("shaft"));
                Add(tab, "Insert", "Auto", "Shaper.Auto", "auto", "Auto-assemble: bearings, shafts and bolts for every hole stack the plates line up (Shift+A)", () => _cards.OpenAuto());
                Add(tab, "Tools", "Pockets", "Shaper.Pockets", "pockets", "Lightening pockets for the selected plate", () => ShowPanel(ShaperPanel.Page.Pockets));
                Add(tab, "Tools", "Calculator", "Shaper.Calc", "belt", "Belt, chain and gear calculator", () => ShowPanel(ShaperPanel.Page.Calculator));
                Add(tab, "Tools", "Check", "Shaper.Check", "check", "Broken constraints and loose fasteners", () => { ShowPanel(ShaperPanel.Page.Check); _panel.Check(); });
                Add(tab, "Tools", "Panel", "Shaper.Panel", "panel", "Show or hide the Shaper panel", () => _dock.Visible = !_dock.Visible);
                var part = Tab(_app.UserInterfaceManager.Ribbons["Part"]);
                Add(part, "Tools", "Pockets", "Shaper.Pockets", "pockets", "Lightening pockets for this plate", () => ShowPanel(ShaperPanel.Page.Pockets));
                Add(part, "CAM", "Add CAM", "Shaper.Cam", "cam", "The team's Omio router program on this flat plate, for the part's material: aluminum (20,000 rpm, 1270 mm/min, 1.27 mm per pass) or polycarbonate (22,000 rpm, 1905 mm/min, 2.54 mm per pass), with a 1/8\" bit", () => CamInventor.Start(_app, Say));
                Add(part, "Tools", "Panel", "Shaper.Panel", "panel", "Show or hide the Shaper panel", () => _dock.Visible = !_dock.Visible);
            });
            Log.Write("activated");
        }

        static void Step(string name, Action a)
        {
            try { a(); }
            catch (Exception e) { Log.Write($"activate/{name}: {e}"); }
        }

        static void Try(Action a)
        {
            try { a(); } catch (Exception) { }
        }

        void Say(string text)
        {
            if (_panel != null) _panel.Say(text);
            else Try(() => _app.StatusBarText = text);
        }

        void ShowPanel(ShaperPanel.Page page)
        {
            _dock.Visible = true;
            _panel.Show(page);
        }

        void OpenCard(string prefer)
        {
            if (_cards.IsOpen) _cards.Close();
            _cards.Open(_core.SelectedHoles(), prefer);
        }

        void OpenSearch()
        {
            if (_core.ActiveAssemblyOrNull() == null) { Say("Open an assembly first."); return; }
            _search.Open(new OwnerWindow((IntPtr)_app.MainFrameHWND));
        }

        // --- events -----------------------------------------------------------------------------
        void OnSelect(ObjectsEnumerator just, ref ObjectCollection more, SelectionDeviceEnum device, Point model, Point2d view, Inventor.View v)
        {
            if (_cards == null || device != SelectionDeviceEnum.kGraphicsWindowSelection) return;
            var picked = new List<object>();
            foreach (object o in just) picked.Add(o);
            _cards.IdleSelected(picked, Core.ToArray(model));
        }

        void OnUnSelect(ObjectsEnumerator unselected, SelectionDeviceEnum device, Point model, Point2d view, Inventor.View v) { }

        // Library and part search: a bearing goes into the hole you click next; anything else
        // follows the cursor (Inventor's Place Component).
        void PlacePart(Part p)
        {
            if (p.type == "bearing" && p.path.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase))
            {
                if (_cards.IsOpen) _cards.Close();
                _cards.Open(_core.SelectedHoles(), "bearing", p);
                Say($"Click the hole for {p.Title}.");
                return;
            }
            _core.NativePlace(_core.Lib.AbsPath(p));
            Say($"Placing {p.Title}: click to drop it.");
        }

        void OnDocumentEvent(_Document doc, EventTimingEnum timing, NameValueMap context, out HandlingCodeEnum handling)
        {
            handling = HandlingCodeEnum.kEventNotHandled;
            // only documents you can see: Shaper saving a part it just generated (a shaft, a spacer)
            // while previewing fired this too and closed the card mid-preview
            bool shown;
            try { shown = doc.Views.Count > 0; } catch (Exception) { shown = true; }
            if (timing == EventTimingEnum.kBefore && shown) _cards?.Close();
        }

        bool OnKey(Keys key, bool shift)
        {
            if (_cards != null && _cards.IsOpen) return _cards.Key(key, shift);
            if (key == Keys.A && shift && !KeyHook.Ctrl && _core.ActiveAssemblyOrNull() != null && Idle())
            {
                _cards.OpenAuto();
                return true;
            }
            if (key == Keys.A && !shift && !KeyHook.Ctrl && _core.ActiveAssemblyOrNull() != null && Idle())
            {
                OpenSearch();
                return true;
            }
            return false;
        }

        bool Idle()
        {
            try
            {
                string c = _app.CommandManager.ActiveCommand ?? "";
                return c == "" || c.StartsWith("AppSelect", StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        // --- ribbon -----------------------------------------------------------------------------
        static RibbonTab Tab(Ribbon ribbon)
        {
            foreach (RibbonTab t in ribbon.RibbonTabs)
                if (t.InternalName == "Shaper.Tab") return t;
            return ribbon.RibbonTabs.Add("Shaper", "Shaper.Tab", ClientId);
        }

        readonly HashSet<string> _hooked = new();

        void Add(RibbonTab tab, string panelName, string label, string name, string icon, string tip, Action act, string key = "")
        {
            try
            {
                var defs = _app.CommandManager.ControlDefinitions;
                ButtonDefinition btn = null;
                foreach (ControlDefinition d in defs)
                    if (d.InternalName == name) { btn = d as ButtonDefinition; break; }
                if (btn == null)
                {
                    object small = null, large = null;
                    try { small = Icons.Small(icon); large = Icons.Large(icon); }
                    catch (Exception e) { Log.Write($"icon {icon}: {e.Message}"); }
                    btn = small != null
                        ? defs.AddButtonDefinition(label, name, CommandTypesEnum.kShapeEditCmdType, ClientId, tip, tip, small, large, ButtonDisplayEnum.kAlwaysDisplayText)
                        : defs.AddButtonDefinition(label, name, CommandTypesEnum.kShapeEditCmdType, ClientId, tip, tip, Type.Missing, Type.Missing, ButtonDisplayEnum.kAlwaysDisplayText);
                }
                if (_hooked.Add(name))  // one handler, however many ribbons show the button
                btn.OnExecute += _ =>
                {
                    try { act(); }
                    catch (Exception e) { Say("Error: " + e.Message); Log.Write($"{name}: {e}"); }
                };
                if (key != "") Try(() => btn.OverrideShortcut = key);  // taken: rebind in Customize
                _buttons.Add(btn);

                string id = "Shaper.Panel." + panelName.Replace(" ", "");
                RibbonPanel panel = null;
                foreach (RibbonPanel p in tab.RibbonPanels)
                    if (p.InternalName == id) { panel = p; break; }
                panel ??= tab.RibbonPanels.Add(panelName, id, ClientId);
                foreach (CommandControl cc in panel.CommandControls)
                    if (cc.InternalName == name) return;
                panel.CommandControls.AddButton(btn, true);
            }
            catch (Exception e) { Log.Write($"ribbon {name}: {e}"); }
        }

        public void Deactivate()
        {
            Try(() => _cards?.Close());
            Try(() => _keys?.Dispose());
            Try(() =>
            {
                if (_input != null) { _input.OnSelect -= OnSelect; _input.OnUnSelect -= OnUnSelect; }
                if (_appEvents != null) { _appEvents.OnActivateDocument -= OnDocumentEvent; _appEvents.OnSaveDocument -= OnDocumentEvent; }
            });
            _buttons.Clear();
            Try(() => _panel?.Dispose());
            _app = null;
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        public void ExecuteCommand(int commandID) { }
        // Lets a script outside Inventor run the same in-process auto plan: Automation.AutoReport()
        public object Automation => new ShaperAutomation(_cards, _app);
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public class ShaperAutomation
    {
        readonly Cards _cards;
        readonly Inventor.Application _app;
        internal ShaperAutomation(Cards cards, Inventor.Application app) { _cards = cards; _app = app; }
        public string Version() => typeof(ShaperAutomation).Assembly.GetName().Version.ToString();
        public string AutoReport() { try { return _cards?.AutoReport() ?? "Shaper isn't started"; } catch (Exception e) { return "FAILED: " + e; } }

        // The MCP server's lightening-pocket tools, in-process (McpPockets): plan, poll until it's done, apply, remove.
        public string PlanPockets(string path, string settingsJson) => McpPockets.Start(_app, path, settingsJson);
        public string PocketPlan(string id) => McpPockets.Poll(id);
        public string ApplyPockets(string id) => McpPockets.Apply(_app, id);
        public string RemovePockets(string path) => McpPockets.Remove(_app, path);

        // The MCP server's auto-assembly tools (McpAuto): plan the active assembly, then insert that plan's lines
        // ("[1,3]", or "null" for every line used by default).
        public string PlanAuto() => _cards?.PlanAuto() ?? McpPockets.Err("Shaper isn't started.");
        public string PlanAutoStandoffs() => _cards?.PlanAuto(standoffs: true) ?? McpPockets.Err("Shaper isn't started.");
        public string ApplyAuto(string id, string linesJson) => _cards?.ApplyAuto(id, linesJson) ?? McpPockets.Err("Shaper isn't started.");

        // The MCP server's part tools (McpCards).
        public string SearchParts(string query, string kind, int limit) => _cards?.SearchParts(query, kind, limit) ?? McpPockets.Err("Shaper isn't started.");
        public string InsertPart(object a, object b, string json) => _cards?.InsertPart(a, b, json) ?? McpPockets.Err("Shaper isn't started.");
        public string SizeDrive(double centerMm, int teethA, int teethB, string drive) => Cards.SizeDrive(centerMm, teethA, teethB, drive);
        public string CheckHardware() => _cards?.CheckHardware() ?? McpPockets.Err("Shaper isn't started.");
    }
}

// What happens when you click hole edges: a card by the pointer offers what fits (bolt,
// bearing, shaft, belt), the active option is previewed in the model as a see-through
// ghost, and Enter inserts it. While the card is open an interaction session runs, so the
// preview never touches undo and further clicks on edges update the card.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using Inventor;

namespace ShaperAddIn
{
    class OwnerWindow : IWin32Window
    {
        public OwnerWindow(IntPtr h) { Handle = h; }
        public IntPtr Handle { get; }
    }

    partial class Cards
    {
        readonly Core _core;
        readonly Action<string> _say;
        readonly CardForm _card = new();
        readonly IWin32Window _owner;
        readonly List<Edge> _edges = new();
        readonly System.Windows.Forms.Timer _debounce = new() { Interval = 150 };
        InteractionEvents _ie;
        SelectEvents _sel;
        string _prefer;
        Part _bearing;                         // a bearing picked in the library: seat this one
        bool _auto;                            // auto-assemble plan: every line is inserted
        List<object> _idlePicked = new();
        double[] _idleClick;

        public Cards(Core core, Action<string> say)
        {
            _core = core;
            _say = say;
            _owner = new OwnerWindow((IntPtr)core.App.MainFrameHWND);
            _card.LineClicked += i => SelectLine(i);
            _card.PillClicked += (i, dir) => { _card.ActivePill = i; ChangePill(dir); };
            _card.PillTyping += i => { StopTyping(); _card.ActivePill = i; if (ActivePillObj is Pill p) p.Typing = ""; _card.Relayout(); };
            _card.InsertClicked += Insert;
            _debounce.Tick += (_, _) => { _debounce.Stop(); FromSelection(); };
        }

        public bool Enabled => _core.Flag("cards", true);
        public bool IsOpen => _card.Visible;
        CardLine ActiveLine => _card.Active < _card.Lines.Count ? _card.Lines[_card.Active] : null;

        // --- opening --------------------------------------------------------------------------
        public void IdleSelected(List<object> picked, double[] click)
        {
            if (_ie != null || !Enabled) return;
            _idlePicked = picked;
            _idleClick = click;
            _debounce.Stop();
            _debounce.Start();
        }

        bool Idle()
        {
            try
            {
                string c = _core.App.CommandManager.ActiveCommand ?? "";
                return c == "" || c.StartsWith("AppSelect", StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        void FromSelection()
        {
            if (_ie != null || !Enabled || !Idle() || _core.ActiveAssemblyOrNull() == null) return;
            var edges = new List<Edge>();
            foreach (var o in _idlePicked.Take(2))
                if (_core.ResolveHole(o, _idleClick, edges.Count > 0 ? Core.EdgeCenter(edges[0]) : null) is Edge e) edges.Add(e);
            if (edges.Count > 0) Open(edges, null);
        }

        // prefer: "bolt", "bearing", "shaft" or null. No edges: the card asks for clicks.
        public void Open(List<Edge> edges, string prefer, Part bearing = null)
        {
            if (_core.ActiveAssemblyOrNull() == null) { _say("Open an assembly first."); return; }
            _prefer = bearing != null ? "bearing" : prefer;
            _bearing = bearing;
            _edges.Clear();
            _edges.AddRange(edges.Take(2));
            StartInteraction();
            Rebuild(true);
        }

        void StartInteraction()
        {
            if (_ie != null) return;
            _ie = _core.App.CommandManager.CreateInteractionEvents();
            _ie.StatusBarText = "Shaper: click hole edges · Enter inserts · Esc closes";
            _sel = _ie.SelectEvents;
            _sel.AddSelectionFilter(SelectionFilterEnum.kPartEdgeCircularFilter);
            _sel.AddSelectionFilter(SelectionFilterEnum.kPartFaceCylindricalFilter);
            _sel.OnSelect += OnSelect;
            _ie.OnTerminate += OnTerminate;
            _ie.Start();
            Highlight();
        }

        void Highlight()
        {
            if (_sel == null) return;
            try { _sel.ResetSelections(); } catch (Exception) { }
            foreach (var e in _edges)
                try { _sel.AddToSelectedEntities(e); } catch (Exception) { }
        }

        void OnSelect(ObjectsEnumerator just, SelectionDeviceEnum device, Point model, Point2d view, Inventor.View v)
        {
            if (_auto) return;   // the plan came from the whole assembly, not from clicks
            try
            {
                foreach (object picked in just)
                {
                    var far = _edges.Count == 1 ? Core.EdgeCenter(_edges[0]) : null;
                    var o = _core.ResolveHole(picked, Core.ToArray(model), far);
                    if (o == null || !Core.TryCircle(o, out var c, out _, out var r)) continue;
                    // a third click starts over; clicking the same rim twice does nothing
                    if (_edges.Any(x => Core.TryCircle(x, out var c2, out _, out var r2) && Core.Len(Core.Sub(c, c2)) < 1e-6 && Math.Abs(r - r2) < 1e-6))
                        continue;
                    if (_edges.Count >= 2) _edges.Clear();
                    _edges.Add(o);
                }
                Highlight();
                Rebuild(false);
            }
            catch (Exception e) { Log.Write("select: " + e); }
        }

        void OnTerminate() => Close();

        public void Close()
        {
            _card.Hide();
            ClearPreview();
            var ie = _ie;
            _ie = null;
            if (ie != null)
            {
                try { _sel.OnSelect -= OnSelect; ie.OnTerminate -= OnTerminate; ie.Stop(); } catch (Exception e) { Log.Write("stop: " + e.Message); }
                try { _core.App.ActiveView?.Update(); } catch (Exception) { }
            }
            _sel = null;
            _edges.Clear();
            _bearing = null;
            _auto = false;
        }

        // --- lines --------------------------------------------------------------------------------
        void Rebuild(bool place)
        {
            var lines = BuildLines();
            _card.Lines = lines;
            int pref = _prefer == null ? -1 : lines.FindIndex(l => l.Kind == _prefer);
            _card.Active = Math.Max(0, pref);
            _card.ActivePill = 0;
            _card.Relayout();
            if (place || !_card.Visible) _card.PlaceNear(Cursor.Position);
            if (!_card.Visible) _card.Show(_owner);
            Preview();
        }

        List<CardLine> BuildLines()
        {
            var lines = new List<CardLine>();
            if (_edges.Count == 0)
            {
                lines.Add(_bearing != null
                    ? new CardLine { Kind = "bearing", Title = $"Seat {Short(_bearing.Title)}: click its hole", Note = "Click the hole's face or edge." }
                    : new CardLine { Title = "Click a hole", Note = "Two holes: a bolt through a stack, a shaft, or a belt between them." });
                return lines;
            }
            Edge e1 = _edges[0], e2 = _edges.Count > 1 ? _edges[1] : null;
            Core.TryCircle(e1, out var c1, out var n1, out var r1);
            bool coaxial = false, parallel = false;
            double along = 0, radial = 0;
            double[] c2 = null;
            double r2 = 0;
            if (e2 != null)
            {
                Core.TryCircle(e2, out c2, out var n2, out r2);
                parallel = Math.Abs(Core.Dot(n1, n2)) > 0.999;
                var off = Core.Sub(c2, c1);
                along = Core.Dot(off, n1);
                radial = Core.Len(Core.Sub(off, Core.Mul(n1, along)));
                coaxial = parallel && radial < 0.02;
            }

            CardLine bolt = null, bearing = null;
            if (e2 == null || coaxial) bolt = Safe(() => BoltLine(e1, e2));
            if (e2 == null) bearing = Safe(() => BearingLine(e1));
            // A big hole (or a bearing picked in the library) is for a bearing first.
            if (bearing != null && (_bearing != null || bolt == null || bolt.Error != null || r1 * 20 > 9)) { lines.Add(bearing); bearing = null; }
            if (bolt != null) lines.Add(bolt);
            if (bearing != null) lines.Add(bearing);
            if (coaxial && Math.Abs(along) > 0.1)
                if (Safe(() => ShaftLine(c1, c2, n1, Math.Abs(along) * 10, e1)) is CardLine s) lines.Add(s);
            if (e2 != null && parallel && !coaxial)
                lines.Add(BeltLine(e1, e2, radial * 10, r1 * 10, r2 * 10));
            if (e2 != null && !parallel)
                lines.Add(new CardLine { Title = "Those edges aren't parallel", Note = "Pick two rims on the same axis, or two parallel ones for a belt." });
            if (lines.Count == 0)
                lines.Add(new CardLine { Title = $"Nothing fits a {r1 * 20:0.##} mm hole", Note = "No screw or library bearing matches it." });
            return lines;
        }

        static CardLine Safe(Func<CardLine> make)
        {
            try { return make(); }
            catch (Exception e) { Log.Write("line: " + e); return null; }
        }

        static string Fmt(double mm, string sys) => sys == "metric" ? $"{mm:0.#} mm" : $"{mm / 25.4:0.###}\"";

        const string TappedStandoff = "Tapped standoff";

        // Tapped standoffs instead of bolts, nuts and spacers, wherever they fit.
        internal static void UseStandoffs(IEnumerable<CardLine> lines)
        {
            foreach (var l in lines)
                if (l.Pills.FirstOrDefault(p => p.Label == "Nut") is Pill nut && nut.Options.IndexOf(TappedStandoff) is int i and >= 0)
                {
                    nut.Index = i;
                    l.Changed(nut);
                }
        }

        // nutAlways: auto mode, where a bolt through clearance holes needs a nut whatever the card last used
        // standoffs: nothing but air between the two holes' plates, so a tapped standoff can go there
        CardLine BoltLine(Edge e1, Edge e2, bool nutAlways = false, bool standoffs = true)
        {
            var line = new CardLine { Kind = "bolt" };
            var pLen = new Pill { Label = "Length" };
            var pHead = new Pill { Label = "Head", Options = { "Socket", "Button" }, Index = _core.Setting("head", "screw") == "screw" ? 0 : 1 };
            var pNut = new Pill { Label = "Nut", Options = { "Nylock", "None" }, Index = nutAlways || _core.Flag("nut", true) ? 0 : 1 };
            var pSys = new Pill { Label = "Thread" };
            string thread = null;  // null until picked: Shaper chooses (10-24, or 10-32 in COTS parts)
            line.Pills.AddRange(new[] { pLen, pHead, pNut, pSys });
            BoltPlan plan = null;
            StandoffPlan standoff = null;
            double? len = null;
            StandoffPlan Standoff() => _core.PlanStandoff(e1, e2, _core.BoltSystem(e1), pHead.Index == 0 ? "screw" : "button", thread);

            void Plan()
            {
                standoff = null;
                try
                {
                    if (pNut.Value == TappedStandoff)
                    {
                        plan = null;
                        standoff = Standoff() ?? throw new ShaperException("A tapped standoff doesn't fit here with this thread.");
                        var (a, b) = (standoff.A, standoff.B);
                        string s = a.Thread.Sys, la = Fmt(a.Screw.Len.Value, s), lb = Fmt(b.Screw.Len.Value, s);
                        pSys.Options = a.Threads;
                        pSys.Index = a.Threads.IndexOf(a.Thread.Name);
                        pLen.Options = new() { la };
                        pLen.Index = 0;
                        line.Title = $"Tapped standoff: {a.Thread.Name} x {Fmt(standoff.LenMm, s)} + {(la == lb ? "2 " : "")}{(a.Head == "screw" ? "SHCS" : "BHCS")} x {la}{(la == lb ? "" : " and " + lb)}";
                        line.Note = $"{standoff.OdMm:0.##} mm OD, generated, aluminum, tapped {(standoff.Through ? "through" : $"{standoff.TapMm:0.#} mm deep each end")} · {a.Screw.Len.Value - a.Grip * 10:0.#} mm of thread · no nut or spacer";
                        line.Error = null;
                        return;
                    }
                    plan = _core.PlanBolt(e1, e2, _core.BoltSystem(e1), pHead.Index == 0 ? "screw" : "button", pNut.Index == 0, len, thread);
                    string sys = plan.Thread.Sys;
                    pSys.Options = plan.Threads;
                    pSys.Index = plan.Threads.IndexOf(plan.Thread.Name);
                    pLen.Options = plan.Screws.Select(r => Fmt(r.Len.Value, sys)).ToList();
                    pLen.Index = plan.Screws.IndexOf(plan.Screw);
                    line.Title = $"{(plan.Two ? "Bolt the stack" : "Bolt")}: {plan.Thread.Name} {(plan.Head == "screw" ? "SHCS" : "BHCS")} x {Fmt(plan.Screw.Len.Value, sys)}"
                                 + (plan.Nut ? " + nylock" : "");
                    var notes = new List<string> { $"{plan.Grip * 10:0.##} mm {(plan.ThreadMm != null ? "to the thread" : "stack")}", $"needs {Fmt(plan.NeedMm, sys)}" };
                    if (plan.Nut && plan.Screw.Len < plan.NeedMm - 1e-6) notes.Add("too short for a full nut");
                    if (plan.Tapped) notes.Add("hole looks tapped: no nut");
                    if (plan.ThreadMm is double hold) notes.Add($"{(hold < plan.Thread.Nominal - 0.05 ? "⚠ only " : "")}{hold:0.#} mm of thread");
                    if (plan.HeadSwapped) notes.Add("no button head that long: socket head");
                    if (plan.GapMm is double gap) notes.Add($"{gap:0.##} mm gap: add a spacer");
                    line.Note = string.Join(" · ", notes);
                    line.Error = null;
                }
                catch (Exception e)
                {
                    plan = null;
                    line.Title = "Bolt";
                    line.Error = e is ShaperException ? e.Message : "Couldn't plan the bolt: " + e.Message;
                }
            }

            Plan();
            if (plan == null && line.Error != null && line.Error.StartsWith("No screw fits")) return null;
            if (standoffs && e2 != null && plan is not { Tapped: true })
                try { if (Standoff() != null) pNut.Options.Add(TappedStandoff); }
                catch (Exception e) { Log.Write("standoff: " + e.Message); }   // no screws that suit it: not offered
            line.Changed = p =>
            {
                len = p == pLen && plan != null ? plan.Screws[pLen.Index].Len : null;
                if (p != pLen)
                {
                    _core.Settings["head"] = pHead.Index == 0 ? "screw" : "button";
                    if (pNut.Value != TappedStandoff) _core.Settings["nut"] = pNut.Index == 0;   // it depends on the gap: not a default
                    if (p == pSys)
                    {
                        thread = pSys.Value;
                        _core.Settings["system"] = thread.StartsWith("M") ? "metric" : "inch";
                    }
                    _core.SaveSettings();
                }
                Plan();
            };
            line.Preview = () => standoff != null ? _core.PreviewStandoff(standoff) : plan == null ? null : _core.PreviewBolt(plan);
            line.Commit = () =>
            {
                if (standoff != null) { _core.CommitStandoff(standoff); return line.Title; }
                string warn = _core.CommitBolt(plan);
                return line.Title.Substring(line.Title.IndexOf(':') + 2) + (warn != "" ? ". " + warn : "");
            };
            return line;
        }

        CardLine BearingLine(Edge e1, bool driveFirst = false)
        {
            HoleInfo h;
            try { h = _core.Hole(e1); } catch (ShaperException) { return null; }
            double dia = h.Radius * 20;
            var found = _core.BearingsForHole(dia);
            if (_bearing != null)
            {
                found.RemoveAll(p => p.path == _bearing.path);
                found.Insert(0, _bearing);  // the one picked in the library first, others that fit after
            }
            if (found.Count == 0) return null;
            // auto-assembly: bearings for drive shafts (8 mm REX, hex) before round-bore ones
            if (driveFirst) found = found.OrderBy(BoreRank).ToList();
            var pB = new Pill { Label = "Bearing", Options = found.Select(p => Short(p.Title)).ToList() };
            var line = new CardLine { Kind = "bearing", Pills = { pB } };
            void Update()
            {
                var p = found[pB.Index];
                line.Title = p.Title;
                line.Note = $"{dia:0.###} mm hole · {p.sku} {p.vendor}" + (found.Count > 1 ? $" · {found.Count} fit" : "");
            }
            Update();
            line.Changed = _ => Update();
            line.Preview = () => _core.PreviewBearing(_core.Lib.AbsPath(found[pB.Index]), h);
            line.Commit = () =>
            {
                var p = found[pB.Index];
                string warn = _core.CommitBearing(_core.Lib.AbsPath(p), e1);
                return p.Title + (warn != "" ? ". " + warn : "");
            };
            return line;
        }

        CardLine ShaftLine(double[] c1, double[] c2, double[] dir, double spanMm, Edge bore, string prefer = null, double flangeMm = 0)
        {
            // FRC hex shafts are cut from stock, so they're generated to length; FTC uses stock shafts
            if (Core.Bores.FirstOrDefault(b => b.Hex && b.Name == prefer && !prefer.Contains("mm")) is Bore frc) return CutShaftLine(c1, c2, dir, spanMm, bore, frc, flangeMm);
            var all = _core.ShaftsForSpan(spanMm);
            if (all.Count == 0) return null;
            var profiles = all.GroupBy(Core.Profile).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            var pProf = new Pill { Label = "Profile", Options = profiles, Index = Math.Max(0, profiles.IndexOf(prefer ?? "")) };
            var pShaft = new Pill { Label = "Shaft" };
            var line = new CardLine { Kind = "shaft", Pills = { pShaft, pProf } };
            var mid = Core.Mul(Core.Add(c1, c2), 0.5);
            List<Part> cands = null;
            void Update(bool profileChanged)
            {
                if (profileChanged || cands == null)
                {
                    cands = all.Where(p => Core.Profile(p) == pProf.Value).ToList();
                    pShaft.Options = cands.Select(p => $"{p.dims.box[2]:0.#} mm").ToList();
                    pShaft.Index = 0;
                }
                var s = cands[pShaft.Index];
                line.Title = s.Title;
                line.Note = $"{s.dims.box[2]:0.#} mm long, {pProf.Value} · span {spanMm:0.#} mm"
                            + (prefer != null && !profiles.Contains(prefer) ? $" · no {prefer} shaft in the library" : "");
            }
            Update(true);
            line.Changed = p => Update(p == pProf);
            line.Preview = () => _core.PreviewShaft(_core.Lib.AbsPath(cands[pShaft.Index]), mid, dir);
            line.Commit = () =>
            {
                var s = cands[pShaft.Index];
                bool mated = _core.CommitShaft(_core.Lib.AbsPath(s), mid, dir, bore);
                return s.Title + (mated ? "" : " (placed; its axis isn't an origin axis, so not constrained)");
            };
            return line;
        }

        static readonly (string Name, double Mm)[] ShaftEnds = { ("flush", 0), ("1/8 in", 3.175), ("1/4 in", 6.35), ("1/2 in", 12.7), ("1 in", 25.4) };

        // A generated hex shaft: the span plus the same overhang past each outer face.
        CardLine CutShaftLine(double[] c1, double[] c2, double[] dir, double spanMm, Edge bore, Bore hex, double flangeMm = 0)
        {
            // default: out to the bearings' flanges, where the end screws' flanges clamp them (else 1/4 in)
            var ends = (flangeMm > 0 ? new[] { ("to bearings", Math.Round(flangeMm, 2)) } : Array.Empty<(string, double)>()).Concat(ShaftEnds).ToArray();
            var pEnds = new Pill { Label = "Past each side", Options = ends.Select(e => e.Item1).ToList(), Index = flangeMm > 0 ? 0 : 2 };   // else 1/4 in
            var pStock = new Pill { Label = "Stock", Options = { "ThunderHex", "Sharp hex" } };
            var pRetain = new Pill { Label = "Shaft ends", Options = { "Flanged screw", "None" } };
            var line = new CardLine { Kind = "shaft", Pills = { pEnds, pStock, pRetain } };
            bool Retain() => pRetain.Index == 0;
            bool Rounded() => pStock.Index == 0;
            string tap = hex.Name.StartsWith("1/2") ? "1/4-20" : "#10-32";
            var mid = Core.Mul(Core.Add(c1, c2), 0.5);
            double Len() => Math.Round(spanMm + 2 * ends[pEnds.Index].Item2, 1);
            void Update()
            {
                line.Title = $"Shaft, {hex.Name} {(Rounded() ? "ThunderHex" : "hex")} x {Len():0.#} mm (generated)";
                line.Note = $"span {spanMm:0.#} mm + {ends[pEnds.Index].Item1} ({ends[pEnds.Index].Item2:0.##} mm) each side · ends tapped {tap}"
                            + (Retain() ? $", a {tap} flanged button head in each" : "");
            }
            Update();
            line.Changed = _ => Update();
            line.Preview = () =>
            {
                var items = _core.PreviewShaft(_core.ShaftFile(hex, Len(), Rounded()), mid, dir);
                if (Retain()) items.AddRange(_core.PreviewShaftEnds(mid, dir, Len(), hex));
                return items;
            };
            line.Commit = () =>
            {
                _core.CommitShaft(_core.ShaftFile(hex, Len(), Rounded()), mid, dir, bore, out var shaft);
                if (Retain() && shaft != null) _core.CommitShaftEnds(shaft, mid, dir, Len(), hex);
                return line.Title;
            };
            return line;
        }

        // Two parallel rims: a belt (or chain) between them. Belts insert a pulley on each rim,
        // from the library when one matches or generated, plus the belt; chains are size info only.
        // boreA / boreB: a pulley's own bore when it isn't the Bore pill's (one on a motor shaft)
        CardLine BeltLine(Edge e1, Edge e2, double centerMm, double rA, double rB, string type = null, string bore = null,
                          double midA = double.NaN, double midB = double.NaN, string boreA = null, string boreB = null, bool fixedTeeth = false)
        {
            // fixedTeeth: auto mode, where the layout sketch's pitch circles set the tooth counts
            var allTypes = Core.BeltProfiles.Select(b => b.Name).Concat(Calc.Chains.Keys).ToList();
            var pType = new Pill { Label = "Type", Options = allTypes, Index = Math.Max(0, allTypes.IndexOf(type ?? _core.Setting("belt", "GT2 3mm"))) };
            var allTeeth = Enumerable.Range(8, 113).Select(t => $"{t}T").ToList();  // 8..120
            double Pitch() => Calc.Chains.TryGetValue(pType.Value, out var c) ? c : Core.BeltProfiles.First(b => b.Name == pType.Value).Pitch;
            int Guess(double r) => Math.Clamp((int)Math.Round(2 * Math.PI * r / Pitch()), 8, 120);
            var pA = new Pill { Label = "A", Options = allTeeth, Index = Guess(rA) - 8, Typed = true };
            var pB = new Pill { Label = "B", Options = allTeeth, Index = Guess(rB) - 8, Typed = true };
            var widths = new[] { 6, 9, 12, 15, 20, 25, 30 };
            var pW = new Pill { Label = "Width", Options = widths.Select(w => $"{w} mm").ToList() };
            var bores = Core.Bores.Select(b => b.Name).ToList();
            string boreDefault = _core.Setting("system", "metric") == "metric" ? "8mm REX" : "1/2\" hex";
            var pBore = new Pill { Label = "Bore", Options = bores, Index = Math.Max(0, bores.IndexOf(bore ?? _core.Setting("bore", boreDefault))) };
            var spacers = Core.Spacers.Select(s => s == 0 ? "None" : $"{s:0.#} mm").ToList();
            var pSpacer = new Pill { Label = "Spacers", Options = spacers, Index = Math.Max(0, spacers.IndexOf(_core.Setting("spacer", "None"))) };
            var sources = new List<string> { "COTS or generated", "COTS only" };
            var pCots = new Pill { Label = "Pulleys", Options = sources, Index = _core.Setting("pulleys", "") == "cots" ? 1 : 0 };
            var pSrcA = new Pill { Label = "A from" };
            var pSrcB = new Pill { Label = "B from" };
            var line = new CardLine { Kind = "belt" };
            List<Part> libA = new(), libB = new();
            BeltProfile prof = null;
            string lastType = null;
            int Teeth(Pill p) => int.Parse(p.Value.TrimEnd('T'));

            // Keep a pill's value when its list changes; otherwise the closest number (or the first).
            static void Reoptions(Pill p, List<string> opts)
            {
                string keep = p.Value;
                p.Options = opts;
                int i = opts.IndexOf(keep);
                if (i < 0 && int.TryParse(keep.TrimEnd('T'), out int want) && opts.Count > 0)
                    i = opts.Select((o, k) => (d: Math.Abs(int.Parse(o.TrimEnd('T')) - want), k)).Min().k;
                p.Index = Math.Max(0, i);
            }

            void Update()
            {
                bool cots = pCots.Index == 1;
                // COTS only: just the belt types and tooth counts the library has pulleys for
                var cotsTypes = Core.BeltProfiles.Where(b => _core.LibraryTeeth(b).Count > 0).Select(b => b.Name).ToList();
                if (cots && cotsTypes.Count == 0) { line.Error = "The library has no belt pulleys; allow generated pulleys."; cots = false; }
                Reoptions(pType, cots ? cotsTypes : allTypes);
                string name = pType.Value;
                prof = Core.BeltProfiles.FirstOrDefault(b => b.Name == name);
                if (prof != null && name != lastType)   // a new type starts at its usual width
                    pW.Index = Array.IndexOf(widths, widths.OrderBy(w => Math.Abs(w - prof.Width)).First());
                lastType = name;
                bool chain = prof == null;
                var cotsTeeth = cots && !chain ? _core.LibraryTeeth(prof).Select(z => $"{z}T").ToList() : allTeeth;
                foreach (var p in new[] { pA, pB }) { Reoptions(p, cotsTeeth.Count > 0 && !fixedTeeth ? cotsTeeth : allTeeth); p.Typed = !cots || fixedTeeth; }
                int za = Teeth(pA), zb = Teeth(pB);
                var opts = Calc.SizeLoop(centerMm, za, zb, Pitch(), chain);
                line.Pills = new List<Pill> { pType, pA, pB };
                if (opts.Count == 0) { line.Title = $"Belt: {centerMm:0.00} mm is too close"; line.Note = null; return; }
                var best = opts.OrderBy(o => Math.Abs(o.Delta)).First();
                string unit = chain ? " links" : "T";
                line.Title = $"{best.Count}{unit} {name} {(chain ? "chain" : "belt")} · C {centerMm:0.00} mm";
                line.Note = string.Join(" · ", opts.Select(o => $"{o.Count}{unit} → {o.Center:0.00} ({o.Delta:+0.00;-0.00})"));
                if (chain) { line.Note += " · chains are size info only"; return; }
                line.Pills.Add(pW);
                line.Pills.Add(pCots);
                libA = _core.LibraryPulleys(prof, za, boreA ?? Core.Bores[pBore.Index].Name);   // only COTS that fit the shaft
                libB = _core.LibraryPulleys(prof, zb, boreB ?? Core.Bores[pBore.Index].Name);
                void Src(Pill pill, List<Part> lib)
                {
                    string keep = pill.Options.ElementAtOrDefault(pill.Index);
                    pill.Options = (cots ? lib.Select(p => Short(p.Title)) : new[] { "Generated" }.Concat(lib.Select(p => Short(p.Title)))).ToList();
                    pill.Index = Math.Max(0, pill.Options.IndexOf(keep ?? ""));
                    if (lib.Count > 0) line.Pills.Add(pill);
                }
                Src(pSrcA, libA);
                Src(pSrcB, libB);
                if (GeneratedA() || GeneratedB()) { line.Pills.Add(pBore); line.Pills.Add(pSpacer); }   // only matter for generated pulleys
                line.Title = $"{best.Count}T {name} belt, {za}T + {zb}T pulleys · C {centerMm:0.00} mm";
                if (cots && (libA.Count == 0 || libB.Count == 0))   // COTS only, but nothing in the library fits: generated, said so
                    line.Note = $"no COTS {string.Join(" or ", new[] { (libA, za, boreA), (libB, zb, boreB) }.Where(x => x.Item1.Count == 0).Select(x => $"{x.Item2}T{(x.Item3 != null ? " " + x.Item3 : "")}"))} pulley: generated · " + line.Note;
            }

            bool GeneratedA() => libA.Count == 0 || (pCots.Index == 0 && pSrcA.Index == 0);   // no COTS one fits: generated even in COTS only
            bool GeneratedB() => libB.Count == 0 || (pCots.Index == 0 && pSrcB.Index == 0);
            string LibPath(List<Part> lib, Pill pill, bool generated) => generated ? null : _core.Lib.AbsPath(lib[pCots.Index == 1 ? pill.Index : pill.Index - 1]);

            BeltPlan Plan() => new BeltPlan
            {
                EA = e1, EB = e2, Belt = prof, ZA = Teeth(pA), ZB = Teeth(pB), WidthMm = widths[pW.Index], CenterMm = centerMm,
                Bore = Core.Bores[pBore.Index], SpacerMm = Core.Spacers[pSpacer.Index],
                LibA = LibPath(libA, pSrcA, GeneratedA()),
                LibB = LibPath(libB, pSrcB, GeneratedB()),
                MidA = midA, MidB = midB,
                BoreA = Core.Bores.FirstOrDefault(x => x.Name == boreA), BoreB = Core.Bores.FirstOrDefault(x => x.Name == boreB),
            };

            Update();
            line.Changed = p =>
            {
                if (p == pType) _core.Settings["belt"] = pType.Value;
                if (p == pBore) _core.Settings["bore"] = pBore.Value;
                if (p == pSpacer) _core.Settings["spacer"] = pSpacer.Value;
                if (p == pCots) _core.Settings["pulleys"] = pCots.Index == 1 ? "cots" : "any";
                if (p == pType || p == pBore || p == pSpacer || p == pCots) _core.SaveSettings();
                Update();
            };
            line.Preview = () => prof == null ? null : _core.PreviewBelt(Plan());
            line.Commit = () =>
            {
                if (prof == null) throw new ShaperException("Chains are size info only; nothing inserted.");
                string warn = _core.CommitBelt(Plan());
                return line.Title + (warn != "" ? ". " + warn : "");
            };
            return line;
        }

        static string Short(string s) => s.Length <= 46 ? s : s[..45] + "…";

        // --- preview ------------------------------------------------------------------------------
        // Every node in the interaction's preview graphics, not just ours: a node left behind (a delete
        // that failed) stayed grey on screen after Esc, and made the next AddNode fail for every line.
        void ClearPreview()
        {
            try
            {
                if (_ie?.InteractionGraphics?.PreviewClientGraphics is ClientGraphics cg)
                    for (int i = cg.Count; i >= 1; i--) cg[i].Delete();
                else foreach (var n in _lineNodes.Values) n.Delete();
            }
            catch (Exception e) { Log.Write("clear preview: " + e.Message); }
            bool had = _lineNodes.Count > 0;
            _lineNodes.Clear();
            _previewItems.Clear();
            if (had) try { _core.App.ActiveView?.Update(); } catch (Exception) { }
        }

        // One preview node per line, kept until that line changes or drops out: a setting change
        // redraws only the lines it touched (it used to re-plan and re-copy every part of every line).
        readonly Dictionary<CardLine, GraphicsNode> _lineNodes = new();
        readonly Dictionary<CardLine, List<(string Path, Matrix M)>> _previewItems = new();
        int _nodeId;

        void Forget(CardLine line)
        {
            var gone = line.Kind == "motor" ? _lineNodes.Keys.ToList()   // a motor's Side moves its screws too
                : line.Kind is "gear" or "belt" ? _previewItems.Keys.Where(l => l.Kind == "shaftspacer").Append(line).ToList()   // and a drive its shaft's spacers
                : new List<CardLine> { line };
            foreach (var l in gone)
            {
                if (_lineNodes.Remove(l, out var n)) try { n.Delete(); } catch (Exception) { }
                _previewItems.Remove(l);
            }
        }

        void Preview()
        {
            // the active line; in auto mode every line that will be inserted
            var lines = (_auto ? _autoAll.Where(Used) : new[] { ActiveLine }).Where(l => l?.Preview != null && l.Error == null).ToList();
            if (_ie == null) { ClearPreview(); return; }
            var sw = Stopwatch.StartNew();
            foreach (var gone in _lineNodes.Keys.Except(lines).ToList()) Forget(gone);
            bool changed = false;
            void Failed(CardLine line, Exception e)
            {
                line.Error = e is ShaperException ? e.Message : "Preview failed: " + e.Message;
                Log.Write($"preview {line.Title}: " + e);
                changed = true;
            }
            // Plan every line and open its parts first: opening or making a part document mid-draw left the
            // preview graphics unusable (AddNode E_FAIL), so the first preview after a restart drew 2 lines of 40.
            foreach (var line in lines.Where(l => !_lineNodes.ContainsKey(l) && !_previewItems.ContainsKey(l)).ToList())
                try
                {
                    var items = _previewItems[line] = line.Preview();
                    foreach (var (path, _) in items ?? new()) _core.BodiesOf(path);
                }
                catch (Exception e) { Failed(line, e); }
            // no preview graphics (interaction ending): that's not the lines' fault, so don't mark them
            ClientGraphics Graphics() { try { return _ie.InteractionGraphics?.PreviewClientGraphics; } catch (Exception) { return null; } }
            var graphics = Graphics();
            if (graphics == null) return;
            var brep = _core.App.TransientBRep;
            int drawn = 0;
            foreach (var line in lines)
            {
                if (_lineNodes.ContainsKey(line) || line.Error != null) continue;   // unchanged: its graphics are still up
                GraphicsNode node = null;
                try
                {
                    if (!_previewItems.TryGetValue(line, out var items) || items == null) continue;
                    try { node = graphics.AddNode(++_nodeId); }   // a fresh id each time: an old one may linger
                    catch (Exception e)   // graphics, not the lines' fault: get them again, once
                    {
                        Log.Write("preview node: " + e.Message);
                        try { graphics = Graphics(); node = graphics?.AddNode(++_nodeId); } catch (Exception) { }
                        if (node == null) break;
                    }
                    foreach (var (path, m) in items)
                        foreach (SurfaceBody b in _core.BodiesOf(path))
                        {
                            var copy = brep.Copy(b);
                            brep.Transform(copy, m);
                            node.AddSurfaceGraphics(copy);
                        }
                    node.OverrideOpacity = 0.6;
                    node.Selectable = false;
                    _lineNodes[line] = node;
                    drawn++;
                }
                catch (Exception e)
                {
                    try { node?.Delete(); } catch (Exception) { }
                    Failed(line, e);
                }
            }
            if (changed) _card.Relayout();
            if (_auto) Log.Write($"preview: {drawn} of {lines.Count} lines drawn in {sw.Elapsed.TotalSeconds:0.00} s");
            try { _core.App.ActiveView.Update(); } catch (Exception) { }
        }

        // --- auto-assembly --------------------------------------------------------------------------
        // Every line gets a "Use" pill first; Enter inserts the used ones, all as one undo.
        static bool Used(CardLine l) => l.Pills.Count == 0 || l.Pills[0].Label != "Use" || l.Pills[0].Index == 0;

        public void OpenAuto()
        {
            if (_core.ActiveAssemblyOrNull() == null) { _say("Open an assembly first."); return; }
            List<CardLine> lines;
            int stackCount, driveCount, mountCount, skipped;
            try { (lines, stackCount, driveCount, mountCount, skipped) = AutoLines(); }
            catch (ShaperException e) { _say(e.Message); return; }
            if (lines.Count == 0)
            {
                _say(stackCount == 0 ? "No empty hole stacks: holes need to line up through two or more plates." : "Nothing fits the hole stacks found.");
                return;
            }
            Close();
            _auto = true;
            _prefer = null;
            _autoAll = lines;
            _groups = Group(lines);
            StartInteraction();
            _ie.StatusBarText = "Shaper auto-assemble: ←→ change a group (all its items) · Items: Show to edit one · Enter inserts all · Esc closes";
            _card.Lines = Shown();
            _card.Active = 0;
            _card.ActivePill = 0;
            _card.Relayout();
            _card.PlaceNear(Cursor.Position);
            _card.Show(_owner);
            Preview();
            _say($"Auto-assemble: {lines.Count} inserts for {stackCount} hole stacks, {driveCount} drives and {mountCount} motor mounts"
                 + (skipped > 0 ? $" ({skipped} more have nothing that fits)" : "") + ". Check them, then Enter.");
        }

        // --- auto groups: one row per kind of part; its pills change every item at once ------------
        List<CardLine> _autoAll = new();   // every insert of the plan (what previews and Enter use)
        List<AutoGroup> _groups = new();

        sealed class AutoGroup
        {
            public string Name;
            public List<CardLine> Items;
            public CardLine Row;
            public bool Open;
        }

        static readonly (string Kind, string Name)[] GroupOrder =
        {
            ("bearing", "Bearings"), ("shaft", "Shafts"), ("bolt", "Bolts"), ("spacer", "Spacers"), ("gear", "Gears"),
            ("belt", "Belts & pulleys"), ("shaftspacer", "Shaft spacers"), ("motor", "Motors"), ("motorbolt", "Motor screws"),
        };

        List<AutoGroup> Group(List<CardLine> lines)
        {
            var groups = new List<AutoGroup>();
            foreach (var kinds in lines.GroupBy(l => l.Kind).OrderBy(g => { int i = Array.FindIndex(GroupOrder, x => x.Kind == g.Key); return i < 0 ? 99 : i; }))
            {
                var g = new AutoGroup { Name = GroupOrder.FirstOrDefault(x => x.Kind == kinds.Key).Name ?? kinds.Key, Items = kinds.ToList() };
                foreach (var item in g.Items) item.Indent = true;
                g.Row = GroupRow(g);
                groups.Add(g);
            }
            return groups;
        }

        // The rows on the card: each group, and the items of an open one under it.
        List<CardLine> Shown() => _groups.SelectMany(g => g.Open ? g.Items.Prepend(g.Row) : new[] { g.Row }).ToList();

        // A group's row: Use, Items (show them for one-off edits), and every pill all its items share;
        // changing one sets that value on each item that offers it.
        CardLine GroupRow(AutoGroup g)
        {
            var use = new Pill { Label = "Use", Options = { "Yes", "No" } };
            var items = new Pill { Label = "Items", Options = { "Hide", "Show" } };
            var row = new CardLine { Kind = "group", Pills = { use, items }, Commit = () => "" };
            var shared = g.Items.Select(l => l.Pills.Where(p => p.Label != "Use").Select(p => p.Label))
                .Aggregate((a, b) => a.Intersect(b).ToList()).ToList();
            foreach (string label in shared)
            {
                var first = g.Items[0].Pills.First(p => p.Label == label);
                row.Pills.Add(new Pill { Label = label, Options = g.Items.SelectMany(l => l.Pills.First(p => p.Label == label).Options).Distinct().ToList(), Index = first.Index });
            }
            row.Changed = p =>
            {
                if (p == items) { g.Open = items.Index == 1; return; }
                foreach (var item in g.Items)
                {
                    var ip = item.Pills.FirstOrDefault(x => x.Label == p.Label);
                    int k = ip?.Options.IndexOf(p.Value) ?? -1;
                    if (k < 0 || k == ip.Index) continue;
                    ip.Index = k;
                    item.Error = null;
                    Forget(item);
                    try { item.Changed?.Invoke(ip); } catch (Exception e) { item.Error = e.Message; Log.Write("group pill: " + e); }
                }
            };
            Summarize(g, row);
            return row;
        }

        // A group's title and note from its items: how many, what (if they're all alike), and problems.
        void Summarize(AutoGroup g, CardLine row)
        {
            row ??= g.Row;
            int used = g.Items.Count(Used), bad = g.Items.Count(l => l.Error != null);
            var titles = g.Items.Select(l => l.Title).Distinct().ToList();
            row.Title = $"{(g.Open ? "▾" : "▸")} {g.Name} · {(used == g.Items.Count ? $"{g.Items.Count}" : $"{used} of {g.Items.Count}")}";
            row.Note = (titles.Count == 1 ? titles[0] : $"{titles.Count} kinds: {string.Join("; ", titles.Take(2))}{(titles.Count > 2 ? "…" : "")}")
                       + (bad > 0 ? $" · {bad} can't be made" : "");
            row.Error = bad == g.Items.Count ? g.Items[0].Error : null;
            row.Pills[0].Index = used == 0 ? 1 : 0;
        }

        // What auto-assemble offers for the active assembly, every line with its "Use" pill.
        internal (List<CardLine> Lines, int Stacks, int Drives, int Mounts, int Skipped) AutoLines()
        {
            var sw = Stopwatch.StartNew();
            var times = new List<string>();
            void Lap(string what) { times.Add($"{what} {sw.Elapsed.TotalSeconds:0.00}"); sw.Restart(); }
            var stacks = _core.FindStacks(); Lap("stacks");
            var allMounts = _core.FindMotorMounts(stacks, withTaken: true); Lap("mounts");
            var shafts = allMounts.Select(m => { try { return _core.MotorShaft(m); } catch (Exception) { return null; } }).Where(x => x != null);
            // a stack on a motor's axis is the motor's shaft: its pitch circle drives from there, not from the plates
            var drives = _core.FindDrives(stacks.Where(s => !Core.OnMotorAxis(s, allMounts)).Concat(shafts).ToList()); Lap("drives");
            _core.OnShaft.Clear();
            var mounts = allMounts.Where(m => !m.Taken).ToList();
            var allStacks = stacks;   // every shaft and standoff, for what belts and gears run into
            stacks = stacks.Where(s => !s.Filled && !Core.OnMotorAxis(s, allMounts)).ToList();
            var lines = new List<CardLine>();
            int k = 0, skipped = 0;
            foreach (var s in stacks)
            {
                k++;
                // a line that can't be made (no screw that long, ...) stays in the list with its reason; Enter leaves it out
                var made = StackLines(s);
                foreach (var l in made.Where(l => l.Error != null)) Log.Write($"auto: stack {k} {l.Title}: {l.Error}");
                if (made.Count == 0) { skipped++; Log.Write($"auto: stack {k}: nothing fits {s.Holes.Count} holes of {s.Holes.Max(h => h.R) * 20:0.##} mm"); continue; }
                foreach (var l in made)
                {
                    var use = new Pill { Label = "Use", Options = { "Yes", "No" } };
                    string where = $"Stack {k} ({string.Join(" + ", s.Plates().Select(p => p[0].PlateName.Split(':')[0]).Distinct())})";
                    var inner = l.Changed;
                    void Tag() { if (l.Note == null || !l.Note.StartsWith("Stack ")) l.Note = where + (l.Note != null ? " · " + l.Note : ""); }
                    l.Changed = p => { if (p != use) { inner?.Invoke(p); Tag(); } };
                    l.Pills.Insert(0, use);
                    Tag();
                    lines.Add(l);
                }
            }
            foreach (var m in mounts)
                if (Safe(() => MotorLine(m)) is CardLine ml)
                    foreach (var l in new[] { ml, Safe(() => MotorScrewLine(m)) })   // the motor, then its screws
                    {
                        if (l == null) continue;
                        var use = new Pill { Label = "Use", Options = { "Yes", "No" } };
                        var inner = l.Changed;
                        l.Changed = p => { if (p != use) inner?.Invoke(p); };
                        l.Pills.Insert(0, use);
                        lines.Add(l);
                    }
            var speeds = Speeds(drives);
            foreach (var d in drives)
            {
                var l = Safe(() => DriveLine(d));
                if (l == null) { skipped++; continue; }
                if (l.Error != null) Log.Write($"auto: drive {l.Title}: {l.Error}");
                if (RatioNote(d, speeds) is string rn) l.Note = rn + " · " + l.Note;
                if (DriveClash(d, allStacks, stacks) is string clash) { l.Note = "⚠ " + clash + " · " + l.Note; Log.Write($"auto: drive {l.Title}: {clash}"); }
                var use = new Pill { Label = "Use", Options = { "Yes", "No" } };
                var inner = l.Changed;
                l.Changed = p => { if (p != use) inner?.Invoke(p); };
                l.Pills.Insert(0, use);
                l.Note = $"from the layout sketch · {l.Note}";
                lines.Add(l);
            }
            // after the drives: their pulleys and gears are placed (OnShaft) by the time these plan
            foreach (var s in drives.SelectMany(d => d.Circles ?? new List<PitchCircle> { d.A, d.B }).Select(c => c.S).Distinct().Where(s => s.ShaftBore == null))
            {
                var l = ShaftSpacerLine(s);
                var use = new Pill { Label = "Use", Options = { "Yes", "No" } };
                l.Pills.Insert(0, use);
                lines.Add(l);
            }
            Lap("lines");
            LastTimes = "auto times (s): " + string.Join(", ", times);
            Log.Write(LastTimes);
            return (lines, stacks.Count, drives.Count, mounts.Count, skipped);
        }

        internal string LastTimes = "";

        static List<PitchCircle> Circles(Drive d) => d.Circles ?? new List<PitchCircle> { d.A, d.B };
        static List<int> Teeth(Drive d) => d.Circles != null ? d.Teeth : new List<int> { d.ZA, d.ZB };

        // Free speed along the train: each motor shaft's free rpm, carried through belts and gears
        // (sketch teeth) to every shaft they share.
        internal static Dictionary<Stack, (double Rpm, string Motor)> Speeds(List<Drive> drives)
        {
            var v = new Dictionary<Stack, (double Rpm, string Motor)>();
            foreach (var c in drives.SelectMany(Circles))
                if (Calc.FreeRpm(c.S.Motor) is double r) v[c.S] = (r, c.S.Motor);
            for (bool more = true; more;)
            {
                more = false;
                foreach (var d in drives)
                {
                    var cs = Circles(d); var z = Teeth(d);
                    if (z == null || z.Count != cs.Count || z.Any(t => t <= 0)) continue;
                    int i = cs.FindIndex(c => v.ContainsKey(c.S));
                    if (i < 0) continue;
                    var (rpm, m) = v[cs[i].S];
                    for (int j = 0; j < cs.Count; j++)
                        if (!v.ContainsKey(cs[j].S)) { v[cs[j].S] = (rpm * z[i] / z[j], m); more = true; }
                }
            }
            return v;
        }

        // "2:1 · 4:1 from NEO, 1419 rpm free": this stage, and the total from the motor when one drives it.
        internal static string RatioNote(Drive d, Dictionary<Stack, (double Rpm, string Motor)> v)
        {
            var cs = Circles(d); var z = Teeth(d);
            if (z == null || z.Count != cs.Count || z.Any(t => t <= 0)) return null;
            int i = Math.Max(0, cs.FindIndex(c => v.ContainsKey(c.S)));   // the driving side, when a motor reaches it
            var outs = Enumerable.Range(0, cs.Count).Where(j => j != i).ToList();
            string note = string.Join(", ", outs.Select(j => $"{(double)z[j] / z[i]:0.##}:1"));
            if (v.TryGetValue(cs[i].S, out var src))
            {
                string motor = src.Motor.Length > 24 ? src.Motor[..24].TrimEnd() + "…" : src.Motor;
                var free = Calc.FreeRpm(src.Motor).Value;
                note += $" · {string.Join(", ", outs.Select(j => { double rpm = src.Rpm * z[i] / z[j]; return $"{free / rpm:0.##}:1, {rpm:0} rpm"; }))} free from {motor}";
            }
            return note;
        }

        // For checking from outside Inventor (Automation): the auto plan and each line's preview, no UI.
        public string AutoReport()
        {
            if (_core.ActiveAssemblyOrNull() == null) return "no active assembly";
            var (lines, st, dr, mo, sk) = AutoLines();
            var sb = new System.Text.StringBuilder($"{lines.Count} lines: {st} stacks, {dr} drives, {mo} motor mounts, {sk} skipped\n{LastTimes}\n");
            var psw = Stopwatch.StartNew();
            foreach (var l in lines)
            {
                string pv;
                try { var items = l.Preview?.Invoke(); pv = items == null ? "no preview" : $"{items.Count} parts"; }
                catch (Exception e) { pv = "PREVIEW FAILS: " + e.Message; }
                sb.Append($"[{l.Kind}] {l.Title} | {pv}{(l.Error != null ? " | ERROR " + l.Error : "")}\n");
            }
            sb.Append($"previews {psw.Elapsed.TotalSeconds:0.00} s\n");
            return sb.ToString();
        }

        // Bearing-sized stack: a bearing in each plate (flange outside) and a shaft through them.
        // Small stack: one bolt through all of it.
        internal List<CardLine> StackLines(Stack s)
        {
            var lines = new List<CardLine>();
            var plates = s.Plates();
            List<StackHole> first = plates[0], last = plates[^1];
            double[] Center(Edge e) => Core.EdgeCenter(e);
            var bearingHoles = plates.Select((p, i) => (Hole: p.LastOrDefault(h => h.R * 20 > 9 && _core.BearingsForHole(h.R * 20).Count > 0), i))
                .Where(x => x.Hole != null).ToList();
            if (bearingHoles.Count > 0)
            {
                string bore = null;
                foreach (var (h, i) in bearingHoles)
                {
                    var rim = i == plates.Count - 1 ? h.High : h.Low;   // the outside face of the stack
                    if (Safe(() => BearingLine(rim, true)) is CardLine b)
                    {
                        lines.Add(b);
                        bore ??= b.Title;
                    }
                }
                var bh = bearingHoles[0].Hole;
                double[] c1 = Center(first.Last().Low), c2 = Center(last.Last().High);
                double span = Core.Len(Core.Sub(c2, c1)) * 10;
                // how far a bearing's flange stands off the plate: shaft ends there, so its end screws hold
                double plateT = (first.Last().THigh - first.Last().TLow) * 10;
                double flange = _core.BearingsForHole(bh.R * 20).OrderBy(BoreRank).FirstOrDefault()?.dims?.box is { Count: 3 } bx ? Math.Max(0, bx[0] - plateT) : 0;
                if (Safe(() => ShaftLine(c1, c2, s.N, span, bh.Low, BoreProfile(bore), flange)) is CardLine sh) lines.Add(sh);
                return lines;
            }
            var a = first[0];
            var z = last[0];
            if (a.R * 20 > 9 || Safe(() => BoltLine(CounterboreOr(a, a.Low), z.High, nutAlways: true, standoffs: plates.Count == 2)) is not CardLine bolt) return lines;
            lines.Add(bolt);
            if (bolt.Error != null) return lines;   // no bolt (e.g. none that long): no spacers either
            // a spacer in every gap between plates, around the bolt
            string sys = bolt.Pills.FirstOrDefault(p => p.Label == "Thread")?.Value is string t && !t.StartsWith("M") ? "inch" : "metric";
            for (int i = 0; i + 1 < plates.Count; i++)
            {
                var from = plates[i][0];
                double gap = (plates[i + 1].Min(h => h.TLow) - from.THigh) * 10;
                if (gap < 0.3) continue;
                double id = Math.Max(from.R, plates[i + 1][0].R) * 20, od = Core.SpacerOd(id, sys);
                var line = new CardLine { Kind = "spacer", Title = $"Spacer {id:0.##} ID x {od:0.##} OD x {gap:0.##} mm", Note = "generated, aluminum" };
                line.Preview = () => _core.PreviewSpacer(from.High, s.N, id, od, gap);
                line.Commit = () => { _core.CommitSpacer(from.High, s.N, id, od, gap); return line.Title; };
                lines.Add(line);
            }
            var replan = bolt.Changed;
            bolt.Changed = p =>
            {
                replan(p);
                if (p.Label != "Nut") return;
                foreach (var use in lines.Where(l => l.Kind == "spacer").Select(l => l.Pills.FirstOrDefault(x => x.Label == "Use")))
                    if (use != null) use.Index = p.Value == TappedStandoff ? 1 : 0;   // the standoff takes the spacer's place
            };
            return lines;
        }

        // A drive line plans inside its own context: if one of its parts must move along a shaft to clear
        // another drive, all of them move. Its insert plans the whole drive again first, so a part placed later
        // can't leave an earlier one already inserted at the old place.
        internal CardLine DriveLine(Drive d)
        {
            var l = DriveLineCore(d);
            if (l == null) return null;
            var preview = l.Preview;
            var commit = l.Commit;
            if (preview != null) l.Preview = () => { _core.BeginDrive(l); try { return preview(); } finally { _core.EndDrive(); } };
            if (commit != null) l.Commit = () => { _core.BeginDrive(l); try { preview?.Invoke(); return commit(); } finally { _core.EndDrive(); } };
            return l;
        }

        // A belt or gear pair found in the layout sketch. Both parts go on the same plate's inside face.
        CardLine DriveLineCore(Drive d)
        {
            int plate = d.A.Plate > 0 ? d.A.Plate : d.A.S.Plates()[0][0].Plate;
            Edge eA = _core.DriveRim(d.A, plate), eB = _core.DriveRim(d.B, plate);
            if (d.Kind == "pulleys")
            {
                var prof = Core.BeltProfiles.FirstOrDefault(b => b.Name == d.Type);
                if (prof == null)
                    return new CardLine { Kind = "belt", Title = $"Belt around {d.Circles.Count} pulleys", Error = "No belt type gives whole teeth for all its pitch circles." };
                var rims = d.Circles.Select(c => _core.DriveRim(c, plate)).ToList();
                var ws = new[] { 6, 9, 12, 15, 20, 25, 30 };
                var pWidth = new Pill { Label = "Width", Options = ws.Select(w => $"{w} mm").ToList(), Index = Array.IndexOf(ws, ws.OrderBy(w => Math.Abs(w - prof.Width)).First()) };
                var boreNames = Core.Bores.Select(b => b.Name).ToList();
                var shaftStack = d.Circles.Select(c => c.S).FirstOrDefault(x => x.ShaftBore == null) ?? d.A.S;
                var pBoreP = new Pill { Label = "Bore", Options = boreNames, Index = Math.Max(0, boreNames.IndexOf(StackBore(shaftStack) ?? _core.Setting("bore", "8mm REX"))) };
                List<Bore> Bores() => d.Circles.Select(c => c.S.ShaftBore is string mb ? Core.Bores.First(x => x.Name == mb) : Core.Bores[pBoreP.Index]).ToList();
                var pFrom = new Pill { Label = "Pulleys", Options = { "COTS when in library", "Generated" } };
                double pitchTeeth = d.LengthMm / prof.Pitch;
                var pl = new CardLine
                {
                    Kind = "belt", Pills = { pWidth, pBoreP, pFrom },
                    Title = $"{Math.Round(pitchTeeth)}T {d.Type} belt around {string.Join(" + ", d.Teeth.Select(z => z + "T"))} pulleys",
                    Note = $"belt pitch length {d.LengthMm:0.#} mm ({pitchTeeth:0.##} teeth)",
                };
                string LibFor(int z, Bore bore) => pFrom.Index == 0 && _core.LibraryPulleys(prof, z, bore.Name).FirstOrDefault() is Part p ? _core.Lib.AbsPath(p) : null;
                // COTS only when every pulley has one, so their teeth (and the belt) share one plane
                List<string> Libs() { var bs = Bores(); var l = d.Teeth.Select((z, i) => LibFor(z, bs[i])).ToList(); return l.Any(x => x == null) ? l.Select(_ => (string)null).ToList() : l; }
                pl.Changed = _ => { };
                var mids = d.Circles.Select((c, i) => _core.MidAt(c, rims[i])).ToList();   // pulleys out at their layout sketch
                pl.Preview = () => _core.PreviewPulleys(rims, prof, d.Teeth, Bores(), ws[pWidth.Index], Libs(), d.LengthMm, mids);
                pl.Commit = () =>
                {
                    _core.CommitPulleys(rims, prof, d.Teeth, Bores(), ws[pWidth.Index], Libs(), d.LengthMm, mids);
                    return pl.Title;
                };
                return pl;
            }
            if (d.Kind == "belt")
            {
                var l = BeltLine(eA, eB, d.CenterMm, d.A.R * 10, d.B.R * 10, d.Type, StackBore(d.A.S.ShaftBore != null ? d.B.S : d.A.S),
                                 _core.MidAt(d.A, eA), _core.MidAt(d.B, eB), StackBore(d.A.S), StackBore(d.B.S), fixedTeeth: d.Type != null);   // each pulley its own shaft's bore
                if (d.A.S.ShaftBore != null || d.B.S.ShaftBore != null) l.Note = "motor pulley " + (d.A.S.ShaftBore ?? d.B.S.ShaftBore) + " bore · " + l.Note;
                if (d.Type == null) l.Note = "no belt type gives whole teeth for these pitch circles · " + l.Note;
                return l;
            }
            if (d.Type == null)
                return new CardLine { Kind = "gear", Title = $"Gears on {d.A.R * 20:0.##} + {d.B.R * 20:0.##} mm pitch circles", Error = "No standard gear pitch gives both whole teeth." };
            string boreA = StackBore(d.A.S), boreB = StackBore(d.B.S);   // COTS gears that fit each shaft (a motor's pinion its own)
            string gearBore = boreA == boreB ? boreA : null;
            var libA = _core.LibraryGears(d.Module, d.ZA, boreA);
            var libB = _core.LibraryGears(d.Module, d.ZB, boreB);
            if (libA.Count == 0 || libB.Count == 0)   // gears are always COTS
                return new CardLine { Kind = "gear", Title = $"{d.ZA}T + {d.ZB}T gears, {d.Type}",
                    Error = $"No COTS {string.Join(" or ", new[] { (libA, d.ZA, boreA), (libB, d.ZB, boreB) }.Where(x => x.Item1.Count == 0).Select(x => $"{x.Item2}T{(x.Item3 != null ? $" ({x.Item3} bore)" : "")}"))} {d.Type} gear in the library." };
            Pill From(string label, List<Part> lib) => new() { Label = label, Options = lib.Select(p => Short(p.Title)).ToList() };
            var pA = From("A from", libA);
            var pB = From("B from", libB);
            var widths = new[] { 6, 8, 9.5, 12.7, 15, 19.05 };
            var pW = new Pill { Label = "Width", Options = widths.Select(w => $"{w:0.##} mm").ToList(), Index = d.Type.Contains("DP") ? 3 : 1 };
            var bores = Core.Bores.Select(b => b.Name).ToList();
            string boreDefault = _core.Setting("system", "metric") == "metric" ? "8mm REX" : "1/2\" hex";
            var pBore = new Pill { Label = "Bore", Options = bores, Index = Math.Max(0, bores.IndexOf(gearBore ?? boreA ?? _core.Setting("bore", boreDefault))) };
            var line = new CardLine { Kind = "gear", Pills = { pA, pB, pW, pBore },
                Title = $"{d.ZA}T + {d.ZB}T gears, {d.Type} · C {d.CenterMm:0.00} mm",
                Note = "COTS gears from the library" };
            string Lib(List<Part> lib, Pill p) => p.Index < lib.Count ? _core.Lib.AbsPath(lib[p.Index]) : null;
            double W() => widths[pW.Index];
            line.Changed = _ => { };
            double midA = _core.MidAt(d.A, eA), midB = _core.MidAt(d.B, eB);   // gears out at their layout sketch
            line.Preview = () => _core.PreviewGear(eA, Lib(libA, pA), d.Module, d.ZA, Core.Bores[pBore.Index], W(), midA)
                .Concat(_core.PreviewGear(eB, Lib(libB, pB), d.Module, d.ZB, Core.Bores[pBore.Index], W(), midB)).ToList();
            line.Commit = () =>
            {
                var oa = _core.CommitGear(eA, Lib(libA, pA), d.Module, d.ZA, Core.Bores[pBore.Index], W(), midA);
                var ob = _core.CommitGear(eB, Lib(libB, pB), d.Module, d.ZB, Core.Bores[pBore.Index], W(), midB);
                // the teeth are clocked once B's shaft is full (its spacers come later in the insert)
                line.AfterAll = () => { if (oa != null && ob != null) _core.ClockMesh(oa, ob, d.B.S, d.ZB); };
                return line.Title;
            };
            return line;
        }

        // What a belt's strands or a gear's teeth run into: another shaft's spacers (1/2" hex: 3/4" OD) or a
        // standoff's spacer, measured in the drive's plane from the plan, before anything is inserted. Null if clear.
        internal string DriveClash(Drive d, List<Stack> all, List<Stack> numbered)
        {
            var circles = d.Circles ?? new List<PitchCircle> { d.A, d.B };
            var n = circles[0].S.N;
            double[] Flat(double[] p) => Core.Sub(p, Core.Mul(n, Core.Dot(p, n)));   // into the drive's plane
            var own = circles.Select(c => c.S).ToHashSet();
            var hits = new List<string>();
            void Check(Func<double[], double> dist, double reach)   // reach: how far the belt or teeth stand out (cm)
            {
                foreach (var s in all)
                {
                    if (own.Contains(s) || Math.Abs(Core.Dot(s.N, n)) < 0.999 || s.Plates().Count < 2) continue;
                    string bore = StackBore(s);
                    double r = bore == "1/2\" hex" ? 0.9525 : bore == "3/8\" hex" ? 0.794 : bore != null ? 0.7 : Core.SpacerOd(s.Holes.Min(h => h.R) * 20, "inch") / 20;
                    double gap = dist(Flat(s.P)) - r - reach;
                    if (gap < 0.05)
                    {
                        int k = numbered.IndexOf(s);
                        string what = (k >= 0 ? $"stack {k + 1}" : "existing hardware") + (bore != null ? " (shaft spacers)" : " (standoff)");
                        hits.Add($"{what}: {(gap < 0 ? $"{-gap * 10:0.0} mm into it" : $"{gap * 10:0.0} mm clear")}");
                    }
                }
            }
            if (d.Kind == "gear")
                foreach (var c in circles) { var o = Flat(c.S.P); Check(q => Core.Len(Core.Sub(q, o)), c.R + d.Module / 10); }
            else
            {
                // belt strands: outer tangents (both sides for two pulleys; around a loop, the side away from its middle)
                var mid = Core.Mul(circles.Aggregate(new double[3], (a, c) => Core.Add(a, Flat(c.S.P))), 1.0 / circles.Count);
                int m = circles.Count == 2 ? 1 : circles.Count;
                for (int i = 0; i < m; i++)
                {
                    PitchCircle A = circles[i], B = circles[(i + 1) % circles.Count];
                    double[] ca = Flat(A.S.P), cb = Flat(B.S.P), dv = Core.Sub(cb, ca);
                    double D = Core.Len(dv);
                    if (D < 1e-6) continue;
                    var u = Core.Mul(dv, 1 / D);
                    var v = Core.Cross(n, u);
                    double kk = (A.R - B.R) / D, mm = Math.Sqrt(Math.Max(0, 1 - kk * kk));
                    foreach (int side in new[] { 1, -1 })
                    {
                        var nn = Core.Add(Core.Mul(u, kk), Core.Mul(v, side * mm));
                        if (circles.Count > 2 && Core.Dot(nn, Core.Sub(Core.Mul(Core.Add(ca, cb), 0.5), mid)) < 0) continue;
                        double[] p1 = Core.Add(ca, Core.Mul(nn, A.R)), p2 = Core.Add(cb, Core.Mul(nn, B.R));
                        Check(q => SegDist(q, p1, p2), 0.15);   // a belt stands ~1.5 mm off its pitch line
                    }
                }
            }
            hits = hits.Distinct().ToList();
            return hits.Count == 0 ? null : (d.Kind == "gear" ? "gear overlaps " : "belt runs into ") + string.Join(", ", hits.Take(3))
                + (hits.Count > 3 ? $" and {hits.Count - 3} more" : "");
        }

        static double SegDist(double[] q, double[] a, double[] b)
        {
            var ab = Core.Sub(b, a);
            double t = Math.Clamp(Core.Dot(Core.Sub(q, a), ab) / Math.Max(Core.Dot(ab, ab), 1e-12), 0, 1);
            return Core.Len(Core.Sub(q, Core.Add(a, Core.Mul(ab, t))));
        }

        // Spacers on a shaft around its pulleys and gears (WCP stacks on hex), planned after its drives.
        internal CardLine ShaftSpacerLine(Stack s)
        {
            var bore = Core.Bores.FirstOrDefault(b => b.Name == StackBore(s));
            var line = new CardLine { Kind = "shaftspacer", Title = $"Shaft spacers, {bore?.Name ?? "round"}", Note = "around the pulleys and gears on the shaft" };
            line.Preview = () =>
            {
                var (rim, sp) = _core.ShaftSpacers(s, bore);
                line.Note = sp.Count == 0 ? "nothing to fill" : string.Join(" + ", sp.Select(x => System.IO.Path.GetFileNameWithoutExtension(x.Path).Replace(" Plastic Spacer", "")));
                return rim == null ? new() : sp.SelectMany(x => _core.PreviewSpacerAt(rim, s.N, x.Path, x.AtCm)).ToList();
            };
            line.Commit = () =>
            {
                var (rim, sp) = _core.ShaftSpacers(s, bore);
                foreach (var (path, at) in sp) _core.CommitSpacer(rim, s.N, path, at);
                return $"{sp.Count} shaft spacers";
            };
            return line;
        }

        // Generated pulley/gear bore for a stack: what its bearing takes (null: no bearing hole).
        string StackBore(Stack s)
        {
            if (s.ShaftBore != null) return s.ShaftBore;
            // the best bearing any of its holes takes; a tie goes to the smaller hole (a seat, not a clearance hole)
            var b = s.Holes.Select(x => x.R * 20).Distinct().OrderBy(d => d)
                .SelectMany(d => _core.BearingsForHole(d)).OrderBy(BoreRank).FirstOrDefault();
            return BoreProfile(b?.Title) switch { "8 mm REX" => "8mm REX", string p => p, null => null };
        }

        // Screws holding a motor on: one through each mount hole, head on the plate's far side, into
        // the motor's tapped holes; plate thickness plus a diameter of thread (#10-32 into a NEO
        // through 1/4" plate: 1/2"). Follows the motor line's Side pill (it flips the same mount).
        internal CardLine MotorScrewLine(MotorMount m)
        {
            var pHead = new Pill { Label = "Head", Options = { "Socket", "Button" }, Index = _core.Setting("head", "screw") == "screw" ? 0 : 1 };
            var line = new CardLine { Kind = "motorbolt", Pills = { pHead } };
            string sys = _core.BoltSystem(m.Holes[0].E);
            string thread = sys == "inch" && Fasteners.Fits(m.Holes.Count > 0 ? _core.Hole(m.Holes[0].E).Radius * 20 : 0, "inch").Any(f => f.Thread.Name == "#10-32 UNF")
                ? "#10-32 UNF" : null;   // motors are tapped 10-32; metric: what fits the hole
            List<BoltPlan> Plans() => m.Holes.Select(h => _core.PlanBolt(_core.Hole(h.E).FarEdge, null, sys, pHead.Index == 0 ? "screw" : "button", false, null, thread)).ToList();
            void Update()
            {
                try
                {
                    var p = Plans()[0];
                    string len = p.Thread.Sys == "metric" ? $"{p.Screw.Len:0.#} mm" : $"{p.Screw.Len / 25.4:0.###}\"";
                    line.Title = $"Motor screws: {m.Holes.Count} x {p.Thread.Name} {(p.Head == "screw" ? "SHCS" : "BHCS")} x {len}";
                    line.Note = $"{m.PlateName.Split(':')[0]} · {p.Grip * 10:0.##} mm plate + {p.Thread.Nominal:0.#} mm of thread into the motor";
                    line.Error = null;
                }
                catch (Exception e) { line.Title = "Motor screws"; line.Error = e is ShaperException ? e.Message : "Couldn't plan the screws: " + e.Message; }
            }
            Update();
            line.Changed = _ => Update();
            line.Preview = () => Plans().SelectMany(_core.PreviewBolt).ToList();
            line.Commit = () => { foreach (var p in Plans()) _core.CommitBolt(p); return line.Title; };
            return line;
        }

        // A motor for a mount: the library motors whose face fits, and which side of the plate it goes.
        internal CardLine MotorLine(MotorMount m)
        {
            var fits = _core.MotorsFor(m);
            if (fits.Count == 0) return null;
            var pMotor = new Pill { Label = "Motor", Options = fits.Select(f => Short(f.Motor.Title)).ToList() };
            var pSide = new Pill { Label = "Side", Options = { "Outside", "Inside" } };
            var line = new CardLine { Kind = "motor", Pills = { pMotor, pSide } };
            void Update()
            {
                line.Title = $"Motor: {fits[Math.Min(pMotor.Index, fits.Count - 1)].Motor.Title}";
                line.Note = $"{m.PlateName.Split(':')[0]} · {m.Holes.Count} holes on a {m.R * 20:0.##} mm circle · {fits.Count} fit";
            }
            Update();
            line.Changed = p =>
            {
                if (p == pSide)   // the other face: angles mirror, so the fits are worked out again
                {
                    _core.Flip(m);
                    string keep = pMotor.Value;
                    fits = _core.MotorsFor(m);
                    if (fits.Count == 0) { line.Error = "No motor fits from that side."; return; }
                    pMotor.Options = fits.Select(f => Short(f.Motor.Title)).ToList();
                    pMotor.Index = Math.Max(0, pMotor.Options.IndexOf(keep));
                }
                Update();
            };
            line.Preview = () => _core.PreviewMotor(m, fits[pMotor.Index]);
            line.Commit = () => line.Title + _core.CommitMotor(m, fits[pMotor.Index]);
            return line;
        }

        static Edge CounterboreOr(StackHole h, Edge rim) => Core.CounterboreRimOf(h.Face) ?? rim;

        // Auto-assembly's bearing pick: the common drive shafts (1/2" hex, 8 mm REX), then 3/8" hex, then round.
        // ThunderHex bearings first: the generated FRC shafts are rounded (ThunderHex) hex by default
        static int BoreRank(Part p) =>
            (BoreProfile(p.Title) switch { "1/2\" hex" or "8 mm REX" => 1, "3/8\" hex" => 3, _ => 5 })
            - ((p.Title + " " + System.IO.Path.GetFileName(p.path ?? "")).Contains("thunderhex", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

        // The shaft profile a bearing's bore takes, from its name.
        internal static string BoreProfile(string bearing)
        {
            string t = (bearing ?? "").ToLowerInvariant();
            if (t.Contains("rex")) return "8 mm REX";
            if (!t.Contains("hex")) return null;   // round bore (or unknown): no shaft profile to match
            // "3/8", "0.375", "3-8"; then "1/2", ".5", "0 5", "500" (as in "0_500_flanged_hex")
            if (t.Contains("3/8") || t.Contains("3-8") || t.Contains("375")) return "3/8\" hex";
            if (t.Contains("1/2") || t.Contains("500") || System.Text.RegularExpressions.Regex.IsMatch(t, @"(?<![\d])0?[ .]5(?![\d])")) return "1/2\" hex";
            return null;
        }


        // --- keys and clicks ----------------------------------------------------------------------
        public bool Key(Keys key, bool shift)
        {
            if (!IsOpen) return false;
            if (Typing(key)) return true;
            StopTyping();
            switch (key)
            {
                case Keys.Enter: Insert(); return true;
                case Keys.Escape: Close(); return true;
                case Keys.Tab: SelectLine(_card.Active + (shift ? -1 : 1)); return true;
                case Keys.Up: SelectLine(_card.Active - 1); return true;
                case Keys.Down: SelectLine(_card.Active + 1); return true;
                case Keys.Left:
                case Keys.Right:
                    int dir = key == Keys.Right ? 1 : -1;
                    if (shift) MovePill(dir); else ChangePill(dir);
                    return true;
            }
            if (key >= Keys.D1 && key <= Keys.D9) { SelectLine(key - Keys.D1); return true; }
            if (key >= Keys.NumPad1 && key <= Keys.NumPad9) { SelectLine(key - Keys.NumPad1); return true; }
            // Inventor ignores its own shortcuts (S, P, M, ...) while the card's command runs: end it, then let the key through
            if (key >= Keys.A && key <= Keys.Z) Close();
            return false;
        }

        void SelectLine(int i)
        {
            int n = _card.Lines.Count;
            if (n == 0) return;
            _card.Active = ((i % n) + n) % n;
            _card.ActivePill = 0;
            _card.Relayout();
            Preview();
        }

        void MovePill(int dir)
        {
            int n = ActiveLine?.Pills.Count ?? 0;
            if (n == 0) return;
            _card.ActivePill = ((_card.ActivePill + dir) % n + n) % n;
            _card.Invalidate();
        }

        void InsertAll()
        {
            var lines = _autoAll.Where(l => Used(l) && l.Commit != null && l.Error == null).ToList();
            var left = _autoAll.Where(l => Used(l) && l.Commit != null && l.Error != null).ToList();   // their preview failed
            foreach (var l in left) Log.Write($"auto: left out {l.Title}: {l.Error}");
            Close();
            try
            {
                var (done, failed, overlaps, seconds) = InsertLines(lines);
                _say($"Auto-assembled {done.Count} of {lines.Count} in {seconds:0.0} s (one undo)."
                     + (overlaps.Count > 0 ? $" Overlaps ({overlaps.Count}): " + string.Join("; ", overlaps.Take(3)) + (overlaps.Count > 3 ? "; more in the log" : "") + "." : " No overlaps.")
                     + (failed.Count > 0 ? " Failed: " + string.Join("; ", failed.Take(3).Select(f => $"{f.Line.Title}: {f.Why}")) : "")
                     + (left.Count > 0 ? $" Left out {left.Count}: " + string.Join("; ", left.Take(3).Select(l => $"{l.Title}: {l.Error}")) : ""));
            }
            catch (Exception e) { _say("Error: " + e.Message); Log.Write("auto: " + e); }
        }

        // Commits these lines as one undo step, then looks for overlaps: Enter on the card and the chat (McpAuto)
        // both insert here. A line that fails is left out and the rest still go in.
        (List<(CardLine Line, string What)> Done, List<(CardLine Line, string Why)> Failed, List<string> Overlaps, double Seconds) InsertLines(List<CardLine> lines)
        {
            var sw = Stopwatch.StartNew();
            var done = new List<(CardLine Line, string What)>();
            var failed = new List<(CardLine Line, string Why)>();
            int before = 0;
            try { before = _core.ActiveAssembly().Def.Occurrences.Count; } catch (Exception) { }
            _core.OneUndo("Shaper: auto-assemble", () =>
            {
                foreach (var l in lines)
                {
                    try { done.Add((l, l.Commit())); }
                    catch (Exception e) { failed.Add((l, e.Message)); Log.Write("auto insert: " + e); }
                }
                foreach (var l in lines.Where(l => l.AfterAll != null))
                    try { l.AfterAll(); } catch (Exception e) { Log.Write("auto after: " + e); }
            });
            // what the insert ran into: belts through spacers, parts sketched over each other
            var overlaps = new List<string>();
            try { overlaps = _core.Overlaps(before); } catch (Exception e) { Log.Write("auto overlaps: " + e); }
            foreach (var o in overlaps) Log.Write("auto overlap: " + o);
            return (done, failed, overlaps, sw.Elapsed.TotalSeconds);
        }

        Pill ActivePillObj => ActiveLine is CardLine l && l.Pills.Count > 0 ? l.Pills[Math.Clamp(_card.ActivePill, 0, l.Pills.Count - 1)] : null;

        // Digits typed into the active typed pill (e.g. tooth counts): Enter sets it, Esc cancels.
        // Typing starts by clicking the pill or by pressing a digit while it is the active pill.
        bool Typing(Keys key)
        {
            var p = ActivePillObj;
            if (p == null || !p.Typed) return false;
            int digit = key >= Keys.D0 && key <= Keys.D9 ? key - Keys.D0 : key >= Keys.NumPad0 && key <= Keys.NumPad9 ? key - Keys.NumPad0 : -1;
            if (digit >= 0) { if ((p.Typing ?? "").Length < 3) p.Typing = (p.Typing ?? "") + digit; _card.Relayout(); return true; }
            if (p.Typing == null) return false;
            switch (key)
            {
                case Keys.Back: p.Typing = p.Typing.Length > 0 ? p.Typing[..^1] : ""; _card.Relayout(); return true;
                case Keys.Escape: p.Typing = null; _card.Relayout(); return true;
                case Keys.Enter:
                    string typed = p.Typing;
                    p.Typing = null;
                    int i = p.Options.FindIndex(o => o.TrimEnd('T', ' ', 'm') == typed);
                    if (i < 0) { _say($"{p.Label}: {typed} isn't an option ({p.Options[0]} to {p.Options[^1]})."); _card.Relayout(); return true; }
                    ChangePill(i - p.Index);
                    return true;
            }
            return false;
        }

        void StopTyping()
        {
            foreach (var l in _card.Lines)
                foreach (var p in l.Pills) p.Typing = null;
        }

        void ChangePill(int dir)
        {
            var line = ActiveLine;
            if (line == null || line.Pills.Count == 0) return;
            var p = line.Pills[Math.Clamp(_card.ActivePill, 0, line.Pills.Count - 1)];
            if (p.Options.Count == 0) return;
            p.Index = ((p.Index + dir) % p.Options.Count + p.Options.Count) % p.Options.Count;
            p.Typing = null;
            line.Error = null;  // the last choice's error (e.g. a failed preview) doesn't apply to this one
            Forget(line);
            try { line.Changed?.Invoke(p); }
            catch (Exception e) { line.Error = e.Message; Log.Write("pill: " + e); }
            if (_auto) RefreshGroups(line);
            _card.Relayout();
            Preview();
        }

        // For the test harness: the grouped auto card for the active assembly, drawn into a bitmap.
        internal System.Drawing.Bitmap DrawAutoCard(string openGroup)
        {
            var (lines, _, _, _, _) = AutoLines();
            _autoAll = lines;
            _groups = Group(lines);
            foreach (var g in _groups) { g.Open = g.Name == openGroup; g.Row.Pills[1].Index = g.Open ? 1 : 0; Summarize(g, null); }
            _card.Lines = Shown();
            _card.Active = Math.Max(0, _card.Lines.FindIndex(l => l.Indent));
            _card.CreateControl();
            _card.Relayout();
            var bmp = new System.Drawing.Bitmap(_card.Width, _card.Height);
            _card.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, _card.Width, _card.Height));
            return bmp;
        }

        void RefreshGroups(CardLine changed)
        {
            foreach (var g in _groups) Summarize(g, null);
            _card.Lines = Shown();
            _card.Active = Math.Max(0, _card.Lines.IndexOf(changed));
        }

        void Insert()
        {
            if (_auto) { InsertAll(); return; }
            var line = ActiveLine;
            if (line == null) return;
            if (line.Commit == null) { Close(); return; }
            if (line.Error != null) { _say(line.Error); return; }
            Close();  // ends the interaction (and its preview) before changing the model
            var sw = Stopwatch.StartNew();
            try
            {
                string what = line.Commit();
                _say($"Inserted {what} in {sw.Elapsed.TotalSeconds:0.00} s.");
            }
            catch (ShaperException e) { _say(e.Message); }
            catch (Exception e) { _say("Error: " + e.Message); Log.Write("insert: " + e); }
        }
    }
}

// Hand-drawn controls in the card style: pill buttons, pill pickers, chips, text fields,
// a thumbnail tile grid and a list of cards. Sizes are in 96-dpi units scaled by S.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ShaperAddIn
{
    static class Dark
    {
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        // Dark scrollbars on Windows 10/11.
        public static T Scrollbars<T>(T c) where T : Control
        {
            void Apply() => SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
            if (c.IsHandleCreated) Apply();
            c.HandleCreated += (_, _) => Apply();
            return c;
        }

        public static void Prep(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        }

        // A dark option list under `anchor` (screen coordinates); calls pick with the chosen index.
        public static void Dropdown(Control owner, Rectangle anchor, IList<string> options, int current, Action<int> pick)
        {
            var menu = new ContextMenuStrip
            {
                Renderer = new MenuLook(), BackColor = Theme.Surface, ForeColor = Theme.Text,
                Font = Theme.F(9f), ShowImageMargin = false, ShowCheckMargin = false,
                MaximumSize = new Size(0, Screen.FromRectangle(anchor).WorkingArea.Height * 2 / 3)
            };
            for (int i = 0; i < options.Count; i++)
            {
                int k = i;
                var item = new ToolStripMenuItem(options[i]) { ForeColor = Theme.Text, Padding = new Padding(4, 2, 12, 2) };
                if (i == current) item.Font = Theme.F(9f, FontStyle.Bold);
                item.Click += (_, _) => pick(k);
                menu.Items.Add(item);
            }
            menu.MinimumSize = new Size(anchor.Width, 0);
            menu.Closed += (_, _) => owner.BeginInvoke(new Action(menu.Dispose));
            menu.Show(anchor.Left, anchor.Bottom + 2);
            if (current >= 0 && current < menu.Items.Count) menu.Items[current].Select();
        }

        class MenuLook : ToolStripProfessionalRenderer
        {
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Theme.Surface);
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using var pen = new Pen(Theme.Border);
                e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected) return;
                using var b = new SolidBrush(Theme.A(Theme.Accent, 60));
                e.Graphics.FillRectangle(b, 2, 0, e.Item.Width - 4, e.Item.Height);
            }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = Theme.Text; base.OnRenderItemText(e); }
        }

        public static readonly StringFormat Typo = StringFormat.GenericTypographic;
        public static readonly StringFormat Center = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        public static readonly StringFormat Ellipsis = new() { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
    }

    abstract class Drawn : Control
    {
        protected bool Hover;

        protected Drawn()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
        }

        protected float S => DeviceDpi / 96f;

        protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected Size Measure(string s, Font f)
        {
            using var g = CreateGraphics();
            var sz = g.MeasureString(s, f, PointF.Empty, Dark.Typo);
            return new Size((int)Math.Ceiling(sz.Width), (int)Math.Ceiling(sz.Height));
        }
    }

    class PillButton : Drawn
    {
        readonly bool _accent;

        public PillButton(string text, Action click, bool accent = false)
        {
            Text = text;
            _accent = accent;
            Font = Theme.F(8.5f, FontStyle.Bold);
            Click += (_, _) => click();
            Margin = new Padding(0, 0, 6, 0);
        }

        public override Size GetPreferredSize(Size proposed)
        {
            var t = Measure(Text, Font);
            return new Size(t.Width + (int)(24 * S), (int)(26 * S));
        }

        protected override void OnTextChanged(EventArgs e) { Size = GetPreferredSize(Size.Empty); base.OnTextChanged(e); }
        protected override void OnCreateControl() { Size = GetPreferredSize(Size.Empty); base.OnCreateControl(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            Color fill = _accent ? (Hover ? ControlPaint.Light(Theme.Accent, 0.15f) : Theme.Accent) : Theme.White(Hover ? 22 : 10);
            Theme.Fill(g, r, r.Height / 2, fill, _accent ? Theme.Accent : Hover ? Theme.A(Theme.Accent, 150) : Theme.Border);
            using var b = new SolidBrush(_accent ? Color.White : Theme.Text);
            g.DrawString(Text, Font, b, r, Dark.Center);
        }
    }

    // A pill like on the cards: "Label value ▾". Click / wheel = next, right-click = previous.
    class PillPicker : Drawn
    {
        public string Label;
        public List<string> Options;
        int _index;
        public event Action Changed;
        readonly Font _bold;

        public PillPicker(string label, IEnumerable<string> options, int index = 0)
        {
            Label = label;
            Options = new List<string>(options);
            _index = Math.Clamp(index, 0, Math.Max(0, Options.Count - 1));
            Font = Theme.F(8.5f);
            _bold = Theme.F(8.5f, FontStyle.Bold);
            Margin = new Padding(0, 0, 6, 6);
        }

        public int Index
        {
            get => _index;
            set { _index = Math.Clamp(value, 0, Math.Max(0, Options.Count - 1)); Size = GetPreferredSize(Size.Empty); Invalidate(); }
        }

        public string Value => Options.Count > 0 ? Options[_index] : "";

        public override Size GetPreferredSize(Size proposed)
        {
            int w = Measure(Label, Font).Width + (int)(5 * S) + Measure(Value, _bold).Width;
            return new Size(w + (int)(30 * S), (int)(26 * S));
        }

        protected override void OnCreateControl() { Size = GetPreferredSize(Size.Empty); base.OnCreateControl(); }

        void Step(int d)
        {
            if (Options.Count == 0) return;
            Index = ((_index + d) % Options.Count + Options.Count) % Options.Count;
            Changed?.Invoke();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (Options.Count > 0)
                Dark.Dropdown(this, RectangleToScreen(ClientRectangle), Options, _index, i => { if (i != _index) { Index = i; Changed?.Invoke(); } });
            base.OnMouseDown(e);
        }
        protected override void OnMouseWheel(MouseEventArgs e) { Step(e.Delta > 0 ? -1 : 1); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            float s = S;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            Theme.Fill(g, r, r.Height / 2, Hover ? Theme.A(Theme.Accent, 30) : Theme.White(8), Hover ? Theme.A(Theme.Accent, 150) : Theme.Border);
            using var muted = new SolidBrush(Theme.Muted);
            using var text = new SolidBrush(Theme.Text);
            float x = 11 * s, y = (Height - Measure("Ag", Font).Height) / 2f;
            g.DrawString(Label, Font, muted, x, y, Dark.Typo);
            x += Measure(Label, Font).Width + 5 * s;  // typographic measuring drops a trailing space
            g.DrawString(Value, _bold, text, x, y, Dark.Typo);
            x += Measure(Value, _bold).Width + 5 * s;
            float cy = Height / 2f;
            g.FillPolygon(muted, new[] { new PointF(x, cy - 1.5f * s), new PointF(x + 5 * s, cy - 1.5f * s), new PointF(x + 2.5f * s, cy + 1.5f * s) });
        }
    }

    // A row of chips (tabs, type filter). Wraps to as many lines as it needs.
    class ChipBar : Drawn
    {
        public readonly List<string> Items;
        int _selected;
        int _hover = -1;
        readonly List<RectangleF> _rects = new();
        readonly bool _tabs;
        public event Action Changed;

        public ChipBar(IEnumerable<string> items, bool tabs = false)
        {
            Items = new List<string>(items);
            _tabs = tabs;
            Font = tabs ? Theme.F(9f, FontStyle.Bold) : Theme.F(8.25f);
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        }

        public int Selected
        {
            get => _selected;
            set { _selected = value; Invalidate(); }
        }

        float LayoutChips(float width)
        {
            _rects.Clear();
            float s = S, x = 0, y = 0, h = (_tabs ? 28 : 24) * s, gap = 6 * s;
            foreach (var it in Items)
            {
                float w = Measure(it, Font).Width + (_tabs ? 26 : 20) * s;
                if (x > 0 && x + w > width) { x = 0; y += h + gap; }
                _rects.Add(new RectangleF(x, y, w, h));
                x += w + gap;
            }
            return y + h + 1;
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            int need = (int)Math.Ceiling(LayoutChips(Width));
            if (need != Height) Height = need;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = _rects.FindIndex(r => r.Contains(e.Location));
            if (h != _hover) { _hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            int i = _rects.FindIndex(r => r.Contains(e.Location));
            if (i >= 0 && i != _selected) { _selected = i; Invalidate(); Changed?.Invoke(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            LayoutChips(Width);
            using var text = new SolidBrush(Theme.Text);
            using var muted = new SolidBrush(Theme.Muted);
            for (int i = 0; i < _rects.Count; i++)
            {
                var r = _rects[i];
                r.Inflate(-0.5f, -0.5f);
                bool on = i == _selected;
                Theme.Fill(g, r, r.Height / 2,
                    on ? Theme.A(Theme.Accent, 34) : Theme.White(i == _hover ? 16 : 6),
                    on ? Theme.A(Theme.Accent, 160) : Theme.Border);
                g.DrawString(Items[i], Font, on ? text : muted, r, Dark.Center);
            }
        }
    }

    // Rounded text field.
    class Field : Panel
    {
        public readonly TextBox Box;

        public Field(string placeholder, float pt = 9.5f)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Panel;
            Box = new TextBox
            {
                BorderStyle = BorderStyle.None, BackColor = Theme.Surface, ForeColor = Theme.Text,
                PlaceholderText = placeholder, Font = Theme.F(pt),
            };
            Box.GotFocus += (_, _) => Invalidate();
            Box.LostFocus += (_, _) => Invalidate();
            Controls.Add(Box);
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        }

        float S => DeviceDpi / 96f;

        protected override void OnLayout(LayoutEventArgs e)
        {
            int padX = (int)(12 * S), padY = (int)(7 * S);
            int h = Box.PreferredHeight + 2 * padY;
            if (Height != h) Height = h;
            Box.SetBounds(padX, padY, Math.Max(10, Width - 2 * padX), Box.PreferredHeight);
            base.OnLayout(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Dark.Prep(e.Graphics);
            Theme.Fill(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 8 * S, Theme.Surface,
                Box.Focused ? Theme.A(Theme.Accent, 170) : Theme.Border);
        }

        protected override void OnClick(EventArgs e) { Box.Focus(); base.OnClick(e); }
    }

    // Small text line (muted or white).
    class TextLine : Drawn
    {
        readonly bool _muted;

        public TextLine(string text, bool muted = true, float pt = 8.25f, FontStyle style = FontStyle.Regular)
        {
            Text = text;
            _muted = muted;
            Font = Theme.F(pt, style);
            Cursor = Cursors.Default;
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            using var g = CreateGraphics();
            int need = (int)Math.Ceiling(g.MeasureString(Text, Font, Math.Max(10, Width)).Height) + 2;
            if (need != Height) Height = need;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Dark.Prep(e.Graphics);
            using var b = new SolidBrush(_muted ? Theme.Muted : Theme.Text);
            e.Graphics.DrawString(Text, Font, b, new RectangleF(0, 0, Width, Height));
        }
    }

    // Thumbnail tiles for library results.
    class TileGrid : ScrollableControl
    {
        public List<Part> Items = new();
        public Func<Part, Image> Thumb;          // null until loaded
        public event Action<Part> Activated;
        public event Action<Part> Selected;
        int _sel = -1, _hover = -1;
        readonly Font _name = Theme.F(8.25f, FontStyle.Bold);
        readonly Font _meta = Theme.F(7.5f);

        public TileGrid()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Panel;
            AutoScroll = true;
            Dark.Scrollbars(this);
        }

        float S => DeviceDpi / 96f;
        float TileW => 112 * S;
        float TileH => 150 * S;
        float Gap => 8 * S;
        int Cols => Math.Max(1, (int)((ClientSize.Width - Gap) / (TileW + Gap)));

        public void SetItems(List<Part> items)
        {
            Items = items;
            _sel = _hover = -1;
            AutoScrollPosition = Point.Empty;
            Relayout();
        }

        void Relayout()
        {
            int rows = (Items.Count + Cols - 1) / Cols;
            AutoScrollMinSize = new Size(0, (int)(rows * (TileH + Gap) + Gap));
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }
        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        RectangleF TileRect(int i)
        {
            int cols = Cols;
            float total = cols * TileW + (cols - 1) * Gap;
            float x0 = Math.Max(Gap, (ClientSize.Width - total) / 2);
            return new RectangleF(x0 + (i % cols) * (TileW + Gap), Gap + (i / cols) * (TileH + Gap) + AutoScrollPosition.Y, TileW, TileH);
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < Items.Count; i++)
                if (TileRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h != _hover) { _hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            int i = HitTest(e.Location);
            if (i < 0) return;
            _sel = i;
            Invalidate();
            Selected?.Invoke(Items[i]);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            int i = HitTest(e.Location);
            if (i >= 0) Activated?.Invoke(Items[i]);
        }

        public Part Current => _sel >= 0 && _sel < Items.Count ? Items[_sel] : Items.Count > 0 ? Items[0] : null;

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            g.Clear(Theme.Panel);
            float s = S;
            using var text = new SolidBrush(Theme.Text);
            using var muted = new SolidBrush(Theme.Muted);
            for (int i = 0; i < Items.Count; i++)
            {
                var r = TileRect(i);
                if (r.Bottom < 0 || r.Top > ClientSize.Height) continue;
                bool sel = i == _sel, hov = i == _hover;
                Theme.Fill(g, r, 8 * s, sel ? Theme.A(Theme.Accent, 26) : Theme.White(hov ? 14 : 6),
                    sel ? Theme.A(Theme.Accent, 170) : hov ? Theme.A(Theme.Accent, 90) : Theme.Border);
                var tr = new RectangleF(r.X + 8 * s, r.Y + 8 * s, r.Width - 16 * s, r.Width - 16 * s);
                Theme.Fill(g, tr, 6 * s, Theme.Surface);
                if (Thumb?.Invoke(Items[i]) is Image img)
                {
                    using var clip = Theme.Round(tr, 6 * s);
                    var old = g.Clip;
                    g.SetClip(clip);
                    g.DrawImage(img, tr);
                    g.Clip = old;
                }
                var p = Items[i];
                g.DrawString(p.Title, _name, text, new RectangleF(r.X + 8 * s, tr.Bottom + 4 * s, r.Width - 16 * s, 30 * s));
                g.DrawString(string.IsNullOrEmpty(p.sku) ? p.vendor : $"{p.sku} · {p.vendor}", _meta, muted,
                    new RectangleF(r.X + 8 * s, tr.Bottom + 34 * s, r.Width - 16 * s, 14 * s), Dark.Ellipsis);
            }
        }
    }

    // A list of small cards (check results).
    class CardList : ScrollableControl
    {
        public List<(string Title, string Detail, bool Bad)> Items = new();
        public event Action<int> Activated;
        int _sel = -1;
        readonly Font _title = Theme.F(8.5f, FontStyle.Bold);
        readonly Font _detail = Theme.F(7.75f);

        public CardList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
            AutoScroll = true;
            Dark.Scrollbars(this);
        }

        float S => DeviceDpi / 96f;
        float RowH => 46 * S;

        public void SetItems(List<(string, string, bool)> items)
        {
            Items = items;
            _sel = -1;
            AutoScrollMinSize = new Size(0, (int)(items.Count * (RowH + 6 * S)));
            Invalidate();
        }

        RectangleF Row(int i) => new(2, i * (RowH + 6 * S) + AutoScrollPosition.Y, ClientSize.Width - 4, RowH);

        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            for (int i = 0; i < Items.Count; i++)
                if (Row(i).Contains(e.Location)) { _sel = i; Invalidate(); return; }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (_sel >= 0) Activated?.Invoke(_sel);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            g.Clear(Theme.Panel);
            float s = S;
            using var text = new SolidBrush(Theme.Text);
            using var err = new SolidBrush(Theme.Error);
            using var muted = new SolidBrush(Theme.Muted);
            for (int i = 0; i < Items.Count; i++)
            {
                var r = Row(i);
                if (r.Bottom < 0 || r.Top > ClientSize.Height) continue;
                bool sel = i == _sel;
                Theme.Fill(g, r, 8 * s, Theme.White(sel ? 18 : 6), sel ? Theme.A(Theme.Accent, 160) : Theme.Border);
                var (title, detail, bad) = Items[i];
                g.DrawString(title, _title, text, new RectangleF(r.X + 12 * s, r.Y + 7 * s, r.Width - 24 * s, 16 * s), Dark.Ellipsis);
                g.DrawString(detail, _detail, bad ? err : muted, new RectangleF(r.X + 12 * s, r.Y + 25 * s, r.Width - 24 * s, 14 * s), Dark.Ellipsis);
            }
        }
    }

    // A dark card with lines of text (calculator results, key help).
    class InfoCard : Drawn
    {
        public string[] Lines = Array.Empty<string>();
        readonly Font _mono = new("Consolas", 9f);

        public InfoCard()
        {
            Cursor = Cursors.Default;
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        }

        public void SetLines(params string[] lines)
        {
            Lines = lines;
            Height = (int)((Lines.Length * 17 + 20) * S);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Dark.Prep(g);
            float s = S;
            Theme.Fill(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 8 * s, Theme.Bg, Theme.Border);
            using var text = new SolidBrush(Theme.Text);
            using var muted = new SolidBrush(Theme.Muted);
            for (int i = 0; i < Lines.Length; i++)
                g.DrawString(Lines[i], _mono, i == 0 ? text : muted, 12 * s, (10 + i * 17) * s);
        }
    }
}

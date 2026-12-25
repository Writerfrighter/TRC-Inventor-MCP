// Part search by the pointer (Ctrl+Shift+G): type a SKU, name or type, Enter places it.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ShaperAddIn
{
    class SearchPopup : Form
    {
        readonly Core _core;
        readonly Action<string> _say;
        readonly TextBox _box;
        readonly ListBox _list;
        readonly Label _hint;
        const string KeyHelp = "Enter place (follows your cursor) · ↑ ↓ choose · Esc close";
        readonly Dictionary<string, Image> _thumbs = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _loading = new(StringComparer.OrdinalIgnoreCase);
        readonly Font _name = Theme.F(9f, FontStyle.Bold);
        readonly Font _meta = Theme.F(7.75f);
        List<Part> _hits = new();
        public Action<Part> Place;

        float S => DeviceDpi / 96f;

        public SearchPopup(Core core, Action<string> say)
        {
            _core = core;
            _say = say;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Bg;
            KeyPreview = true;
            Padding = new Padding(8);
            Width = 420;
            Height = 400;

            _box = new TextBox
            {
                Dock = DockStyle.Top, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, ForeColor = Theme.Text,
                Font = Theme.F(11f), PlaceholderText = "Search parts: SKU, name, type…",
            };
            var boxWrap = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(10, 7, 10, 4), BackColor = Theme.Surface };
            boxWrap.Controls.Add(_box);
            _list = new ListBox
            {
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Theme.Bg, ForeColor = Theme.Text,
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 46, IntegralHeight = false,
            };
            _hint = new Label
            {
                Dock = DockStyle.Bottom, Height = 22, ForeColor = Theme.Muted, Font = _meta, TextAlign = ContentAlignment.MiddleLeft,
                Text = KeyHelp,
            };
            Controls.Add(_list);
            Controls.Add(new Panel { Dock = DockStyle.Top, Height = 6 });
            Controls.Add(boxWrap);
            Controls.Add(_hint);

            _box.TextChanged += (_, _) => Search();
            _list.DrawItem += DrawItem;
            _list.DoubleClick += (_, _) => PlaceSelected();
            Deactivate += (_, _) => Hide();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Size = new Size((int)(420 * S), (int)(400 * S));
            _list.ItemHeight = (int)(46 * S);
            using var path = Theme.Round(new RectangleF(0, 0, Width, Height), 10 * S);
            Region = new Region(path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Fill(e.Graphics, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 10 * S, Theme.Bg, Theme.Border);
        }

        public void Open(IWin32Window owner)
        {
            if (_core.Lib == null) { _say("The library is still loading."); return; }
            var p = Cursor.Position;
            var area = Screen.FromPoint(p).WorkingArea;
            Location = new Point(Math.Clamp(p.X - Width / 2, area.Left, area.Right - Width), Math.Clamp(p.Y - 30, area.Top, area.Bottom - Height));
            _box.Text = "";
            Search();
            if (!Visible) Show(owner);
            Activate();
            _box.Focus();
        }

        void Search()
        {
            if (_core.Lib == null) return;
            bool empty = _box.Text.Trim() == "";
            _hits = empty ? _core.Recent() : _core.Lib.Search(_box.Text, "", 40);
            _hint.Text = empty ? (_hits.Count > 0 ? "Recent parts · Enter place · ↑ ↓ choose · Esc close" : "Type a part name, size or SKU")
                : _hits.Count == 0 ? "No parts found" : _core.Lib.ClosestOnly ? "No exact match, closest parts · Enter place" : KeyHelp;
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var h in _hits) _list.Items.Add(h.Title);
            _list.EndUpdate();
            if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        }

        // Not ProcessCmdKey: Inventor's message loop never calls it.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            Action act = e.KeyData switch
            {
                Keys.Escape => Hide,
                Keys.Enter => PlaceSelected,
                Keys.Down => () => Step(1),
                Keys.Up => () => Step(-1),
                _ => null,
            };
            if (act == null) return;
            e.SuppressKeyPress = true;   // before acting: placing a part can run its own message loop
            act();
        }

        void Step(int d)
        {
            if (_list.Items.Count == 0) return;
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + d, 0, _list.Items.Count - 1);
        }

        void PlaceSelected()
        {
            if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _hits.Count) return;
            var p = _hits[_list.SelectedIndex];
            Hide();
            try { Place?.Invoke(p); }
            catch (Exception e) { _say(e.Message); }
        }

        void DrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _hits.Count) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var r = e.Bounds;
            using (var bg = new SolidBrush(Theme.Bg)) g.FillRectangle(bg, r);
            bool sel = (e.State & DrawItemState.Selected) != 0;
            if (sel) Theme.Fill(g, new RectangleF(r.X + 2, r.Y + 1, r.Width - 4, r.Height - 2), 6, Theme.White(18), Theme.A(Theme.Accent, 140));
            var part = _hits[e.Index];
            var thumbRect = new Rectangle(r.X + 6, r.Y + 4, r.Height - 8, r.Height - 8);
            Theme.Fill(g, thumbRect, 4, Theme.Surface);
            string path = _core.Lib.AbsPath(part);
            if (_thumbs.TryGetValue(path, out var img) && img != null) g.DrawImage(img, thumbRect);
            else LoadThumb(path);
            float x = thumbRect.Right + 8;
            using var text = new SolidBrush(Theme.Text);
            using var muted = new SolidBrush(Theme.Muted);
            g.DrawString(part.Title, _name, text, new RectangleF(x, r.Y + 5, r.Right - x - 6, 18), new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
            string meta = string.Join(" · ", new[] { part.sku, part.vendor, part.type }.Where(s => !string.IsNullOrEmpty(s)));
            g.DrawString(meta, _meta, muted, x, r.Y + 25);
        }

        void LoadThumb(string path)
        {
            if (!_loading.Add(path)) return;
            var th = new Thread(() =>
            {
                Image img = null;
                try { img = Thumbs.Get(path, 96); } catch (Exception) { }
                if (IsHandleCreated) BeginInvoke(() => { _thumbs[path] = img; _list.Invalidate(); });
            }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }
    }
}

// The card by the pointer: one "line" per thing that fits, the active one expanded with
// pills you change with ← → (Shift+← → picks the pill), Tab or 1-9 for another line,
// Enter inserts, Esc closes. Drawn by hand to look like FRCShaper's cards; never takes focus.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace ShaperAddIn
{
    public class Pill
    {
        public string Label;
        public List<string> Options = new();
        public int Index;
        public string Value => Options.Count > 0 ? Options[Math.Clamp(Index, 0, Options.Count - 1)] : "";
        public bool Typed;        // a number you type (click it, then digits and Enter) instead of a list
        public string Typing;     // digits typed so far, or null
        public string Shown => Typing != null ? Typing + "▏" : Value;
    }

    public class CardLine
    {
        public string Kind = "";
        public string Title = "";
        public string Note;
        public string Error;
        public List<Pill> Pills = new();
        public Func<List<(string Path, Inventor.Matrix M)>> Preview;   // null: nothing to show
        public Func<string> Commit;                                       // null: info only
        public Action<Pill> Changed;                                      // a pill changed: re-plan
        public bool Indent;                                               // an item shown under its group's row
        public Action AfterAll;                                           // after every line of an insert (gears clock their teeth once their shafts are full)
    }

    class CardForm : Form
    {
        public List<CardLine> Lines = new();
        public int Active, ActivePill;
        public event Action<int> LineClicked;
        public event Action<int, int> PillClicked;   // pill index, +1 / -1
        public event Action<int> PillTyping;         // a typed pill was clicked: start typing into it
        public event Action InsertClicked;

        readonly Font _title = Theme.F(9.5f, FontStyle.Bold);
        readonly Font _pill = Theme.F(8.25f);
        readonly Font _pillBold = Theme.F(8.25f, FontStyle.Bold);
        readonly Font _small = Theme.F(7.5f);
        readonly Font _key = Theme.F(7.5f, FontStyle.Bold);

        readonly List<RectangleF> _lineRects = new();
        readonly List<RectangleF> _pillRects = new();
        RectangleF _enterRect;

        static readonly (string Key, string Label)[] Footer =
            { ("Enter", "insert"), ("← →", "change"), ("⇧ ← →", "setting"), ("Tab", "next"), ("Esc", "close") };

        public CardForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            Opacity = 0.97;
            Width = 360;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080;  // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x21) { m.Result = (IntPtr)3; return; }  // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            base.WndProc(ref m);
        }

        float S => DeviceDpi / 96f;

        // Recompute the layout (height depends on the active line) and repaint.
        public void Relayout()
        {
            using var g = CreateGraphics();
            float s = S, pad = 6 * s, y = pad, w = 360 * s;
            _lineRects.Clear();
            _pillRects.Clear();
            for (int i = 0; i < Lines.Count; i++)
            {
                var line = Lines[i];
                float h = 28 * s, ind = line.Indent ? 14 * s : 0;
                if (i == Active)
                {
                    float x = pad + ind + 8 * s, py = y + 28 * s;
                    foreach (var p in line.Pills)
                    {
                        float pw = PillWidth(g, p) + 18 * s;
                        if (x + pw > w - pad - 8 * s && x > pad + ind + 8 * s) { x = pad + ind + 8 * s; py += 26 * s; }
                        _pillRects.Add(new RectangleF(x, py, pw, 21 * s));
                        x += pw + 6 * s;
                    }
                    h = py - y + (line.Pills.Count > 0 ? 27 * s : 0);
                    if (line.Note != null || line.Error != null) h += 18 * s;
                    h += 4 * s;
                }
                _lineRects.Add(new RectangleF(pad + ind, y, w - 2 * pad - ind, h));
                y += h + 3 * s;
            }
            // at most 70% of the screen: scroll so the active line (and its pills) stays in view
            float maxBody = Screen.FromControl(this).WorkingArea.Height * 0.7f - 30 * s;
            float scroll = 0;
            if (y > maxBody && Active < _lineRects.Count)
            {
                var ar = _lineRects[Active];
                scroll = Math.Clamp(ar.Bottom + 3 * s - maxBody, 0, y - maxBody);
                if (ar.Y - scroll < pad) scroll = ar.Y - pad;
                for (int i = 0; i < _lineRects.Count; i++) _lineRects[i] = Offset(_lineRects[i], -scroll);
                for (int i = 0; i < _pillRects.Count; i++) _pillRects[i] = Offset(_pillRects[i], -scroll);
                y = maxBody;
            }
            _bodyBottom = y;
            y += 4 * s;  // divider + footer
            Width = (int)w;
            Height = (int)(y + 26 * s);
            using var path = Theme.Round(new RectangleF(0, 0, Width, Height), 10 * s);
            Region = new Region(path);
            Invalidate();
        }

        float _bodyBottom;
        static RectangleF Offset(RectangleF r, float dy) => new(r.X, r.Y + dy, r.Width, r.Height);

        float PillWidth(Graphics g, Pill p) =>
            g.MeasureString(p.Label, _pill, PointF.Empty, StringFormat.GenericTypographic).Width + 5 * S +
            g.MeasureString(p.Shown, _pillBold, PointF.Empty, StringFormat.GenericTypographic).Width + 10 * S;

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            float s = S;
            var tf = StringFormat.GenericTypographic;
            Theme.Fill(g, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 10 * s, Theme.Bg, Theme.Border);

            using var text = new SolidBrush(Theme.Text);
            using var muted = new SolidBrush(Theme.Muted);
            using var err = new SolidBrush(Theme.Error);
            int pillIdx = 0;
            var body = g.Save();
            g.SetClip(new RectangleF(0, 0, Width, _bodyBottom + 2 * s));
            for (int i = 0; i < Lines.Count && i < _lineRects.Count; i++)
            {
                var line = Lines[i];
                var r = _lineRects[i];
                bool active = i == Active;
                if (r.Bottom < 0 || r.Y > _bodyBottom) { if (active) pillIdx += line.Pills.Count; continue; }
                if (active) Theme.Fill(g, r, 7 * s, Theme.White(18), Theme.A(Theme.Accent, 140));
                string title = line.Title;
                float titleMax = r.Width - 48 * s;
                while (title.Length > 4 && g.MeasureString(title, _title, PointF.Empty, tf).Width > titleMax)
                    title = title[..^2] + "…";
                g.DrawString(title, _title, active ? text : muted, r.X + 9 * s, r.Y + 7 * s, tf);
                if (!active && line.Kind == "group" && (line.Error ?? line.Note) is string sum)   // a closed group: what's in it, on its row
                {
                    float tx = r.X + 9 * s + g.MeasureString(title, _title, PointF.Empty, tf).Width + 8 * s, room = r.Right - 36 * s - tx;
                    while (sum.Length > 4 && g.MeasureString(sum, _small, PointF.Empty, tf).Width > room) sum = sum[..^2] + "…";
                    if (room > 30 * s) g.DrawString(sum, _small, line.Error != null ? err : muted, tx, r.Y + 9 * s, tf);
                }

                // right badge: ↵ on the active line, its number on the others
                var badge = new RectangleF(r.Right - 30 * s, r.Y + 6 * s, 22 * s, 16 * s);
                if (active)
                {
                    _enterRect = badge;
                    Theme.Fill(g, badge, 4 * s, line.Commit != null && line.Error == null ? Theme.Accent : Theme.Border);
                    Centered(g, "↵", _key, Brushes.White, badge);
                }
                else if (i < 9)
                {
                    Theme.Fill(g, badge, 4 * s, Theme.White(10), Theme.Border);
                    Centered(g, (i + 1).ToString(), _key, muted, badge);
                }
                if (!active) continue;

                for (int k = 0; k < line.Pills.Count; k++, pillIdx++)
                {
                    var pr = _pillRects[pillIdx];
                    bool on = k == ActivePill;
                    Theme.Fill(g, pr, pr.Height / 2, on ? Theme.A(Theme.Accent, 30) : Theme.White(8),
                        on ? Theme.A(Theme.Accent, 150) : Theme.Border);
                    var p = line.Pills[k];
                    float x = pr.X + 9 * s, ty = pr.Y + 4 * s;
                    g.DrawString(p.Label, _pill, muted, x, ty, tf);
                    x += g.MeasureString(p.Label, _pill, PointF.Empty, tf).Width + 5 * s;  // typographic measuring drops a trailing space
                    g.DrawString(p.Shown, _pillBold, text, x, ty, tf);
                    x += g.MeasureString(p.Shown, _pillBold, PointF.Empty, tf).Width + 4 * s;
                    float cy = pr.Y + pr.Height / 2;
                    g.FillPolygon(muted, new[] { new PointF(x, cy - 1.5f * s), new PointF(x + 5 * s, cy - 1.5f * s), new PointF(x + 2.5f * s, cy + 1.5f * s) });
                }
                if (line.Error != null || line.Note != null)
                    g.DrawString(line.Error ?? line.Note, _small, line.Error != null ? err : muted,
                        new RectangleF(r.X + 9 * s, r.Bottom - 21 * s, r.Width - 18 * s, 16 * s), tf);
            }

            g.Restore(body);
            // footer: divider and key hints
            float fy = Height - 26 * s;
            using (var pen = new Pen(Theme.Border, 1f)) g.DrawLine(pen, 8 * s, fy - 2 * s, Width - 8 * s, fy - 2 * s);
            float fx = 9 * s;
            foreach (var (key, label) in Footer)
            {
                float kw = g.MeasureString(key, _key, PointF.Empty, tf).Width + 10 * s;
                float lw = g.MeasureString(label, _small, PointF.Empty, tf).Width;
                if (fx + kw + lw + 4 * s > Width - 8 * s) break;
                var kr = new RectangleF(fx, fy + 5 * s, kw, 15 * s);
                Theme.Fill(g, kr, 3 * s, Theme.White(8), Theme.Border);
                Centered(g, key, _key, text, kr);
                g.DrawString(label, _small, muted, fx + kw + 4 * s, fy + 7 * s, tf);
                fx += kw + lw + 14 * s;
            }
        }

        static void Centered(Graphics g, string s, Font f, Brush b, RectangleF r)
        {
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(s, f, b, r, sf);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (_enterRect.Contains(e.Location)) { InsertClicked?.Invoke(); return; }
            if (e.Y > _bodyBottom) return;   // scrolled-away lines lie under the footer
            for (int i = 0; i < _pillRects.Count; i++)
                if (_pillRects[i].Contains(e.Location))
                {
                    var p = Active < Lines.Count && i < Lines[Active].Pills.Count ? Lines[Active].Pills[i] : null;
                    if (p == null || p.Options.Count == 0) return;
                    if (p.Typed) { PillTyping?.Invoke(i); return; }
                    int k = i, cur = p.Index;
                    var r = _pillRects[i];
                    Dark.Dropdown(this, RectangleToScreen(Rectangle.Round(r)), p.Options, cur,
                        pick => { if (pick != cur) PillClicked?.Invoke(k, pick - cur); });
                    return;
                }
            for (int i = 0; i < _lineRects.Count; i++)
                if (_lineRects[i].Contains(e.Location) && i != Active) { LineClicked?.Invoke(i); return; }
        }

        // Next to the pointer, kept on screen.
        public void PlaceNear(Point p)
        {
            var area = Screen.FromPoint(p).WorkingArea;
            int x = p.X + 18, y = p.Y + 18;
            if (x + Width > area.Right) x = p.X - Width - 18;
            if (y + Height > area.Bottom) y = area.Bottom - Height - 4;
            Location = new Point(Math.Max(area.Left, x), Math.Max(area.Top, y));
        }
    }
}

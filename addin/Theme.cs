// Look and feel (FRCShaper-style dark cards), plus a small log file for load problems.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;

namespace ShaperAddIn
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(18, 21, 29);
        public static readonly Color Panel = Color.FromArgb(22, 26, 35);
        public static readonly Color Surface = Color.FromArgb(30, 35, 46);
        public static readonly Color Border = Color.FromArgb(43, 52, 69);
        public static readonly Color Text = Color.FromArgb(248, 250, 252);
        public static readonly Color Muted = Color.FromArgb(148, 163, 184);
        public static readonly Color Error = Color.FromArgb(248, 113, 113);
        public static Color Accent = Color.FromArgb(34, 197, 94);  // TRC green; "accent" in settings.json

        public static void SetAccent(string hex)
        {
            if (hex is { Length: 7 } && hex[0] == '#' &&
                int.TryParse(hex[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
                Accent = Color.FromArgb(255, Color.FromArgb(rgb));
        }

        public static Color A(Color c, int alpha) => Color.FromArgb(alpha, c);
        public static Color White(int alpha) => Color.FromArgb(alpha, 255, 255, 255);

        static readonly string Family = new InstalledFontCollection().Families.Any(f => f.Name == "IBM Plex Sans")
            ? "IBM Plex Sans" : "Segoe UI";

        public static Font F(float pt, FontStyle style = FontStyle.Regular) => new(Family, pt, style);

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Fill(Graphics g, RectangleF r, float radius, Color fill, Color? border = null)
        {
            using var path = Round(r, radius);
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            if (border is Color c)
                using (var pen = new Pen(c, 1f)) g.DrawPath(pen, path);
        }
    }

    static class Log
    {
        public static void Write(string text)
        {
            try
            {
                string p = Store.PathOf("addin.log");
                System.IO.Directory.CreateDirectory(Store.Dir);
                if (System.IO.File.Exists(p) && new System.IO.FileInfo(p).Length > 1_000_000) System.IO.File.Delete(p);
                System.IO.File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
            }
            catch (Exception) { }
        }
    }
}

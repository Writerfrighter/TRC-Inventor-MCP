// Ribbon icons, drawn in code (no image files to ship) and handed to Inventor as IPictureDisp.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ShaperAddIn
{
    static class Icons
    {
        [StructLayout(LayoutKind.Sequential)]
        struct PictDesc { public int cbSize; public int picType; public IntPtr handle; public IntPtr extra; }

        [DllImport("oleaut32.dll")]
        static extern int OleCreatePictureIndirect(ref PictDesc desc, ref Guid riid, bool own, out IntPtr picture);

        static Guid IPictureDisp = new("7BF80981-BF32-101A-8BBB-00AA00300CAB");

        static readonly Color Steel = Color.FromArgb(96, 104, 116);
        static readonly Color Dark = Color.FromArgb(45, 50, 58);
        static readonly Color Accent = Color.FromArgb(22, 163, 74);  // TRC green

        public static object Small(string kind) => Make(kind, 16);
        public static object Large(string kind) => Make(kind, 32);

        static object Make(string kind, int size)
        {
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(size / 32f, size / 32f);
                Draw(g, kind);
            }
            var desc = new PictDesc { cbSize = Marshal.SizeOf<PictDesc>(), picType = 3, handle = bmp.GetHicon() };  // PICTYPE_ICON
            Marshal.ThrowExceptionForHR(OleCreatePictureIndirect(ref desc, ref IPictureDisp, true, out IntPtr ptr));
            try { return Marshal.GetObjectForIUnknown(ptr); }
            finally { Marshal.Release(ptr); }
        }

        static void Draw(Graphics g, string kind)
        {
            using var steel = new SolidBrush(Steel);
            using var accent = new SolidBrush(Accent);
            using var pen = new Pen(Dark, 2f) { LineJoin = LineJoin.Round };
            using var accentPen = new Pen(Accent, 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            switch (kind)
            {
                case "bolt":
                    var head = new[] { new PointF(9, 3), new PointF(23, 3), new PointF(25, 7), new PointF(23, 11), new PointF(9, 11), new PointF(7, 7) };
                    g.FillPolygon(accent, head);
                    g.DrawPolygon(pen, head);
                    g.FillRectangle(steel, 12, 11, 8, 18);
                    g.DrawRectangle(pen, 12, 11, 8, 18);
                    for (int y = 15; y <= 27; y += 3) g.DrawLine(pen, 12, y, 20, y - 2);
                    break;
                case "bearing":
                    g.FillEllipse(steel, 2, 2, 28, 28);
                    g.DrawEllipse(pen, 2, 2, 28, 28);
                    g.FillEllipse(Brushes.White, 9, 9, 14, 14);
                    g.DrawEllipse(pen, 9, 9, 14, 14);
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4;
                        g.FillEllipse(accent, 16 + 9.5f * (float)Math.Cos(a) - 2.5f, 16 + 9.5f * (float)Math.Sin(a) - 2.5f, 5, 5);
                    }
                    break;
                case "shaft":
                    var hex = new[] { new PointF(3, 13), new PointF(6, 8), new PointF(29, 8), new PointF(29, 24), new PointF(6, 24), new PointF(3, 19) };
                    g.FillPolygon(steel, hex);
                    g.DrawPolygon(pen, hex);
                    g.DrawLine(pen, 6, 16, 29, 16);
                    g.FillRectangle(accent, 13, 6, 4, 20);
                    break;
                case "library":
                    for (int i = 0; i < 4; i++)
                    {
                        int x = 3 + (i % 2) * 14, y = 3 + (i / 2) * 14;
                        g.FillRectangle(i == 0 ? accent : steel, x, y, 12, 12);
                        g.DrawRectangle(pen, x, y, 12, 12);
                    }
                    break;
                case "center":
                    g.DrawEllipse(pen, 2, 9, 12, 12);
                    g.DrawEllipse(pen, 18, 9, 12, 12);
                    g.DrawLine(accentPen, 8, 15, 24, 15);
                    g.FillEllipse(accent, 6, 13, 4, 4);
                    g.FillEllipse(accent, 22, 13, 4, 4);
                    break;
                case "belt":
                    g.FillEllipse(steel, 2, 8, 14, 14);
                    g.FillEllipse(steel, 19, 11, 10, 10);
                    g.DrawLine(accentPen, 9, 8, 24, 11);
                    g.DrawLine(accentPen, 9, 22, 24, 21);
                    g.DrawEllipse(pen, 2, 8, 14, 14);
                    g.DrawEllipse(pen, 19, 11, 10, 10);
                    break;
                case "check":
                    g.FillRectangle(steel, 6, 3, 20, 26);
                    g.DrawRectangle(pen, 6, 3, 20, 26);
                    using (var p = new Pen(Accent, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(p, new[] { new PointF(10, 16), new PointF(15, 22), new PointF(23, 10) });
                    break;
                case "auto":     // two plates with a shaft through them
                    g.FillRectangle(steel, 4, 4, 6, 24);
                    g.DrawRectangle(pen, 4, 4, 6, 24);
                    g.FillRectangle(steel, 22, 4, 6, 24);
                    g.DrawRectangle(pen, 22, 4, 6, 24);
                    g.DrawLine(accentPen, 2, 16, 30, 16);
                    g.FillEllipse(accent, 13, 12, 6, 8);
                    break;
                case "pockets":  // plate with triangle pockets
                    g.FillRectangle(steel, 2, 5, 28, 22);
                    g.DrawRectangle(pen, 2, 5, 28, 22);
                    g.FillPolygon(accent, new[] { new PointF(6, 23), new PointF(14, 9), new PointF(22, 23) });
                    g.FillPolygon(accent, new[] { new PointF(17, 9), new PointF(26, 9), new PointF(21.5f, 18) });
                    break;
                case "cam":      // router bit over a plate
                    g.FillRectangle(steel, 2, 22, 28, 7);
                    g.DrawRectangle(pen, 2, 22, 28, 7);
                    g.FillRectangle(accent, 13, 9, 6, 16);
                    g.FillRectangle(steel, 10, 3, 12, 6);
                    g.DrawRectangle(pen, 10, 3, 12, 6);
                    break;
                default:  // panel
                    g.FillRectangle(steel, 3, 3, 26, 26);
                    g.DrawRectangle(pen, 3, 3, 26, 26);
                    g.FillRectangle(accent, 19, 5, 8, 22);
                    break;
            }
        }
    }
}

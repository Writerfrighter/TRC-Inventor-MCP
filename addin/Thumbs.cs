// Part previews: the thumbnail Inventor saves in each file, read through the Windows shell
// (no need to open the part). Cached as PNGs.

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ShaperAddIn
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize { public int cx, cy; }

    static class Thumbs
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        // Call from an STA thread. Returns null if the file has no thumbnail.
        public static Bitmap Get(string path, int size = 192)
        {
            string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(
                $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{size}")));
            string png = Store.PathOf(Path.Combine("thumbs_cs", key + ".png"));
            if (File.Exists(png))
                using (var img = Image.FromFile(png)) return new Bitmap(img);

            SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
            IntPtr h;
            int hr;
            try { hr = factory.GetImage(new NativeSize { cx = size, cy = size }, 0x8 | 0x1, out h); }  // THUMBNAILONLY | BIGGERSIZEOK
            finally { Marshal.ReleaseComObject(factory); }
            if (hr != 0) return null;
            try
            {
                var bmp = Image.FromHbitmap(h);
                Directory.CreateDirectory(Path.GetDirectoryName(png));
                bmp.Save(png, ImageFormat.Png);
                return bmp;
            }
            finally { DeleteObject(h); }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using PdfPigDoc = UglyToad.PdfPig.PdfDocument;

namespace StealthPDF
{
    // Dark pages (View > Dark pages, Ctrl+Shift+D): light text on dark paper for reading at night.
    // Only what is shown on screen changes. Saving, printing, exporting, thumbnails and OCR all render
    // the page as it is. Idea borrowed from Darkline's "Dark pages" (anomalyco/darkline, MIT/Apache);
    // no code was copied.
    //
    // How: each rendered page bitmap has its lightness turned around while its hue stays, so black text
    // becomes light, white paper becomes dark grey and red stays red. Photos and other pictures on the
    // page are left as they are, found by PdfPig as image rectangles. A page that is mostly one picture
    // (a scan) is turned dark as a whole, because a scanned page of text is what people read.
    internal static class DarkPaper
    {
        private static volatile bool _enabled;
        public static bool Enabled { get => _enabled; set => _enabled = value; }

        // Paper and ink in dark mode. Ink is a soft light grey rather than pure white, so long reading
        // is easier on the eyes.
        private const byte PaperLevel = 30;
        private const byte InkLevel = 222;

        private static readonly SolidColorBrush DarkBrush = MakeBrush();
        private static SolidColorBrush MakeBrush()
        {
            var b = new SolidColorBrush(Color.FromRgb(PaperLevel, PaperLevel, (byte)(PaperLevel + 2)));
            b.Freeze();
            return b;
        }

        /// <summary>The page background behind a rendered bitmap and for empty slots while pages stream in.</summary>
        public static Brush Paper => _enabled ? DarkBrush : Brushes.White;

        // Lightness 0..255 (after turning around) mapped to the paper..ink range.
        private static readonly byte[] Ramp = BuildRamp();
        private static byte[] BuildRamp()
        {
            var r = new byte[256];
            for (int v = 0; v < 256; v++)
                r[v] = (byte)(PaperLevel + (v * (InkLevel - PaperLevel) + 127) / 255);
            return r;
        }

        /// <summary>
        /// Turns a BGRA page bitmap dark in place. Pixels inside <paramref name="keep"/> (pixel rectangles
        /// of pictures) are only made opaque over white, so photos keep their own colours.
        /// </summary>
        public static void Apply(byte[] bgra, int w, int h, IReadOnlyList<Int32Rect>? keep)
        {
            if (bgra is null || w <= 0 || h <= 0 || bgra.Length < w * h * 4) return;
            // Rows are independent, so a big zoomed-in page is spread over the CPU's cores.
            System.Threading.Tasks.Parallel.For(0, h, y => ApplyRow(bgra, w, y, keep));
        }

        private static void ApplyRow(byte[] bgra, int w, int y, IReadOnlyList<Int32Rect>? keep)
        {
            List<(int x0, int x1)>? spans = null;
            if (keep != null)
                foreach (var k in keep)
                    if (y >= k.Y && y < k.Y + k.Height)
                        (spans ??= new List<(int, int)>(2)).Add((Math.Max(0, k.X), Math.Min(w, k.X + k.Width)));

            int row = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2], a = bgra[i + 3];
                if (a < 255)
                {
                    // PDFium leaves unpainted paper transparent: put it on white first.
                    int inv = 255 - a;
                    b = (b * a + 255 * inv + 127) / 255;
                    g = (g * a + 255 * inv + 127) / 255;
                    r = (r * a + 255 * inv + 127) / 255;
                }

                bool inPicture = false;
                if (spans != null)
                    for (int s = 0; s < spans.Count; s++)
                        if (x >= spans[s].x0 && x < spans[s].x1) { inPicture = true; break; }

                if (!inPicture)
                {
                    // Lightness turned around, hue kept: c' = c + 255 - (max + min). This is the colour
                    // with the opposite HSL lightness and the same hue and saturation.
                    int mx = Math.Max(r, Math.Max(g, b));
                    int mn = Math.Min(r, Math.Min(g, b));
                    int shift = 255 - mx - mn;
                    r = Ramp[r + shift];
                    g = Ramp[g + shift];
                    b = Ramp[b + shift];
                }

                bgra[i] = (byte)b;
                bgra[i + 1] = (byte)g;
                bgra[i + 2] = (byte)r;
                bgra[i + 3] = 255;
            }
        }

        // ── Where the pictures are ────────────────────────────────────────────────────────────────
        // Per file version and page, the pictures as fractions of the page (0..1, top-left origin), so
        // one lookup serves every render size. The key holds the file's size and write time, so a file
        // changed on disk and opened again from the same path is read afresh.
        private static readonly ConcurrentDictionary<(string file, long stamp, int page), Rect[]> PictureCache = new();
        private const int PictureCacheCap = 20000;

        // One PdfPig document kept open for the file being drawn, so each page costs only its own
        // content, not a fresh parse of the whole file.
        private static readonly object PigLock = new();
        private static string? _pigKey;
        private static PdfPigDoc? _pig;

        /// <summary>Picture rectangles of a page in pixels of a <paramref name="w"/> x <paramref name="h"/> render.
        /// Null when the page should go dark as a whole (no pictures, a scan, or the page couldn't be read).</summary>
        public static IReadOnlyList<Int32Rect>? PictureRects(string file, int pageIndex, int w, int h)
        {
            if (string.IsNullOrEmpty(file) || w <= 0 || h <= 0) return null;
            long stamp;
            try
            {
                var fi = new System.IO.FileInfo(file);
                if (!fi.Exists) return null;
                stamp = fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1);
            }
            catch { return null; }
            if (PictureCache.Count > PictureCacheCap) PictureCache.Clear();
            var fractions = PictureCache.GetOrAdd((file, stamp, pageIndex), key => ReadPictures(key.file, key.stamp, key.page));
            if (fractions.Length == 0) return null;
            var list = new List<Int32Rect>(fractions.Length);
            foreach (var f in fractions)
            {
                int x0 = (int)Math.Floor(f.X * w), y0 = (int)Math.Floor(f.Y * h);
                int x1 = (int)Math.Ceiling((f.X + f.Width) * w), y1 = (int)Math.Ceiling((f.Y + f.Height) * h);
                x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(w, x1); y1 = Math.Min(h, y1);
                if (x1 > x0 && y1 > y0) list.Add(new Int32Rect(x0, y0, x1 - x0, y1 - y0));
            }
            return list;
        }

        // A picture covering this much of the page makes it a scan, which goes dark as a whole.
        private const double ScanCoverage = 0.85;
        // Pictures smaller than this share of the page (bullets, rules drawn as images) go dark with the text.
        private const double TinyPicture = 0.002;

        private static Rect[] ReadPictures(string file, long stamp, int pageIndex)
        {
            try
            {
                lock (PigLock)
                {
                    string key = file + "|" + stamp;
                    if (_pig is null || _pigKey != key)
                    {
                        _pig?.Dispose();
                        _pig = null;
                        _pig = PdfPigDoc.Open(file);
                        _pigKey = key;
                    }
                    var pig = _pig;
                    if (pageIndex < 0 || pageIndex >= pig.NumberOfPages) return [];
                    var page = pig.GetPage(pageIndex + 1);
                    // PdfPig gives picture positions in the page as shown: origin at the bottom-left of
                    // the visible (crop) box, with the page's own rotation already applied, the same box
                    // and turn PDFium draws.
                    double pw = page.Width, ph = page.Height;
                    if (pw <= 0 || ph <= 0) return [];
                    var found = new List<Rect>();
                    foreach (var img in page.GetImages())
                    {
                        var bb = img.Bounds;
                        double left = Math.Max(bb.Left, 0), right = Math.Min(bb.Right, pw);
                        double bottom = Math.Max(bb.Bottom, 0), top = Math.Min(bb.Top, ph);
                        if (right <= left || top <= bottom) continue;
                        var r = new Rect(left / pw, (ph - top) / ph, (right - left) / pw, (top - bottom) / ph);
                        double share = r.Width * r.Height;
                        if (share >= ScanCoverage) return [];   // a scan: the whole page goes dark
                        if (share < TinyPicture) continue;
                        found.Add(r);
                    }
                    return found.ToArray();
                }
            }
            catch
            {
                return [];   // unreadable for PdfPig: the whole page goes dark, which is still readable
            }
        }
    }
}

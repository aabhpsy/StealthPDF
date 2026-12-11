using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using PdfSharpCore;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using StealthPDF.Services.Fonts;

namespace StealthPDF.Services.Creation
{
    /// <summary>
    /// Lays out a plain text file (.txt, .csv, .log, code...) as real, selectable PDF text: a
    /// monospaced font so columns line up, long lines wrapped, a new page when one fills up.
    /// Characters the main font can't draw (Devanagari, CJK...) switch that line to a font that can.
    /// </summary>
    internal static class TextToPdf
    {
        public const double FontSize = 10;
        private const double Margin = 54;   // 0.75 inch

        private static readonly string[] MonoFonts = ["Consolas", "Cascadia Mono", "Courier New", "Liberation Mono", "DejaVu Sans Mono"];

        /// <summary>Reads a text file, honouring a byte order mark; falls back to the system code page when it isn't valid UTF-8.</summary>
        public static string ReadText(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)) ||
                bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                using (var r = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    return r.ReadToEnd();
            try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
            catch (DecoderFallbackException) { return Encoding.Default.GetString(bytes); }
        }

        /// <summary>Appends the text as pages to <paramref name="pdf"/>. Returns the number of pages added.</summary>
        public static int AppendText(PdfDocument pdf, string text, PageSize pageSize, CancellationToken ct = default)
        {
            string mono = FirstInstalled(MonoFonts) ?? SystemFontResolver.Instance.DefaultFontName;
            var font = new XFont(mono, FontSize, XFontStyle.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode));
            var fallbackFonts = new Dictionary<string, XFont>(StringComparer.OrdinalIgnoreCase);

            text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
            if (text.Length > 0 && text[text.Length - 1] == '\n') text = text.Substring(0, text.Length - 1);
            var lines = text.Split('\n');

            int added = 0;
            PdfPage? page = null;
            XGraphics? gfx = null;
            double y = 0, lineHeight = FontSize * 1.35, bottom = 0, width = 0;

            void NewPage()
            {
                gfx?.Dispose();
                page = pdf.AddPage();
                page.Size = pageSize;
                gfx = XGraphics.FromPdfPage(page);
                y = Margin;
                bottom = page.Height.Point - Margin;
                width = page.Width.Point - 2 * Margin;
                added++;
            }

            try
            {
                NewPage();
                double charWidth = gfx!.MeasureString("MMMMMMMMMM", font).Width / 10;
                int perLine = Math.Max(8, (int)(width / Math.Max(1, charWidth)));
                int n = 0;
                foreach (var rawLine in lines)
                {
                    if ((++n & 255) == 0) ct.ThrowIfCancellationRequested();
                    XFont lineFont = font;
                    if (rawLine.Length > 0 && TextFontFallback.MissingCount(mono, rawLine) > 0)
                    {
                        string fam = TextFontFallback.ForText(mono, rawLine);
                        if (!fallbackFonts.TryGetValue(fam, out var ff))
                            fallbackFonts[fam] = ff = new XFont(fam, FontSize, XFontStyle.Regular, new XPdfFontOptions(PdfFontEncoding.Unicode));
                        lineFont = ff;
                    }

                    foreach (var piece in Wrap(gfx!, rawLine, lineFont, width, perLine))
                    {
                        if (y + lineHeight > bottom) NewPage();
                        if (piece.Length > 0)
                            gfx!.DrawString(piece, lineFont, XBrushes.Black, new XPoint(Margin, y + FontSize), XStringFormats.Default);
                        y += lineHeight;
                    }
                }
            }
            finally { gfx?.Dispose(); }
            return added;
        }

        // Splits one line into pieces that fit the width, breaking at the last space when there is one.
        private static IEnumerable<string> Wrap(XGraphics gfx, string line, XFont font, double width, int perLine)
        {
            if (line.Length == 0 || (line.Length <= perLine * 2 && gfx.MeasureString(line, font).Width <= width)) { yield return line; yield break; }
            int start = 0;
            while (start < line.Length)
            {
                // Search only around the expected line length, so a one-line 5 MB JSON file stays fast.
                int lo = 1, hi = Math.Min(line.Length - start, perLine * 2 + 8), fit = 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    if (gfx.MeasureString(line.Substring(start, mid), font).Width <= width) { fit = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                int end = start + fit;
                if (end < line.Length)
                {
                    int space = line.LastIndexOf(' ', end - 1, fit);
                    if (space > start) end = space + 1;
                    if (end < line.Length && char.IsLowSurrogate(line[end])) end--;   // keep surrogate pairs together
                    if (end <= start) end = Math.Min(line.Length, start + 2);
                }
                yield return line.Substring(start, end - start).TrimEnd();
                start = end;
            }
        }

        private static string? FirstInstalled(string[] families)
        {
            foreach (var f in families) if (SystemFontResolver.Instance.IsInstalled(f)) return f;
            return null;
        }
    }
}

using System;
using PdfSharpCore.Drawing;

namespace StealthPDF
{
    /// <summary>
    /// Burns page numbers, watermarks and the certification block into a PDF page. Pulled out of the
    /// Stamps partial class so it has no window or WPF control dependencies and the test project can
    /// draw real stamps and read them back. The on-screen preview in Stamps.cs mirrors this layout.
    /// </summary>
    internal static class StampPdfRenderer
    {
        internal static void DrawNumberPdf(XGraphics gfx, StampSpec spec, int pageIndex, int firstNumPage, int total, double pw, double ph, double mx, double my)
        {
            int number = spec.StartNumber + Math.Max(0, pageIndex - firstNumPage);
            string text = (string.IsNullOrEmpty(spec.Format) ? "{n}" : spec.Format)
                .Replace("{n}", number.ToString()).Replace("{N}", total.ToString());
            if (text.Length == 0) return;

            var font = new XFont(StealthPDF.Services.Fonts.TextFontFallback.ForText("Segoe UI", text), Math.Max(1, spec.NumFontPt), XFontStyle.Regular);
            var c = spec.NumColor;
            var brush = new XSolidBrush(XColor.FromArgb(255, c.R, c.G, c.B));
            var size = gfx.MeasureString(text, font);
            double w = size.Width, h = size.Height;

            int posH = spec.NumPosH;
            double x, y;
            if (posH < 0)   // custom
            {
                double cx = spec.NumCustomX;
                if (spec.NumMirror && (pageIndex % 2 == 1)) cx = 1 - cx;
                x = cx * pw - w / 2; y = spec.NumCustomY * ph - h / 2;
            }
            else
            {
                if (spec.NumMirror && posH != 1 && (pageIndex % 2 == 1)) posH = 2 - posH;
                x = posH == 0 ? mx : posH == 2 ? pw - w - mx : (pw - w) / 2;
                y = spec.NumPosV == 0 ? my : spec.NumPosV == 1 ? (ph - h) / 2 : ph - h - my;
            }
            gfx.DrawString(text, font, brush, new XRect(x, y, w, h), XStringFormats.TopLeft);
        }

        internal static void DrawWatermarkPdf(XGraphics gfx, StampSpec spec, double pw, double ph, double mx, double my, XImage? img)
        {
            double w, h;
            XFont? font = null;
            if (spec.WmIsImage)
            {
                if (img is null) return;
                w = pw * 0.5 * spec.WmScale;
                h = w * img.PixelHeight / Math.Max(1, img.PixelWidth);
            }
            else
            {
                if (string.IsNullOrEmpty(spec.WmText)) return;
                string wmFamily = StealthPDF.Services.Fonts.TextFontFallback.ForText(
                    string.IsNullOrWhiteSpace(spec.WmFont) ? "Segoe UI" : spec.WmFont, spec.WmText);
                try { font = new XFont(wmFamily, Math.Max(1, spec.WmFontPt), XFontStyle.Bold); }
                catch { font = new XFont("Segoe UI", Math.Max(1, spec.WmFontPt), XFontStyle.Bold); }
                var size = gfx.MeasureString(spec.WmText, font);
                w = size.Width; h = size.Height;
            }

            double cx, cy;
            if (spec.WmPosH < 0) { cx = spec.WmCustomX * pw; cy = spec.WmCustomY * ph; }
            else
            {
                cx = spec.WmPosH == 0 ? mx + w / 2 : spec.WmPosH == 2 ? pw - mx - w / 2 : pw / 2;
                cy = spec.WmPosV == 0 ? my + h / 2 : spec.WmPosV == 1 ? ph / 2 : ph - my - h / 2;
            }

            var state = gfx.Save();
            gfx.TranslateTransform(cx, cy);
            gfx.RotateTransform(-spec.WmAngle);
            if (spec.WmIsImage)
            {
                gfx.DrawImage(img, -w / 2, -h / 2, w, h);
            }
            else
            {
                byte a = (byte)Math.Max(0, Math.Min(255, spec.WmOpacity * 255));
                var c = spec.WmColor;
                gfx.DrawString(spec.WmText, font, new XSolidBrush(XColor.FromArgb(a, c.R, c.G, c.B)), new XRect(-w / 2, -h / 2, w, h), XStringFormats.Center);
            }
            gfx.Restore(state);
        }
        // ---- Certification stamp burn to PDF ----

        // Burns the composite certification block with XGraphics, mirroring BuildCertBlock's layout
        // field-for-field: transparent boxed outline, logo + label row, name, signature image,
        // date/time line. Position is the same (x,y) fraction used on screen so the saved PDF matches.
        internal static void DrawCertificationPdf(XGraphics gfx, StampSpec spec, int pageIndex, double pw, double ph, double mx, double my, XImage? logo, XImage? sig)
        {
            double basePt = 10 * spec.CertScale;
            var brush = new XSolidBrush(XColor.FromArgb(255, spec.CertColor.R, spec.CertColor.G, spec.CertColor.B));
            // Labels and names may be in any language (a Japanese company name, a Nepali signatory), and
            // the two can differ, so each picks its own font. One shared font for both drew one of them
            // as missing-glyph boxes whenever the label and the name were in different scripts.
            var labelFont = new XFont(StealthPDF.Services.Fonts.TextFontFallback.ForText("Segoe UI", spec.CertLabel), basePt, XFontStyle.Bold);
            var nameFont  = new XFont(StealthPDF.Services.Fonts.TextFontFallback.ForText("Segoe UI", spec.CertName), basePt * 1.05, XFontStyle.Regular);
            // The date can be in any script too (a culture's month names, or a date typed in Devanagari).
            string dateSample = string.IsNullOrEmpty(spec.CertDate) ? DateTime.Now.ToString("dd-MMM-yyyy") : spec.CertDate;
            var dateFont  = new XFont(StealthPDF.Services.Fonts.TextFontFallback.ForText("Segoe UI", dateSample), basePt * 0.9, XFontStyle.Regular);
            double pad = 7 * spec.CertScale, innerPad = 10 * spec.CertScale;

            double contentW = 0, contentH = 0;
            double logoSize = 26 * spec.CertScale * spec.CertLogoScale, sigH = 34 * spec.CertScale;
            double logoDrawW = logo is not null && logo.PointWidth > 0 && logo.PointHeight > 0 ? logoSize * logo.PointWidth / logo.PointHeight : logoSize;
            if (spec.CertShowLogo && logo is not null) contentW = Math.Max(contentW, logoDrawW + 6 + (spec.CertLabel.Length > 0 ? gfx.MeasureString(spec.CertLabel, labelFont).Width : 0));
            else if (spec.CertLabel.Length > 0) contentW = Math.Max(contentW, gfx.MeasureString(spec.CertLabel, labelFont).Width);
            if (spec.CertShowName && spec.CertName.Length > 0) contentW = Math.Max(contentW, gfx.MeasureString(spec.CertName, nameFont).Width);
            if (spec.CertShowSig && sig is not null) contentW = Math.Max(contentW, sigH * sig.PixelWidth / Math.Max(1, sig.PixelHeight));
            if (spec.CertShowDate)
            {
                string d = string.IsNullOrEmpty(spec.CertDate) ? DateTime.Now.ToString("dd-MMM-yyyy") : spec.CertDate;
                contentW = Math.Max(contentW, gfx.MeasureString(spec.CertShowTime ? $"{d}  {DateTime.Now:HH:mm}" : d, dateFont).Width);
            }
            if (spec.CertShowLogo && logo is not null && spec.CertLabel.Length > 0) contentH += Math.Max(logoSize, gfx.MeasureString(spec.CertLabel, labelFont).Height) + 3;
            else if (spec.CertLabel.Length > 0) contentH += gfx.MeasureString(spec.CertLabel, labelFont).Height + 3;
            if (spec.CertShowName && spec.CertName.Length > 0) contentH += gfx.MeasureString(spec.CertName, nameFont).Height + 4;
            if (spec.CertShowSig && sig is not null) contentH += sigH + 4;
            if (spec.CertShowDate) contentH += gfx.MeasureString("Mg", dateFont).Height;
            if (contentW <= 0 || contentH <= 0) return;

            double blockW = contentW + innerPad * 2, blockH = contentH + pad * 2;
            double bx, by;
            if (spec.CertPosH < 0) { bx = spec.CertCustomX * pw - blockW / 2; by = spec.CertCustomY * ph - blockH / 2; }
            else
            {
                bx = spec.CertPosH == 0 ? mx : spec.CertPosH == 2 ? pw - blockW - mx : (pw - blockW) / 2;
                by = spec.CertPosV == 0 ? my : spec.CertPosV == 1 ? (ph - blockH) / 2 : ph - blockH - my;
            }

            // Outline only - never a fill - so whatever is under the stamp stays readable.
            var boxPen = new XPen(XColor.FromArgb(255, spec.CertColor.R, spec.CertColor.G, spec.CertColor.B), 1.2);
            if (spec.CertBorder == 1) gfx.DrawRoundedRectangle(boxPen, bx, by, blockW, blockH, 5, 5); else gfx.DrawRectangle(boxPen, bx, by, blockW, blockH);

            double x = bx + innerPad, y = by + pad;
            if (spec.CertShowLogo && logo is not null && spec.CertLabel.Length > 0)
            {
                double logoW = logo.PointWidth > 0 && logo.PointHeight > 0 ? logoSize * logo.PointWidth / logo.PointHeight : logoSize;
                gfx.DrawImage(logo, x, y, logoW, logoSize);
                gfx.DrawString(spec.CertLabel, labelFont, brush, new XRect(x + logoW + 6, y, contentW - logoW - 6, Math.Max(logoSize, gfx.MeasureString(spec.CertLabel, labelFont).Height)), XStringFormats.CenterLeft);
                y += Math.Max(logoSize, gfx.MeasureString(spec.CertLabel, labelFont).Height) + 3;
            }
            else if (spec.CertLabel.Length > 0) { gfx.DrawString(spec.CertLabel, labelFont, brush, new XRect(x, y, contentW, gfx.MeasureString(spec.CertLabel, labelFont).Height), XStringFormats.TopLeft); y += gfx.MeasureString(spec.CertLabel, labelFont).Height + 3; }
            if (spec.CertShowName && spec.CertName.Length > 0) { gfx.DrawString(spec.CertName, nameFont, brush, new XRect(x, y, contentW, gfx.MeasureString(spec.CertName, nameFont).Height), XStringFormats.TopLeft); y += gfx.MeasureString(spec.CertName, nameFont).Height + 4; }
            if (spec.CertShowSig && sig is not null) { double sw = sigH * sig.PixelWidth / Math.Max(1, sig.PixelHeight); gfx.DrawImage(sig, x, y, sw, sigH); y += sigH + 4; }
            if (spec.CertShowDate)
            {
                string d = string.IsNullOrEmpty(spec.CertDate) ? DateTime.Now.ToString("dd-MMM-yyyy") : spec.CertDate;
                gfx.DrawString(spec.CertShowTime ? $"{d}  {DateTime.Now:HH:mm}" : d, dateFont, brush, new XRect(x, y, contentW, gfx.MeasureString("Mg", dateFont).Height), XStringFormats.TopLeft);
            }
        }
    }
}

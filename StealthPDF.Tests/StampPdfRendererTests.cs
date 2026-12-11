using System.IO;
using System.Linq;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services.Fonts;
using Xunit;

namespace StealthPDF.Tests
{
    // Burns real stamps into a PDF and reads the text back, the same calls the Stamp tool makes on save.
    public class StampPdfRendererTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-stamps-" + Guid.NewGuid().ToString("N"));

        public StampPdfRendererTests()
        {
            Directory.CreateDirectory(_dir);
            SystemFontResolver.Install();
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private string Stamp(StampSpec spec, int pages, bool cert)
        {
            string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pdf");
            var doc = new PdfDocument();
            for (int i = 0; i < pages; i++) doc.AddPage();
            for (int i = 0; i < pages; i++)
            {
                var page = doc.Pages[i];
                double pw = page.Width.Point, ph = page.Height.Point, mx = pw * 0.05, my = ph * 0.04;
                using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
                if (spec.WmEnabled) StampPdfRenderer.DrawWatermarkPdf(gfx, spec, pw, ph, mx, my, null);
                if (cert) StampPdfRenderer.DrawCertificationPdf(gfx, spec, i, pw, ph, mx, my, null, null);
                if (spec.NumbersEnabled) StampPdfRenderer.DrawNumberPdf(gfx, spec, i, 0, pages, pw, ph, mx, my);
            }
            doc.Save(path);
            return path;
        }

        private static string[] PageTexts(string path)
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
            return pdf.GetPages().Select(p => string.Concat(p.Letters.Select(l => l.Value))).ToArray();
        }

        private static string NoSpace(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

        [Fact]
        public void PageNumbers_AreWrittenOnEveryPage()
        {
            var spec = new StampSpec { NumbersEnabled = true, Format = "Page {n} of {N}" };
            var texts = PageTexts(Stamp(spec, 3, cert: false));
            for (int i = 0; i < 3; i++) Assert.Contains($"Page{i + 1}of3", NoSpace(texts[i]));
        }

        [Fact]
        public void TextWatermark_IsWrittenOnEveryPage()
        {
            var spec = new StampSpec { WmEnabled = true, WmText = "CONFIDENTIAL", WmAngle = 45, WmOpacity = 0.3, WmFontPt = 60 };
            Assert.All(PageTexts(Stamp(spec, 2, cert: false)), t => Assert.Contains("CONFIDENTIAL", NoSpace(t)));
        }

        // The label and the name can be in different scripts. Each needs its own font, or one of them
        // comes out as missing-glyph boxes. Only checked where this machine has fonts for both scripts.
        [Fact]
        public void CertificationBlock_KeepsLabelAndNameInDifferentScripts()
        {
            const string label = "प्रमाणित", name = "山田 太郎";
            var spec = new StampSpec
            {
                CertEnabled = true, CertLabel = label, CertName = name, CertShowName = true,
                CertShowDate = true, CertDate = "11-Dec-2026", CertShowSig = false, CertShowLogo = false,
            };
            string text = NoSpace(PageTexts(Stamp(spec, 1, cert: true))[0]);
            Assert.Contains("11-Dec-2026", text);
            if (TextFontFallback.MissingCount(TextFontFallback.ForText("Segoe UI", label), label) == 0)
                Assert.Contains(NoSpace(label), text);
            if (TextFontFallback.MissingCount(TextFontFallback.ForText("Segoe UI", name), name) == 0)
                Assert.Contains(NoSpace(name), text);
        }
    }
}

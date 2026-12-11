using System.IO;
using System.Linq;
using System.Text;
using PdfSharpCore.Pdf;
using StealthPDF.Services.Creation;
using StealthPDF.Services.Fonts;
using Xunit;

namespace StealthPDF.Tests
{
    public class TextToPdfTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-text-" + Guid.NewGuid().ToString("N"));
        public TextToPdfTests() { Directory.CreateDirectory(_dir); SystemFontResolver.Install(); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private string Render(string text)
        {
            string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pdf");
            using (var pdf = new PdfDocument())
            {
                TextToPdf.AppendText(pdf, text, PdfSharpCore.PageSize.A4);
                pdf.Save(path);
            }
            return path;
        }

        private static string[] PageTexts(string path)
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
            return doc.GetPages().Select(p => string.Concat(p.Letters.Select(l => l.Value))).ToArray();
        }

        [Fact]
        public void PlainText_IsRealSelectableText()
        {
            var pages = PageTexts(Render("Hello from StealthPDF\nSecond line, with tabs:\tdone"));
            Assert.Single(pages);
            Assert.Contains("HellofromStealthPDF", pages[0].Replace(" ", ""));
            Assert.Contains("done", pages[0]);
        }

        [Fact]
        public void LongText_FlowsOntoMorePages_AndLongLinesWrap()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < 200; i++) sb.Append("Line ").Append(i).Append('\n');
            sb.Append(string.Join(" ", Enumerable.Repeat("wrapping", 60))).Append(" END");
            var pages = PageTexts(Render(sb.ToString()));
            Assert.True(pages.Length >= 3, $"pages: {pages.Length}");
            Assert.Contains("Line199", pages.Last().Replace(" ", "") + pages[pages.Length - 2].Replace(" ", ""));
            Assert.Contains("END", pages.Last());
        }

        [Fact]
        public void Utf8File_WithoutBom_IsReadAsUtf8()
        {
            string path = Path.Combine(_dir, "n.txt");
            File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes("नमस्ते and café"));
            Assert.Equal("नमस्ते and café", TextToPdf.ReadText(path));
        }

        [Fact]
        public void Utf16File_WithBom_IsRead()
        {
            string path = Path.Combine(_dir, "u.txt");
            File.WriteAllText(path, "Résumé", Encoding.Unicode);
            Assert.Equal("Résumé", TextToPdf.ReadText(path));
        }
    }
}

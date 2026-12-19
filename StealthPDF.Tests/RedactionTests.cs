using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services.Redaction;
using Xunit;
using PigDoc = UglyToad.PdfPig.PdfDocument;

namespace StealthPDF.Tests
{
    public class PersonalDetailsTests
    {
        private static List<string> Found(string text, DetailKind kinds, params string[] words)
            => PersonalDetails.Find(text, kinds, words).Select(h => text.Substring(h.Start, h.Length)).ToList();

        [Fact]
        public void FindsEmailAndWebAddresses()
        {
            var hits = Found("Write to jane.doe+work@mail.example.org or see https://example.com/help.", DetailKind.Email | DetailKind.WebAddress);
            Assert.Equal(new[] { "jane.doe+work@mail.example.org", "https://example.com/help" }, hits);
        }

        [Fact]
        public void CardsMustPassLuhn()
        {
            Assert.Equal(new[] { "4111 1111 1111 1111" }, Found("Card 4111 1111 1111 1111 ok", DetailKind.Card));
            Assert.Empty(Found("Card 4111 1111 1111 1112 ok", DetailKind.Card));
        }

        [Fact]
        public void IbansMustPassMod97()
        {
            Assert.Equal(new[] { "GB82 WEST 1234 5698 7654 32" }, Found("Pay GB82 WEST 1234 5698 7654 32 now", DetailKind.BankAccount));
            Assert.Equal(new[] { "DE89370400440532013000" }, Found("IBAN DE89370400440532013000.", DetailKind.BankAccount));
            Assert.Empty(Found("Pay GB82 WEST 1234 5698 7654 33 now", DetailKind.BankAccount));
        }

        [Fact]
        public void IbanFollowedByCapitals_StillFound()
        {
            Assert.Equal(new[] { "GB82 WEST 1234 5698 7654 32" }, Found("GB82 WEST 1234 5698 7654 32 REF", DetailKind.BankAccount));
        }

        [Fact]
        public void FindsPhonesButNotPlainAmounts()
        {
            var hits = Found("Call +977 1 4412345 or (01) 441-2345. Total 1.234.567 and 98765.", DetailKind.Phone);
            Assert.Equal(new[] { "+977 1 4412345", "(01) 441-2345" }, hits);
        }

        [Fact]
        public void DatesAreNotPhones()
        {
            Assert.Empty(Found("Signed 2026-12-19 here", DetailKind.Phone));
            Assert.Equal(new[] { "2026-12-19", "19 December 2026", "Dec 19, 2026", "19/12/2026" },
                Found("2026-12-19, 19 December 2026, Dec 19, 2026 and 19/12/2026", DetailKind.Date));
            Assert.Empty(Found("Version 45/67/89", DetailKind.Date));
        }

        [Fact]
        public void TypedWords_IgnoreCase()
        {
            Assert.Equal(new[] { "Ghimire", "GHIMIRE" }, Found("Mr Ghimire and GHIMIRE", DetailKind.Words, "ghimire"));
        }

        [Fact]
        public void OverlapsKeepTheLongest()
        {
            // The card number contains runs that could pass for a phone; only the card is kept.
            var hits = PersonalDetails.Find("4111-1111-1111-1111", DetailKind.Card | DetailKind.Phone);
            var h = Assert.Single(hits);
            Assert.Equal(DetailKind.Card, h.Kind);
        }
    }

    public class RedactorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-tests-" + Guid.NewGuid().ToString("N"));
        public RedactorTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        // Blank (transparent) pixels: the redactor puts them on white.
        private static byte[] Blank(string path, int page, int w, int h) => new byte[w * h * 4];

        // Pages of plain Helvetica text, written by hand so the test needs no fonts installed.
        private string MakePdf(string name, string[] pages, int rotate = 0, PdfRectangle? crop = null, string? title = null, string? outline = null)
        {
            string path = Path.Combine(_dir, name);
            var doc = new PdfDocument();
            var font = new PdfDictionary(doc);
            font.Elements["/Type"] = new PdfName("/Font");
            font.Elements["/Subtype"] = new PdfName("/Type1");
            font.Elements["/BaseFont"] = new PdfName("/Helvetica");
            doc.Internals.AddObject(font);
            foreach (var text in pages)
            {
                var page = doc.AddPage();
                page.Width = PdfSharpCore.Drawing.XUnit.FromPoint(612);
                page.Height = PdfSharpCore.Drawing.XUnit.FromPoint(792);
                if (rotate != 0) page.Rotate = rotate;
                if (crop != null) page.CropBox = crop;
                var fonts = new PdfDictionary(doc);
                fonts.Elements["/F1"] = font.Reference;
                var res = new PdfDictionary(doc);
                res.Elements["/Font"] = fonts;
                page.Elements["/Resources"] = res;
                var content = new PdfDictionary(doc);
                content.CreateStream(Encoding.ASCII.GetBytes($"BT /F1 12 Tf 150 600 Td ({text}) Tj ET"));
                doc.Internals.AddObject(content);
                page.Elements["/Contents"] = content.Reference;
            }
            if (title != null) doc.Info.Title = title;
            if (outline != null) doc.Outlines.Add(outline, doc.Pages[0]);
            doc.Save(path);
            return path;
        }

        private string PageText(string path, int page)
        {
            using var pig = PigDoc.Open(path);
            return string.Join(" ", pig.GetPage(page + 1).GetWords().Select(w => w.Text));
        }

        // Every stream in the file, decoded, as text.
        private static string AllStreams(string path)
        {
            var sb = new StringBuilder();
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            foreach (var obj in doc.Internals.GetAllObjects())
                if (obj is PdfDictionary d && d.Stream != null)
                {
                    try { sb.Append(Encoding.ASCII.GetString(d.Stream.UnfilteredValue)); } catch { }
                }
            return sb.ToString();
        }

        [Fact]
        public void Email_IsGoneFromTheFile_AndOtherPagesKeepTheirText()
        {
            string src = MakePdf("in.pdf", new[] { "Contact john.doe@example.com today", "Nothing private here" });
            Assert.Contains("john.doe@example.com", AllStreams(src));

            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            var found = job.Find(DetailKind.Email, null);
            var m = Assert.Single(found);
            Assert.Equal(0, m.Page);
            Assert.Equal("john.doe@example.com", m.Text);
            // The box sits around the address only, not the whole line.
            var box = Assert.Single(m.Boxes);
            Assert.InRange(box.X, 0.25, 0.45);
            Assert.InRange(box.Y, 0.2, 0.3);

            string dst = Path.Combine(_dir, "out.pdf");
            var r = job.Apply(dst, found, Blank, new RedactOptions { Dpi = 72 });
            Assert.Equal(1, r.Pages);
            Assert.True(r.Checked);

            Assert.Equal("", PageText(dst, 0));
            Assert.Equal("Nothing private here", PageText(dst, 1));
            Assert.DoesNotContain("john", AllStreams(dst));
            Assert.DoesNotContain("Contact", AllStreams(dst));   // the whole old drawing of the page went
        }

        [Fact]
        public void PageTurnAndSize_AreKept()
        {
            string src = MakePdf("rot.pdf", new[] { "Phone +977 1 4412345" }, rotate: 90,
                crop: new PdfRectangle(new PdfSharpCore.Drawing.XPoint(50, 50), new PdfSharpCore.Drawing.XPoint(562, 742)));
            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            var found = job.Find(DetailKind.Phone, null);
            Assert.Single(found);
            int asked = 0;
            byte[]? Render(string p, int i, int w, int h) { asked++; Assert.Equal(512, w); Assert.Equal(692, h); return new byte[w * h * 4]; }
            string dst = Path.Combine(_dir, "out.pdf");
            job.Apply(dst, found, Render, new RedactOptions { Dpi = 72 });
            Assert.Equal(1, asked);

            using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            Assert.Equal(90, doc.Pages[0].Rotate);
            var mb = doc.Pages[0].MediaBox;
            Assert.Equal(512, mb.Width, 1);
            Assert.Equal(692, mb.Height, 1);
        }

        [Fact]
        public void TitlesAndBookmarks_LoseTheRemovedWords()
        {
            string src = MakePdf("t.pdf", new[] { "Report for Ghimire" }, title: "Ghimire salary", outline: "About Ghimire");
            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            var found = job.Find(DetailKind.Words, new[] { "ghimire" });
            Assert.Single(found);
            string dst = Path.Combine(_dir, "out.pdf");
            var r = job.Apply(dst, found, Blank, new RedactOptions { Dpi = 72, HiddenDetails = false });
            Assert.True(r.Checked);

            using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            Assert.DoesNotContain("Ghimire", doc.Info.Title ?? "");
            var outlines = (PdfDictionary)((PdfReference)doc.Internals.Catalog.Elements["/Outlines"]).Value;
            var first = (PdfDictionary)((PdfReference)outlines.Elements["/First"]).Value;
            Assert.Equal("About [removed]", first.Elements.GetString("/Title"));
        }

        [Fact]
        public void HiddenDetails_TakeOutProperties()
        {
            string src = MakePdf("h.pdf", new[] { "Card 4111 1111 1111 1111" }, title: "Payment form");
            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            var found = job.Find(DetailKind.Card, null);
            Assert.Single(found);
            string dst = Path.Combine(_dir, "out.pdf");
            job.Apply(dst, found, Blank, new RedactOptions { Dpi = 72, HiddenDetails = true });
            using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            Assert.True(string.IsNullOrEmpty(doc.Info.Title));
        }

        [Fact]
        public void NothingChosen_LeavesPagesAsTheyAre()
        {
            string src = MakePdf("n.pdf", new[] { "Plain text only" });
            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            string dst = Path.Combine(_dir, "out.pdf");
            var r = job.Apply(dst, new List<RedactionMatch>(), Blank, new RedactOptions { Dpi = 72 });
            Assert.Equal(0, r.Pages);
            Assert.Equal("Plain text only", PageText(dst, 0));
        }

        [Fact]
        public void WorkingCopy_IsDeletedOnDispose()
        {
            string src = MakePdf("d.pdf", new[] { "x" });
            string work = Path.Combine(_dir, "work.pdf");
            using (RedactionJob.Prepare(src, work)) Assert.True(File.Exists(work));
            Assert.False(File.Exists(work));
        }
    }
}

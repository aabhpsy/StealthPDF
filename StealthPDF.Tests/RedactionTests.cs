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
        public void TypedWords_AreWholeWords_WithAnySpacing()
        {
            Assert.Empty(Found("a program here", DetailKind.Words, "ram"));
            Assert.Equal(new[] { "Aabhash  Ghimire" }, Found("By Aabhash  Ghimire.", DetailKind.Words, "aabhash ghimire"));
        }

        [Fact]
        public void StatementColumns_AreNotPhones()
        {
            Assert.Empty(Found("1 500.00 2 300.00", DetailKind.Phone));
            Assert.Empty(Found("Paid 2026-12-19 12:30 today", DetailKind.Phone));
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
            // Measured from the crop box's left edge (50), not the page's: the number starts near x 188.
            Assert.InRange(found[0].Boxes[0].X, 0.24, 0.29);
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
        public void SharedResources_DontKeepTheRedrawnPagesDrawing()
        {
            // Two pages share one resources dictionary; each draws its own form with text.
            string path = Path.Combine(_dir, "shared.pdf");
            var doc = new PdfDocument();
            var font = new PdfDictionary(doc);
            font.Elements["/Type"] = new PdfName("/Font");
            font.Elements["/Subtype"] = new PdfName("/Type1");
            font.Elements["/BaseFont"] = new PdfName("/Helvetica");
            doc.Internals.AddObject(font);
            PdfDictionary Form(string text)
            {
                var fonts = new PdfDictionary(doc);
                fonts.Elements["/F1"] = font.Reference;
                var res = new PdfDictionary(doc);
                res.Elements["/Font"] = fonts;
                var f = new PdfDictionary(doc);
                f.Elements["/Type"] = new PdfName("/XObject");
                f.Elements["/Subtype"] = new PdfName("/Form");
                f.Elements["/BBox"] = new PdfArray(doc, new PdfInteger(0), new PdfInteger(0), new PdfInteger(612), new PdfInteger(792));
                f.Elements["/Resources"] = res;
                f.CreateStream(Encoding.ASCII.GetBytes($"BT /F1 12 Tf 150 600 Td ({text}) Tj ET"));
                doc.Internals.AddObject(f);
                return f;
            }
            var xo = new PdfDictionary(doc);
            xo.Elements["/Fm1"] = Form("Secret alpha").Reference;
            xo.Elements["/Fm2"] = Form("Public beta").Reference;
            var shared = new PdfDictionary(doc);
            shared.Elements["/XObject"] = xo;
            doc.Internals.AddObject(shared);
            foreach (var name in new[] { "/Fm1", "/Fm2" })
            {
                var page = doc.AddPage();
                page.Elements["/Resources"] = shared.Reference;
                var c = new PdfDictionary(doc);
                c.CreateStream(Encoding.ASCII.GetBytes($"{name} Do"));
                doc.Internals.AddObject(c);
                page.Elements["/Contents"] = c.Reference;
            }
            doc.Save(path);

            using var job = RedactionJob.Prepare(path, Path.Combine(_dir, "work.pdf"));
            var found = job.Find(DetailKind.Words, new[] { "alpha" });
            Assert.Equal(0, Assert.Single(found).Page);
            string dst = Path.Combine(_dir, "out.pdf");
            var r = job.Apply(dst, found, Blank, new RedactOptions { Dpi = 72 }, null, found);
            Assert.True(r.Checked);
            Assert.DoesNotContain("alpha", AllStreams(dst));
            Assert.Equal("Public beta", PageText(dst, 1));
        }

        [Fact]
        public void TextCroppedOutOfView_IsRemovedToo()
        {
            // The address sits above the visible area, so it has no box, but it's still in the file.
            string src = MakePdf("crop.pdf", new[] { "Mail jo@example.com" },
                crop: new PdfRectangle(new PdfSharpCore.Drawing.XPoint(0, 0), new PdfSharpCore.Drawing.XPoint(612, 400)));
            using var job = RedactionJob.Prepare(src, Path.Combine(_dir, "work.pdf"));
            var m = Assert.Single(job.Find(DetailKind.Email, null));
            Assert.Empty(m.Boxes);
            string dst = Path.Combine(_dir, "out.pdf");
            var r = job.Apply(dst, new[] { m }, Blank, new RedactOptions { Dpi = 72 });
            Assert.Equal(1, r.Pages);
            Assert.True(r.Checked);
            Assert.DoesNotContain("jo@example.com", AllStreams(dst));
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

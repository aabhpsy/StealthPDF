using System.IO;
using System.Text;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services;
using Xunit;

namespace StealthPDF.Tests
{
    public class HiddenInfoTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-tests-" + Guid.NewGuid().ToString("N"));

        public HiddenInfoTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static PdfDictionary NameTree(PdfDocument doc, string key, PdfItem value)
        {
            var arr = new PdfArray(doc);
            arr.Elements.Add(new PdfString(key));
            arr.Elements.Add(value);
            var tree = new PdfDictionary(doc);
            tree.Elements["/Names"] = arr;
            return tree;
        }

        // A one-page PDF with every kind of hidden info, and one sticky-note comment.
        private string MakeLeakyPdf()
        {
            string path = Path.Combine(_dir, "leaky.pdf");
            var doc = new PdfDocument();
            var page = doc.AddPage();
            doc.Info.Author = "Jane Example";
            doc.Info.Title = "Salary review";
            doc.Info.Keywords = "confidential";
            var catalog = doc.Internals.Catalog;

            var meta = new PdfDictionary(doc);
            meta.Elements["/Type"] = new PdfName("/Metadata");
            meta.Elements["/Subtype"] = new PdfName("/XML");
            meta.CreateStream(Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">Jane Example</x:xmpmeta>"));
            doc.Internals.AddObject(meta);
            catalog.Elements["/Metadata"] = meta.Reference;

            var js = new PdfDictionary(doc);
            js.Elements["/S"] = new PdfName("/JavaScript");
            js.Elements["/JS"] = new PdfString("app.alert('hi');");
            doc.Internals.AddObject(js);
            catalog.Elements["/OpenAction"] = js.Reference;

            var file = new PdfDictionary(doc);
            file.Elements["/Type"] = new PdfName("/Filespec");
            file.Elements["/F"] = new PdfString("payroll.xlsx");
            doc.Internals.AddObject(file);

            var names = new PdfDictionary(doc);
            names.Elements["/JavaScript"] = NameTree(doc, "hello", js.Reference);
            names.Elements["/EmbeddedFiles"] = NameTree(doc, "payroll.xlsx", file.Reference);
            catalog.Elements["/Names"] = names;

            page.Elements["/PieceInfo"] = new PdfDictionary(doc);

            var note = new PdfDictionary(doc);
            note.Elements["/Type"] = new PdfName("/Annot");
            note.Elements["/Subtype"] = new PdfName("/Text");
            note.Elements["/Rect"] = new PdfArray(doc, new PdfReal(10), new PdfReal(10), new PdfReal(30), new PdfReal(30));
            note.Elements["/Contents"] = new PdfString("Ask Jane");
            note.Elements["/T"] = new PdfString("Jane Example");   // the comment's author
            doc.Internals.AddObject(note);
            var annots = new PdfArray(doc);
            annots.Elements.Add(note.Reference);
            page.Elements["/Annots"] = annots;

            doc.Save(path);
            return path;
        }

        [Fact]
        public void Inspect_FindsEveryKind()
        {
            var r = HiddenInfoCleaner.Inspect(MakeLeakyPdf());
            Assert.True(r.Details >= 5, $"details {r.Details}");      // author, title, keywords, XMP, comment author
            Assert.Equal(1, r.Attachments);
            Assert.True(r.Scripts >= 2, $"scripts {r.Scripts}");      // the named script and the open action
            Assert.Equal(1, r.EditorData);
            Assert.Equal(1, r.Comments);
        }

        [Fact]
        public void Clean_TakesOutDefaults_AndKeepsComments()
        {
            string src = MakeLeakyPdf();
            string dst = Path.Combine(_dir, "clean.pdf");
            var r = HiddenInfoCleaner.Clean(src, dst, new HiddenInfoOptions());
            Assert.True(r.Total > 0);

            using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            Assert.Equal(1, doc.PageCount);
            Assert.True(string.IsNullOrEmpty(doc.Info.Author));
            Assert.True(string.IsNullOrEmpty(doc.Info.Title));
            Assert.True(string.IsNullOrEmpty(doc.Info.Keywords));
            var catalog = doc.Internals.Catalog;
            Assert.False(catalog.Elements.ContainsKey("/Metadata"));
            Assert.False(catalog.Elements.ContainsKey("/OpenAction"));
            var names = catalog.Elements.GetDictionary("/Names");
            Assert.True(names == null || (!names.Elements.ContainsKey("/JavaScript") && !names.Elements.ContainsKey("/EmbeddedFiles")));
            Assert.False(doc.Pages[0].Elements.ContainsKey("/PieceInfo"));
            Assert.Equal(1, doc.Pages[0].Elements.GetArray("/Annots")!.Elements.Count);   // the comment stays

            // A fresh file ID, so the copy can't be matched to the original.
            using (var orig = PdfReader.Open(src, PdfDocumentOpenMode.Import))
                Assert.NotEqual(orig.Internals.FirstDocumentID, doc.Internals.FirstDocumentID);

            // Nothing of the hidden text survives anywhere in the file.
            string raw = Encoding.ASCII.GetString(File.ReadAllBytes(dst));
            Assert.DoesNotContain("Jane Example", raw);
            Assert.DoesNotContain("payroll.xlsx", raw);
            Assert.DoesNotContain("app.alert", raw);
        }

        [Fact]
        public void Clean_TakesOutComments_WhenAsked()
        {
            string dst = Path.Combine(_dir, "nocomments.pdf");
            HiddenInfoCleaner.Clean(MakeLeakyPdf(), dst, new HiddenInfoOptions { Comments = true });
            using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            var annots = doc.Pages[0].Elements.GetArray("/Annots");
            Assert.True(annots == null || annots.Elements.Count == 0);
            Assert.DoesNotContain("Ask Jane", Encoding.ASCII.GetString(File.ReadAllBytes(dst)));
        }

        [Fact]
        public void Clean_LeavesTheSourceAlone()
        {
            string src = MakeLeakyPdf();
            byte[] before = File.ReadAllBytes(src);
            HiddenInfoCleaner.Clean(src, Path.Combine(_dir, "copy.pdf"), new HiddenInfoOptions());
            Assert.Equal(before, File.ReadAllBytes(src));
            Assert.Throws<ArgumentException>(() => HiddenInfoCleaner.Clean(src, src, new HiddenInfoOptions()));
        }
    }
}

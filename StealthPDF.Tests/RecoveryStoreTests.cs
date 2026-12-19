using System.Collections.Generic;
using System.IO;
using System.Windows;
using StealthPDF.Services;
using Xunit;

namespace StealthPDF.Tests
{
    public class RecoveryStoreTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-tests-" + Guid.NewGuid().ToString("N"));

        public RecoveryStoreTests()
        {
            Directory.CreateDirectory(_dir);
            RecoveryStore.DirOverride = Path.Combine(_dir, "Recovery");
        }

        public void Dispose()
        {
            RecoveryStore.DirOverride = null;
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string Pdf()
        {
            string p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pdf");
            File.WriteAllText(p, "%PDF-1.4 stand-in");
            return p;
        }

        private static Dictionary<int, List<PageAnnotation>> Markup() => new()
        {
            [0] = new List<PageAnnotation>
            {
                new TextAnnotation { PageIndex = 0, Position = new Point(10, 20), Content = "Hello नमस्ते", Bold = true, ColorR = 200 },
                new HighlightAnnotation { PageIndex = 0, Bounds = new Rect(1, 2, 30, 4) },
            },
            [2] = new List<PageAnnotation>
            {
                new InkAnnotation { PageIndex = 2, Points = new List<Point> { new(1, 1), new(5, 7) }, StrokeWidth = 3 },
                new SignatureAnnotation { PageIndex = 2, Position = new Point(50, 60), Strokes = new List<List<Point>> { new() { new(0, 0), new(9, 9) } } },
            },
        };

        [Fact]
        public void LeftBehindWork_ComesBackWithItsMarkup()
        {
            var m = new RecoveryManifest { Id = "abc123", OriginalFile = @"C:\Docs\lease.pdf", DisplayName = "lease.pdf", Page = 2, ProcessId = 0 };
            m.FormText[4] = "Kathmandu";
            RecoveryStore.Write(m, Pdf(), Markup());

            var e = Assert.Single(RecoveryStore.FindLeftBehind());
            Assert.Equal(@"C:\Docs\lease.pdf", e.Manifest.OriginalFile);
            Assert.Equal("Kathmandu", e.Manifest.FormText[4]);
            Assert.True(File.Exists(e.PdfPath));
            // Stored encrypted: the raw file is not the PDF.
            Assert.DoesNotContain("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(e.PdfPath)));
            string back1 = Path.Combine(_dir, "back.pdf");
            RecoveryStore.ExtractPdf(e, back1);
            Assert.StartsWith("%PDF-1.4 stand-in", File.ReadAllText(back1));

            var back = RecoveryStore.ReadAnnotations(e);
            var text = Assert.IsType<TextAnnotation>(back[0][0]);
            Assert.Equal("Hello नमस्ते", text.Content);
            Assert.Equal(new Point(10, 20), text.Position);
            Assert.True(text.Bold);
            Assert.Equal(new Rect(1, 2, 30, 4), Assert.IsType<HighlightAnnotation>(back[0][1]).Bounds);
            Assert.Equal(2, Assert.IsType<InkAnnotation>(back[2][0]).Points.Count);
            Assert.Equal(new Point(9, 9), Assert.IsType<SignatureAnnotation>(back[2][1]).Strokes[0][1]);
        }

        [Fact]
        public void WorkFromThisRun_IsNotOffered()
        {
            var m = new RecoveryManifest { Id = "mine", ProcessId = System.Diagnostics.Process.GetCurrentProcess().Id };
            RecoveryStore.Write(m, Pdf(), new());
            Assert.Empty(RecoveryStore.FindLeftBehind());
        }

        [Fact]
        public void Delete_RemovesEverything()
        {
            RecoveryStore.Write(new RecoveryManifest { Id = "gone" }, Pdf(), Markup());
            RecoveryStore.Delete("gone");
            Assert.Empty(RecoveryStore.FindLeftBehind());
            Assert.Empty(Directory.GetFiles(RecoveryStore.Dir));
        }

        [Fact]
        public void UnknownAnnotationTypes_AreIgnored()
        {
            var back = RecoveryStore.DeserializeAnnotations("[{\"T\":\"Process\",\"V\":{\"PageIndex\":0}},{\"T\":\"TextAnnotation\",\"V\":{\"PageIndex\":1,\"Content\":\"ok\"}}]");
            Assert.Single(back);
            Assert.Equal("ok", Assert.IsType<TextAnnotation>(back[1][0]).Content);
        }

        [Fact]
        public void BadIds_AreRefused()
        {
            Assert.Throws<ArgumentException>(() => RecoveryStore.Write(new RecoveryManifest { Id = @"..\evil" }, Pdf(), new()));
        }
    }
}

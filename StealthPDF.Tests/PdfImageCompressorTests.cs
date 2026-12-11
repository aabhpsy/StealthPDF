using System.IO;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using StealthPDF.Services.Compression;
using Xunit;

namespace StealthPDF.Tests
{
    public class PdfImageCompressorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-tests-" + Guid.NewGuid().ToString("N"));

        public PdfImageCompressorTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        // A noisy photo-like image compresses badly, so a large one drawn small is a fair stand-in for
        // a phone scan. 2400 px across 2 inches is 1200 dpi.
        private static byte[] NoisyJpeg(int w, int h)
        {
            var px = new byte[w * h * 3];
            var rng = new Random(42);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 3;
                    px[i] = (byte)(x * 255 / w);
                    px[i + 1] = (byte)(y * 255 / h);
                    px[i + 2] = (byte)rng.Next(256);
                }
            return WpfJpegCodec.Instance.Encode(new RasterImage(w, h, 3, px), 95);
        }

        private string MakePdf(int rotate)
        {
            string path = Path.Combine(_dir, $"in-{rotate}.pdf");
            var doc = new PdfDocument();
            var page = doc.AddPage();
            page.Rotate = rotate;
            using (var gfx = XGraphics.FromPdfPage(page))
            using (var ms = new MemoryStream(NoisyJpeg(2400, 1800)))
            {
                var img = XImage.FromStream(ms);
                gfx.DrawImage(img, 72, 72, 144, 108);   // 2 x 1.5 inches
            }
            doc.Save(path);
            return path;
        }

        [Fact]
        public void Compress_ShrinksOversizedImage_AndKeepsPageRotation()
        {
            string src = MakePdf(90);
            string dst = Path.Combine(_dir, "out.pdf");

            var result = new PdfImageCompressor(WpfJpegCodec.Instance)
                .Compress(src, dst, new CompressOptions { TargetDpi = 150, JpegQuality = 70 }, CancellationToken.None, null);

            Assert.Equal(1, result.ImagesFound);
            Assert.Equal(1, result.ImagesReplaced);
            Assert.True(result.BytesAfter < result.BytesBefore / 4, $"{result.BytesBefore} -> {result.BytesAfter}");

            using var outDoc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
            Assert.Equal(1, outDoc.PageCount);
            Assert.Equal(90, outDoc.Pages[0].Rotate);
        }

        [Fact]
        public void Compress_LeavesImageAlone_WhenAlreadyBelowTarget()
        {
            string src = MakePdf(0);
            string dst = Path.Combine(_dir, "out-high.pdf");

            // 2400 px over 2 inches is 1200 dpi, so a 2400 dpi target needs nothing.
            var result = new PdfImageCompressor(WpfJpegCodec.Instance)
                .Compress(src, dst, new CompressOptions { TargetDpi = 2400 }, CancellationToken.None, null);

            Assert.Equal(0, result.ImagesReplaced);
            Assert.True(File.Exists(dst));
        }
    }
}

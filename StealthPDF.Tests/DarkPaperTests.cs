using System.Collections.Generic;
using System.IO;
using System.Windows;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using StealthPDF.Services.Compression;
using Xunit;

namespace StealthPDF.Tests
{
    public class DarkPaperTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-tests-" + Guid.NewGuid().ToString("N"));

        public DarkPaperTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static byte[] Pixel(byte r, byte g, byte b, byte a = 255) => new[] { b, g, r, a };

        private static (int r, int g, int b, int a) Run(byte[] px)
        {
            DarkPaper.Apply(px, 1, 1, null);
            return (px[2], px[1], px[0], px[3]);
        }

        [Fact]
        public void WhitePaper_BecomesDarkGrey()
        {
            var (r, g, b, a) = Run(Pixel(255, 255, 255));
            Assert.True(r < 40 && g < 40 && b < 40, $"{r},{g},{b}");
            Assert.Equal(255, a);
        }

        [Fact]
        public void TransparentPaper_IsTreatedAsWhite()
        {
            var (r, g, b, a) = Run(Pixel(0, 0, 0, 0));
            Assert.True(r < 40 && g < 40 && b < 40, $"{r},{g},{b}");
            Assert.Equal(255, a);
        }

        [Fact]
        public void BlackText_BecomesLight()
        {
            var (r, g, b, _) = Run(Pixel(0, 0, 0));
            Assert.True(r > 200 && g > 200 && b > 200, $"{r},{g},{b}");
        }

        [Fact]
        public void RedText_StaysRed()
        {
            var (r, g, b, _) = Run(Pixel(200, 0, 0));
            Assert.True(r > g + 80 && r > b + 80, $"{r},{g},{b}");
        }

        [Fact]
        public void PicturePixels_KeepTheirColours()
        {
            var px = new byte[2 * 1 * 4];
            Pixel(10, 120, 200).CopyTo(px, 0);   // inside the picture
            Pixel(255, 255, 255).CopyTo(px, 4);  // paper beside it
            DarkPaper.Apply(px, 2, 1, new List<Int32Rect> { new Int32Rect(0, 0, 1, 1) });
            Assert.Equal(new byte[] { 200, 120, 10, 255 }, new[] { px[0], px[1], px[2], px[3] });
            Assert.True(px[4] < 40 && px[5] < 40 && px[6] < 40);
        }

        private static byte[] Jpeg(int w, int h)
        {
            var px = new byte[w * h * 3];
            for (int i = 0; i < px.Length; i++) px[i] = (byte)(i * 7);
            return WpfJpegCodec.Instance.Encode(new RasterImage(w, h, 3, px), 90);
        }

        private string MakePdf(string name, double x, double y, double w, double h)
        {
            string path = Path.Combine(_dir, name);
            var doc = new PdfDocument();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(600);
            page.Height = XUnit.FromPoint(800);
            using (var gfx = XGraphics.FromPdfPage(page))
            using (var ms = new MemoryStream(Jpeg(200, 200)))
            {
                gfx.DrawRectangle(XBrushes.Black, 50, 40, 120, 12);   // stands in for a line of text
                gfx.DrawImage(XImage.FromStream(ms), x, y, w, h);

            }
            doc.Save(path);
            return path;
        }

        [Fact]
        public void PictureRects_FindsAPhotoInPagePixels()
        {
            // A 300 x 200 pt photo at (150, 100) from the top-left of a 600 x 800 pt page.
            string pdf = MakePdf("photo.pdf", 150, 100, 300, 200);
            var rects = DarkPaper.PictureRects(pdf, 0, 600, 800);
            Assert.NotNull(rects);
            var r = Assert.Single(rects!);
            Assert.InRange(r.X, 148, 152);
            Assert.InRange(r.Y, 98, 102);
            Assert.InRange(r.Width, 298, 304);
            Assert.InRange(r.Height, 198, 204);
        }

        [Fact]
        public void PictureRects_MeasuresFromTheCropBox()
        {
            // The page shows only the crop box (100,100)-(500,700) of its 600 x 800 media box, so the
            // render is 400 x 600 and the photo sits 50 px in from the left and 100 px down.
            string path = Path.Combine(_dir, "cropped.pdf");
            var doc = new PdfDocument();
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(600);
            page.Height = XUnit.FromPoint(800);
            using (var gfx = XGraphics.FromPdfPage(page))
            using (var ms = new MemoryStream(Jpeg(200, 200)))
                gfx.DrawImage(XImage.FromStream(ms), 150, 200, 200, 100);
            page.CropBox = new PdfRectangle(new XPoint(100, 100), new XPoint(500, 700));
            doc.Save(path);

            var rects = DarkPaper.PictureRects(path, 0, 400, 600);
            Assert.NotNull(rects);
            var r = Assert.Single(rects!);
            Assert.InRange(r.X, 48, 52);
            Assert.InRange(r.Y, 98, 102);
            Assert.InRange(r.Width, 198, 204);
            Assert.InRange(r.Height, 98, 104);
        }

        [Fact]
        public void PictureRects_TreatsAFullPageScanAsText()

        {
            string pdf = MakePdf("scan.pdf", 0, 0, 600, 800);
            Assert.Null(DarkPaper.PictureRects(pdf, 0, 600, 800));
        }

        [Fact]
        public void PictureRects_UnreadableFile_GoesDarkAsAWhole()
        {
            string bad = Path.Combine(_dir, "bad.pdf");
            File.WriteAllText(bad, "not a pdf");
            Assert.Null(DarkPaper.PictureRects(bad, 0, 100, 100));
        }
    }
}

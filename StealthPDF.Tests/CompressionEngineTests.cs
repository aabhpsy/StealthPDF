using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using StealthPDF.Services.Compression;
using Xunit;

namespace StealthPDF.Tests
{
    // Builds small PDFs by hand so each test controls exactly how the images are stored.
    public class CompressionEngineTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "stealthpdf-engine-" + Guid.NewGuid().ToString("N"));
        public CompressionEngineTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private string P(string name) => Path.Combine(_dir, name);

        // Photo-like RGB pixels: gradients plus noise, so JPEG wins clearly over Flate.
        private static byte[] Pixels(int w, int h, int seed = 7)
        {
            var px = new byte[w * h * 3];
            var rng = new Random(seed);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 3;
                    px[i] = (byte)(x * 255 / w);
                    px[i + 1] = (byte)(y * 255 / h);
                    px[i + 2] = (byte)rng.Next(256);
                }
            return px;
        }

        private static byte[] Zlib(byte[] raw)
        {
            using var ms = new MemoryStream();
            ms.WriteByte(0x78); ms.WriteByte(0x9C);
            using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw, 0, raw.Length);
            // Adler-32 trailer
            uint a = 1, b = 0;
            foreach (var by in raw) { a = (a + by) % 65521; b = (b + a) % 65521; }
            uint ad = (b << 16) | a;
            ms.WriteByte((byte)(ad >> 24)); ms.WriteByte((byte)(ad >> 16)); ms.WriteByte((byte)(ad >> 8)); ms.WriteByte((byte)ad);
            return ms.ToArray();
        }

        // PNG "Up" predictor on every row, as many scanners write it.
        private static byte[] PngUpRows(byte[] px, int w, int h, int bpp)
        {
            int row = w * bpp;
            var outp = new byte[(row + 1) * h];
            for (int y = 0; y < h; y++)
            {
                outp[y * (row + 1)] = 2;
                for (int x = 0; x < row; x++)
                {
                    byte up = y == 0 ? (byte)0 : px[(y - 1) * row + x];
                    outp[y * (row + 1) + 1 + x] = (byte)(px[y * row + x] - up);
                }
            }
            return outp;
        }

        private static PdfReference AddImage(PdfDocument doc, int w, int h, byte[] data, string? filter, PdfDictionary? parms, PdfItem colorSpace)
        {
            var img = new PdfDictionary(doc);
            img.Elements["/Type"] = new PdfName("/XObject");
            img.Elements["/Subtype"] = new PdfName("/Image");
            img.Elements["/Width"] = new PdfInteger(w);
            img.Elements["/Height"] = new PdfInteger(h);
            img.Elements["/BitsPerComponent"] = new PdfInteger(8);
            img.Elements["/ColorSpace"] = colorSpace;
            if (filter != null) img.Elements["/Filter"] = new PdfName(filter);
            if (parms != null) img.Elements["/DecodeParms"] = parms;
            img.CreateStream(data);
            doc.Internals.AddObject(img);
            return img.Reference!;
        }

        // Draws the image at 2 x 1.5 inches on a fresh page.
        private static void AddPageWithImage(PdfDocument doc, PdfReference image, string content = "q 144 0 0 108 72 72 cm /Im0 Do Q")
        {
            var page = doc.AddPage();
            var xobjects = new PdfDictionary(doc);
            xobjects.Elements["/Im0"] = image;
            var resources = new PdfDictionary(doc);
            resources.Elements["/XObject"] = xobjects;
            page.Elements["/Resources"] = resources;
            var c = new PdfDictionary(doc);
            c.CreateStream(Encoding.ASCII.GetBytes(content));
            doc.Internals.AddObject(c);
            page.Elements["/Contents"] = c.Reference;
        }

        private static PdfImageCompressor Engine() => new PdfImageCompressor(WpfJpegCodec.Instance);

        private string Save(PdfDocument doc, string name)
        {
            string path = P(name);
            doc.Save(path);
            return path;
        }

        [Fact]
        public void PredictorImage_IsDecodedAndReplaced()
        {
            const int w = 1200, h = 900;   // 600 dpi at 2 inches
            var doc = new PdfDocument();
            var parms = new PdfDictionary(doc);
            parms.Elements["/Predictor"] = new PdfInteger(12);
            parms.Elements["/Colors"] = new PdfInteger(3);
            parms.Elements["/Columns"] = new PdfInteger(w);
            var img = AddImage(doc, w, h, Zlib(PngUpRows(Pixels(w, h), w, h, 3)), "/FlateDecode", parms, new PdfName("/DeviceRGB"));
            AddPageWithImage(doc, img);
            string src = Save(doc, "pred.pdf");

            var r = Engine().Compress(src, P("pred-out.pdf"), new CompressOptions { TargetDpi = 150, JpegQuality = 70 }, CancellationToken.None, null);

            Assert.Equal(1, r.ImagesReplaced);
            Assert.True(r.BytesAfter < r.BytesBefore / 4, $"{r.BytesBefore} -> {r.BytesAfter}");
            using var outDoc = PdfReader.Open(P("pred-out.pdf"), PdfDocumentOpenMode.Import);
            Assert.Equal(1, outDoc.PageCount);
        }

        [Fact]
        public void IndexedImage_WithIndirectPalette_IsHandled()
        {
            const int w = 1200, h = 900;
            var doc = new PdfDocument();
            var palette = new byte[256 * 3];
            for (int i = 0; i < 256; i++) { palette[i * 3] = (byte)i; palette[i * 3 + 1] = (byte)(255 - i); palette[i * 3 + 2] = (byte)(i / 2); }
            var lookup = new PdfDictionary(doc);
            lookup.CreateStream(palette);
            doc.Internals.AddObject(lookup);
            var cs = new PdfArray(doc, new PdfName("/Indexed"), new PdfName("/DeviceRGB"), new PdfInteger(255), lookup.Reference!);
            doc.Internals.AddObject(cs);
            var idx = new byte[w * h];
            var rng = new Random(3);
            for (int i = 0; i < idx.Length; i++) idx[i] = (byte)(((i % w) * 255 / w + rng.Next(40)) & 0xFF);
            var img = AddImage(doc, w, h, Zlib(idx), "/FlateDecode", null, cs.Reference!);
            AddPageWithImage(doc, img);
            string src = Save(doc, "idx.pdf");

            var r = Engine().CompressSmallest(src, P("idx-out.pdf"), CompressPresets.Ladder(false), CompressPresets.Balanced, ct: CancellationToken.None, progress: null);

            Assert.False(r.KeptOriginal);
            Assert.True(new FileInfo(P("idx-out.pdf")).Length < new FileInfo(src).Length);
            using var outDoc = PdfReader.Open(P("idx-out.pdf"), PdfDocumentOpenMode.Import);
            Assert.Equal(1, outDoc.PageCount);
        }

        [Fact]
        public void IdenticalImages_AreStoredOnce()
        {
            const int w = 300, h = 225;   // 150 dpi already, so only the dedupe can help
            var doc = new PdfDocument();
            var px = Zlib(Pixels(w, h));
            for (int i = 0; i < 4; i++)
            {
                // Each copy has its own (identical) colour space object, which is what defeated the first version.
                var cs = new PdfArray(doc, new PdfName("/ICCBased"));
                var icc = new PdfDictionary(doc);
                icc.Elements["/N"] = new PdfInteger(3);
                icc.Elements["/Alternate"] = new PdfName("/DeviceRGB");
                icc.CreateStream(Enumerable.Repeat((byte)1, 600).ToArray());
                doc.Internals.AddObject(icc);
                cs.Elements.Add(icc.Reference!);
                doc.Internals.AddObject(cs);
                AddPageWithImage(doc, AddImage(doc, w, h, px, "/FlateDecode", null, cs.Reference!));
            }
            string src = Save(doc, "dupes.pdf");

            var r = Engine().Compress(src, P("dupes-out.pdf"), new CompressOptions { TargetDpi = 150, JpegQuality = 70 }, CancellationToken.None, null);

            Assert.True(r.DuplicatesMerged >= 3, $"merged {r.DuplicatesMerged}");
            Assert.True(r.BytesAfter < r.BytesBefore / 2, $"{r.BytesBefore} -> {r.BytesAfter}");
            using var outDoc = PdfReader.Open(P("dupes-out.pdf"), PdfDocumentOpenMode.Import);
            Assert.Equal(4, outDoc.PageCount);
        }

        [Fact]
        public void UncompressedContent_IsDeflated_WithoutTouchingTheText()
        {
            var doc = new PdfDocument();
            var page = doc.AddPage();
            var sb = new StringBuilder();
            for (int i = 0; i < 400; i++) sb.Append($"BT /F1 10 Tf 72 {700 - i % 60 * 10} Td (Line {i} of a long plain page) Tj ET\n");
            var font = new PdfDictionary(doc);
            font.Elements["/Type"] = new PdfName("/Font");
            font.Elements["/Subtype"] = new PdfName("/Type1");
            font.Elements["/BaseFont"] = new PdfName("/Helvetica");
            doc.Internals.AddObject(font);
            var fonts = new PdfDictionary(doc); fonts.Elements["/F1"] = font.Reference;
            var res = new PdfDictionary(doc); res.Elements["/Font"] = fonts;
            page.Elements["/Resources"] = res;
            var c = new PdfDictionary(doc);
            c.CreateStream(Encoding.ASCII.GetBytes(sb.ToString()));
            doc.Internals.AddObject(c);
            page.Elements["/Contents"] = c.Reference;
            string src = Save(doc, "plain.pdf");

            var r = Engine().CompressSmallest(src, P("plain-out.pdf"), CompressPresets.Ladder(false), CompressPresets.Light, ct: CancellationToken.None, progress: null);

            Assert.False(r.KeptOriginal);
            Assert.True(new FileInfo(P("plain-out.pdf")).Length < new FileInfo(src).Length / 3);
            var text = string.Concat(UglyToad.PdfPig.PdfDocument.Open(P("plain-out.pdf")).GetPage(1).Letters.Select(l => l.Value));
            Assert.Contains("Line 399 of a long plain page", text);
        }

        [Fact]
        public void EveryLevel_IsSmallerThanTheInput_OrKeepsTheOriginal()
        {
            const int w = 900, h = 675;   // 450 dpi
            var doc = new PdfDocument();
            AddPageWithImage(doc, AddImage(doc, w, h, Zlib(Pixels(w, h)), "/FlateDecode", null, new PdfName("/DeviceRGB")));
            string src = Save(doc, "ladder.pdf");
            long before = new FileInfo(src).Length;

            foreach (bool gray in new[] { false, true })
                for (int level = 0; level < 4; level++)
                {
                    string dst = P($"ladder-{gray}-{level}.pdf");
                    var r = Engine().CompressSmallest(src, dst, CompressPresets.Ladder(gray), level, ct: CancellationToken.None, progress: null);
                    Assert.False(r.KeptOriginal);
                    Assert.True(new FileInfo(dst).Length < before, $"gray={gray} level={level}");
                    Assert.True(r.LevelUsed >= level);
                }
        }

        [Fact]
        public void AlreadySmallFile_IsReported_AndNothingIsWritten()
        {
            var doc = new PdfDocument();
            doc.AddPage();
            string src = Save(doc, "tiny.pdf");
            // A second pass over our own output can't find anything left to remove.
            Engine().CompressSmallest(src, P("tiny-1.pdf"), CompressPresets.Ladder(false), CompressPresets.Balanced, ct: CancellationToken.None, progress: null);
            string once = File.Exists(P("tiny-1.pdf")) ? P("tiny-1.pdf") : src;

            var analysis = Engine().Analyze(once, new CompressOptions { TargetDpi = 150 });
            Assert.True(analysis.LooksCompressedAt(150, false));

            string dst = P("tiny-2.pdf");
            var r = Engine().CompressSmallest(once, dst, CompressPresets.Ladder(false), CompressPresets.Balanced, ct: CancellationToken.None, progress: null, copyWhenNotSmaller: false);
            Assert.True(r.KeptOriginal);
            Assert.Equal(-1, r.LevelUsed);
            Assert.False(File.Exists(dst));
        }

        [Fact]
        public void Analyze_CountsImagesAboveTheTarget()
        {
            const int w = 900, h = 675;   // 450 dpi
            var doc = new PdfDocument();
            AddPageWithImage(doc, AddImage(doc, w, h, Zlib(Pixels(w, h)), "/FlateDecode", null, new PdfName("/DeviceRGB")));
            string src = Save(doc, "an.pdf");

            var a = Engine().Analyze(src, new CompressOptions { TargetDpi = 150 });

            Assert.Equal(1, a.Images);
            Assert.Equal(1, a.ImagesAbove(150));
            Assert.Equal(0, a.ImagesAbove(600));
            Assert.False(a.LooksCompressedAt(150, false));
            Assert.Equal(1, a.ColourImages);
        }

        [Fact]
        public void Analyze_SaysWhereTheSizeGoes()
        {
            const int w = 900, h = 675;
            var doc = new PdfDocument();
            AddPageWithImage(doc, AddImage(doc, w, h, Zlib(Pixels(w, h)), "/FlateDecode", null, new PdfName("/DeviceRGB")));
            string src = Save(doc, "sizes.pdf");

            var a = Engine().Analyze(src, new CompressOptions { TargetDpi = 150 });

            Assert.NotNull(a.Sizes);
            var s = a.Sizes!;
            Assert.Equal(new FileInfo(src).Length, s.Total);   // the parts add up to the file
            Assert.True(s.Images > s.Total / 2, $"images {s.Images} of {s.Total}");
            Assert.True(s.PageContent > 0);
            Assert.Equal(0, s.Fonts);
            Assert.Equal(0, s.Attachments);
        }
    }
}

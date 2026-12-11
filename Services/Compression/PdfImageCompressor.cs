using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace StealthPDF.Services.Compression
{
    /// <summary>Settings for one compression run.</summary>
    internal sealed class CompressOptions
    {
        /// <summary>Images painted above this resolution are downsampled to it. Never upsampled.</summary>
        public int TargetDpi { get; set; } = 150;

        /// <summary>JPEG quality, 1-100, for every image that is re-encoded.</summary>
        public int JpegQuality { get; set; } = 70;

        /// <summary>Also turn colour images grey (they shrink by roughly two thirds).</summary>
        public bool Grayscale { get; set; }
    }

    /// <summary>What a run did, for the status bar and the tests.</summary>
    internal sealed class CompressResult
    {
        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
        public int ImagesFound { get; set; }
        public int ImagesReplaced { get; set; }
        public int ImagesSkipped { get; set; }
    }

    /// <summary>
    /// Image-level PDF compression in plain C#. It replaces the old bundled Python + PyMuPDF helper
    /// (about 55 MB, and AGPL-licensed through MuPDF) with the same approach:
    ///
    /// * only raster images change. Text, vector art, content streams and page rotation are never
    ///   touched, so orientation and selectable text survive exactly;
    /// * each image is judged at the highest resolution it is actually painted at (see
    ///   <see cref="ImagePlacementScanner"/>) and only shrunk if that is above the target;
    /// * an image is only replaced when the new JPEG is smaller than the stream it replaces, so a
    ///   file never grows because of us;
    /// * images we can't safely round-trip (1-bit scans, JBIG2, CCITT, JPEG 2000, CMYK, colour-key
    ///   masks, custom /Decode arrays, 16-bit samples) are left exactly as they are.
    /// </summary>
    internal sealed class PdfImageCompressor
    {
        private readonly IJpegCodec _codec;

        public PdfImageCompressor(IJpegCodec codec) => _codec = codec;

        /// <summary>
        /// Compresses <paramref name="sourcePath"/> into <paramref name="destPath"/>. Progress is
        /// reported as (page, pageCount) from the calling thread. Throws
        /// <see cref="OperationCanceledException"/> on cancellation; the destination is then not written.
        /// </summary>
        public CompressResult Compress(string sourcePath, string destPath, CompressOptions options,
            CancellationToken ct = default, Action<int, int>? progress = null)
        {
            int quality = Math.Max(1, Math.Min(100, options.JpegQuality));
            int targetDpi = Math.Max(36, options.TargetDpi);
            var result = new CompressResult { BytesBefore = new FileInfo(sourcePath).Length };

            PdfDocument doc = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Modify);
            int pageCount = doc.PageCount;

            // Pass 1: where is every image painted, and at what resolution? No decoding here.
            var uses = new Dictionary<PdfDictionary, ImageUse>(ImagePlacementScanner.IdentityComparer.Instance);
            for (int i = 0; i < pageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                ImagePlacementScanner.ScanPage(doc.Pages[i], uses, i);
                progress?.Invoke(i + 1, pageCount);
            }
            result.ImagesFound = uses.Count;

            // Pass 2: re-encode the images that need it, in page order so progress moves forward.
            foreach (var pair in uses.OrderBy(p => p.Value.FirstPage))
            {
                ct.ThrowIfCancellationRequested();
                bool replaced = false;
                try { replaced = TryRecompress(pair.Key, pair.Value.MaxDpi, targetDpi, quality, options.Grayscale); }
                catch { /* a problem image is left untouched rather than failing the whole run */ }
                if (replaced) result.ImagesReplaced++; else result.ImagesSkipped++;
                progress?.Invoke(pair.Value.FirstPage + 1, pageCount);
            }

            ct.ThrowIfCancellationRequested();
            doc.Options.CompressContentStreams = true;
            doc.Options.NoCompression = false;
            doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;

            // Write to a temp file next to the destination and move it into place, so a failure
            // or cancellation never leaves a half-written PDF behind.
            string dir = Path.GetDirectoryName(Path.GetFullPath(destPath)) ?? ".";
            string temp = Path.Combine(dir, "." + Path.GetFileName(destPath) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            try
            {
                doc.Save(temp);
                doc.Close();
                // Never hand back a bigger file. If nothing shrank enough to pay for the rewrite,
                // the output is a plain copy of the input.
                bool keepOriginal = new FileInfo(temp).Length >= result.BytesBefore;
                bool sameFile = string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase);
                if (keepOriginal)
                {
                    if (!sameFile) File.Copy(sourcePath, destPath, overwrite: true);
                    result.ImagesSkipped += result.ImagesReplaced;
                    result.ImagesReplaced = 0;
                }
                else
                {
                    // Replace keeps the old destination until the new file is in place, so a failed
                    // move can never leave the user with neither file.
                    if (File.Exists(destPath)) File.Replace(temp, destPath, null);
                    else File.Move(temp, destPath);
                }
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            result.BytesAfter = new FileInfo(destPath).Length;
            return result;
        }

        /// <summary>Re-encodes one image if that helps. Returns true if it was replaced.</summary>
        private bool TryRecompress(PdfDictionary image, double paintedDpi, int targetDpi, int quality, bool grayscale)
        {
            var info = ImageFormat.Read(image);
            if (info == null) return false;   // a kind of image we deliberately don't touch

            bool shrink = paintedDpi > targetDpi * 1.02;   // 2 % slack: don't re-encode for a rounding error
            bool toGray = grayscale && info.Channels == 3;
            if (!shrink && !toGray) return false;

            int newW = info.Width, newH = info.Height;
            if (shrink)
            {
                double scale = targetDpi / paintedDpi;
                newW = Math.Max(1, (int)Math.Round(info.Width * scale));
                newH = Math.Max(1, (int)Math.Round(info.Height * scale));
                if (newW >= info.Width && newH >= info.Height && !toGray) return false;
            }

            RasterImage? pixels = info.Decode(image, _codec);
            if (pixels == null || pixels.Width != info.Width || pixels.Height != info.Height) return false;

            if (toGray) pixels = RasterOps.ToGray(pixels);
            if (shrink) pixels = RasterOps.Downsample(pixels, newW, newH);

            byte[] jpeg = _codec.Encode(pixels, quality);
            byte[] old = image.Stream.Value;
            if (jpeg.Length >= old.Length) return false;   // never grow an image

            image.Stream.Value = jpeg;
            image.Elements.SetInteger("/Length", jpeg.Length);
            image.Elements.SetName("/Filter", "/DCTDecode");
            image.Elements.Remove("/DecodeParms");
            image.Elements.Remove("/Decode");
            image.Elements.SetInteger("/Width", pixels.Width);
            image.Elements.SetInteger("/Height", pixels.Height);
            image.Elements.SetInteger("/BitsPerComponent", 8);
            if (pixels.Channels == 1 || info.ReplaceColorSpace)
                image.Elements.SetName("/ColorSpace", pixels.Channels == 1 ? "/DeviceGray" : "/DeviceRGB");
            return true;
        }
    }

    /// <summary>
    /// Reads an image XObject's format and decides whether we can round-trip it. Anything not
    /// listed as supported here is reported as null and left alone.
    /// </summary>
    internal sealed class ImageFormat
    {
        private ImageFormat() { }

        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>Colour channels of the decoded pixels: 1 or 3.</summary>
        public int Channels { get; private set; }
        public bool IsJpeg { get; private set; }
        /// <summary>The original colour space can't describe the new pixels (an /Indexed palette).</summary>
        public bool ReplaceColorSpace { get; private set; }
        private byte[]? Palette { get; set; }
        private int PaletteBaseChannels { get; set; }

        public static ImageFormat? Read(PdfDictionary image)
        {
            var e = image.Elements;
            if (e.GetBoolean("/ImageMask")) return null;                    // stencil mask: 1-bit by definition
            if (e.GetInteger("/BitsPerComponent") != 8) return null;        // 1/2/4/16-bit samples
            if (e["/Mask"] is PdfArray) return null;                        // colour-key mask: lossy JPEG would break it
            if (!IsIdentityDecode(e.GetArray("/Decode"))) return null;

            int w = e.GetInteger("/Width"), h = e.GetInteger("/Height");
            if (w <= 0 || h <= 0) return null;

            string? filter = SingleFilter(image);
            if (filter == null) return null;                                // chained or unknown filters
            bool jpeg = filter == "/DCTDecode";
            if (!jpeg && filter != "/FlateDecode" && filter != "") return null;   // JBIG2, CCITT, JPX, LZW, RunLength...

            var fmt = new ImageFormat { Width = w, Height = h, IsJpeg = jpeg };
            PdfItem? cs = Resolve(e["/ColorSpace"]);
            int channels = ColorSpaceChannels(cs);
            if (channels == 1 || channels == 3)
            {
                fmt.Channels = channels;
                return fmt;
            }

            // /Indexed palettes (common in screenshots and charts) over a grey or RGB base, 8-bit
            // indices, Flate only: expanded to plain grey/RGB.
            if (!jpeg && cs is PdfArray arr && arr.Elements.Count == 4 && NameOf(arr.Elements[0]) == "/Indexed")
            {
                int baseCh = ColorSpaceChannels(Resolve(arr.Elements[1]));
                if (baseCh != 1 && baseCh != 3) return null;
                byte[]? lookup = Resolve(arr.Elements[3]) switch
                {
                    PdfString s => StringBytes(s),
                    PdfDictionary d when d.Stream != null => d.Stream.UnfilteredValue,
                    _ => null,
                };
                int hival = Resolve(arr.Elements[2]) is PdfInteger hi ? hi.Value : -1;
                if (lookup == null || hival < 0 || hival > 255 || lookup.Length < (hival + 1) * baseCh) return null;
                fmt.Channels = baseCh;
                fmt.Palette = lookup;
                fmt.PaletteBaseChannels = baseCh;
                fmt.ReplaceColorSpace = true;
                return fmt;
            }
            return null;   // CMYK, Lab, Separation, DeviceN, Pattern...
        }

        public RasterImage? Decode(PdfDictionary image, IJpegCodec codec)
        {
            if (IsJpeg)
            {
                RasterImage? img = codec.Decode(image.Stream.Value);
                return img != null && img.Channels == Channels ? img : null;
            }

            byte[]? raw = image.Stream.UnfilteredValue;
            if (raw == null) return null;
            if (Palette == null)
            {
                long need = (long)Width * Height * Channels;
                return raw.Length >= need ? new RasterImage(Width, Height, Channels, raw) : null;
            }

            long count = (long)Width * Height;
            if (raw.Length < count) return null;
            int ch = PaletteBaseChannels;
            int entries = Palette.Length / ch;
            var px = new byte[count * ch];
            for (long i = 0; i < count; i++)
            {
                int idx = raw[i];
                if (idx >= entries) idx = entries - 1;
                Buffer.BlockCopy(Palette, idx * ch, px, (int)(i * ch), ch);
            }
            return new RasterImage(Width, Height, ch, px);
        }

        /// <summary>The single filter name, "" for an unfiltered stream, null for a chain.</summary>
        private static string? SingleFilter(PdfDictionary image)
        {
            PdfItem? f = Resolve(image.Elements["/Filter"]);
            if (f == null) return "";
            if (f is PdfName n) return n.Value;
            if (f is PdfArray a)
            {
                if (a.Elements.Count == 0) return "";
                if (a.Elements.Count == 1) return NameOf(a.Elements[0]);
            }
            return null;
        }

        /// <summary>Channel count for colour spaces whose samples we can treat as plain grey/RGB.</summary>
        private static int ColorSpaceChannels(PdfItem? cs)
        {
            switch (cs)
            {
                case PdfName n:
                    return n.Value switch { "/DeviceGray" => 1, "/CalGray" => 1, "/DeviceRGB" => 3, "/CalRGB" => 3, _ => 0 };
                case PdfArray a when a.Elements.Count >= 1:
                    string kind = NameOf(a.Elements[0]) ?? "";
                    if (kind == "/CalGray") return 1;
                    if (kind == "/CalRGB") return 3;
                    if (kind == "/ICCBased" && a.Elements.Count >= 2 && Resolve(a.Elements[1]) is PdfDictionary icc)
                    {
                        int n = icc.Elements.GetInteger("/N");
                        return n == 1 || n == 3 ? n : 0;
                    }
                    return 0;
                default:
                    return 0;
            }
        }

        private static bool IsIdentityDecode(PdfArray? decode)
        {
            if (decode == null) return true;
            for (int i = 0; i < decode.Elements.Count; i++)
            {
                double v = Resolve(decode.Elements[i]) switch
                {
                    PdfInteger pi => pi.Value,
                    PdfReal pr => pr.Value,
                    _ => double.NaN,
                };
                if (Math.Abs(v - (i % 2 == 0 ? 0 : 1)) > 1e-6) return false;
            }
            return true;
        }

        /// <summary>
        /// The raw bytes of a binary string such as a palette. PDFsharp decodes a string that starts
        /// with FE FF as UTF-16, so those are re-encoded; anything that didn't survive that is null.
        /// </summary>
        private static byte[]? StringBytes(PdfString s)
        {
            string v = s.Value;
            if (s.Encoding == PdfStringEncoding.Unicode)
            {
                var body = System.Text.Encoding.BigEndianUnicode.GetBytes(v);
                var all = new byte[body.Length + 2];
                all[0] = 0xFE; all[1] = 0xFF;
                Buffer.BlockCopy(body, 0, all, 2, body.Length);
                return all;
            }
            var bytes = new byte[v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i] > 0xFF) return null;   // not a byte string after all
                bytes[i] = (byte)v[i];
            }
            return bytes;
        }

        private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

        private static string? NameOf(PdfItem? item) => Resolve(item) is PdfName n ? n.Value : null;
    }
}

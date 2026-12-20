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

        /// <summary>Drop page thumbnails and private editor data that no viewer draws.</summary>
        public bool DropExtras { get; set; } = true;

        public CompressOptions Clone() => (CompressOptions)MemberwiseClone();
    }

    /// <summary>The named levels the Compress dialog offers, weakest first.</summary>
    internal static class CompressPresets
    {
        public const int Light = 0, Balanced = 1, Strong = 2, Maximum = 3;

        /// <summary>Weakest to strongest. Escalation walks up this list.</summary>
        public static IReadOnlyList<CompressOptions> Ladder(bool grayscale) => new[]
        {
            new CompressOptions { TargetDpi = 200, JpegQuality = 80, Grayscale = grayscale },
            new CompressOptions { TargetDpi = 150, JpegQuality = 70, Grayscale = grayscale },
            new CompressOptions { TargetDpi = 110, JpegQuality = 55, Grayscale = grayscale },
            new CompressOptions { TargetDpi = 96,  JpegQuality = 40, Grayscale = grayscale },
        };
    }

    /// <summary>What a run did, for the status bar and the tests.</summary>
    internal sealed class CompressResult
    {
        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
        public int ImagesFound { get; set; }
        public int ImagesReplaced { get; set; }
        public int ImagesSkipped { get; set; }
        public int StreamsDeflated { get; set; }
        public int DuplicatesMerged { get; set; }
        public int ExtrasRemoved { get; set; }

        /// <summary>Nothing we tried made the file smaller, so the output is a copy of the input.</summary>
        public bool KeptOriginal { get; set; }

        /// <summary>For <see cref="PdfImageCompressor.CompressSmallest"/>: the ladder index whose result was kept, or -1.</summary>
        public int LevelUsed { get; set; } = -1;
    }

    /// <summary>What a file looks like before compressing, so the dialog can say "already compressed".</summary>
    internal sealed class CompressAnalysis
    {
        public long Bytes { get; set; }
        public int Pages { get; set; }
        public int Images { get; set; }
        /// <summary>Images we can re-encode that are painted above the target resolution.</summary>
        public int ImagesAboveTarget { get; set; }
        /// <summary>The painted resolution of every image we could re-encode, so other targets can be checked.</summary>
        public List<double> SupportedImageDpis { get; } = new List<double>();
        /// <summary>Colour images we could re-encode (they would shrink with grayscale on).</summary>
        public int ColourImages { get; set; }

        /// <summary>How many images would be downsampled at <paramref name="targetDpi"/>.</summary>
        public int ImagesAbove(int targetDpi) => SupportedImageDpis.Count(d => d > targetDpi * 1.02);

        /// <summary>Nothing obvious left to win at <paramref name="targetDpi"/>.</summary>
        public bool LooksCompressedAt(int targetDpi, bool grayscale) =>
            ImagesAbove(targetDpi) == 0 && (!grayscale || ColourImages == 0) && UncompressedStreams == 0 && DuplicateStreams == 0;
        /// <summary>Images we leave alone by design (1-bit scans, JBIG2, CMYK and so on).</summary>
        public int ImagesUnsupported { get; set; }
        public int UncompressedStreams { get; set; }
        public int DuplicateStreams { get; set; }

        /// <summary>True when there is nothing obvious left to win at the chosen level.</summary>
        public bool LooksCompressed => ImagesAboveTarget == 0 && UncompressedStreams == 0 && DuplicateStreams == 0;

        /// <summary>Where the file's bytes go (images, fonts, page content, attachments, other); null if it couldn't be measured.</summary>
        public SizeBreakdown? Sizes { get; set; }
    }

    /// <summary>
    /// PDF compression in plain C#. It replaces the old bundled Python + PyMuPDF helper (about 55 MB,
    /// and AGPL-licensed through MuPDF).
    ///
    /// * Raster images: each is judged at the highest resolution it is actually painted at (see
    ///   <see cref="ImagePlacementScanner"/>) and only shrunk if that is above the target. An image is
    ///   only replaced when the new JPEG is smaller than the stream it replaces. Images we can't safely
    ///   round-trip (1-bit scans, JBIG2, CCITT, JPEG 2000, CMYK, colour-key masks, custom /Decode
    ///   arrays, 16-bit samples) are left exactly as they are.
    /// * Lossless clean-up (<see cref="StructuralOptimizer"/>): streams stored uncompressed are
    ///   Flate-compressed, identical streams are stored once, and thumbnails are dropped.
    /// * Text, vector art, content streams and page rotation keep their meaning exactly.
    /// * The output is never bigger than the input: if a run doesn't shrink the file, the output is
    ///   a plain copy and <see cref="CompressResult.KeptOriginal"/> says so.
    /// </summary>
    internal sealed class PdfImageCompressor
    {
        private readonly IJpegCodec _codec;

        public PdfImageCompressor(IJpegCodec codec) => _codec = codec;

        /// <summary>Looks at a file without changing it.</summary>
        /// <summary>Images larger than this (100 megapixels) are left alone rather than decoded.</summary>
        internal const long MaxPixels = 100_000_000;

        public CompressAnalysis Analyze(string path, CompressOptions options, CancellationToken ct = default)
        {
            int targetDpi = Math.Max(36, options.TargetDpi);
            var a = new CompressAnalysis { Bytes = new FileInfo(path).Length };
            using PdfDocument doc = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            a.Pages = doc.PageCount;
            var uses = new Dictionary<PdfDictionary, ImageUse>(ImagePlacementScanner.IdentityComparer.Instance);
            for (int i = 0; i < doc.PageCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                ImagePlacementScanner.ScanPage(doc.Pages[i], uses, i);
            }
            a.Images = uses.Count;
            foreach (var pair in uses)
            {
                ImageFormat? fmt = null;
                try { fmt = ImageFormat.Read(pair.Key); } catch { }
                if (fmt == null) { a.ImagesUnsupported++; continue; }
                a.SupportedImageDpis.Add(pair.Value.MaxDpi);
                if (fmt.Channels == 3) a.ColourImages++;
                if (pair.Value.MaxDpi > targetDpi * 1.02 || (options.Grayscale && fmt.Channels == 3)) a.ImagesAboveTarget++;
            }
            (a.UncompressedStreams, a.DuplicateStreams) = StructuralOptimizer.Survey(doc);
            try { a.Sizes = SizeBreakdown.Measure(doc, a.Bytes); } catch { a.Sizes = null; }   // a nicety, never a failure
            return a;
        }

        /// <summary>
        /// Compresses <paramref name="sourcePath"/> into <paramref name="destPath"/> at one level.
        /// Progress is reported as (page, pageCount) from the calling thread. Throws
        /// <see cref="OperationCanceledException"/> on cancellation; the destination is then not written.
        /// </summary>
        public CompressResult Compress(string sourcePath, string destPath, CompressOptions options,
            CancellationToken ct = default, Action<int, int>? progress = null)
        {
            var result = CompressSmallest(sourcePath, destPath, new[] { options }, 0, 0, ct, progress);
            result.LevelUsed = result.KeptOriginal ? -1 : 0;
            return result;
        }

        /// <summary>
        /// Starts at <paramref name="ladder"/>[<paramref name="start"/>] and, while the result is not
        /// smaller than the input (by more than <paramref name="minGainPercent"/> %, default 0), tries
        /// the next stronger level, so the level the user picked is used whenever it helps at all. Keeps the first result that clears the bar, else the smallest result that is still
        /// smaller than the input, else a copy of the input.
        /// </summary>
        /// <param name="copyWhenNotSmaller">When nothing shrinks: true writes a copy of the input to
        /// <paramref name="destPath"/>; false leaves <paramref name="destPath"/> untouched.</param>
        public CompressResult CompressSmallest(string sourcePath, string destPath, IReadOnlyList<CompressOptions> ladder,
            int start, double minGainPercent = 0, CancellationToken ct = default, Action<int, int>? progress = null,
            bool copyWhenNotSmaller = true)
        {
            if (ladder.Count == 0) throw new ArgumentException("No compression levels.", nameof(ladder));
            start = Math.Max(0, Math.Min(ladder.Count - 1, start));
            long before = new FileInfo(sourcePath).Length;
            string dir = Path.GetDirectoryName(Path.GetFullPath(destPath)) ?? ".";

            string? bestTemp = null;
            CompressResult? best = null;
            try
            {
                for (int level = start; level < ladder.Count; level++)
                {
                    ct.ThrowIfCancellationRequested();
                    string temp = Path.Combine(dir, "." + Path.GetFileName(destPath) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
                    CompressResult r;
                    try { r = CompressToFile(sourcePath, temp, ladder[level], ct, progress); }
                    catch { TryDelete(temp); throw; }
                    r.BytesBefore = before;
                    r.LevelUsed = level;

                    if (r.BytesAfter < before && (best == null || r.BytesAfter < best.BytesAfter))
                    {
                        if (bestTemp != null) TryDelete(bestTemp);
                        best = r; bestTemp = temp;
                    }
                    else TryDelete(temp);

                    if (best != null && (before - best.BytesAfter) * 100.0 >= before * minGainPercent) break;
                }

                ct.ThrowIfCancellationRequested();
                bool sameFile = string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase);
                if (best == null || bestTemp == null)
                {
                    // Never hand back a bigger file. Nothing shrank, so the output is the input.
                    if (!sameFile && copyWhenNotSmaller) File.Copy(sourcePath, destPath, overwrite: true);
                    return new CompressResult { BytesBefore = before, BytesAfter = before, KeptOriginal = true };
                }

                // Replace keeps the old destination until the new file is in place, so a failed move
                // can never leave the user with neither file.
                if (!File.Exists(destPath)) File.Move(bestTemp, destPath);
                else
                {
                    try { File.Replace(bestTemp, destPath, null); }
                    catch (Exception ex) when (ex is IOException || ex is PlatformNotSupportedException || ex is UnauthorizedAccessException)
                    {
                        // Some network shares don't support Replace. Copy over instead; the temp file
                        // stays until the copy has finished, so the result is never half there.
                        File.Copy(bestTemp, destPath, overwrite: true);
                        TryDelete(bestTemp);
                    }
                }
                bestTemp = null;
                best.BytesAfter = new FileInfo(destPath).Length;
                return best;
            }
            finally
            {
                if (bestTemp != null) TryDelete(bestTemp);
            }
        }

        /// <summary>One level, written to <paramref name="outPath"/> whatever its size.</summary>
        private CompressResult CompressToFile(string sourcePath, string outPath, CompressOptions options,
            CancellationToken ct, Action<int, int>? progress)
        {
            int quality = Math.Max(1, Math.Min(100, options.JpegQuality));
            int targetDpi = Math.Max(36, options.TargetDpi);
            var result = new CompressResult();

            using PdfDocument doc = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Modify);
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

            // Pass 3: lossless clean-up. A failure here only costs the extra savings.
            ct.ThrowIfCancellationRequested();
            try
            {
                var s = StructuralOptimizer.Run(doc, options.DropExtras);
                result.StreamsDeflated = s.StreamsDeflated;
                result.DuplicatesMerged = s.DuplicatesMerged;
                result.ExtrasRemoved = s.ExtrasRemoved;
            }
            catch { }

            ct.ThrowIfCancellationRequested();
            doc.Options.CompressContentStreams = true;
            doc.Options.NoCompression = false;
            doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
            // PDFsharp otherwise adds a page-level transparency group to every page it saves, which
            // changes how some viewers blend the page. We draw nothing, so we don't want one.
            doc.Options.ColorMode = PdfColorMode.Undefined;
            doc.Save(outPath);
            result.BytesAfter = new FileInfo(outPath).Length;
            return result;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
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
            if ((long)w * h > PdfImageCompressor.MaxPixels) return null;                      // too big to decode safely; left as is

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

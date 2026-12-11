using System;
using System.Collections.Generic;
using System.Threading;
using StealthPDF.Services.Compression;

namespace StealthPDF.Services
{
    /// <summary>
    /// Entry point the Compress dialog calls. Compression runs in-process in managed code
    /// (<see cref="PdfImageCompressor"/>); it used to launch a bundled Python + PyMuPDF helper,
    /// which added about 55 MB to every install.
    /// </summary>
    internal static class PdfCompressHelper
    {
        /// <summary>Looks at a file without changing it. Call it off the UI thread.</summary>
        public static CompressAnalysis Analyze(string src, int targetDpi, CancellationToken ct = default) =>
            new PdfImageCompressor(WpfJpegCodec.Instance).Analyze(src, new CompressOptions { TargetDpi = targetDpi }, ct);

        /// <summary>
        /// Compresses at <paramref name="ladder"/>[<paramref name="start"/>] and moves to stronger levels
        /// until the file is clearly smaller. If nothing makes it smaller, <paramref name="dest"/> is not
        /// written and the result says <see cref="CompressResult.KeptOriginal"/>.
        /// </summary>
        public static CompressResult RunCompressSmallest(string src, string dest, IReadOnlyList<CompressOptions> ladder, int start,
            CancellationToken ct, Action<int, int>? onProgress = null)
        {
            return new PdfImageCompressor(WpfJpegCodec.Instance).CompressSmallest(src, dest, ladder, start, 1.0, ct, (cur, tot) =>
            {
                try { onProgress?.Invoke(cur, tot); } catch { /* progress must never break the run */ }
            }, copyWhenNotSmaller: false);
        }

        /// <summary>
        /// Compresses <paramref name="src"/> into <paramref name="dest"/>. Blocks until done; call it off
        /// the UI thread. onProgress receives (page, pageCount) on the calling thread, so callers
        /// marshal to the UI thread themselves. Throws <see cref="OperationCanceledException"/> on cancel.
        /// </summary>
        public static CompressResult RunCompress(string src, string dest, int targetDpi, int jpegQuality,
            bool grayscale, CancellationToken ct, Action<int, int>? onProgress = null)
        {
            var options = new CompressOptions { TargetDpi = targetDpi, JpegQuality = jpegQuality, Grayscale = grayscale };
            return new PdfImageCompressor(WpfJpegCodec.Instance).Compress(src, dest, options, ct, (cur, tot) =>
            {
                try { onProgress?.Invoke(cur, tot); } catch { /* progress must never break the run */ }
            });
        }
    }
}

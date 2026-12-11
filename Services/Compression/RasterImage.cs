using System;

namespace StealthPDF.Services.Compression
{
    /// <summary>
    /// An uncompressed 8-bit image: <see cref="Channels"/> is 1 (gray) or 3 (RGB), rows are packed
    /// with no padding. This is the only pixel format the compressor works with.
    /// </summary>
    internal sealed class RasterImage
    {
        public RasterImage(int width, int height, int channels, byte[] pixels)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (channels != 1 && channels != 3) throw new ArgumentOutOfRangeException(nameof(channels));
            if (pixels.Length < (long)width * height * channels)
                throw new ArgumentException("Pixel buffer is smaller than width x height x channels.", nameof(pixels));
            Width = width;
            Height = height;
            Channels = channels;
            Pixels = pixels;
        }

        public int Width { get; }
        public int Height { get; }
        public int Channels { get; }
        public byte[] Pixels { get; }
    }

    /// <summary>
    /// JPEG decode/encode. Kept behind an interface so the compression engine has no UI or
    /// platform dependency: the app uses WPF's codecs, the tests and a future cross-platform
    /// build can plug in another implementation.
    /// </summary>
    internal interface IJpegCodec
    {
        /// <summary>Decodes a baseline/progressive gray or RGB JPEG. Returns null if it can't.</summary>
        RasterImage? Decode(byte[] jpeg);

        /// <summary>Encodes gray or RGB pixels as a JPEG at quality 1-100.</summary>
        byte[] Encode(RasterImage image, int quality);
    }

    /// <summary>Pixel operations the compressor needs, in plain managed code.</summary>
    internal static class RasterOps
    {
        /// <summary>Rec. 601 luma, the same weights PDF viewers use for DeviceRGB to DeviceGray.</summary>
        public static RasterImage ToGray(RasterImage src)
        {
            if (src.Channels == 1) return src;
            int n = src.Width * src.Height;
            var dst = new byte[n];
            byte[] p = src.Pixels;
            for (int i = 0, j = 0; i < n; i++, j += 3)
                dst[i] = (byte)((p[j] * 299 + p[j + 1] * 587 + p[j + 2] * 114 + 500) / 1000);
            return new RasterImage(src.Width, src.Height, 1, dst);
        }

        /// <summary>
        /// Area-average downsample (every source pixel contributes in proportion to how much of it
        /// falls inside each target pixel). This is the right filter for shrinking scans: no aliasing
        /// on text and halftones, and no ringing. Only shrinks; returns the source if asked to grow.
        /// </summary>
        public static RasterImage Downsample(RasterImage src, int newWidth, int newHeight)
        {
            newWidth = Math.Max(1, Math.Min(newWidth, src.Width));
            newHeight = Math.Max(1, Math.Min(newHeight, src.Height));
            if (newWidth == src.Width && newHeight == src.Height) return src;

            int ch = src.Channels;
            // Horizontal pass: src.Width -> newWidth, every row.
            byte[] mid = ResampleAxis(src.Pixels, src.Width, src.Height, ch, newWidth, horizontal: true);
            // Vertical pass: src.Height -> newHeight, on the narrower intermediate.
            byte[] dst = ResampleAxis(mid, newWidth, src.Height, ch, newHeight, horizontal: false);
            return new RasterImage(newWidth, newHeight, ch, dst);
        }

        private static byte[] ResampleAxis(byte[] src, int width, int height, int ch, int newLen, bool horizontal)
        {
            int oldLen = horizontal ? width : height;
            int outW = horizontal ? newLen : width;
            int outH = horizontal ? height : newLen;
            var dst = new byte[outW * outH * ch];
            if (newLen == oldLen)
            {
                Buffer.BlockCopy(src, 0, dst, 0, dst.Length);
                return dst;
            }

            // Precompute, for every output index, the source span it covers and its edge weights.
            double scale = (double)oldLen / newLen;
            var first = new int[newLen];
            var last = new int[newLen];
            var wFirst = new double[newLen];
            var wLast = new double[newLen];
            for (int i = 0; i < newLen; i++)
            {
                double s0 = i * scale, s1 = (i + 1) * scale;
                int a = (int)Math.Floor(s0);
                int b = Math.Min(oldLen - 1, (int)Math.Ceiling(s1) - 1);
                first[i] = a;
                last[i] = b;
                wFirst[i] = (a + 1) - s0;                 // part of pixel a inside the span
                wLast[i] = s1 - b;                         // part of pixel b inside the span
                if (a == b) wFirst[i] = wLast[i] = s1 - s0;
            }

            int lines = horizontal ? height : width;       // number of independent 1-D runs
            var acc = new double[ch];
            for (int line = 0; line < lines; line++)
            {
                for (int i = 0; i < newLen; i++)
                {
                    Array.Clear(acc, 0, ch);
                    double total = 0;
                    for (int s = first[i]; s <= last[i]; s++)
                    {
                        double w = s == first[i] ? wFirst[i] : s == last[i] ? wLast[i] : 1.0;
                        if (first[i] == last[i]) w = wFirst[i];
                        int srcIdx = horizontal ? (line * width + s) * ch : (s * width + line) * ch;
                        for (int c = 0; c < ch; c++) acc[c] += src[srcIdx + c] * w;
                        total += w;
                    }
                    int dstIdx = horizontal ? (line * outW + i) * ch : (i * outW + line) * ch;
                    for (int c = 0; c < ch; c++)
                    {
                        double v = acc[c] / total;
                        dst[dstIdx + c] = (byte)(v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5));
                    }
                }
            }
            return dst;
        }
    }
}

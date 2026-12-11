using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StealthPDF.Services.Compression
{
    /// <summary>
    /// JPEG decode/encode through WPF's built-in Windows Imaging Component codecs, so compression
    /// needs no extra libraries. Thread-safe: every call builds its own frozen bitmaps.
    /// </summary>
    internal sealed class WpfJpegCodec : IJpegCodec
    {
        public static readonly WpfJpegCodec Instance = new();

        public RasterImage? Decode(byte[] jpeg)
        {
            try
            {
                using var ms = new MemoryStream(jpeg, writable: false);
                // PreservePixelFormat keeps grey JPEGs grey. EXIF orientation is deliberately ignored:
                // PDF viewers ignore it too, and the page's transform already orients the image.
                var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                                                    BitmapCacheOption.OnLoad);
                BitmapSource frame = decoder.Frames[0];

                if (frame.Format == PixelFormats.Cmyk32) return null;   // the PDF says grey or RGB; don't guess
                bool gray = frame.Format == PixelFormats.Gray8;
                BitmapSource src = gray ? frame : new FormatConvertedBitmap(frame, PixelFormats.Rgb24, null, 0);

                int w = src.PixelWidth, h = src.PixelHeight, ch = gray ? 1 : 3;
                var pixels = new byte[w * h * ch];
                src.CopyPixels(pixels, w * ch, 0);
                return new RasterImage(w, h, ch, pixels);
            }
            catch
            {
                return null;   // unusual JPEG flavours (12-bit, arithmetic coding): leave the image alone
            }
        }

        public byte[] Encode(RasterImage image, int quality)
        {
            PixelFormat fmt = image.Channels == 1 ? PixelFormats.Gray8 : PixelFormats.Rgb24;
            BitmapSource src = BitmapSource.Create(image.Width, image.Height, 96, 96, fmt, null,
                                                   image.Pixels, image.Width * image.Channels);
            if (image.Channels == 3)
                src = new FormatConvertedBitmap(src, PixelFormats.Bgr24, null, 0);   // the encoder's native layout

            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
    }
}

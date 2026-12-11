using System.IO;
using System.Text;

namespace StealthPDF.Services
{
    /// <summary>Small, dependency-free checks about a PDF's password protection.</summary>
    internal static class PdfSecurity
    {
        private const int Window = 4096;

        /// <summary>
        /// True when the file declares encryption (an /Encrypt entry in its trailer). Looks in the
        /// three places the trailer can be without reading the whole file: the end (classic trailer),
        /// the cross-reference section that startxref points at (cross-reference streams, which can
        /// sit far from the end), and the start (linearized "fast web view" files).
        /// </summary>
        public static bool HasEncryption(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                long len = fs.Length;
                if (len == 0) return false;
                var latin1 = Encoding.GetEncoding(28591);

                string Read(long offset, int count)
                {
                    offset = Math.Max(0, Math.Min(offset, len));
                    count = (int)Math.Min(count, len - offset);
                    if (count <= 0) return "";
                    var buf = new byte[count];
                    fs.Seek(offset, SeekOrigin.Begin);
                    int got = 0;
                    while (got < count)
                    {
                        int n = fs.Read(buf, got, count - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    return latin1.GetString(buf, 0, got);
                }

                string tail = Read(len - Window, Window);
                if (tail.Contains("/Encrypt")) return true;

                long xref = StartXref(tail);
                if (xref > 0 && xref < len && Read(xref, Window).Contains("/Encrypt")) return true;

                return Read(0, Window).Contains("/Encrypt");
            }
            catch { return false; }
        }

        // The byte offset after the last "startxref" keyword, or -1.
        internal static long StartXref(string tail)
        {
            int k = tail.LastIndexOf("startxref", StringComparison.Ordinal);
            if (k < 0) return -1;
            int i = k + "startxref".Length;
            while (i < tail.Length && char.IsWhiteSpace(tail[i])) i++;
            long v = 0; int digits = 0;
            while (i < tail.Length && tail[i] >= '0' && tail[i] <= '9' && digits < 15)
            {
                v = v * 10 + (tail[i] - '0'); i++; digits++;
            }
            return digits > 0 ? v : -1;
        }
    }
}

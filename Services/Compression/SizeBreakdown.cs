using System.Collections.Generic;
using System.Linq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace StealthPDF.Services.Compression
{
    /// <summary>Where a PDF's bytes go, by kind of content (stored sizes, as they are in the file).</summary>
    internal sealed class SizeBreakdown
    {
        public long Images { get; set; }
        public long Fonts { get; set; }
        /// <summary>Page text and drawings: page content streams and form XObjects.</summary>
        public long PageContent { get; set; }
        public long Attachments { get; set; }
        /// <summary>Other streams (metadata, colour profiles, thumbnails, ...) plus the file's structure.</summary>
        public long Other { get; set; }
        public long Total => Images + Fonts + PageContent + Attachments + Other;

        /// <summary>
        /// Sorts every stream of <paramref name="doc"/> into a kind and adds what isn't a stream to Other,
        /// so the parts add up to <paramref name="fileBytes"/>. The idea of showing where the size goes
        /// before shrinking comes from Darkline's Reduce File Size (anomalyco/darkline); no code copied.
        /// </summary>
        public static SizeBreakdown Measure(PdfDocument doc, long fileBytes)
        {
            var byId = ImagePlacementScanner.IdentityComparer.Instance;
            var fontFiles = new HashSet<PdfDictionary>(byId);
            var contents = new HashSet<PdfDictionary>(byId);

            var all = doc.Internals.GetAllObjects().OfType<PdfDictionary>().ToList();
            foreach (var d in all)
            {
                if (Name(d, "/Type") != "/FontDescriptor") continue;
                foreach (var key in new[] { "/FontFile", "/FontFile2", "/FontFile3" })
                    if (Resolve(d.Elements[key]) is PdfDictionary ff) fontFiles.Add(ff);
            }
            foreach (var page in doc.Pages)
            {
                var c = Resolve(page.Elements["/Contents"]);
                if (c is PdfDictionary cd) contents.Add(cd);
                else if (c is PdfArray arr)
                    foreach (var item in arr.Elements)
                        if (Resolve(item) is PdfDictionary part) contents.Add(part);
            }

            var b = new SizeBreakdown();
            foreach (var d in all)
            {
                if (d.Stream == null) continue;
                long n = d.Stream.Value?.Length ?? 0;
                string subtype = Name(d, "/Subtype"), type = Name(d, "/Type");
                if (subtype == "/Image") b.Images += n;
                else if (fontFiles.Contains(d)) b.Fonts += n;
                else if (contents.Contains(d) || subtype == "/Form") b.PageContent += n;
                else if (type == "/EmbeddedFile") b.Attachments += n;
                else b.Other += n;
            }
            long streams = b.Total;
            if (fileBytes > streams) b.Other += fileBytes - streams;
            return b;
        }

        private static string Name(PdfDictionary d, string key) => (Resolve(d.Elements[key]) as PdfName)?.Value ?? "";
        private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;
    }
}

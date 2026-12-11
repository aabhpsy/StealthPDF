using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Filters;

namespace StealthPDF.Services.Compression
{
    /// <summary>What the lossless clean-up did.</summary>
    internal sealed class StructuralResult
    {
        public int StreamsDeflated { get; set; }
        public int DuplicatesMerged { get; set; }
        public int ExtrasRemoved { get; set; }
    }

    /// <summary>
    /// Lossless size savings that don't touch how a page looks:
    ///
    /// * streams stored with no compression at all (fonts, colour profiles, raw images, forms)
    ///   are Flate-compressed, but only when that makes them smaller;
    /// * byte-identical streams (the same logo or font embedded once per page, a common export
    ///   bug) are merged into one, and PDFsharp then leaves the unused copies out of the saved file;
    /// * optionally, page thumbnails and private editor data (/PieceInfo, mostly from Illustrator)
    ///   are dropped. Neither is drawn by any viewer.
    /// </summary>
    internal static class StructuralOptimizer
    {
        public static StructuralResult Run(PdfDocument doc, bool dropExtras)
        {
            var result = new StructuralResult();
            if (dropExtras) result.ExtrasRemoved = DropExtras(doc);
            result.StreamsDeflated = DeflateUncompressed(doc);
            result.DuplicatesMerged = MergeDuplicates(doc);
            return result;
        }

        /// <summary>Counts what <see cref="Run"/> could improve, without changing anything.</summary>
        public static (int uncompressed, int duplicates) Survey(PdfDocument doc)
        {
            int uncompressed = 0;
            var seen = new HashSet<string>();
            int duplicates = 0;
            foreach (var dict in Streams(doc))
            {
                if (CanDeflate(dict)) uncompressed++;
                string? key = DedupeKey(dict);
                if (key != null && !seen.Add(key)) duplicates++;
            }
            return (uncompressed, duplicates);
        }

        private static IEnumerable<PdfDictionary> Streams(PdfDocument doc) =>
            doc.Internals.GetAllObjects().OfType<PdfDictionary>().Where(d => d.Stream != null);

        // ── 1. compress what was stored uncompressed ─────────────────────────────────────────
        private static bool CanDeflate(PdfDictionary d)
        {
            if (d.Elements["/Filter"] != null) return false;
            string type = (d.Elements["/Type"] as PdfName)?.Value ?? "";
            // XMP metadata is meant to stay readable without decoding; cross-reference and object
            // streams are PDFsharp's own business.
            if (type == "/Metadata" || type == "/XRef" || type == "/ObjStm") return false;
            return d.Stream.Value.Length > 64;
        }

        private static int DeflateUncompressed(PdfDocument doc)
        {
            var flate = new FlateDecode();
            int count = 0;
            foreach (var d in Streams(doc).ToList())
            {
                if (!CanDeflate(d)) continue;
                byte[] raw = d.Stream.Value;
                byte[] packed;
                try { packed = flate.Encode(raw, PdfFlateEncodeMode.BestCompression); }
                catch { continue; }
                if (packed.Length >= raw.Length) continue;
                // An unfiltered stream with /DecodeParms is malformed; the parameters can't apply to
                // a filter they weren't written for, so they go.
                // Filter first, then data: if anything throws in between, the stream still decodes.
                d.Elements.Remove("/DecodeParms");
                d.Elements.SetName("/Filter", "/FlateDecode");
                d.Stream.Value = packed;
                d.Elements.SetInteger("/Length", packed.Length);
                count++;
            }
            return count;
        }

        // ── 2. merge byte-identical streams ──────────────────────────────────────────────────
        private static string? DedupeKey(PdfDictionary d)
        {
            if (d.Reference == null) return null;            // direct objects can't be shared
            string type = (d.Elements["/Type"] as PdfName)?.Value ?? "";
            if (type == "/Metadata" || type == "/XRef" || type == "/ObjStm") return null;
            byte[] bytes = d.Stream.Value;
            // Small streams still count: a shared colour profile or palette that compresses to a few bytes
            // is often the only thing that keeps two identical images from being merged.
            if (bytes.Length == 0) return null;

            // The dictionary must match too (same filter, size, colour space, soft mask...).
            var sb = new StringBuilder();
            foreach (var key in d.Elements.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (key == "/Length") continue;
                sb.Append(key).Append('=').Append(Describe(d.Elements[key])).Append(';');
            }
            using var sha = SHA256.Create();
            string hash = Convert.ToBase64String(sha.ComputeHash(bytes));
            return hash + "|" + bytes.Length + "|" + sb;
        }

        // Values that point at streams compare by object number (so two images with different
        // masks never merge). Small indirect arrays and dictionaries, such as a colour space
        // [/ICCBased 7 0 R] stored as its own object, compare by content, a few levels deep.
        private static string Describe(PdfItem? item, int depth = 0)
        {
            switch (item)
            {
                case null: return "null";
                case PdfReference r:
                    // Optional content groups have identity: two layers that are both called
                    // "Layer 1" are still two layers, so they never compare by content.
                    if (r.Value is PdfDictionary od && od.Elements["/Type"] is PdfName ot && (ot.Value == "/OCG" || ot.Value == "/OCMD"))
                        return r.ObjectNumber + " " + r.GenerationNumber + " R";
                    if (depth < 4 && r.Value is PdfArray ra) return Describe(ra, depth + 1);
                    if (depth < 4 && r.Value is PdfDictionary rd && rd.Stream == null) return Describe(rd, depth + 1);
                    return r.ObjectNumber + " " + r.GenerationNumber + " R";
                case PdfArray a:
                    return "[" + string.Join(" ", a.Elements.Select(e => Describe(e, depth + 1))) + "]";
                case PdfDictionary dd when dd.Stream == null:
                    return "<<" + string.Join(" ", dd.Elements.Keys.OrderBy(k => k, StringComparer.Ordinal)
                        .Select(k => k + " " + Describe(dd.Elements[k], depth + 1))) + ">>";
                default:
                    return item.ToString() ?? "";
            }
        }

        private static int MergeDuplicates(PdfDocument doc)
        {
            // Several passes: once two colour profiles are merged, the images that used them become
            // identical too, and so on up the tree. Copies already merged away are skipped.
            var merged = new HashSet<PdfReference>();
            for (int pass = 0; pass < 6; pass++)
            {
                var canonical = new Dictionary<string, PdfReference>();
                var replace = new Dictionary<PdfReference, PdfReference>();
                foreach (var d in Streams(doc))
                {
                    if (d.Reference == null || merged.Contains(d.Reference)) continue;
                    string? key = DedupeKey(d);
                    if (key == null) continue;
                    if (canonical.TryGetValue(key, out var keep)) replace[d.Reference] = keep;
                    else canonical[key] = d.Reference;
                }
                if (replace.Count == 0) break;

                // Point every reference to a duplicate at the copy we keep. Unreferenced copies are
                // not written when the document is saved.
                var visited = new HashSet<PdfItem>(ReferenceEqualityComparer.Instance);
                foreach (var obj in doc.Internals.GetAllObjects())
                    Repoint(obj, replace, visited);
                Repoint(doc.Internals.Catalog, replace, visited);
                foreach (var r in replace.Keys) merged.Add(r);
            }
            return merged.Count;
        }

        private static void Repoint(PdfItem? item, Dictionary<PdfReference, PdfReference> map, HashSet<PdfItem> visited, int depth = 0)
        {
            if (depth > 200) return;   // absurdly nested direct objects; leave them as they are
            switch (item)
            {
                case PdfDictionary dict:
                    if (!visited.Add(dict)) return;
                    foreach (var key in dict.Elements.Keys.ToList())
                    {
                        var v = dict.Elements[key];
                        if (v is PdfReference r) { if (map.TryGetValue(r, out var to)) dict.Elements[key] = to; }
                        else Repoint(v, map, visited, depth + 1);
                    }
                    break;
                case PdfArray arr:
                    if (!visited.Add(arr)) return;
                    for (int i = 0; i < arr.Elements.Count; i++)
                    {
                        var v = arr.Elements[i];
                        if (v is PdfReference r) { if (map.TryGetValue(r, out var to)) arr.Elements[i] = to; }
                        else Repoint(v, map, visited, depth + 1);
                    }
                    break;
            }
        }

        // ── 3. things no viewer draws ────────────────────────────────────────────────────────
        private static int DropExtras(PdfDocument doc)
        {
            int n = 0;
            foreach (PdfPage page in doc.Pages)
            {
                if (page.Elements.ContainsKey("/Thumb")) { page.Elements.Remove("/Thumb"); n++; }
                if (page.Elements.ContainsKey("/PieceInfo")) { page.Elements.Remove("/PieceInfo"); n++; }
            }
            var catalog = doc.Internals.Catalog;
            if (catalog.Elements.ContainsKey("/PieceInfo")) { catalog.Elements.Remove("/PieceInfo"); n++; }
            return n;
        }

        /// <summary>Reference identity for the visited set (PdfItem may override Equals).</summary>
        private sealed class ReferenceEqualityComparer : IEqualityComparer<PdfItem>
        {
            public static readonly ReferenceEqualityComparer Instance = new();
            public bool Equals(PdfItem? x, PdfItem? y) => ReferenceEquals(x, y);
            public int GetHashCode(PdfItem obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }
}

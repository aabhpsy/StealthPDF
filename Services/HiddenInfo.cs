using System;
using System.Collections.Generic;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.IO;

namespace StealthPDF.Services
{
    /// <summary>Which kinds of hidden information to take out.</summary>
    public sealed class HiddenInfoOptions
    {
        /// <summary>Author, title, subject, keywords, the making software, dates, and XMP metadata
        /// (on the document and on its pictures and pages).</summary>
        public bool Details { get; set; } = true;
        /// <summary>Files attached to the PDF, and attachment comments on pages.</summary>
        public bool Attachments { get; set; } = true;
        /// <summary>JavaScript and actions that run by themselves (on open, on a field, on a page).</summary>
        public bool Scripts { get; set; } = true;
        /// <summary>Private editor data (/PieceInfo) and page thumbnails.</summary>
        public bool EditorData { get; set; } = true;
        /// <summary>Comments and markup: notes, highlights, drawings, stamps. Links and form fields stay.</summary>
        public bool Comments { get; set; }
    }

    /// <summary>What was found (Inspect) or taken out (Clean).</summary>
    public sealed class HiddenInfoReport
    {
        public int Details { get; set; }
        public int Attachments { get; set; }
        public int Scripts { get; set; }
        public int EditorData { get; set; }
        public int Comments { get; set; }
        public int Total => Details + Attachments + Scripts + EditorData + Comments;
    }

    /// <summary>
    /// Remove hidden info (Tools > Remove hidden info…): finds and takes out information people often
    /// share without meaning to, such as the author's name, the software and dates, attached files,
    /// scripts and editor leftovers. Works on a copy; the source file is never changed. The idea of a
    /// "strip metadata" step comes from Darkline (anomalyco/darkline); no code was copied.
    /// </summary>
    public static class HiddenInfoCleaner
    {
        // Markup annotation types (PDF 32000-1, 12.5.6). Links, form widgets, screens and print marks stay.
        private static readonly HashSet<string> CommentTypes = new(StringComparer.Ordinal)
        {
            "/Text", "/FreeText", "/Line", "/Square", "/Circle", "/Polygon", "/PolyLine", "/Highlight",
            "/Underline", "/Squiggly", "/StrikeOut", "/Stamp", "/Caret", "/Ink", "/Popup", "/Sound", "/Redact",
        };

        // Actions that start something by themselves when the reader opens or touches the file.
        private static readonly HashSet<string> RiskyActions = new(StringComparer.Ordinal)
        {
            "/JavaScript", "/Launch", "/ImportData", "/Rendition",
        };

        /// <summary>Counts what Clean would take out with every kind switched on, without changing anything.</summary>
        public static HiddenInfoReport Inspect(string path)
        {
            using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            var all = new HiddenInfoOptions { Comments = true };
            return Walk(doc, all, remove: false);
        }

        /// <summary>Writes <paramref name="dst"/> as <paramref name="src"/> without the chosen kinds of hidden information.</summary>
        public static HiddenInfoReport Clean(string src, string dst, HiddenInfoOptions options)
        {
            if (string.Equals(System.IO.Path.GetFullPath(src), System.IO.Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The cleaned copy must be a different file from the source.", nameof(dst));
            using var doc = PdfReader.Open(src, PdfDocumentOpenMode.Modify);
            var report = Walk(doc, options, remove: true);
            doc.Save(dst);
            return report;
        }

        private static HiddenInfoReport Walk(PdfDocument doc, HiddenInfoOptions o, bool remove)
        {
            var r = new HiddenInfoReport();
            var catalog = doc.Internals.Catalog;

            if (o.Details)
            {
                // Every entry of the document information dictionary, custom ones included. Producer
                // must go too: on save PdfSharpCore would otherwise keep it as "(Original: ...)".
                var info = doc.Info.Elements;
                foreach (var key in new List<string>(info.Keys))
                {
                    if (IsBlank(info[key])) continue;
                    r.Details++;
                    if (remove) info.Remove(key);
                }
            }

            if (o.Attachments || o.Scripts)
            {
                var names = catalog.Elements.GetDictionary("/Names");
                if (names != null)
                {
                    if (o.Attachments) r.Attachments += Drop(names, "/EmbeddedFiles", remove);
                    if (o.Scripts) r.Scripts += Drop(names, "/JavaScript", remove);
                }
            }

            // Pages: comments, attachment comments, thumbnails, and page-level actions.
            foreach (var page in doc.Pages)
            {
                if (o.EditorData && page.Elements.ContainsKey("/Thumb")) { r.EditorData++; if (remove) page.Elements.Remove("/Thumb"); }
                var annots = page.Elements.GetArray("/Annots");
                if (annots == null) continue;
                for (int i = annots.Elements.Count - 1; i >= 0; i--)
                {
                    var a = Resolve(annots.Elements[i]) as PdfDictionary;
                    string subtype = a?.Elements.GetName("/Subtype") ?? "";
                    bool drop = (o.Attachments && subtype == "/FileAttachment")
                             || (o.Comments && CommentTypes.Contains(subtype));
                    if (!drop) continue;
                    if (subtype == "/FileAttachment") r.Attachments++; else if (subtype != "/Popup") r.Comments++;
                    if (remove) annots.Elements.RemoveAt(i);
                }
            }

            // Everything else lives in dictionaries anywhere in the file: walk each object once.
            foreach (var obj in doc.Internals.GetAllObjects())
            {
                var d = obj as PdfDictionary;
                if (d == null) continue;
                if (o.Details && d.Elements.ContainsKey("/Metadata")) { r.Details++; if (remove) d.Elements.Remove("/Metadata"); }
                if (o.EditorData)
                {
                    if (d.Elements.ContainsKey("/PieceInfo")) { r.EditorData++; if (remove) d.Elements.Remove("/PieceInfo"); }
                    if (d.Elements.ContainsKey("/LastModified")) { if (remove) d.Elements.Remove("/LastModified"); }
                }
                if (o.Attachments && d.Elements.ContainsKey("/AF")) { if (remove) d.Elements.Remove("/AF"); }
                if (o.Scripts)
                {
                    if (d.Elements.ContainsKey("/AA")) { r.Scripts++; if (remove) d.Elements.Remove("/AA"); }
                    foreach (var key in new[] { "/OpenAction", "/A" })
                        if (Resolve(d.Elements[key]) is PdfDictionary act && RiskyActions.Contains(act.Elements.GetName("/S") ?? ""))
                        {
                            r.Scripts++;
                            if (remove) d.Elements.Remove(key);
                        }
                }
            }
            return r;
        }

        private static int Drop(PdfDictionary parent, string key, bool remove)
        {
            if (!parent.Elements.ContainsKey(key)) return 0;
            int n = CountNameTree(Resolve(parent.Elements[key]) as PdfDictionary, 0);
            if (remove) parent.Elements.Remove(key);
            return Math.Max(1, n);
        }

        // Entries in a name tree: /Names holds key/value pairs, /Kids holds subtrees.
        private static int CountNameTree(PdfDictionary? node, int depth)
        {
            if (node == null || depth > 32) return 0;
            int n = 0;
            if (Resolve(node.Elements["/Names"]) is PdfArray pairs) n += pairs.Elements.Count / 2;
            if (Resolve(node.Elements["/Kids"]) is PdfArray kids)
                foreach (var k in kids.Elements) n += CountNameTree(Resolve(k) as PdfDictionary, depth + 1);
            return n;
        }

        private static PdfItem? Resolve(PdfItem? item) => item is PdfReference rf ? rf.Value : item;

        private static bool IsBlank(PdfItem? item)
        {
            var v = Resolve(item);
            return v == null || (v is PdfString s && string.IsNullOrWhiteSpace(s.Value));
        }
    }
}

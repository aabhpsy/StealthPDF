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

        // Actions that start something by themselves, or send or open something, when the reader opens
        // or touches the file.
        private static readonly HashSet<string> RiskyActions = new(StringComparer.Ordinal)
        {
            "/JavaScript", "/Launch", "/ImportData", "/Rendition", "/SubmitForm", "/GoToE",
        };

        // Kept comments still name their author and when they were made.
        private static readonly string[] CommentPersonalKeys = { "/T", "/M", "/CreationDate" };
        // What a dropped annotation carries, cleared before it goes, in case something else still
        // points at it (a popup's /Parent, the structure tree of a tagged PDF).
        private static readonly string[] AnnotPayloadKeys = { "/Contents", "/RC", "/T", "/Subj", "/FS", "/Popup", "/M", "/CreationDate" };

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
            if (options.Details)
            {
                // A fresh file ID, so the clean copy can't be matched to the original by its ID.
                doc.Internals.FirstDocumentID = RandomId();
                doc.Internals.SecondDocumentID = RandomId();
            }
            doc.Save(dst);
            return report;
        }

        private static string RandomId() => new string(Array.ConvertAll(Guid.NewGuid().ToByteArray(), b => (char)b));

        private static HiddenInfoReport Walk(PdfDocument doc, HiddenInfoOptions o, bool remove)
        {
            var r = new HiddenInfoReport();
            var catalog = doc.Internals.Catalog;

            if (o.Details)
            {
                // Every entry of the document information dictionary, custom ones included. Producer
                // must go too: on save PdfSharpCore would otherwise keep it as "(Original: ...)".
                // Dates are taken out but not counted (opening a file to edit stamps a fresh one), and
                // neither is the PDFsharp name a previous clean-up left.
                var info = doc.Info.Elements;
                foreach (var key in new List<string>(info.Keys))
                {
                    var v = Resolve(info[key]);
                    bool counts = !IsBlank(v) && key != "/CreationDate" && key != "/ModDate"
                               && !(v is PdfString ps && ps.Value.StartsWith("PDFsharp", StringComparison.Ordinal));
                    if (counts) r.Details++;
                    if (remove) info.Remove(key);
                }
            }

            int attachmentsListed = 0, scriptsListed = 0;
            if (o.Attachments || o.Scripts)
            {
                var names = catalog.Elements.GetDictionary("/Names");
                if (names != null)
                {
                    if (o.Attachments) attachmentsListed += Drop(names, "/EmbeddedFiles", remove);
                    if (o.Scripts) scriptsListed += Drop(names, "/JavaScript", remove);
                }
            }
            if (o.Scripts)
            {
                // XFA forms carry their own scripts and data; the ordinary form fields stay.
                var acro = catalog.Elements.GetDictionary("/AcroForm");
                if (acro != null && acro.Elements.ContainsKey("/XFA")) { scriptsListed++; if (remove) acro.Elements.Remove("/XFA"); }
            }

            // Pages: comments, attachment comments, thumbnails.
            var dropped = new HashSet<PdfDictionary>();
            foreach (var page in doc.Pages)
            {
                if (o.EditorData && page.Elements.ContainsKey("/Thumb")) { r.EditorData++; if (remove) page.Elements.Remove("/Thumb"); }
                var annots = Resolve(page.Elements["/Annots"]) as PdfArray;
                if (annots == null) continue;
                for (int i = annots.Elements.Count - 1; i >= 0; i--)
                {
                    if (Resolve(annots.Elements[i]) is not PdfDictionary a) continue;
                    string subtype = Name(a, "/Subtype");
                    bool isAttachment = subtype == "/FileAttachment";
                    bool isComment = CommentTypes.Contains(subtype);
                    bool drop = (o.Attachments && isAttachment) || (o.Comments && isComment);
                    // A comment's author and dates count as details whether or not the comment itself goes,
                    // since comments are kept unless the person ticks them.
                    if (o.Details && isComment)
                    {
                        bool had = false;
                        foreach (var k in CommentPersonalKeys)
                            if (a.Elements.ContainsKey(k)) { had = true; if (remove) a.Elements.Remove(k); }
                        if (had) r.Details++;
                    }
                    if (drop)
                    {
                        if (isAttachment) attachmentsListed++; else if (subtype != "/Popup") r.Comments++;
                        if (remove)
                        {
                            foreach (var k in AnnotPayloadKeys) a.Elements.Remove(k);
                            annots.Elements.RemoveAt(i);
                            dropped.Add(a);
                        }
                    }
                }
            }
            // A popup belongs to its comment: when the comment went, its popup goes too.
            if (remove && dropped.Count > 0)
                foreach (var page in doc.Pages)
                    if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                        for (int i = annots.Elements.Count - 1; i >= 0; i--)
                            if (Resolve(annots.Elements[i]) is PdfDictionary a && Name(a, "/Subtype") == "/Popup"
                                && Resolve(a.Elements["/Parent"]) is PdfDictionary parent && dropped.Contains(parent))
                                annots.Elements.RemoveAt(i);

            // Everything else lives in dictionaries anywhere in the file: walk each object once, and the
            // dictionaries nested directly inside it.
            int embedded = 0;
            foreach (var obj in doc.Internals.GetAllObjects())
            {
                if (obj is not PdfDictionary top) continue;
                foreach (var d in WithNested(top))
                {
                    if (o.Details && d.Elements.ContainsKey("/Metadata")) { r.Details++; if (remove) d.Elements.Remove("/Metadata"); }
                    if (o.EditorData)
                    {
                        if (d.Elements.ContainsKey("/PieceInfo")) { r.EditorData++; if (remove) d.Elements.Remove("/PieceInfo"); }
                        if (remove) d.Elements.Remove("/LastModified");
                    }
                    if (o.Attachments)
                    {
                        // The embedded file itself, wherever its file spec is reached from.
                        if (d.Elements.ContainsKey("/EF")) { embedded++; if (remove) d.Elements.Remove("/EF"); }
                        if (Resolve(d.Elements["/AF"]) is PdfArray af) { embedded = Math.Max(embedded, af.Elements.Count); if (remove) d.Elements.Remove("/AF"); }
                    }
                    if (o.Scripts)
                    {
                        if (d.Elements.ContainsKey("/AA")) { r.Scripts++; if (remove) d.Elements.Remove("/AA"); }
                        foreach (var key in new[] { "/OpenAction", "/A" })
                            if (Resolve(d.Elements[key]) is PdfDictionary act && IsRisky(act, 0))
                            {
                                r.Scripts++;
                                if (remove) d.Elements.Remove(key);
                            }
                        // The script text itself, in case the action is still reached some other way.
                        if (remove && Name(d, "/S") == "/JavaScript") d.Elements.Remove("/JS");
                    }
                }
            }
            r.Attachments = Math.Max(attachmentsListed, embedded);
            r.Scripts += scriptsListed;
            return r;
        }

        // An action is risky when it, or any action after it in its /Next chain, is.
        private static bool IsRisky(PdfDictionary act, int depth)
        {
            if (depth > 32) return true;   // a chain this long is suspicious in itself
            if (RiskyActions.Contains(Name(act, "/S"))) return true;
            var next = Resolve(act.Elements["/Next"]);
            if (next is PdfDictionary nd) return IsRisky(nd, depth + 1);
            if (next is PdfArray na)
                foreach (var item in na.Elements)
                    if (Resolve(item) is PdfDictionary n && IsRisky(n, depth + 1)) return true;
            return false;
        }

        // The dictionary and those written inline inside it (one level), such as an annotation's
        // action or a page's inline annotation dictionaries.
        private static IEnumerable<PdfDictionary> WithNested(PdfDictionary top)
        {
            yield return top;
            foreach (var key in new List<string>(top.Elements.Keys))
            {
                var v = top.Elements[key];
                if (v is PdfDictionary nd && nd.Reference == null) yield return nd;
                else if (v is PdfArray arr && arr.Reference == null)
                    foreach (var item in arr.Elements)
                        if (item is PdfDictionary ad && ad.Reference == null) yield return ad;
            }
        }

        private static string Name(PdfDictionary d, string key) => (Resolve(d.Elements[key]) as PdfName)?.Value ?? "";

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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.IO.Compression;
using System.Windows;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services.Compression;
using PigDoc = UglyToad.PdfPig.PdfDocument;

namespace StealthPDF.Services.Redaction
{
    /// <summary>One thing found to remove: its page, what kind it is, its text and where it sits.</summary>
    internal sealed class RedactionMatch
    {
        public int Page { get; set; }
        public DetailKind Kind { get; set; }
        public string Text { get; set; } = "";
        /// <summary>Boxes as fractions of the page (0..1, top-left origin), one per line the match covers.</summary>
        public List<Rect> Boxes { get; } = new();
    }

    internal sealed class RedactOptions
    {
        /// <summary>Also take out document properties, XMP details, attached files and scripts.</summary>
        public bool HiddenDetails { get; set; } = true;
        /// <summary>Resolution the changed pages are redrawn at.</summary>
        public int Dpi { get; set; } = 200;
    }

    internal sealed class RedactResult
    {
        public int Pages { get; set; }
        public int Areas { get; set; }
        /// <summary>True when the saved copy was read back and no text was left on the changed pages.</summary>
        public bool Checked { get; set; }
    }

    /// <summary>A page drawn by PDFium: BGRA pixels, top-left origin, of the size asked for.</summary>
    internal delegate byte[]? RenderPage(string pdfPath, int pageIndex, int width, int height);

    /// <summary>
    /// Redaction that really removes. Every page with something to remove is redrawn as a picture with
    /// black boxes burned in, so the text, pictures and drawings under the boxes are gone from the file,
    /// not just hidden. Comments, bookmarks and form fields that hold the removed text go too, and the
    /// copy is read back to check. Works on a private copy with page turns taken out, so finding,
    /// drawing and boxes all use the same, unturned page. Idea borrowed from Darkline; no code copied.
    /// </summary>
    internal sealed class RedactionJob : IDisposable
    {
        private readonly Dictionary<int, int> _rotations;
        public string WorkingPath { get; }
        public int PageCount { get; }

        private RedactionJob(string working, Dictionary<int, int> rotations, int pages)
        {
            WorkingPath = working; _rotations = rotations; PageCount = pages;
        }

        /// <summary>Copies <paramref name="src"/> to <paramref name="workingPath"/> with page turns taken out.</summary>
        public static RedactionJob Prepare(string src, string workingPath)
        {
            var rotations = new Dictionary<int, int>();
            using (var doc = PdfReader.Open(src, PdfDocumentOpenMode.Modify))
            {
                for (int i = 0; i < doc.PageCount; i++)
                {
                    int r = ((doc.Pages[i].Rotate % 360) + 360) % 360;
                    if (r != 0) rotations[i] = r;
                    doc.Pages[i].Rotate = 0;
                }
                doc.Save(workingPath);
                return new RedactionJob(workingPath, rotations, doc.PageCount);
            }
        }

        public void Dispose()
        {
            try { if (File.Exists(WorkingPath)) File.Delete(WorkingPath); } catch { }
        }

        // ── Finding ──────────────────────────────────────────────────────────────────────────────

        /// <summary>Finds the words typed and the kinds of detail ticked, page by page.</summary>
        public List<RedactionMatch> Find(DetailKind kinds, IReadOnlyCollection<string>? words, Func<bool>? cancelled = null)
        {
            var found = new List<RedactionMatch>();
            using var pig = PigDoc.Open(WorkingPath);
            for (int p = 0; p < pig.NumberOfPages; p++)
            {
                if (cancelled?.Invoke() == true) break;
                var page = pig.GetPage(p + 1);
                double pw = page.Width, ph = page.Height;
                if (pw <= 0 || ph <= 0) continue;

                // The page's text with each character tied to a box: words joined by spaces.
                var sb = new System.Text.StringBuilder();
                var charBox = new List<(double l, double b, double r, double t)?>();
                foreach (var w in page.GetWords())
                {
                    if (string.IsNullOrEmpty(w.Text)) continue;
                    if (sb.Length > 0) { sb.Append(' '); charBox.Add(null); }
                    var wb = w.BoundingBox;
                    var letters = w.Letters;
                    int lettersLen = letters.Sum(l => l.Value?.Length ?? 0);
                    if (lettersLen == w.Text.Length)
                    {
                        // Each letter's own left and right, with the word's height, so part of a word can go.
                        foreach (var l in letters)
                        {
                            var g = l.GlyphRectangle;
                            double left = Math.Min(g.Left, g.Right), right = Math.Max(g.Left, g.Right);
                            if (right - left < 0.01) { left = l.StartBaseLine.X; right = l.EndBaseLine.X; }
                            for (int k = 0; k < (l.Value?.Length ?? 0); k++)
                                charBox.Add((Math.Min(left, right), wb.Bottom, Math.Max(left, right), wb.Top));
                        }
                    }
                    else
                    {
                        for (int k = 0; k < w.Text.Length; k++) charBox.Add((wb.Left, wb.Bottom, wb.Right, wb.Top));
                    }
                    sb.Append(w.Text);
                }
                string text = sb.ToString();
                foreach (var hit in PersonalDetails.Find(text, kinds, words))
                {
                    var m = new RedactionMatch { Page = p, Kind = hit.Kind, Text = text.Substring(hit.Start, hit.Length) };
                    foreach (var line in Lines(charBox, hit.Start, hit.End))
                        m.Boxes.Add(ToFraction(line, pw, ph));
                    if (m.Boxes.Count > 0) found.Add(m);
                }
            }
            return found;
        }

        // Groups the character boxes of a match into one box per line.
        private static IEnumerable<(double l, double b, double r, double t)> Lines(
            List<(double l, double b, double r, double t)?> boxes, int start, int end)
        {
            (double l, double b, double r, double t)? cur = null;
            for (int i = start; i < end && i < boxes.Count; i++)
            {
                if (boxes[i] is not { } c) continue;
                if (cur is { } u)
                {
                    double h = Math.Max(u.t - u.b, c.t - c.b);
                    bool sameLine = Math.Abs((u.b + u.t) / 2 - (c.b + c.t) / 2) < h * 0.5;
                    if (sameLine) { cur = (Math.Min(u.l, c.l), Math.Min(u.b, c.b), Math.Max(u.r, c.r), Math.Max(u.t, c.t)); continue; }
                    yield return u;
                }
                cur = c;
            }
            if (cur is { } last) yield return last;
        }

        // PDF points (bottom-left origin) to page fractions (top-left origin), with a little room around.
        private static Rect ToFraction((double l, double b, double r, double t) box, double pw, double ph)
        {
            double h = box.t - box.b;
            double padX = 1.0, padY = Math.Max(0.5, h * 0.12);
            double l = Math.Max(0, box.l - padX), r = Math.Min(pw, box.r + padX);
            double b = Math.Max(0, box.b - padY), t = Math.Min(ph, box.t + padY);
            if (r <= l || t <= b) return Rect.Empty;
            return new Rect(l / pw, (ph - t) / ph, (r - l) / pw, (t - b) / ph);
        }

        // ── Removing ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Writes <paramref name="dst"/> with every chosen match removed. <paramref name="render"/> draws a
        /// page of the working copy (PDFium in the app).
        /// </summary>
        public RedactResult Apply(string dst, IReadOnlyCollection<RedactionMatch> chosen, RenderPage render, RedactOptions options,
                                 Action<int, int>? progress = null)
        {
            var result = new RedactResult();
            var byPage = chosen.Where(m => m.Boxes.Count > 0 && m.Page >= 0 && m.Page < PageCount)
                               .GroupBy(m => m.Page).ToDictionary(g => g.Key, g => g.SelectMany(m => m.Boxes).Where(b => !b.IsEmpty).ToList());
            var texts = chosen.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t))
                              .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            using (var doc = PdfReader.Open(WorkingPath, PdfDocumentOpenMode.Modify))
            {
                var droppedWidgets = new HashSet<PdfDictionary>();
                foreach (var kv in byPage)
                {
                    if (kv.Value.Count == 0) continue;
                    var page = doc.Pages[kv.Key];
                    // The part of the page that shows (and that PDFium draws): the crop box inside the media box.
                    var media = page.MediaBox;
                    double x1 = Math.Min(media.X1, media.X2), y1 = Math.Min(media.Y1, media.Y2);
                    double x2 = Math.Max(media.X1, media.X2), y2 = Math.Max(media.Y1, media.Y2);
                    if (page.Elements.ContainsKey("/CropBox"))
                    {
                        var crop = page.CropBox;
                        x1 = Math.Max(x1, Math.Min(crop.X1, crop.X2)); y1 = Math.Max(y1, Math.Min(crop.Y1, crop.Y2));
                        x2 = Math.Min(x2, Math.Max(crop.X1, crop.X2)); y2 = Math.Min(y2, Math.Max(crop.Y1, crop.Y2));
                    }
                    double cw = x2 - x1, ch = y2 - y1;
                    if (cw <= 0 || ch <= 0) throw new InvalidOperationException($"Page {kv.Key + 1} has no visible area.");

                    double scale = options.Dpi / 72.0;
                    // Cap very large pages so the picture stays a sensible size.
                    double maxSide = Math.Max(cw, ch) * scale;
                    if (maxSide > 7000) scale *= 7000 / maxSide;
                    int w = Math.Max(1, (int)Math.Round(cw * scale)), h = Math.Max(1, (int)Math.Round(ch * scale));
                    var bgra = render(WorkingPath, kv.Key, w, h)
                               ?? throw new InvalidOperationException($"Page {kv.Key + 1} couldn't be drawn.");
                    if (bgra.Length < w * h * 4) throw new InvalidOperationException($"Page {kv.Key + 1} was drawn at the wrong size.");
                    var (image, isJpeg) = BurnAndEncode(bgra, w, h, kv.Value);

                    // Remember the form widgets on this page: their fields go from the form too.
                    if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                        foreach (var item in annots.Elements)
                            if (Resolve(item) is PdfDictionary a) droppedWidgets.Add(a);

                    // Everything the page had goes: its drawing, resources, comments and extras.
                    foreach (var key in page.Elements.Keys.ToList())
                        if (key != "/Type" && key != "/Parent") page.Elements.Remove(key);
                    page.Elements["/MediaBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(cw), new PdfReal(ch));

                    // The new drawing: one picture filling the page. Written directly, so nothing of
                    // the old page can come along.
                    var pic = new PdfDictionary(doc);
                    pic.Elements["/Type"] = new PdfName("/XObject");
                    pic.Elements["/Subtype"] = new PdfName("/Image");
                    pic.Elements["/Width"] = new PdfInteger(w);
                    pic.Elements["/Height"] = new PdfInteger(h);
                    pic.Elements["/ColorSpace"] = new PdfName("/DeviceRGB");
                    pic.Elements["/BitsPerComponent"] = new PdfInteger(8);
                    pic.Elements["/Filter"] = new PdfName(isJpeg ? "/DCTDecode" : "/FlateDecode");
                    pic.CreateStream(image);
                    doc.Internals.AddObject(pic);

                    var xobjects = new PdfDictionary(doc);
                    xobjects.Elements["/Im0"] = pic.Reference;
                    var resources = new PdfDictionary(doc);
                    resources.Elements["/XObject"] = xobjects;
                    page.Elements["/Resources"] = resources;

                    string ops = string.Format(CultureInfo.InvariantCulture, "q {0:0.###} 0 0 {1:0.###} 0 0 cm /Im0 Do Q", cw, ch);
                    var contents = new PdfDictionary(doc);
                    contents.CreateStream(System.Text.Encoding.ASCII.GetBytes(ops));
                    doc.Internals.AddObject(contents);
                    page.Elements["/Contents"] = contents.Reference;
                    result.Pages++;
                    result.Areas += kv.Value.Count;
                    progress?.Invoke(result.Pages, byPage.Count);
                }

                CleanAnnotations(doc, texts, byPage.Keys);
                CleanForm(doc, droppedWidgets, texts);
                CleanOutlines(doc, texts);

                var catalog = doc.Internals.Catalog;
                if (result.Pages > 0)
                {
                    // Tagged PDFs keep a copy of the words for screen readers; it would still hold them.
                    catalog.Elements.Remove("/StructTreeRoot");
                    catalog.Elements.Remove("/MarkInfo");
                    foreach (var p in doc.Pages) p.Elements.Remove("/StructParents");
                }
                if (options.HiddenDetails)
                {
                    foreach (var key in doc.Info.Elements.Keys.ToList()) doc.Info.Elements.Remove(key);
                    catalog.Elements.Remove("/Metadata");
                    if (catalog.Elements.GetDictionary("/Names") is { } names)
                    {
                        names.Elements.Remove("/EmbeddedFiles");
                        names.Elements.Remove("/JavaScript");
                    }
                    catalog.Elements.Remove("/OpenAction");
                    catalog.Elements.Remove("/AA");
                    catalog.Elements.Remove("/PieceInfo");
                }
                else
                {
                    // Even when details stay, a property holding a removed word loses it.
                    foreach (var key in doc.Info.Elements.Keys.ToList())
                        if (Resolve(doc.Info.Elements[key]) is PdfString s && ContainsAny(s.Value, texts)) doc.Info.Elements.Remove(key);
                }

                // Put the page turns back.
                foreach (var kv in _rotations) if (kv.Key < doc.PageCount) doc.Pages[kv.Key].Rotate = kv.Value;
                doc.Save(dst);
            }

            result.Checked = Check(dst, byPage.Keys, texts);
            return result;
        }

        // Draws the page over white, burns in the black boxes and picks the smaller of lossless and JPEG.
        private static (byte[] data, bool jpeg) BurnAndEncode(byte[] bgra, int w, int h, List<Rect> boxes)
        {
            var rgb = new byte[w * h * 3];
            for (int i = 0, j = 0; i < w * h * 4; i += 4, j += 3)
            {
                int a = bgra[i + 3], inv = 255 - a;
                rgb[j]     = (byte)((bgra[i + 2] * a + 255 * inv + 127) / 255);
                rgb[j + 1] = (byte)((bgra[i + 1] * a + 255 * inv + 127) / 255);
                rgb[j + 2] = (byte)((bgra[i]     * a + 255 * inv + 127) / 255);
            }
            foreach (var f in boxes)
            {
                int x0 = Math.Max(0, (int)Math.Floor(f.X * w)), y0 = Math.Max(0, (int)Math.Floor(f.Y * h));
                int x1 = Math.Min(w, (int)Math.Ceiling((f.X + f.Width) * w)), y1 = Math.Min(h, (int)Math.Ceiling((f.Y + f.Height) * h));
                for (int y = y0; y < y1; y++)
                    Array.Clear(rgb, (y * w + x0) * 3, (x1 - x0) * 3);
            }

            byte[] flate = Zlib(rgb);
            byte[] jpg = WpfJpegCodec.Instance.Encode(new RasterImage(w, h, 3, rgb), 90);
            // Lossless keeps text crisp; JPEG only when it saves a good deal (photos and scans).
            return jpg.Length < flate.Length * 0.6 ? (jpg, true) : (flate, false);
        }

        // zlib framing (what /FlateDecode expects) around .NET's raw deflate.
        internal static byte[] Zlib(byte[] data)
        {
            using var ms = new MemoryStream();
            ms.WriteByte(0x78); ms.WriteByte(0x9C);
            using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data, 0, data.Length);
            uint a = 1, b = 0;
            foreach (byte x in data) { a = (a + x) % 65521; b = (b + a) % 65521; }
            uint adler = (b << 16) | a;
            ms.WriteByte((byte)(adler >> 24)); ms.WriteByte((byte)(adler >> 16)); ms.WriteByte((byte)(adler >> 8)); ms.WriteByte((byte)adler);
            return ms.ToArray();
        }

        // Comments anywhere that quote a removed word go, and every comment on a redrawn page went with it.
        private static void CleanAnnotations(PdfDocument doc, List<string> texts, IEnumerable<int> redrawn)
        {
            if (texts.Count == 0) return;
            var skip = new HashSet<int>(redrawn);
            for (int p = 0; p < doc.PageCount; p++)
            {
                if (skip.Contains(p)) continue;
                if (Resolve(doc.Pages[p].Elements["/Annots"]) is not PdfArray annots) continue;
                var gone = new HashSet<PdfDictionary>();
                foreach (var item in annots.Elements)
                    if (Resolve(item) is PdfDictionary a && Name(a, "/Subtype") != "/Widget" && Quotes(a, texts))
                    {
                        gone.Add(a);
                        if (Resolve(a.Elements["/Popup"]) is PdfDictionary pop) gone.Add(pop);
                    }
                if (gone.Count == 0) continue;
                for (int i = annots.Elements.Count - 1; i >= 0; i--)
                    if (Resolve(annots.Elements[i]) is PdfDictionary a && gone.Contains(a))
                    {
                        foreach (var k in new[] { "/Contents", "/RC", "/T", "/Subj", "/Popup", "/Parent" }) a.Elements.Remove(k);
                        annots.Elements.RemoveAt(i);
                    }
            }
        }

        private static bool Quotes(PdfDictionary a, List<string> texts)
        {
            foreach (var k in new[] { "/Contents", "/RC", "/T", "/Subj", "/TU" })
                if (Resolve(a.Elements[k]) is PdfString s && ContainsAny(s.Value, texts)) return true;
            return false;
        }

        // Form fields whose boxes were on a redrawn page leave the form, and any field whose value
        // holds a removed word loses the value.
        private static void CleanForm(PdfDocument doc, HashSet<PdfDictionary> droppedWidgets, List<string> texts)
        {
            if (doc.Internals.Catalog.Elements.GetDictionary("/AcroForm") is not { } acro) return;
            if (Resolve(acro.Elements["/Fields"]) is not PdfArray fields) return;
            Prune(fields, droppedWidgets, texts, 0);
            acro.Elements.Remove("/XFA");   // a second copy of the form and its values
        }

        // True when nothing of the field is left.
        private static void Prune(PdfArray arr, HashSet<PdfDictionary> dropped, List<string> texts, int depth)
        {
            if (depth > 32) return;
            for (int i = arr.Elements.Count - 1; i >= 0; i--)
            {
                if (Resolve(arr.Elements[i]) is not PdfDictionary f) continue;
                if (dropped.Contains(f)) { ClearValue(f); arr.Elements.RemoveAt(i); continue; }
                if (Resolve(f.Elements["/Kids"]) is PdfArray kids)
                {
                    Prune(kids, dropped, texts, depth + 1);
                    if (kids.Elements.Count == 0) { ClearValue(f); arr.Elements.RemoveAt(i); continue; }
                }
                foreach (var k in new[] { "/V", "/DV" })
                    if (Resolve(f.Elements[k]) is PdfString s && ContainsAny(s.Value, texts)) f.Elements.Remove(k);
            }
        }

        private static void ClearValue(PdfDictionary f)
        {
            foreach (var k in new[] { "/V", "/DV", "/Kids", "/Parent" }) f.Elements.Remove(k);
        }

        // Bookmark titles keep their place but lose the removed words.
        private static void CleanOutlines(PdfDocument doc, List<string> texts)
        {
            if (texts.Count == 0) return;
            if (doc.Internals.Catalog.Elements.GetDictionary("/Outlines") is not { } root) return;
            var seen = new HashSet<PdfDictionary>();
            var stack = new Stack<PdfDictionary>();
            if (Resolve(root.Elements["/First"]) is PdfDictionary first) stack.Push(first);
            while (stack.Count > 0 && seen.Count < 100000)
            {
                var item = stack.Pop();
                if (!seen.Add(item)) continue;
                if (Resolve(item.Elements["/Title"]) is PdfString t && ContainsAny(t.Value, texts))
                {
                    string title = t.Value;
                    foreach (var x in texts) title = ReplaceIgnoreCase(title, x, "[removed]");
                    item.Elements["/Title"] = new PdfString(title, PdfStringEncoding.Unicode);
                }
                if (Resolve(item.Elements["/Next"]) is PdfDictionary next) stack.Push(next);
                if (Resolve(item.Elements["/First"]) is PdfDictionary child) stack.Push(child);
            }
        }

        // Reads the copy back: the redrawn pages must have no text at all, and no comment, bookmark
        // or property may still quote a removed word.
        private static bool Check(string dst, IEnumerable<int> redrawn, List<string> texts)
        {
            try
            {
                using (var pig = PigDoc.Open(dst))
                    foreach (int p in redrawn)
                        if (p < pig.NumberOfPages && pig.GetPage(p + 1).Letters.Count > 0) return false;
                if (texts.Count == 0) return true;
                using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
                foreach (var key in doc.Info.Elements.Keys)
                    if (Resolve(doc.Info.Elements[key]) is PdfString s && ContainsAny(s.Value, texts)) return false;
                foreach (var page in doc.Pages)
                    if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                        foreach (var item in annots.Elements)
                            if (Resolve(item) is PdfDictionary a && Name(a, "/Subtype") != "/Widget" && Quotes(a, texts)) return false;
                return true;
            }
            catch { return false; }
        }

        // ── Small helpers ────────────────────────────────────────────────────────────────────────

        private static PdfItem? Resolve(PdfItem? item) => item is PdfReference r ? r.Value : item;

        private static string Name(PdfDictionary d, string key) => Resolve(d.Elements[key]) is PdfName n ? n.Value : "";

        private static bool ContainsAny(string? value, List<string> texts)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (var t in texts) if (value!.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string ReplaceIgnoreCase(string s, string find, string with)
        {
            if (string.IsNullOrEmpty(find)) return s;
            var sb = new System.Text.StringBuilder();
            int at = 0, i;
            while ((i = s.IndexOf(find, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                sb.Append(s, at, i - at).Append(with);
                at = i + find.Length;
            }
            return sb.Append(s, at, s.Length - at).ToString();
        }
    }
}

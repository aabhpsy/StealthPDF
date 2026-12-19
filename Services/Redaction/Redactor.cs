using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.IO.Compression;
using System.Windows;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.Content;
using PdfSharpCore.Pdf.Content.Objects;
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
        /// <summary>When the check fails: where removed text was still found (a key for the message).</summary>
        public string? Problem { get; set; }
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
                    // Only quarter turns are valid; anything else is read as the nearest one.
                    int r = (((int)Math.Round(doc.Pages[i].Elements.GetInteger("/Rotate") / 90.0) * 90 % 360) + 360) % 360;
                    if (r != 0) rotations[i] = r;
                    doc.Pages[i].Elements.Remove("/Rotate");
                    // PdfSharpCore marks a turned page as landscape and would swap its media box on save
                    // once the turn is gone; it is an upright page now.
                    doc.Pages[i].Orientation = PdfSharpCore.PageOrientation.Portrait;
                }
                // PdfSharpCore copies inherited page settings down to each page but leaves them on the
                // page tree's root too, where shared resources of a redrawn page would stay reachable.
                if (doc.Internals.Catalog.Elements.GetDictionary("/Pages") is { } root)
                    foreach (var k in new[] { "/Resources", "/MediaBox", "/CropBox", "/Rotate" }) root.Elements.Remove(k);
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
                    var wb = Bounds(w.BoundingBox);
                    var letters = w.Letters;
                    int lettersLen = letters.Sum(l => l.Value?.Length ?? 0);
                    if (lettersLen == w.Text.Length)
                    {
                        // Each letter's own left and right, with the word's height, so part of a word can go.
                        foreach (var l in letters)
                        {
                            var g = Bounds(l.BoundingBox);
                            double left = g.l, right = g.r;
                            if (right - left < 0.01) { left = l.StartBaseLine.X; right = l.EndBaseLine.X; }
                            for (int k = 0; k < (l.Value?.Length ?? 0); k++)
                                charBox.Add((Math.Min(left, right), wb.b, Math.Max(left, right), wb.t));
                        }
                    }
                    else
                    {
                        for (int k = 0; k < w.Text.Length; k++) charBox.Add((wb.l, wb.b, wb.r, wb.t));
                    }
                    sb.Append(w.Text);
                }
                string text = sb.ToString();
                foreach (var hit in PersonalDetails.Find(text, kinds, words))
                {
                    var m = new RedactionMatch { Page = p, Kind = hit.Kind, Text = text.Substring(hit.Start, hit.Length) };
                    foreach (var line in Lines(charBox, hit.Start, hit.End))
                    {
                        var f = ToFraction(line, pw, ph);
                        if (!f.IsEmpty) m.Boxes.Add(f);
                    }
                    // Text outside the visible area (cropped away) has no box, but its page is still
                    // redrawn, which takes it out.
                    found.Add(m);
                }
            }
            return found;
        }

        // The box around a rectangle that may be turned (text set at an angle).
        private static (double l, double b, double r, double t) Bounds(UglyToad.PdfPig.Core.PdfRectangle q)
        {
            double l = Math.Min(Math.Min(q.TopLeft.X, q.TopRight.X), Math.Min(q.BottomLeft.X, q.BottomRight.X));
            double r = Math.Max(Math.Max(q.TopLeft.X, q.TopRight.X), Math.Max(q.BottomLeft.X, q.BottomRight.X));
            double b = Math.Min(Math.Min(q.TopLeft.Y, q.TopRight.Y), Math.Min(q.BottomLeft.Y, q.BottomRight.Y));
            double t = Math.Max(Math.Max(q.TopLeft.Y, q.TopRight.Y), Math.Max(q.BottomLeft.Y, q.BottomRight.Y));
            return (l, b, r, t);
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
                                 Action<int, int>? progress = null, IReadOnlyCollection<RedactionMatch>? allFound = null)
        {
            var result = new RedactResult();
            // Every page with a chosen match is redrawn, even when the match had no visible box.
            var byPage = chosen.Where(m => m.Page >= 0 && m.Page < PageCount)
                               .GroupBy(m => m.Page).ToDictionary(g => g.Key, g => g.SelectMany(m => m.Boxes).Where(b => !b.IsEmpty).ToList());
            var texts = chosen.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t))
                              .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Words removed everywhere they were found: the read-back may look for them anywhere.
            var everywhere = texts.Where(t => allFound is null ||
                allFound.Where(m => string.Equals(m.Text, t, StringComparison.OrdinalIgnoreCase)).All(chosen.Contains)).ToList();

            using (var doc = PdfReader.Open(WorkingPath, PdfDocumentOpenMode.Modify))
            {
                var droppedWidgets = new HashSet<PdfDictionary>();
                var oldResources = new HashSet<PdfDictionary>();
                foreach (var kv in byPage)
                {
                    RedrawPage(doc, kv.Key, kv.Value, render, options, droppedWidgets, oldResources);
                    result.Pages++;
                    result.Areas += kv.Value.Count;
                    progress?.Invoke(result.Pages, byPage.Count);
                }

                // Other pages may share a resources dictionary with a redrawn page, which would keep
                // its old pictures and drawings in the file. Each keeps only what it draws; a page whose
                // drawing can't be read is redrawn too, without boxes.
                if (byPage.Count > 0)
                    for (int i = 0; i < doc.PageCount; i++)
                    {
                        if (byPage.ContainsKey(i)) continue;
                        if (!KeepOnlyUsedResources(doc, doc.Pages[i]) && SharesResources(doc.Pages[i], oldResources))
                        {
                            RedrawPage(doc, i, new List<Rect>(), render, options, droppedWidgets, oldResources);
                            result.Pages++;
                        }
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
                    // The XMP copy of the properties too.
                    if (Resolve(catalog.Elements["/Metadata"]) is PdfDictionary xmp && xmp.Stream != null
                        && ContainsAny(SafeText(xmp), texts)) catalog.Elements.Remove("/Metadata");
                }

                // Put the page turns back.
                foreach (var kv in _rotations) if (kv.Key < doc.PageCount) doc.Pages[kv.Key].Rotate = kv.Value;
                doc.Save(dst);
            }

            result.Problem = Check(dst, byPage.Keys, texts, everywhere);
            result.Checked = result.Problem is null;
            return result;
        }

        private void RedrawPage(PdfDocument doc, int index, List<Rect> boxes, RenderPage render, RedactOptions options,
                                HashSet<PdfDictionary> droppedWidgets, HashSet<PdfDictionary> oldResources)
        {
            var page = doc.Pages[index];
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
            if (cw <= 0 || ch <= 0) throw new InvalidOperationException($"Page {index + 1} has no visible area.");

            double scale = options.Dpi / 72.0;
            // Cap very large pages so the picture stays a sensible size.
            double maxSide = Math.Max(cw, ch) * scale;
            if (maxSide > 7000) scale *= 7000 / maxSide;
            int w = Math.Max(1, (int)Math.Round(cw * scale)), h = Math.Max(1, (int)Math.Round(ch * scale));
            var bgra = render(WorkingPath, index, w, h)
                       ?? throw new InvalidOperationException($"Page {index + 1} couldn't be drawn.");
            if (bgra.Length < w * h * 4) throw new InvalidOperationException($"Page {index + 1} was drawn at the wrong size.");
            var (image, isJpeg) = BurnAndEncode(bgra, w, h, boxes);

            // Remember the form widgets on this page: their fields go from the form too.
            if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                foreach (var item in annots.Elements)
                    if (Resolve(item) is PdfDictionary a) droppedWidgets.Add(a);
            if (Resolve(page.Elements["/Resources"]) is PdfDictionary oldRes)
            {
                oldResources.Add(oldRes);
                if (Resolve(oldRes.Elements["/XObject"]) is PdfDictionary oldX)
                {
                    oldResources.Add(oldX);
                    // The pictures and drawings themselves: a copied dictionary can still point at them.
                    foreach (var key in oldX.Elements.Keys)
                        if (Resolve(oldX.Elements[key]) is PdfDictionary x) oldResources.Add(x);
                }
            }

            // Everything the page had goes: its drawing, resources, comments and extras.
            var userUnit = page.Elements["/UserUnit"];
            foreach (var key in page.Elements.Keys.ToList())
                if (key != "/Type" && key != "/Parent") page.Elements.Remove(key);
            page.Elements["/MediaBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(cw), new PdfReal(ch));
            page.Elements["/CropBox"] = new PdfArray(doc, new PdfReal(0), new PdfReal(0), new PdfReal(cw), new PdfReal(ch));
            if (userUnit != null) page.Elements["/UserUnit"] = userUnit;

            // The new drawing: one picture filling the page. Written directly, so nothing of the old
            // page can come along.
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
        }

        // Gives the page its own resources with only the pictures and drawings it uses. False when its
        // drawing couldn't be read (then nothing is changed).
        private static bool KeepOnlyUsedResources(PdfDocument doc, PdfPage page)
        {
            if (Resolve(page.Elements["/Resources"]) is not PdfDictionary res) return true;
            if (Resolve(res.Elements["/XObject"]) is not PdfDictionary xo) return true;
            var used = new HashSet<string>(StringComparer.Ordinal);
            try { CollectDo(ContentReader.ReadContent(page), used); }
            catch { return false; }
            var own = new PdfDictionary(doc);
            foreach (var key in res.Elements.Keys) if (key != "/XObject") own.Elements[key] = res.Elements[key];
            // Old files let a drawing without resources of its own use the page's; leave those pages be.
            foreach (var key in used)
                if (Resolve(xo.Elements[key]) is PdfDictionary f && Name(f, "/Subtype") == "/Form" && !f.Elements.ContainsKey("/Resources"))
                    return false;
            var ownX = new PdfDictionary(doc);
            foreach (var key in xo.Elements.Keys) if (used.Contains(key)) ownX.Elements[key] = xo.Elements[key];
            own.Elements["/XObject"] = ownX;
            page.Elements["/Resources"] = own;
            return true;
        }

        private static void CollectDo(CSequence seq, HashSet<string> used)
        {
            foreach (var item in seq)
            {
                if (item is COperator op)
                {
                    if (op.OpCode.OpCodeName == OpCodeName.Do && op.Operands.Count > 0 && op.Operands[0] is CName n) used.Add(n.Name);
                    else if (op.Operands.Count > 0) CollectDo(op.Operands, used);
                }
                else if (item is CSequence inner) CollectDo(inner, used);
            }
        }

        private static bool SharesResources(PdfPage page, HashSet<PdfDictionary> oldResources)
        {
            if (Resolve(page.Elements["/Resources"]) is not PdfDictionary res) return false;
            if (oldResources.Contains(res)) return true;
            if (Resolve(res.Elements["/XObject"]) is not PdfDictionary xo) return false;
            if (oldResources.Contains(xo)) return true;
            foreach (var key in xo.Elements.Keys)
                if (Resolve(xo.Elements[key]) is PdfDictionary x && oldResources.Contains(x)) return true;
            return false;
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
                    if (Resolve(item) is PdfDictionary a && Name(a, "/Subtype") != "/Widget" && (Quotes(a, texts) || DrawsAny(a, texts)))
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

        // A string, or an array of them (choice fields), holding a removed word.
        private static bool HoldsAny(PdfItem? item, List<string> texts)
        {
            if (item is PdfString s) return ContainsAny(s.Value, texts);
            if (item is PdfArray arr)
                foreach (var e in arr.Elements)
                    if (HoldsAny(Resolve(e), texts)) return true;
            return false;
        }

        // An annotation whose drawn look (a stamp, a text box) writes a removed word.
        private static bool DrawsAny(PdfDictionary a, List<string> texts)
        {
            if (Resolve(a.Elements["/AP"]) is not PdfDictionary ap) return false;
            foreach (var key in ap.Elements.Keys)
            {
                var v = Resolve(ap.Elements[key]);
                if (v is PdfDictionary d && d.Stream != null && ContainsAny(DrawnText(d), texts)) return true;
                if (v is PdfDictionary states && states.Stream == null)
                    foreach (var k2 in states.Elements.Keys)
                        if (Resolve(states.Elements[k2]) is PdfDictionary sd && sd.Stream != null && ContainsAny(DrawnText(sd), texts)) return true;
            }
            return false;
        }

        // The text strings a drawing writes (Tj, TJ, ' and " operands), joined. Empty when unreadable.
        private static string DrawnText(PdfDictionary stream)
        {
            try
            {
                var bytes = stream.Stream.UnfilteredValue;
                if (bytes is null) return "";
                var sb = new System.Text.StringBuilder();
                CollectStrings(ContentReader.ReadContent(bytes), sb);
                return sb.ToString();
            }
            catch { return ""; }
        }

        private static void CollectStrings(CSequence seq, System.Text.StringBuilder sb)
        {
            foreach (var item in seq)
            {
                if (item is CString cs) sb.Append(cs.Value).Append('\n');
                else if (item is COperator op) CollectStrings(op.Operands, sb);
                else if (item is CSequence inner) CollectStrings(inner, sb);
            }
        }

        private static bool Quotes(PdfDictionary a, List<string> texts)
        {
            foreach (var k in new[] { "/Contents", "/RC", "/T", "/Subj", "/TU" })
                if (Resolve(a.Elements[k]) is PdfString s && ContainsAny(s.Value, texts)) return true;
            // A link to a removed address (mailto:, a web page).
            if (Resolve(a.Elements["/A"]) is PdfDictionary act && Resolve(act.Elements["/URI"]) is PdfString uri && ContainsAny(uri.Value, texts)) return true;
            return false;
        }

        // Form fields whose boxes were on a redrawn page leave the form, and any field whose value
        // holds a removed word loses the value.
        private static void CleanForm(PdfDocument doc, HashSet<PdfDictionary> droppedWidgets, List<string> texts)
        {
            if (doc.Internals.Catalog.Elements.GetDictionary("/AcroForm") is not { } acro) return;
            acro.Elements.Remove("/XFA");   // a second copy of the form and its values
            var removed = new HashSet<PdfDictionary>(droppedWidgets);
            if (Resolve(acro.Elements["/Fields"]) is PdfArray fields) Prune(fields, removed, texts, 0);
            // The calculation order list would otherwise keep removed fields (and their drawn values) alive.
            if (Resolve(acro.Elements["/CO"]) is PdfArray co)
                for (int i = co.Elements.Count - 1; i >= 0; i--)
                    if (Resolve(co.Elements[i]) is PdfDictionary f && removed.Contains(f))
                        co.Elements.RemoveAt(i);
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
                    if (kids.Elements.Count == 0) { dropped.Add(f); ClearValue(f); arr.Elements.RemoveAt(i); continue; }
                }
                bool cleared = false;
                foreach (var k in new[] { "/V", "/DV", "/Opt" })
                    if (HoldsAny(Resolve(f.Elements[k]), texts)) { f.Elements.Remove(k); cleared = true; }
                if (Resolve(f.Elements["/TU"]) is PdfString tu && ContainsAny(tu.Value, texts)) f.Elements.Remove("/TU");
                if (cleared)
                {
                    // The drawn value in its boxes goes too; viewers draw the field afresh, empty.
                    f.Elements.Remove("/AP");
                    if (Resolve(f.Elements["/Kids"]) is PdfArray ks)
                        foreach (var kid in ks.Elements) if (Resolve(kid) is PdfDictionary kd) kd.Elements.Remove("/AP");
                }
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
                if (Resolve(item.Elements["/A"]) is PdfDictionary act && Resolve(act.Elements["/URI"]) is PdfString uri && ContainsAny(uri.Value, texts))
                    item.Elements.Remove("/A");
                if (Resolve(item.Elements["/Next"]) is PdfDictionary next) stack.Push(next);
                if (Resolve(item.Elements["/First"]) is PdfDictionary child) stack.Push(child);
            }
        }

        // Reads the copy back: the redrawn pages must have no text at all, and no comment, bookmark
        // or property may still quote a removed word. Words of 4 letters or more removed everywhere
        // they were found are also looked for in every string, in the text every drawing writes, and
        // in XMP details. Returns null when all is well, or where something was left.
        private static string? Check(string dst, IEnumerable<int> redrawn, List<string> texts, List<string> everywhere)
        {
            try
            {
                using (var pig = PigDoc.Open(dst))
                    foreach (int p in redrawn)
                        if (p < pig.NumberOfPages && pig.GetPage(p + 1).Letters.Count > 0) return "Page";
                if (texts.Count == 0) return null;
                using var doc = PdfReader.Open(dst, PdfDocumentOpenMode.Import);
                foreach (var key in doc.Info.Elements.Keys)
                    if (Resolve(doc.Info.Elements[key]) is PdfString s && ContainsAny(s.Value, texts)) return "Properties";
                foreach (var page in doc.Pages)
                    if (Resolve(page.Elements["/Annots"]) is PdfArray annots)
                        foreach (var item in annots.Elements)
                            if (Resolve(item) is PdfDictionary a && Name(a, "/Subtype") != "/Widget" && Quotes(a, texts)) return "Comment";
                var words = everywhere.Where(w => w.Length >= 4).ToList();
                if (words.Count == 0) return null;
                foreach (var obj in doc.Internals.GetAllObjects())
                {
                    if (obj is PdfDictionary d)
                    {
                        if (IsFontOrColour(d)) continue;
                        if (StringsHold(d, words, 0)) return "Elsewhere";
                        if (d.Stream == null) continue;
                        if (Name(d, "/Type") == "/Metadata") { if (ContainsAny(SafeText(d), words)) return "Properties"; }
                        else if (Name(d, "/Subtype") == "/Form" && ContainsAny(DrawnText(d), words)) return "Elsewhere";
                    }
                    else if (obj is PdfArray arr && StringsHold(arr, words, 0)) return "Elsewhere";
                }
                foreach (var page in doc.Pages)
                    if (Resolve(page.Elements["/Contents"]) is { } c)
                        foreach (var cd in ContentParts(c))
                            if (ContainsAny(DrawnText(cd), words)) return "Page";
                return null;
            }
            catch { return "Unreadable"; }
        }

        private static IEnumerable<PdfDictionary> ContentParts(PdfItem c)
        {
            if (c is PdfDictionary d) yield return d;
            else if (c is PdfArray arr)
                foreach (var e in arr.Elements) if (Resolve(e) is PdfDictionary pd) yield return pd;
        }

        // Strings held directly or in nested direct dictionaries and arrays. Field names (/T) are skipped.
        private static bool StringsHold(PdfItem item, List<string> words, int depth)
        {
            if (depth > 16) return false;
            if (item is PdfDictionary d)
            {
                foreach (var key in d.Elements.Keys)
                {
                    if (key == "/T") continue;
                    var v = d.Elements[key];
                    if (v is PdfString s && ContainsAny(s.Value, words)) return true;
                    if ((v is PdfDictionary || v is PdfArray) && StringsHold(v, words, depth + 1)) return true;
                }
            }
            else if (item is PdfArray arr)
                foreach (var v in arr.Elements)
                {
                    if (v is PdfString s && ContainsAny(s.Value, words)) return true;
                    if ((v is PdfDictionary || v is PdfArray) && StringsHold(v, words, depth + 1)) return true;
                }
            return false;
        }

        private static bool IsFontOrColour(PdfDictionary d)
        {
            string type = Name(d, "/Type");
            return type == "/Font" || type == "/FontDescriptor" || d.Elements.ContainsKey("/Registry")
                || d.Elements.ContainsKey("/N") && d.Stream != null || IsPictureOrFont(d);
        }

        private static bool IsPictureOrFont(PdfDictionary d)
        {
            string sub = Name(d, "/Subtype");
            return sub == "/Image" || sub == "/Type1C" || sub == "/CIDFontType0C" || sub == "/OpenType"
                || d.Elements.ContainsKey("/Length1") || d.Elements.ContainsKey("/Length2") || d.Elements.ContainsKey("/Length3");
        }

        // A stream's decoded bytes as Latin-1 text, or "" when it can't be decoded.
        private static string SafeText(PdfDictionary d)
        {
            try
            {
                var bytes = d.Stream.UnfilteredValue;
                return bytes is null ? "" : System.Text.Encoding.GetEncoding(28591).GetString(bytes);
            }
            catch { return ""; }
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

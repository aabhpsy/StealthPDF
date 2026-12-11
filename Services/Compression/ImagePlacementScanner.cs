using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;

namespace StealthPDF.Services.Compression
{
    /// <summary>
    /// Finds every image XObject that a page actually paints and the resolution it is painted at.
    ///
    /// The page's content stream is walked with a graphics-state stack (q / Q / cm), following
    /// form XObjects (with their /Matrix) recursively, so each <c>Do</c> of an image is seen with the
    /// exact transform in force. The image's unit square is mapped by that transform, so the
    /// transform's two column vectors are the painted lengths of the image's x and y axes in
    /// points. That stays exact under rotation and skew, where pairing a bounding box with pixel
    /// counts would swap the axes of an image painted at 90 degrees.
    ///
    /// Nothing is decoded here: this pass only reads content streams and dictionaries, so pages
    /// without images cost almost nothing.
    /// </summary>
    internal static class ImagePlacementScanner
    {
        /// <summary>Guards against form XObjects that (directly or indirectly) paint themselves.</summary>
        private const int MaxFormDepth = 12;

        /// <summary>
        /// Adds this page's image placements to <paramref name="found"/>: for each image dictionary,
        /// the highest effective DPI it is painted at anywhere seen so far.
        /// </summary>
        public static void ScanPage(PdfPage page, Dictionary<PdfDictionary, ImageUse> found, int pageIndex)
        {
            var resources = page.Elements.GetDictionary("/Resources");
            if (resources == null || !HasAnyXObject(resources)) return;   // text/vector-only page

            CSequence content;
            try
            {
                // Read the bytes ourselves: ContentReader.ReadContent(PdfPage) merges and re-encodes
                // the page's content streams in place, and this pass must not change the document.
                byte[]? bytes = ReadPageContent(page);
                if (bytes == null || bytes.Length == 0) return;
                content = ContentReader.ReadContent(bytes);
            }
            catch { return; }   // unreadable content: leave the page's images alone

            Walk(content, resources, Matrix.Identity, found, pageIndex, depth: 0,
                 visiting: new HashSet<PdfDictionary>(IdentityComparer.Instance));
        }

        /// <summary>The page's content, with multiple /Contents streams joined as the spec says.</summary>
        private static byte[]? ReadPageContent(PdfPage page)
        {
            PdfItem? contents = page.Elements["/Contents"];
            if (contents is PdfReference r) contents = r.Value;
            if (contents is PdfDictionary single) return single.Stream?.UnfilteredValue;
            if (contents is not PdfArray parts) return null;

            using var ms = new System.IO.MemoryStream();
            foreach (PdfItem part in parts.Elements)
            {
                PdfItem? item = part is PdfReference pr ? pr.Value : part;
                if (item is not PdfDictionary d || d.Stream == null) continue;
                byte[] b = d.Stream.UnfilteredValue;
                ms.Write(b, 0, b.Length);
                ms.WriteByte((byte)'\n');   // streams may split between tokens, never inside one
            }
            return ms.ToArray();
        }

        private static bool HasAnyXObject(PdfDictionary resources)
        {
            var xobjects = resources.Elements.GetDictionary("/XObject");
            return xobjects != null && xobjects.Elements.Count > 0;
        }

        private static void Walk(CSequence ops, PdfDictionary resources, Matrix baseCtm,
            Dictionary<PdfDictionary, ImageUse> found, int pageIndex, int depth, HashSet<PdfDictionary> visiting)
        {
            var stack = new Stack<Matrix>();
            Matrix ctm = baseCtm;

            foreach (CObject obj in ops)
            {
                if (obj is not COperator op) continue;
                switch (op.OpCode.OpCodeName)
                {
                    case OpCodeName.q:
                        stack.Push(ctm);
                        break;
                    case OpCodeName.Q:
                        if (stack.Count > 0) ctm = stack.Pop();
                        break;
                    case OpCodeName.cm:
                        if (op.Operands.Count == 6 && TryNumbers(op.Operands, out double[] m))
                            ctm = new Matrix(m[0], m[1], m[2], m[3], m[4], m[5]).Multiply(ctm);
                        break;
                    case OpCodeName.Do:
                        if (op.Operands.Count == 1 && op.Operands[0] is CName name)
                            PaintXObject(name.Name, resources, ctm, found, pageIndex, depth, visiting);
                        break;
                }
            }
        }

        private static void PaintXObject(string name, PdfDictionary resources, Matrix ctm,
            Dictionary<PdfDictionary, ImageUse> found, int pageIndex, int depth, HashSet<PdfDictionary> visiting)
        {
            var xobjects = resources.Elements.GetDictionary("/XObject");
            if (xobjects == null) return;
            if (xobjects.Elements[name] is not PdfReference reference) return;   // XObjects are always indirect
            if (reference.Value is not PdfDictionary xobj || xobj.Stream == null) return;

            string subtype = xobj.Elements.GetName("/Subtype");
            if (subtype == "/Image")
            {
                int px = xobj.Elements.GetInteger("/Width");
                int py = xobj.Elements.GetInteger("/Height");
                double wPt = Math.Sqrt(ctm.A * ctm.A + ctm.B * ctm.B);
                double hPt = Math.Sqrt(ctm.C * ctm.C + ctm.D * ctm.D);
                if (px <= 0 || py <= 0 || wPt <= 1e-6 || hPt <= 1e-6) return;
                double dpi = Math.Max(72.0 * px / wPt, 72.0 * py / hPt);

                if (found.TryGetValue(xobj, out ImageUse? use))
                    use.MaxDpi = Math.Max(use.MaxDpi, dpi);
                else
                    found[xobj] = new ImageUse(dpi, pageIndex);
            }
            else if (subtype == "/Form")
            {
                if (depth >= MaxFormDepth || !visiting.Add(xobj)) return;
                try
                {
                    Matrix formMatrix = Matrix.Identity;
                    var arr = xobj.Elements.GetArray("/Matrix");
                    if (arr != null && arr.Elements.Count == 6 && TryNumbers(arr, out double[] fm))
                        formMatrix = new Matrix(fm[0], fm[1], fm[2], fm[3], fm[4], fm[5]);

                    // A form without its own /Resources uses the resources of whoever paints it.
                    var formResources = xobj.Elements.GetDictionary("/Resources") ?? resources;
                    if (!HasAnyXObject(formResources)) return;

                    byte[]? bytes = xobj.Stream.UnfilteredValue;
                    if (bytes == null || bytes.Length == 0) return;
                    CSequence content = ContentReader.ReadContent(bytes);
                    Walk(content, formResources, formMatrix.Multiply(ctm), found, pageIndex, depth + 1, visiting);
                }
                catch
                {
                    // A broken form only means we can't see its images; they stay untouched.
                }
                finally
                {
                    visiting.Remove(xobj);
                }
            }
        }

        private static bool TryNumbers(CSequence operands, out double[] values)
        {
            values = new double[operands.Count];
            for (int i = 0; i < operands.Count; i++)
            {
                switch (operands[i])
                {
                    case CInteger ci: values[i] = ci.Value; break;
                    case CReal cr: values[i] = cr.Value; break;
                    default: return false;
                }
            }
            return true;
        }

        private static bool TryNumbers(PdfArray arr, out double[] values)
        {
            values = new double[arr.Elements.Count];
            for (int i = 0; i < arr.Elements.Count; i++)
            {
                PdfItem item = arr.Elements[i];
                if (item is PdfReference r) item = r.Value;
                switch (item)
                {
                    case PdfInteger pi: values[i] = pi.Value; break;
                    case PdfReal pr: values[i] = pr.Value; break;
                    case PdfLongInteger pl: values[i] = pl.Value; break;
                    default: return false;
                }
            }
            return true;
        }

        /// <summary>PDF transformation matrix [a b c d e f] (row-vector convention).</summary>
        internal readonly struct Matrix
        {
            public Matrix(double a, double b, double c, double d, double e, double f)
            {
                A = a; B = b; C = c; D = d; E = e; F = f;
            }

            public double A { get; }
            public double B { get; }
            public double C { get; }
            public double D { get; }
            public double E { get; }
            public double F { get; }

            public static Matrix Identity => new(1, 0, 0, 1, 0, 0);

            /// <summary>this x other: apply this first, then other (the order <c>cm</c> uses).</summary>
            public Matrix Multiply(Matrix o) => new(
                A * o.A + B * o.C,
                A * o.B + B * o.D,
                C * o.A + D * o.C,
                C * o.B + D * o.D,
                E * o.A + F * o.C + o.E,
                E * o.B + F * o.D + o.F);
        }

        /// <summary>Reference identity: two different image objects may have equal dictionaries.</summary>
        internal sealed class IdentityComparer : IEqualityComparer<PdfDictionary>
        {
            public static readonly IdentityComparer Instance = new();
            public bool Equals(PdfDictionary? x, PdfDictionary? y) => ReferenceEquals(x, y);
            public int GetHashCode(PdfDictionary obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }

    /// <summary>Where an image is used: its highest painted DPI and the first page it appears on.</summary>
    internal sealed class ImageUse
    {
        public ImageUse(double maxDpi, int firstPage)
        {
            MaxDpi = maxDpi;
            FirstPage = firstPage;
        }

        public double MaxDpi { get; set; }
        public int FirstPage { get; }
    }
}

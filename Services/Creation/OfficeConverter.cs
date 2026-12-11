using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace StealthPDF.Services.Creation
{
    /// <summary>
    /// Turns Word, Excel, PowerPoint, OpenDocument, RTF and HTML files into PDF using software that is
    /// already on the computer: Microsoft Office if it is installed, otherwise the free LibreOffice.
    /// Nothing is uploaded and nothing is installed. Each call runs on its own STA thread because
    /// Office's COM objects expect one.
    /// </summary>
    internal static class OfficeConverter
    {
        private static readonly string[] WordExt  = [".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".odt", ".htm", ".html", ".wps"];
        private static readonly string[] ExcelExt = [".xls", ".xlsx", ".xlsm", ".xlsb", ".ods"];
        private static readonly string[] SlideExt = [".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp"];

        public static bool Handles(string path) => KindOf(path) != Kind.None;

        public static bool AnyConverterAvailable() => OfficeApp(Kind.Word) || OfficeApp(Kind.Excel) || OfficeApp(Kind.Slides) || FindLibreOffice() != null;

        private enum Kind { None, Word, Excel, Slides }

        private static Kind KindOf(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (WordExt.Contains(ext)) return Kind.Word;
            if (ExcelExt.Contains(ext)) return Kind.Excel;
            if (SlideExt.Contains(ext)) return Kind.Slides;
            return Kind.None;
        }

        /// <summary>
        /// Converts <paramref name="source"/> to a PDF at <paramref name="pdfPath"/>. Returns null on success,
        /// or a short reason the caller can show.
        /// </summary>
        public static string? Convert(string source, string pdfPath, CancellationToken ct)
        {
            var kind = KindOf(source);
            if (kind == Kind.None) return "not a document type StealthPDF can convert";
            bool openDocument = source.EndsWith(".odt", StringComparison.OrdinalIgnoreCase) ||
                                source.EndsWith(".ods", StringComparison.OrdinalIgnoreCase) ||
                                source.EndsWith(".odp", StringComparison.OrdinalIgnoreCase);

            string? lastError = null;
            // OpenDocument files look best in LibreOffice; Microsoft formats in Microsoft Office.
            var order = openDocument ? new[] { false, true } : new[] { true, false };
            foreach (bool useOffice in order)
            {
                ct.ThrowIfCancellationRequested();
                if (useOffice)
                {
                    if (!OfficeApp(kind)) continue;
                    lastError = RunSta(() => ConvertWithOffice(kind, source, pdfPath), TimeSpan.FromMinutes(3));
                }
                else
                {
                    string? soffice = FindLibreOffice();
                    if (soffice == null) continue;
                    lastError = ConvertWithLibreOffice(soffice, source, pdfPath, ct);
                }
                if (lastError == null && File.Exists(pdfPath) && new FileInfo(pdfPath).Length > 0) return null;
            }
            return lastError ?? "NO_CONVERTER";
        }

        // ── Microsoft Office ──────────────────────────────────────────────────────────────────
        private static string ProgId(Kind k) => k switch { Kind.Word => "Word.Application", Kind.Excel => "Excel.Application", _ => "PowerPoint.Application" };

        private static bool OfficeApp(Kind k)
        {
            try { return Type.GetTypeFromProgID(ProgId(k)) != null; } catch { return false; }
        }

        // A password nobody uses: an unprotected file ignores it, a protected one fails at once
        // instead of showing a password prompt on a hidden window.
        private const string NoPassword = "\u0001stealthpdf";

        private static void ConvertWithOffice(Kind kind, string source, string pdfPath)
        {
            object? app = null, doc = null;
            bool quit = false, closed = false;
            try
            {
                app = Activator.CreateInstance(Type.GetTypeFromProgID(ProgId(kind))!);
                dynamic a = app!;
                // PowerPoint (and sometimes Word or Excel) hands back the copy the user already has open.
                // Then we leave its windows alone and only close the file we opened.
                switch (kind)
                {
                    case Kind.Word:
                        quit = a.Documents.Count == 0;
                        if (quit) { a.Visible = false; a.DisplayAlerts = 0; }   // wdAlertsNone
                        doc = a.Documents.Open(source, ConfirmConversions: false, ReadOnly: true, AddToRecentFiles: false,
                                               PasswordDocument: NoPassword, Visible: false);
                        ((dynamic)doc!).ExportAsFixedFormat(pdfPath, 17);   // wdExportFormatPDF
                        ((dynamic)doc).Close(0); closed = true; // wdDoNotSaveChanges
                        quit = quit && a.Documents.Count == 0;
                        break;
                    case Kind.Excel:
                        quit = a.Workbooks.Count == 0;
                        if (quit) { a.Visible = false; a.DisplayAlerts = false; }
                        doc = a.Workbooks.Open(source, UpdateLinks: 0, ReadOnly: true, Password: NoPassword, AddToMru: false);
                        ((dynamic)doc!).ExportAsFixedFormat(0, pdfPath);   // xlTypePDF
                        ((dynamic)doc).Close(false); closed = true;
                        quit = quit && a.Workbooks.Count == 0;
                        break;
                    default:
                        quit = a.Presentations.Count == 0;
                        doc = a.Presentations.Open(source, ReadOnly: -1, Untitled: 0, WithWindow: 0);
                        ((dynamic)doc!).SaveAs(pdfPath, 32);               // ppSaveAsPDF
                        ((dynamic)doc).Close(); closed = true;
                        quit = quit && a.Presentations.Count == 0;
                        break;
                }
            }
            finally
            {
                // If something failed with the file still open, close it without saving.
                if (doc != null && !closed)
                    try { if (kind == Kind.Word) ((dynamic)doc).Close(0); else if (kind == Kind.Excel) ((dynamic)doc).Close(false); else ((dynamic)doc).Close(); } catch { }
                try { if (app != null && quit) ((dynamic)app).Quit(); } catch { }
                Release(doc);
                Release(app);
            }
        }

        private static void Release(object? o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch { }
        }

        private static string? RunSta(Action work, TimeSpan timeout)
        {
            string? error = null;
            var t = new Thread(() =>
            {
                try { work(); }
                catch (Exception ex) { error = (ex.InnerException ?? ex).Message; }
            }) { IsBackground = true, Name = "StealthPDF office convert" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            if (!t.Join(timeout)) return "the conversion took too long";
            return error;
        }

        // ── LibreOffice ───────────────────────────────────────────────────────────────────────
        internal static string? FindLibreOffice()
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string p = Path.Combine(root, "LibreOffice", "program", "soffice.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        private static string? ConvertWithLibreOffice(string soffice, string source, string pdfPath, CancellationToken ct)
        {
            // Its own profile folder, so a LibreOffice window the user already has open doesn't swallow the job.
            string work = Path.Combine(Path.GetTempPath(), "StealthPDF-lo-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(work);
            try
            {
                string profile = new Uri(Path.Combine(work, "profile")).AbsoluteUri;
                var psi = new ProcessStartInfo(soffice)
                {
                    Arguments = $"-env:UserInstallation={profile} --headless --norestore --convert-to pdf --outdir \"{work}\" \"{source}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi)!;
                proc.StandardOutput.ReadToEndAsync();
                proc.StandardError.ReadToEndAsync();
                var deadline = DateTime.UtcNow.AddMinutes(3);
                while (!proc.WaitForExit(250))
                {
                    if (ct.IsCancellationRequested || DateTime.UtcNow > deadline)
                    {
                        try { proc.Kill(); } catch { }
                        ct.ThrowIfCancellationRequested();
                        return "the conversion took too long";
                    }
                }
                string produced = Path.Combine(work, Path.GetFileNameWithoutExtension(source) + ".pdf");
                if (!File.Exists(produced)) return "LibreOffice could not open the file";
                File.Copy(produced, pdfPath, overwrite: true);
                return null;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }
    }
}

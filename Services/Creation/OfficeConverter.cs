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
        // HTML is left out on purpose: Word and LibreOffice would fetch its online pictures and styles.
        private static readonly string[] WordExt  = [".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".odt", ".wps"];
        private static readonly string[] ExcelExt = [".xls", ".xlsx", ".xlsm", ".xlsb", ".ods"];
        private static readonly string[] SlideExt = [".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp"];

        public static bool Handles(string path) => KindOf(path) != Kind.None;

        /// <summary>Reasons <see cref="Convert"/> returns that the caller turns into friendly text.</summary>
        public const string NoConverter = "NO_CONVERTER", TookTooLong = "TIMEOUT", LibreOfficeFailed = "LO_FAILED";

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
            if (kind == Kind.None) return NoConverter;
            bool openDocument = source.EndsWith(".odt", StringComparison.OrdinalIgnoreCase) ||
                                source.EndsWith(".ods", StringComparison.OrdinalIgnoreCase) ||
                                source.EndsWith(".odp", StringComparison.OrdinalIgnoreCase);

            // Office opens a temp copy, never the file itself: if the user has the same file open
            // in Word or PowerPoint, closing "our" copy can't throw away their unsaved changes.
            string work = Path.Combine(Path.GetTempPath(), "StealthPDF-src-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(work);
            try
            {
                string copy = Path.Combine(work, Path.GetFileName(source));
                File.Copy(source, copy);

                string? lastError = null;
                // OpenDocument files look best in LibreOffice; Microsoft formats in Microsoft Office.
                var order = openDocument ? new[] { false, true } : new[] { true, false };
                foreach (bool useOffice in order)
                {
                    ct.ThrowIfCancellationRequested();
                    if (useOffice)
                    {
                        if (!OfficeApp(kind)) continue;
                        lastError = RunOffice(kind, copy, pdfPath, ct);
                    }
                    else
                    {
                        string? soffice = FindLibreOffice();
                        if (soffice == null) continue;
                        lastError = ConvertWithLibreOffice(soffice, copy, pdfPath, work, ct);
                    }
                    if (lastError == null && File.Exists(pdfPath) && new FileInfo(pdfPath).Length > 0) return null;
                    if (lastError == TookTooLong) return lastError;   // a stuck file won't do better in the other program
                }
                return lastError ?? NoConverter;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        // ── Microsoft Office ──────────────────────────────────────────────────────────────────
        private static string ProgId(Kind k) => k switch { Kind.Word => "Word.Application", Kind.Excel => "Excel.Application", _ => "PowerPoint.Application" };
        private static string ExeName(Kind k) => k switch { Kind.Word => "WINWORD", Kind.Excel => "EXCEL", _ => "POWERPNT" };

        // Runs the Office conversion on its own STA thread. If it gets stuck (a hidden dialog,
        // a repair prompt) or the user cancels, any Office process this run started is stopped.
        private static string? RunOffice(Kind kind, string source, string pdfPath, CancellationToken ct)
        {
            var before = new System.Collections.Generic.HashSet<int>(Process.GetProcessesByName(ExeName(kind)).Select(p => p.Id));
            DateTime started = DateTime.Now;
            string? error = null;
            var t = new Thread(() =>
            {
                try { ConvertWithOffice(kind, source, pdfPath); }
                catch (Exception ex) { error = (ex.InnerException ?? ex).Message; }
                finally { GC.Collect(); GC.WaitForPendingFinalizers(); }   // lets Office exit once our COM objects are gone
            }) { IsBackground = true, Name = "StealthPDF office convert" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();

            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (!t.Join(250))
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow > deadline)
                {
                    foreach (var p in Process.GetProcessesByName(ExeName(kind)))
                        try { if (!before.Contains(p.Id) && p.StartTime >= started.AddSeconds(-2)) p.Kill(); } catch { }
                    ct.ThrowIfCancellationRequested();
                    return TookTooLong;
                }
            }
            return error;
        }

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
            bool quit = false, closed = false, hidden = false;
            object? oldSecurity = null;
            dynamic? a = null;
            try
            {
                app = Activator.CreateInstance(Type.GetTypeFromProgID(ProgId(kind))!);
                a = app!;
                // Macros in the file never run: automation would otherwise allow them without asking.
                try { oldSecurity = a.AutomationSecurity; a.AutomationSecurity = 3; } catch { }   // msoAutomationSecurityForceDisable

                // PowerPoint (and sometimes Word or Excel) hands back the copy the user already has open.
                // Then we leave its windows alone and only close the file we opened.
                switch (kind)
                {
                    case Kind.Word:
                        quit = a.Documents.Count == 0 && !a.Visible;
                        if (quit) { a.Visible = false; a.DisplayAlerts = 0; hidden = true; }   // wdAlertsNone
                        doc = a.Documents.Open(source, ConfirmConversions: false, ReadOnly: true, AddToRecentFiles: false,
                                               PasswordDocument: NoPassword, Visible: false, OpenAndRepair: false, NoEncodingDialog: true);
                        ((dynamic)doc!).ExportAsFixedFormat(pdfPath, 17);   // wdExportFormatPDF
                        ((dynamic)doc).Close(0); closed = true;            // wdDoNotSaveChanges
                        quit = quit && a.Documents.Count == 0;
                        break;
                    case Kind.Excel:
                        quit = a.Workbooks.Count == 0 && !a.Visible;
                        if (quit) { a.Visible = false; a.DisplayAlerts = false; hidden = true; }
                        doc = a.Workbooks.Open(source, UpdateLinks: 0, ReadOnly: true, Password: NoPassword, AddToMru: false);
                        ((dynamic)doc!).ExportAsFixedFormat(0, pdfPath);   // xlTypePDF
                        ((dynamic)doc).Close(false); closed = true;
                        quit = quit && a.Workbooks.Count == 0;
                        break;
                    default:
                        quit = a.Presentations.Count == 0 && a.Windows.Count == 0 && a.Visible == 0;
                        // "file::password::" makes a protected file fail at once instead of showing a hidden prompt.
                        doc = a.Presentations.Open(source + "::" + NoPassword + "::", ReadOnly: -1, Untitled: 0, WithWindow: 0);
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
                if (a != null)
                {
                    if (quit)
                        try { if (kind == Kind.Word) a.Quit(0); else a.Quit(); } catch { }
                    else
                    {
                        // Someone started using this copy meanwhile: give it back as we found it.
                        try { if (oldSecurity != null) a.AutomationSecurity = oldSecurity; } catch { }
                        if (hidden)
                            try { a.Visible = true; if (kind == Kind.Word) a.DisplayAlerts = -1; else a.DisplayAlerts = true; } catch { }
                    }
                }
                Release(doc);
                Release(app);
            }
        }

        private static void Release(object? o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch { }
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

        private static string? ConvertWithLibreOffice(string soffice, string source, string pdfPath, string work, CancellationToken ct)
        {
            // Its own profile folder, so a LibreOffice window the user already has open doesn't swallow the job.
            string outDir = Path.Combine(work, "out");
            Directory.CreateDirectory(outDir);
            string profile = new Uri(Path.Combine(work, "profile")).AbsoluteUri;
            var psi = new ProcessStartInfo(soffice)
            {
                Arguments = $"\"-env:UserInstallation={profile}\" --headless --norestore --nolockcheck --convert-to pdf --outdir \"{outDir}\" \"{source}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi)!;
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (!proc.WaitForExit(250))
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow > deadline)
                {
                    KillTree(proc.Id);
                    ct.ThrowIfCancellationRequested();
                    return TookTooLong;
                }
            }
            string produced = Path.Combine(outDir, Path.GetFileNameWithoutExtension(source) + ".pdf");
            if (!File.Exists(produced)) return LibreOfficeFailed;
            File.Copy(produced, pdfPath, overwrite: true);
            return null;
        }

        // soffice.exe starts soffice.bin, so stopping only the first leaves the second running.
        private static void KillTree(int pid)
        {
            try
            {
                using var k = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F") { UseShellExecute = false, CreateNoWindow = true });
                k?.WaitForExit(5000);
            }
            catch { }
        }
    }
}

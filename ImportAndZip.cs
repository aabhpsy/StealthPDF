using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace StealthPDF
{
    // Import images as a PDF, and compress the current PDF to a .zip. Kept in its own partial-class
    // file rather than the MainWindow monolith. User-facing strings go through Loc() (keys live in
    // Strings/*.xaml) so the feature is fully localized.
    public partial class MainWindow
    {
        // ----- Import images as a single PDF -------------------------------------------------

        private void ImportImages_Click(object sender, RoutedEventArgs e) => CreateFromFiles_Click(sender, e);

        // File > Create PDF from files. Pictures, PDFs, text files and (with Microsoft Office or
        // LibreOffice installed) Word, Excel, PowerPoint, OpenDocument, RTF and HTML files, combined
        // into one new unsaved PDF in name order.
        private void CreateFromFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title       = Loc("Str_Create_Title"),
                Filter      = $"{Loc("Str_Create_FilterAll")}|*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;{string.Join(";", TextExt.Concat(OfficeExtList).Select(x => "*" + x))}" +
                              $"|{Loc("Str_Filter_Images")}|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff" +
                              $"|{Loc("Str_Create_FilterDocs")}|{string.Join(";", OfficeExtList.Select(x => "*" + x))}" +
                              $"|{Loc("Str_Create_FilterText")}|{string.Join(";", TextExt.Select(x => "*" + x))}" +
                              $"|{Loc("Str_Filter_AllFiles")}|*.*",
                Multiselect = true
            };
            if (dlg.ShowDialog(this) != true) return;
            var files = dlg.FileNames.OrderBy(f => Path.GetFileName(f), StringComparer.CurrentCultureIgnoreCase).ToList();
            const int MaxCreateFiles = 50;
            if (files.Count > MaxCreateFiles)
            {
                var proceed = StealthDialog.Show(this, string.Format(Loc("Str_Drop_TooMany"), files.Count, MaxCreateFiles),
                    "StealthPDF", MessageBoxButton.OKCancel);
                if (proceed != MessageBoxResult.OK) return;
                files = files.GetRange(0, MaxCreateFiles);
            }
            if (files.Count == 1 && IsPdfPath(files[0])) { OpenInNewTab(files[0]); return; }
            BuildAndOpenCombined(files, new List<string>(), files.Count == 1 ? Path.GetFileNameWithoutExtension(files[0]) + ".pdf" : "Combined.pdf");
        }

        // Builds a PDF where each page is exactly one source image. Multi-frame TIFF/GIF expand to one
        // page per frame. Page size matches the image's physical size (pixels at its own DPI, 96 if the
        // image declares none). Returns a temp PDF path; the caller opens it and the user can Save As.
        private static string BuildPdfFromImages(string[] imagePaths)
        {
            using var pdf = new PdfDocument();
            foreach (var path in imagePaths) AddImagePagesFromFile(pdf, path);

            if (pdf.PageCount == 0)
                throw new InvalidOperationException(
                    Application.Current.TryFindResource("Str_Err_NoImages") as string ?? "No images could be read.");

            string outPath = Path.Combine(Path.GetTempPath(),
                $"Imported-{DateTime.Now:yyyyMMdd-HHmmss-fff}.pdf");
            pdf.Save(outPath);
            return outPath;
        }

        // Appends one page per image frame (multi-frame TIFF/GIF expand to one page per frame). Page
        // size matches the image's physical size at its own DPI (96 if it declares none).
        private static void AddImagePagesFromFile(PdfDocument pdf, string path)
        {
            using var img = System.Drawing.Image.FromFile(path);
            var dim = new System.Drawing.Imaging.FrameDimension(img.FrameDimensionsList[0]);
            int frameCount = Math.Max(1, img.GetFrameCount(dim));

            for (int f = 0; f < frameCount; f++)
            {
                img.SelectActiveFrame(dim, f);

                int wpx = img.Width, hpx = img.Height;
                double dpiX = img.HorizontalResolution > 0 ? img.HorizontalResolution : 96.0;
                double dpiY = img.VerticalResolution   > 0 ? img.VerticalResolution   : 96.0;
                double wPt = wpx * 72.0 / dpiX;
                double hPt = hpx * 72.0 / dpiY;

                // Copy the active frame to a fresh 32bpp bitmap, then encode PNG (XImage reads that).
                byte[] png;
                using (var frame = new System.Drawing.Bitmap(wpx, hpx,
                           System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = System.Drawing.Graphics.FromImage(frame))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, wpx, hpx);
                    }
                    using var ms = new MemoryStream();
                    frame.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    png = ms.ToArray();
                }

                var page = pdf.AddPage();
                page.Width  = wPt;   // XUnit implicitly treats a double as points
                page.Height = hPt;

                using var gfx  = XGraphics.FromPdfPage(page);
                using var xImg = XImage.FromStream(() => new MemoryStream(png));
                gfx.DrawImage(xImg, 0, 0, wPt, hPt);
            }
        }

        // ----- Drag/drop of folders, archives, and multiple files ----------------------------

        private static readonly string[] DropImageExt = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff"];
        private static bool IsPdfPath(string p)      => p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        private static bool IsImagePath(string p)    => DropImageExt.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        private static bool IsOpenablePath(string p) => IsPdfPath(p) || IsImagePath(p);

        // Files that become PDF pages by conversion rather than by opening.
        private static readonly string[] TextExt = [".txt", ".text", ".md", ".csv", ".tsv", ".log", ".json", ".xml", ".ini", ".cfg", ".yaml", ".yml", ".ps1", ".bat", ".cmd", ".cs", ".py", ".js", ".java", ".c", ".cpp", ".h", ".sql", ".sh"];
        private static readonly string[] OfficeExtList = [".doc", ".docx", ".docm", ".rtf", ".odt", ".wps", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ods", ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp"];
        private static bool IsTextPath(string p)        => TextExt.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        private static bool IsConvertiblePath(string p) => IsTextPath(p) || StealthPDF.Services.Creation.OfficeConverter.Handles(p);

        // Entry point for any file/folder/archive drop. Expands dropped folders (recursively) and .zip
        // archives, then opens the collected PDFs/images - asking merge-vs-separate when there's >1.
        private void OnPathsDropped(string[] paths)
        {
            if (paths == null || paths.Length == 0) return;

            var found    = new List<string>();
            var tempDirs = new List<string>();   // extracted-zip temp dirs we may need to clean up
            bool expanded = false;               // a folder or archive was opened
            try
            {
                foreach (var p in paths)
                {
                    if (Directory.Exists(p)) { expanded = true; CollectOpenable(p, found); }
                    else if (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        var dir = ExtractZipToTemp(p);
                        if (dir != null) { expanded = true; tempDirs.Add(dir); CollectOpenable(dir, found); }
                    }
                    else if (IsOpenablePath(p) || IsConvertiblePath(p)) found.Add(p);
                }
            }
            catch (Exception ex)
            {
                CleanupDirs(tempDirs);
                StealthDialog.Show(this, Loc("Str_Err_ImportFailed") + "\n" + ex.Message,
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (found.Count == 0)
            {
                CleanupDirs(tempDirs);
                SetStatus(Loc("Str_Drop_NothingOpenable"));
                return;
            }

            // Guard against a folder/archive holding a huge number of files: opening or merging them all
            // would exhaust memory. Cap to a sane maximum, opening only the first N (name-sorted) after asking.
            const int MaxDropFiles = 50;
            if (found.Count > MaxDropFiles)
            {
                var proceed = StealthDialog.Show(this,
                    string.Format(Loc("Str_Drop_TooMany"), found.Count, MaxDropFiles),
                    "StealthPDF", MessageBoxButton.OKCancel);
                if (proceed != MessageBoxResult.OK) { CleanupDirs(tempDirs); return; }
                found = found.GetRange(0, MaxDropFiles);
            }

            // A single dropped file (no folder/zip): open it directly, as before. Temp from a single-file
            // zip is kept for the session since the opened doc references it.
            if (!expanded && found.Count == 1) { OpenDropped(found[0]); return; }

            int choice = StealthDialog.ShowChoices(this,
                string.Format(Loc("Str_Drop_Prompt"), found.Count),
                [Loc("Str_Drop_Merge"), Loc("Str_Drop_Separate"), Loc("Str_Stamp_Cancel")],
                accentIndex: 0);

            if (choice == 0)
            {
                BuildAndOpenCombined(found, tempDirs, "Combined.pdf");   // async: builds on a background thread, then owns temp cleanup
            }
            else if (choice == 1)
            {
                OpenSeparately(found);     // opened docs may reference extracted files - keep temp for the session
            }
            else
            {
                CleanupDirs(tempDirs);     // cancelled
            }
        }

        private void OpenDropped(string path)
        {
            if (IsPdfPath(path)) OpenInNewTab(path);
            else if (IsConvertiblePath(path)) BuildAndOpenCombined([path], new List<string>(), Path.GetFileNameWithoutExtension(path) + ".pdf");
            else OpenImagesAsImportedTab([path], Path.GetFileName(path));
        }

        private async void OpenSeparately(List<string> found)
        {
            if (found.Count > 30)
            {
                var ok = StealthDialog.Show(this, string.Format(Loc("Str_Drop_ManyTabs"), found.Count),
                    "StealthPDF", MessageBoxButton.OKCancel);
                if (ok != MessageBoxResult.OK) return;
            }
            foreach (var f in found)
            {
                if (IsPdfPath(f)) OpenInNewTab(f);
                // One at a time: each conversion opens its own tab and must finish before the next starts.
                else if (IsConvertiblePath(f)) await BuildAndOpenCombinedAsync([f], new List<string>(), Path.GetFileNameWithoutExtension(f) + ".pdf");
                else OpenImagesAsImportedTab([f], Path.GetFileName(f));
            }
        }

        // Builds one PDF from the files (in order) off the UI thread and opens it as a new unsaved
        // tab. Files that couldn't be used are listed afterwards instead of silently dropped.
        private async void BuildAndOpenCombined(List<string> found, List<string> tempDirs, string displayName) =>
            await BuildAndOpenCombinedAsync(found, tempDirs, displayName);

        private async Task BuildAndOpenCombinedAsync(List<string> found, List<string> tempDirs, string displayName)
        {
            var target = BeginTabLoad(out var prev, out bool createdNew);
            bool converting = found.Any(IsConvertiblePath);
            var busy = ShowBusyOverlay(Loc(converting ? "Str_Create_Working" : "Str_Drop_Merging"));
            var ct = BeginCancellableOp("merge");   // Esc cancels; the busy overlay keeps the window draggable
            var skipped = new List<(string file, string reason)>();
            try
            {
                // Build off the UI thread so the window stays responsive (and movable) while it works.
                string? tempPath = await Task.Run(() => BuildCombinedPdf(found, ct, skipped));

                if (ct.IsCancellationRequested || tempPath == null)
                {
                    HideBusyOverlay(busy);
                    AbortTabLoad(target, prev, createdNew);
                    SetStatus(Loc("Str_Drop_MergeCancelled"));
                    return;
                }

                _doc = PdfReader.Open(tempPath, PdfDocumentOpenMode.Modify);
                FinishOpenFile(displayName, tempPath);
                _originalFile = null;   // unsaved -> Save routes to Save As
                MarkDirty(true);
                SetStatus(string.Format(Loc("Str_Create_Done"), found.Count - skipped.Count));
                CaptureSessionState(_active!);
                SetTool(_currentTool);
                RebuildTabStrip();
                HideBusyOverlay(busy);
                if (skipped.Count > 0) ShowSkipped(skipped, madePdf: true);
            }
            catch (Exception ex)
            {
                HideBusyOverlay(busy);
                AbortTabLoad(target, prev, createdNew);
                if (skipped.Count > 0) ShowSkipped(skipped, madePdf: false);
                else StealthDialog.Show(this, Loc("Str_Err_ImportFailed") + "\n" + ex.Message,
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                EndCancellableOp();
                CleanupDirs(tempDirs);
            }
        }

        private void ShowSkipped(List<(string file, string reason)> skipped, bool madePdf)
        {
            var lines = skipped.Take(12).Select(s => "\u2022 " + Path.GetFileName(s.file) + ": " + s.reason);
            string msg = Loc(madePdf ? "Str_Create_Skipped" : "Str_Create_NothingUsable") + "\n\n" + string.Join("\n", lines);
            if (skipped.Count > 12) msg += "\n" + string.Format(Loc("Str_Create_SkippedMore"), skipped.Count - 12);
            if (skipped.Any(s => s.reason == Loc("Str_Create_NeedsOffice"))) msg += "\n\n" + Loc("Str_Create_OfficeHelp");
            StealthDialog.Show(this, msg, Loc("Str_Create_Title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Opens the given image(s) as a single unsaved imported-PDF tab (same flow as Import Images).
        private void OpenImagesAsImportedTab(string[] images, string displayName)
        {
            var target = BeginTabLoad(out var prev, out bool createdNew);
            try
            {
                string tempPath = BuildPdfFromImages(images);
                _doc = PdfReader.Open(tempPath, PdfDocumentOpenMode.Modify);
                FinishOpenFile(displayName, tempPath);
                _originalFile = null;
                MarkDirty(true);
                CaptureSessionState(_active!);
                SetTool(_currentTool);
                RebuildTabStrip();
            }
            catch (Exception ex)
            {
                AbortTabLoad(target, prev, createdNew);
                StealthDialog.Show(this, Loc("Str_Err_ImportFailed") + "\n" + ex.Message,
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Builds one PDF from a mix of PDFs (pages imported in order), images (one page per frame),
        // text files (laid out as real text) and office documents (converted by Office or LibreOffice).
        // Anything that can't be used goes into skipped with a plain reason instead of stopping the rest.
        private static string? BuildCombinedPdf(List<string> files, CancellationToken ct, List<(string file, string reason)> skipped)
        {
            string R(string key, string fallback) => Application.Current?.Dispatcher.Invoke(() => Application.Current.TryFindResource(key) as string) ?? fallback;
            var pageSize = System.Globalization.RegionInfo.CurrentRegion.IsMetric ? PdfSharpCore.PageSize.A4 : PdfSharpCore.PageSize.Letter;
            using var outPdf = new PdfDocument();
            foreach (var f in files)
            {
                if (ct.IsCancellationRequested) return null;
                try
                {
                    if (IsPdfPath(f))
                    {
                        using var src = PdfReader.Open(f, PdfDocumentOpenMode.Import);
                        for (int i = 0; i < src.PageCount; i++) outPdf.AddPage(src.Pages[i]);
                    }
                    else if (IsImagePath(f))
                    {
                        AddImagePagesFromFile(outPdf, f);
                    }
                    else if (IsTextPath(f))
                    {
                        // About 4,000 pages of text. Anything bigger is a log or data dump, not a document.
                        if (new FileInfo(f).Length > 20L * 1024 * 1024) { skipped.Add((f, R("Str_Create_TooBig", "it's too big to lay out as text"))); continue; }
                        StealthPDF.Services.Creation.TextToPdf.AppendText(outPdf, StealthPDF.Services.Creation.TextToPdf.ReadText(f), pageSize, ct);
                    }
                    else if (StealthPDF.Services.Creation.OfficeConverter.Handles(f))
                    {
                        string tmp = Path.Combine(Path.GetTempPath(), "StealthPDF-conv-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".pdf");
                        try
                        {
                            string? err = StealthPDF.Services.Creation.OfficeConverter.Convert(f, tmp, ct);
                            if (err != null)
                            {
                                skipped.Add((f, err switch
                                {
                                    StealthPDF.Services.Creation.OfficeConverter.NoConverter => R("Str_Create_NeedsOffice", "needs Microsoft Office or LibreOffice"),
                                    StealthPDF.Services.Creation.OfficeConverter.TookTooLong => R("Str_Create_TooSlow", "it took too long to convert"),
                                    StealthPDF.Services.Creation.OfficeConverter.LibreOfficeFailed => R("Str_Create_LoFailed", "LibreOffice couldn't open it"),
                                    _ => err
                                }));
                                continue;
                            }
                            using var src = PdfReader.Open(tmp, PdfDocumentOpenMode.Import);
                            for (int i = 0; i < src.PageCount; i++) outPdf.AddPage(src.Pages[i]);
                        }
                        finally { try { File.Delete(tmp); } catch { } }
                    }
                    else skipped.Add((f, R("Str_Create_UnknownType", "StealthPDF can't turn this kind of file into a PDF")));
                }
                catch (OperationCanceledException) { return null; }
                catch (Exception) when (IsPdfPath(f))
                {
                    skipped.Add((f, R("Str_Create_Protected", "it is password protected or damaged")));
                }
                catch (Exception ex)
                {
                    skipped.Add((f, ex.Message));
                }
            }

            if (ct.IsCancellationRequested) return null;
            if (outPdf.PageCount == 0)
                throw new InvalidOperationException(R("Str_Create_NothingUsable", "None of these files could be turned into a PDF."));

            string outPath = Path.Combine(Path.GetTempPath(),
                $"Combined-{DateTime.Now:yyyyMMdd-HHmmss-fff}.pdf");
            outPdf.Save(outPath);
            return outPath;
        }

        // Recursively gathers the PDFs and images under a folder, in a stable name order.
        private static void CollectOpenable(string dir, List<string> found)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
            catch { return; }
            foreach (var f in files.Where(IsOpenablePath).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                found.Add(f);
        }

        private static string? ExtractZipToTemp(string zipPath)
        {
            string dir = Path.Combine(Path.GetTempPath(), "StealthPDF-zip-" + Guid.NewGuid().ToString("N")[..8]);
            try { Directory.CreateDirectory(dir); ZipFile.ExtractToDirectory(zipPath, dir); return dir; }
            catch { try { Directory.Delete(dir, true); } catch { } return null; }
        }

        private static void CleanupDirs(List<string> dirs)
        {
            foreach (var d in dirs) try { Directory.Delete(d, true); } catch { }
        }

        // ----- Zip copy, used by the Compress dialog's "Also save a .zip copy" ---------------

        // Writes sourcePdf into a zip next to it, off the UI thread. An existing zip is never
        // overwritten: "name.zip" becomes "name (2).zip" and so on. The zip is built under a temp
        // name and renamed at the end, so a failure leaves no half-written file. Returns the path
        // written, or null (after telling the user) when it couldn't.
        private async Task<string?> ZipNextToAsync(string sourcePdf, string zipPath, string entryName)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(zipPath)) ?? ".";
            string stem = Path.GetFileNameWithoutExtension(zipPath);
            string target = zipPath;
            for (int n = 2; File.Exists(target) && n < 1000; n++)
                target = Path.Combine(dir, $"{stem} ({n}).zip");
            string temp = Path.Combine(dir, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            try
            {
                await Task.Run(() =>
                {
                    using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                        zip.CreateEntryFromFile(sourcePdf, entryName, CompressionLevel.Optimal);
                    File.Move(temp, target);
                });
                return target;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                StealthDialog.Show(this, Loc("Str_Err_ZipFailed") + "\n" + ex.Message,
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
            if (bytes >= 1024)        return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }
}

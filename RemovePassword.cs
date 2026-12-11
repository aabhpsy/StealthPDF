using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;

namespace StealthPDF
{
    // ============================================================
    // Remove password
    // ============================================================
    //
    // Saves an unlocked COPY of a protected PDF, on this computer, so it can be printed or uploaded
    // to sites that refuse protected files, without handing the document to an online unlock site.
    // The original file is never changed.
    //
    // Two kinds of lock exist:
    //   1. Permission limits only ("owner password"): the file opens for anyone, but printing,
    //      copying or editing are switched off. StealthPDF opens these read-only, so _currentFile is
    //      still the protected file. PDFium's FPDF_REMOVE_SECURITY rewrites it without the lock.
    //   2. An open password: the user typed it when opening, and the open path already works from a
    //      decrypted temp copy, so _currentFile is NOT protected any more. That is why the check
    //      looks at the file on disk (_originalFile) as well: checking only _currentFile used to
    //      report "not encrypted" for exactly the files that were.
    public partial class MainWindow
    {
        private bool _unlockBusy;

        private async void RemovePassword_Click(object sender, RoutedEventArgs e)
        {
            if (_unlockBusy) return;   // a second click while a copy is being made would race on the same files
            if (_doc is null || _currentFile is null)
            {
                StealthDialog.Show(this, Loc("Str_Unlock_NoDoc"), "StealthPDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string? diskPath = _originalFile is { } o && File.Exists(o) ? o : null;
            bool diskLocked = diskPath is not null && PdfFileHasEncryption(diskPath);
            bool workLocked = PdfFileHasEncryption(_currentFile);
            if (!diskLocked && !workLocked)
            {
                StealthDialog.Show(this, Loc("Str_Unlock_None"), "StealthPDF",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // The protected file we may have to strip ourselves, and whether it needs a password to open.
            string lockedPath = workLocked ? _currentFile : diskPath!;
            bool needsOpenPassword = PdfiumNeedsOpenPassword(lockedPath);

            var confirm = StealthDialog.Show(this,
                Loc(needsOpenPassword ? "Str_Unlock_ConfirmPassword" : "Str_Unlock_ConfirmLimits"),
                Loc("Str_Unlock_Title"), MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.OK) return;

            var save = new SaveFileDialog
            {
                Filter = Loc("Str_Unlock_Filter"),
                Title  = Loc("Str_Unlock_Title"),
                FileName = System.IO.Path.GetFileNameWithoutExtension(_originalFile ?? _currentFile) + "-unlocked.pdf",
                CheckFileExists = false,
                CheckPathExists = true,
            };
            if (save.ShowDialog(this) != true) return;
            string destPath = save.FileName;
            if (SamePath(destPath, _originalFile) || SamePath(destPath, _currentFile))
            {
                StealthDialog.Show(this, Loc("Str_Unlock_PickOtherName"), "StealthPDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // When the working copy is already decrypted, start from the live document so changes
            // made in StealthPDF (filled form values and the like) carry over to the unlocked copy.
            string? snapshot = null;
            if (!workLocked)
            {
                try { snapshot = App.MakeTempFile("unlocksrc"); _doc.Save(snapshot); }
                catch { TryDelete(snapshot); snapshot = null; }
            }

            // Only ask for a password when there is no decrypted copy to work from.
            string? password = null;
            if (snapshot is null && needsOpenPassword)
            {
                password = PromptForPassword(lockedPath,
                    string.Format(Loc("Str_Unlock_AskPassword"), System.IO.Path.GetFileName(_originalFile ?? lockedPath)),
                    Loc("Str_Unlock_Continue"));
                if (password is null) return;
            }

            _unlockBusy = true;
            var busy = ShowBusyOverlay(Loc("Str_Unlock_Working"));
            // Written next to the destination under a unique name (so it never clobbers a file the user
            // has), checked, then swapped into place.
            string tmpOut = destPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".partial";
            try
            {
                bool ok = await Task.Run(() =>
                {
                    bool Done() => File.Exists(tmpOut) && !PdfFileHasEncryption(tmpOut);
                    if (snapshot is not null)
                    {
                        // Lossless rewrite through PDFium; a plain copy is fine if that isn't possible,
                        // since the snapshot is already unencrypted.
                        if (TryPdfiumStripEncryption(snapshot, tmpOut) && Done()) return true;
                        File.Copy(snapshot, tmpOut, overwrite: true);
                        if (Done()) return true;
                    }
                    // Strategy 1: PDFium REMOVE_SECURITY, a true, lossless strip of the lock.
                    if (TryPdfiumStripEncryption(lockedPath, tmpOut, password) && Done()) return true;
                    // Strategy 2: PdfSharp Import, copying the pages into a fresh document (loses forms
                    // and bookmarks, but keeps every page).
                    if (password is null) return TryImportRepairToPath(lockedPath, tmpOut) && Done();
                    using var src = PdfReader.Open(lockedPath, password, PdfDocumentOpenMode.Import);
                    using var copy = new PdfDocument();
                    foreach (var pg in src.Pages) copy.AddPage(pg);
                    copy.Save(tmpOut);
                    return Done();
                });

                if (!ok)
                {
                    StealthDialog.Show(this, Loc("Str_Unlock_Failed"), "StealthPDF",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                // The Save dialog already asked before replacing an existing file. Replace swaps it in one
                // step, so a failure can't leave the user with neither file.
                if (File.Exists(destPath))
                {
                    try { File.Replace(tmpOut, destPath, null); }
                    catch (IOException) { File.Copy(tmpOut, destPath, overwrite: true); }
                }
                else File.Move(tmpOut, destPath);

                SetStatus(string.Format(Loc("Str_Unlock_Done"), System.IO.Path.GetFileName(destPath)));
                // Offer to open the unlocked copy in a new tab so the user can keep working with a
                // version that allows printing and editing.
                var openIt = StealthDialog.Show(this,
                    string.Format(Loc("Str_Unlock_OpenNow"), destPath),
                    "StealthPDF", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (openIt == MessageBoxResult.Yes) OpenInNewTab(destPath);
            }
            catch (Exception ex)
            {
                string msg = IsWrongPassword(ex)
                    ? Loc("Str_Unlock_WrongPassword")
                    : Loc("Str_Unlock_Failed") + "\n\n" + ex.Message;
                StealthDialog.Show(this, msg, "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                HideBusyOverlay(busy);
                _unlockBusy = false;
                TryDelete(snapshot);
                TryDelete(tmpOut);
            }
        }

        private static void TryDelete(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static bool SamePath(string a, string? b)
        {
            if (string.IsNullOrEmpty(b)) return false;
            try { return string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
    }
}

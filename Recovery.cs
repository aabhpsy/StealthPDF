using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services;

namespace StealthPDF
{
    // Never losing work: a few seconds after the last edit, the open document and its not-yet-saved
    // markup are copied to the recovery folder (RecoveryStore). Saving, or choosing not to keep the
    // changes, deletes the copy. If StealthPDF crashes or Windows shuts it down, the next start offers
    // the changes back, each in its own tab, still unsaved, so they can be checked and saved.
    public partial class MainWindow
    {
        private DispatcherTimer? _recoveryTimer;
        private DateTime _recoveryDirtySince = DateTime.MinValue;
        private const int RecoveryQuietMs = 4000;    // write once edits pause this long
        private const int RecoveryMostSeconds = 20;  // and at least this often during a long run of edits

        // Called from MarkDirty.
        private void NoteRecoveryDirty(bool dirty)
        {
            if (!dirty)
            {
                _recoveryTimer?.Stop();
                _recoveryDirtySince = DateTime.MinValue;
                RecoveryStore.Delete(_active?.RecoveryId);
                return;
            }
            if (_recoveryTimer == null)
            {
                _recoveryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(RecoveryQuietMs) };
                _recoveryTimer.Tick += (_, _) => { _recoveryTimer!.Stop(); WriteRecoverySnapshot(); };
            }
            if (_recoveryDirtySince == DateTime.MinValue) _recoveryDirtySince = DateTime.UtcNow;
            if ((DateTime.UtcNow - _recoveryDirtySince).TotalSeconds >= RecoveryMostSeconds)
            {
                _recoveryTimer.Stop();
                WriteRecoverySnapshot();
                return;
            }
            _recoveryTimer.Stop();   // restart the quiet period
            _recoveryTimer.Start();
        }

        private void WriteRecoverySnapshot()
        {
            _recoveryDirtySince = DateTime.MinValue;
            if (_doc is null || !_isDirty || _active is null) return;
            string? tmp = null;
            try
            {
                CommitActiveTextBox();
                tmp = App.MakeTempFile("rcv");
                _doc.Save(tmp);
                string? original = _originalFile;
                // A working copy in our own temp folder is not the user's file.
                if (!string.IsNullOrEmpty(original) && original!.StartsWith(App.TempDir, StringComparison.OrdinalIgnoreCase)) original = null;
                var manifest = new RecoveryManifest
                {
                    Id = _active.RecoveryId,
                    OriginalFile = original,
                    DisplayName = FileNameLabel.Text ?? "",
                    SavedUtc = DateTime.UtcNow,
                    Page = Math.Max(0, PageList.SelectedIndex),
                    PageRotations = new Dictionary<int, int>(_pageRotations),
                    ProcessId = System.Diagnostics.Process.GetCurrentProcess().Id,
                };
                RecoveryStore.Write(manifest, tmp, _annotations);
            }
            catch
            {
                // Best effort: a failed copy must never get in the way of editing.
            }
            finally
            {
                if (tmp != null) { try { File.Delete(tmp); } catch { } }
            }
        }

        // When the app closes normally (changes saved or knowingly discarded), nothing needs recovering.
        private void ForgetAllRecovery()
        {
            _recoveryTimer?.Stop();
            foreach (var s in _sessions) RecoveryStore.Delete(s.RecoveryId);
            RecoveryStore.Delete(_active?.RecoveryId);
        }

        // At start: offer back whatever a crashed or killed run left.
        private void OfferRecovery()
        {
            List<RecoveryEntry> entries;
            try { entries = RecoveryStore.FindLeftBehind(); } catch { return; }
            if (entries.Count == 0) return;

            string names = string.Join(", ", entries.Take(3).Select(e => e.Manifest.DisplayName.Length > 0 ? e.Manifest.DisplayName : "Untitled"));
            if (entries.Count > 3) names += string.Format(Loc("Str_Recover_AndMore"), entries.Count - 3);
            var choice = StealthDialog.Show(this, string.Format(Loc("Str_Recover_Prompt"), names),
                Loc("Str_Recover_Title"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel || choice == MessageBoxResult.None) return;   // ask again next start
            if (choice == MessageBoxResult.No)
            {
                foreach (var e in entries) RecoveryStore.Delete(e.Manifest.Id);
                SetStatus(Loc("Str_Recover_Discarded"));
                return;
            }

            int restored = 0;
            foreach (var e in entries)
                if (RestoreEntry(e)) { restored++; RecoveryStore.Delete(e.Manifest.Id); }
            SetStatus(restored == entries.Count
                ? string.Format(Loc("Str_Recover_Done"), restored)
                : string.Format(Loc("Str_Recover_Partial"), restored, entries.Count));
        }

        private bool RestoreEntry(RecoveryEntry e)
        {
            try
            {
                // Work from a private copy, with the page turns put back into it.
                string work = App.MakeTempFile("recover");
                File.Copy(e.PdfPath, work, overwrite: true);
                if (e.Manifest.PageRotations.Count > 0)
                {
                    string turned = App.MakeTempFile("recover");
                    using (var doc = PdfReader.Open(work, PdfDocumentOpenMode.Modify))
                    {
                        foreach (var r in e.Manifest.PageRotations)
                            if (r.Key >= 0 && r.Key < doc.PageCount) doc.Pages[r.Key].Rotate = r.Value;
                        doc.Save(turned);
                    }
                    work = turned;
                }

                OpenInNewTab(work);
                if (_doc is null || !string.Equals(_currentFile, work, StringComparison.OrdinalIgnoreCase)) return false;

                // Saving goes back to the user's own file (after the usual "Overwrite?"), or to Save As.
                _originalFile = e.Manifest.OriginalFile;
                FileNameLabel.Text = e.Manifest.DisplayName.Length > 0 ? e.Manifest.DisplayName : Loc("Str_Recover_Untitled");

                foreach (var pair in RecoveryStore.ReadAnnotations(e))
                    if (pair.Key >= 0 && pair.Key < _doc.PageCount) _annotations[pair.Key] = pair.Value;
                foreach (int p in new List<int>(_pages.Keys)) RenderAllAnnotations(p);
                if (e.Manifest.Page > 0 && e.Manifest.Page < _doc.PageCount) PageList.SelectedIndex = e.Manifest.Page;
                MarkDirty(true);
                if (_active != null) CaptureSessionState(_active);
                RebuildTabStrip();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

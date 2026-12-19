using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using StealthPDF.Services;

namespace StealthPDF
{
    // Never losing work: a few seconds after the last edit, the open document and its not-yet-saved
    // markup are copied to the recovery folder (RecoveryStore). Saving, or choosing not to keep the
    // changes, deletes the copy. If StealthPDF crashes or Windows shuts it down, the next start offers
    // the changes back, each in its own tab, still unsaved, so they can be checked and saved. Not yet
    // kept: stamps waiting to be applied (they are drawn only when the document is saved).
    public partial class MainWindow
    {
        private DispatcherTimer? _recoveryTimer;
        private DateTime _recoveryDirtySince = DateTime.MinValue;
        private DocumentSession? _recoveryFor;       // the tab the pending copy is for
        private const int RecoveryQuietMs = 4000;    // write once edits pause this long
        private const int RecoveryMostSeconds = 20;  // and at least this often during a long run of edits

        // Called from MarkDirty, i.e. after an edit (dirty) or a save, open or discard (clean).
        private void NoteRecoveryDirty(bool dirty)
        {
            if (!dirty)
            {
                _recoveryTimer?.Stop();
                _recoveryDirtySince = DateTime.MinValue;
                _recoveryFor = null;
                RecoveryStore.Delete(_active?.RecoveryId);
                return;
            }
            if (_recoveryTimer == null)
            {
                _recoveryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
                _recoveryTimer.Tick += (_, _) => { _recoveryTimer!.Stop(); WriteRecoverySnapshot(); };
            }
            if (!ReferenceEquals(_recoveryFor, _active)) _recoveryDirtySince = DateTime.MinValue;
            _recoveryFor = _active;
            if (_recoveryDirtySince == DateTime.MinValue) _recoveryDirtySince = DateTime.UtcNow;
            // Wait for a pause in editing, but never longer than the maximum since the first edit.
            double leftMs = RecoveryMostSeconds * 1000 - (DateTime.UtcNow - _recoveryDirtySince).TotalMilliseconds;
            _recoveryTimer.Stop();
            _recoveryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(200, Math.Min(RecoveryQuietMs, leftMs)));
            _recoveryTimer.Start();
        }

        // Before the live document moves to another tab: write the copy that was still waiting.
        private void FlushPendingRecovery()
        {
            if (_recoveryTimer is { IsEnabled: true } && ReferenceEquals(_recoveryFor, _active))
            {
                _recoveryTimer.Stop();
                WriteRecoverySnapshot(force: true);
            }
        }

        private void WriteRecoverySnapshot(bool force = false)
        {
            if (_doc is null || !_isDirty || _active is null || !ReferenceEquals(_recoveryFor, _active)) return;
            // Never interrupt typing: while a text box is open, try again after the next pause.
            if (!force && _activeTextBox != null)
            {
                _recoveryTimer?.Start();
                return;
            }
            _recoveryDirtySince = DateTime.MinValue;
            try
            {
                string tmp = App.MakeTempFile("rcv");
                _doc.Save(tmp);
                string? original = _originalFile;
                // A working copy in our own temp folder is not the user's file.
                if (!string.IsNullOrEmpty(original) && original!.StartsWith(App.TempDir, StringComparison.OrdinalIgnoreCase)) original = null;
                int pid;
                using (var me = System.Diagnostics.Process.GetCurrentProcess()) pid = me.Id;
                var manifest = new RecoveryManifest
                {
                    Id = _active.RecoveryId,
                    OriginalFile = original,
                    DisplayName = FileNameLabel.Text ?? "",
                    SavedUtc = DateTime.UtcNow,
                    Page = Math.Max(0, PageList.SelectedIndex),
                    FormText = new Dictionary<int, string>(_formTextValues),
                    FormChecks = new Dictionary<int, bool>(_formCheckValues),
                    FormRadios = new Dictionary<string, string>(_formRadioValues),
                    FormFontSizes = new Dictionary<int, double>(_formFontSizes),
                    ProcessId = pid,
                };
                RecoveryStore.Write(manifest, tmp, _annotations);   // moves the snapshot in, encrypted
            }
            catch
            {
                // Best effort: a failed copy must never get in the way of editing.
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
                // Work from a private, decrypted copy in our own temp folder (deleted when StealthPDF closes).
                string work = App.MakeTempFile("recover");
                RecoveryStore.ExtractPdf(e, work);

                OpenInNewTab(work);
                if (_doc is null || !string.Equals(_currentFile, work, StringComparison.OrdinalIgnoreCase)) return false;

                // Saving goes back to the user's own file (after the usual "Overwrite?"), or to Save As.
                _originalFile = e.Manifest.OriginalFile;
                FileNameLabel.Text = e.Manifest.DisplayName.Length > 0 ? e.Manifest.DisplayName : Loc("Str_Recover_Untitled");

                foreach (var pair in RecoveryStore.ReadAnnotations(e))
                    if (pair.Key >= 0 && pair.Key < _doc.PageCount) _annotations[pair.Key] = pair.Value;
                foreach (var f in e.Manifest.FormText) _formTextValues[f.Key] = f.Value;
                foreach (var f in e.Manifest.FormChecks) _formCheckValues[f.Key] = f.Value;
                foreach (var f in e.Manifest.FormRadios) _formRadioValues[f.Key] = f.Value;
                foreach (var f in e.Manifest.FormFontSizes) _formFontSizes[f.Key] = f.Value;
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

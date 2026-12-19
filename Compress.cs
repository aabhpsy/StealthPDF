using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using StealthPDF.Services;
using StealthPDF.Services.Compression;
using Microsoft.Win32;

namespace StealthPDF
{
    // Compress PDF: shrinks the file by replacing embedded raster images with downsampled JPEGs
    // (Services/Compression/PdfImageCompressor). This is IMAGE-LEVEL compression, not page-rasterize:
    //   * rotation, page size, text and vector art are never touched -> orientation & selectable
    //     text are preserved exactly,
    //   * each image is judged at its REAL on-page DPI (from its painted transform) and only
    //     downsampled if above target (never upsamples, never grows an image's stream).
    // It runs in-process on a worker thread; the UI shows a cancellable busy overlay.
    public partial class MainWindow
    {
        private void Compress_Click(object sender, RoutedEventArgs e) => OpenCompressDialog();

        // The one place to make a PDF smaller. Four named levels, an optional black-and-white
        // switch, and the old sliders under "Custom". Opening the dialog checks the file first and
        // says so when it already looks compressed.
        private void OpenCompressDialog()
        {
            if (_doc is null || _currentFile is null)
            {
                StealthDialog.Show(this, Loc("Str_Msg_OpenFirst"), "StealthPDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var primary = (System.Windows.Media.Brush)FindResource("TextPrimary");
            var dlg = new Window
            {
                Title = Loc("Str_Compress_Title"),
                Width = 460,
                SizeToContent = SizeToContent.Height,
                MaxHeight = 720,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = (System.Windows.Media.Brush)FindResource("BgCanvas")
            };
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };

            // What the file looks like now, filled in once the check finishes.
            var checkText = new TextBlock { Text = Loc("Str_Compress_Checking"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14), Foreground = primary };
            panel.Children.Add(checkText);

            panel.Children.Add(MakeLabel(Loc("Str_Compress_Level")));
            var ladderNames = new[] { "Light", "Balanced", "Strong", "Maximum" };
            var radios = new RadioButton[ladderNames.Length];
            for (int i = 0; i < ladderNames.Length; i++)
            {
                var title = new TextBlock { Text = Loc("Str_Compress_" + ladderNames[i]), FontWeight = FontWeights.SemiBold, Foreground = primary };
                var hint = new TextBlock { Text = Loc("Str_Compress_" + ladderNames[i] + "_Hint"), FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = primary };
                var content = new StackPanel();
                content.Children.Add(title);
                content.Children.Add(hint);
                radios[i] = new RadioButton { Content = content, GroupName = "CompressLevel", Margin = new Thickness(0, 3, 0, 3), IsChecked = i == CompressPresets.Balanced };
                panel.Children.Add(radios[i]);
            }

            var grayscaleBox = new CheckBox { Content = Loc("Str_Compress_Grayscale"), Margin = new Thickness(0, 10, 0, 4), Foreground = primary };
            panel.Children.Add(grayscaleBox);
            var zipBox = new CheckBox { Content = Loc("Str_Compress_AlsoZip"), Margin = new Thickness(0, 4, 0, 10), Foreground = primary, ToolTip = Loc("Str_Compress_AlsoZip_Hint") };
            panel.Children.Add(zipBox);

            // The old sliders, for people who want exact numbers.
            var custom = new Expander { Header = Loc("Str_Compress_Custom"), Margin = new Thickness(0, 0, 0, 12), Foreground = primary };
            var customPanel = new StackPanel { Margin = new Thickness(4, 8, 0, 0) };
            var useCustom = new CheckBox { Content = Loc("Str_Compress_UseCustom"), Margin = new Thickness(0, 0, 0, 10), Foreground = primary };
            customPanel.Children.Add(useCustom);
            customPanel.Children.Add(MakeLabel(Loc("Str_Compress_Quality")));
            var qualityRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            var qualitySlider = new Slider { Minimum = 10, Maximum = 100, Value = 70, Width = 240, TickFrequency = 10, TickPlacement = System.Windows.Controls.Primitives.TickPlacement.BottomRight };
            var qualityLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Text = "70%" };
            qualitySlider.ValueChanged += (_, _) => { qualityLabel.Text = $"{(int)qualitySlider.Value}%"; useCustom.IsChecked = true; };
            qualityRow.Children.Add(qualitySlider);
            qualityRow.Children.Add(qualityLabel);
            customPanel.Children.Add(qualityRow);
            customPanel.Children.Add(MakeLabel(Loc("Str_Compress_TargetDpi")));
            var dpiRow = new StackPanel { Orientation = Orientation.Horizontal };
            var dpiSlider = new Slider { Minimum = 72, Maximum = 300, Value = 150, Width = 240, TickFrequency = 18, TickPlacement = System.Windows.Controls.Primitives.TickPlacement.BottomRight };
            var dpiLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Text = "150 DPI" };
            dpiSlider.ValueChanged += (_, _) => { dpiLabel.Text = $"{(int)dpiSlider.Value} DPI"; useCustom.IsChecked = true; };
            dpiRow.Children.Add(dpiSlider);
            dpiRow.Children.Add(dpiLabel);
            customPanel.Children.Add(dpiRow);
            custom.Content = customPanel;
            panel.Children.Add(custom);

            panel.Children.Add(new TextBlock
            {
                Text = Loc("Str_Compress_Note"),
                FontSize = 11,
                Opacity = 0.75,
                Margin = new Thickness(0, 0, 0, 14),
                TextWrapping = TextWrapping.Wrap,
                Foreground = primary
            });

            var goBtn = new Button { Content = Loc("Str_Compress_Go"), Padding = new Thickness(20, 6, 20, 6), HorizontalAlignment = HorizontalAlignment.Center, IsDefault = true };
            panel.Children.Add(goBtn);
            dlg.Content = panel;

            // Check the file in the background. Only the saved file on disk is checked; unsaved edits
            // can't make it look more compressed than it is, so the hint stays honest.
            CompressAnalysis? analysis = null;
            var checkCts = new CancellationTokenSource();   // cancelled when the dialog closes
            void ShowCheck()
            {
                if (analysis is null) return;
                int level = Array.FindIndex(radios, r => r.IsChecked == true);
                var ladder = CompressPresets.Ladder(grayscaleBox.IsChecked == true);
                int dpi = useCustom.IsChecked == true ? (int)dpiSlider.Value : ladder[Math.Max(0, level)].TargetDpi;
                checkText.Text = DescribeAnalysis(analysis, dpi, grayscaleBox.IsChecked == true);
            }
            // Click, not Checked, so clicking the level that is already picked also leaves Custom settings.
            foreach (var r in radios) r.Click += (_, _) => { useCustom.IsChecked = false; ShowCheck(); };
            grayscaleBox.Checked += (_, _) => ShowCheck();
            grayscaleBox.Unchecked += (_, _) => ShowCheck();
            useCustom.Checked += (_, _) => ShowCheck();
            useCustom.Unchecked += (_, _) => ShowCheck();
            dpiSlider.ValueChanged += (_, _) => ShowCheck();
            dlg.Closed += (_, _) => checkCts.Cancel();

            string checkPath = _currentFile!;
            if (File.Exists(checkPath) && CanOpenSharedRead(checkPath))
            {
                Task.Run(() => PdfCompressHelper.Analyze(checkPath, 150, checkCts.Token)).ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion) { analysis = t.Result; ShowCheck(); }
                    else checkText.Text = Loc("Str_Compress_CheckFailed");
                }, TaskScheduler.FromCurrentSynchronizationContext());
            }
            else checkText.Text = Loc("Str_Compress_CheckFailed");

            goBtn.Click += (_, _) =>
            {
                bool grayscale = grayscaleBox.IsChecked == true;
                var ladder = CompressPresets.Ladder(grayscale).ToList();
                int start = Math.Max(0, Array.FindIndex(radios, r => r.IsChecked == true));
                if (useCustom.IsChecked == true)
                {
                    // Custom settings first; if they don't shrink the file, the stronger presets follow.
                    var mine = new CompressOptions { TargetDpi = (int)dpiSlider.Value, JpegQuality = (int)qualitySlider.Value, Grayscale = grayscale };
                    ladder = new[] { mine }.Concat(ladder.Where(o => o.TargetDpi <= mine.TargetDpi && o.JpegQuality <= mine.JpegQuality
                                                                  && (o.TargetDpi < mine.TargetDpi || o.JpegQuality < mine.JpegQuality))).ToList();
                    start = 0;
                }
                var names = ladder.Select((o, i) => useCustom.IsChecked == true && i == 0 ? Loc("Str_Compress_Custom") : NameForLevel(o, grayscale, ladderNames)).ToList();
                bool zip = zipBox.IsChecked == true;
                dlg.Close();
                CompressAndSave(ladder, start, names, zip);
            };
            dlg.ShowDialog();
        }

        private string NameForLevel(CompressOptions o, bool grayscale, string[] ladderNames)
        {
            var presets = CompressPresets.Ladder(grayscale);
            for (int i = 0; i < presets.Count; i++)
                if (presets[i].TargetDpi == o.TargetDpi && presets[i].JpegQuality == o.JpegQuality)
                    return Loc("Str_Compress_" + ladderNames[i]);
            return Loc("Str_Compress_Custom");
        }

        // Plain words for what the check found.
        private string DescribeAnalysis(CompressAnalysis a, int targetDpi, bool grayscale)
        {
            string sizes = DescribeSizes(a.Sizes);
            string verdict = DescribeVerdict(a, targetDpi, grayscale);
            return sizes.Length == 0 ? verdict : verdict + "\n\n" + sizes;
        }

        // "Where the size goes: images 3.2 MB (80%), fonts 400 KB (10%), ..." biggest first, leaving out
        // kinds under 1% of the file.
        private string DescribeSizes(SizeBreakdown? s)
        {
            if (s is null || s.Total <= 0) return "";
            var kinds = new (string key, long bytes)[]
            {
                ("Str_Compress_Size_Images", s.Images),
                ("Str_Compress_Size_Fonts", s.Fonts),
                ("Str_Compress_Size_Content", s.PageContent),
                ("Str_Compress_Size_Attachments", s.Attachments),
                ("Str_Compress_Size_Other", s.Other),
            };
            var shown = kinds.Where(k => k.bytes * 100 >= s.Total).OrderByDescending(k => k.bytes)
                             .Select(k => string.Format(Loc(k.key), FormatSize(k.bytes), (int)Math.Round(100.0 * k.bytes / s.Total)))
                             .ToList();
            return shown.Count == 0 ? "" : Loc("Str_Compress_SizesLead") + " " + string.Join(", ", shown) + ".";
        }

        private string DescribeVerdict(CompressAnalysis a, int targetDpi, bool grayscale)
        {
            if (a.LooksCompressedAt(targetDpi, grayscale))
                return Loc("Str_Compress_AlreadySmall");
            var parts = new System.Collections.Generic.List<string>();
            int shrink = Math.Max(a.ImagesAbove(targetDpi), grayscale ? a.ColourImages : 0);
            if (shrink > 0) parts.Add(string.Format(Loc("Str_Compress_ImagesCanShrink"), shrink, a.Images));
            if (a.UncompressedStreams > 0) parts.Add(Loc("Str_Compress_HasUncompressed"));
            if (a.DuplicateStreams > 0) parts.Add(Loc("Str_Compress_HasDuplicates"));
            if (a.ImagesUnsupported > 0) parts.Add(string.Format(Loc("Str_Compress_SomeLeftAlone"), a.ImagesUnsupported));
            return string.Join(" ", parts);
        }

        private static TextBlock MakeLabel(string text) =>
            new() { Text = text, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) };

        // Compresses the current document off-thread, then writes the result to a user-chosen path.
        // Large-file notes (the old flow looked frozen on big PDFs):
        //   * A CLEAN, un-annotated document whose backing file is the user's own file is compressed
        //     straight from disk - no UI-thread PdfSharp snapshot save at all (that save was the
        //     first freeze on large files). Dirty / annotated / temp-backed documents still snapshot,
        //     but the busy overlay is already on screen (with a render yield) so the window never
        //     looks dead.
        //   * The compressor reports per-page progress, pumped into the overlay here.
        private async void CompressAndSave(System.Collections.Generic.IReadOnlyList<CompressOptions> ladder, int start, System.Collections.Generic.IReadOnlyList<string> levelNames, bool alsoZip)
        {
            if (_doc is null) return;

            var dlg = new SaveFileDialog { Filter = "PDF files|*.pdf", Title = Loc("Str_Compress_Title"),
                                           CheckFileExists = false, CheckPathExists = true,
                                           FileName = Path.GetFileNameWithoutExtension(_currentFile ?? "document") + "-compressed.pdf" };
            if (dlg.ShowDialog(this) != true) return;
            string outputPath = dlg.FileName;

            // Writing over the open document's own backing file can't work (PdfSharp holds it open,
            // and in the fast path the compressor would be reading and writing the same path). Say so
            // up front instead of failing with a helper error later.
            // The original on disk is protected too: after opening a password-protected or repaired
            // file, writing over it would quietly replace it with the unlocked copy.
            bool IsSame(string? other) => !string.IsNullOrEmpty(other) &&
                string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
            if (IsSame(_currentFile) || IsSame(_originalFile))
            {
                StealthDialog.Show(this, Loc("Str_Compress_PickOtherName"),
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int pageCount = _doc.PageCount;
            var overlay = ShowFlattenProgress(pageCount, verb: Loc("Str_Compress_Working"));

            string? snapshotPath = null;   // temp file we own and delete (null = compressing the on-disk file)
            try
            {
                var ct = BeginCancellableOp("compress");

                string compressSrc;
                // Fast path is only used when the on-disk file PROVABLY matches what is on screen:
                // unmodified, no annotation overlays (they live outside the PDF until a save burns
                // them in), and _currentFile == _originalFile (they diverge exactly in the risky
                // cases: decrypted/repaired opens and every Save As). Anything else snapshots.
                if (!_isDirty
                    && !_annotations.Values.Any(list => list.Count > 0)
                    && !string.IsNullOrEmpty(_currentFile)
                    && string.Equals(_currentFile, _originalFile, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(_currentFile)
                    && CanOpenSharedRead(_currentFile!))
                {
                    compressSrc = _currentFile!;
                }
                else
                {
                    // Snapshot through PdfSharp. Kept on the UI thread like the OCR/flatten flows
                    // (PdfSharp isn't thread-safe); the yield lets the overlay paint first.
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
                    snapshotPath = App.MakeTempFile("cmpsrc");
                    _doc.Save(snapshotPath);
                    compressSrc = snapshotPath;
                }
                long beforeBytes = new FileInfo(compressSrc).Length;

                CompressResult? result = null;
                await Task.Run(() =>
                {
                    result = PdfCompressHelper.RunCompressSmallest(compressSrc, outputPath, ladder, start, ct,
                        (cur, tot) => Dispatcher.BeginInvoke(new Action(() => UpdateFlattenProgress(overlay, cur, tot))));
                });

                if (ct.IsCancellationRequested || result is null) { SetStatus(Loc("Str_Compress_Cancelled")); return; }

                // "Never bigger" is measured against the file the user has, when what's on screen is
                // that file. A snapshot of an unchanged document can come out larger than the original
                // (for example after unlocking or repairing it), so it isn't the fair comparison.
                bool unchanged = !_isDirty && !_annotations.Values.Any(list => list.Count > 0);
                long baseline = beforeBytes;
                if (unchanged && !string.IsNullOrEmpty(_originalFile) && File.Exists(_originalFile))
                    baseline = Math.Min(baseline, new FileInfo(_originalFile!).Length);
                if (!result.KeptOriginal && result.BytesAfter >= baseline)
                {
                    try { File.Delete(outputPath); } catch { }
                    result.KeptOriginal = true;
                }

                string zipFor = Path.GetFileName(outputPath);
                if (result.KeptOriginal)
                {
                    // Nothing we tried made it smaller, so no new PDF was written. The zip can still
                    // help on its own (some sites only take .zip), so it holds the file as it is.
                    string notSmaller = Loc("Str_Compress_NotSmaller");
                    if (alsoZip)
                    {
                        string zipSource = unchanged && !string.IsNullOrEmpty(_originalFile) && File.Exists(_originalFile) ? _originalFile! : compressSrc;
                        string entry = Path.GetFileName(unchanged && !string.IsNullOrEmpty(_originalFile) ? _originalFile! : (_currentFile ?? outputPath));
                        string? zipPath = await ZipNextToAsync(zipSource, Path.ChangeExtension(outputPath, ".zip"), entry);
                        if (zipPath != null) notSmaller += " " + string.Format(Loc("Str_Compress_ZipOfOriginal"), Path.GetFileName(zipPath));
                    }
                    SetStatus(Loc("Str_Compress_NotSmaller_Status"));
                    StealthDialog.Show(this, notSmaller, Loc("Str_Compress_Title"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                long afterBytes = result.BytesAfter;
                string pct = (100.0 * (beforeBytes - afterBytes) / Math.Max(1, beforeBytes)).ToString("0.#");
                string msg = string.Format(Loc("Str_Compress_Done"), FormatSize(beforeBytes), FormatSize(afterBytes), pct);
                if (result.LevelUsed > start && result.LevelUsed < levelNames.Count)
                    msg += " " + string.Format(Loc("Str_Compress_Escalated"), levelNames[start], levelNames[result.LevelUsed]);
                if (alsoZip)
                {
                    string? zipPath = await ZipNextToAsync(outputPath, Path.ChangeExtension(outputPath, ".zip"), zipFor);
                    if (zipPath != null) msg += " " + string.Format(Loc("Str_Compress_ZipSaved"), Path.GetFileName(zipPath));
                }
                SetStatus(msg);
            }
            catch (OperationCanceledException)
            {
                SetStatus(Loc("Str_Compress_Cancelled"));
            }
            catch (Exception ex)
            {
                try { StealthDialog.Show(this, Loc("Str_Compress_Failed") + "\n" + ex.Message, "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Error); }
                catch { }
            }
            finally
            {
                try { HideFlattenProgress(overlay); } catch { }
                EndCancellableOp();
                try { if (snapshotPath != null) File.Delete(snapshotPath); } catch { }
            }
        }

        // The compressor opens the file itself: verify PdfSharp's hold on the file still lets
        // another reader in before handing the path over (falls back to a snapshot if not).
        private static bool CanOpenSharedRead(string path)
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { } return true; }
            catch { return false; }
        }
    }
}
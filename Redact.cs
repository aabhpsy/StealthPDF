using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Docnet.Core;
using Docnet.Core.Models;
using Microsoft.Win32;
using StealthPDF.Services.Redaction;

namespace StealthPDF
{
    // Tools > Redact…: finds words the person types and personal details (emails, phone numbers,
    // card and bank numbers, dates, web addresses), lets them untick any, and saves a copy with those
    // removed for good. Pages with something removed are redrawn as pictures with black boxes, so the
    // words are gone from the file, not just covered. The open PDF and the original stay as they are.
    // Idea borrowed from Darkline (anomalyco/darkline); no code copied.
    public partial class MainWindow
    {
        private void Redact_Click(object sender, RoutedEventArgs e) => OpenRedactDialog();

        // The file to redact: the file on disk when nothing changed, otherwise the open document as it
        // would be saved. Drawings and notes not saved yet aren't part of it.
        private string RedactionSource(out string? tempToDelete)
        {
            tempToDelete = null;
            if (!_isDirty
                && !_annotations.Values.Any(list => list.Count > 0)
                && !string.IsNullOrEmpty(_currentFile)
                && string.Equals(_currentFile, _originalFile, StringComparison.OrdinalIgnoreCase)
                && File.Exists(_currentFile)
                && CanOpenSharedRead(_currentFile!))
                return _currentFile!;
            var snap = App.MakeTempFile("redsrc");
            _doc!.Save(snap);
            tempToDelete = snap;
            return snap;
        }

        private async void OpenRedactDialog()
        {
            if (_doc is null || _currentFile is null)
            {
                StealthDialog.Show(this, Loc("Str_Msg_OpenFirst"), "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            CommitActiveTextBox();

            string? srcTemp = null;
            RedactionJob? job = null;
            try
            {
                string src = RedactionSource(out srcTemp);
                string working = App.MakeTempFile("redwork");
                SetStatus(Loc("Str_Redact_Preparing"));
                job = await Task.Run(() => RedactionJob.Prepare(src, working));
                SetStatus("");

                var chosen = ShowRedactDialog(job, out bool hiddenDetails, out var allFound);
                if (chosen is null) return;
                if (chosen.Count == 0) { SetStatus(Loc("Str_Redact_NothingPicked")); return; }

                var save = new SaveFileDialog
                {
                    Filter = "PDF files|*.pdf", Title = Loc("Str_Redact_Title"), CheckPathExists = true,
                    FileName = Path.GetFileNameWithoutExtension(_originalFile ?? _currentFile ?? "document") + "-redacted.pdf"
                };
                if (save.ShowDialog(this) != true) return;
                string dst = save.FileName;
                bool Same(string? other) => !string.IsNullOrEmpty(other) &&
                    string.Equals(Path.GetFullPath(dst), Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
                if (Same(src) || Same(_currentFile) || Same(_originalFile))
                {
                    StealthDialog.Show(this, Loc("Str_Redact_PickOtherName"), Loc("Str_Redact_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                int pages = chosen.Select(m => m.Page).Distinct().Count();
                var overlay = ShowFlattenProgress(pages, verb: Loc("Str_Redact_Working"));
                string tmpOut = App.MakeTempFile("redout");
                RedactResult result;
                try
                {
                    var j = job;
                    var opts = new RedactOptions { HiddenDetails = hiddenDetails };
                    result = await Task.Run(() => j.Apply(tmpOut, chosen, RenderForRedaction, opts,
                        (cur, tot) => Dispatcher.BeginInvoke(new Action(() => UpdateFlattenProgress(overlay, cur, tot))), allFound));
                    // Only a copy that passed the read-back reaches the chosen name.
                    if (result.Checked) File.Copy(tmpOut, dst, overwrite: true);
                }
                finally
                {
                    try { HideFlattenProgress(overlay); } catch { }
                    try { File.Delete(tmpOut); } catch { }
                }

                if (!result.Checked)
                {
                    SetStatus("");
                    StealthDialog.Show(this, string.Format(Loc("Str_Redact_CheckFailed"), Loc("Str_Redact_Where_" + (result.Problem ?? "Elsewhere"))),
                        Loc("Str_Redact_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                SetStatus(string.Format(Loc("Str_Redact_Done"), Path.GetFileName(dst)));
                var open = StealthDialog.Show(this,
                    string.Format(Loc("Str_Redact_DoneLong"), result.Areas, result.Pages, Path.GetFileName(dst)),
                    Loc("Str_Redact_Title"), MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes) OpenInNewTab(dst);
            }
            catch (Exception ex)
            {
                SetStatus("");
                StealthDialog.Show(this, string.Format(Loc("Str_Redact_Failed"), ex.Message), Loc("Str_Redact_Title"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                job?.Dispose();
                try { if (srcTemp != null) File.Delete(srcTemp); } catch { }
            }
        }

        // The dialog: what to look for, what was found, and the go-ahead. Null when closed.
        private List<RedactionMatch>? ShowRedactDialog(RedactionJob job, out bool hiddenDetails, out List<RedactionMatch> allFound)
        {
            hiddenDetails = true;
            var lastFound = new List<RedactionMatch>();
            bool closed = false;
            var primary = (System.Windows.Media.Brush)FindResource("TextPrimary");
            var dlg = new Window
            {
                Title = Loc("Str_Redact_Title"),
                Width = 520,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.NoResize,
                Background = (System.Windows.Media.Brush)FindResource("BgCanvas")
            };
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            TextBlock Text(string s, double size = 12, double opacity = 1, double bottom = 6, bool bold = false) => new()
            {
                Text = s, FontSize = size, Opacity = opacity, TextWrapping = TextWrapping.Wrap, Foreground = primary,
                Margin = new Thickness(0, 0, 0, bottom), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
            };

            panel.Children.Add(Text(Loc("Str_Redact_Intro"), bottom: 12));
            panel.Children.Add(Text(Loc("Str_Redact_WordsLabel"), bold: true, bottom: 4));
            var words = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 56, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(words);

            panel.Children.Add(Text(Loc("Str_Redact_DetailsLabel"), bold: true, bottom: 4));
            var kinds = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            CheckBox Kind(string key, bool on)
            {
                var cb = new CheckBox { Content = Loc("Str_Redact_Kind_" + key), IsChecked = on, Margin = new Thickness(0, 2, 16, 2), Foreground = primary };
                kinds.Children.Add(cb);
                return cb;
            }
            var email = Kind("Email", true);
            var phone = Kind("Phone", true);
            var card  = Kind("Card", true);
            var bank  = Kind("BankAccount", true);
            var date  = Kind("Date", false);
            var web   = Kind("WebAddress", false);
            panel.Children.Add(kinds);

            var findBtn = new Button { Content = Loc("Str_Redact_Find"), Padding = new Thickness(16, 4, 16, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(findBtn);

            var summary = Text(Loc("Str_Redact_FindFirst"), opacity: 0.8);
            panel.Children.Add(summary);
            var list = new ListBox { MaxHeight = 220, MinHeight = 0, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            panel.Children.Add(list);

            var hidden = new CheckBox { Content = Loc("Str_Redact_Hidden"), IsChecked = true, Margin = new Thickness(0, 4, 0, 8), Foreground = primary };
            panel.Children.Add(hidden);
            panel.Children.Add(Text(Loc("Str_Redact_Note"), size: 11, opacity: 0.75, bottom: 14));

            var goBtn = new Button { Content = Loc("Str_Redact_Go"), Padding = new Thickness(20, 6, 20, 6), HorizontalAlignment = HorizontalAlignment.Center, IsDefault = true };
            panel.Children.Add(goBtn);
            dlg.Content = panel;

            var rows = new List<(CheckBox box, RedactionMatch match)>();
            bool searched = false;

            findBtn.Click += async (_, _) =>
            {
                var k = DetailKind.None;
                if (email.IsChecked == true) k |= DetailKind.Email;
                if (phone.IsChecked == true) k |= DetailKind.Phone;
                if (card.IsChecked == true)  k |= DetailKind.Card;
                if (bank.IsChecked == true)  k |= DetailKind.BankAccount;
                if (date.IsChecked == true)  k |= DetailKind.Date;
                if (web.IsChecked == true)   k |= DetailKind.WebAddress;
                var typed = words.Text.Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                      .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                if (typed.Count > 0) k |= DetailKind.Words;
                if (k == DetailKind.None) { summary.Text = Loc("Str_Redact_NothingToFind"); return; }

                findBtn.IsEnabled = false;
                goBtn.IsEnabled = false;   // the list is being replaced
                summary.Text = Loc("Str_Redact_Searching");
                try
                {
                    var found = await Task.Run(() => job.Find(k, typed, () => closed));
                    if (closed) return;
                    lastFound = found;
                    rows.Clear();
                    list.Items.Clear();
                    foreach (var m in found)
                    {
                        string label = string.Format(Loc("Str_Redact_Row"), m.Page + 1, Loc("Str_Redact_Kind_" + KindKey(m.Kind)), Shorten(m.Text));
                        var cb = new CheckBox { Content = label, IsChecked = true, Foreground = primary, Margin = new Thickness(2) };
                        var match = m;
                        // Double-click shows the page the match is on.
                        cb.MouseDoubleClick += (_, _) => { if (match.Page < PageList.Items.Count) PageList.SelectedIndex = match.Page; };
                        rows.Add((cb, m));
                        list.Items.Add(cb);
                    }
                    searched = true;
                    list.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    int pages = found.Select(m => m.Page).Distinct().Count();
                    summary.Text = found.Count == 0 ? Loc("Str_Redact_NoneFound") : string.Format(Loc("Str_Redact_Found"), found.Count, pages);
                }
                catch (Exception ex)
                {
                    summary.Text = string.Format(Loc("Str_Redact_Failed"), ex.Message);
                }
                finally { findBtn.IsEnabled = true; goBtn.IsEnabled = true; }
            };

            List<RedactionMatch>? result = null;
            goBtn.Click += (_, _) =>
            {
                if (!searched) { summary.Text = Loc("Str_Redact_FindFirst"); return; }
                result = rows.Where(r => r.box.IsChecked == true).Select(r => r.match).ToList();
                dlg.DialogResult = true;
            };
            bool ok = dlg.ShowDialog() == true;
            closed = true;
            hiddenDetails = hidden.IsChecked == true;
            allFound = lastFound;
            return ok ? result : null;
        }

        private static string KindKey(DetailKind k) => k switch
        {
            DetailKind.Email => "Email",
            DetailKind.Phone => "Phone",
            DetailKind.Card => "Card",
            DetailKind.BankAccount => "BankAccount",
            DetailKind.Date => "Date",
            DetailKind.WebAddress => "WebAddress",
            _ => "Words",
        };

        // Long matches keep their start and end, so a row stays one line.
        private static string Shorten(string s)
        {
            s = s.Replace('\n', ' ').Replace('\r', ' ');
            return s.Length <= 48 ? s : s.Substring(0, 22) + "…" + s.Substring(s.Length - 22);
        }

        // Draws a page of the redaction copy with PDFium at exactly width x height (BGRA).
        private static byte[]? RenderForRedaction(string path, int pageIndex, int width, int height)
        {
            using var dr = DocLib.Instance.GetDocReader(path, new PageDimensions(width, height));
            using var pr = dr.GetPageReader(pageIndex);
            int pw = pr.GetPageWidth(), ph = pr.GetPageHeight();
            byte[] raw = pr.GetImage(RenderFlags.RenderAnnotations);
            if (pw == width && ph == height) return raw;
            if (pw <= 0 || ph <= 0 || raw.Length < pw * ph * 4) return null;
            // A pixel or so off from rounding: stretch to the size asked for.
            var outBuf = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int sy = Math.Min(ph - 1, y * ph / height);
                for (int x = 0; x < width; x++)
                {
                    int sx = Math.Min(pw - 1, x * pw / width);
                    Buffer.BlockCopy(raw, (sy * pw + sx) * 4, outBuf, (y * width + x) * 4, 4);
                }
            }
            return outBuf;
        }
    }
}

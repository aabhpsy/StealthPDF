using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using StealthPDF.Services;

namespace StealthPDF
{
    // Tools > Remove hidden info…: shows what hidden information the PDF carries (author, software,
    // dates, attachments, scripts, editor leftovers, comments), lets the person pick what goes, and
    // saves a cleaned copy. The open document and the original file stay as they are.
    public partial class MainWindow
    {
        private void RemoveHiddenInfo_Click(object sender, RoutedEventArgs e) => OpenHiddenInfoDialog();

        // The file to work from: the file on disk when nothing changed, otherwise a snapshot of the open
        // document as it would be saved (same rule as Compress; markup not yet saved isn't in it).
        private string SnapshotForExport(string prefix, out string? tempToDelete)
        {
            tempToDelete = null;
            if (!_isDirty
                && !_annotations.Values.Any(list => list.Count > 0)
                && !string.IsNullOrEmpty(_currentFile)
                && string.Equals(_currentFile, _originalFile, StringComparison.OrdinalIgnoreCase)
                && File.Exists(_currentFile)
                && CanOpenSharedRead(_currentFile!))
                return _currentFile!;
            var snap = App.MakeTempFile(prefix);
            _doc!.Save(snap);
            tempToDelete = snap;
            return snap;
        }

        private async void OpenHiddenInfoDialog()
        {
            if (_doc is null || _currentFile is null)
            {
                StealthDialog.Show(this, Loc("Str_Msg_OpenFirst"), "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string src;
            string? temp;
            try { src = SnapshotForExport("hidsrc", out temp); }
            catch (Exception ex)
            {
                StealthDialog.Show(this, string.Format(Loc("Str_Hidden_Failed"), ex.Message), Loc("Str_Hidden_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                HiddenInfoReport found;
                try { found = await Task.Run(() => HiddenInfoCleaner.Inspect(src)); }
                catch (Exception ex)
                {
                    StealthDialog.Show(this, string.Format(Loc("Str_Hidden_Failed"), ex.Message), Loc("Str_Hidden_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var primary = (System.Windows.Media.Brush)FindResource("TextPrimary");
                var dlg = new Window
                {
                    Title = Loc("Str_Hidden_Title"),
                    Width = 460,
                    SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    ResizeMode = ResizeMode.NoResize,
                    Background = (System.Windows.Media.Brush)FindResource("BgCanvas")
                };
                var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
                panel.Children.Add(new TextBlock
                {
                    Text = found.Total == 0 ? Loc("Str_Hidden_NoneFound") : Loc("Str_Hidden_Intro"),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Foreground = primary
                });

                CheckBox Row(string key, int count, bool on)
                {
                    var title = new TextBlock { Text = Loc("Str_Hidden_" + key), FontWeight = FontWeights.SemiBold, Foreground = primary };
                    var hint = new TextBlock
                    {
                        Text = Loc("Str_Hidden_" + key + "_Hint") + " " +
                               (count == 0 ? Loc("Str_Hidden_NoneOfThese") : string.Format(Loc("Str_Hidden_Found"), count)),
                        FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Foreground = primary
                    };
                    var content = new StackPanel();
                    content.Children.Add(title);
                    content.Children.Add(hint);
                    var box = new CheckBox { Content = content, IsChecked = on && count > 0, Margin = new Thickness(0, 3, 0, 5) };
                    panel.Children.Add(box);
                    return box;
                }

                var details     = Row("Details",     found.Details,     true);
                var attachments = Row("Attachments", found.Attachments, true);
                var scripts     = Row("Scripts",     found.Scripts,     true);
                var editor      = Row("EditorData",  found.EditorData,  true);
                var comments    = Row("Comments",    found.Comments,    false);   // usually wanted, so off unless chosen

                panel.Children.Add(new TextBlock
                {
                    Text = Loc("Str_Hidden_Note"), FontSize = 11, Opacity = 0.75,
                    Margin = new Thickness(0, 8, 0, 14), TextWrapping = TextWrapping.Wrap, Foreground = primary
                });

                var goBtn = new Button { Content = Loc("Str_Hidden_Go"), Padding = new Thickness(20, 6, 20, 6), HorizontalAlignment = HorizontalAlignment.Center, IsDefault = true };
                panel.Children.Add(goBtn);
                dlg.Content = panel;

                HiddenInfoOptions? chosen = null;
                goBtn.Click += (_, _) =>
                {
                    chosen = new HiddenInfoOptions
                    {
                        Details = details.IsChecked == true,
                        Attachments = attachments.IsChecked == true,
                        Scripts = scripts.IsChecked == true,
                        EditorData = editor.IsChecked == true,
                        Comments = comments.IsChecked == true,
                    };
                    dlg.DialogResult = true;
                };
                if (dlg.ShowDialog() != true || chosen is null) return;
                if (!chosen.Details && !chosen.Attachments && !chosen.Scripts && !chosen.EditorData && !chosen.Comments)
                {
                    SetStatus(Loc("Str_Hidden_NothingPicked"));
                    return;
                }

                var save = new SaveFileDialog
                {
                    Filter = "PDF files|*.pdf", Title = Loc("Str_Hidden_Title"), CheckPathExists = true,
                    FileName = Path.GetFileNameWithoutExtension(_originalFile ?? _currentFile ?? "document") + "-clean.pdf"
                };
                if (save.ShowDialog(this) != true) return;
                string dst = save.FileName;
                bool Same(string? other) => !string.IsNullOrEmpty(other) &&
                    string.Equals(Path.GetFullPath(dst), Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
                if (Same(src) || Same(_currentFile) || Same(_originalFile))
                {
                    StealthDialog.Show(this, Loc("Str_Hidden_PickOtherName"), Loc("Str_Hidden_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string tmpOut = App.MakeTempFile("hidout");
                try
                {
                    var opts = chosen;
                    // Written to a temp file first, so a failure never touches a file the person picked.
                    var done = await Task.Run(() =>
                    {
                        var rep = HiddenInfoCleaner.Clean(src, tmpOut, opts);
                        File.Copy(tmpOut, dst, overwrite: true);
                        return rep;
                    });
                    SetStatus(string.Format(Loc("Str_Hidden_Done"), Path.GetFileName(dst)));
                    StealthDialog.Show(this, string.Format(Loc("Str_Hidden_DoneLong"), done.Total, Path.GetFileName(dst)),
                        Loc("Str_Hidden_Title"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    StealthDialog.Show(this, string.Format(Loc("Str_Hidden_Failed"), ex.Message), Loc("Str_Hidden_Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally
                {
                    try { File.Delete(tmpOut); } catch { }
                }
            }
            finally
            {
                if (temp != null) { try { File.Delete(temp); } catch { } }
            }
        }
    }
}

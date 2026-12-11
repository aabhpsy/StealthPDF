using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Docnet.Core;
using Docnet.Core.Models;
using Microsoft.Win32;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using StealthPDF.Services;
using PdfPigDoc = UglyToad.PdfPig.PdfDocument;

namespace StealthPDF
{
    public partial class MainWindow
    {
        // About overlay

        private void VersionLabel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            ShowAboutOverlay();
        }

        // Menu bar entry point: MenuItem.Click is a RoutedEventHandler, so it can't reuse the
        // MouseLeftButtonDown overload above. Forward to the same overlay.
        private void AboutMenu_Click(object sender, RoutedEventArgs e) => ShowAboutOverlay();

        private void ShowAboutOverlay()
        {
            // Populate dynamic values (SHA256 is slow; run on background thread)
            var version = System.Reflection.Assembly.GetExecutingAssembly()
                               .GetName().Version?.ToString(3) ?? "?";
            var (sigValid, sigSubject, sigThumbprint) = App.GetExeSignerInfo();

            AboutPublisherBlock.Text   = sigValid ? sigSubject : "(not signed or chain failed)";
            AboutThumbprintBlock.Text  = string.IsNullOrEmpty(sigThumbprint) ? "(none)" : sigThumbprint;
            AboutSha256Block.Text      = Loc("Str_About_Computing");

            // Reuse the main window's film-grain texture on the About card.
            if (GrainBrush?.ImageSource != null) AboutGrainBrush.ImageSource = GrainBrush.ImageSource;

            // Logo block: "Stealth" in the primary color (Typewriter wordmark), "PDF" in the brand green.
            AboutLogoBlock.Inlines.Clear();
            var logoHl = new System.Windows.Documents.Hyperlink { TextDecorations = null };
            logoHl.Inlines.Add(new System.Windows.Documents.Run("Stealth")
            {
                FontFamily = UiKit.WordmarkFont,
                FontSize = 24,
                FontWeight = System.Windows.FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary")
            });
            logoHl.Inlines.Add(new System.Windows.Documents.Run("PDF")
            {
                FontFamily = UiKit.WordmarkFontPdf,
                FontSize = 27,
                Foreground = (System.Windows.Media.Brush)FindResource("AccentLogo")
            });
            logoHl.Click += (_, _) =>
                Process.Start(new ProcessStartInfo("https://github.com/aabhpsy/StealthPDF") { UseShellExecute = true });
            AboutLogoBlock.Inlines.Add(logoHl);


            // Tagline block
            AboutTaglineBlock.Inlines.Clear();
            // Localized tagline. {0} is the (untranslated) brand link, so splitting on the
            // placeholder keeps "StealthPDF on GitHub" a styled, clickable link while the rest
            // translates and the link can sit anywhere in the sentence the language needs it.
            var taglineDim = (System.Windows.Media.Brush)FindResource("TextSecondary");
            var taglineText = Loc("Str_Tagline");
            int taglineBrand = taglineText.IndexOf("{0}", StringComparison.Ordinal);
            string taglinePre = taglineBrand >= 0 ? taglineText[..taglineBrand] : taglineText;
            string taglineSuf = taglineBrand >= 0 ? taglineText[(taglineBrand + 3)..] : "";
            AboutTaglineBlock.Inlines.Add(new System.Windows.Documents.Run(taglinePre) { Foreground = taglineDim });
            var ktHl = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("StealthPDF on GitHub"))
            {
                Foreground      = (System.Windows.Media.Brush)FindResource("Accent"),
                TextDecorations = null
            };
            ktHl.Click += (_, _) =>
                Process.Start(new ProcessStartInfo("https://github.com/aabhpsy/StealthPDF") { UseShellExecute = true });
            AboutTaglineBlock.Inlines.Add(ktHl);
            AboutTaglineBlock.Inlines.Add(new System.Windows.Documents.Run(taglineSuf) { Foreground = taglineDim });

            // Version block (clickable - opens GitHub release)
            AboutVersionBlock.Inlines.Clear();
            var verHl = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run($"v{version}"))
            {
                Foreground      = (System.Windows.Media.Brush)FindResource("Accent"),
                TextDecorations = null
            };
            verHl.Click += (_, _) =>
                Process.Start(new ProcessStartInfo(
                    $"https://github.com/aabhpsy/StealthPDF/releases/tag/v{version}")
                { UseShellExecute = true });
            AboutVersionBlock.Inlines.Add(verHl);

            // Update check: hidden until/unless a newer release is confirmed online
            AboutUpdateButton.Visibility = Visibility.Collapsed;
            FadeOverlayIn(AboutOverlay);
            // The Store keeps its copy up to date by itself, so only downloaded copies check GitHub.
            if (!App.IsPackaged)
                CheckForUpdateAsync(System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);

            // Compute SHA256 off the UI thread
            System.Threading.Tasks.Task.Run(() =>
            {
                var sha256 = App.GetExeSha256();
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    (Action)(() => AboutSha256Block.Text = sha256));
            });
        }

        private void AboutOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            FadeOverlayOut(AboutOverlay);
        }

        private void AboutOverlayCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
        }

        private void AboutOverlayClose_Click(object sender, RoutedEventArgs e)
        {
            FadeOverlayOut(AboutOverlay);
        }

        // "Clear all Data" footer link: wipes settings, downloaded OCR language packs, and temp files after
        // an explicit confirmation. Destructive, so it always warns first; the user's PDFs are untouched.
        private void AboutClearData_Click(object sender, RoutedEventArgs e)
        {
            var res = StealthDialog.Show(this,
                "This will delete all saved settings, downloaded OCR language packs, and temporary files.\n\n" +
                "Your PDF files are not affected. Continue?",
                "Clear all Data", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;

            App.ClearAllData();
            SetStatus("All StealthPDF data cleared");
            StealthDialog.Show(this,
                "Settings, language packs, and temp files were cleared.\n\n" +
                "Restart StealthPDF to finish clearing any files still in use this session.",
                "Clear all Data", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // Quietly checks GitHub for a newer release when the About dialog opens. Runs only on
        // demand (no background service), times out fast, and silently does nothing if there is
        // no internet or the request fails. Shows the update button only if a newer tag exists.
        private async void CheckForUpdateAsync(Version? current)
        {
            if (current is null) return;
            try
            {
                System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("StealthPDF-UpdateCheck");
                var json = await http.GetStringAsync(
                    "https://api.github.com/repos/aabhpsy/StealthPDF/releases/latest")
                    .ConfigureAwait(false);

                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl)) return;
                var tag = tagEl.GetString();
                if (string.IsNullOrWhiteSpace(tag)) return;
                if (!Version.TryParse(tag!.TrimStart('v', 'V').Trim(), out var latest)) return;

                var cur = new Version(current.Major, current.Minor, current.Build < 0 ? 0 : current.Build);
                var lat = new Version(latest.Major, latest.Minor, latest.Build < 0 ? 0 : latest.Build);
                if (lat <= cur) return;

                await Dispatcher.BeginInvoke((Action)(() =>
                {
                    _updateTag = $"v{lat.ToString(3)}";
                    AboutUpdateText.Text = $"Update available: {_updateTag}";
                    AboutUpdateButton.Visibility = Visibility.Visible;
                }));
            }
            catch { /* offline, timeout, or API error - quietly do nothing */ }
        }

        private string? _updateTag;   // "vX.Y.Z" of the available update, set by CheckForUpdateAsync

        private void AboutUpdateButton_Click(object sender, RoutedEventArgs e) => DoSelfUpdateAsync();

        // One-click self-update. Releases ship an installer and a portable ZIP, never a bare EXE,
        // so an installed copy downloads StealthPDF-Setup-<version>.exe, checks it against the
        // release's SHA256SUMS.txt, and runs it silently once this process has exited (Inno Setup
        // upgrades in place, keeping the user's settings). A portable copy, or any failure
        // (offline, checksum mismatch), opens the release page so the user can update by hand.
        private async void DoSelfUpdateAsync()
        {
            var tag = _updateTag;
            if (string.IsNullOrEmpty(tag) || App.IsPackaged) return;

            if (_isDirty)
            {
                StealthDialog.Show(this, "Please save your changes before updating.",
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var releasePage = $"https://github.com/aabhpsy/StealthPDF/releases/tag/{tag}";
            var curExe = Process.GetCurrentProcess().MainModule!.FileName;
            var appDir = System.IO.Path.GetDirectoryName(curExe) ?? "";
            // Installed by the setup (has an uninstaller) or by the app's own "Install StealthPDF" into the same
            // folder the setup uses; either way the setup can upgrade it in place.
            bool installed = File.Exists(System.IO.Path.Combine(appDir, "unins000.exe")) ||
                string.Equals(System.IO.Path.GetFullPath(appDir).TrimEnd('\\'), System.IO.Path.GetFullPath(App.InstallDir).TrimEnd('\\'),
                              StringComparison.OrdinalIgnoreCase);

            if (!installed)
            {
                StealthDialog.Show(this,
                    $"StealthPDF {tag} is available.\n\nThis is the portable version, so the release page will open. " +
                    "Download the new portable ZIP and replace this folder with it.",
                    "StealthPDF", MessageBoxButton.OK, MessageBoxImage.Information);
                OpenUrl(releasePage);
                return;
            }

            var confirm = StealthDialog.Show(this,
                $"Download and install StealthPDF {tag}?\n\nThe app will close and reopen automatically.",
                "StealthPDF", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.OK) return;

            AboutUpdateButton.IsEnabled = false;
            AboutUpdateText.Text = "Downloading...";

            string? setupPath = null;
            try
            {
                System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("StealthPDF-UpdateCheck");

                var version   = tag.TrimStart('v', 'V');
                var setupName = $"StealthPDF-Setup-{version}.exe";
                var baseUrl   = $"https://github.com/aabhpsy/StealthPDF/releases/download/{tag}/";

                var setupBytes = await http.GetByteArrayAsync(baseUrl + setupName);
                var sumsTxt    = await http.GetStringAsync(baseUrl + "SHA256SUMS.txt");

                // Lines look like "<hash>  <file>" (sha256sum style) or "<file> <hash>"; accept both,
                // and ignore a byte-order mark, which .NET Framework does not treat as whitespace.
                string? expected = null;
                foreach (var raw in sumsTxt.Replace("\r", "").Split('\n'))
                {
                    var parts = raw.Trim().Trim('\uFEFF').Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    if (parts[^1].Equals(setupName, StringComparison.OrdinalIgnoreCase)) { expected = parts[0]; break; }
                    if (parts[0].Equals(setupName, StringComparison.OrdinalIgnoreCase)) { expected = parts[^1]; break; }
                }
                if (string.IsNullOrEmpty(expected)) throw new Exception("checksum entry not found");

                string actual;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    actual = BitConverter.ToString(sha.ComputeHash(setupBytes)).Replace("-", "");
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("checksum mismatch");

                setupPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"StealthPDF_update_{Guid.NewGuid():N}.exe");
                File.WriteAllBytes(setupPath, setupBytes);
            }
            catch
            {
                // Offline, timed out, or verification failed: restore the button and open the
                // release page so the user can update manually.
                AboutUpdateButton.IsEnabled = true;
                AboutUpdateText.Text = $"Update available: {tag}";
                OpenUrl(releasePage);
                return;
            }

            // Run the installer after we exit, then relaunch reopening the current PDF.
            try
            {
                var reopen = _originalFile ?? _currentFile;
                var pid    = Process.GetCurrentProcess().Id;
                var relArg = string.IsNullOrEmpty(reopen) ? "" : $" \"{reopen}\"";
                var bat    = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"StealthPDF_update_{Guid.NewGuid():N}.bat");

                File.WriteAllText(bat,
                    "@echo off\r\n" +
                    ":wait\r\n" +
                    $"tasklist /fi \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul\r\n" +
                    "if not errorlevel 1 ( ping -n 2 127.0.0.1 >nul & goto wait )\r\n" +
                    $"start \"\" /wait \"{setupPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-\r\n" +
                    $"start \"\" \"{curExe}\"{relArg}\r\n" +
                    $"del \"{setupPath}\" >nul 2>&1\r\n" +
                    "del \"%~f0\" >nul 2>&1\r\n");

                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{bat}\"")
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = true
                });

                Application.Current.Shutdown();
            }
            catch
            {
                AboutUpdateButton.IsEnabled = true;
                AboutUpdateText.Text = $"Update available: {tag}";
            }
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }
}

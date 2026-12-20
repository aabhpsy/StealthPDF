using System;
using System.Windows;

namespace StealthPDF
{
    // View > Dark pages: the toggle and its menu. The look itself is DarkPaper (Services/DarkPaper.cs).
    public partial class MainWindow
    {
        private void InitDarkPages()
        {
            DarkPaper.Enabled = App.GetSetting("DarkPages") == "1";
            SyncDarkPagesMenu();
        }

        private void DarkPages_Click(object sender, RoutedEventArgs e) => ToggleDarkPages();

        private void ToggleDarkPages()
        {
            DarkPaper.Enabled = !DarkPaper.Enabled;
            App.SetSetting("DarkPages", DarkPaper.Enabled ? "1" : "0");
            SyncDarkPagesMenu();
            SetStatus(Loc(DarkPaper.Enabled ? "Str_DarkPages_On" : "Str_DarkPages_Off"));

            // Every cached bitmap was drawn in the other look: drop them all and draw the view again.
            CancelReadAhead();
            foreach (var s in _sessions) s.RenderCache.Clear();
            ApplyPaperToSlots();
            if (_doc is null) return;
            _renderedPrimaryPage = -1;
            int idx = Math.Max(0, PageList.SelectedIndex);
            if (_viewMode == ViewMode.Continuous)
            {
                _ = RenderContinuousPages();
            }
            else
            {
                _secondaryRenderCts?.Cancel();
                RenderPage(_viewMode == ViewMode.Grid ? 0 : idx);
                RefreshPageView(idx);
            }
        }

        private void SyncDarkPagesMenu()
        {
            if (MenuView_DarkPages is not null) MenuView_DarkPages.IsChecked = DarkPaper.Enabled;
        }

        // Page slots already on screen keep the paper colour they were built with; repaint them.
        private void ApplyPaperToSlots()
        {
            var paper = DarkPaper.Paper;
            void Paint(System.Windows.Controls.Panel? panel)
            {
                if (panel is null) return;
                foreach (var child in panel.Children)
                    if (child is System.Windows.Controls.Border b) b.Background = paper;
            }
            Paint(_pageContentPanel);
            Paint(_continuousPanel);
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace StealthPDF
{
    // Fill & Sign mode routing: applies the selected mode to the underlying editing tool and
    // toggles the highlight on the bar. Kept separate from the show/hide file to stay small.
    public partial class MainWindow
    {
        // Switches the underlying editing tool for the chosen mode. Type text starts at 11 pt the
        // first time (a typical form size), then keeps whatever the user picks in the text bar.
        private void ApplyFillSignMode(FillSignMode mode)
        {
            _fillSignMode = mode;
            RefreshFillSignModeButtons();
            switch (mode)
            {
                case FillSignMode.Signature:
                    SetTool(EditTool.Signature);
                    // ToolSignature_Click would recursively toggle Fill & Sign off; open the popup
                    // directly instead.
                    if (_signaturePopup is null) ShowSignaturePopup();
                    if (_fillSignHint is not null) _fillSignHint.Text = Loc("Str_FS_Hint_Signature");
                    SetStatus(Loc("Str_FS_Status_Signature"));
                    break;
                case FillSignMode.Text:
                    if (!_fillSignSizedForFill)
                    {
                        _fillSignPrevFontSize = _textFontSize;
                        _textFontSize = 11;
                        _fillSignSizedForFill = true;
                    }
                    SetTool(EditTool.Text);
                    if (_fillSignHint is not null) _fillSignHint.Text = Loc("Str_FS_Hint_Type");
                    SetStatus(Loc("Str_FS_Status_Type"));
                    break;
            }
        }

        // Highlights the active mode button so users can see which mode is engaged.
        private void RefreshFillSignModeButtons()
        {
            foreach (var b in _fillSignModeButtons)
            {
                if (b.Tag is not FillSignMode m) continue;
                bool active = m == _fillSignMode;
                b.Background = active ? (Brush)FindResource("SelectionBg") : (Brush)FindResource("BgPanel");
                b.Foreground = active ? (Brush)FindResource("SelectionFg") : (Brush)FindResource("TextPrimary");
            }
        }

        // Tears down the bar and returns to Select mode. Also closes the signature popup if it's
        // still open, so exiting cleans up every side panel the tool spawned.
        private void ExitFillSign()
        {
            if (_fillSignBar is null) return;
            var host = _fillSignBar.Parent as Panel;
            host?.Children.Remove(_fillSignBar);
            _fillSignBar = null;
            _fillSignHint = null;
            _fillSignModeButtons.Clear();
            PageContentPad.Padding = new Thickness(12);
            // Put back the user's usual text size, unless they picked a new one while here.
            if (_fillSignSizedForFill && _textFontSize == 11 && _fillSignPrevFontSize > 0)
                _textFontSize = _fillSignPrevFontSize;
            _fillSignSizedForFill = false;
            if (_signaturePopup is not null) HideSignaturePopup();
            if (_currentTool is EditTool.Signature or EditTool.Text) SetTool(EditTool.Select);
            SetStatus("");
        }
    }
}

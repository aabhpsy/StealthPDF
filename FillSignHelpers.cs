using System.Windows;
using System.Windows.Controls;

namespace StealthPDF
{
    // Control factory for the Fill & Sign bar, kept apart so FillSign.cs stays about show/hide.
    public partial class MainWindow
    {
        private Button FillSignModeButton(string label, string glyph, FillSignMode mode, string tooltip)
        {
            var btn = new Button
            {
                Padding = new Thickness(10, 3, 10, 3), Height = 26,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Style = TryFindResource("DarkButton") as Style,
                FontFamily = UiKit.UiFont, FontSize = 11, Tag = mode,
                ToolTip = tooltip,
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = UiKit.IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            sp.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            btn.Content = sp;
            btn.Click += (_, _2) => ApplyFillSignMode(mode);
            _fillSignModeButtons.Add(btn);
            return btn;
        }
    }
}

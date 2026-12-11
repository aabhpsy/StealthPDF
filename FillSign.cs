using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace StealthPDF
{
    // ============================================================
    // Fill & Sign - one place to sign a document and type onto it
    // ============================================================
    //
    // A small bar along the bottom of the page area with two modes:
    //   1. Sign      - opens the signature popup (pick, draw or import), then click to place.
    //   2. Type text - the Text tool: click anywhere and type. Font, size, colour, bold, italic,
    //                  underline and strikethrough live in the usual text bar at the top, the same
    //                  bar the Text tool always uses, so there is one set of text controls to learn.
    // When the PDF has its own fillable boxes (an AcroForm), the bar says so: those boxes are
    // always live, in any tool, so the user just clicks one and types.
    public partial class MainWindow
    {
        private Border? _fillSignBar;
        private TextBlock? _fillSignHint;
        private readonly List<Button> _fillSignModeButtons = [];
        private enum FillSignMode { Signature, Text }
        private FillSignMode _fillSignMode = FillSignMode.Signature;
        private bool _fillSignSizedForFill;
        private double _fillSignPrevFontSize;

        private void ToolFillSign_Click(object sender, RoutedEventArgs e)
        {
            if (_doc is null) { SetStatus(Loc("Str_Tf_NoRender")); return; }
            if (_fillSignBar is not null) { ExitFillSign(); return; }
            ShowFillSignBar();
            ApplyFillSignMode(FillSignMode.Signature);
        }

        // Builds and shows the Fill & Sign bar at the bottom centre of the page area. The top of the
        // page area already holds the text bar and the signature popup, so the bottom keeps them apart.
        private void ShowFillSignBar()
        {
            var host = PagePreviewPanel.Parent as Grid;
            if (host is null) return;

            var bar = new Border
            {
                Background = (Brush)FindResource("BgPanel"),
                BorderBrush = (Brush)FindResource("BorderDim"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12, 0, 12, 14),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 12, ShadowDepth = 2, Opacity = 0.35, Color = Colors.Black
                },
            };
            Panel.SetZIndex(bar, 100);

            _fillSignModeButtons.Clear();
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(FillSignModeButton(Loc("Str_FS_Mode_Signature"), "", FillSignMode.Signature, Loc("Str_FS_TT_Signature")));
            row.Children.Add(FillSignModeButton(Loc("Str_FS_Mode_Type"),      "", FillSignMode.Text,      Loc("Str_FS_TT_Type")));
            row.Children.Add(new Rectangle { Width = 1, Fill = (Brush)FindResource("BorderDim"), Margin = new Thickness(8, 4, 10, 4) });

            _fillSignHint = new TextBlock
            {
                FontFamily = UiKit.UiFont, FontSize = 11,
                Foreground = (Brush)FindResource("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 340,
                Margin = new Thickness(0, 0, 10, 0),
            };
            row.Children.Add(_fillSignHint);

            var exitBtn = new Button
            {
                Content = Loc("Str_FS_Exit"),
                Padding = new Thickness(12, 3, 12, 3), Height = 26,
                VerticalAlignment = VerticalAlignment.Center,
                Style = TryFindResource("DarkButton") as Style,
                FontFamily = UiKit.UiFont, FontSize = 11,
            };
            exitBtn.Click += (_, _2) => ExitFillSign();
            row.Children.Add(exitBtn);

            var outer = new StackPanel();
            outer.Children.Add(row);

            // A PDF with its own form boxes gets a line saying so, since those boxes are the easiest
            // way to fill it and are easy to miss on a busy page.
            if (DocHasFormFields())
            {
                outer.Children.Add(new TextBlock
                {
                    Text = Loc("Str_FS_HasFields"),
                    FontFamily = UiKit.UiFont, FontSize = 11,
                    Foreground = (Brush)FindResource("Accent"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 560,
                    Margin = new Thickness(2, 6, 2, 0),
                });
            }

            bar.Child = outer;
            host.Children.Add(bar);
            _fillSignBar = bar;

            // Leave room under the last page so the bar never covers it (signature lines are often
            // at the very bottom). Undone in ExitFillSign.
            bar.SizeChanged += (_, _2) =>
            {
                if (_fillSignBar == bar)
                    PageContentPad.Padding = new Thickness(12, 12, 12, 12 + bar.ActualHeight + bar.Margin.Bottom);
            };
        }

        // True when the open PDF declares fillable form fields (an AcroForm with at least one field).
        private bool DocHasFormFields()
        {
            try
            {
                var acro = _doc?.Internals.Catalog.Elements.GetDictionary("/AcroForm");
                var fields = acro?.Elements.GetArray("/Fields");
                return fields is not null && fields.Elements.Count > 0;
            }
            catch { return false; }
        }
    }
}

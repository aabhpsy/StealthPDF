using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace StealthPDF
{
    public partial class MainWindow
    {
        // Help > How to use StealthPDF (F1). Opens the offline guide, optionally at one topic.
        private void Guide_Click(object sender, RoutedEventArgs e) => OpenGuide();

        // owner: the window to show the guide over. From another dialog (the Stamp window) the guide is
        // read-only, without "Try it now", because that dialog is already open.
        internal void OpenGuide(string? topic = null, Window? owner = null)
        {
            bool fromHere = owner is null || ReferenceEquals(owner, this);
            var topics = new List<GuideTopic>
            {
                new("Open",      "\uE8DA", null, false, () => Open_Click(this, new RoutedEventArgs())),
                new("Create",    "\uE8A5", null, false, () => CreateFromFiles_Click(this, new RoutedEventArgs())),
                new("Scan",      "\uE8FE", null, false, () => Scan_Click(this, new RoutedEventArgs())),
                new("FillSign",  "\uE929", null, true,  () => { if (_fillSignBar is null) ToolFillSign_Click(this, new RoutedEventArgs()); }),
                new("Annotate",  "\uE7E6", null, true,  () => SetTool(EditTool.Highlight)),
                new("EditText",  "\uE70F", null, true,  () => ToolEdit_Click(this, new RoutedEventArgs())),
                new("Stamp",     null, StampIconData, true, () => ToolStamp_Click(this, new RoutedEventArgs())),
                new("Pages",     "\uE8E5", null, false, null),
                new("Redact",    "\uE8F8", null, true,  () => OpenRedactDialog()),
                new("Compress",  "\uF012", null, true,  () => Compress_Click(this, new RoutedEventArgs())),
                new("Unlock",    "\uE785", null, true,  () => RemovePassword_Click(this, new RoutedEventArgs())),
                new("HiddenInfo", "\uE72E", null, true, () => OpenHiddenInfoDialog()),
                new("Ocr",       "\uEE6F", null, true,  () => OcrPageToClipboard(PageList.SelectedIndex)),
                new("DarkPages", "\uE708", null, true,  () => { if (!DarkPaper.Enabled) ToggleDarkPages(); }),
                new("Save",      "\uE74E", null, true,  null),
            };
            if (!fromHere) topics = topics.ConvertAll(t => t with { TryIt = null });
            var win = new GuideWindow(owner ?? this, topics, () => _doc is not null,
                fromHere ? () => { if (ShortcutOverlay.Visibility != Visibility.Visible) FadeOverlayIn(ShortcutOverlay); }
                         : null);
            win.Select(topic);
            win.ShowDialog();
            win.PendingAction?.Invoke();
        }

        // Same rubber stamp drawing as the toolbar's Stamp button (Segoe MDL2 has no stamp glyph).
        internal const string StampIconData =
            "M9,2 H15 A2,2 0 0 1 17,4 V7.2 H7 V4 A2,2 0 0 1 9,2 Z M6.6,8.4 H17.4 L19.2,13.9 H4.8 Z " +
            "M3.4,15.1 H20.6 A0.9,0.9 0 0 1 21.5,16 V17.9 A0.9,0.9 0 0 1 20.6,18.8 H3.4 A0.9,0.9 0 0 1 2.5,17.9 V16 " +
            "A0.9,0.9 0 0 1 3.4,15.1 Z M3,20.6 H21 V22 H3 Z";

        // ---- Tools > Recognize text (OCR) submenu ----

        private void OcrRegionMenu_Click(object sender, RoutedEventArgs e) => BeginOcrRegion();
        private void OcrSearchableMenu_Click(object sender, RoutedEventArgs e) => MakeSearchablePdf();
        private void OcrExtractMenu_Click(object sender, RoutedEventArgs e) => ExtractAllText();

        // Rebuilds the Language entry each time the submenu opens, so it shows the current choice.
        private void OcrToolsMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, MenuTools_Ocr)) return;   // ignore nested submenus
            int sep = MenuTools_Ocr.Items.IndexOf(MenuTools_OcrLangSep);
            while (MenuTools_Ocr.Items.Count > sep + 1) MenuTools_Ocr.Items.RemoveAt(sep + 1);
            try { MenuTools_Ocr.Items.Add(BuildLanguageMenu()); }
            catch (Exception ex) { SetStatus(ex.Message); }
        }
    }

    internal sealed record GuideTopic(string Key, string? Glyph, string? PathData, bool NeedsDoc, Action? TryIt);

    // The offline "How to use" guide: topics on the left, the chosen topic on the right. Every topic shows
    // the same icon the toolbar uses, the menu path, short steps and a tip, plus a "Try it now" button that
    // closes the guide and opens the tool.
    internal sealed class GuideWindow : Window
    {
        private readonly List<GuideTopic> _topics;
        private readonly Func<bool> _hasDoc;
        private readonly Action? _showShortcuts;
        private readonly StackPanel _list = new();
        private readonly StackPanel _content = new() { Margin = new Thickness(22, 4, 18, 16) };
        private readonly ScrollViewer _contentScroll;
        private readonly List<(GuideTopic Topic, Border Row)> _rows = new();
        private GuideTopic? _current;

        // Set when the user presses "Try it now"; MainWindow runs it after the guide has closed.
        public Action? PendingAction { get; private set; }

        private static string S(string key) => Application.Current.TryFindResource(key) as string ?? key;
        private static string? Opt(string key) => Application.Current.TryFindResource(key) as string;

        public GuideWindow(Window owner, List<GuideTopic> topics, Func<bool> hasDoc, Action? showShortcuts)
        {
            _topics = topics;
            _hasDoc = hasDoc;
            _showShortcuts = showShortcuts;

            // "StealthPDF - " is the DialogChrome wordmark sentinel; keep it.
            Title = "StealthPDF - " + S("Str_Guide_Title");
            Width = 880;
            Height = 600;
            MinWidth = 640;
            MinHeight = 420;
            DialogChrome.Configure(this, owner, resizable: true);

            if (owner.TryFindResource(typeof(System.Windows.Controls.Primitives.ScrollBar)) is Style sb)
                Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = sb;

            var root = new DockPanel();

            // Left: topic list.
            var left = new DockPanel { Width = 250 };
            var intro = new TextBlock
            {
                Text = S("Str_Guide_Intro"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Margin = new Thickness(16, 6, 12, 10),
                Foreground = UiKit.Brush("TextSecondary")
            };
            DockPanel.SetDock(intro, Dock.Top);
            left.Children.Add(intro);

            if (_showShortcuts is { } openShortcuts)
            {
                var leftFooter = new StackPanel { Margin = new Thickness(16, 8, 12, 14) };
                leftFooter.Children.Add(UiKit.LinkLabel(S("Str_Guide_Shortcuts"), () => { Close(); openShortcuts(); }));
                DockPanel.SetDock(leftFooter, Dock.Bottom);
                left.Children.Add(leftFooter);
            }

            foreach (var t in _topics) _list.Children.Add(MakeRow(t));
            left.Children.Add(new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _list,
                Padding = new Thickness(8, 0, 4, 0)
            });
            DockPanel.SetDock(left, Dock.Left);
            root.Children.Add(left);

            var divider = new Rectangle { Width = 1, Margin = new Thickness(0, 4, 0, 14) };
            divider.SetResourceReference(Shape.FillProperty, "BorderDim");
            DockPanel.SetDock(divider, Dock.Left);
            root.Children.Add(divider);

            // Right: the selected topic.
            _contentScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _content };
            root.Children.Add(_contentScroll);

            Content = DialogChrome.Frame(this, Owner, "StealthPDF - " + S("Str_Guide_Title"), Close, root);

            // Up/Down walk the topics, like a list.
            PreviewKeyDown += (_, e) =>
            {
                if (_current is null) return;
                int i = _topics.IndexOf(_current);
                if (e.Key == Key.Down && i < _topics.Count - 1) { ShowTopic(_topics[i + 1]); e.Handled = true; }
                else if (e.Key == Key.Up && i > 0) { ShowTopic(_topics[i - 1]); e.Handled = true; }
            };
        }

        public void Select(string? key)
        {
            var t = _topics.Find(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)) ?? _topics[0];
            ShowTopic(t);
        }

        private Border MakeRow(GuideTopic t)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = MakeIcon(t, 16);
            icon.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(icon);
            row.Children.Add(new TextBlock
            {
                Text = S($"Str_Guide_{t.Key}_Title"),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = UiKit.Brush("TextPrimary")
            });
            var border = new Border
            {
                Child = row,
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 1, 0, 1),
                CornerRadius = UiKit.RadControl,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            border.MouseEnter += (_, _) => { if (!ReferenceEquals(_current, t)) border.Background = UiKit.Brush("BgHover"); };
            border.MouseLeave += (_, _) => { if (!ReferenceEquals(_current, t)) border.Background = Brushes.Transparent; };
            border.MouseLeftButtonUp += (_, _) => ShowTopic(t);
            _rows.Add((t, border));
            return border;
        }

        private static FrameworkElement MakeIcon(GuideTopic t, double size)
        {
            if (t.PathData is not null)
            {
                var path = new System.Windows.Shapes.Path { Data = Geometry.Parse(t.PathData), Stretch = Stretch.Uniform };
                path.SetResourceReference(Shape.FillProperty, "TextPrimary");
                return new Viewbox { Width = size, Height = size, Child = path, VerticalAlignment = VerticalAlignment.Center };
            }
            var tb = new TextBlock
            {
                Text = t.Glyph ?? "",
                FontFamily = UiKit.IconFont,
                FontSize = size,
                Width = size + 2,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            return tb;
        }

        private void ShowTopic(GuideTopic t)
        {
            _current = t;
            foreach (var (topic, row) in _rows)
                row.Background = ReferenceEquals(topic, t) ? UiKit.Brush("AccentDim") : Brushes.Transparent;

            _content.Children.Clear();
            string k = $"Str_Guide_{t.Key}";

            _content.Children.Add(new TextBlock
            {
                Text = S(k + "_Title"),
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = UiKit.Brush("TextPrimary"),
                Margin = new Thickness(0, 4, 0, 4)
            });
            _content.Children.Add(Para(S(k + "_What"), secondary: true));

            // Where: the toolbar icon in a tile beside the menu path, so it can be matched to the toolbar.
            _content.Children.Add(Heading(S("Str_Guide_Where")));
            var whereRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var tile = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = UiKit.RadCard,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = MakeIcon(t, 20)
            };
            ((FrameworkElement)tile.Child).HorizontalAlignment = HorizontalAlignment.Center;
            tile.SetResourceReference(Border.BackgroundProperty, "BgPanel");
            tile.SetResourceReference(Border.BorderBrushProperty, "BorderDim");
            DockPanel.SetDock(tile, Dock.Left);
            whereRow.Children.Add(tile);
            var where = Para(S(k + "_Where"));
            where.VerticalAlignment = VerticalAlignment.Center;
            where.Margin = new Thickness(0);
            whereRow.Children.Add(where);
            _content.Children.Add(whereRow);

            // Steps, numbered.
            _content.Children.Add(Heading(S("Str_Guide_Steps")));
            for (int i = 1; i <= 9; i++)
            {
                var step = Opt($"{k}_S{i}");
                if (step is null) break;
                var line = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var num = new TextBlock
                {
                    Text = i.ToString(),
                    Width = 22,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = UiKit.Brush("Accent")
                };
                DockPanel.SetDock(num, Dock.Left);
                line.Children.Add(num);
                var body = Para(step);
                body.Margin = new Thickness(0);
                line.Children.Add(body);
                _content.Children.Add(line);
            }

            if (Opt(k + "_Tip") is { } tip)
            {
                var tipBox = new Border
                {
                    CornerRadius = UiKit.RadCard,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 8, 0, 0)
                };
                tipBox.SetResourceReference(Border.BackgroundProperty, "BgPanel");
                tipBox.SetResourceReference(Border.BorderBrushProperty, "BorderDim");
                var tipStack = new StackPanel();
                var tipHead = Heading(S("Str_Guide_Tip"));
                tipHead.Margin = new Thickness(0, 0, 0, 4);
                tipStack.Children.Add(tipHead);
                var tipText = Para(tip);
                tipText.Margin = new Thickness(0);
                tipStack.Children.Add(tipText);
                tipBox.Child = tipStack;
                _content.Children.Add(tipBox);
            }

            if (t.TryIt is not null)
            {
                bool ready = !t.NeedsDoc || _hasDoc();
                var btn = UiKit.Make(ready ? S("Str_Guide_TryIt") : S("Str_Guide_OpenFirst"), ready);
                btn.IsEnabled = ready;
                btn.HorizontalAlignment = HorizontalAlignment.Left;
                btn.Margin = new Thickness(0, 16, 0, 0);
                btn.Click += (_, _) => { PendingAction = t.TryIt; Close(); };
                _content.Children.Add(btn);
            }

            _contentScroll.ScrollToTop();
        }

        private static TextBlock Heading(string text) => new()
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiKit.Brush("TextSecondary"),
            Margin = new Thickness(0, 16, 0, 8)
        };

        private static TextBlock Para(string text, bool secondary = false) => new()
        {
            Text = text,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = UiKit.Brush(secondary ? "TextSecondary" : "TextPrimary"),
            Margin = new Thickness(0, 0, 0, 4)
        };
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace StealthPDF
{
    // Command search (Ctrl+K, or Help > Search commands…): type a few letters to find any menu
    // command, see where it lives and its shortcut, and run it with Enter. The list is read from the
    // menu bar each time it opens, so new menu items show up by themselves and translations follow
    // the chosen language. Idea borrowed from Darkline's command palette (anomalyco/darkline); no code
    // copied.
    public partial class MainWindow
    {
        private sealed class CommandEntry
        {
            public MenuItem Item = null!;
            public string Title = "";
            public string Where = "";
            public string Shortcut = "";
            public string Haystack = "";
        }

        private Window? _commandSearch;

        private void CommandSearch_Click(object sender, RoutedEventArgs e) => ToggleCommandSearch();

        private void ToggleCommandSearch()
        {
            if (_commandSearch != null) { _commandSearch.Close(); return; }   // only while it isn't active
            var entries = CollectCommands();
            if (entries.Count == 0) return;

            Brush B(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
            var fg = B("TextPrimary", Brushes.Black);
            var dim = B("TextSecondary", Brushes.Gray);
            var accent = B("Accent", Brushes.SteelBlue);

            var box = new TextBox
            {
                FontSize = 15, Padding = new Thickness(8, 6, 8, 6), BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = B("BorderDim", Brushes.LightGray), Background = Brushes.Transparent, Foreground = fg,
                CaretBrush = fg,
            };
            System.Windows.Automation.AutomationProperties.SetName(box, Loc("Str_Cmd_Placeholder"));
            var hint = new TextBlock
            {
                Text = Loc("Str_Cmd_Placeholder"), FontSize = 15, Foreground = dim, IsHitTestVisible = false,
                Margin = new Thickness(11, 7, 0, 0),
            };
            var list = new ListBox
            {
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, MaxHeight = 360,
                Margin = new Thickness(0, 4, 0, 0), Foreground = fg,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            var empty = new TextBlock
            {
                Text = Loc("Str_Cmd_None"), Foreground = dim, Margin = new Thickness(10, 10, 10, 12),
                TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            };

            UIElement Row(CommandEntry c)
            {
                var g = new Grid { Margin = new Thickness(4, 3, 4, 3) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel();
                left.Children.Add(new TextBlock { Text = c.Title, Foreground = fg, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
                left.Children.Add(new TextBlock { Text = c.Where, Foreground = dim, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
                g.Children.Add(left);
                if (c.Shortcut.Length > 0)
                {
                    var key = new TextBlock { Text = c.Shortcut, Foreground = dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 2, 0) };
                    Grid.SetColumn(key, 1);
                    g.Children.Add(key);
                }
                return new ListBoxItem { Content = g, Tag = c, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            }

            void Filter()
            {
                hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                var words = box.Text.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var hits = entries.Where(c => words.All(w => c.Haystack.Contains(w)))
                                  // Titles that start with what was typed come first.
                                  .OrderBy(c => words.Length > 0 && c.Title.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                                  .ToList();
                list.Items.Clear();
                foreach (var c in hits) list.Items.Add(Row(c));
                empty.Visibility = hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (list.Items.Count > 0) list.SelectedIndex = 0;
            }

            var top = new Grid();
            top.Children.Add(box);
            top.Children.Add(hint);
            var panel = new StackPanel { Margin = new Thickness(10) };
            panel.Children.Add(top);
            panel.Children.Add(list);
            panel.Children.Add(empty);

            var win = new Window
            {
                Owner = this, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Width = 520, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = Loc("Str_Cmd_Title"),
                Content = new Border
                {
                    Background = B("BgFlyout", Brushes.White), BorderBrush = B("PaneBorder", Brushes.Gray), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Child = panel, Effect = UiKit.ShadowDialog(), Margin = new Thickness(16),
                },
            };
            bool closing = false, giveFocusBack = false;
            void CloseSearch(bool backToApp)
            {
                if (closing) return;
                giveFocusBack = backToApp;
                win.Close();
            }

            void Run(CommandEntry? c)
            {
                CloseSearch(true);
                if (c == null || !c.Item.IsEnabled) return;
                // After the search window is gone, so a dialog the command opens gets the focus.
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, (Action)(() =>
                {
                    if (c.Item.IsCheckable) c.Item.IsChecked = !c.Item.IsChecked;   // as a menu click would
                    c.Item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, c.Item));
                }));
            }

            box.TextChanged += (_, _) => Filter();
            win.PreviewKeyDown += (_, e) =>
            {
                int n = list.Items.Count;
                if (e.Key == Key.Down && n > 0) { list.SelectedIndex = (list.SelectedIndex + 1) % n; list.ScrollIntoView(list.SelectedItem); e.Handled = true; }
                else if (e.Key == Key.Up && n > 0) { list.SelectedIndex = (list.SelectedIndex - 1 + n) % n; list.ScrollIntoView(list.SelectedItem); e.Handled = true; }
                else if (e.Key == Key.Enter) { Run((list.SelectedItem as ListBoxItem)?.Tag as CommandEntry); e.Handled = true; }
                else if (e.Key == Key.Escape || (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)) { CloseSearch(true); e.Handled = true; }
            };
            list.MouseLeftButtonUp += (_, _) => Run((list.SelectedItem as ListBoxItem)?.Tag as CommandEntry);
            // Clicking elsewhere (or switching apps) closes it without pulling StealthPDF to the front.
            win.Deactivated += (_, _) => CloseSearch(false);
            win.Closing += (_, _) => closing = true;
            win.Closed += (_, _) => { _commandSearch = null; if (giveFocusBack) Activate(); };

            Filter();
            _commandSearch = win;
            win.Show();
            box.Focus();
        }

        // Every runnable leaf of the menu bar, with its menu path. Submenus that fill themselves when
        // opened (recent files, OCR languages) are listed with whatever they hold right now.
        private List<CommandEntry> CollectCommands()
        {
            var found = new List<CommandEntry>();
            void Walk(ItemsControl parent, string path)
            {
                foreach (var obj in parent.Items)
                {
                    // The OCR language list below this separator is rebuilt each time its menu opens.
                    if (ReferenceEquals(obj, MenuTools_OcrLangSep)) break;
                    if (obj is not MenuItem mi || mi.Visibility != Visibility.Visible) continue;
                    string title = CleanHeader(mi.Header);
                    if (title.Length == 0) continue;
                    if (mi.HasItems)
                    {
                        Walk(mi, path.Length == 0 ? title : path + " \u203A " + title);
                        continue;
                    }
                    if (!mi.IsEnabled || mi == MenuHelp_CommandSearch) continue;
                    string shortcut = mi.InputGestureText ?? "";
                    found.Add(new CommandEntry
                    {
                        Item = mi, Title = title, Where = path, Shortcut = shortcut,
                        Haystack = (title + " " + path + " " + shortcut).ToLowerInvariant(),
                    });
                }
            }
            if (MainMenu != null) Walk(MainMenu, "");
            return found;
        }

        // Menu headers are strings from the language file; "_File" marks the access key.
        private static string CleanHeader(object? header)
        {
            string s = header as string ?? (header as TextBlock)?.Text ?? "";
            return s.Replace("__", "\u0001").Replace("_", "").Replace("\u0001", "_").Trim();
        }
    }
}

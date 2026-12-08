using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// The appearance window (macOS <c>ThemeSettingsSheet</c>, 560×560): the language, the terminals' font and size, a
/// row of favourite themes, and the searchable list of all themes. A pick applies at once, as on macOS; Done closes.
/// </summary>
/// <remarks>
/// <para>The language is stored and applied to text made from then on: this window, menus, alerts and editors. The
/// main window's toolbar, sidebar and tab bar keep the language they were made in until the app starts again
/// (docs/WINDOWS_PORT.ko.md, 52).</para>
/// <para>Automation ids: <c>appearance-language-system</c>, <c>-english</c>, <c>-korean</c>; <c>appearance-font</c>,
/// <c>appearance-font-size</c> (a slider), <c>appearance-apply</c>; <c>appearance-favorite-&lt;n&gt;</c>;
/// <c>appearance-search</c>; <c>appearance-theme-&lt;n&gt;</c>, the list's rows from 0 as it is filtered;
/// <c>appearance-done</c>.</para>
/// </remarks>
internal sealed class AppearanceDialog : Window
{
    /// <summary>macOS <c>popularThemes</c>; a name the catalog lacks is left out, as there.</summary>
    private static readonly string[] Favorites =
    [
        "Catppuccin Mocha", "TokyoNight", "Dracula", "Nord", "Gruvbox Dark", "Atom One Dark", "Catppuccin Latte",
        "Solarized Dark Higher Contrast",
    ];

    private readonly AppCoordinator _coordinator;
    private readonly TextBox _font;
    private readonly Slider _size;
    private readonly TextBlock _sizeLabel = new() { FontSize = 11, Foreground = Brushes.Gray };
    private readonly TextBox _search = new() { Padding = new Thickness(4, 3, 4, 3) };
    private readonly StackPanel _list = new();
    private readonly Dictionary<AppLanguage, ToggleButton> _languages = [];

    public AppearanceDialog(AppCoordinator coordinator)
    {
        _coordinator = coordinator;
        var appearance = coordinator.Store.Appearance;
        Title = L10n.Tr("theme.title");
        Width = 560;
        Height = 560;
        MinWidth = 480;
        MinHeight = 420;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        EditorForm.WithoutMinimize(this);
        AutomationProperties.SetAutomationId(this, "appearance-window");

        var done = EditorForm.Button(L10n.Tr("common.done"), "appearance-done", isDefault: true, isCancel: true);
        done.Click += (_, _) => Close();
        var header = new DockPanel { Margin = new Thickness(16, 14, 16, 12) };
        DockPanel.SetDock(done, Dock.Right);
        header.Children.Add(done);
        header.Children.Add(new TextBlock { Text = L10n.Tr("theme.title"), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var form = new DockPanel { Margin = new Thickness(16) };

        // The language.
        var languageRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var languageButtons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (language, id) in new[] { (AppLanguage.System, "system"), (AppLanguage.English, "english"), (AppLanguage.Korean, "korean") })
        {
            var button = new ToggleButton { Content = language.DisplayName, MinWidth = 90, Padding = new Thickness(8, 3, 8, 3), IsChecked = appearance.Language == language };
            AutomationProperties.SetAutomationId(button, $"appearance-language-{id}");
            button.Click += (_, _) => PickLanguage(language);
            _languages[language] = button;
            languageButtons.Children.Add(button);
        }
        DockPanel.SetDock(languageButtons, Dock.Right);
        languageRow.Children.Add(languageButtons);
        languageRow.Children.Add(new TextBlock { Text = L10n.Tr("language.title"), FontWeight = FontWeights.SemiBold, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(languageRow, Dock.Top);
        form.Children.Add(languageRow);

        // The font: applied with Apply or Enter in the box, and when the slider is let go.
        var fontRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var apply = EditorForm.Button(L10n.Tr("theme.apply_font"), "appearance-apply");
        apply.VerticalAlignment = VerticalAlignment.Bottom;
        apply.Click += (_, _) => ApplyFont();
        DockPanel.SetDock(apply, Dock.Right);
        fontRow.Children.Add(apply);
        _size = new Slider { Minimum = 9, Maximum = 28, SmallChange = 1, LargeChange = 1, IsSnapToTickEnabled = true, TickFrequency = 1, Width = 170, Value = Math.Clamp(appearance.FontSize, 9, 28) };
        AutomationProperties.SetAutomationId(_size, "appearance-font-size");
        _size.ValueChanged += (_, _) => ShowSize();
        _size.LostMouseCapture += (_, _) => ApplyFont();
        var sizeBox = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        sizeBox.Children.Add(_sizeLabel);
        sizeBox.Children.Add(_size);
        DockPanel.SetDock(sizeBox, Dock.Right);
        fontRow.Children.Add(sizeBox);
        _font = new TextBox { Text = appearance.FontFamily, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(4, 3, 4, 3) };
        AutomationProperties.SetAutomationId(_font, "appearance-font");
        AutomationProperties.SetName(_font, L10n.Tr("theme.font_family"));
        _font.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            ApplyFont();
        };
        var fontBox = new StackPanel();
        fontBox.Children.Add(new TextBlock { Text = L10n.Tr("theme.font_family"), FontSize = 11, Foreground = Brushes.Gray });
        fontBox.Children.Add(_font);
        fontRow.Children.Add(fontBox);
        DockPanel.SetDock(fontRow, Dock.Top);
        form.Children.Add(fontRow);
        ShowSize();

        // The favourites.
        var favorites = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var n = 0;
        foreach (var name in Favorites)
        {
            if (TerminalThemeCatalog.Theme(name) is not { } theme) continue;
            var chip = new Button { Content = Swatch(theme, theme.Name, small: true), Padding = new Thickness(6, 2, 8, 2), Margin = new Thickness(0, 0, 6, 6) };
            AutomationProperties.SetAutomationId(chip, $"appearance-favorite-{n++}");
            AutomationProperties.SetName(chip, theme.Name);
            chip.Click += (_, _) => PickTheme(theme);
            favorites.Children.Add(chip);
        }
        DockPanel.SetDock(favorites, Dock.Top);
        form.Children.Add(favorites);

        // The search and the list.
        AutomationProperties.SetAutomationId(_search, "appearance-search");
        AutomationProperties.SetName(_search, L10n.Tr("theme.search_placeholder"));
        _search.TextChanged += (_, _) => Fill();
        DockPanel.SetDock(_search, Dock.Top);
        form.Children.Add(_search);
        form.Children.Add(new Border
        {
            BorderBrush = Brushes.Gainsboro,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 8, 0, 0),
            Child = new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false },
        });

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        var line = new Border { Height = 1, Background = Brushes.Gainsboro };
        DockPanel.SetDock(line, Dock.Top);
        layout.Children.Add(line);
        layout.Children.Add(form);
        Content = layout;
        Fill();
        Loaded += (_, _) => _search.Focus();
    }

    /// <summary>The list as the search filters it, the shown theme marked.</summary>
    private void Fill()
    {
        _list.Children.Clear();
        var selected = _coordinator.Theme.Name;
        var i = 0;
        foreach (var theme in TerminalThemeCatalog.Search(_search.Text))
        {
            var isSelected = theme.Name == selected;
            var row = new Button
            {
                Content = Swatch(theme, isSelected ? $"{theme.Name}  ✓" : theme.Name, small: false),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 3, 8, 3),
                Background = isSelected ? new SolidColorBrush(Color.FromArgb(0x30, 0x3B, 0x82, 0xF6)) : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            };
            AutomationProperties.SetAutomationId(row, $"appearance-theme-{i++}");
            AutomationProperties.SetName(row, theme.Name);
            row.Click += (_, _) => PickTheme(theme);
            _list.Children.Add(row);
        }
    }

    /// <summary>The theme's background with "Aa" in its foreground, and (in the list) four of its colours.</summary>
    private static StackPanel Swatch(TerminalTheme theme, string text, bool small)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new Border
        {
            Width = small ? 12 : 24,
            Height = small ? 12 : 18,
            CornerRadius = new CornerRadius(small ? 6 : 3),
            Background = Brush(theme.Background),
            BorderBrush = Brushes.Silver,
            BorderThickness = new Thickness(0.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = small ? null : new TextBlock { Text = "Aa", FontSize = 9, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Consolas"), Foreground = Brush(theme.Foreground), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        if (!small)
        {
            foreach (var index in new[] { 1, 2, 4, 5 })
            {
                if (theme.Palette.TryGetValue(index, out var hex))
                {
                    panel.Children.Add(new Border { Width = 8, Height = 18, CornerRadius = new CornerRadius(2), Background = Brush(hex), Margin = new Thickness(2, 0, 0, 0) });
                }
            }
        }
        panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = small ? 11 : 12.5 });
        return panel;
    }

    private static Brush Brush(string hex) =>
        TerminalTheme.ParseHex(hex) is { } rgb ? new SolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B)) : Brushes.Transparent;

    private void ShowSize() => _sizeLabel.Text = L10n.Tr("theme.font_size", (int)_size.Value);

    private void PickTheme(TerminalTheme theme)
    {
        _coordinator.UpdateAppearance(_coordinator.Store.Appearance with { ThemeName = theme.Name });
        Fill();
    }

    private void PickLanguage(AppLanguage language)
    {
        foreach (var (each, button) in _languages) button.IsChecked = each == language;
        _coordinator.UpdateLanguage(language);
    }

    private void ApplyFont() =>
        _coordinator.UpdateAppearance(_coordinator.Store.Appearance with { FontFamily = _font.Text.Trim(), FontSize = _size.Value });
}

using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The theme catalog against the macOS app's (libghostty-spm GhosttyTheme at the revision in Package.resolved), and
/// a theme given to a terminal that already shows text.
/// </summary>
public class TerminalThemeTests
{
    [Fact]
    public void TheCatalogIsTheMacOSOneInItsOrder()
    {
        var themes = TerminalThemeCatalog.AllThemes;
        // ThemeCatalog_Generated.swift lists 485, the first ._0x96f.
        Assert.Equal(485, themes.Count);
        Assert.Equal("0x96f", themes[0].Name);
        Assert.Equal(themes.Count, themes.Select(theme => theme.Name).Distinct().Count());
        Assert.All(themes, theme => Assert.Equal(16, theme.Palette.Count));

        // Themes_C.swift, catppuccin_Mocha.
        var mocha = Assert.IsType<TerminalTheme>(TerminalThemeCatalog.Theme("Catppuccin Mocha"));
        Assert.Equal(("1e1e2e", "cdd6f4", "f5e0dc", "1e1e2e"), (mocha.Background, mocha.Foreground, mocha.CursorColor, mocha.CursorText));
        Assert.Equal(("585b70", "cdd6f4"), (mocha.SelectionBackground, mocha.SelectionForeground));
        Assert.Equal(["45475a", "f38ba8", "a6e3a1", "f9e2af", "89b4fa", "f5c2e7", "94e2d5", "a6adc8",
            "585b70", "f37799", "89d88b", "ebd391", "74a8fc", "f2aede", "6bd7ca", "bac2de"],
            Enumerable.Range(0, 16).Select(i => mocha.Palette[i]));
        Assert.True(mocha.IsDark);
        Assert.False(TerminalThemeCatalog.Theme("Catppuccin Latte")!.IsDark);
    }

    [Fact]
    public void ANameResolvesAsMacOSDoes()
    {
        Assert.Equal("Dracula", TerminalThemeCatalog.Resolve("Dracula").Name);
        Assert.Equal("Dracula", TerminalThemeCatalog.Resolve("dracula").Name);
        Assert.Equal("Catppuccin Mocha", TerminalThemeCatalog.Resolve("No Such Theme").Name);
        Assert.Equal("Catppuccin Mocha", TerminalThemeCatalog.Resolve(null).Name);
        Assert.Contains(TerminalThemeCatalog.Search(" nord "), theme => theme.Name == "Nord");
        Assert.Equal(485, TerminalThemeCatalog.Search("").Count);
    }

    [Fact]
    public void AThemeRecoloursTextAlreadyOnTheScreen()
    {
        using var engine = new TerminalEngine(20, 3);
        engine.Feed(Encoding.UTF8.GetBytes("A\u001b[31mB\u001b[0m"));
        using var renderState = new TerminalRenderState(engine);
        var snapshot = new TerminalSnapshot();
        Assert.True(renderState.Capture(snapshot));
        var builtIn100 = snapshot.Palette[100];

        var mocha = TerminalThemeCatalog.Theme("Catppuccin Mocha")!;
        engine.SetTheme(mocha);
        renderState.Capture(snapshot);

        Assert.Equal(new Rgb(0x1e, 0x1e, 0x2e), snapshot.DefaultBackground);
        Assert.Equal(new Rgb(0xcd, 0xd6, 0xf4), snapshot.DefaultForeground);
        Assert.Equal(new Rgb(0xf5, 0xe0, 0xdc), snapshot.CursorColor);
        Assert.Equal(new Rgb(0xf3, 0x8b, 0xa8), snapshot.Palette[1]);
        Assert.Equal(builtIn100, snapshot.Palette[100]);
        // The red B written before the theme, read again from the same render state.
        Assert.Equal(snapshot.Palette[1], snapshot[0].Cells[1].Foreground);

        // Another theme takes the place of the first one's colours.
        var latte = TerminalThemeCatalog.Theme("Catppuccin Latte")!;
        engine.SetTheme(latte);
        renderState.Capture(snapshot);
        Assert.Equal(TerminalTheme.ParseHex(latte.Background), snapshot.DefaultBackground);
        Assert.Equal(TerminalTheme.ParseHex(latte.Palette[1]), snapshot[0].Cells[1].Foreground);
    }
}

/// <summary>The coordinator's look commands (macOS <c>updateAppearance</c>, <c>adjustFontSize</c>,
/// <c>resetFontSize</c>). They set the language, so they run with the other tests that do.</summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class AppearanceCommandTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = Localization.L10n.Language;
    private readonly TestUIThread _ui = new();
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        _ui.Dispose();
        _temp.Dispose();
        Localization.L10n.SetLanguage(_previousLanguage);
    }

    [Fact]
    public Task TheThemeAndTheFontSizeAreStoredAndTheSizeStaysWithin9And32() => _ui.RunAsync(() =>
    {
        var path = _temp.NewStorePath();
        var store = new Storage.WorkspaceStore(path, seedDefaultsIfEmpty: false);
        using var sessions = new SessionManager(SynchronizationContext.Current!);
        using var coordinator = new State.AppCoordinator(store, sessions);
        var changes = 0;
        coordinator.AppearanceChanged += () => changes++;

        coordinator.UpdateAppearance(store.Appearance with { ThemeName = "dracula", Language = AppLanguage.English });
        Assert.Equal("Dracula", coordinator.Theme.Name);
        Assert.Equal("Dracula", sessions.Theme?.Name);
        Assert.Equal(AppLanguage.English, Localization.L10n.Language);
        Assert.Equal("dracula", new Storage.WorkspaceStore(path, seedDefaultsIfEmpty: false).Appearance.ThemeName);

        for (var i = 0; i < 30; i++) coordinator.AdjustFontSize(1);
        Assert.Equal(32, store.Appearance.FontSize);
        for (var i = 0; i < 30; i++) coordinator.AdjustFontSize(-1);
        Assert.Equal(9, store.Appearance.FontSize);
        coordinator.ResetFontSize();
        Assert.Equal(13, store.Appearance.FontSize);
        Assert.Equal(62, changes);
        return Task.CompletedTask;
    });
}

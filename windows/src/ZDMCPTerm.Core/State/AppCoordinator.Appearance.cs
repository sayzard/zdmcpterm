using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The look (macOS <c>AppCoordinator</c>, "Appearance"): the terminals' theme and font, and the app's language, kept in
/// the workspace file.
/// </summary>
public sealed partial class AppCoordinator
{
    /// <summary>The smallest and largest font size, and the size Reset goes back to (macOS <c>adjustFontSize</c>,
    /// <c>resetFontSize</c>).</summary>
    public const double MinFontSize = 9, MaxFontSize = 32, DefaultFontSize = 13;

    /// <summary>The theme, the font or the language changed. UI thread.</summary>
    public event Action? AppearanceChanged;

    /// <summary>The theme the terminals have now.</summary>
    public TerminalTheme Theme => Sessions.Theme ?? TerminalThemeCatalog.Resolve(Store.Appearance.ThemeName);

    /// <summary>Applies the stored look when the window starts: the theme and the language (macOS
    /// <c>SessionManager(appearance:)</c> and <c>L10n.setLanguage</c> at launch).</summary>
    public void ApplyStoredAppearance()
    {
        _thread.Verify();
        L10n.SetLanguage(Store.Appearance.Language);
        Sessions.ApplyTheme(TerminalThemeCatalog.Resolve(Store.Appearance.ThemeName));
    }

    /// <summary>Stores and applies the look (macOS <c>updateAppearance</c>).</summary>
    public void UpdateAppearance(TerminalAppearance appearance)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        Store.Appearance = appearance;
        L10n.SetLanguage(appearance.Language);
        Sessions.ApplyTheme(TerminalThemeCatalog.Resolve(appearance.ThemeName));
        AppearanceChanged?.Invoke();
    }

    /// <summary>macOS <c>updateLanguage</c>.</summary>
    public void UpdateLanguage(AppLanguage language) => UpdateAppearance(Store.Appearance with { Language = language });

    /// <summary>Ctrl+= and Ctrl+- (macOS <c>adjustFontSize</c>): one size bigger or smaller, within 9–32.</summary>
    public void AdjustFontSize(double delta) =>
        UpdateAppearance(Store.Appearance with { FontSize = Math.Clamp(Store.Appearance.FontSize + delta, MinFontSize, MaxFontSize) });

    /// <summary>Ctrl+0 (macOS <c>resetFontSize</c>): 13.</summary>
    public void ResetFontSize() => UpdateAppearance(Store.Appearance with { FontSize = DefaultFontSize });
}

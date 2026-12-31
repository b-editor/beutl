using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
using Beutl.Controls.Styling;
using FluentAvalonia.Styling;

namespace Beutl.Services;

// A theme of an extension can name the colors of FluentAvalonia alone, as every theme did before Beutl had color tokens. The views
// take the tokens, so a token that such a theme leaves out gets the brush that the theme gives to the key in its place.
internal static class ThemeColorTokens
{
    // By token, the keys that the views used for it, the closest one first.
    private static readonly (string Token, string[] Keys)[] s_keys =
    [
        ("SurfaceWindowBrush", ["MainWindowBackground", "SolidBackgroundFillColorBaseBrush"]),
        ("SurfacePanelBrush", ["DockSurfacePanelBrush", "SolidBackgroundFillColorBaseBrush"]),
        ("SurfaceSunkenBrush", ["SolidBackgroundFillColorSecondaryBrush"]),
        ("SurfacePopupBrush", ["SolidBackgroundFillColorTertiaryBrush", "AcrylicInAppFillColorDefaultBrush"]),
        ("FillRestBrush", ["PropertyFieldBackground", "PropertyHeadingBackground", "ControlFillColorDefaultBrush"]),
        ("FillHoverBrush", ["PropertyFieldBackgroundPointerOver", "PropertyHeadingBackgroundPointerOver", "ControlFillColorSecondaryBrush"]),
        ("FillPressedBrush", ["PropertyFieldBackgroundDisabled", "PropertyHeadingBackgroundPressed", "ControlFillColorTertiaryBrush"]),
        ("FillOffBrush", ["SwitchOffBackground", "SliderTrackBackground"]),
        ("ItemHoverBrush", ["SubtleFillColorSecondaryBrush"]),
        ("ItemSelectedBrush", ["SubtleFillColorTertiaryBrush"]),
        ("BlockFillBrush", ["ControlAltFillColorSecondaryBrush", "ControlAltFillColorTertiaryBrush"]),
        ("LineDividerBrush", ["DividerStrokeColorDefaultBrush", "CardStrokeColorDefaultBrush"]),
        ("LineOutlineBrush", ["ControlStrokeColorDefaultBrush"]),
        ("LineStrongBrush", ["ControlStrongStrokeColorDefaultBrush"]),
        ("TextPrimaryBrush", ["TextFillColorPrimaryBrush"]),
        ("TextFieldNameBrush", ["PropertyFieldNameForeground"]),
        ("TextSecondaryBrush", ["TextFillColorSecondaryBrush"]),
        ("TextFaintBrush", ["TextFillColorTertiaryBrush"]),
        ("TextDisabledBrush", ["TextFillColorDisabledBrush"]),
        ("AccentBrush", ["AccentFillColorDefaultBrush"]),
        ("AccentMarkBrush", ["FocusStrokeColorOuterBrush"]),
        ("AccentTextBrush", ["AccentTextFillColorPrimaryBrush"]),
        ("OnAccentBrush", ["TextOnAccentFillColorPrimaryBrush", "TextOnAccentFillColorSelectedTextBrush"]),
        ("SuccessBrush", ["SystemFillColorSuccessBrush"]),
        ("WarningBrush", ["SystemFillColorCautionBrush"]),
        ("ErrorBrush", ["SystemFillColorCriticalBrush"]),
        ("SuccessBackgroundBrush", ["SystemFillColorSuccessBackgroundBrush"]),
        ("WarningBackgroundBrush", ["SystemFillColorCautionBackgroundBrush"]),
        ("ErrorBackgroundBrush", ["SystemFillColorCriticalBackgroundBrush"]),
        ("AnimatedBrush", ["GraphEditorKeyFrameBrush", "SystemFillColorCautionBrush"]),
    ];

    // By token, the keys that it is filled from, the closest one first.
    internal static IReadOnlyList<(string Token, string[] Keys)> Keys => s_keys;

    /// <summary>
    /// Returns <paramref name="theme"/> with a brush for each token that it leaves out while it has a key that stood for it, or
    /// <paramref name="theme"/> itself when there is none. A brush that would read its own color as a token is not taken for it
    /// in light.
    /// </summary>
    public static IResourceProvider Complete(IResourceProvider theme, ThemeVariant variant)
    {
        ResourceDictionary? completed = null;
        foreach ((string token, string[] keys) in s_keys)
        {
            if (theme.TryGetResource(token, variant, out _))
                continue;

            foreach (string key in keys)
            {
                if (theme.TryGetResource(key, variant, out object? value) && value is IBrush brush)
                {
                    // A brush that would read itself names the color that the token has in the base theme, so that token stays.
                    if (!ReadsItsToken(brush, token, theme, variant))
                    {
                        Completed()[token] = brush;
                    }
                    else if (variant == ThemeVariant.Default)
                    {
                        // It would read itself in light alone, and a theme that follows the system is shown in dark and high contrast too.
                        TakeFor(ThemeVariant.Dark, token, key);
                        TakeFor(FluentAvaloniaTheme.HighContrastTheme, token, key);
                    }

                    break;
                }
            }
        }

        return completed ?? theme;

        ResourceDictionary Completed() => completed ??= new ResourceDictionary { MergedDictionaries = { theme } };

        // Sets the token for one variant alone to the brush that the theme has for the key there, which can be another than the
        // one for Default. A token that the theme has there wins.
        void TakeFor(ThemeVariant shown, string token, string key)
        {
            if (theme.TryGetResource(token, shown, out _)
                || !theme.TryGetResource(key, shown, out object? value)
                || value is not IBrush brush)
            {
                return;
            }

            if (!Completed().ThemeDictionaries.TryGetValue(shown, out IThemeVariantProvider? entry))
                Completed().ThemeDictionaries[shown] = entry = new ResourceDictionary();

            ((ResourceDictionary)entry)[token] = brush;
        }
    }

    // Whether `brush` reads a color key that reads `token`, so that as `token` it would read its own color. Only light, which a theme
    // that follows the system can show, gives color keys the colors of the tokens (ColorTokens.axaml). A color that the theme defines
    // for light comes from the theme.
    private static bool ReadsItsToken(IBrush brush, string token, IResourceProvider theme, ThemeVariant variant)
    {
        // The description of its binding is the one public way to tell the key that a DynamicResource reads.
        const string DynamicResource = "DynamicResource ";

        if ((variant != ThemeVariant.Light && variant != ThemeVariant.Default)
            || brush is not SolidColorBrush solid
            || BindingOperations.GetBindingExpressionBase(solid, SolidColorBrush.ColorProperty) is not IDescription { Description: { } description }
            || !description.StartsWith(DynamicResource, StringComparison.Ordinal))
        {
            return false;
        }

        string colorKey = description[DynamicResource.Length..];
        return FluentColorResources.Colors.TryGetValue(colorKey, out string? read)
            && read == token
            && !theme.TryGetResource(colorKey, ThemeVariant.Light, out _);
    }
}

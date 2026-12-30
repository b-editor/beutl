using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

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
        ("OnAccentBrush", ["TextOnAccentFillColorPrimaryBrush"]),
        ("SuccessBrush", ["SystemFillColorSuccessBrush"]),
        ("WarningBrush", ["SystemFillColorCautionBrush"]),
        ("ErrorBrush", ["SystemFillColorCriticalBrush"]),
        ("SuccessBackgroundBrush", ["SystemFillColorSuccessBackgroundBrush"]),
        ("WarningBackgroundBrush", ["SystemFillColorCautionBackgroundBrush"]),
        ("ErrorBackgroundBrush", ["SystemFillColorCriticalBackgroundBrush"]),
        ("AnimatedBrush", ["GraphEditorKeyFrameBrush", "SystemFillColorCautionBrush"]),
    ];

    /// <summary>
    /// Returns <paramref name="theme"/> with a brush for each token that it leaves out while it has a key that stood for it, or
    /// <paramref name="theme"/> itself when there is none.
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
                if (theme.TryGetResource(key, variant, out object? value) && value is IBrush)
                {
                    completed ??= new ResourceDictionary { MergedDictionaries = { theme } };
                    completed[token] = value;
                    break;
                }
            }
        }

        return completed ?? theme;
    }
}

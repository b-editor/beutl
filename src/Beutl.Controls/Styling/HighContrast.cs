using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace Beutl.Controls.Styling;

// What styles set from resources that only high contrast has, as a style cannot tell the theme.
internal static partial class HighContrast
{
    private static readonly ConditionalWeakTable<TemplatedControl, IDisposable> s_foregrounds = [];

    private static readonly HashSet<string> s_marks =
    [
        "TextPrimaryBrush", "TextFieldNameBrush", "TextSecondaryBrush", "TextFaintBrush", "AccentTextBrush", "AccentMarkBrush",
        "SuccessBrush", "WarningBrush", "ErrorBrush", "AnimatedBrush", "AgentBrush", "ProgressRingForeground", "ProgressBarForeground",
    ];

    private static readonly HashSet<string> s_grounds =
    [
        "SurfaceWindowBrush", "SurfacePanelBrush", "SurfaceSunkenBrush", "SurfacePopupBrush", "SuccessBackgroundBrush",
        "WarningBackgroundBrush", "ErrorBackgroundBrush",
    ];

    static HighContrast()
    {
        ForegroundProperty.Changed.AddClassHandler<TemplatedControl>(static (control, _) => SetOwnForeground(control));
        RowHighlightProperty.Changed.AddClassHandler<ContentPresenter>(static (presenter, _) => UpdateRow(presenter));
        ContentPresenter.BackgroundProperty.Changed.AddClassHandler<ContentPresenter>(static (presenter, _) =>
        {
            if (GetRowHighlight(presenter) is not null) UpdateRow(presenter);
        });
    }

    // Whether text on the window is light. High contrast has the colors of the system, although it inherits the light theme.
    public static bool HasDarkWindow(ThemeVariant? theme)
    {
        if (theme == FluentAvaloniaTheme.HighContrastTheme)
        {
            return Application.Current?.TryGetResource("SystemColorWindowColor", theme, out object? window) != true
                   || window is not Color color || color.ToHsl().L < 0.5;
        }

        for (; theme is not null; theme = theme.InheritVariant)
        {
            if (theme == ThemeVariant.Dark) return true;
        }

        return false;
    }

    // The foreground of a control to which FluentAvalonia gives the color of the window. Elsewhere it keeps the one it has.
    [GeneratedAttachedProperty]
    public static partial IBrush? GetForeground(TemplatedControl control);

    // The color of the selection, for the part of a row of a list that has the fill. High contrast fills a row that is selected, pointed
    // at or pressed with it, and only the color of the selection's text can be read on that. While a row has the fill, every text, icon
    // and mark in it that takes its color from the tokens takes that one, and a ground of its own lets the fill through.
    [GeneratedAttachedProperty]
    public static partial IBrush? GetRowHighlight(ContentPresenter presenter);

    private static void SetOwnForeground(TemplatedControl control)
    {
        if (s_foregrounds.TryGetValue(control, out IDisposable? previous))
        {
            s_foregrounds.Remove(control);
            previous.Dispose();
        }

        if (GetForeground(control) is { } foreground
            && control.SetValue(TemplatedControl.ForegroundProperty, foreground, BindingPriority.Style) is { } set)
        {
            s_foregrounds.Add(control, set);
        }
    }

    private static void UpdateRow(ContentPresenter presenter)
    {
        if (presenter.TemplatedParent is not ListBoxItem row) return;

        bool isFilled = GetRowHighlight(presenter) is ISolidColorBrush highlight
                        && presenter.Background is ISolidColorBrush fill && fill.Color == highlight.Color;
        RowColors? colors = row.Resources.MergedDictionaries.OfType<RowColors>().FirstOrDefault();
        if (isFilled == colors is not null) return;

        if (colors is null) row.Resources.MergedDictionaries.Add(new RowColors());
        else row.Resources.MergedDictionaries.Remove(colors);
    }

    private sealed class RowColors : ResourceProvider
    {
        public override bool HasResources => true;

        public override bool TryGetResource(object key, ThemeVariant? theme, out object? value)
        {
            value = null;
            if (key is not string name) return false;
            if (s_grounds.Contains(name))
            {
                value = Brushes.Transparent;
                return true;
            }

            return s_marks.Contains(name) && Application.Current?.TryGetResource("OnAccentBrush", theme, out value) == true;
        }
    }
}

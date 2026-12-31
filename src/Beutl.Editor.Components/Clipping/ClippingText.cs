using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.Clipping;

// What the marks say of a place that is over 0 dB.
internal static class ClippingText
{
    public static string Peak(ClippingRange range)
        => string.Format(CultureInfo.CurrentCulture, Strings.Clipping_Peak, Decibels(range));

    public static string MixPeak(ClippingRange range)
        => string.Format(CultureInfo.CurrentCulture, Strings.Clipping_MixPeak, Decibels(range));

    // A tip of its own, as the elements of the timeline write theirs as one text.
    public static ToolTip CreateToolTip(string title, string description)
    {
        var second = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap };
        second.Bind(TextBlock.ForegroundProperty, second.GetResourceObservable("TextSecondaryBrush"));
        return new ToolTip
        {
            ContentTemplate = null,
            Content = new StackPanel
            {
                MaxWidth = 300,
                Spacing = 2,
                Children = { new TextBlock { Text = title }, second },
            },
        };
    }

    private static string Decibels(ClippingRange range)
        => $"{range.PeakDb.ToString("+0.0", CultureInfo.CurrentCulture)} dB";
}

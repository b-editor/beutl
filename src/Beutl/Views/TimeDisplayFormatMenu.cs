using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.Views;

// A right click on the time of a player chooses how the player, the timeline and the marker lists write times, in one click.
internal static class TimeDisplayFormatMenu
{
    // getFormat gives the setting of what the control shows then, or null while there is none.
    public static void Attach(Control? timePanel, Func<IReactiveProperty<TimeDisplayFormat>?> getFormat)
    {
        if (timePanel is null) return;

        var menu = new FAMenuFlyout();
        foreach ((TimeDisplayFormat format, string name) in new[]
        {
            (TimeDisplayFormat.Time, SettingsStrings.TimeDisplayFormat_Time),
            (TimeDisplayFormat.Timecode, SettingsStrings.TimeDisplayFormat_Timecode),
            (TimeDisplayFormat.Frames, SettingsStrings.TimeDisplayFormat_Frames),
        })
        {
            var item = new FARadioMenuFlyoutItem { Text = name, Tag = format, GroupName = nameof(TimeDisplayFormat) };
            item.Click += (_, _) => getFormat()?.Value = format;
            UsageTracking.SetFeature(item, "Preview.TimeDisplayFormat");
            menu.Items.Add(item);
        }

        // Marked as it opens, since another editor or the settings page can change the format meanwhile.
        menu.Opening += (_, _) =>
        {
            if (getFormat() is not { } chosen) return;

            foreach (FARadioMenuFlyoutItem item in menu.Items.OfType<FARadioMenuFlyoutItem>())
                item.IsChecked = item.Tag is TimeDisplayFormat format && format == chosen.Value;
        };
        timePanel.ContextFlyout = menu;
    }
}

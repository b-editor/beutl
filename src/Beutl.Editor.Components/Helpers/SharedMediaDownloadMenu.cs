using Beutl.Language;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Helpers;

// Fills the destination menu shared by Settings, Missing Media and the folder notice.
internal static class SharedMediaDownloadMenu
{
    public static void Fill(
        FAMenuFlyout menu,
        IReadOnlyList<string> destinations,
        Action<string> downloadTo,
        Action chooseOther)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(destinations);
        ArgumentNullException.ThrowIfNull(downloadTo);
        ArgumentNullException.ThrowIfNull(chooseOther);
        menu.Items.Clear();
        menu.Items.Add(new FAMenuFlyoutItem
        {
            Text = Strings.SharedMediaFolder_DownloadTo,
            IsEnabled = false,
        });
        foreach (string destination in destinations)
        {
            var item = new FAMenuFlyoutItem
            {
                Text = destination,
                IconSource = new FluentIconSource { Icon = Icon.Folder },
                Tag = destination,
            };
            string chosen = destination;
            item.Click += (_, _) => downloadTo(chosen);
            menu.Items.Add(item);
        }

        menu.Items.Add(new FAMenuFlyoutSeparator());
        var elsewhere = new FAMenuFlyoutItem
        {
            Text = Strings.SharedMediaFolder_DownloadElsewhere,
            IconSource = new FluentIconSource { Icon = Icon.FolderOpen },
        };
        elsewhere.Click += (_, _) => chooseOther();
        menu.Items.Add(elsewhere);
    }
}

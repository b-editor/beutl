using Avalonia.Controls;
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
                Text = FormatDestination(destination),
                IconSource = new FluentIconSource { Icon = Icon.Folder },
                Tag = destination,
            };
            ToolTip.SetTip(item, destination);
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

    // A menu stops growing at FluentAvalonia's presenter width (456 px) and scrolls sideways over its last item, so a
    // long destination keeps its start and its last two names and drops the middle.
    internal static string FormatDestination(string path)
    {
        const int MaxWidthUnits = 48;
        ArgumentNullException.ThrowIfNull(path);
        if (WidthUnits(path) <= MaxWidthUnits)
            return path;

        string root = Path.GetPathRoot(path) ?? string.Empty;
        string[] names = path[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (names.Length < 3)
            return path;

        string separator = Path.DirectorySeparatorChar.ToString();
        string tail = string.Join(separator, names[^2..]);
        string withFirst = root + names[0] + separator + "\u2026" + separator + tail;
        return names.Length > 3 && WidthUnits(withFirst) <= MaxWidthUnits
            ? withFirst
            : root + "\u2026" + separator + tail;
    }

    // Wide scripts such as Japanese take about twice the width of a Latin letter.
    private static int WidthUnits(string text)
    {
        int units = 0;
        foreach (char c in text)
            units += c < '\u2E80' ? 1 : 2;
        return units;
    }
}

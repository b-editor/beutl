using Avalonia.Controls;
using Beutl.Services.ProjectSync;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views;

// The part of the menu of a project that is about other computers, which both lists of projects have. It depends on what can be done
// right now, so it is made anew each time the menu opens.
internal static class ProjectSyncMenu
{
    private static readonly object s_mark = new();

    // openItem is the first item of the menu. Returns false when there is nothing in the menu for the project.
    public static bool Update(FAMenuFlyout menu, FAMenuFlyoutItem openItem, RecentProjectItem item, ProjectSyncCommands? commands)
    {
        foreach (Control old in menu.Items.OfType<Control>().Where(old => ReferenceEquals(old.Tag, s_mark)).ToArray()) menu.Items.Remove(old);

        openItem.Text = item.OpenLabel;
        FAMenuFlyoutSeparator line = menu.Items.OfType<FAMenuFlyoutSeparator>().Last();
        // Nothing of the rest is for a project that is not here.
        line.IsVisible = item.Computer is null;
        openItem.IsVisible = !item.IsAway.Value;
        if (item is { Computer: { } computer, Project: { } project })
        {
            if (commands is null) return false;

            // Where it is, it opens over there. A copy can take a while and fill the drive.
            bool isHere = commands.Overview.FindCopy(computer, project.Id) is not null;
            FAMenuFlyoutItem? here = commands.Overview.IsPreparing(item.OpeningKey) ? CreateItem(Strings.Cancel, () => commands.Overview.CancelPreparing(item.OpeningKey))
                : isHere || !item.IsAway.Value ? CreateItem(isHere ? SyncStrings.EditHere : SyncStrings.CopyHere, () => _ = commands.OpenAsync(computer, project))
                : null;
            if (here is null) return false;

            here.Tag = s_mark;
            menu.Items.Insert(menu.Items.IndexOf(openItem) + 1, here);
            return true;
        }

        Control[] items = item.IsRemoteOnly || item.IsMissing.Value || commands is null ? [] : [.. Create(item, commands)];
        if (items.Length == 0) return true;

        // Before what deletes the project, which stands below the last line.
        int position = menu.Items.IndexOf(line);
        foreach (Control added in items.Prepend(new FAMenuFlyoutSeparator()))
        {
            added.Tag = s_mark;
            menu.Items.Insert(position++, added);
        }

        return true;
    }

    private static IEnumerable<Control> Create(RecentProjectItem item, ProjectSyncCommands commands)
    {
        ProjectSyncOverview overview = commands.Overview;
        string file = item.FullName;
        if (overview.IsPreparing(file))
        {
            yield return CreateItem(Strings.Cancel, () => overview.CancelPreparing(file));
            yield break;
        }

        IReadOnlyList<SyncedStatus> statuses = overview.GetStatuses(file, item.CanonicalFile.Value);
        foreach (SyncedStatus status in statuses)
        {
            List<Control> items = [];
            string name = overview.GetName(status.Computer);
            if (status.IsOnline) items.Add(CreateItem(string.Format(SyncStrings.SynchronizeNow, name), () => _ = commands.SynchronizeAsync(file, status.Computer)));
            var automatic = new FAToggleMenuFlyoutItem { Text = SyncStrings.Automatic, IsChecked = status.IsAutomatic };
            automatic.Click += (_, _) => commands.SetAutomatic(file, status.Computer, automatic.IsChecked);
            items.Add(automatic);
            items.Add(CreateItem(SyncStrings.Leave, () => _ = commands.LeaveAsync(file, status.Computer)));
            if (statuses.Count == 1)
            {
                foreach (Control single in items) yield return single;
                continue;
            }

            // With several of them, one could not tell which computer an item is about.
            var group = new FAMenuFlyoutSubItem { Text = name };
            foreach (Control child in items) group.Items.Add((FAMenuFlyoutItemBase)child);
            yield return group;
        }

        foreach (OtherComputer computer in overview.Computers.Where(computer => computer.IsOnline && statuses.All(status => !status.Computer.Equals(computer.Key))))
            yield return CreateItem(string.Format(SyncStrings.SendTo, computer.Name), () => _ = commands.SendAsync(file, computer.Key));
    }

    private static FAMenuFlyoutItem CreateItem(string text, Action action)
    {
        var item = new FAMenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }
}

namespace Beutl.Editor.VersionControl.Changes;

// Folds many changes of one kind to one property into a single item, as when many key frames were added to it.
internal static class ProjectChangeFolding
{
    // From this many on, items fold.
    public const int Threshold = 4;

    // Items fold when they have the same kind, object path, property name and title: a title names what changed,
    // such as the child added, so items that differ in it stay apart rather than show one of them as all. The folded
    // item takes the place of the first, counts the items, has the earliest time, and shows no values or Ids.
    public static IReadOnlyList<ProjectChange> Fold(IReadOnlyList<ProjectChange> items)
    {
        var groups = new Dictionary<FoldKey, List<int>>();
        var keys = new FoldKey[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            ProjectChange item = items[i];
            keys[i] = new FoldKey(item.Kind, string.Join(',', item.ObjectPath), item.PropertyName, item.Title);
            if (!groups.TryGetValue(keys[i], out List<int>? members))
            {
                groups[keys[i]] = members = [];
            }

            members.Add(i);
        }

        if (groups.Values.All(members => members.Count < Threshold))
        {
            return items;
        }

        var folded = new List<ProjectChange>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            List<int> members = groups[keys[i]];
            if (members.Count < Threshold)
            {
                folded.Add(items[i]);
            }
            else if (members[0] == i)
            {
                // A path that names one of the items, such as a marker's name, does not name them all.
                string? path = items[i].Path;
                folded.Add(
                    items[i] with
                    {
                        Path = members.All(index => items[index].Path == path) ? path : null,
                        OldValue = null,
                        NewValue = null,
                        Time = members.Select(index => items[index].Time).Where(time => time is not null).Min(),
                        KeyFrameId = null,
                        MarkerId = null,
                        Count = members.Sum(index => items[index].Count),
                    }
                );
            }
        }

        return folded;
    }

    private readonly record struct FoldKey(
        ProjectChangeKind Kind,
        string ObjectPath,
        string? PropertyName,
        string Title
    );
}

using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>An element in a group.</summary>
/// <param name="Depth">How many groups, of those in the listed one, it is in.</param>
/// <param name="Count">How much is in it when it is a group itself, counted as in <see cref="GroupContents"/>.</param>
internal readonly record struct GroupContentItem(Element Element, int Depth, int? Count);

/// <summary>What a group holds, as a list shows it.</summary>
/// <param name="Items">
/// The elements in the order of their rows. Those in a group among them come right after it.
/// </param>
/// <param name="Count">The elements in it, down through the groups in it, which do not count themselves.</param>
/// <param name="IsEmpty">Whether nothing at all is in it, not even an object of its own element.</param>
internal sealed record GroupContents(IReadOnlyList<GroupContentItem> Items, int Count, bool IsEmpty)
{
    public static GroupContents Read(Scene scene, GroupElement group)
    {
        var items = new List<GroupContentItem>();
        var listed = new HashSet<Element>();
        int count = 0;
        Add(group, 0);
        return new GroupContents(items, count, items.Count == 0 && !group.HasContentOfItsOwn);

        void Add(GroupElement holder, int depth)
        {
            List<Element> members = holder.GetMembers(scene);
            GroupElement[] groups = [.. members.Select(GroupElement.Of).OfType<GroupElement>()];
            foreach (Element member in members
                         .Where(member => !Array.Exists(groups, other => other.Holds(member)))
                         .OrderBy(member => member.ZIndex.Value)
                         .ThenBy(member => member.Start.Value))
            {
                if (!listed.Add(member)) continue;

                if (GroupElement.Of(member) is not { } inner)
                {
                    count++;
                    items.Add(new GroupContentItem(member, depth, null));
                    continue;
                }

                int index = items.Count;
                int before = count;
                items.Add(default);
                Add(inner, depth + 1);
                items[index] = new GroupContentItem(member, depth, count - before);
            }
        }
    }
}

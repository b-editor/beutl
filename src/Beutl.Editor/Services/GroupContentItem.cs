using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>An element in a group.</summary>
/// <param name="Depth">How many groups, of those in the listed one, it is in.</param>
internal readonly record struct GroupContentItem(Element Element, int Depth)
{
    /// <summary>
    /// The elements in a group in the order of their rows. Those in a group among them come right after it.
    /// </summary>
    public static IReadOnlyList<GroupContentItem> Read(Scene scene, GroupElement group)
    {
        var items = new List<GroupContentItem>();
        var listed = new HashSet<Element>();
        Add(group, 0);
        return items;

        void Add(GroupElement holder, int depth)
        {
            List<Element> members = holder.GetMembers(scene);
            GroupElement[] groups = [.. members.Select(GroupElement.Of).OfType<GroupElement>()];
            foreach (
                Element member in members
                    .Where(member => !Array.Exists(groups, other => other.Holds(member)))
                    .OrderBy(member => member.ZIndex.Value)
                    .ThenBy(member => member.Start.Value)
            )
            {
                if (!listed.Add(member))
                    continue;

                items.Add(new GroupContentItem(member, depth));
                if (GroupElement.Of(member) is { } inner)
                    Add(inner, depth + 1);
            }
        }
    }
}

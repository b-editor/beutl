namespace Beutl.Editor.Components.Helpers;

internal static class CoreListExtensions
{
    // Makes the list hold the items in their order. What stays keeps its place in the view, such as the control of a field
    // in the middle of a drag.
    public static void Update<T>(this ICoreList<T> list, IReadOnlyList<T> items)
        where T : class
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!items.Contains(list[i]))
                list.RemoveAt(i);
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (i < list.Count && ReferenceEquals(list[i], items[i]))
                continue;

            int index = list.IndexOf(items[i]);
            if (index < 0)
                list.Insert(i, items[i]);
            else
                list.Move(index, i);
        }
    }
}

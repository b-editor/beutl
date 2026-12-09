namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// Per-thread pools for the collections a recording fills and then drops, so each frame does not grow them again.
/// </summary>
/// <remarks>
/// A collection comes back emptied, so nothing its last tenant held reaches the next. A caller that needs a
/// collection while another is out on the same thread (a nested recording) is handed a new one.
/// </remarks>
internal static class RecordingCollectionPool<T>
    where T : class
{
    [ThreadStatic]
    private static Stack<List<T>>? t_lists;

    [ThreadStatic]
    private static Stack<HashSet<T>>? t_sets;

    public static List<T> RentList()
        => t_lists is { } pool && pool.TryPop(out List<T>? list) ? list : [];

    /// <summary>Takes back <paramref name="list"/> emptied, unless it held more than <paramref name="sizeLimit"/> items.</summary>
    /// <remarks>The size cap keeps one outsized tenant from pinning its capacity for the life of the thread.</remarks>
    public static void Return(List<T>? list, int sizeLimit, int poolLimit)
    {
        if (list is null || list.Count > sizeLimit)
            return;

        list.Clear();
        Stack<List<T>> pool = t_lists ??= new Stack<List<T>>();
        if (pool.Count < poolLimit)
            pool.Push(list);
    }

    /// <summary>Rents a set that compares by reference.</summary>
    public static HashSet<T> RentSet()
        => t_sets is { } pool && pool.TryPop(out HashSet<T>? set)
            ? set
            : new HashSet<T>(ReferenceEqualityComparer.Instance);

    /// <summary>Takes back <paramref name="set"/> emptied, unless it held more than <paramref name="sizeLimit"/> items.</summary>
    /// <remarks>Clearing a set costs its whole capacity, which is one more reason to drop an outsized one.</remarks>
    public static void Return(HashSet<T>? set, int sizeLimit, int poolLimit)
    {
        if (set is null || set.Count > sizeLimit)
            return;

        set.Clear();
        Stack<HashSet<T>> pool = t_sets ??= new Stack<HashSet<T>>();
        if (pool.Count < poolLimit)
            pool.Push(set);
    }
}

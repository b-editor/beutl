namespace Beutl.AgentToolkit.Rendering;

/// <summary>
/// The warnings of one render that draws many frames: each is said once, and no more of them than a result can carry. A page that writes
/// something different in every frame would otherwise put a line for each of them into the result of an export.
/// </summary>
internal sealed class RenderWarningSet
{
    /// <summary>The most distinct warnings that are kept; the ones after them are counted.</summary>
    internal const int MaxCount = 50;

    private readonly Lock _gate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly List<string> _items = [];
    private int _omitted;

    public void AddRange(IEnumerable<string> warnings)
    {
        lock (_gate)
        {
            foreach (string warning in warnings)
            {
                if (_items.Count < MaxCount)
                {
                    if (_seen.Add(warning))
                    {
                        _items.Add(warning);
                    }
                }
                else if (!_seen.Contains(warning))
                {
                    // Not remembered, so that what a page keeps changing does not fill the memory the result is spared; a warning that comes
                    // again is counted again.
                    _omitted++;
                }
            }
        }
    }

    /// <summary>The warnings in the order they came, followed by a note of how many more there were when there were more than are kept.</summary>
    public IReadOnlyList<string> ToList()
    {
        lock (_gate)
        {
            return _omitted == 0 ? [.. _items] : [.. _items, $"{_omitted} more warnings were left out."];
        }
    }
}

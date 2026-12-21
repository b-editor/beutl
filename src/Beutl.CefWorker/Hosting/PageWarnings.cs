namespace Beutl.CefWorker.Hosting;

/// <summary>
/// What a page reported while one frame was drawn, kept short enough to send with it.
/// </summary>
/// <remarks>
/// A page can write to its console without end, and the answer to the host has to fit in one message; an answer that does not
/// is never sent, and the host takes the silence for a worker that hangs. The count and the length of the entries are bounded,
/// and what was left out is said in a last entry. Blocked requests are reported from the IO thread of CEF and everything else
/// from its main thread, so every access takes the lock.
/// </remarks>
internal sealed class PageWarnings
{
    /// <summary>The most entries that are kept; the ones after them are counted.</summary>
    public const int MaxCount = 20;

    /// <summary>The most characters of an entry that are kept.</summary>
    public const int MaxLength = 500;

    private readonly object _gate = new();
    private readonly List<string> _items = [];
    private int _omitted;

    public void Add(string text)
    {
        lock (_gate)
        {
            if (_items.Count >= MaxCount)
            {
                _omitted++;
                return;
            }

            _items.Add(Shorten(text));
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            _omitted = 0;
        }
    }

    /// <summary>The entries so far, followed by a note of how many more there were when there were more than are kept.</summary>
    public string[] ToArray()
    {
        lock (_gate)
        {
            return SnapshotLocked();
        }
    }

    /// <summary>Returns the entries as <see cref="ToArray"/> does and empties the list under one lock.</summary>
    public string[] TakeAll()
    {
        lock (_gate)
        {
            string[] result = SnapshotLocked();
            _items.Clear();
            _omitted = 0;
            return result;
        }
    }

    private string[] SnapshotLocked()
        => _omitted == 0
            ? [.. _items]
            : [.. _items, $"{_omitted} more warnings were left out."];

    private static string Shorten(string text)
    {
        if (text.Length <= MaxLength)
        {
            return text;
        }

        // Not in the middle of a surrogate pair.
        int length = char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return string.Concat(text.AsSpan(0, length), "... (shortened)");
    }
}

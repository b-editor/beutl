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
    // What the page reported while it last loaded (its load errors, and what its frame contract was missing), kept until the next
    // frame is drawn, which is the first chance a result has to carry it.
    private string[] _pendingLoadWarnings = [];
    private int _pendingLoadOmitted;
    // Set while the warnings of a load are still to be delivered with the next frame: the first render after it must keep what was
    // collected, while every later render starts from a clean list as before.
    private bool _afterLoad;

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

    /// <summary>Clears any prior frame or pending load warnings before starting a page navigation.</summary>
    public void BeginLoad()
    {
        lock (_gate)
        {
            _items.Clear();
            _omitted = 0;
            _pendingLoadWarnings = [];
            _pendingLoadOmitted = 0;
            _afterLoad = false;
        }
    }

    /// <summary>
    /// Drains warnings recorded during load, merges them before <paramref name="contractWarnings"/>, stores them for
    /// the next rendered frame, and returns the merged list.
    /// </summary>
    public string[] CompleteLoad(IReadOnlyList<string> contractWarnings)
    {
        lock (_gate)
        {
            int loadOmitted = _omitted;
            string[] drainedItems = [.. _items];
            _items.Clear();
            _omitted = 0;
            string[] loadItems = MergeWarnings(drainedItems, contractWarnings);
            _pendingLoadWarnings = loadItems;
            _pendingLoadOmitted = loadOmitted;
            _afterLoad = true;
            return WithOmissionNote(loadItems, loadOmitted);
        }
    }

    /// <summary>Starts a frame render, preserving warnings collected since the last load finished.</summary>
    public void BeginRender()
    {
        lock (_gate)
        {
            if (!_afterLoad)
            {
                _items.Clear();
                _omitted = 0;
            }

            _afterLoad = false;
        }
    }

    /// <summary>Ends the post-load grace flag without discarding pending load warnings.</summary>
    public void ClearAfterLoad()
    {
        lock (_gate)
        {
            _afterLoad = false;
        }
    }

    /// <summary>Clears warnings for a non-render query while keeping pending load warnings for the next render.</summary>
    public void BeginAuxiliaryQuery()
    {
        lock (_gate)
        {
            _afterLoad = false;
            _items.Clear();
            _omitted = 0;
        }
    }

    /// <summary>
    /// Returns pending load warnings followed by the current frame's warnings without duplicates, clearing the pending
    /// load warnings so they are delivered only once.
    /// </summary>
    public string[] TakeFrameWarnings()
    {
        lock (_gate)
        {
            string[] loadItems = _pendingLoadWarnings;
            int totalOmitted = _pendingLoadOmitted + _omitted;
            _pendingLoadWarnings = [];
            _pendingLoadOmitted = 0;
            _afterLoad = false;
            string[] merged = MergeWarnings(loadItems, _items);
            return WithOmissionNote(merged, totalOmitted);
        }
    }

    /// <summary>Records a console error, preserving script source and line for uncaught errors even when shortened.</summary>
    public void AddConsoleError(string message, string? source, int line)
    {
        // An uncaught script error comes with the URL of the script and the line it is on, which is where a page's author looks.
        // The worker's own origin in it is taken off where the warnings are handed to the host, as it is for a stack.
        string raw = "console: " + message;
        bool needsLocation = message.StartsWith("Uncaught ", StringComparison.Ordinal)
            && !string.IsNullOrEmpty(source)
            && line > 0
            && !Shorten(raw).Contains($"{source}:{line}", StringComparison.Ordinal);
        string text = needsLocation
            ? FormatUncaughtConsoleMessage(message, source!, line)
            : raw;
        Add(text);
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
            return TakeAllLocked();
        }
    }

    // Two lists of warnings in order, each entry once: the first list first. Both lists are already bounded by PageWarnings.
    public static string[] MergeWarnings(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        if (first.Count == 0 && second.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>(first.Count + second.Count);
        foreach (string warning in first)
        {
            if (seen.Add(warning))
            {
                merged.Add(warning);
            }
        }

        foreach (string warning in second)
        {
            if (seen.Add(warning))
            {
                merged.Add(warning);
            }
        }

        return [.. merged];
    }

    // Keeps the script and line at the end even when the error message or source itself exceeds PageWarnings.MaxLength,
    // so shortening the entry does not drop where the page threw.
    internal static string FormatUncaughtConsoleMessage(string message, string source, int line)
    {
        const string Prefix = "console: ";
        const string Shortened = "... (shortened)";
        const string SourceEllipsis = "...";
        const int MinMessageBudget = 32;
        string suffix = $" ({source}:{line})";
        int maxSuffixLength = MaxLength - Prefix.Length - Shortened.Length - MinMessageBudget;
        if (suffix.Length > maxSuffixLength)
        {
            string linePart = $":{line})";
            int sourceBudget = Math.Max(0, maxSuffixLength - " (".Length - SourceEllipsis.Length - linePart.Length);
            int sourceLength = Math.Min(source.Length, sourceBudget);
            if (sourceLength > 0 && char.IsHighSurrogate(source[sourceLength - 1]))
            {
                sourceLength--;
            }

            suffix = string.Concat(" (", source.AsSpan(0, sourceLength), SourceEllipsis, linePart);
        }

        if (Prefix.Length + message.Length + suffix.Length <= MaxLength)
        {
            return string.Concat(Prefix, message, suffix);
        }

        int budget = MaxLength - Prefix.Length - Shortened.Length - suffix.Length;
        int length = Math.Min(message.Length, budget);
        if (length > 0 && char.IsHighSurrogate(message[length - 1]))
        {
            length--;
        }

        return string.Concat(Prefix, message.AsSpan(0, length), Shortened, suffix);
    }

    private string[] TakeAllLocked()
    {
        string[] result = SnapshotLocked();
        _items.Clear();
        _omitted = 0;
        return result;
    }

    private string[] SnapshotLocked()
        => WithOmissionNote([.. _items], _omitted);

    private static string[] WithOmissionNote(string[] items, int omitted)
        => omitted == 0
            ? items
            : [.. items, $"{omitted} more warnings were left out."];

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

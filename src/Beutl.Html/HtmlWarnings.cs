namespace Beutl.Html;

/// <summary>What a page reported, put together from more than one answer of the worker to the same frame.</summary>
internal static class HtmlWarnings
{
    /// <summary>
    /// The warnings of two draws of one frame: those of the first, then those of the second that the first did not have. A page that
    /// reports once, such as one that throws the first time it is put at a time and remembers that it did, reports it to the first draw
    /// only; a page that reports every time says each report once.
    /// </summary>
    public static string[] Join(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        if (second.Count == 0)
        {
            return [.. first];
        }

        if (first.Count == 0)
        {
            return [.. second];
        }

        var seen = new HashSet<string>(first, StringComparer.Ordinal);
        var joined = new List<string>(first);
        foreach (string warning in second)
        {
            if (seen.Add(warning))
            {
                joined.Add(warning);
            }
        }

        return [.. joined];
    }
}

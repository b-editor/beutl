namespace Beutl.Graphics.Effects;

/// <summary>
/// What a custom effect found in each of its targets, such as an outline, kept for a target whose input identity is the
/// one it had the last time (<see cref="CustomFilterEffectContext.GetInputIdentity(int)"/>).
/// </summary>
/// <remarks>
/// Finding an outline reads the target back, which waits for the GPU, and tracing it costs more again, while the content
/// under the effect mostly stays the same from one frame to the next. Only the identity decides: a target without one,
/// or with another, is analysed again, and nothing is kept to compare its pixels with.
/// </remarks>
/// <typeparam name="T">What is found in a target. One that is <see cref="IDisposable"/> is disposed when replaced.</typeparam>
internal sealed class TargetAnalysisCache<T> : IDisposable
{
    private readonly List<Entry?> _entries = [];

    /// <summary>How many times a target was analysed. Tests read it.</summary>
    internal int Analyses { get; private set; }

    /// <summary>
    /// Gets what was found in the target at <paramref name="index"/>, analysing it unless its identity is the one it had.
    /// </summary>
    /// <param name="index">The target's index among the callback's targets.</param>
    /// <param name="identity">What the target holds, or <see langword="null"/> when the renderer cannot tell.</param>
    /// <param name="analyze">Finds what is wanted in the target.</param>
    /// <returns>A value the cache owns, valid until the next call for the same target or until the cache is disposed.</returns>
    public T GetOrAnalyze(int index, object? identity, Func<T> analyze)
    {
        Entry? entry = index < _entries.Count ? _entries[index] : null;
        if (entry != null && identity != null && identity.Equals(entry.Identity))
            return entry.Value;

        T value = analyze();
        Analyses++;
        entry?.Dispose();
        while (_entries.Count <= index)
            _entries.Add(null);

        _entries[index] = new Entry(identity, value);
        return value;
    }

    /// <summary>Drops what was found in the targets from <paramref name="count"/> on.</summary>
    public void Trim(int count)
    {
        for (int i = _entries.Count - 1; i >= count; i--)
        {
            _entries[i]?.Dispose();
            _entries.RemoveAt(i);
        }
    }

    public void Dispose() => Trim(0);

    private sealed class Entry(object? identity, T value) : IDisposable
    {
        public object? Identity { get; } = identity;

        public T Value { get; } = value;

        public void Dispose()
        {
            if (Value is IDisposable disposable)
                disposable.Dispose();
        }
    }
}

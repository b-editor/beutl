using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// O(1) array-backed read-only map keyed by dense <see cref="RenderFragmentId"/> values from one request.
/// </summary>
internal sealed class DenseFragmentMap<T> : IReadOnlyDictionary<RenderFragmentId, T>
{
    public static readonly DenseFragmentMap<T> Empty = new();

    private readonly RenderRequestId _requestId;
    private readonly Entry[] _entries;
    private readonly int _count;

    private DenseFragmentMap()
    {
        _entries = [];
    }

    public DenseFragmentMap(RenderRequestId requestId, Entry[] entries, int count)
    {
        _requestId = requestId;
        _entries = entries;
        _count = count;
    }

    public int Count => _count;

    public T this[RenderFragmentId key]
    {
        get
        {
            if (TryGetValue(key, out T? value))
                return value;
            throw new KeyNotFoundException($"Fragment ID {key} was not found.");
        }
    }

    public bool ContainsKey(RenderFragmentId key) => TryGetEntryIndex(key, out int index) && _entries[index].HasValue;

    public bool TryGetValue(RenderFragmentId key, [MaybeNullWhen(false)] out T value)
    {
        if (TryGetEntryIndex(key, out int index))
        {
            ref readonly Entry entry = ref _entries[index];
            if (entry.HasValue)
            {
                value = entry.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private bool TryGetEntryIndex(RenderFragmentId key, out int index)
    {
        if (key.RequestId == _requestId && (ulong)(key.Value - 1L) < (ulong)_entries.Length)
        {
            index = (int)(key.Value - 1L);
            return true;
        }

        index = -1;
        return false;
    }

    public IEnumerable<RenderFragmentId> Keys
    {
        get
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                if (_entries[i].HasValue)
                    yield return new RenderFragmentId(_requestId, i + 1L);
            }
        }
    }

    public IEnumerable<T> Values
    {
        get
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                if (_entries[i].HasValue)
                    yield return _entries[i].Value;
            }
        }
    }

    public IEnumerator<KeyValuePair<RenderFragmentId, T>> GetEnumerator()
    {
        for (int i = 0; i < _entries.Length; i++)
        {
            if (_entries[i].HasValue)
                yield return new KeyValuePair<RenderFragmentId, T>(
                    new RenderFragmentId(_requestId, i + 1L),
                    _entries[i].Value
                );
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal struct Entry
    {
        public bool HasValue;
        public T Value;
    }
}

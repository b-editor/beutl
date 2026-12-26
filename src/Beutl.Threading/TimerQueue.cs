using System.Diagnostics.CodeAnalysis;

namespace Beutl.Threading;

internal sealed class TimerQueue(TimeProvider timeProvider)
{
    private readonly object _lock = new();
    private readonly SortedDictionary<DateTimeOffset, List<DispatcherOperation>> _operations = [];
    private int _count;

    public DateTimeOffset? Next
    {
        get
        {
            if (Volatile.Read(ref _count) == 0)
                return null;

            lock (_lock)
            {
                if (_operations.Count == 0)
                    return null;

                SortedDictionary<DateTimeOffset, List<DispatcherOperation>>.Enumerator enumerator = _operations.GetEnumerator();
                return enumerator.MoveNext() ? enumerator.Current.Key : null;
            }
        }
    }

    public void Enqueue(DateTimeOffset timestamp, DispatchPriority priority, Action operation, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_operations.TryGetValue(timestamp, out List<DispatcherOperation>? stampedOperations))
            {
                stampedOperations.Add(new(operation, priority, ct));
            }
            else
            {
                _operations.Add(timestamp, [new(operation, priority, ct)]);
                Volatile.Write(ref _count, _operations.Count);
            }
        }
    }

    public bool TryDequeue([NotNullWhen(true)] out List<DispatcherOperation>? operations)
    {
        if (Volatile.Read(ref _count) == 0)
        {
            operations = default;
            return false;
        }

        lock (_lock)
        {
            if (_operations.Count == 0)
            {
                operations = default;
                return false;
            }

            SortedDictionary<DateTimeOffset, List<DispatcherOperation>>.Enumerator enumerator = _operations.GetEnumerator();
            if (enumerator.MoveNext() && enumerator.Current.Key <= timeProvider.GetUtcNow())
            {
                operations = enumerator.Current.Value;
                _operations.Remove(enumerator.Current.Key);
                Volatile.Write(ref _count, _operations.Count);

                return true;
            }
        }

        operations = default;
        return false;
    }
}

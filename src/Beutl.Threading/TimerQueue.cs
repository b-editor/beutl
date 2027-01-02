using System.Diagnostics.CodeAnalysis;

namespace Beutl.Threading;

internal sealed class TimerQueue(TimeProvider timeProvider)
{
    private readonly object _lock = new();
    private readonly SortedDictionary<DateTimeOffset, List<DispatcherOperation>> _operations = [];
    private int _count;
    private bool _closed;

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
        TryEnqueue(timestamp, new DispatcherOperation(operation, priority, ct));
    }

    public bool TryEnqueue(DateTimeOffset timestamp, DispatcherOperation operation)
    {
        lock (_lock)
        {
            if (_closed)
                return false;

            if (_operations.TryGetValue(timestamp, out List<DispatcherOperation>? stampedOperations))
            {
                stampedOperations.Add(operation);
            }
            else
            {
                _operations.Add(timestamp, [operation]);
                Volatile.Write(ref _count, _operations.Count);
            }

            return true;
        }
    }

    public List<DispatcherOperation>? CloseAndDrain()
    {
        List<DispatcherOperation>? drained = null;
        lock (_lock)
        {
            _closed = true;
            if (_operations.Count > 0)
            {
                drained = [];
                foreach (List<DispatcherOperation> stampedOperations in _operations.Values)
                {
                    drained.AddRange(stampedOperations);
                }

                _operations.Clear();
                Volatile.Write(ref _count, 0);
            }
        }

        return drained;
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

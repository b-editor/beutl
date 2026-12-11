using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

// A consumer watching a thread's events, whoever started its turns, and the thread's stored events when it began.
public sealed class AgentThreadObservation : IDisposable
{
    private readonly Action _dispose;
    private int _disposed;

    internal AgentThreadObservation(IReadOnlyList<AgentTimelineEvent> stored, Action dispose)
    {
        Stored = stored;
        _dispose = dispose;
    }

    // The thread's events as stored when observing began. The observer gets every event after them, none twice.
    public IReadOnlyList<AgentTimelineEvent> Stored { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _dispose();
    }
}

public sealed partial class AgentRuntimeManager
{
    private readonly ConcurrentDictionary<Guid, ImmutableList<Action<AgentTimelineEvent>>> _observers = new();

    // Watches a thread's events as they are stored, besides the callbacks of whoever started the turn, such as a phone
    // watching a turn the desktop started. The stored events are read in order with the events being stored, so the
    // observer misses none and gets none it was given in Stored. It runs on the runtime's timeline thread and must
    // not block.
    public async Task<AgentThreadObservation> ObserveThreadAsync(
        string projectPath, Guid threadId, Action<AgentTimelineEvent> observer, CancellationToken cancellationToken = default)
    {
        var result = new TaskCompletionSource<AgentThreadObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = cancellationToken.Register(() => result.TrySetCanceled(cancellationToken));
        Func<Task> action = async () =>
        {
            try
            {
                var stored = await _store.ReadTimelineAsync(projectPath, threadId, cancellationToken).ConfigureAwait(false);
                _observers.AddOrUpdate(threadId, _ => [observer], (_, list) => list.Add(observer));
                var observation = new AgentThreadObservation(stored, () => RemoveObserver(threadId, observer));
                // A caller that gave up gets nothing, so nothing must stay registered for it.
                if (!result.TrySetResult(observation))
                    observation.Dispose();
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        };
        if (!_timeline.Writer.TryWrite(new TimelineWork(null, null, Action: action)))
            throw new ObjectDisposedException(nameof(AgentRuntimeManager));
        return await result.Task.ConfigureAwait(false);
    }

    // Runs work in order with the events being stored and with observers beginning to watch, so an event that work
    // stores and announces reaches each observer exactly once, either in its stored events or live.
    private async Task<T> InTimelineAsync<T>(Func<Task<T>> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> action = async () =>
        {
            try
            {
                result.TrySetResult(await work().ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        };
        if (!_timeline.Writer.TryWrite(new TimelineWork(null, null, Action: action)))
            throw new ObjectDisposedException(nameof(AgentRuntimeManager));
        return await result.Task.ConfigureAwait(false);
    }

    private void RemoveObserver(Guid threadId, Action<AgentTimelineEvent> observer)
    {
        while (_observers.TryGetValue(threadId, out var list))
        {
            var remaining = list.Remove(observer);
            if (remaining.IsEmpty
                    ? _observers.TryRemove(new KeyValuePair<Guid, ImmutableList<Action<AgentTimelineEvent>>>(threadId, list))
                    : _observers.TryUpdate(threadId, remaining, list))
                return;
        }
    }

    private void NotifyObservers(AgentTimelineEvent entry)
    {
        if (!_observers.TryGetValue(entry.ThreadId, out var observers))
            return;
        foreach (var observer in observers)
        {
            try
            {
                observer(entry);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An agent thread observer failed.");
            }
        }
    }
}

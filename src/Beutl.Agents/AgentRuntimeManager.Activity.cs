using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

// A thread whose turn is running, and whether that turn waits for the user to answer a permission request or a question.
public sealed record AgentThreadActivity(string ProjectPath, Guid ThreadId, Guid TurnId, bool IsWaitingForUser);

public sealed partial class AgentRuntimeManager
{
    // A thread's turn started or ended, or began or stopped waiting for the user. The arguments are the project path and
    // the thread; GetActiveThreads tells the new state. Handlers run on the runtime's threads and must not block.
    public event Action<string, Guid>? ThreadActivityChanged;

    // A project's thread list changed: a thread was added, removed, renamed, read or had new activity. The argument is
    // the project path. Handlers run on the writer's thread and must not throw.
    public event Action<string>? ThreadsChanged
    {
        add => _store.ThreadsChanged += value;
        remove => _store.ThreadsChanged -= value;
    }

    // The threads whose turns run now, whoever started them.
    public IReadOnlyList<AgentThreadActivity> GetActiveThreads()
    {
        var threads = new List<AgentThreadActivity>();
        foreach (var (threadId, session) in _sessions)
        {
            if (session.Active is { } turn)
                threads.Add(
                    new AgentThreadActivity(
                        session.ProjectPath,
                        threadId,
                        turn.Id,
                        Volatile.Read(ref turn.WaitingForUser) > 0
                    )
                );
        }
        return threads;
    }

    private void RaiseThreadActivityChanged(string projectPath, Guid threadId)
    {
        try
        {
            ThreadActivityChanged?.Invoke(projectPath, threadId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent thread activity consumer failed.");
        }
    }

    // Marks the turn as waiting for the user while the answer is awaited.
    private async Task<T> WaitForUserAsync<T>(Session session, Guid threadId, ActiveTurn turn, Func<Task<T>> answer)
    {
        Interlocked.Increment(ref turn.WaitingForUser);
        RaiseThreadActivityChanged(session.ProjectPath, threadId);
        try
        {
            return await answer().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref turn.WaitingForUser);
            RaiseThreadActivityChanged(session.ProjectPath, threadId);
        }
    }
}

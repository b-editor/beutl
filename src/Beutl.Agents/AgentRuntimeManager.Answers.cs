using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public enum AgentAnswerResult
{
    // The answer was taken.
    Answered,

    // Nothing of the thread's running turn waits for an answer by that ID: it was answered already, its turn ended, or
    // it never waited, as a request the permission mode or a remembered decision answered.
    NotPending,

    // The request does not offer that decision.
    NotOffered,
}

// Lets a party other than the turn's starter answer its permission requests and questions, such as a phone answering one
// the desktop's Agent tab shows. The first answer wins, whoever gives it; the starter's prompt is told the answer and
// closed, and every observer sees the request resolved through the stored ...Resolved event.
public sealed partial class AgentRuntimeManager
{
    public AgentAnswerResult RespondToPermission(Guid threadId, string requestId, AgentPermissionDecision decision)
    {
        if (FindPendingAnswer(threadId, requestId) is not { Request: AgentPermissionRequest request } pending)
            return AgentAnswerResult.NotPending;
        if (request.Options is { } options && options.All(option => option.Decision != decision))
            return AgentAnswerResult.NotOffered;
        return AnswerElsewhere(pending, decision);
    }

    public AgentAnswerResult AnswerQuestion(
        Guid threadId,
        string requestId,
        IReadOnlyDictionary<string, string[]> answers
    ) =>
        FindPendingAnswer(threadId, requestId) is { Request: AgentUserQuestionRequest } pending
            ? AnswerElsewhere(pending, answers)
            : AgentAnswerResult.NotPending;

    private PendingAnswer? FindPendingAnswer(Guid threadId, string requestId) =>
        _sessions.TryGetValue(threadId, out var session)
        && session.Active is { } turn
        && turn.PendingAnswers.TryGetValue(requestId, out var pending)
            ? pending
            : null;

    private AgentAnswerResult AnswerElsewhere(PendingAnswer pending, object answer)
    {
        if (!pending.TryClaim())
            return AgentAnswerResult.NotPending;
        try
        {
            pending.TellStarter(answer);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An agent turn's prompt could not show an answer given elsewhere.");
        }
        pending.SetAnswer(answer);
        return AgentAnswerResult.Answered;
    }

    // The first answer: the starter's callback's, or another party's. The callback's token is cancelled once it is given,
    // which closes the starter's prompt when another party answered first.
    private static async Task<T> WaitForFirstAnswerAsync<T>(
        PendingAnswer pending,
        Func<CancellationToken, Task<T>> ask,
        CancellationToken cancellationToken
    )
        where T : notnull
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<T> asked;
        try
        {
            asked = ask(asking.Token);
        }
        catch (Exception ex)
        {
            asked = Task.FromException<T>(ex);
        }
        _ = asked.ContinueWith(
            static (task, state) =>
            {
                var pending = (PendingAnswer)state!;
                if (!pending.TryClaim())
                    return;
                if (task.IsCompletedSuccessfully)
                    pending.SetAnswer(task.Result);
                else
                    pending.Fail(task);
            },
            pending,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        try
        {
            return (T)await pending.Answer.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await asking.CancelAsync().ConfigureAwait(false);
        }
    }

    // A permission request or a question waiting for its first answer.
    private sealed class PendingAnswer(object request, Action<object> tellStarter)
    {
        private readonly TaskCompletionSource<object> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _claimed;

        public object Request { get; } = request;

        public Task<object> Answer => _answer.Task;

        // Only the first party to claim it answers.
        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        public void TellStarter(object answer) => tellStarter(answer);

        public void SetAnswer(object answer) => _answer.TrySetResult(answer);

        public void Fail(Task failed)
        {
            if (failed.Exception is { } exception)
                _answer.TrySetException(exception.InnerExceptions);
            else
                _answer.TrySetCanceled();
        }
    }
}

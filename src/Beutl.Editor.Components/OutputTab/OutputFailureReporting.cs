using Beutl.Editor.Components.Helpers;
using Beutl.Services;

namespace Beutl.Editor.Components.OutputTab;

// An output failure carries whether it has been shown, so that each one is shown once: by the output context that
// reported it, or else by the first of those awaiting the output (its Encode button, a run of the checked profiles).
internal static class OutputFailureReporting
{
    private static readonly object s_reportedFailureKey = new();

    internal static bool WasFailureReported(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (failure.Data.Contains(s_reportedFailureKey))
        {
            return true;
        }

        if (failure is not AggregateException aggregate)
        {
            return false;
        }

        IReadOnlyList<Exception> innerFailures = aggregate.Flatten().InnerExceptions;
        return innerFailures.Count > 0 && innerFailures.All(WasFailureReported);
    }

    internal static void MarkFailureAsReported(Exception failure)
    {
        failure.Data[s_reportedFailureKey] = true;
    }

    // Marked before it is shown, so another caller awaiting the same output skips it.
    internal static async ValueTask ReportUnreportedFailureAsync(Exception failure, INotificationService notifications)
    {
        if (WasFailureReported(failure))
        {
            return;
        }

        MarkFailureAsReported(failure);
        await failure.Handle(notifications);
    }
}

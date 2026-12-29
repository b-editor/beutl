using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public partial class ProjectService
{
    private async Task NotifyOpenedAsync(Project project)
    {
        if (Opened is { } opened)
        {
            foreach (Func<Project, Task> handler in opened.GetInvocationList())
            {
                await handler(project);
            }
        }
    }

    private IEnumerable<Func<ProjectCloseContext, CancellationToken, Task>>
        EnumerateRollbackCloseHandlers()
    {
        if (ClosingPreparing is { } closingPreparing)
        {
            foreach (Func<ProjectCloseContext, CancellationToken, Task> handler
                     in closingPreparing.GetInvocationList())
            {
                yield return handler;
            }
        }

        if (Closing is { } closing)
        {
            foreach (Func<ProjectCloseContext, CancellationToken, Task> handler
                     in closing.GetInvocationList())
            {
                yield return handler;
            }
        }
    }

    private static async Task InvokeCloseHandlersAsync(
        Func<ProjectCloseContext, CancellationToken, Task>? handlers,
        ProjectCloseContext closeContext,
        CancellationToken cancellationToken)
    {
        if (handlers is { } closeHandlers)
        {
            foreach (Func<ProjectCloseContext, CancellationToken, Task> handler
                     in closeHandlers.GetInvocationList())
            {
                await handler(closeContext, cancellationToken);
            }
        }
    }

    private async Task NotifyClosingFinalizingAsync(ProjectCloseContext closeContext)
    {
        if (ClosingFinalizing is { } closingFinalizing)
        {
            foreach (Func<ProjectCloseContext, CancellationToken, Task> handler
                     in closingFinalizing.GetInvocationList())
            {
                try
                {
                    await handler(closeContext, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A project-close finalizer failed.");
                }
            }
        }
    }

    // The computers that share a project get what was changed in it once no window shows it any more. Returns the one that has
    // changed what is shown now.
    private RemoteControl.RemotePublicKey? TellSynchronizer(ProjectTransitionCommit commit)
    {
        if (Synchronizer is not { } synchronizer || commit.Session.FilePath is not { } file) return null;
        if (commit.Change == ProjectSessionChange.Activated) return synchronizer.OnShown(file);

        if (commit.Change != ProjectSessionChange.Loaded) synchronizer.OnLeft(file);
        return null;
    }

    private void PublishTransitionCommitted(ProjectTransitionCommit commit)
    {
        commit = commit with { TakenInFrom = TellSynchronizer(commit) };
        if (TransitionCommitted is not { } transitionCommitted)
        {
            return;
        }

        foreach (Action<ProjectTransitionCommit> handler in transitionCommitted.GetInvocationList())
        {
            try
            {
                handler(commit);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A committed project-transition handler failed.");
            }
        }
    }
}

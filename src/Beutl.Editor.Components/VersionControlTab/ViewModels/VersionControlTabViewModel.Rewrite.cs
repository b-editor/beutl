using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal partial class VersionControlTabViewModel
{
    private (int Revision, string Branch)? _upstreamRewriteCheck;

    // Checks the upstream once per service and branch when the tab becomes visible, so a copy that
    // was opened after another computer rewrote the remote history can ask what to do.
    private async Task CheckUpstreamRewriteAsync()
    {
        if (_disposed
            || _versionControlCoordinator is null
            || _service?.Repository is null
            || !IsTracked.Value
            || HasBlockingGuidance.Value
            || IsRemoteOperationRunning.Value
            || _currentBranch is null
            || _serviceBindingCancellation is null)
        {
            return;
        }

        var identity = (_serviceRevision, _currentBranch);
        if (_upstreamRewriteCheck == identity)
        {
            return;
        }

        IProjectVersionControlService service = _service;
        int revision = _serviceRevision;
        CancellationToken cancellationToken = _serviceBindingCancellation.Token;
        bool completed;
        try
        {
            completed = await _versionControlCoordinator.CheckUpstreamRewriteAsync(
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not check whether the remote branch was rewritten.");
            return;
        }

        if (completed && IsCurrentService(service, revision, cancellationToken))
        {
            _upstreamRewriteCheck = identity;
        }
    }
}

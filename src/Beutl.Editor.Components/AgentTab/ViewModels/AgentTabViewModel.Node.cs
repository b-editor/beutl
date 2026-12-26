using Beutl.Agents;
using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private RuntimeComponentStatus? _closedNodeStatus;
    private bool _hasPreparedNode;

    // The installation of Node.js, which starts by itself when an agent is first asked for something. Every tab shows the same one.
    public AgentNodeNotice? NodeNotice
    {
        get;
        private set => Set(ref field, value);
    }
    public bool HasNodeNotice => NodeNotice is not null;

    private void OnNodeStatusChanged() =>
        Post(() =>
        {
            UpdateNodeNotice();
            // Nobody could be asked for the limits of the plan before.
            if (
                _host.Runtime.NodeStatus.State == RuntimeComponentState.Idle
                && (HasPromptContent || Transcript.LimitedTurnId is not null)
            )
                _ = RequestUsageLimitsAsync();
        });

    private void UpdateNodeNotice()
    {
        var status = _host.Runtime.NodeStatus;
        NodeNotice =
            status.State is RuntimeComponentState.Installing or RuntimeComponentState.Failed
            && !ReferenceEquals(status, _closedNodeStatus)
                ? new(status)
                : null;
        Notify(nameof(HasNodeNotice));
    }

    public void CloseNodeNotice()
    {
        _closedNodeStatus = NodeNotice?.Status;
        UpdateNodeNotice();
    }

    // Sends the message that the failure kept back, which starts the installation again, or else only the installation.
    public Task RetryNodeAsync() =>
        _controller?.MessageWithoutNode is { } message && CanPromoteQueuedMessage && QueuedMessages.Contains(message)
            ? PromoteQueuedMessageAsync(message)
            : InstallNodeAsync(isAskedFor: true);

    // As the user begins to write, so that less is left to wait for once the message is sent. Only once: after a failure it is
    // up to the user to try again.
    private Task PrepareNodeAsync()
    {
        if (_hasPreparedNode || SelectedProvider is not { IsAvailable: true })
            return Task.CompletedTask;
        _hasPreparedNode = true;
        return InstallNodeAsync(isAskedFor: false);
    }

    private async Task InstallNodeAsync(bool isAskedFor)
    {
        if (_disposed)
            return;
        var ct = _lifetime.Token;
        try
        {
            await Task.Run(() => _host.Runtime.PrepareAsync(isAskedFor, ct), ct);
        }
        catch (Exception ex) when (ex is AgentNodeException or OperationCanceledException)
        {
            // The notice says so.
        }
        catch (Exception ex)
        {
            // A message that is sent fails with it too, and says so.
            s_logger.LogWarning(ex, "Could not prepare the agent worker.");
        }
    }
}

// What stands above the composer while Node.js is installed, and when that has failed.
internal sealed record AgentNodeNotice(RuntimeComponentStatus Status)
{
    public bool IsFailed => Status.State == RuntimeComponentState.Failed;
    public string Title { get; } =
        Status switch
        {
            { State: RuntimeComponentState.Failed } => AgentStrings.NodeDownloadFailed,
            { Progress.Stage: RuntimeComponentInstallStage.Preparing or RuntimeComponentInstallStage.Downloading } =>
                AgentStrings.NodeDownloading,
            _ => AgentStrings.NodeUnpacking,
        };
    public string? Detail { get; } =
        Status switch
        {
            { Failure: { } failure } => RuntimeComponentText.DescribeFailure(failure),
            { Progress: { Stage: RuntimeComponentInstallStage.Downloading, BytesTotal: { } total } progress } =>
                string.Format(
                    CultureInfo.CurrentCulture,
                    AgentStrings.NodeDownloadProgress,
                    FormatMegabytes(progress.BytesDone),
                    FormatMegabytes(total)
                ),
            _ => null,
        };
    public double Progress => Status.Progress.Fraction ?? 0;
    public bool IsIndeterminate => Status.Progress.Fraction is null;

    private static string FormatMegabytes(long bytes) =>
        (bytes / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture);
}

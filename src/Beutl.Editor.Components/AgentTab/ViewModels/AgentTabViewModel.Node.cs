using Beutl.Agents;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private AgentNodeStatus? _closedNodeStatus;
    private bool _hasPreparedNode;

    // The download of Node.js, which starts by itself when an agent is first asked for something. Every tab shows the same one.
    public AgentNodeNotice? NodeNotice { get; private set => Set(ref field, value); }
    public bool HasNodeNotice => NodeNotice is not null;

    private void OnNodeStatusChanged() => Post(() =>
    {
        UpdateNodeNotice();
        // Nobody could be asked for the limits of the plan before.
        if (_host.Runtime.NodeStatus.State == AgentNodeState.Idle && (HasPromptContent || Transcript.LimitedTurnId is not null))
            _ = RequestUsageLimitsAsync();
    });

    private void UpdateNodeNotice()
    {
        var status = _host.Runtime.NodeStatus;
        NodeNotice = status.State == AgentNodeState.Idle || ReferenceEquals(status, _closedNodeStatus) ? null : new(status);
        Notify(nameof(HasNodeNotice));
    }

    public void CloseNodeNotice()
    {
        _closedNodeStatus = NodeNotice?.Status;
        UpdateNodeNotice();
    }

    // Sends the message that the failure kept back, which starts the download again, or else only the download.
    public Task RetryNodeAsync()
        => _controller?.MessageWithoutNode is { } message && CanPromoteQueuedMessage && QueuedMessages.Contains(message)
            ? PromoteQueuedMessageAsync(message) : DownloadNodeAsync();

    // As the user begins to write, so that less is left to wait for once the message is sent. Only once: after a failure it is
    // up to the user to try again.
    private Task PrepareNodeAsync()
    {
        if (_hasPreparedNode || SelectedProvider is not { IsAvailable: true })
            return Task.CompletedTask;
        _hasPreparedNode = true;
        return DownloadNodeAsync();
    }

    private async Task DownloadNodeAsync()
    {
        if (_disposed)
            return;
        var ct = _lifetime.Token;
        try
        {
            await Task.Run(() => _host.Runtime.PrepareAsync(ct), ct);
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

// What stands above the composer while Node.js is downloaded, and when that has failed.
internal sealed record AgentNodeNotice(AgentNodeStatus Status)
{
    public bool IsFailed => Status.State == AgentNodeState.Failed;
    public string Title { get; } = Status.State switch
    {
        AgentNodeState.Failed => AgentStrings.NodeDownloadFailed,
        AgentNodeState.Unpacking => AgentStrings.NodeUnpacking,
        _ => AgentStrings.NodeDownloading
    };
    public string? Detail { get; } = Status switch
    {
        { State: AgentNodeState.Failed, IsOffline: true } => AgentStrings.NodeOffline,
        { State: AgentNodeState.Failed } => Status.Failure,
        { State: AgentNodeState.Downloading, BytesTotal: { } total } => string.Format(CultureInfo.CurrentCulture,
            AgentStrings.NodeDownloadProgress, FormatMegabytes(Status.BytesDone), FormatMegabytes(total)),
        _ => null
    };
    public double Progress => Status.BytesTotal is > 0 and var total ? (double)Status.BytesDone / total : 0;
    public bool IsIndeterminate => Status is not { State: AgentNodeState.Downloading, BytesTotal: not null };

    private static string FormatMegabytes(long bytes) => (bytes / 1e6).ToString("0.0", CultureInfo.CurrentCulture);
}

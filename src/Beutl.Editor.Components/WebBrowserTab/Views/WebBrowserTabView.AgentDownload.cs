namespace Beutl.Editor.Components.WebBrowserTab.Views;

// The tab's downloads as an agent starts them. They take the same way as the user's, without the question.
internal partial class WebBrowserTabView
{
    private BrowserAgentDownload? _agentDownload;

    // Set while the options of a file are open. Accept fails once the user has answered.
    private (string Name, Func<BrowserDownloadOptions, bool> Accept)? _openDownloadOptions;

    // Cancels the open options (the pending download is declined) when their popup closes without an answer.
    private Action? _cancelOpenDownloadOptions;

    // Which request the open options belong to, so a replaced request's cleanup cannot clear a newer one's.
    private int _downloadOptionsGeneration;

    private bool IsAgentWaitingForDownload => _agentDownload is { IsWaiting: true };

    BrowserAgentDownload? IBrowserTabAgentPage.Download => _agentDownload;

    string? IBrowserTabAgentPage.OfferedDownload =>
        _openDownloadOptions?.Name
        ?? (_pendingPageDownloadRequest is { } request ? NameDownload(request.Uri, request.SuggestedName) : null);

    BrowserAgentDownload? IBrowserTabAgentPage.StartDownload(
        string directory,
        Uri? uri,
        string? name,
        BrowserReferrerPolicy? referrerPolicy,
        Uri? document
    )
    {
        if (_disposed || _viewModel == null)
            return null;
        bool asking = _openDownloadOptions != null || _pendingPageDownloadRequest != null;
        if (
            uri != null
                ? asking || _downloadCancellation != null
                : _downloadCancellation != null && _openDownloadOptions == null
        )
            return null;

        if (
            uri == null
            && _openDownloadOptions is { } options
            && !options.Accept(new BrowserDownloadOptions(directory, AddToTimeline: false))
        )
        {
            return null;
        }

        var download = _agentDownload = new BrowserAgentDownload(directory);
        if (uri != null)
        {
            _ = DownloadMediaAsync(uri, name, document ?? DocumentReferrer, referrerPolicy ?? DocumentReferrerPolicy);
        }
        else if (_openDownloadOptions == null && _pendingPageDownloadRequest is { } request)
        {
            _ = StartPageDownloadAsync(request);
        }

        return download;
    }

    void IBrowserTabAgentPage.EndDownloadWait()
    {
        if (IsAgentWaitingForDownload)
            _agentDownload = null;
    }

    // The agent's download, when the file about to be saved is the one it waits for.
    private BrowserAgentDownload? TakeAgentDownload(Uri uri, string? suggestedName, CancellationTokenSource transfer)
    {
        if (_agentDownload is not { IsWaiting: true } download)
            return null;
        download.Start(NameDownload(uri, suggestedName), transfer);
        return download;
    }

    private static string NameDownload(Uri uri, string? suggestedName) =>
        !string.IsNullOrWhiteSpace(suggestedName) ? suggestedName
        : Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath)) is { Length: > 0 } name ? name
        : uri.Host;
}

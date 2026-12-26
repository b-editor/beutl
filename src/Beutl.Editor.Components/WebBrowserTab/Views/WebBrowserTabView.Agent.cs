using Avalonia.Interactivity;
using Avalonia.Platform;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

// The tab as an agent reaches it through the browser tools: the page operations it may call, and the panel that
// asks the user to let agents in and shows that an agent is at work.
internal partial class WebBrowserTabView : IBrowserTabAgentPage
{
    private IDisposable? _agentSubscription;

    // Set while the native web view exists; a page script has nothing to run in before that.
    private bool _hasAdapter;

    bool IBrowserTabAgentPage.CanRunScripts =>
        !_disposed && (PageScriptRunner != null || (_webView != null && _hasAdapter));

    Task<string?> IBrowserTabAgentPage.RunScriptAsync(string script) => RunPageScriptAsync(script);

    // Set while the native web view exists, on engines that reach into frames.
    private IBrowserFrameScripts? _frameScripts;

    IReadOnlyList<BrowserFrameScript> IBrowserTabAgentPage.Frames => _frameScripts?.Frames ?? [];

    internal Func<Task<byte[]>>? PageCapturer { get; set; }

    Task<byte[]> IBrowserTabAgentPage.CaptureAsync() =>
        PageCapturer?.Invoke() ?? BrowserPageCapture.CaptureAsync(_webView?.TryGetPlatformHandle());

    // The address bar's own path, so a media address becomes a download the user confirms, as it does for them.
    void IBrowserTabAgentPage.Navigate(Uri uri)
    {
        if (_viewModel == null)
            return;
        _viewModel.Address.Value = uri.AbsoluteUri;
        NavigateFromAddress();
    }

    bool IBrowserTabAgentPage.GoBack()
    {
        if (_webView == null || _viewModel?.CanGoBack.Value != true)
            return false;
        OnBackClick(this, new RoutedEventArgs());
        return true;
    }

    bool IBrowserTabAgentPage.GoForward()
    {
        if (_webView == null || _viewModel?.CanGoForward.Value != true)
            return false;
        OnForwardClick(this, new RoutedEventArgs());
        return true;
    }

    bool IBrowserTabAgentPage.Reload()
    {
        if (_webView == null || _viewModel?.HasWebAddress.Value != true)
            return false;
        OnRefreshClick(this, new RoutedEventArgs());
        return true;
    }

    void IBrowserTabAgentPage.StopLoading() => OnStopClick(this, new RoutedEventArgs());

    private void AttachAgent(WebBrowserTabViewModel viewModel)
    {
        BrowserTabAgent agent = viewModel.Agent;
        agent.Page = this;
        _agentSubscription = new CompositeDisposable(
            agent.IsActive.Subscribe(active =>
            {
                UpdateAgentPanel(agent);
                KeepFocusFromPage(_webView?.TryGetPlatformHandle(), active);
            }),
            agent.IsAsking.Subscribe(_ => UpdateAgentPanel(agent))
        );
    }

    private void DetachAgent(WebBrowserTabViewModel viewModel)
    {
        _agentSubscription?.Dispose();
        _agentSubscription = null;
        if (ReferenceEquals(viewModel.Agent.Page, this))
            viewModel.Agent.Page = null;
        AgentPanel.IsVisible = false;
        KeepFocusFromPage(_webView?.TryGetPlatformHandle(), false);
    }

    // What an agent does in the page must not take the keyboard from what the user works in. It lasts as long as the agent
    // is active, since a page can focus a field some time after the click that opened it.
    private static void KeepFocusFromPage(IPlatformHandle? handle, bool keep)
    {
        if (OperatingSystem.IsMacOS() && handle is IAppleWKWebViewPlatformHandle apple)
            MacOSWebViewFocus.SetUserOnly(apple, keep);
    }

    private void UpdateAgentPanel(BrowserTabAgent agent)
    {
        bool asking = agent.IsAsking.Value;
        AgentPanel.IsVisible = asking || agent.IsActive.Value;
        BrowserAgentUpload? upload = asking ? agent.AskedUpload : null;
        AgentStatusText.Text =
            upload != null ? string.Format(Strings.BrowserAgentUpload, upload.Site)
            : asking ? Strings.BrowserAgentAllow
            : Strings.BrowserAgentOperating;
        AgentDetailText.Text =
            upload != null ? string.Join('\n', upload.Paths.Select(ShowPath)) : Strings.BrowserAgentAllowDetail;
        AgentDetailText.IsVisible = asking;
        AgentAllowOnceButton.IsVisible = AgentAllowAlwaysButton.IsVisible = upload == null;
        AgentSendFilesButton.IsVisible = upload != null;
        AgentAnswerButtons.IsVisible = asking;
        // A question has its own answers; Stop is for the work that follows.
        AgentStopButton.IsVisible = !asking;
    }

    // A name can hold line breaks and marks that turn the text around, which would make it look like another.
    private static string ShowPath(string path) =>
        string.Concat(
            path.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '\uFFFD' : c)
        );

    private void OnAgentSendFilesClick(object? sender, RoutedEventArgs e) =>
        _viewModel?.Agent.Answer(BrowserAgentAnswer.Once);

    private void OnAgentStopClick(object? sender, RoutedEventArgs e) => _viewModel?.Agent.Stop();

    private void OnAgentAllowAlwaysClick(object? sender, RoutedEventArgs e) =>
        _viewModel?.Agent.Answer(BrowserAgentAnswer.Always);

    private void OnAgentAllowOnceClick(object? sender, RoutedEventArgs e) =>
        _viewModel?.Agent.Answer(BrowserAgentAnswer.Once);

    private void OnAgentDenyClick(object? sender, RoutedEventArgs e) =>
        _viewModel?.Agent.Answer(BrowserAgentAnswer.Deny);
}

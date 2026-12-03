using Avalonia.Interactivity;

using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

// The tab as an agent reaches it through the browser tools: the page operations it may call, and the panel that
// asks the user to allow a site and shows that an agent is at work.
internal partial class WebBrowserTabView : IBrowserTabAgentPage
{
    private IDisposable? _agentSubscription;
    // Set while the native web view exists; a page script has nothing to run in before that.
    private bool _hasAdapter;

    bool IBrowserTabAgentPage.CanRunScripts => !_disposed && (PageScriptRunner != null || (_webView != null && _hasAdapter));

    Task<string?> IBrowserTabAgentPage.RunScriptAsync(string script) => RunPageScriptAsync(script);

    // The address bar's own path, so a media address becomes a download the user confirms, as it does for them.
    void IBrowserTabAgentPage.Navigate(Uri uri)
    {
        if (_viewModel == null) return;
        _viewModel.Address.Value = uri.AbsoluteUri;
        NavigateFromAddress();
    }

    bool IBrowserTabAgentPage.GoBack()
    {
        if (_webView == null || _viewModel?.CanGoBack.Value != true) return false;
        OnBackClick(this, new RoutedEventArgs());
        return true;
    }

    bool IBrowserTabAgentPage.GoForward()
    {
        if (_webView == null || _viewModel?.CanGoForward.Value != true) return false;
        OnForwardClick(this, new RoutedEventArgs());
        return true;
    }

    bool IBrowserTabAgentPage.Reload()
    {
        if (_webView == null || _viewModel?.HasWebAddress.Value != true) return false;
        OnRefreshClick(this, new RoutedEventArgs());
        return true;
    }

    void IBrowserTabAgentPage.StopLoading() => OnStopClick(this, new RoutedEventArgs());

    private void AttachAgent(WebBrowserTabViewModel viewModel)
    {
        BrowserTabAgent agent = viewModel.Agent;
        agent.Page = this;
        _agentSubscription = new CompositeDisposable(
            agent.IsActive.Subscribe(_ => UpdateAgentPanel(agent)),
            agent.Request.Subscribe(_ => UpdateAgentPanel(agent)));
    }

    private void DetachAgent(WebBrowserTabViewModel viewModel)
    {
        _agentSubscription?.Dispose();
        _agentSubscription = null;
        if (ReferenceEquals(viewModel.Agent.Page, this)) viewModel.Agent.Page = null;
        AgentPanel.IsVisible = false;
    }

    private void UpdateAgentPanel(BrowserTabAgent agent)
    {
        BrowserAgentRequest? request = agent.Request.Value;
        AgentPanel.IsVisible = request != null || agent.IsActive.Value;
        AgentStatusText.Text = request switch
        {
            null => Strings.BrowserAgentOperating,
            { Access: BrowserAgentAccess.Read } => string.Format(Strings.BrowserAgentAllowRead, request.Host),
            _ => string.Format(Strings.BrowserAgentAllowAct, request.Host)
        };
        AgentDetailText.IsVisible = request != null;
        AgentAnswerButtons.IsVisible = request != null;
        // A question has its own answers; Stop is for the work that follows.
        AgentStopButton.IsVisible = request == null;
    }

    private void OnAgentStopClick(object? sender, RoutedEventArgs e) => _viewModel?.Agent.Stop();

    private void OnAgentAllowAlwaysClick(object? sender, RoutedEventArgs e) => _viewModel?.Agent.Answer(BrowserAgentAnswer.Always);

    private void OnAgentAllowOnceClick(object? sender, RoutedEventArgs e) => _viewModel?.Agent.Answer(BrowserAgentAnswer.Once);

    private void OnAgentDenyClick(object? sender, RoutedEventArgs e) => _viewModel?.Agent.Answer(BrowserAgentAnswer.Deny);
}

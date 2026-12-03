using Avalonia.Threading;
using Reactive.Bindings;

namespace Beutl.Editor.Components.WebBrowserTab;

// What an agent does to a page, which decides what the user is asked to allow.
internal enum BrowserAgentAccess
{
    Read,
    Act
}

internal enum BrowserAgentRefusal
{
    // The tab has no page an agent could reach.
    Unavailable,
    Denied,
    Stopped
}

internal sealed class BrowserAgentException(BrowserAgentRefusal refusal, string message) : Exception(message)
{
    internal BrowserAgentRefusal Refusal { get; } = refusal;
}

internal enum BrowserAgentAnswer
{
    Deny,
    // Until Beutl closes or the user stops the agent.
    Once,
    // Saved in the browser profile.
    Always
}

// The sites the user has let agents use. The browser tab shares the user's sign-ins, so each site is asked for, and
// acting on one is asked apart from reading it. A site allowed always is in the browser profile; one allowed once is
// kept here until Beutl closes.
internal static class BrowserAgentPermissions
{
    private static readonly Dictionary<string, BrowserAgentAccess> s_session = new(StringComparer.OrdinalIgnoreCase);
    // The user stopped an agent. Nothing is allowed until they answer a question again, not even the saved sites:
    // an agent that calls again a moment after Stop would otherwise carry on.
    private static bool s_suspended;

    internal static bool IsAllowed(BrowserProfile profile, string host, BrowserAgentAccess access)
    {
        if (s_suspended) return false;
        if (s_session.TryGetValue(host, out BrowserAgentAccess allowed) && allowed >= access) return true;
        foreach (BrowserAgentSite site in profile.AgentSites)
        {
            if (string.Equals(site.Host, host, StringComparison.OrdinalIgnoreCase))
                return site.Act || access == BrowserAgentAccess.Read;
        }

        return false;
    }

    internal static void Allow(BrowserProfile profile, string host, BrowserAgentAccess access, bool always)
    {
        s_suspended = false;
        // A profile that cannot be written still lets the agent in for now.
        if (always && profile.AllowAgentSite(host, access == BrowserAgentAccess.Act)) return;
        if (!s_session.TryGetValue(host, out BrowserAgentAccess allowed) || allowed < access) s_session[host] = access;
    }

    internal static void Suspend()
    {
        s_session.Clear();
        s_suspended = true;
    }

    // Forgets what was allowed once, and that an agent was stopped.
    internal static void Reset()
    {
        s_session.Clear();
        s_suspended = false;
    }
}

// The question a tab shows while an agent waits for the user's answer.
internal sealed record BrowserAgentRequest(string Host, BrowserAgentAccess Access);

// The page of a browser tab as an agent reaches it. The tab's view implements it while it shows the tab.
internal interface IBrowserTabAgentPage
{
    bool CanRunScripts { get; }

    Task<string?> RunScriptAsync(string script);

    void Navigate(Uri uri);

    bool GoBack();

    bool GoForward();

    bool Reload();

    void StopLoading();
}

/// <summary>
/// The agent's side of one browser tab: one tool call at a time, the user's permission for the site the tab shows,
/// and what the tab displays while an agent operates it. All of it runs on the UI thread.
/// </summary>
internal sealed class BrowserTabAgent : IDisposable
{
    // How long a tab still says an agent operates it after a call, so the notice does not flicker between calls.
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(8);

    internal static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(50);
    private static int s_lastId;

    private readonly BrowserProfile _profile;
    private readonly Func<Uri> _currentUri;
    private readonly Func<bool> _isLoading;
    private readonly ReactivePropertySlim<bool> _isActive = new();
    private readonly ReactivePropertySlim<BrowserAgentRequest?> _request = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TaskCompletionSource<BrowserAgentAnswer>? _answer;
    private CancellationTokenSource? _operation;
    private IDisposable? _idleTimer;
    private bool _disposed;

    internal BrowserTabAgent(BrowserProfile profile, Func<Uri> currentUri, Func<bool> isLoading)
    {
        _profile = profile;
        _currentUri = currentUri;
        _isLoading = isLoading;
        Id = "tab" + Interlocked.Increment(ref s_lastId).ToString(CultureInfo.InvariantCulture);
    }

    // The ID agents name the tab by. It lasts as long as the tab.
    internal string Id { get; }

    internal IBrowserTabAgentPage? Page { get; set; }

    public IReadOnlyReactiveProperty<bool> IsActive => _isActive;

    public IReadOnlyReactiveProperty<BrowserAgentRequest?> Request => _request;

    /// <summary>
    /// Takes the tab for one tool call: waits for the call before it, for the page to finish loading, and for the
    /// user to allow <paramref name="access"/> to the site.
    /// </summary>
    /// <param name="destination">The site a navigation is about to open, which is then the site to allow.</param>
    /// <param name="navigating">Whether the call leaves the page, and so waits neither for it to load nor to run scripts.</param>
    /// <param name="show">Brings the tab to the front, where its page loads and the user can answer.</param>
    internal async Task<BrowserTabAgentOperation> AcquireAsync(
        BrowserAgentAccess access, Uri? destination, bool navigating, Action show, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken);
        var operation = new CancellationTokenSource();
        _operation = operation;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idleTimer?.Dispose();
            _idleTimer = null;
            _isActive.Value = true;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.Token);

            // A tab that was never in front has no view, and a view makes its web view once it is shown.
            bool Ready() => Page is { } page && (navigating || page.CanRunScripts);
            if (!Ready()) show();
            if (!await WaitUntilAsync(Ready, PageTimeout, linked.Token))
            {
                throw new BrowserAgentException(BrowserAgentRefusal.Unavailable,
                    "The browser tab has no page yet. Its web view may be unavailable on this system.");
            }

            // A page that is still loading is not yet the one the address names.
            if (!navigating) await WaitUntilAsync(() => !_isLoading(), PageTimeout, linked.Token);

            Uri site = destination ?? _currentUri();
            bool web = IsWebSite(site);
            string host = HostOf(site);
            if (!web && access == BrowserAgentAccess.Act)
            {
                // No site means nobody to ask about, and a script in a blank tab could still send the tab anywhere.
                throw new BrowserAgentException(BrowserAgentRefusal.Unavailable,
                    "The browser tab shows no web page to act on. Navigate it to a page first.");
            }

            if (web && !BrowserAgentPermissions.IsAllowed(_profile, host, access))
            {
                show();
                BrowserAgentAnswer answer = await AskAsync(new BrowserAgentRequest(host, access), linked.Token);
                // Stop, pressed before this resumes, outranks the answer: a grant recorded now would undo it.
                linked.Token.ThrowIfCancellationRequested();
                if (answer == BrowserAgentAnswer.Deny)
                {
                    throw new BrowserAgentException(BrowserAgentRefusal.Denied, access == BrowserAgentAccess.Read
                        ? $"The user did not allow the agent to read {host}."
                        : $"The user did not allow the agent to act on {host}.");
                }

                BrowserAgentPermissions.Allow(_profile, host, access, always: answer == BrowserAgentAnswer.Always);
            }

            // The tab can move on while the user answers. The call stays bound to the site that was asked about.
            return new BrowserTabAgentOperation(this, operation, host);
        }
        catch (Exception ex)
        {
            bool stopped = operation.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            // Nothing was done in the tab, so it does not go on saying that an agent operates it.
            if (!_disposed) _isActive.Value = false;
            Release(operation);
            // A tab that closes while a call waits ends the call as a closed tab, not as the user's refusal.
            if (_disposed && ex is OperationCanceledException or BrowserAgentException) throw new ObjectDisposedException(nameof(BrowserTabAgent));
            if (stopped && ex is OperationCanceledException) throw Stopped();
            throw;
        }
    }

    // Ends what the agent is doing here. Its next call asks again, on any site, before it goes on.
    public void Stop()
    {
        BrowserAgentPermissions.Suspend();
        _answer?.TrySetResult(BrowserAgentAnswer.Deny);
        _operation?.Cancel();
        _idleTimer?.Dispose();
        _idleTimer = null;
        _isActive.Value = false;
    }

    public void Answer(BrowserAgentAnswer answer) => _answer?.TrySetResult(answer);

    internal static BrowserAgentException Stopped()
        => new(BrowserAgentRefusal.Stopped, "The user stopped the agent in this browser tab.");

    // The site's name as its pages report it, which is also the form that cannot pass for another site's. Empty
    // for an address that is no web site. Pages write an IPv6 address in brackets, which IdnHost leaves out.
    internal static string HostOf(Uri uri)
        => !IsWebSite(uri) ? "" : uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;

    internal static bool IsWebSite(Uri uri)
        => (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(uri.Host);

    internal void Release(CancellationTokenSource operation)
    {
        if (!ReferenceEquals(_operation, operation)) return;
        _operation = null;
        operation.Dispose();
        _gate.Release();
        if (_disposed || !_isActive.Value) return;
        _idleTimer?.Dispose();
        _idleTimer = DispatcherTimer.RunOnce(() =>
        {
            _idleTimer = null;
            if (_operation == null && !_disposed) _isActive.Value = false;
        }, IdleDelay);
    }

    private async Task<BrowserAgentAnswer> AskAsync(BrowserAgentRequest request, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<BrowserAgentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = answer;
        _request.Value = request;
        try
        {
            // No answer is a refusal: the agent must not wait on a user who is away.
            return await answer.Task.WaitAsync(AnswerTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return BrowserAgentAnswer.Deny;
        }
        finally
        {
            if (ReferenceEquals(_answer, answer)) _answer = null;
            if (!_disposed) _request.Value = null;
        }
    }

    internal static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(s_pollInterval, cancellationToken);
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _answer?.TrySetResult(BrowserAgentAnswer.Deny);
        _operation?.Cancel();
        _idleTimer?.Dispose();
        _idleTimer = null;
        Page = null;
        _isActive.Dispose();
        _request.Dispose();
    }
}

// One tool call's hold on a tab. Stopped is cancelled when the user stops the agent.
internal sealed class BrowserTabAgentOperation(BrowserTabAgent agent, CancellationTokenSource operation, string host) : IDisposable
{
    internal CancellationToken Stopped { get; } = operation.Token;

    // The site the call was allowed for, or empty for a tab that shows none. Its page scripts run nowhere else.
    internal string Host { get; } = host;

    internal BrowserTabAgent Agent => agent;

    public void Dispose() => agent.Release(operation);
}

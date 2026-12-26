using Avalonia.Threading;
using Reactive.Bindings;

namespace Beutl.Editor.Components.WebBrowserTab;

// What an agent does to a page. Reading can be of a blank tab; acting needs a page.
internal enum BrowserAgentAccess
{
    Read,
    Act,
}

internal enum BrowserAgentRefusal
{
    // The tab has no page an agent could reach.
    Unavailable,
    Denied,
    UploadDenied,
    Stopped,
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
    Always,
}

// Whether the user lets agents use the browser. It is asked the first time, for every site and for reading and acting
// alike: the tab shares the user's sign-ins, and the question says so. Always is in the browser profile; once is kept
// here until Beutl closes.
internal static class BrowserAgentPermissions
{
    // One question at a time: the tabs an agent opens together would otherwise each ask.
    private static readonly SemaphoreSlim s_question = new(1, 1);
    private static bool s_once;

    // The user stopped an agent. Nothing is allowed until they answer the question again, not even when it is saved:
    // an agent that calls again a moment after Stop would otherwise carry on.
    private static bool s_suspended;

    // Raised when what is allowed once changed. A saved answer is the profile's AgentsAllowedChanged.
    internal static event Action? OnceChanged;

    internal static bool IsAllowedOnce => s_once;

    internal static bool IsAllowed(BrowserProfile profile) => !s_suspended && (s_once || profile.AgentsAllowed);

    internal static void Allow(BrowserProfile profile, bool always)
    {
        s_suspended = false;
        // A profile that cannot be written still lets the agent in for now.
        if (!always || !profile.SetAgentsAllowed(true))
            SetOnce(true);
    }

    internal static void Suspend()
    {
        s_suspended = true;
        SetOnce(false);
    }

    // Forgets what was allowed once, and that an agent was stopped.
    internal static void Reset()
    {
        s_suspended = false;
        SetOnce(false);
    }

    private static void SetOnce(bool once)
    {
        if (s_once == once)
            return;
        s_once = once;
        OnceChanged?.Invoke();
    }

    // Waits for a question another tab shows. Its answer can make this tab's own unnecessary.
    internal static async Task<IDisposable> BeginQuestionAsync(CancellationToken cancellationToken)
    {
        await s_question.WaitAsync(cancellationToken);
        return Disposable.Create(static () => s_question.Release());
    }
}

// The page of a browser tab as an agent reaches it. The tab's view implements it while it shows the tab.
internal interface IBrowserTabAgentPage
{
    bool CanRunScripts { get; }

    Task<string?> RunScriptAsync(string script);

    // The frames of the page, as IBrowserFrameScripts says.
    IReadOnlyList<BrowserFrameScript> Frames { get; }

    // What the tab shows of its page, as an encoded image.
    Task<byte[]> CaptureAsync();

    void Navigate(Uri uri);

    bool GoBack();

    bool GoForward();

    bool Reload();

    void StopLoading();

    // The name of the file the tab asks the user about.
    string? OfferedDownload { get; }

    // The file an agent saves or saved last.
    BrowserAgentDownload? Download { get; }

    // Saves uri into the project without asking, or, without one, the file the tab asks about or the next one the page
    // starts. Null is returned when the tab saves something else. Without a policy, the document's own applies. document is
    // the one in a frame that uri was found in.
    BrowserAgentDownload? StartDownload(
        string directory,
        Uri? uri,
        string? name,
        BrowserReferrerPolicy? referrerPolicy,
        Uri? document = null
    );

    // Lets the files the page starts from now on go to the user again.
    void EndDownloadWait();
}

/// <summary>
/// The agent's side of one browser tab: one tool call at a time, the user's permission,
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
    private readonly ReactivePropertySlim<bool> _isAsking = new();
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

    // A tool call holds the tab right now.
    internal bool IsOperating => _operation != null;

    // The files the question is about, when it is not about the browser.
    internal BrowserAgentUpload? AskedUpload { get; private set; }

    // The tab shows the question while an agent waits for the user's answer.
    public IReadOnlyReactiveProperty<bool> IsAsking => _isAsking;

    /// <summary>
    /// Takes the tab for one tool call: waits for the call before it, for the page to finish loading, and for the
    /// user to let agents use the browser.
    /// </summary>
    /// <param name="destination">The address a navigation is about to open, whose site the call is then for.</param>
    /// <param name="navigating">Whether the call leaves the page, and so waits for it to load only when the tab has yet to open it.</param>
    /// <param name="attach">Makes the page work while the tab is behind another one, until the agent is no longer active.</param>
    /// <param name="show">Brings the tab to the front for the question. Disposing the result puts back what was there.</param>
    internal async Task<BrowserTabAgentOperation> AcquireAsync(
        BrowserAgentAccess access,
        Uri? destination,
        bool navigating,
        Action attach,
        Func<IDisposable?> show,
        CancellationToken cancellationToken
    )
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

            // A tab a page opened behind has not loaded its address yet. Sent elsewhere before it has, it would have no
            // such page to go back to.
            bool opening = Page is not { CanRunScripts: true } && IsWebSite(_currentUri());

            // A tab that was never in front has no view yet, and one behind another tab has a page that sleeps.
            attach();
            bool waits = !navigating || opening;
            bool Ready() => Page is { } page && (!waits || page.CanRunScripts);
            if (!await WaitUntilAsync(Ready, PageTimeout, linked.Token))
            {
                throw new BrowserAgentException(
                    BrowserAgentRefusal.Unavailable,
                    "The browser tab has no page yet. Its web view may be unavailable on this system."
                );
            }

            // A page that is still loading is not yet the one the address names.
            if (waits)
                await WaitUntilAsync(() => !_isLoading(), PageTimeout, linked.Token);

            Uri site = destination ?? _currentUri();
            bool web = IsWebSite(site);
            string host = HostOf(site);
            if (!web && access == BrowserAgentAccess.Act)
            {
                throw new BrowserAgentException(
                    BrowserAgentRefusal.Unavailable,
                    "The browser tab shows no web page to act on. Navigate it to a page first."
                );
            }

            if (web && !BrowserAgentPermissions.IsAllowed(_profile))
            {
                using IDisposable question = await BrowserAgentPermissions.BeginQuestionAsync(linked.Token);
                if (!BrowserAgentPermissions.IsAllowed(_profile))
                {
                    using IDisposable? shown = show();
                    BrowserAgentAnswer answer = await AskAsync(linked.Token);
                    // Stop, pressed before this resumes, outranks the answer: a grant recorded now would undo it.
                    linked.Token.ThrowIfCancellationRequested();
                    if (answer == BrowserAgentAnswer.Deny)
                        throw new BrowserAgentException(
                            BrowserAgentRefusal.Denied,
                            "The user did not allow the agent to use the browser."
                        );

                    BrowserAgentPermissions.Allow(_profile, always: answer == BrowserAgentAnswer.Always);
                }
            }

            // The tab can move on while the user answers. The call stays with the site it was made for.
            return new BrowserTabAgentOperation(this, operation, host);
        }
        catch (Exception ex)
        {
            bool stopped = operation.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            // Nothing was done in the tab, so it does not go on saying that an agent operates it.
            if (!_disposed)
                _isActive.Value = false;
            Release(operation);
            // A tab that closes while a call waits ends the call as a closed tab, not as the user's refusal.
            if (_disposed && ex is OperationCanceledException or BrowserAgentException)
                throw new ObjectDisposedException(nameof(BrowserTabAgent));
            if (stopped && ex is OperationCanceledException)
                throw Stopped();
            throw;
        }
    }

    /// <summary>Asks the user, during a call, whether the agent may give files to a page. The answer is for these files alone.</summary>
    internal async Task AskUploadAsync(
        BrowserAgentUpload upload,
        Func<IDisposable?> show,
        CancellationToken cancellationToken
    )
    {
        using IDisposable question = await BrowserAgentPermissions.BeginQuestionAsync(cancellationToken);
        using IDisposable? shown = show();
        AskedUpload = upload;
        try
        {
            BrowserAgentAnswer answer = await AskAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (answer != BrowserAgentAnswer.Once)
                throw new BrowserAgentException(
                    BrowserAgentRefusal.UploadDenied,
                    "The user did not let the agent send these files."
                );
        }
        finally
        {
            AskedUpload = null;
        }
    }

    // Ends what the agent is doing here. Its next call asks again before it goes on.
    public void Stop()
    {
        BrowserAgentPermissions.Suspend();
        Page?.Download?.Cancel();
        _answer?.TrySetResult(BrowserAgentAnswer.Deny);
        _operation?.Cancel();
        _idleTimer?.Dispose();
        _idleTimer = null;
        _isActive.Value = false;
    }

    public void Answer(BrowserAgentAnswer answer) => _answer?.TrySetResult(answer);

    internal static BrowserAgentException Stopped() =>
        new(BrowserAgentRefusal.Stopped, "The user stopped the agent in this browser tab.");

    // The site's name as its pages report it, which is also the form that cannot pass for another site's. Empty
    // for an address that is no web site. Pages write an IPv6 address in brackets, which IdnHost leaves out.
    internal static string HostOf(Uri uri) =>
        !IsWebSite(uri) ? ""
        : uri.HostNameType == UriHostNameType.IPv6 ? uri.Host
        : uri.IdnHost;

    internal static bool IsWebSite(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(uri.Host);

    internal void Release(CancellationTokenSource operation)
    {
        if (!ReferenceEquals(_operation, operation))
            return;
        _operation = null;
        operation.Dispose();
        _gate.Release();
        if (_disposed || !_isActive.Value)
            return;
        _idleTimer?.Dispose();
        _idleTimer = DispatcherTimer.RunOnce(
            () =>
            {
                _idleTimer = null;
                if (_operation == null && !_disposed)
                    _isActive.Value = false;
            },
            IdleDelay
        );
    }

    private async Task<BrowserAgentAnswer> AskAsync(CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<BrowserAgentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = answer;
        _isAsking.Value = true;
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
            if (ReferenceEquals(_answer, answer))
                _answer = null;
            if (!_disposed)
                _isAsking.Value = false;
        }
    }

    internal static async Task<bool> WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(s_pollInterval, cancellationToken);
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _answer?.TrySetResult(BrowserAgentAnswer.Deny);
        _operation?.Cancel();
        _idleTimer?.Dispose();
        _idleTimer = null;
        Page = null;
        _isActive.Dispose();
        _isAsking.Dispose();
    }
}

// One tool call's hold on a tab. Stopped is cancelled when the user stops the agent.
internal sealed class BrowserTabAgentOperation(BrowserTabAgent agent, CancellationTokenSource operation, string host)
    : IDisposable
{
    internal CancellationToken Stopped { get; } = operation.Token;

    // The site the call was made for, or empty for a tab that shows none. Its page scripts run nowhere else.
    internal string Host { get; } = host;

    public void Dispose() => agent.Release(operation);
}

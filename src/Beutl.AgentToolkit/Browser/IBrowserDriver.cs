namespace Beutl.AgentToolkit.Browser;

/// <summary>What a browser tool does to a page. Reading can be of a blank tab; acting needs a page.</summary>
public enum BrowserAccess
{
    /// <summary>Opening a page and reading what it shows.</summary>
    Read,

    /// <summary>Clicking, typing, pressing keys and running scripts in a page.</summary>
    Act,
}

public enum BrowserNavigation
{
    Url,
    Back,
    Forward,
    Reload,
    Stop,
}

/// <summary>What a tool call needs of a tab before it starts.</summary>
/// <param name="Destination">The site a navigation is about to open, whose site the call is then for.</param>
/// <param name="WaitForLoad">
/// Whether the call works on the page the tab shows, and so waits for it to finish loading. A navigation does not.
/// </param>
public readonly record struct BrowserPageRequest(
    BrowserAccess Access,
    Uri? Destination = null,
    bool WaitForLoad = true
);

/// <summary>A browser tab as the tools report it.</summary>
/// <param name="TabId">The ID the browser tools take.</param>
/// <param name="Url">
/// The address the tab shows, or <c>about:blank</c>. Until the user lets agents use the browser, only its scheme and host.
/// </param>
/// <param name="Title">The page's title, or null when it has none or the user has not let agents use the browser.</param>
/// <param name="IsSelected">Whether the tab is the one in front of its dock.</param>
/// <param name="SceneId">The scene whose editor holds the tab, when the host has scenes.</param>
public sealed record BrowserTabInfo(
    string TabId,
    string Url,
    string? Title,
    bool IsLoading,
    bool IsSelected,
    string? SceneId = null,
    string? SceneName = null
);

public enum BrowserDownloadState
{
    /// <summary>No file, or none the page has started yet.</summary>
    None,
    Running,
    Completed,
    Failed,
}

/// <summary>A file a tool saves from a tab.</summary>
/// <param name="FilePath">Where the file is, once it is saved.</param>
/// <param name="Error">Why it was not saved.</param>
/// <param name="IsReported">Whether an earlier read told how it ended.</param>
public sealed record BrowserDownload(
    BrowserDownloadState State,
    string? FileName = null,
    string? FilePath = null,
    long ReceivedBytes = 0,
    long? TotalBytes = null,
    string? Error = null,
    bool IsReported = false
);

/// <summary>What the server of a file learns of the page it was found on.</summary>
public enum BrowserReferrer
{
    /// <summary>What the page's own response allows.</summary>
    Document,
    Origin,

    /// <summary>The page's origin, for a file of the same origin only.</summary>
    SameOrigin,
    None,
}

/// <summary>A file a tab saves from its address.</summary>
/// <param name="FileName">The name the page gives it, which the server's own name outranks.</param>
/// <param name="Document">The document it was found in, when that is one in a frame.</param>
public sealed record BrowserDownloadRequest(
    Uri Url,
    string? FileName = null,
    BrowserReferrer Referrer = BrowserReferrer.Document,
    Uri? Document = null
);

/// <summary>
/// The browser a host offers to <see cref="BrowserTools"/>: the editor's browser tabs, or a browser
/// worker when no editor is open. The driver owns the tabs and decides what the agent may reach.
/// </summary>
/// <remarks>
/// A refusal is thrown as a <see cref="Reconciliation.ReconcileException"/> with one of the
/// <c>browser_*</c> codes of <see cref="Common.ErrorCode"/>.
/// </remarks>
public interface IBrowserDriver
{
    ValueTask<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(CancellationToken cancellationToken);

    /// <summary>Opens a tab, on <paramref name="url"/> or blank. Opening a site is reading it.</summary>
    ValueTask<BrowserTabInfo> OpenTabAsync(Uri? url, CancellationToken cancellationToken);

    ValueTask CloseTabAsync(string tabId, CancellationToken cancellationToken);

    /// <summary>Takes a tab for one tool call, once the user has let agents use the browser.</summary>
    /// <param name="tabId">The tab, or null for the one used last or the selected one.</param>
    ValueTask<IBrowserPage> AcquirePageAsync(
        string? tabId,
        BrowserPageRequest request,
        CancellationToken cancellationToken
    );
}

/// <summary>A file to send to a page, open for reading, so that it stays the one the user was asked about.</summary>
public sealed record BrowserUpload(string Name, Stream Content) : IDisposable
{
    /// <summary>What it held when it was opened. No more of it is sent, should it grow.</summary>
    public long Length { get; } = Content.Length;

    public void Dispose() => Content.Dispose();
}

/// <summary>A document scripts can be run in.</summary>
public interface IBrowserScriptTarget
{
    /// <summary>
    /// Runs a script and returns what it evaluated to, as the engine wrote it, or null when the engine could not run it.
    /// </summary>
    ValueTask<string?> RunScriptAsync(string script, CancellationToken cancellationToken);
}

/// <summary>A frame of a page.</summary>
public interface IBrowserFrame : IBrowserScriptTarget
{
    /// <summary>
    /// A number the host gives the frame and no other, whatever the frame says of itself. It stays when the frame goes to
    /// another address, unless the engine makes a new frame of it.
    /// </summary>
    int Id { get; }
}

/// <summary>A tab held for one tool call. Disposing it lets the next call in.</summary>
public interface IBrowserPage : IBrowserScriptTarget, IAsyncDisposable
{
    /// <summary>The tab as it is now.</summary>
    BrowserTabInfo Tab { get; }

    /// <summary>
    /// The site the call was made for, as <c>location.hostname</c> names it, or empty for a tab that shows no
    /// site. It is fixed for the call: every page script is bound to it and refuses to run in a page of another
    /// site, wherever the tab has gone since.
    /// </summary>
    string Host { get; }

    /// <summary>
    /// The frames of the page, whatever site they are from, for what the main frame cannot reach. One that is no longer
    /// there runs nothing or never answers, and one can be listed under several IDs. An engine that cannot reach into
    /// frames lists none.
    /// </summary>
    ValueTask<IReadOnlyList<IBrowserFrame>> ListFramesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Opens files to send to a page of <paramref name="site"/>. The user is asked first, each time, unless all of them
    /// are media of the project.
    /// </summary>
    /// <param name="maxBytes">The most all of them may hold together.</param>
    ValueTask<IReadOnlyList<BrowserUpload>> OpenUploadsAsync(
        IReadOnlyList<string> paths,
        string site,
        long maxBytes,
        CancellationToken cancellationToken
    );

    /// <summary>Takes a picture of what the tab shows of its page, as an encoded image in the engine's own resolution.</summary>
    ValueTask<byte[]> CaptureAsync(CancellationToken cancellationToken);

    ValueTask NavigateAsync(BrowserNavigation navigation, Uri? url, CancellationToken cancellationToken);

    /// <summary>Waits for a time, or fails as the other calls do once the user stops the agent in the tab.</summary>
    ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken);

    /// <summary>
    /// Waits for a navigation the last action may have started, and until the tab has stopped loading or
    /// <paramref name="timeout"/> has passed.
    /// </summary>
    ValueTask<BrowserTabInfo> SettleAsync(TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a file into the project without asking the user: the one <paramref name="request"/> names, or, when it is
    /// null, the one the tab asks about or else the next one the page starts before the tab is released.
    /// </summary>
    ValueTask StartDownloadAsync(BrowserDownloadRequest? request, CancellationToken cancellationToken);

    /// <summary>The file a tool saved last. It goes on being saved after the tab is released.</summary>
    ValueTask<BrowserDownload> ReadDownloadAsync(CancellationToken cancellationToken);

    /// <summary>The name of a file the tab asks the user about. Nothing is saved until they or a tool take it.</summary>
    ValueTask<string?> ReadOfferedDownloadAsync(CancellationToken cancellationToken);
}

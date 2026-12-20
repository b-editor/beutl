namespace Beutl.Html;

/// <summary>
/// Downloads CEF the first time a page needs it, as the headless host does, but without holding the drawing back: the editor's
/// preview draws on a thread that everything else is drawn on, so a page that finds CEF missing starts the download and is told at
/// once that it cannot be drawn yet. Nobody is asked.
/// </summary>
/// <remarks>
/// A render that writes its output waits for the download instead, before it draws (<see cref="WaitForInstallAsync"/>), so that its
/// pages are not left empty; the preview draws them when the download ends, which <see cref="CefInstallService.Installed"/> says.
/// </remarks>
public sealed class BackgroundCefInstallPolicy(CefInstallService service) : ICefInstallPolicy
{
    /// <summary>The download this policy starts, and what shows how far it has got.</summary>
    public CefInstallService Service => service;

    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        CefInstallResult result = Ensure(cancellationToken);
        failure = result.Failure;
        return result.Installed;
    }

    /// <summary>Starts the download, or joins the one that is under way, and says so, without waiting for it.</summary>
    public CefInstallResult Ensure(CancellationToken cancellationToken) => service.Start();

    public async Task WaitForInstallAsync(CancellationToken cancellationToken)
        => _ = await service.EnsureAsync(cancellationToken).ConfigureAwait(false);

    public string? TakeInstallSummary() => service.TakeSummary();
}

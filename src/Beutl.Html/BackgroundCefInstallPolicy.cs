using Beutl.RuntimeComponents;

namespace Beutl.Html;

/// <summary>
/// Downloads CEF the first time a page needs it, as the headless host does, but without holding the drawing back: the editor's
/// preview draws on a thread that everything else is drawn on, so a page that finds CEF missing starts the download and is told at
/// once that it cannot be drawn yet. Nobody is asked.
/// </summary>
/// <remarks>
/// A render that writes its output waits for the download instead, before it draws (<see cref="WaitForInstallAsync"/>), so that its
/// pages are not left empty; the preview draws them when the download ends, which <see cref="RuntimeComponentInstaller.Installed"/> says.
/// </remarks>
/// <param name="installer">The installer of a <see cref="CefComponent"/>, whose download every page shares.</param>
public sealed class BackgroundCefInstallPolicy(RuntimeComponentInstaller installer) : ICefInstallPolicy
{
    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        CefInstallResult result = Ensure(cancellationToken);
        failure = result.Failure;
        return result.Installed;
    }

    /// <summary>Starts the download, or joins the one that is under way, and says so, without waiting for it.</summary>
    public CefInstallResult Ensure(CancellationToken cancellationToken) => CefInstallResult.From(installer.Start());

    public async Task WaitForInstallAsync(CancellationToken cancellationToken)
        => _ = await installer.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);

    public string? TakeInstallSummary() => installer.TakeSummary();
}

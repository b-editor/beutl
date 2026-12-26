using Beutl.RuntimeComponents;

namespace Beutl.Html;

/// <summary>Whether CEF is installed, and if it is not, why a page cannot be drawn now.</summary>
/// <param name="Installed">Whether CEF is installed and the page can be opened again.</param>
/// <param name="Failure">Why not, in a sentence a person or an agent can act on, when it is not installed.</param>
/// <param name="Installing">
/// Whether CEF is being downloaded, so that it is not that CEF cannot be had but that it is not there yet: the page is drawn when the
/// download ends. False when it is installed, and when it cannot be, which <paramref name="Failure"/> then says.
/// </param>
public readonly record struct CefInstallResult(bool Installed, string? Failure, bool Installing = false)
{
    /// <summary>What a page is told while CEF is being downloaded; it is the reason the page is not drawn yet, and it does not change with the progress.</summary>
    internal const string DownloadingMessage =
        "CEF, which draws HTML pages, is being downloaded; the page is drawn when it is installed.";

    internal static CefInstallResult From(RuntimeComponentResult result) =>
        result switch
        {
            { IsInstalled: true } => new CefInstallResult(true, null),
            { IsInstalling: true } => new CefInstallResult(false, DownloadingMessage, Installing: true),
            // These say it all.
            {
                Failure:
                { Kind: RuntimeComponentFailureKind.Unsupported or RuntimeComponentFailureKind.Declined } failure
            } => new CefInstallResult(false, failure.Message),
            _ => new CefInstallResult(
                false,
                $"CEF, which draws HTML pages, could not be downloaded: {result.Failure?.Message}"
            ),
        };
}

/// <summary>
/// Decides what happens when a page is to be drawn and CEF is not installed: nobody is asked, CEF is downloaded. The headless host
/// has the page wait for it, and the editor, whose preview must go on drawing, has only the renders that write their output wait.
/// </summary>
public interface ICefInstallPolicy
{
    /// <summary>
    /// Called on the thread that is drawing, when CEF is missing. It may take as long as a download does, unless the policy is one
    /// that must not hold the drawing back, such as the editor's, which starts the download and answers at once.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="failure">Why CEF is not available, in a sentence a person can act on, when the result is false.</param>
    /// <returns>Whether CEF is installed now, so the page can be opened again.</returns>
    bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure);

    /// <summary>
    /// What <see cref="TryEnsureInstalled"/> says, and whether CEF is being downloaded when it is not there yet: a page that is told so is
    /// not drawn <i>for now</i>, which is not a failure to report as one. A policy that starts the download without waiting for it, as the
    /// editor's does, gives that; the default says that CEF is not being downloaded.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    CefInstallResult Ensure(CancellationToken cancellationToken)
    {
        bool installed = TryEnsureInstalled(cancellationToken, out string? failure);
        return new CefInstallResult(installed, failure);
    }

    /// <summary>
    /// Called before a render that writes what it draws, off the thread that draws, when the render has pages to draw: completes when CEF
    /// is installed, or when it cannot be, whichever the policy finds out first. It does not report a failure; the pages that are then
    /// drawn do, through <see cref="TryEnsureInstalled"/>. The default asks that on a thread of the pool.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    Task WaitForInstallAsync(CancellationToken cancellationToken) =>
        Task.Run(() => TryEnsureInstalled(cancellationToken, out _), cancellationToken);

    /// <summary>
    /// Says, once, what the policy did to install CEF while a page or a render waited for it, so that what a render or an export reports can
    /// explain why it took so long. Null when there is nothing to say.
    /// </summary>
    string? TakeInstallSummary() => null;
}

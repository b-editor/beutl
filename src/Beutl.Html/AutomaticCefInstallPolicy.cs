using Beutl.RuntimeComponents;

namespace Beutl.Html;

/// <summary>
/// Downloads CEF the first time a page needs it, as the headless host does: nobody is there to ask, and a render that
/// cannot draw its pages is of no use, so the page that needs it waits for the download. Progress goes to the log, and a failure comes
/// back as the reason.
/// </summary>
/// <param name="installer">The installer of a <see cref="CefComponent"/>, whose download every page shares.</param>
public sealed class AutomaticCefInstallPolicy(RuntimeComponentInstaller installer) : ICefInstallPolicy
{
    /// <summary>Says, once, that this policy downloaded CEF while a page waited for it, with the size and the time it took.</summary>
    public string? TakeInstallSummary() => installer.TakeSummary();

    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        // The installer is asked from a pool thread, so a context the caller runs in cannot be waited on.
        var result = CefInstallResult.From(
            Task.Run(() => installer.EnsureInstalledAsync(cancellationToken), cancellationToken)
                .GetAwaiter()
                .GetResult()
        );
        failure = result.Failure;
        return result.Installed;
    }

    public async Task WaitForInstallAsync(CancellationToken cancellationToken) =>
        _ = await installer.EnsureInstalledAsync(cancellationToken).ConfigureAwait(false);
}

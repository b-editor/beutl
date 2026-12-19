namespace Beutl.Html;

/// <summary>
/// Decides what happens when a page is to be drawn and CEF is not installed: the editor asks the person first, and the
/// headless host downloads it.
/// </summary>
public interface ICefInstallPolicy
{
    /// <summary>
    /// Called on the thread that is drawing, when CEF is missing. It may take as long as a download does.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="failure">Why CEF is not available, in a sentence a person can act on, when the result is false.</param>
    /// <returns>Whether CEF is installed now, so the page can be opened again.</returns>
    bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure);

    /// <summary>
    /// Says, once, what the policy did to install CEF while a page waited for it, so that what a render or an export reports can
    /// explain why it took so long. Null when there is nothing to say.
    /// </summary>
    string? TakeInstallSummary() => null;
}

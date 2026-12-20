namespace Beutl.Html;

/// <summary>
/// Downloads CEF the first time a page needs it, as the headless host does: nobody is there to ask, and a render that
/// cannot draw its pages is of no use, so the page that needs it waits for the download. Progress goes to the log, and a failure comes
/// back as the reason.
/// </summary>
public sealed class AutomaticCefInstallPolicy : ICefInstallPolicy
{
    private readonly CefInstallService _service;

    public AutomaticCefInstallPolicy()
        : this(new CefInstallService())
    {
    }

    /// <summary>Downloads CEF through <paramref name="service"/>, which the pages that need it share.</summary>
    /// <param name="service">The download that every page asks; the editor shares its own with what shows it.</param>
    public AutomaticCefInstallPolicy(CefInstallService service) => _service = service;

    internal AutomaticCefInstallPolicy(Func<CefInstaller> installerFactory)
        : this(new CefInstallService(installerFactory))
    {
    }

    /// <summary>Says, once, that this policy downloaded CEF while a page waited for it, with the size and the time it took.</summary>
    public string? TakeInstallSummary() => _service.TakeSummary();

    /// <summary>How long after a download failed the next page does not try it again, since every frame asks.</summary>
    internal TimeSpan RetryDelay
    {
        get => _service.RetryDelay;
        set => _service.RetryDelay = value;
    }

    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        // The service asks from a pool thread, so a context the caller runs in cannot be waited on.
        CefInstallResult result = Task.Run(() => _service.EnsureAsync(cancellationToken), cancellationToken).GetAwaiter().GetResult();
        failure = result.Failure;
        return result.Installed;
    }

    public async Task WaitForInstallAsync(CancellationToken cancellationToken)
        => _ = await _service.EnsureAsync(cancellationToken).ConfigureAwait(false);
}

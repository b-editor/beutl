using Beutl.Html;

namespace Beutl.Services;

/// <summary>
/// What the editor shows of the download of the browser that draws HTML clips: that it runs and how far it has got, or why it failed.
/// </summary>
/// <param name="Text">What is going on, in the language of the editor; null when there is nothing to show.</param>
/// <param name="IsBusy">Whether the download is running.</param>
/// <param name="Progress">How far the download has got, from 0 to 1, or null where that is not known.</param>
/// <param name="IsFailed">Whether the last attempt failed, which <paramref name="Text"/> then says.</param>
public sealed record HtmlRendererStatus(string? Text, bool IsBusy, double? Progress = null, bool IsFailed = false)
{
    public static HtmlRendererStatus Idle { get; } = new(null, false);

    /// <summary>Whether there is something to show: a download that runs, or the reason one failed.</summary>
    public bool IsActive => Text != null;

    /// <summary>What the installation says, now and as it changes. The status changes on the threads the installation runs on.</summary>
    public static IObservable<CefInstallStatus> ObserveInstall(CefInstallService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return Observable.Defer(() => Observable
            .FromEvent<CefInstallStatus>(handler => service.StatusChanged += handler, handler => service.StatusChanged -= handler)
            .StartWith(service.Status));
    }

    /// <summary>What the editor shows of the installation, now and as it changes.</summary>
    public static IObservable<HtmlRendererStatus> Observe(CefInstallService service) => ObserveInstall(service).Select(From);

    public static HtmlRendererStatus From(CefInstallStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        switch (status.State)
        {
            case CefInstallState.Installing:
                CefInstallProgress progress = status.Progress;
                return progress.Stage switch
                {
                    CefInstallStage.Downloading when progress.BytesTotal > 0 => new HtmlRendererStatus(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            Strings.HtmlRendererDownloading,
                            (progress.BytesDone / 1048576.0).ToString("0.#", CultureInfo.CurrentCulture),
                            (progress.BytesTotal / 1048576.0).ToString("0.#", CultureInfo.CurrentCulture)),
                        IsBusy: true,
                        progress.Fraction),
                    CefInstallStage.Verifying => new HtmlRendererStatus(Strings.HtmlRendererVerifying, IsBusy: true),
                    CefInstallStage.Extracting or CefInstallStage.Finishing => new HtmlRendererStatus(Strings.HtmlRendererExtracting, IsBusy: true),
                    _ => new HtmlRendererStatus(Strings.HtmlRendererPreparing, IsBusy: true),
                };
            case CefInstallState.Failed:
                return new HtmlRendererStatus(
                    string.Format(CultureInfo.CurrentCulture, Strings.HtmlRendererInstallFailed, status.Failure),
                    IsBusy: false,
                    IsFailed: true);
            default:
                return Idle;
        }
    }
}

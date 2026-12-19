using Beutl.Html;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Dialogs;

/// <summary>The installation of the browser that draws HTML clips, as the person watches it: progress, and a way to stop.</summary>
public sealed class HtmlRendererInstallDialogViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<HtmlRendererInstallDialogViewModel>();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Func<IProgress<CefInstallProgress>, CancellationToken, Task> _install;
    private readonly Action? _notInstalled;
    private bool _disposed;

    /// <summary>Installs the pinned CEF build.</summary>
    /// <param name="notInstalled">Called when the installation was cancelled or failed, so that the person can be offered it again.</param>
    public HtmlRendererInstallDialogViewModel(Action? notInstalled = null)
        : this(static (progress, cancellationToken) => new CefInstaller().InstallAsync(progress, cancellationToken), notInstalled)
    {
    }

    internal HtmlRendererInstallDialogViewModel(Func<IProgress<CefInstallProgress>, CancellationToken, Task> install, Action? notInstalled = null)
    {
        _install = install;
        _notInstalled = notInstalled;
    }

    public string Description => Strings.HtmlRendererInstallDescription;

    public ReactiveProperty<string> ProgressText { get; } = new(Strings.HtmlRendererPreparing);

    public ReactiveProperty<double> ProgressValue { get; } = new(0);

    public ReactiveProperty<double> ProgressMax { get; } = new(1);

    public ReactiveProperty<bool> IsIndeterminate { get; } = new(true);

    public ReactiveProperty<bool> IsCompleted { get; } = new(false);

    public ReactiveProperty<string> CloseButtonText { get; } = new(Strings.Cancel);

    public Task? Installation { get; private set; }

    public void Start() => Installation = Task.Run(InstallAsync);

    public void Cancel()
    {
        // The dialog cancels when it closes, which can be after the installation ended and the model went.
        if (!_disposed && !_cancellation.IsCancellationRequested)
        {
            _logger.LogInformation("Canceling the installation of CEF");
            _cancellation.Cancel();
        }
    }

    private async Task InstallAsync()
    {
        try
        {
            await _install(new Progress(this), _cancellation.Token);
            ProgressText.Value = Strings.HtmlRendererInstalled;
            IsIndeterminate.Value = false;
            ProgressValue.Value = ProgressMax.Value;
            HtmlRendererInstallPolicy.RaiseInstalled();
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("The installation of CEF was canceled");
            ProgressText.Value = MessageStrings.Canceled;
            IsIndeterminate.Value = false;
            _notInstalled?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CEF could not be installed");
            ProgressText.Value = string.Format(Strings.HtmlRendererInstallFailed, ex.Message);
            IsIndeterminate.Value = false;
            _notInstalled?.Invoke();
        }
        finally
        {
            IsCompleted.Value = true;
            CloseButtonText.Value = Strings.Close;
        }
    }

    private void Report(CefInstallProgress progress)
    {
        switch (progress.Stage)
        {
            case CefInstallStage.Downloading when progress.BytesTotal > 0:
                IsIndeterminate.Value = false;
                ProgressMax.Value = progress.BytesTotal;
                ProgressValue.Value = progress.BytesDone;
                ProgressText.Value = string.Format(
                    Strings.HtmlRendererDownloading, $"{progress.BytesDone / 1048576.0:0.#}", $"{progress.BytesTotal / 1048576.0:0.#}");
                break;
            case CefInstallStage.Verifying:
                IsIndeterminate.Value = true;
                ProgressText.Value = Strings.HtmlRendererVerifying;
                break;
            case CefInstallStage.Extracting:
            case CefInstallStage.Finishing:
                IsIndeterminate.Value = true;
                ProgressText.Value = Strings.HtmlRendererExtracting;
                break;
            default:
                IsIndeterminate.Value = true;
                ProgressText.Value = Strings.HtmlRendererPreparing;
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellation.Dispose();
        ProgressText.Dispose();
        ProgressValue.Dispose();
        ProgressMax.Dispose();
        IsIndeterminate.Dispose();
        IsCompleted.Dispose();
        CloseButtonText.Dispose();
    }

    private sealed class Progress(HtmlRendererInstallDialogViewModel owner) : IProgress<CefInstallProgress>
    {
        public void Report(CefInstallProgress value) => owner.Report(value);
    }
}

using System.Diagnostics;
using System.Globalization;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>
/// Downloads CEF the first time a page needs it, as the headless host does: nobody is there to ask, and a render that
/// cannot draw its pages is of no use. Progress goes to the log, and a failure comes back as the reason.
/// </summary>
public sealed class AutomaticCefInstallPolicy : ICefInstallPolicy
{
    private static readonly ILogger s_logger = Log.CreateLogger<AutomaticCefInstallPolicy>();

    private readonly Func<CefInstaller> _installerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _lastFailure;
    private long _lastFailureTicks;
    private string? _summary;

    public AutomaticCefInstallPolicy()
        : this(static () => new CefInstaller())
    {
    }

    internal AutomaticCefInstallPolicy(Func<CefInstaller> installerFactory) => _installerFactory = installerFactory;

    /// <summary>Says, once, that this policy downloaded CEF while a page waited for it, with the size and the time it took.</summary>
    public string? TakeInstallSummary() => Interlocked.Exchange(ref _summary, null);

    /// <summary>How long after a download failed the next page does not try it again, since every frame asks.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    public bool TryEnsureInstalled(CancellationToken cancellationToken, out string? failure)
    {
        failure = null;
        if (Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable) is { Length: > 0 })
        {
            failure = $"{CefInstallation.OverrideVariable} is set, but the folder it names is not a complete CEF.";
            return false;
        }

        if (!CefInstaller.IsSupported)
        {
            failure = "CEF, which draws HTML pages, is not offered for this operating system and processor.";
            return false;
        }

        // One download serves every page that asks while it runs.
        _gate.Wait(cancellationToken);
        try
        {
            CefInstaller installer = _installerFactory();
            if (installer.IsInstalled)
            {
                _lastFailure = null;
                return true;
            }

            if (_lastFailure is not null && Environment.TickCount64 - _lastFailureTicks < RetryDelay.TotalMilliseconds)
            {
                failure = _lastFailure;
                return false;
            }

            s_logger.LogInformation(
                "CEF is needed to draw an HTML page and is not installed; downloading {Megabytes:0.#} MB from {Url}",
                installer.DownloadSize / 1048576.0, installer.DownloadUrl);
            var progress = new LoggingProgress();
            var watch = Stopwatch.StartNew();
            Task.Run(() => installer.InstallAsync(progress, cancellationToken), cancellationToken).GetAwaiter().GetResult();
            s_logger.LogInformation("CEF is installed in {Directory}", installer.InstallDirectory);
            _lastFailure = null;
            _summary = string.Create(
                CultureInfo.InvariantCulture,
                $"CEF, which draws HTML pages, was not installed, so it was downloaded ({installer.DownloadSize / 1048576.0:0.#} MB) and installed in {watch.Elapsed.TotalSeconds:0} s; it is kept for later renders.");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "CEF could not be installed");
            failure = $"CEF, which draws HTML pages, could not be downloaded: {ex.Message}";
            _lastFailure = failure;
            _lastFailureTicks = Environment.TickCount64;
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class LoggingProgress : IProgress<CefInstallProgress>
    {
        private CefInstallStage? _stage;
        private int _lastTenth = -1;

        public void Report(CefInstallProgress value)
        {
            if (value.Stage == CefInstallStage.Downloading && value.Fraction is { } fraction)
            {
                int tenth = (int)(fraction * 10);
                if (tenth == _lastTenth)
                {
                    return;
                }

                _lastTenth = tenth;
                s_logger.LogInformation(
                    "Downloading CEF: {Percent}% ({Done:0.#} of {Total:0.#} MB)",
                    tenth * 10, value.BytesDone / 1048576.0, value.BytesTotal / 1048576.0);
                return;
            }

            if (_stage != value.Stage)
            {
                _stage = value.Stage;
                s_logger.LogInformation("Installing CEF: {Stage}", value.Stage);
            }
        }
    }
}

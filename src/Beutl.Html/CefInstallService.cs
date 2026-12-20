using System.Diagnostics;
using System.Globalization;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Html;

/// <summary>What the installation of CEF is doing.</summary>
public enum CefInstallState
{
    /// <summary>Nothing is being installed: CEF is there, or nothing has needed it, or the attempt was cancelled.</summary>
    Idle,

    /// <summary>CEF is being downloaded and unpacked.</summary>
    Installing,

    /// <summary>The last attempt failed; <see cref="CefInstallStatus.Failure"/> says why, and the next page that needs CEF tries again.</summary>
    Failed,
}

/// <summary>What the installation of CEF is doing, for a display of it.</summary>
/// <param name="State">What the installation is doing.</param>
/// <param name="Progress">Which step of it is under way and how far the download has got; meaningful while it is installing.</param>
/// <param name="Failure">Why the last attempt failed, as <see cref="Exception.Message"/> says it, while <paramref name="State"/> is failed.</param>
public sealed record CefInstallStatus(CefInstallState State, CefInstallProgress Progress = default, string? Failure = null)
{
    public static CefInstallStatus Idle { get; } = new(CefInstallState.Idle);
}

/// <summary>Whether CEF is installed, and if it is not, why a page cannot be drawn now.</summary>
/// <param name="Installed">Whether CEF is installed and the page can be opened again.</param>
/// <param name="Failure">Why not, in a sentence a person or an agent can act on, when it is not installed.</param>
/// <param name="Installing">
/// Whether CEF is being downloaded, so that it is not that CEF cannot be had but that it is not there yet: the page is drawn when the
/// download ends. False when it is installed, and when it cannot be, which <paramref name="Failure"/> then says.
/// </param>
public readonly record struct CefInstallResult(bool Installed, string? Failure, bool Installing = false);

/// <summary>
/// The one download of CEF that a process makes. A page that needs CEF and finds it missing asks here, and one download serves every
/// page that asks while it runs; nobody is asked whether to download it. Callers either start it and go on
/// (<see cref="Start"/>), as the editor's preview does, or wait for it (<see cref="EnsureAsync"/>), as the renders that write their
/// output do.
/// </summary>
/// <remarks>
/// <para>
/// The download runs by itself, whoever asked: a caller that stops waiting does not stop it, so the next page finds it done. After a
/// failure, the next call that finds CEF missing tries again once <see cref="RetryDelay"/> has passed, since every frame of a page asks.
/// </para>
/// <para>
/// <see cref="StatusChanged"/> and <see cref="Installed"/> are raised on the thread that ran the installation, which is a thread of the
/// pool; what shows them moves them to its own.
/// </para>
/// </remarks>
public sealed class CefInstallService : IDisposable
{
    /// <summary>What a page is told while CEF is being downloaded; it is the reason the page is not drawn yet, and it does not change with the progress.</summary>
    internal const string DownloadingMessage =
        "CEF, which draws HTML pages, is being downloaded; the page is drawn when it is installed.";

    private static readonly ILogger s_logger = Log.CreateLogger<CefInstallService>();

    private readonly Func<CefInstaller> _installerFactory;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task<CefInstallResult>? _running;
    private string? _lastFailure;
    private long _lastFailureTicks;
    private string? _summary;
    private int _waiters;
    private CefInstallStatus _status = CefInstallStatus.Idle;

    public CefInstallService()
        : this(static () => new CefInstaller())
    {
    }

    internal CefInstallService(Func<CefInstaller> installerFactory) => _installerFactory = installerFactory;

    /// <summary>Raised when the installation starts, makes progress, ends or fails.</summary>
    public event Action<CefInstallStatus>? StatusChanged;

    /// <summary>Raised after a download of this service ended with CEF installed, so that what could not be drawn for want of it is drawn.</summary>
    public event Action? Installed;

    /// <summary>What the installation is doing now.</summary>
    public CefInstallStatus Status => Volatile.Read(ref _status);

    /// <summary>How long after a download failed the next page does not try it again, since every frame asks.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Starts the download if CEF is missing and none is running, unless one failed a moment ago, and answers at once: the page that
    /// asked is not drawn until CEF is installed, and what it draws then is the frame after that.
    /// </summary>
    public CefInstallResult Start() => Begin(waiting: false).Answer!.Value;

    /// <summary>
    /// Starts the download if CEF is missing and none is running, unless one failed a moment ago, and completes when it ends. A failed
    /// download is the result, and not an exception.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait; the download goes on.</param>
    public async Task<CefInstallResult> EnsureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Attempt attempt = Begin(waiting: true);
        if (attempt.Pending is not { } pending)
        {
            return attempt.Answer!.Value;
        }

        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _waiters--;
            }
        }
    }

    /// <summary>
    /// Says, once, that CEF was downloaded while something waited for it, with the size and the time it took, so that what a render
    /// reports explains why it took so long. A download that nothing waited for, such as the preview's, is not said.
    /// </summary>
    public string? TakeSummary() => Interlocked.Exchange(ref _summary, null);

    /// <summary>
    /// Cancels a download that is under way. It removes what it had unpacked when it is cancelled, so the caller, which is on its way out,
    /// is held up for a moment to let it.
    /// </summary>
    public void Dispose()
    {
        _shutdown.Cancel();
        Task<CefInstallResult>? running;
        lock (_lock)
        {
            running = _running;
        }

        running?.Wait(TimeSpan.FromSeconds(3));
    }

    private readonly record struct Attempt(CefInstallResult? Answer, Task<CefInstallResult>? Pending);

    private static string FailureMessage(string reason) => $"CEF, which draws HTML pages, could not be downloaded: {reason}";

    // The reasons CEF cannot be installed at all: the person chose another folder, or there is no build for this machine.
    private static string? FindUnavailable()
    {
        if (Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable) is { Length: > 0 })
        {
            return $"{CefInstallation.OverrideVariable} is set, but the folder it names is not a complete CEF.";
        }

        return CefInstaller.IsSupported
            ? null
            : "CEF, which draws HTML pages, is not offered for this operating system and processor.";
    }

    private Attempt Begin(bool waiting)
    {
        if (FindUnavailable() is { } unavailable)
        {
            return new Attempt(new CefInstallResult(false, unavailable), null);
        }

        // One download serves every page that asks while it runs.
        lock (_lock)
        {
            if (_running is { } running)
            {
                return Join(running, waiting);
            }
        }

        CefInstaller installer = _installerFactory();
        if (installer.IsInstalled)
        {
            bool failed;
            lock (_lock)
            {
                _lastFailure = null;
                failed = _status.State == CefInstallState.Failed;
            }

            if (failed)
            {
                // Another process installed it, so the failure of the earlier attempt is not the state of things any more.
                Publish(CefInstallStatus.Idle);
            }

            return new Attempt(new CefInstallResult(true, null), null);
        }

        lock (_lock)
        {
            if (_running is { } running)
            {
                return Join(running, waiting);
            }

            if (_lastFailure is not null && Environment.TickCount64 - _lastFailureTicks < RetryDelay.TotalMilliseconds)
            {
                return new Attempt(new CefInstallResult(false, FailureMessage(_lastFailure)), null);
            }

            // Started under the lock, so a task that ends at once clears _running only after it was set.
            Task<CefInstallResult> started = Task.Run(() => RunAsync(installer));
            _running = started;
            return Join(started, waiting);
        }
    }

    // Under _lock.
    private Attempt Join(Task<CefInstallResult> running, bool waiting)
    {
        if (!waiting)
        {
            return new Attempt(new CefInstallResult(false, DownloadingMessage, Installing: true), null);
        }

        _waiters++;
        return new Attempt(null, running);
    }

    private async Task<CefInstallResult> RunAsync(CefInstaller installer)
    {
        s_logger.LogInformation(
            "CEF is needed to draw an HTML page and is not installed; downloading {Megabytes:0.#} MB from {Url}",
            installer.DownloadSize / 1048576.0, installer.DownloadUrl);
        Publish(new CefInstallStatus(CefInstallState.Installing, new CefInstallProgress(CefInstallStage.Preparing, 0, installer.DownloadSize)));
        var watch = Stopwatch.StartNew();
        CefInstallResult result;
        try
        {
            await installer.InstallAsync(new StatusProgress(this), _shutdown.Token).ConfigureAwait(false);
            s_logger.LogInformation("CEF is installed in {Directory}", installer.InstallDirectory);
            lock (_lock)
            {
                _lastFailure = null;
                _running = null;
                if (_waiters > 0)
                {
                    _summary = string.Create(
                        CultureInfo.InvariantCulture,
                        $"CEF, which draws HTML pages, was not installed, so it was downloaded ({installer.DownloadSize / 1048576.0:0.#} MB) and installed in {watch.Elapsed.TotalSeconds:0} s; it is kept for later renders.");
                }
            }

            result = new CefInstallResult(true, null);
            Publish(CefInstallStatus.Idle);
        }
        catch (OperationCanceledException)
        {
            // The application is closing; nothing is left behind, and nothing is said of it.
            lock (_lock)
            {
                _running = null;
            }

            Publish(CefInstallStatus.Idle);
            return new CefInstallResult(false, "The download of CEF was cancelled because the application is closing.");
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "CEF could not be installed");
            lock (_lock)
            {
                _lastFailure = ex.Message;
                _lastFailureTicks = Environment.TickCount64;
                _running = null;
            }

            Publish(new CefInstallStatus(CefInstallState.Failed, default, ex.Message));
            return new CefInstallResult(false, FailureMessage(ex.Message));
        }

        try
        {
            Installed?.Invoke();
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that was told that CEF is installed failed");
        }

        return result;
    }

    private void Publish(CefInstallStatus status)
    {
        Volatile.Write(ref _status, status);
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that shows the installation of CEF failed");
        }
    }

    // Tells the log how far the download is, in tenths, and the status on every step.
    private sealed class StatusProgress(CefInstallService owner) : IProgress<CefInstallProgress>
    {
        private CefInstallStage? _stage;
        private int _lastTenth = -1;

        public void Report(CefInstallProgress value)
        {
            owner.Publish(new CefInstallStatus(CefInstallState.Installing, value));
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

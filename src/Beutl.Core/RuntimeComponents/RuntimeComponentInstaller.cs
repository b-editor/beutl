using System.Diagnostics;
using System.Globalization;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>
/// The one installer of a <see cref="RuntimeComponent"/> in a process. Everything that needs the software asks here, and one
/// installation serves all who ask while it runs.
/// </summary>
/// <remarks>
/// <para>
/// Who needs the software either goes on without it for now (<see cref="Start"/>), as the preview does, or waits
/// (<see cref="EnsureInstalledAsync"/>), as a render that writes its output does. An installation goes on when a caller stops waiting for
/// it, so the next one finds it done. After a failure, both try again only after <see cref="RetryDelay"/>, as a preview asks with every
/// frame, and not at all once the user has stopped the installation or uninstalled the software. <see cref="InstallAsync"/> is for what
/// the user asks for, which is tried at once.
/// </para>
/// <para>The events are raised on threads of the pool; what shows them moves them to its own.</para>
/// </remarks>
public sealed class RuntimeComponentInstaller
{
    private static readonly ILogger s_logger = Log.CreateLogger<RuntimeComponentInstaller>();

    private readonly RuntimeComponentManager _manager;
    private readonly Lock _lock = new();

    // What is under way, an installation or the removal, and what stops it.
    private Task<RuntimeComponentResult>? _running;
    private CancellationTokenSource? _cancellation;
    private (RuntimeComponentFailure Failure, bool IsReinstall, long Ticks)? _lastFailure;
    private bool _isDeclined;
    private int _waiters;
    private string? _summary;
    private RuntimeComponentStatus _status = RuntimeComponentStatus.Idle;

    internal RuntimeComponentInstaller(RuntimeComponentManager manager, RuntimeComponent component, object? owner)
    {
        _manager = manager;
        Component = component;
        Owner = owner;
    }

    public RuntimeComponent Component { get; }

    /// <summary>The extension that needs the software, or null when Beutl itself does.</summary>
    public object? Owner { get; }

    /// <summary>What the installer is doing now.</summary>
    public RuntimeComponentStatus Status => Volatile.Read(ref _status);

    /// <summary>Raised when an installation or a removal starts, makes progress, ends or fails.</summary>
    public event Action<RuntimeComponentStatus>? StatusChanged;

    /// <summary>
    /// Raised when the software is there after someone was told that it was not, so that what could not be done for want of it is done.
    /// </summary>
    public event Action? Installed;

    /// <summary>How long after a failure it is not tried again without the user, since a preview asks with every frame.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    private enum Request
    {
        Needed,
        User,
        Reinstall,
    }

    // Either what to answer at once, or what to wait for.
    private readonly record struct Attempt(RuntimeComponentResult Answer, Task<RuntimeComponentResult>? Pending);

    /// <summary>
    /// Has the software installed because something needs it, unless it is there, and answers at once. <see cref="Installed"/> says when it
    /// is there.
    /// </summary>
    public RuntimeComponentResult Start() => Begin(Request.Needed, isWaiting: false).Answer;

    /// <summary>
    /// Has the software installed because something needs it, unless it is there, and completes when that has ended. A failure is the
    /// result, and not an exception.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait; the installation goes on.</param>
    public Task<RuntimeComponentResult> EnsureInstalledAsync(CancellationToken cancellationToken) =>
        WaitAsync(Request.Needed, cancellationToken);

    /// <summary>
    /// Installs the software because the user asks for it, also after a failure and after they have uninstalled it, and completes when
    /// that has ended. A failure is the result, and not an exception.
    /// </summary>
    /// <param name="reinstall">Whether to install it again when it is there, which is also how it is updated.</param>
    /// <param name="cancellationToken">Stops the wait; the installation goes on until <see cref="Cancel"/> stops it.</param>
    public Task<RuntimeComponentResult> InstallAsync(bool reinstall, CancellationToken cancellationToken) =>
        WaitAsync(reinstall ? Request.Reinstall : Request.User, cancellationToken);

    // Tries again what failed last, for the user. After an update that failed that is the update, as the version before is still there.
    internal Task<RuntimeComponentResult> RetryAsync()
    {
        bool isReinstall;
        lock (_lock)
            isReinstall = _lastFailure is { IsReinstall: true };
        return InstallAsync(isReinstall, CancellationToken.None);
    }

    /// <summary>
    /// Stops the installation that is under way, for the user. What it had written is removed, and nothing starts it again without them.
    /// </summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_running is null)
                return;
            _isDeclined = true;
            _cancellation?.Cancel();
        }
    }

    /// <summary>
    /// Removes the software for the user. It is not installed again until they ask for it, or, where it is installed only when it is
    /// needed, until Beutl starts again and something needs it.
    /// </summary>
    /// <exception cref="RuntimeComponentException">It could not be removed, such as when its files are in use.</exception>
    /// <exception cref="InvalidOperationException">It is being installed.</exception>
    public async Task UninstallAsync(CancellationToken cancellationToken)
    {
        var finished = new TaskCompletionSource<RuntimeComponentResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        lock (_lock)
        {
            if (_running is not null)
                throw new InvalidOperationException($"{Component.DisplayName} is being installed.");
            // Who needs it while it is removed waits for the end of that, and is then told that the user does not want it.
            _running = finished.Task;
            _isDeclined = true;
        }

        try
        {
            Publish(new RuntimeComponentStatus(RuntimeComponentState.Uninstalling) { IsUserRequested = true });
            await Task.Run(() => Component.UninstallAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            if (Component.AutoInstall == RuntimeComponentAutoInstall.AtStartup)
                _manager.Records.SetRemoved(Component.Id, true);
            s_logger.LogInformation("{Component} was uninstalled", Component.Id);
        }
        catch (Exception ex)
        {
            lock (_lock)
                _isDeclined = false;
            s_logger.LogWarning(ex, "{Component} could not be uninstalled", Component.Id);
            throw;
        }
        finally
        {
            lock (_lock)
            {
                _running = null;
                _lastFailure = null;
            }

            finished.SetResult(new RuntimeComponentResult(false, Failure: Declined()));
            Publish(RuntimeComponentStatus.Idle);
        }
    }

    /// <summary>
    /// Says, once, that the software was downloaded while something waited for it, with the size and the time it took, so that what is
    /// reported of a render explains why it took so long. A download that nothing waited for is not said.
    /// </summary>
    public string? TakeSummary() => Interlocked.Exchange(ref _summary, null);

    // Stops what is under way and gives it a moment to remove what it had written. The caller is on its way out.
    internal void Stop()
    {
        Task? running;
        lock (_lock)
        {
            _cancellation?.Cancel();
            running = _running;
        }

        running?.Wait(TimeSpan.FromSeconds(3));
    }

    private async Task<RuntimeComponentResult> WaitAsync(Request request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Attempt attempt = Begin(request, isWaiting: true);
        if (attempt.Pending is not { } pending)
            return attempt.Answer;
        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
                _waiters--;
        }
    }

    private Attempt Begin(Request request, bool isWaiting)
    {
        if (Component.FindObstacle() is { } obstacle)
            return new Attempt(new RuntimeComponentResult(false, Failure: obstacle), null);

        lock (_lock)
        {
            if (_running is { } running)
                return Join(running, isWaiting);
        }

        Task<RuntimeComponentInfo?>? found = request == Request.Reinstall ? null : FindInstalledAsync();
        if (found is { IsCompletedSuccessfully: true, Result: not null })
        {
            // Another program can have installed it since this one failed to.
            ForgetFailure();
            return new Attempt(new RuntimeComponentResult(true), null);
        }

        lock (_lock)
        {
            if (_running is { } running)
                return Join(running, isWaiting);

            if (request != Request.Needed)
            {
                _isDeclined = false;
                // Also when it fails now: the user wants it, so the next start tries again.
                _manager.Records.SetRemoved(Component.Id, false);
            }
            else if (_isDeclined)
            {
                return new Attempt(new RuntimeComponentResult(false, Failure: Declined()), null);
            }
            // After an update that failed, the version before is still there to be found.
            else if (
                _lastFailure is { IsReinstall: false } last
                && Environment.TickCount64 - last.Ticks < RetryDelay.TotalMilliseconds
            )
            {
                return new Attempt(new RuntimeComponentResult(false, Failure: last.Failure), null);
            }
            // Where it takes a while to find out whether it is there, that comes first.
            else if (found is { IsCompleted: true } && IsLeftToUser())
            {
                return new Attempt(new RuntimeComponentResult(false, Failure: Declined()), null);
            }

            // Started under the lock, so one that ends at once clears _running only after it was set.
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_manager.Shutdown);
            Task<RuntimeComponentResult> started = Task.Run(() => RunAsync(request, found, cancellation));
            _cancellation = cancellation;
            _running = started;
            return Join(started, isWaiting);
        }
    }

    // Under _lock.
    private Attempt Join(Task<RuntimeComponentResult> running, bool isWaiting)
    {
        if (!isWaiting)
            return new Attempt(new RuntimeComponentResult(false, IsInstalling: true), null);
        _waiters++;
        return new Attempt(default, running);
    }

    // What is installed, or null when that cannot be found out either.
    internal async Task<RuntimeComponentInfo?> FindInstalledAsync()
    {
        try
        {
            return await Component.FindInstalledAsync(_manager.Shutdown).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // What cannot be looked at is not used either, so it is installed.
            s_logger.LogWarning(ex, "Could not find out whether {Component} is installed", Component.Id);
            return null;
        }
    }

    private async Task<RuntimeComponentResult> RunAsync(
        Request request,
        Task<RuntimeComponentInfo?>? found,
        CancellationTokenSource cancellation
    )
    {
        CancellationToken token = cancellation.Token;
        bool isUserRequested = request != Request.Needed;
        RuntimeComponentResult result;
        string? summary = null;
        string? host = null;
        try
        {
            if (found is not null && await found.ConfigureAwait(false) is not null)
            {
                result = new RuntimeComponentResult(true);
            }
            else if (request == Request.Needed && IsLeftToUser())
            {
                result = new RuntimeComponentResult(false, Failure: Declined());
            }
            else
            {
                Report(new RuntimeComponentProgress(RuntimeComponentInstallStage.Preparing));
                s_logger.LogInformation("Installing {Component}", Component.Id);
                var watch = Stopwatch.StartNew();
                long downloaded;
                // Its folders are gone before the end is said.
                using (
                    RuntimeComponentInstallContext context = _manager.CreateContext(
                        Report,
                        isReinstall: request == Request.Reinstall
                    )
                )
                {
                    try
                    {
                        await Component.InstallAsync(context, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        host = context.LastHost;
                        downloaded = context.DownloadedBytes;
                    }
                }

                s_logger.LogInformation(
                    "Installed {Component} in {Seconds:0} s",
                    Component.Id,
                    watch.Elapsed.TotalSeconds
                );
                summary =
                    downloaded == 0
                        ? null
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"{Component.DisplayName} was not installed, so it was downloaded ({downloaded / 1048576.0:0.#} MB) and installed in {watch.Elapsed.TotalSeconds:0} s; it is kept for later."
                        );
                result = new RuntimeComponentResult(true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            s_logger.LogInformation("The installation of {Component} was canceled", Component.Id);
            result = new RuntimeComponentResult(false, Failure: Declined());
        }
        catch (Exception ex)
        {
            var failure = RuntimeComponentFailure.From(ex, host);
            // A connection that is missing is nothing that Beutl could do better.
            s_logger.Log(
                failure.Kind is RuntimeComponentFailureKind.Other or RuntimeComponentFailureKind.Damaged
                    ? LogLevel.Error
                    : LogLevel.Warning,
                ex,
                "{Component} could not be installed",
                Component.Id
            );
            result = new RuntimeComponentResult(false, Failure: failure);
        }

        bool isFailed =
            result.Failure is { Kind: not RuntimeComponentFailureKind.Declined } && !token.IsCancellationRequested;
        lock (_lock)
        {
            _running = null;
            _cancellation = null;
            // Who stops an update wants to go on with the version before.
            if (request == Request.Reinstall)
                _isDeclined = false;
            _lastFailure = isFailed ? (result.Failure!, request == Request.Reinstall, Environment.TickCount64) : null;
            if (_waiters > 0 && summary is not null)
                _summary = summary;
        }

        cancellation.Dispose();
        Publish(
            isFailed
                ? new RuntimeComponentStatus(RuntimeComponentState.Failed, Failure: result.Failure)
                {
                    IsUserRequested = isUserRequested,
                }
                : RuntimeComponentStatus.Idle
        );
        if (result.IsInstalled)
            RaiseInstalled();
        return result;

        void Report(RuntimeComponentProgress progress) =>
            Publish(
                new RuntimeComponentStatus(RuntimeComponentState.Installing, progress)
                {
                    IsUserRequested = isUserRequested,
                }
            );
    }

    // Whether it is not installed because something needs it: only the user installs it, or they uninstalled what would come by itself.
    private bool IsLeftToUser() =>
        Component.AutoInstall switch
        {
            RuntimeComponentAutoInstall.Never => true,
            RuntimeComponentAutoInstall.AtStartup => _manager.Records.IsRemoved(Component.Id),
            _ => false,
        };

    private RuntimeComponentFailure Declined() =>
        new(
            RuntimeComponentFailureKind.Declined,
            Component.AutoInstall == RuntimeComponentAutoInstall.Never
                ? $"{Component.DisplayName} is not installed. It is only installed when the user asks for it."
                : $"{Component.DisplayName} is not installed, because its installation was canceled or it was uninstalled. It can be installed in Beutl's settings."
        );

    private void ForgetFailure()
    {
        lock (_lock)
        {
            _lastFailure = null;
            if (Status.State != RuntimeComponentState.Failed)
                return;
        }

        Publish(RuntimeComponentStatus.Idle);
    }

    private void Publish(RuntimeComponentStatus status)
    {
        Volatile.Write(ref _status, status);
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that shows the installation of {Component} failed", Component.Id);
        }

        _manager.OnStatusChanged(this);
    }

    private void RaiseInstalled()
    {
        try
        {
            Installed?.Invoke();
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that was told that {Component} is installed failed", Component.Id);
        }

        _manager.OnInstalled(this);
    }
}

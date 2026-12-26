using Beutl.Extensions.FFmpeg.Properties;
using Beutl.RuntimeComponents;
using Beutl.Services;

namespace Beutl.Extensions.FFmpeg;

// Tells the user that something needed FFmpeg and it is missing, with a button that installs it. Where it is installed without the user,
// it is asked for instead.
internal sealed class FFmpegInstallNotifier : IDisposable
{
    private const long ThrottleMs = 10_000;
    private readonly RuntimeComponentManager _components;
    private readonly RuntimeComponentInstaller _installer;
    private readonly INotificationService _notifications;
    private long _lastNotifiedTicks;

    public FFmpegInstallNotifier(
        RuntimeComponentManager components,
        RuntimeComponentInstaller installer,
        INotificationService notifications
    )
    {
        _components = components;
        _installer = installer;
        _notifications = notifications;
        FFmpegLibraryState.LibrariesMissing += OnLibrariesMissing;
    }

    public void Dispose() => FFmpegLibraryState.LibrariesMissing -= OnLibrariesMissing;

    public void NotifyMissing()
    {
        // One that the user canceled does not come by itself any more. Why another one failed was told when it did.
        if (
            _components.InstallsAtStartup(_installer.Component)
            && _installer.Start().Failure is not { Kind: RuntimeComponentFailureKind.Declined }
        )
            return;

        if (!TryAcquireNotifySlot(Environment.TickCount64))
            return;

        _notifications.ShowWarning(
            Strings.FFmpegMissing,
            Strings.FFmpegMissing_Description,
            actions: _installer.Component.FindObstacle() is null
                ? [new(Strings.Install, () => _ = _installer.InstallAsync(reinstall: false, CancellationToken.None))]
                : null
        );
    }

    // CAS guard: only the thread whose CompareExchange swaps `last` -> `now`
    // wins the right to fire the notification. Concurrent losers bail so a
    // single failure observed on multiple background threads (extension load
    // / encoder setup / worker process startup) yields one toast, not many.
    internal bool TryAcquireNotifySlot(long now)
    {
        long last = Interlocked.Read(ref _lastNotifiedTicks);
        if (last != 0 && now - last < ThrottleMs)
            return false;
        return Interlocked.CompareExchange(ref _lastNotifiedTicks, now, last) == last;
    }

    private void OnLibrariesMissing(object? sender, EventArgs e) => NotifyMissing();
}

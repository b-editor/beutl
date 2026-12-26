using System.Runtime.CompilerServices;
using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;

namespace Beutl.Services;

/// <summary>
/// Tells the user of the installations that they may not be watching: that one failed, and why, and that what is installed when Beutl
/// starts is there. The title bar's status shows how far one has got.
/// </summary>
/// <remarks>
/// What needs the software tries again after a delay, so a user who is offline would be told every time. They are told the same reason
/// once, until an installation works or they try again themselves.
/// </remarks>
internal sealed class RuntimeComponentNotifier : IDisposable
{
    private readonly RuntimeComponentManager _components;
    private readonly INotificationService _notifications;

    // Without holding the installers, as that of an extension would keep the extension from being unloaded.
    private readonly ConditionalWeakTable<RuntimeComponentInstaller, History> _histories = [];
    private int _watchers;

    public RuntimeComponentNotifier(RuntimeComponentManager components, INotificationService notifications)
    {
        _components = components;
        _notifications = notifications;
        components.StatusChanged += OnStatusChanged;
        components.Installed += OnInstalled;
    }

    public void Dispose()
    {
        _components.StatusChanged -= OnStatusChanged;
        _components.Installed -= OnInstalled;
    }

    /// <summary>Tells the user of nothing until the result is disposed, as the settings show the components.</summary>
    public IDisposable Pause()
    {
        Interlocked.Increment(ref _watchers);
        return Disposable.Create(() => Interlocked.Decrement(ref _watchers));
    }

    private void OnStatusChanged(RuntimeComponentInstaller installer)
    {
        RuntimeComponentStatus status = installer.Status;
        History history = _histories.GetOrCreateValue(installer);
        if (status.State == RuntimeComponentState.Installing)
        {
            history.HasBegun = true;
            return;
        }

        if (status.State == RuntimeComponentState.Idle)
        {
            // Installed, or given up by the user, so a failure after this one is news.
            history.ToldFailure = null;
            return;
        }

        if (
            status is not { State: RuntimeComponentState.Failed, Failure: { } failure }
            || !installer.Component.NotifiesFailure
            || Volatile.Read(ref _watchers) > 0
        )
            return;

        bool isKnown = history.ToldFailure == failure.Message;
        history.ToldFailure = failure.Message;
        if (isKnown && !status.IsUserRequested)
            return;

        _notifications.ShowError(
            installer.Component.DisplayName,
            string.Format(
                CultureInfo.CurrentCulture,
                ComponentStrings.InstallFailed,
                RuntimeComponentText.DescribeFailure(failure)
            ),
            actions: [new NotificationAction(ComponentStrings.Retry, () => _ = installer.RetryAsync())]
        );
    }

    // The others were asked for by something that shows that they are there.
    private void OnInstalled(RuntimeComponentInstaller installer)
    {
        History history = _histories.GetOrCreateValue(installer);
        if (!history.HasBegun)
            return;
        history.HasBegun = false;
        if (
            installer.Component.AutoInstall == RuntimeComponentAutoInstall.AtStartup
            && Volatile.Read(ref _watchers) == 0
        )
            _notifications.ShowSuccess(installer.Component.DisplayName, ComponentStrings.InstallSucceeded);
    }

    private sealed class History
    {
        public volatile string? ToldFailure;

        // Whether an installation has begun. What is found after a while is there without one.
        public volatile bool HasBegun;
    }
}

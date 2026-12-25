using System.Runtime.CompilerServices;
using Beutl.Editor.Components.Helpers;
using Beutl.RuntimeComponents;

namespace Beutl.Services;

/// <summary>
/// Tells the user why an installation that they may not be watching failed. The title bar's status shows how far one has got.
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

    public RuntimeComponentNotifier(RuntimeComponentManager components, INotificationService notifications)
    {
        _components = components;
        _notifications = notifications;
        components.StatusChanged += OnStatusChanged;
    }

    public void Dispose()
    {
        _components.StatusChanged -= OnStatusChanged;
    }

    private void OnStatusChanged(RuntimeComponentInstaller installer)
    {
        RuntimeComponentStatus status = installer.Status;
        History history = _histories.GetOrCreateValue(installer);
        if (status.State == RuntimeComponentState.Idle)
        {
            // Installed, or given up by the user, so a failure after this one is news.
            history.ToldFailure = null;
            return;
        }

        if (status is not { State: RuntimeComponentState.Failed, Failure: { } failure } || !installer.Component.NotifiesFailure)
            return;

        bool isKnown = history.ToldFailure == failure.Message;
        history.ToldFailure = failure.Message;
        if (isKnown && !status.IsUserRequested)
            return;

        _notifications.ShowError(
            installer.Component.DisplayName,
            string.Format(CultureInfo.CurrentCulture, ComponentStrings.InstallFailed, RuntimeComponentText.DescribeFailure(failure)),
            actions:
            [
                new NotificationAction(ComponentStrings.Retry, () => _ = installer.RetryAsync()),
            ]);
    }

    private sealed class History
    {
        public volatile string? ToldFailure;
    }
}

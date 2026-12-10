using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// The "Control from a phone" row of the Account settings: the switch, the relay's state, the phones waiting for
// approval and the approved ones.
public sealed class RemoteControlSectionViewModel : IDisposable
{
    private readonly RemoteControlService? _service;
    private readonly CompositeDisposable _disposables = [];
    private bool _updating;

    internal RemoteControlSectionViewModel(RemoteControlService? service, IReadOnlyReactiveProperty<bool> signedIn)
    {
        _service = service;
        CanToggle = signedIn.ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        if (service is null) return;

        ThisComputerKey = string.Format(SettingsStrings.RemoteControl_ThisComputer,
            RemoteControlService.ShortFingerprint(service.Host.PublicKey));
        // Skip the value the property holds when subscribed: it is not the saved setting, and writing it would turn
        // control off whenever the page opens.
        AllowControl.Skip(1).Subscribe(value =>
        {
            if (!_updating) service.SetAllowControl(value);
        }).DisposeWith(_disposables);

        EventHandler refresh = (_, _) => Dispatcher.UIThread.Post(Refresh);
        EventHandler<RemoteApprovalRequest> requested = (_, _) => Dispatcher.UIThread.Post(Refresh);
        service.Store.Changed += refresh;
        service.Host.StatusChanged += refresh;
        service.Host.ApprovalRequested += requested;
        Disposable.Create(() =>
        {
            service.Store.Changed -= refresh;
            service.Host.StatusChanged -= refresh;
            service.Host.ApprovalRequested -= requested;
        }).DisposeWith(_disposables);
        signedIn.Subscribe(_ => Dispatcher.UIThread.Post(Refresh)).DisposeWith(_disposables);
        Refresh();
    }

    public bool IsAvailable => _service is not null;

    public ReactivePropertySlim<bool> AllowControl { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> CanToggle { get; }

    public ReactivePropertySlim<string> StatusText { get; } = new("");

    public string ThisComputerKey { get; } = "";

    public ObservableCollection<RemotePendingDeviceViewModel> Pending { get; } = [];

    public ObservableCollection<RemoteApprovedDeviceViewModel> Devices { get; } = [];

    public ReactivePropertySlim<bool> HasPending { get; } = new();

    public ReactivePropertySlim<bool> HasNoDevices { get; } = new(true);

    internal void Refresh()
    {
        if (_service is not { } service) return;
        _updating = true;
        try { AllowControl.Value = service.Store.AllowControl; }
        finally { _updating = false; }

        StatusText.Value = !service.IsSignedIn ? SettingsStrings.RemoteControl_SignInRequired
            : !service.Store.AllowControl ? SettingsStrings.RemoteControl_Status_Off
            : service.Host.Status switch
            {
                RemoteRelayStatus.Online => SettingsStrings.RemoteControl_Status_Online,
                RemoteRelayStatus.Retrying => SettingsStrings.RemoteControl_Status_Retrying,
                _ => SettingsStrings.RemoteControl_Status_Connecting,
            };

        Pending.Clear();
        foreach (var request in service.Host.PendingApprovals)
            Pending.Add(new RemotePendingDeviceViewModel(this, service, request));
        HasPending.Value = Pending.Count > 0;

        Devices.Clear();
        foreach (var device in service.Store.Devices.OrderBy(device => device.ApprovedAt))
        {
            if (RemotePublicKey.TryParse(device.Key, out var key))
                Devices.Add(new RemoteApprovedDeviceViewModel(service, key, device));
        }
        HasNoDevices.Value = Devices.Count == 0;
    }

    public void Dispose() => _disposables.Dispose();
}

public sealed class RemotePendingDeviceViewModel
{
    private readonly RemoteControlSectionViewModel _owner;
    private readonly RemoteControlService _service;
    private readonly RemotePublicKey _key;

    internal RemotePendingDeviceViewModel(RemoteControlSectionViewModel owner, RemoteControlService service,
        RemoteApprovalRequest request)
    {
        _owner = owner;
        _service = service;
        _key = request.Key;
        Name = string.IsNullOrWhiteSpace(request.Name) ? SettingsStrings.RemoteControl_UnknownDevice : request.Name;
        Details = Describe(request.Platform, request.Key);
    }

    public string Name { get; }

    public string Details { get; }

    public void Approve() => _service.Approve(_key);

    public void Deny()
    {
        _service.Deny(_key);
        // Denying changes nothing that is saved, so nothing else refreshes the list.
        _owner.Refresh();
    }

    internal static string Describe(string platform, RemotePublicKey key)
    {
        string fingerprint = string.Format(SettingsStrings.RemoteControl_DeviceKey, RemoteControlService.ShortFingerprint(key));
        return string.IsNullOrWhiteSpace(platform) ? fingerprint : $"{platform} · {fingerprint}";
    }
}

public sealed class RemoteApprovedDeviceViewModel
{
    private readonly RemoteControlService _service;
    private readonly RemotePublicKey _key;

    internal RemoteApprovedDeviceViewModel(RemoteControlService service, RemotePublicKey key, RemoteTrustedDevice device)
    {
        _service = service;
        _key = key;
        Name = string.IsNullOrWhiteSpace(device.Name) ? SettingsStrings.RemoteControl_UnknownDevice : device.Name;
        Details = RemotePendingDeviceViewModel.Describe(device.Platform, key);
    }

    public string Name { get; }

    public string Details { get; }

    public Task Remove() => _service.RevokeAsync(_key);
}

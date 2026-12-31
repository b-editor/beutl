using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// The "Other computers" row of the Account settings: what this computer is called, and the other computers of the
// account with what can be done with each.
internal sealed class OtherComputersSectionViewModel : IDisposable
{
    private readonly RemoteControlService? _service;
    private readonly CompositeDisposable _disposables = [];
    // What the box of this computer's name was filled with, so that a name that is typed is not replaced by a refresh.
    private string _shownOwnName = "";
    private int _isRefreshPosted;
    private bool _isOpen;
    private bool _disposed;

    public OtherComputersSectionViewModel(RemoteControlService? service, IObservable<bool> signedIn)
    {
        _service = service;
        if (service is null) return;

        EventHandler refresh = (_, _) => PostRefresh();
        service.Computers.Changed += refresh;
        service.Host.StatusChanged += refresh;
        service.Host.PeersChanged += OnPeersChanged;
        Disposable.Create(() =>
        {
            service.Computers.Changed -= refresh;
            service.Host.StatusChanged -= refresh;
            service.Host.PeersChanged -= OnPeersChanged;
        }).DisposeWith(_disposables);
        signedIn.Subscribe(_ => PostRefresh()).DisposeWith(_disposables);
        Refresh();
    }

    public bool IsAvailable => _service is not null;

    // Why the state of the other computers is not known, or empty while it is.
    public ReactivePropertySlim<string> StatusText { get; } = new("");

    public ReactivePropertySlim<bool> IsStatusCaution { get; } = new();

    public ReactivePropertySlim<string> OwnName { get; } = new("");

    public ReactivePropertySlim<string?> OwnNameError { get; } = new();

    public ObservableCollection<OtherComputerViewModel> Computers { get; } = [];

    // Shown in place of the list: that there is none, that it is being loaded, or that it could not be.
    public ReactivePropertySlim<string?> Message { get; } = new();

    public ReactivePropertySlim<bool> CanRetry { get; } = new();

    // A computer waits for this one's user.
    public ReactivePropertySlim<bool> IsAsked { get; } = new();

    // Called while the page is shown. The account's list is only read then.
    public void Open()
    {
        _isOpen = true;
        _ = RetryAsync();
    }

    public void Close() => _isOpen = false;

    public Task RetryAsync() => _service?.Computers.RefreshAsync() ?? Task.CompletedTask;

    // Gives this computer the name in the box. An empty box goes back to the name before.
    public async Task CommitOwnNameAsync()
    {
        if (_service is not { } service) return;
        string name = (OwnName.Value ?? "").Trim();
        if (name.Length == 0 || name == _shownOwnName)
        {
            RevertOwnName();
            return;
        }
        // The next refresh brings the new name; the box keeps what was typed when it could not be saved.
        OwnNameError.Value = null;
        if (await service.Computers.RenameOwnAsync(name).ConfigureAwait(true)) Refresh();
        else OwnNameError.Value = SettingsStrings.OtherComputers_RenameFailed;
    }

    public void RevertOwnName()
    {
        OwnName.Value = _shownOwnName;
        OwnNameError.Value = null;
    }

    internal void Refresh()
    {
        if (_service is not { } service || _disposed) return;
        string ownName = service.Computers.OwnName;
        if (OwnName.Value == _shownOwnName || OwnName.Value == ownName) OwnName.Value = ownName;
        _shownOwnName = ownName;

        (StatusText.Value, IsStatusCaution.Value) = !service.IsSignedIn
            ? (SettingsStrings.RemoteControl_SignInRequired, false)
            : service.Host.Status switch
            {
                RemoteRelayStatus.Online => ("", false),
                RemoteRelayStatus.Retrying => (SettingsStrings.RemoteControl_Status_Retrying, true),
                RemoteRelayStatus.Replaced => (SettingsStrings.RemoteControl_Status_Replaced, true),
                _ => (SettingsStrings.RemoteControl_Status_Connecting, false),
            };

        // The rows stay the same objects, as one may hold a name that is being typed.
        IReadOnlyList<RemoteComputer> computers = service.IsSignedIn ? service.Computers.GetComputers() : [];
        for (int i = 0; i < computers.Count; i++)
        {
            RemoteComputer computer = computers[i];
            int index = i;
            while (index < Computers.Count && !Computers[index].Key.Equals(computer.Key)) index++;
            if (index == Computers.Count) Computers.Insert(i, new OtherComputerViewModel(service.Computers, computer));
            else
            {
                if (index != i) Computers.Move(index, i);
                Computers[i].Update(computer);
            }
        }
        while (Computers.Count > computers.Count) Computers.RemoveAt(Computers.Count - 1);

        CanRetry.Value = service.Computers.HasLoadFailed;
        Message.Value = !service.IsSignedIn ? null
            : service.Computers.HasLoadFailed ? SettingsStrings.OtherComputers_LoadFailed
            : Computers.Count > 0 ? null
            : service.Computers.IsLoading ? StatusStrings.Loading
            : SettingsStrings.OtherComputers_Empty;
        IsAsked.Value = computers.Any(computer => computer.State is RemoteComputerState.Asking or RemoteComputerState.Confirming);
    }

    // The account's list has the names of the computers, and when those that left were last there.
    private void OnPeersChanged(object? sender, EventArgs e)
    {
        if (_isOpen) _ = RetryAsync();
    }

    private void PostRefresh()
    {
        if (Interlocked.Exchange(ref _isRefreshPosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _isRefreshPosted, 0);
            Refresh();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _isOpen = false;
        _disposables.Dispose();
    }
}

// One of the other computers.
internal sealed class OtherComputerViewModel
{
    private readonly RemoteComputers _computers;
    private RemoteComputer _computer;

    public OtherComputerViewModel(RemoteComputers computers, RemoteComputer computer)
    {
        _computers = computers;
        _computer = computer;
        // "Key: {0}", with the key itself apart, as it stands out.
        string[] key = SettingsStrings.RemoteControl_DeviceKey.Split("{0}");
        CodeLabel = key[0];
        Update(computer);
    }

    public RemotePublicKey Key => _computer.Key;

    public string CodeLabel { get; }

    public ReactivePropertySlim<string> Name { get; } = new("");

    public ReactivePropertySlim<string> Details { get; } = new("");

    public ReactivePropertySlim<string?> Problem { get; } = new();

    // What both users compare.
    public ReactivePropertySlim<string?> Code { get; } = new();

    // Empty while the buttons say it.
    public ReactivePropertySlim<string> StateText { get; } = new("");

    public ReactivePropertySlim<bool> IsOnline { get; } = new();

    public ReactivePropertySlim<bool> IsWaiting { get; } = new();

    public ReactivePropertySlim<bool> IsDenied { get; } = new();

    public ReactivePropertySlim<bool> CanConnect { get; } = new();

    public ReactivePropertySlim<bool> CanConnectAgain { get; } = new();

    public ReactivePropertySlim<bool> CanCancel { get; } = new();

    public ReactivePropertySlim<bool> CanAnswer { get; } = new();

    public ReactivePropertySlim<bool> CanConfirm { get; } = new();

    public ReactivePropertySlim<bool> CanRename { get; } = new();

    public ReactivePropertySlim<bool> CanUnlink { get; } = new();

    public ReactivePropertySlim<bool> CanRemove { get; } = new();

    public ReactivePropertySlim<bool> HasMenu { get; } = new();

    public ReactivePropertySlim<bool> IsRenaming { get; } = new();

    public ReactivePropertySlim<string> EditingName { get; } = new("");

    public void Update(RemoteComputer computer)
    {
        if (computer.State != _computer.State || computer.IsLinked != _computer.IsLinked) Problem.Value = null;
        _computer = computer;
        Name.Value = computer.Name;
        Code.Value = computer.Code;
        RemoteComputerState state = computer.State;
        Details.Value = state switch
        {
            RemoteComputerState.Waiting => string.Format(SettingsStrings.OtherComputers_WaitingDetails, computer.Name),
            RemoteComputerState.Denied => SettingsStrings.OtherComputers_DeniedDetails,
            RemoteComputerState.Unreachable => SettingsStrings.OtherComputers_Unreachable,
            RemoteComputerState.Outdated => SettingsStrings.OtherComputers_Outdated,
            RemoteComputerState.Asking => SettingsStrings.OtherComputers_AskingDetails,
            RemoteComputerState.Confirming => SettingsStrings.OtherComputers_ConfirmMessage,
            RemoteComputerState.Allowed => SettingsStrings.OtherComputers_AllowedMessage,
            RemoteComputerState.Offline => Join(computer.Platform, computer.LastConnectedAt is { } at
                ? string.Format(SettingsStrings.OtherComputers_LastConnected, ExportFormat.Moment(at)) : ""),
            _ => Join(computer.Platform, computer.Version),
        };
        StateText.Value = state switch
        {
            RemoteComputerState.Offline => SettingsStrings.OtherComputers_Offline,
            RemoteComputerState.Waiting => SettingsStrings.OtherComputers_Waiting,
            RemoteComputerState.Denied => SettingsStrings.OtherComputers_Denied,
            RemoteComputerState.Asking or RemoteComputerState.Confirming => "",
            RemoteComputerState.Allowed => SettingsStrings.OtherComputers_AwaitingConfirmation,
            _ => SettingsStrings.OtherComputers_Online,
        };
        IsWaiting.Value = state is RemoteComputerState.Waiting or RemoteComputerState.Allowed;
        IsDenied.Value = state == RemoteComputerState.Denied;
        IsOnline.Value = state is RemoteComputerState.Online or RemoteComputerState.Unreachable or RemoteComputerState.Outdated;
        CanConnect.Value = state == RemoteComputerState.Online && !computer.IsLinked;
        CanConnectAgain.Value = state is RemoteComputerState.Denied or RemoteComputerState.Unreachable;
        CanCancel.Value = state == RemoteComputerState.Waiting;
        CanAnswer.Value = state == RemoteComputerState.Asking;
        CanConfirm.Value = state == RemoteComputerState.Confirming;
        // A computer that is online and not linked has one thing to do with it, which is the button.
        CanUnlink.Value = computer.IsLinked;
        CanRemove.Value = state == RemoteComputerState.Offline && !computer.IsLinked;
        HasMenu.Value = CanUnlink.Value || CanRemove.Value;
        CanRename.Value = HasMenu.Value && computer.IsPublished;
        if (!CanRename.Value) IsRenaming.Value = false;

        static string Join(params IEnumerable<string> parts)
            => string.Join(ExportFormat.Separator, parts.Where(part => part.Length > 0));
    }

    public void Connect() => _computers.Connect(_computer);

    public void Cancel() => _computers.Cancel(_computer);

    public void Allow() => _computers.Allow(_computer);

    public void Deny() => _computers.Deny(_computer);

    public Task UnlinkAsync() => _computers.UnlinkAsync(_computer);

    public async Task RemoveAsync()
    {
        Problem.Value = await _computers.RemoveFromListAsync(_computer).ConfigureAwait(true)
            ? null : SettingsStrings.OtherComputers_RemoveFailed;
    }

    public void BeginRename()
    {
        EditingName.Value = Name.Value;
        Problem.Value = null;
        IsRenaming.Value = true;
    }

    // An empty box, or the same name, changes nothing.
    public async Task CommitRenameAsync()
    {
        string name = (EditingName.Value ?? "").Trim();
        if (name.Length == 0 || name == Name.Value)
        {
            CancelRename();
            return;
        }
        if (await _computers.RenameAsync(_computer, name).ConfigureAwait(true))
        {
            Name.Value = name;
            Problem.Value = null;
            // What was typed in the meantime stays.
            if ((EditingName.Value ?? "").Trim() == name) CancelRename();
        }
        else Problem.Value = SettingsStrings.OtherComputers_RenameFailed;
    }

    public void CancelRename()
    {
        IsRenaming.Value = false;
        Problem.Value = null;
    }
}

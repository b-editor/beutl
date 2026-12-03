using System.Collections.ObjectModel;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Helpers;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

internal enum SettingsSyncSectionState
{
    // The home's sync files cannot be used, so there is no service.
    Unavailable,

    // No account is signed in. Sync may still be on for the account that signs in again.
    SignedOut,

    Off,

    On,

    // Sync stopped by itself and asks to be turned on again.
    Stopped,
}

internal enum SettingsSyncEnvironmentRowMode
{
    Normal,

    Renaming,

    ConfirmingRemoval,
}

// The "Settings sync" section of the Account settings page (#5088).
//
// Turning sync on, or one category back on, takes two steps when the cloud already has data: BeginTurnOnAsync reads the
// cloud and answers whether a choice is needed, and the view then asks through a menu and calls TurnOnAsync.
internal sealed partial class SettingsSyncSectionViewModel : IDisposable
{
    internal const int MaxEnvironmentNameLength = 80;

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncSectionViewModel>();
    private readonly SettingsSyncService? _service;
    private readonly IDisposable? _subscription;
    private SettingsSyncStatus _status = SettingsSyncStatus.Off;
    // What the last action failed with, shown in the status line until the next action or successful sync.
    private string? _actionError;
    private bool _disposed;

    public SettingsSyncSectionViewModel(SettingsSyncService? service, IObservable<bool> signedIn)
    {
        _service = service;
        IsOn = State.Select(state => state == SettingsSyncSectionState.On).ToReadOnlyReactivePropertySlim();
        CanTurnOn = State
            .Select(state => state is SettingsSyncSectionState.Off or SettingsSyncSectionState.Stopped)
            .ToReadOnlyReactivePropertySlim();
        CanTurnOff = State
            .Select(state => state is SettingsSyncSectionState.On or SettingsSyncSectionState.Stopped)
            .ToReadOnlyReactivePropertySlim();
        HasDetails = IsOn.CombineLatest(IsConfirmingImport, (on, confirming) => on || confirming).ToReadOnlyReactivePropertySlim();
        _importConfirmationFollowsSync = IsOn.Subscribe(_ => RefreshImportConfirmation());

        if (service is null)
        {
            StatusText.Value = SettingsStrings.SettingsSync_Unavailable;
            return;
        }

        Categories = [.. service.Documents.Select(name => new SettingsSyncCategoryViewModel(name, CategoryName(name)))];
        // Nothing to act on until the first status is in.
        State.Value = SettingsSyncSectionState.SignedOut;
        // The service publishes a status on the thread of the cycle that made it. This scheduler runs inline on the UI
        // thread, so the section is in its real state as soon as it is built there.
        _subscription = service.Status
            .CombineLatest(signedIn, (status, isSignedIn) => (status, isSignedIn))
            .ObserveOn(UiThreadScheduler.Instance)
            .Subscribe(x => Apply(x.status, x.isSignedIn));
    }

    public ReactivePropertySlim<SettingsSyncSectionState> State { get; } = new(SettingsSyncSectionState.Unavailable);

    public ReadOnlyReactivePropertySlim<bool> IsOn { get; }

    // Off or stopped: the section offers "Turn on sync".
    public ReadOnlyReactivePropertySlim<bool> CanTurnOn { get; }

    public ReadOnlyReactivePropertySlim<bool> CanTurnOff { get; }

    // One line: what sync is, when it last ran, or why it is not running.
    public ReactivePropertySlim<string> StatusText { get; } = new("");

    public ReactivePropertySlim<bool> IsStatusCaution { get; } = new();

    // An action is running, and the section's controls wait for it.
    public ReactivePropertySlim<bool> IsBusy { get; } = new();

    public ReactivePropertySlim<bool> IsConfirmingDelete { get; } = new();

    public IReadOnlyList<SettingsSyncCategoryViewModel> Categories { get; } = [];

    // This environment first. Empty unless sync is on.
    public ObservableCollection<SettingsSyncEnvironmentViewModel> Environments { get; } = [];

    public Task SyncNowAsync() => RunAsync(service => service.SyncNowAsync());

    // True when the cloud has data for what is being turned on, so the caller asks which side to keep and calls
    // TurnOnAsync. Otherwise sync is on when this completes, or the status line says why it is not.
    public Task<bool> BeginTurnOnAsync() => BeginEnableAsync(TurnOnDocuments());

    public Task TurnOnAsync(SettingsSyncEnableChoice choice)
    {
        IReadOnlyCollection<string>? documents = TurnOnDocuments();
        return RunAsync(service => service.EnableAsync(choice, documents));
    }

    // The same two steps for one category. Only that document is passed: turning on every document would settle the
    // ones already on by the choice again and drop their pending edits.
    public Task<bool> BeginTurnOnAsync(SettingsSyncCategoryViewModel category) => BeginEnableAsync([category.Name]);

    public Task TurnOnAsync(SettingsSyncCategoryViewModel category, SettingsSyncEnableChoice choice)
        => RunAsync(service => service.EnableAsync(choice, [category.Name]));

    public Task TurnOffAsync(SettingsSyncCategoryViewModel category)
        => RunAsync(service => service.DisableAsync([category.Name]));

    public Task TurnOffAsync() => RunAsync(service => service.DisableAsync());

    public void RequestDeleteCloudData()
    {
        if (State.Value == SettingsSyncSectionState.On)
            IsConfirmingDelete.Value = true;
    }

    public void CancelDeleteCloudData() => IsConfirmingDelete.Value = false;

    public async Task DeleteCloudDataAsync()
    {
        if (!IsConfirmingDelete.Value || IsBusy.Value)
            return;

        await RunAsync(service => service.DeleteCloudDataAsync());
        IsConfirmingDelete.Value = false;
    }

    public void BeginRename(SettingsSyncEnvironmentViewModel environment)
    {
        if (!environment.IsThisEnvironment)
            return;

        ResetRows(except: environment);
        environment.EditingName.Value = environment.Name.Value;
        environment.RenameError.Value = null;
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Renaming;
    }

    public async Task CommitRenameAsync(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.Mode.Value != SettingsSyncEnvironmentRowMode.Renaming || IsBusy.Value)
            return;

        // The service's own rule, checked here so that a bad name is answered beside the box.
        string name = (environment.EditingName.Value ?? "").Trim();
        if (name.Length is 0 or > MaxEnvironmentNameLength || name.Any(char.IsControl))
        {
            environment.RenameError.Value = SettingsStrings.SettingsSync_EnvironmentNameInvalid;
            return;
        }

        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;
        if (name == environment.Name.Value)
            return;

        // The name is kept in this home at once; the cycle the service starts takes it to the cloud, and reports a
        // failure through the status.
        environment.Name.Value = name;
        await RunAsync(service => service.RenameEnvironmentAsync(name));
    }

    public void RequestRemove(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.IsThisEnvironment)
            return;

        ResetRows(except: environment);
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.ConfirmingRemoval;
    }

    // Leaves the rename box or the removal confirmation without doing anything.
    public void CancelRowAction(SettingsSyncEnvironmentViewModel environment)
        => environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;

    public async Task RemoveAsync(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.Mode.Value != SettingsSyncEnvironmentRowMode.ConfirmingRemoval || IsBusy.Value)
            return;

        await RunAsync(service => service.RemoveEnvironmentAsync(environment.Id));
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // The service outlives the Settings dialog.
        _disposed = true;
        _subscription?.Dispose();
        _importConfirmationFollowsSync.Dispose();
        IsOn.Dispose();
        CanTurnOn.Dispose();
        CanTurnOff.Dispose();
        HasDetails.Dispose();
    }

    // Any document not named here is shown as it is.
    internal static string CategoryName(string document)
        => document switch
        {
            SettingsSyncSettingsDocument.DocumentName => Strings.Settings,
            SettingsSyncKeymapDocument.DocumentName => SettingsStrings.Keymap,
            SettingsSyncPromptLibraryDocument.DocumentName => NodeGraphStrings.Generative_PromptLibrary,
            SettingsSyncColorPalettesDocument.DocumentName => SettingsStrings.ColorPalette,
            SettingsSyncPickerPinsDocument.DocumentName => SettingsStrings.SettingsSync_PinnedItems,
            SettingsSyncBrowserDocument.DocumentName => Strings.WebBrowser,
            SettingsSyncDockLayoutsDocument.DocumentName => SettingsStrings.SettingsSync_Category_DockLayouts,
            Beutl.Services.SettingsSyncOutputPresetsDocument.DocumentName => SettingsStrings.SettingsSync_Category_OutputPresets,
            SettingsSyncTemplatesDocument.DocumentName => Strings.Templates,
            SettingsSyncExtensionSettingsDocument.DocumentName => SettingsStrings.SettingsSync_ExtensionSettings,
            _ => document,
        };

    internal static string FormatTime(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    // The status line of a signed-in account.
    internal static (string Text, bool IsCaution) Describe(SettingsSyncStatus status)
        => status.Kind switch
        {
            SettingsSyncStatusKind.Off => (SettingsStrings.SettingsSync_Description, false),
            SettingsSyncStatusKind.SignedOut => (SettingsStrings.SettingsSync_Status_SignedOut, false),
            SettingsSyncStatusKind.Syncing => (SettingsStrings.SettingsSync_Status_Syncing, false),
            SettingsSyncStatusKind.Error => (
                DescribeError(status.Error ?? SettingsSyncErrorKind.Unknown, status.ErrorDocument, duringAction: false), true),
            SettingsSyncStatusKind.Stopped => (
                status.StopReason == SettingsSyncStopReason.EnvironmentRemoved
                    ? SettingsStrings.SettingsSync_Status_EnvironmentRemoved
                    : SettingsStrings.SettingsSync_Status_CloudDataDeleted,
                true),
            _ => DescribeIdle(status),
        };

    // When it last synced, and under it what a category had to leave in this environment, such as templates too large
    // for the server. Sync itself works then, but not everything is in the cloud, so the line is a caution.
    private static (string Text, bool IsCaution) DescribeIdle(SettingsSyncStatus status)
    {
        string text = status.LastSyncAt is { } time
            ? string.Format(SettingsStrings.SettingsSync_LastSynced, FormatTime(time))
            : SettingsStrings.SettingsSync_NeverSynced;
        if (status.PartsLeftLocal is not { } left)
            return (text, false);

        string category = CategoryName(left.Document);
        var lines = new List<string> { text };
        if (left.TooLarge > 0)
            lines.Add(string.Format(SettingsStrings.SettingsSync_Status_PartsTooLarge, category, left.TooLarge));
        if (left.OverLimit > 0)
            lines.Add(string.Format(SettingsStrings.SettingsSync_Status_PartsOverLimit, category, left.OverLimit));

        return (string.Join(Environment.NewLine, lines), true);
    }

    // An error of a cycle, which runs again by itself, or of an action the user started.
    internal static string DescribeError(SettingsSyncErrorKind kind, string? document, bool duringAction)
        => kind switch
        {
            SettingsSyncErrorKind.Offline => duringAction
                ? SettingsStrings.SettingsSync_Action_Offline
                : SettingsStrings.SettingsSync_Status_Offline,
            SettingsSyncErrorKind.TooLarge when document is not null
                => string.Format(SettingsStrings.SettingsSync_Status_TooLarge, CategoryName(document)),
            SettingsSyncErrorKind.DocumentLimitReached when document is not null
                => string.Format(SettingsStrings.SettingsSync_Status_DocumentLimit, CategoryName(document)),
            SettingsSyncErrorKind.UnsupportedSchema => SettingsStrings.SettingsSync_Status_UnsupportedSchema,
            SettingsSyncErrorKind.SignedOut => SettingsStrings.SettingsSync_SignInRequired,
            _ => duringAction ? SettingsStrings.SettingsSync_Action_Failed : SettingsStrings.SettingsSync_Status_Failed,
        };

    private static string OsName(string os)
        => os.ToUpperInvariant() switch
        {
            "WINDOWS" => "Windows",
            "OSX" => "macOS",
            "LINUX" => "Linux",
            _ => os,
        };

    private static string EnvironmentDetails(string? os, DateTimeOffset? lastSyncAt)
    {
        string? synced = lastSyncAt is { } time
            ? string.Format(SettingsStrings.SettingsSync_LastSynced, FormatTime(time))
            : null;
        string?[] parts = [string.IsNullOrEmpty(os) ? null : OsName(os), synced];
        return string.Join(" · ", parts.Where(part => part is not null));
    }

    // What "Turn on sync" turns on: every document, or after a stop the ones that were on, so that a category the user
    // had turned off stays off. That also holds when every category was off: none is turned on then.
    private IReadOnlyCollection<string>? TurnOnDocuments()
        => _status is { Kind: SettingsSyncStatusKind.Stopped, EnabledDocuments: { } enabled } ? enabled : null;

    private Task<bool> BeginEnableAsync(IReadOnlyCollection<string>? documents)
        => RunAsync(async service =>
        {
            SettingsSyncCloudSummary cloud = await service.GetCloudSummaryAsync();
            if ((documents ?? service.Documents).Any(cloud.Contains))
                return true;

            // Nothing to choose between. UseCloud uploads what the cloud lacks, and replaces nothing there if another
            // environment turned sync on since the read.
            await service.EnableAsync(SettingsSyncEnableChoice.UseCloud, documents);
            return false;
        }, false);

    private async Task RunAsync(Func<SettingsSyncService, Task> action)
        => await RunAsync(async service =>
        {
            await action(service);
            return true;
        }, false);

    private async Task<T> RunAsync<T>(Func<SettingsSyncService, Task<T>> action, T otherwise)
    {
        if (_service is not { } service || IsBusy.Value || _disposed)
            return otherwise;

        IsBusy.Value = true;
        _actionError = null;
        UpdateStatusText();
        try
        {
            return await action(service);
        }
        catch (SettingsSyncException ex)
        {
            _logger.LogWarning(ex, "A settings sync action failed.");
            _actionError = DescribeError(ex.Kind, ex.Document, duringAction: true);
        }
        catch (OperationCanceledException)
        {
            // The service was disposed with the app.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A settings sync action failed unexpectedly.");
            _actionError = SettingsStrings.SettingsSync_Action_Failed;
        }
        finally
        {
            IsBusy.Value = false;
            if (!_disposed)
            {
                RefreshEnvironments();
                UpdateStatusText();
            }
        }

        return otherwise;
    }

    private void Apply(SettingsSyncStatus status, bool signedIn)
    {
        if (_disposed)
            return;

        SettingsSyncSectionState state = !signedIn || status.Kind == SettingsSyncStatusKind.SignedOut
            ? SettingsSyncSectionState.SignedOut
            : status.Kind switch
            {
                SettingsSyncStatusKind.Off => SettingsSyncSectionState.Off,
                SettingsSyncStatusKind.Stopped => SettingsSyncSectionState.Stopped,
                _ => SettingsSyncSectionState.On,
            };

        // A failed action leaves both as they were, so either changing means something newer than the failure happened.
        if (state != State.Value || status.LastSyncAt != _status.LastSyncAt)
            _actionError = null;

        _status = status;
        State.Value = state;
        foreach (SettingsSyncCategoryViewModel category in Categories)
        {
            category.IsOn.Value = state == SettingsSyncSectionState.On
                                  && status.EnabledDocuments?.Contains(category.Name) == true;
        }

        if (state != SettingsSyncSectionState.On)
            IsConfirmingDelete.Value = false;

        RefreshEnvironments();
        UpdateStatusText();
    }

    private void UpdateStatusText()
    {
        (string text, bool caution) = State.Value switch
        {
            SettingsSyncSectionState.Unavailable => (SettingsStrings.SettingsSync_Unavailable, false),
            SettingsSyncSectionState.SignedOut => (
                _status.Kind == SettingsSyncStatusKind.Off
                    ? SettingsStrings.SettingsSync_SignInRequired
                    : SettingsStrings.SettingsSync_Status_SignedOut,
                false),
            _ when _actionError is { } error => (error, true),
            _ => Describe(_status),
        };
        StatusText.Value = text;
        IsStatusCaution.Value = caution;
    }

    // Brings the rows in line with the environments this home last synced, keeping the rows there are: one may hold a
    // name being typed or a confirmation.
    private void RefreshEnvironments()
    {
        if (_service is not { } service)
            return;

        if (State.Value != SettingsSyncSectionState.On)
        {
            Environments.Clear();
            return;
        }

        IReadOnlyList<SettingsSyncEnvironmentInfo> known;
        try
        {
            known = service.GetEnvironments();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the settings sync environments.");
            return;
        }

        // This environment is listed even before a cycle has, by the name this home keeps: the synced copy only has a
        // new name once a cycle succeeded.
        SettingsSyncEnvironmentInfo? own = known.FirstOrDefault(info => info.IsThisEnvironment);
        List<(string Id, bool IsThis, string Name, string Details)> wanted =
        [
            (service.EnvironmentId, true, service.EnvironmentName, EnvironmentDetails(own?.Os, own?.LastSyncAt)),
            .. known.Where(info => !info.IsThisEnvironment)
                .Select(info => (info.Id, false, info.Name, EnvironmentDetails(info.Os, info.LastSyncAt))),
        ];

        for (int i = Environments.Count - 1; i >= 0; i--)
        {
            string id = Environments[i].Id;
            if (!wanted.Exists(item => item.Id == id))
                Environments.RemoveAt(i);
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            (string id, bool isThis, string name, string details) = wanted[i];
            SettingsSyncEnvironmentViewModel? row = Environments.FirstOrDefault(item => item.Id == id);
            if (row is null)
            {
                row = new SettingsSyncEnvironmentViewModel(id, isThis);
                Environments.Insert(i, row);
            }
            else if (Environments.IndexOf(row) is var index && index != i)
            {
                Environments.Move(index, i);
            }

            row.Name.Value = name;
            row.Details.Value = details;
        }
    }

    private void ResetRows(SettingsSyncEnvironmentViewModel except)
    {
        foreach (SettingsSyncEnvironmentViewModel row in Environments)
        {
            if (!ReferenceEquals(row, except))
                row.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;
        }
    }
}

// One document the user turns on and off.
internal sealed class SettingsSyncCategoryViewModel(string name, string displayName)
{
    // The document's name on the server.
    public string Name { get; } = name;

    public string DisplayName { get; } = displayName;

    public ReactivePropertySlim<bool> IsOn { get; } = new();
}

internal sealed class SettingsSyncEnvironmentViewModel
{
    public SettingsSyncEnvironmentViewModel(string id, bool isThisEnvironment)
    {
        Id = id;
        IsThisEnvironment = isThisEnvironment;
        IsNormal = Mode.Select(mode => mode == SettingsSyncEnvironmentRowMode.Normal).ToReadOnlyReactivePropertySlim();
        IsRenaming = Mode.Select(mode => mode == SettingsSyncEnvironmentRowMode.Renaming).ToReadOnlyReactivePropertySlim();
        IsConfirmingRemoval = Mode
            .Select(mode => mode == SettingsSyncEnvironmentRowMode.ConfirmingRemoval)
            .ToReadOnlyReactivePropertySlim();
        ShowRename = IsNormal.Select(normal => normal && isThisEnvironment).ToReadOnlyReactivePropertySlim();
        ShowRemove = IsNormal.Select(normal => normal && !isThisEnvironment).ToReadOnlyReactivePropertySlim();
    }

    public string Id { get; }

    public bool IsThisEnvironment { get; }

    public ReactivePropertySlim<string> Name { get; } = new("");

    // The OS and the last sync, on one line.
    public ReactivePropertySlim<string> Details { get; } = new("");

    public ReactivePropertySlim<SettingsSyncEnvironmentRowMode> Mode { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> IsNormal { get; }

    public ReadOnlyReactivePropertySlim<bool> IsRenaming { get; }

    public ReadOnlyReactivePropertySlim<bool> IsConfirmingRemoval { get; }

    // This environment can be renamed and the others removed, while the row shows neither a box nor a confirmation.
    public ReadOnlyReactivePropertySlim<bool> ShowRename { get; }

    public ReadOnlyReactivePropertySlim<bool> ShowRemove { get; }

    public ReactivePropertySlim<string> EditingName { get; } = new("");

    public ReactivePropertySlim<string?> RenameError { get; } = new();
}

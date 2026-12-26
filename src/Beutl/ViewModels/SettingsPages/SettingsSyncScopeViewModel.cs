using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.SettingsPages;

// The Settings dialog's side of settings sync (#5089): the selector that says where an edit made in the dialog goes,
// and the rows' badges and marks. All of it shows only while sync is on for the settings document, and the selector only
// on a page that has rows for it to act on.
//
// The selector also lists the other environments (#5192). While one is chosen, the pages with synced settings are built
// over that environment's copy of the configuration (EditedConfiguration), so they show and change its settings and
// nothing on this PC changes; a row of a setting only its own PC sets shows the value as text, and a row or part of a
// page that is about this PC is hidden.
internal sealed class SettingsSyncScopeViewModel : IDisposable
{
    // "All environments" and "This environment", which the other environments follow.
    private const int FixedOptionCount = 2;

    // After an edit, the rows wait this long for the edits that follow it.
    private static readonly TimeSpan s_editRefreshDelay = TimeSpan.FromMilliseconds(100);

    // The open dialogs, in the order they opened, took the focus or last chose a scope. The last one with sync on decides
    // its service's edit scope, and with none the scope is Auto. Used on the UI thread only.
    private static readonly List<SettingsSyncScopeViewModel> s_open = [];

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncScopeViewModel>();
    private readonly SettingsSyncService? _service;
    private readonly GlobalConfiguration _configuration;
    private readonly CompositeDisposable _disposables = [];

    // The rows of synced settings the page shown has, and its rows of settings that are not synced.
    private readonly List<SettingsSyncRowViewModel> _rows = [];
    private readonly List<SettingsSyncRowViewModel> _otherRows = [];
    private readonly ObservableCollection<SettingsSyncScopeOption> _options;
    private readonly SettingsSyncScopeOption _allEnvironments;
    private readonly SettingsSyncScopeOption _thisEnvironment;
    private SettingsSyncScopeOption _selected;
    private DispatcherTimer? _editRefreshTimer;

    // The environments as the last refresh read them, for the rows that attach before the next one.
    private IReadOnlyList<SettingsSyncEnvironmentInfo>? _environments;

    // The other environment being edited, while one is chosen.
    private SettingsSyncEnvironmentEditSession? _session;
    private bool _isOpen;
    private bool _disposed;

    // The service is null when the home's sync files cannot be used, which leaves the dialog as it is without sync.
    public SettingsSyncScopeViewModel(SettingsSyncService? service, GlobalConfiguration configuration)
    {
        _service = service;
        _configuration = configuration;
        _allEnvironments = new SettingsSyncScopeOption(
            SettingsSyncEditScope.AllEnvironments,
            SettingsStrings.SettingsScope_AllEnvironments
        );
        _thisEnvironment = new SettingsSyncScopeOption(SettingsSyncEditScope.ThisEnvironment, ThisEnvironmentLabel());
        _options = [_allEnvironments, _thisEnvironment];
        Options = new ReadOnlyObservableCollection<SettingsSyncScopeOption>(_options);
        _selected = _allEnvironments;
        SelectedOption = new ReactivePropertySlim<SettingsSyncScopeOption?>(_allEnvironments).DisposeWith(_disposables);
        Sentence = new ReactivePropertySlim<string>(FormatSentence()).DisposeWith(_disposables);

        // The selector sits where the sentence names the target, which each language puts elsewhere.
        string[] sentence = SettingsStrings.SettingsScope_ApplyChangesTo.Split("{0}", 2);
        LabelBefore = sentence[0].Trim();
        LabelAfter = sentence.Length > 1 ? sentence[1].Trim() : "";

        SelectedOption.Skip(1).Subscribe(OnSelectionChanged).DisposeWith(_disposables);
        if (service is null)
            return;

        // The status changes on the threads the cycles run on.
        service.Status.ObserveOnUIDispatcher().Subscribe(OnStatusChanged).DisposeWith(_disposables);
        configuration.ConfigurationChanged += OnConfigurationChanged;
    }

    // Raised after EditedConfiguration became another one: the pages built over the one before are to be built again.
    public event EventHandler? EditedConfigurationChanged;

    // Whether sync is on for the settings document, which is when the badges and the marks show.
    public ReactivePropertySlim<bool> IsSyncOn { get; } = new();

    // Whether the selector shows: sync is on, and the page shown has a row of synced settings. On a page without one, such
    // as the key map, no edit follows the selector, so its sentence would not be true there.
    public ReactivePropertySlim<bool> IsSelectorVisible { get; } = new();

    // Whether the page shown is another environment's: one is chosen, and the page has the selector that says so. A page
    // without the selector acts on this PC and shows everything it has.
    public ReactivePropertySlim<bool> IsOtherEnvironmentShown { get; } = new();

    // "All environments", "This environment (name)", then the other environments by name.
    public ReadOnlyObservableCollection<SettingsSyncScopeOption> Options { get; }

    // The choice, which every page's selector shows and sets. A null written to it is put back: a box that loses its
    // selection while its page loads or leaves must not turn "This environment" into another choice.
    public ReactivePropertySlim<SettingsSyncScopeOption?> SelectedOption { get; }

    public string LabelBefore { get; }

    public string LabelAfter { get; }

    public bool HasLabelAfter => LabelAfter.Length > 0;

    // What the selector is, for assistive technology: the sentence without the target.
    public string SelectorName => $"{LabelBefore} {LabelAfter}".Trim();

    // The whole sentence with the choice, for the selector's tooltip: a narrow dialog trims the choice and drops the words.
    public ReactivePropertySlim<string> Sentence { get; }

    // What the pages with synced settings are built over: this PC's configuration, or the copy that holds the chosen
    // environment's values. The pages without synced settings always take this PC's.
    public GlobalConfiguration EditedConfiguration => _session?.Configuration ?? _configuration;

    public bool IsEditingOtherEnvironment => _session is not null;

    private SettingsSyncEditScope SelectedScope => _selected.Scope;

    // The dialog opened. From here until Close its selector decides how the edits of a Shared setting are recorded,
    // starting from "All environments".
    public void Open()
    {
        if (_disposed || _isOpen)
            return;

        _isOpen = true;
        s_open.Add(this);
        SelectedOption.Value = _allEnvironments;
        ApplyEditScope();
        Refresh();
    }

    // The dialog's window took the focus, or its selector changed: its choice is the one in effect from here. Two dialogs
    // can be open at once, and an edit must be recorded under the choice of the dialog it is made in.
    public void Activate()
    {
        if (!_isOpen)
            return;

        s_open.Remove(this);
        s_open.Add(this);
        ApplyEditScope();
    }

    // The dialog closed: the edit scope goes back to the dialog that is still open, or to Auto, and no other environment
    // is edited any more.
    public void Close()
    {
        if (!_isOpen)
            return;

        _isOpen = false;
        s_open.Remove(this);
        UpdateSession();
        ApplyEditScope();
    }

    // Until the result is disposed, what the pages write into another environment's configuration is not recorded. The
    // dialog holds one while a page is created, loaded or left: what a page writes then is not the user's edit.
    public IDisposable SuspendRecording() => _session?.SuspendRecording() ?? Disposable.Empty;

    // From here on nothing is recorded for the other environment: the dialog is closing, and what its pages write while
    // they go is not the user's edit. The pages stay as they are.
    public void StopRecording() => _session?.Dispose();

    // A row for the settings it edits, each named "Section.Key". A row without a synced setting has none.
    public SettingsSyncRowViewModel CreateRow(IEnumerable<string> keys) => new(this, keys);

    // Reads the environments and the attached rows' values again, as this home last synced them with the edits not
    // pushed yet over them.
    public void Refresh()
    {
        _editRefreshTimer?.Stop();
        _environments = null;
        if (_disposed)
            return;

        Update([.. _rows]);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Close();
        _disposed = true;
        _editRefreshTimer?.Stop();
        _configuration.ConfigurationChanged -= OnConfigurationChanged;
        _disposables.Dispose();
        _rows.Clear();
        _otherRows.Clear();
        IsSelectorVisible.Value = false;
        IsOtherEnvironmentShown.Value = false;
    }

    // A row attaches while its page shows it.
    internal void Attach(SettingsSyncRowViewModel row)
    {
        if (_disposed)
            return;

        if (row.Keys.Count == 0)
        {
            if (!_otherRows.Contains(row))
            {
                _otherRows.Add(row);
                row.Presentation.Value = PresentationOf(row);
            }

            return;
        }

        if (_rows.Contains(row))
            return;

        _rows.Add(row);
        UpdateSelector();
        Update([row]);
    }

    internal void Detach(SettingsSyncRowViewModel row)
    {
        if (_otherRows.Remove(row))
            return;

        if (_rows.Remove(row))
            UpdateSelector();
    }

    // For the environment the row is shown for: the chosen one, or else this one.
    internal Task UseDefaultAsync(string key) =>
        RunAsync(service => _session is { } session ? session.UseDefaultAsync(key) : service.UseDefaultAsync(key));

    internal Task SetEveryEnvironmentAsync(string key, JsonNode? value) =>
        RunAsync(service => service.SetEveryEnvironmentAsync(key, value?.DeepClone()));

    private static bool IsOn(SettingsSyncStatus status)
        // Stopped still lists its documents, but nothing is recorded until sync is turned on again.
        =>
        status.Kind is not (SettingsSyncStatusKind.Off or SettingsSyncStatusKind.Stopped)
        && status.EnabledDocuments?.Contains(SettingsSyncSettingsDocument.DocumentName) == true;

    private string ThisEnvironmentLabel() =>
        _service is null
            ? SettingsStrings.SettingsScope_AllEnvironments
            : string.Format(SettingsStrings.SettingsScope_ThisEnvironment, _service.EnvironmentName);

    private void OnStatusChanged(SettingsSyncStatus status)
    {
        if (_disposed)
            return;

        bool on = IsOn(status);
        // Sync turned on while the dialog is open, on its Account page: the selector starts as it does on opening. Turned
        // off, there is no other environment to edit.
        if ((on && !IsSyncOn.Value) || (!on && _selected.EnvironmentId is not null))
            SelectedOption.Value = _allEnvironments;

        IsSyncOn.Value = on;
        UpdateSession();
        UpdateSelector();
        // The environment can be renamed on the Account page.
        _thisEnvironment.Label.Value = ThisEnvironmentLabel();
        Sentence.Value = FormatSentence();
        ApplyEditScope();
        Refresh();
    }

    private void UpdateSelector()
    {
        IsSelectorVisible.Value = IsSyncOn.Value && _rows.Count > 0;
        UpdatePresentations();
    }

    private string FormatSentence() =>
        string.Format(SettingsStrings.SettingsScope_ApplyChangesTo, _selected.Label.Value);

    private void OnSelectionChanged(SettingsSyncScopeOption? option)
    {
        if (option is null)
        {
            SelectedOption.Value = _selected;
            return;
        }

        _selected = option;
        Sentence.Value = FormatSentence();
        UpdateSession();
        Activate();
    }

    // The scope is the service's, and so the process's: it follows the selector only while a dialog is open with sync on,
    // and is Auto otherwise, as for an edit made outside the dialog. While another environment is chosen it is Auto too:
    // what is edited outside the dialog is this PC's.
    private void ApplyEditScope()
    {
        if (_service is null)
            return;

        SettingsSyncScopeViewModel? holder = s_open.FindLast(open =>
            ReferenceEquals(open._service, _service) && open.IsSyncOn.Value
        );
        _service.EditScope = holder?.SelectedScope ?? SettingsSyncEditScope.Auto;
    }

    // Another environment is edited while the dialog is open with sync on and that environment chosen.
    private void UpdateSession()
    {
        string? wanted = _isOpen && !_disposed && IsSyncOn.Value ? _selected.EnvironmentId : null;
        if (_session?.EnvironmentId == wanted)
            return;

        SettingsSyncEnvironmentEditSession? next = null;
        if (wanted is not null)
        {
            try
            {
                next = _service!.EditEnvironment(wanted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not read another environment's settings for the Settings dialog.");
            }

            if (next is null)
            {
                // Removed since the list was read, or its settings cannot be read: back to this PC's.
                SelectedOption.Value = _allEnvironments;
                return;
            }
        }

        // The pages over the configuration left are closed next. What they write while they go is no edit.
        if (_session is { } previous)
        {
            previous.Ended -= OnSessionEnded;
            previous.Changed -= OnSessionChanged;
            previous.Configuration.ConfigurationChanged -= OnConfigurationChanged;
            previous.Dispose();
        }

        _session = next;
        if (next is not null)
        {
            next.Ended += OnSessionEnded;
            next.Changed += OnSessionChanged;
            next.Configuration.ConfigurationChanged += OnConfigurationChanged;
        }

        EditedConfigurationChanged?.Invoke(this, EventArgs.Empty);
        UpdatePresentations();
        Refresh();
    }

    // The environment was removed, or sync turned off for settings. Raised inside a cycle's apply or a setter of the
    // session's configuration, so the pages are swapped later.
    private void OnSessionEnded(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_session, sender) && !_disposed)
                SelectedOption.Value = _allEnvironments;
        });

    // A sync changed what the environment's values are: which of its rows show, and what the read-only ones say.
    private void OnSessionChanged(object? sender, EventArgs e) => UpdatePresentations();

    private void UpdatePresentations()
    {
        IsOtherEnvironmentShown.Value = _session is not null && IsSelectorVisible.Value;
        foreach (SettingsSyncRowViewModel row in (SettingsSyncRowViewModel[])[.. _rows, .. _otherRows])
            row.Presentation.Value = PresentationOf(row);
    }

    // How a row shows for the environment the page is shown for. This PC's rows are all edited. Another environment's
    // are edited too, except that a setting only its own PC sets shows its value as text, and that a row is hidden when
    // this PC does not know the value: the setting is not synced, or the environment has no value of it.
    private SettingsSyncRowPresentation PresentationOf(SettingsSyncRowViewModel row)
    {
        if (!IsOtherEnvironmentShown.Value || _session is not { } session)
            return SettingsSyncRowPresentation.Editable;

        if (row.Keys.Count == 0 || row.Keys.Any(key => !session.HasValue(key)))
            return SettingsSyncRowPresentation.Hidden;

        if (!row.Keys.Any(SettingsSyncScopes.IsOwnEnvironmentOnly))
            return SettingsSyncRowPresentation.Editable;

        string text = SettingsSyncValueFormatter.Format(row.Keys, key =>
            session.TryGetValue(key, out JsonNode? value) ? value : null
        );
        return new SettingsSyncRowPresentation(
            SettingsSyncRowMode.ReadOnly,
            text,
            string.Format(SettingsStrings.SettingsScope_OnlyOnItsEnvironment, _selected.Label.Value)
        );
    }

    // An edit is in the outbox before the cycle that pushes it starts, so the rows show it without waiting for the cycle.
    // The edits of another environment are made in its copy of the configuration.
    private void OnConfigurationChanged(object? sender, ConfigurationBase config)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnConfigurationChanged(sender, config));
            return;
        }

        // The first edit opens the window and later ones join it, so a stream of edits cannot hold the rows back.
        if (_disposed || _rows.Count == 0 || !IsSyncOn.Value || _editRefreshTimer is { IsEnabled: true })
            return;

        if (_editRefreshTimer is null)
        {
            _editRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_editRefreshDelay };
            _editRefreshTimer.Tick += (_, _) => Refresh();
        }

        _editRefreshTimer.Start();
    }

    private void Update(IReadOnlyList<SettingsSyncRowViewModel> rows)
    {
        if (_service is null || !IsSyncOn.Value)
        {
            UpdateEnvironmentOptions([]);
            foreach (SettingsSyncRowViewModel row in rows)
                row.Clear();

            return;
        }

        try
        {
            if (_environments is null)
            {
                _environments = _service.GetEnvironments();
                UpdateEnvironmentOptions(_environments);
            }

            SettingsSyncEnvironmentInfo? edited = _session is { } session
                ? _environments.FirstOrDefault(environment => environment.Id == session.EnvironmentId)
                : null;
            // The rows' settings are read together: each read takes the home's state lock and parses its files, here
            // on the UI thread, and a page has a dozen settings (#5166).
            IReadOnlyDictionary<string, SettingsSyncKeyValues> values = _service.GetKeyValues([
                .. rows.SelectMany(row => row.Keys),
            ]);
            foreach (SettingsSyncRowViewModel row in rows)
                row.Update(_environments, values, edited);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the synced settings for the Settings dialog.");
            foreach (SettingsSyncRowViewModel row in rows)
                row.Clear();
        }
    }

    // Brings the selector's list in line with the environments: the other ones follow the two fixed choices, by name.
    private void UpdateEnvironmentOptions(IReadOnlyList<SettingsSyncEnvironmentInfo> environments)
    {
        SettingsSyncEnvironmentInfo[] others =
        [
            .. environments
                .Where(environment => !environment.IsThisEnvironment)
                .OrderBy(environment => environment.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(environment => environment.Id, StringComparer.Ordinal),
        ];

        // The chosen environment is gone: back to "All environments" before its entry leaves the list, so that the box
        // does not lose its selection to nothing.
        if (_selected.EnvironmentId is { } chosen && Array.TrueForAll(others, environment => environment.Id != chosen))
            SelectedOption.Value = _allEnvironments;

        for (int i = _options.Count - 1; i >= FixedOptionCount; i--)
        {
            string id = _options[i].EnvironmentId!;
            if (Array.TrueForAll(others, environment => environment.Id != id))
                _options.RemoveAt(i);
        }

        for (int i = 0; i < others.Length; i++)
        {
            int target = FixedOptionCount + i;
            int current = -1;
            for (int j = FixedOptionCount; j < _options.Count; j++)
            {
                if (_options[j].EnvironmentId == others[i].Id)
                {
                    current = j;
                    break;
                }
            }

            if (current < 0)
            {
                _options.Insert(
                    target,
                    new SettingsSyncScopeOption(SettingsSyncEditScope.Auto, others[i].Name, others[i].Id)
                );
                continue;
            }

            if (current != target)
                _options.Move(current, target);

            _options[target].Label.Value = others[i].Name;
        }

        // The chosen environment can have been renamed.
        Sentence.Value = FormatSentence();
    }

    private async Task RunAsync(Func<SettingsSyncService, Task> action)
    {
        if (_service is null || _disposed)
            return;

        try
        {
            // The write is recorded and applied here before the call first waits, which is for the cycle that pushes it.
            Task task = action(_service);
            // "Set every environment" changes what the chosen environment uses too.
            _session?.Refresh();
            Refresh();
            await task;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Sync was turned off or stopped after the row was drawn.
            _logger.LogWarning(ex, "Could not change a synced setting from the Settings dialog.");
        }

        Refresh();
    }
}

// A choice of the scope selector. Its label can change: the environment's name is part of it. EnvironmentId names another
// environment whose settings the dialog then edits; the edits made elsewhere meanwhile are recorded as Scope says.
internal sealed class SettingsSyncScopeOption(SettingsSyncEditScope scope, string label, string? environmentId = null)
{
    public SettingsSyncEditScope Scope { get; } = scope;

    public string? EnvironmentId { get; } = environmentId;

    public ReactivePropertySlim<string> Label { get; } = new(label);
}

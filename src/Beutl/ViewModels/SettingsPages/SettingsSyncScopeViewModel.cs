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
internal sealed class SettingsSyncScopeViewModel : IDisposable
{
    // After an edit, the rows wait this long for the edits that follow it.
    private static readonly TimeSpan s_editRefreshDelay = TimeSpan.FromMilliseconds(100);

    // The open dialogs, in the order they opened, took the focus or last chose a scope. The last one with sync on decides
    // its service's edit scope, and with none the scope is Auto. Used on the UI thread only.
    private static readonly List<SettingsSyncScopeViewModel> s_open = [];

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncScopeViewModel>();
    private readonly SettingsSyncService? _service;
    private readonly GlobalConfiguration _configuration;
    private readonly CompositeDisposable _disposables = [];
    private readonly List<SettingsSyncRowViewModel> _rows = [];
    private readonly SettingsSyncScopeOption _allEnvironments;
    private readonly SettingsSyncScopeOption _thisEnvironment;
    private SettingsSyncScopeOption _selected;
    private DispatcherTimer? _editRefreshTimer;
    // The environments as the last refresh read them, for the rows that attach before the next one.
    private IReadOnlyList<SettingsSyncEnvironmentInfo>? _environments;
    private bool _isOpen;
    private bool _disposed;

    // The service is null when the home's sync files cannot be used, which leaves the dialog as it is without sync.
    public SettingsSyncScopeViewModel(SettingsSyncService? service, GlobalConfiguration configuration)
    {
        _service = service;
        _configuration = configuration;
        _allEnvironments = new SettingsSyncScopeOption(
            SettingsSyncEditScope.AllEnvironments, SettingsStrings.SettingsScope_AllEnvironments);
        _thisEnvironment = new SettingsSyncScopeOption(SettingsSyncEditScope.ThisEnvironment, ThisEnvironmentLabel());
        Options = [_allEnvironments, _thisEnvironment];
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

    // Whether sync is on for the settings document, which is when the badges and the marks show.
    public ReactivePropertySlim<bool> IsSyncOn { get; } = new();

    // Whether the selector shows: sync is on, and the page shown has a row of synced settings. On a page without one, such
    // as the key map, no edit follows the selector, so its sentence would not be true there.
    public ReactivePropertySlim<bool> IsSelectorVisible { get; } = new();

    public IReadOnlyList<SettingsSyncScopeOption> Options { get; }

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

    // The dialog closed: the edit scope goes back to the dialog that is still open, or to Auto.
    public void Close()
    {
        if (!_isOpen)
            return;

        _isOpen = false;
        s_open.Remove(this);
        ApplyEditScope();
    }

    // A row for the settings it edits, each named "Section.Key".
    public SettingsSyncRowViewModel CreateRow(IEnumerable<string> keys) => new(this, keys);

    // Reads the attached rows' values again, as this home last synced them with the edits not pushed yet over them.
    public void Refresh()
    {
        _editRefreshTimer?.Stop();
        _environments = null;
        if (!_disposed && _rows.Count > 0)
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
        IsSelectorVisible.Value = false;
    }

    // A row attaches while its page shows it. A row without a synced setting never does.
    internal void Attach(SettingsSyncRowViewModel row)
    {
        if (_disposed || row.Keys.Count == 0 || _rows.Contains(row))
            return;

        _rows.Add(row);
        UpdateSelector();
        Update([row]);
    }

    internal void Detach(SettingsSyncRowViewModel row)
    {
        if (_rows.Remove(row))
            UpdateSelector();
    }

    internal Task UseDefaultAsync(string key) => RunAsync(service => service.UseDefaultAsync(key));

    internal Task SetEveryEnvironmentAsync(string key, JsonNode? value)
        => RunAsync(service => service.SetEveryEnvironmentAsync(key, value?.DeepClone()));

    private static bool IsOn(SettingsSyncStatus status)
        // Stopped still lists its documents, but nothing is recorded until sync is turned on again.
        => status.Kind is not (SettingsSyncStatusKind.Off or SettingsSyncStatusKind.Stopped)
           && status.EnabledDocuments?.Contains(SettingsSyncSettingsDocument.DocumentName) == true;

    private string ThisEnvironmentLabel()
        => _service is null
            ? SettingsStrings.SettingsScope_AllEnvironments
            : string.Format(SettingsStrings.SettingsScope_ThisEnvironment, _service.EnvironmentName);

    private void OnStatusChanged(SettingsSyncStatus status)
    {
        if (_disposed)
            return;

        bool on = IsOn(status);
        // Sync turned on while the dialog is open, on its Account page: the selector starts as it does on opening.
        if (on && !IsSyncOn.Value)
            SelectedOption.Value = _allEnvironments;

        IsSyncOn.Value = on;
        UpdateSelector();
        // The environment can be renamed on the Account page.
        _thisEnvironment.Label.Value = ThisEnvironmentLabel();
        Sentence.Value = FormatSentence();
        ApplyEditScope();
        Refresh();
    }

    private void UpdateSelector() => IsSelectorVisible.Value = IsSyncOn.Value && _rows.Count > 0;

    private string FormatSentence() => string.Format(SettingsStrings.SettingsScope_ApplyChangesTo, _selected.Label.Value);

    private void OnSelectionChanged(SettingsSyncScopeOption? option)
    {
        if (option is null)
        {
            SelectedOption.Value = _selected;
            return;
        }

        _selected = option;
        Sentence.Value = FormatSentence();
        Activate();
    }

    // The scope is the service's, and so the process's: it follows the selector only while a dialog is open with sync on,
    // and is Auto otherwise, as for an edit made outside the dialog.
    private void ApplyEditScope()
    {
        if (_service is null)
            return;

        SettingsSyncScopeViewModel? holder = s_open.FindLast(
            open => ReferenceEquals(open._service, _service) && open.IsSyncOn.Value);
        _service.EditScope = holder?.SelectedScope ?? SettingsSyncEditScope.Auto;
    }

    // An edit is in the outbox before the cycle that pushes it starts, so the rows show it without waiting for the cycle.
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
            foreach (SettingsSyncRowViewModel row in rows)
                row.Clear();

            return;
        }

        try
        {
            IReadOnlyList<SettingsSyncEnvironmentInfo> environments = _environments ??= _service.GetEnvironments();
            // The rows' settings are read together: each read takes the home's state lock and parses its files, here
            // on the UI thread, and a page has a dozen settings (#5166).
            IReadOnlyDictionary<string, SettingsSyncKeyValues> values =
                _service.GetKeyValues([.. rows.SelectMany(row => row.Keys)]);
            foreach (SettingsSyncRowViewModel row in rows)
                row.Update(environments, values);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the synced settings for the Settings dialog.");
            foreach (SettingsSyncRowViewModel row in rows)
                row.Clear();
        }
    }

    private async Task RunAsync(Func<SettingsSyncService, Task> action)
    {
        if (_service is null || _disposed)
            return;

        try
        {
            // The write is recorded and applied here before the call first waits, which is for the cycle that pushes it.
            Task task = action(_service);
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

// A choice of the scope selector. Its label can change: the environment's name is part of it.
internal sealed class SettingsSyncScopeOption(SettingsSyncEditScope scope, string label)
{
    public SettingsSyncEditScope Scope { get; } = scope;

    public ReactivePropertySlim<string> Label { get; } = new(label);
}

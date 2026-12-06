using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class AiAgentRuntimeSettingsViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AiAgentRuntimeSettingsViewModel>();
    private readonly AiAgentConfig _config;
    private readonly AgentBinaryLocator _locator = new();
    private readonly CompositeDisposable _disposables = [];
    private readonly SerialDisposable _probe = new();
    private readonly Action? _refreshAgentProviders;
    private readonly bool _probesProviders;
    private IReadOnlyDictionary<string, AgentProviderStatus> _providerStatuses = new Dictionary<string, AgentProviderStatus>();
    private IReadOnlySet<string> _availableProviders = new HashSet<string>();
    private IReadOnlyList<AgentProviderDescriptor> _providers = [];
    private IReadOnlyList<AgentProviderPreset> _availablePresets = [];

    // probesProviders is false for the settings of another environment (#5192), whose CLIs are not this PC's: nothing
    // is looked for or started here, and the open Agent tabs are left alone.
    internal AiAgentRuntimeSettingsViewModel(
        AiAgentConfig config, Action? refreshAgentProviders = null, bool probesProviders = true)
    {
        _config = config;
        _refreshAgentProviders = probesProviders ? refreshAgentProviders : null;
        _probesProviders = probesProviders;
        _probe.DisposeWith(_disposables);
        DefaultModel = BindText(config.DefaultModel);
        ClaudeCodeExecutablePath = BindText(config.ClaudeCodeExecutablePath);
        CodexExecutablePath = BindText(config.CodexExecutablePath);
        ProviderChoices = new ReactivePropertySlim<IReadOnlyList<AgentRuntimeProviderOption>>([]).DisposeWith(_disposables);
        DefaultProvider = new ReactivePropertySlim<AgentRuntimeProviderOption?>().DisposeWith(_disposables);
        DefaultPermission = BindChoice(ReadDefaultPermission(), value => config.DefaultPermissionMode.Value = value.Mode.ToString());
        SendAction = BindChoice(ReadSendAction(), value => config.SteerOnSend.Value = value.Steer);
        ComposerSendKey = BindChoice(ReadComposerSendKey(), value => config.ComposerSendKey.Value = value.Key);
        ClaudeCodeStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CodexStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CustomProviders = new ReactivePropertySlim<IReadOnlyList<AgentCustomProviderItem>>([]).DisposeWith(_disposables);
        ProviderPresets = new ReactivePropertySlim<IReadOnlyList<AgentProviderPresetItem>>([]).DisposeWith(_disposables);
        ProviderRows = [];
        InstallableProviderRows = [];
        CustomProvidersError = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProviderId = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProviderName = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProviderCommand = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProviderArguments = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProviderError = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        AddProvider = new ReactiveCommand().WithSubscribe(AddCustomProvider).DisposeWith(_disposables);
        RecheckProviders = new ReactiveCommand().WithSubscribe(Recheck).DisposeWith(_disposables);
        IsProbing = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        ReloadProviders(updateChoices: true);
        DefaultProvider.Skip(1).OfType<AgentRuntimeProviderOption>()
            .Subscribe(value => config.DefaultRuntimeProviderId.Value = value.Id).DisposeWith(_disposables);
        config.PropertyChanged += OnConfigPropertyChanged;
        Disposable.Create(() => config.PropertyChanged -= OnConfigPropertyChanged).DisposeWith(_disposables);
    }

    public IReadOnlyList<AgentRuntimePermissionOption> PermissionChoices { get; } =
    [
        new(AgentPermissionMode.Supervised, AgentStrings.Supervised),
        new(AgentPermissionMode.AutoAcceptEdits, AgentStrings.AutoAcceptEdits),
        new(AgentPermissionMode.Auto, AgentStrings.Auto),
        new(AgentPermissionMode.FullAccess, AgentStrings.FullAccess)
    ];

    public ReactivePropertySlim<IReadOnlyList<AgentRuntimeProviderOption>> ProviderChoices { get; }
    public ReactivePropertySlim<AgentRuntimeProviderOption?> DefaultProvider { get; }
    public ReactivePropertySlim<AgentRuntimePermissionOption?> DefaultPermission { get; }
    public IReadOnlyList<AgentRuntimeSendOption> SendActions { get; } =
    [
        new(false, AgentStrings.QueueMessage),
        new(true, AgentStrings.SteerNow)
    ];
    public ReactivePropertySlim<AgentRuntimeSendOption?> SendAction { get; }
    public IReadOnlyList<AgentComposerSendKeyOption> ComposerSendKeys { get; } =
    [
        new(AgentComposerSendKey.Enter, SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter),
        new(AgentComposerSendKey.CtrlEnter, OperatingSystem.IsMacOS()
            ? SettingsStrings.AiAgents_RuntimeComposerSendKeyCommandEnter
            : SettingsStrings.AiAgents_RuntimeComposerSendKeyCtrlEnter)
    ];
    public ReactivePropertySlim<AgentComposerSendKeyOption?> ComposerSendKey { get; }
    public IProperty<bool> EnableNotifications => _config.EnableNotifications;
    public IProperty<bool> EnableNotificationSound => _config.EnableNotificationSound;
    public ReactivePropertySlim<string> DefaultModel { get; }
    public ReactivePropertySlim<string> ClaudeCodeExecutablePath { get; }
    public ReactivePropertySlim<string> CodexExecutablePath { get; }
    public ReactivePropertySlim<string> ClaudeCodeStatus { get; }
    public ReactivePropertySlim<string> CodexStatus { get; }
    public ReactivePropertySlim<IReadOnlyList<AgentCustomProviderItem>> CustomProviders { get; }
    public ReactivePropertySlim<IReadOnlyList<AgentProviderPresetItem>> ProviderPresets { get; }
    // The providers this PC can use or the user added; the presets whose CLI is not found yet are in
    // InstallableProviderRows, which the page keeps under adding a provider.
    public ObservableCollection<AgentProviderRow> ProviderRows { get; }
    public ObservableCollection<AgentProviderRow> InstallableProviderRows { get; }
    public ReactivePropertySlim<string> CustomProvidersError { get; }
    public ReactivePropertySlim<string> NewProviderId { get; }
    public ReactivePropertySlim<string> NewProviderName { get; }
    public ReactivePropertySlim<string> NewProviderCommand { get; }
    public ReactivePropertySlim<string> NewProviderArguments { get; }
    public ReactivePropertySlim<string> NewProviderError { get; }
    public ReactiveCommand AddProvider { get; }
    public ReactiveCommand RecheckProviders { get; }
    public ReactivePropertySlim<bool> IsProbing { get; }
    internal Task PendingProbe { get; private set; } = Task.CompletedTask;

    private ReactivePropertySlim<string> BindText(IProperty<string> setting)
    {
        var input = new ReactivePropertySlim<string>(setting.Value ?? "").DisposeWith(_disposables);
        input.Skip(1).Subscribe(value => setting.Value = value ?? "").DisposeWith(_disposables);
        setting.GetObservable().Skip(1).Subscribe(value => input.Value = value ?? "").DisposeWith(_disposables);
        return input;
    }

    private ReactivePropertySlim<TOption?> BindChoice<TOption>(TOption initial, Action<TOption> write)
        where TOption : class
    {
        var choice = new ReactivePropertySlim<TOption?>(initial).DisposeWith(_disposables);
        choice.Skip(1).OfType<TOption>().Subscribe(write).DisposeWith(_disposables);
        return choice;
    }

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnConfigPropertyChanged(sender, args));
            return;
        }
        if (_disposables.IsDisposed)
            return;

        switch (args.PropertyName)
        {
            case nameof(AiAgentConfig.DefaultRuntimeProviderId):
                SelectDefaultProvider();
                break;
            case nameof(AiAgentConfig.DefaultPermissionMode):
                DefaultPermission.Value = ReadDefaultPermission();
                break;
            case nameof(AiAgentConfig.SteerOnSend):
                SendAction.Value = ReadSendAction();
                break;
            case nameof(AiAgentConfig.ComposerSendKey):
                ComposerSendKey.Value = ReadComposerSendKey();
                break;
            case nameof(AiAgentConfig.ClaudeCodeExecutablePath):
            case nameof(AiAgentConfig.CodexExecutablePath):
            case nameof(AiAgentConfig.CustomRuntimeProvidersJson):
                ReloadProviders(updateChoices: args.PropertyName == nameof(AiAgentConfig.CustomRuntimeProvidersJson));
                break;
        }
    }

    // Recheck reads the login shell's PATH again, for a CLI installed since this page probed.
    private void Recheck()
    {
        if (!_probesProviders)
            return;

        _locator.RefreshSearchPath();
        ReloadProviders(updateChoices: false);
        _refreshAgentProviders?.Invoke();
    }

    private void SelectDefaultProvider()
    {
        var choices = ProviderChoices.Value;
        DefaultProvider.Value = choices.FirstOrDefault(option => option.Id == _config.DefaultRuntimeProviderId.Value?.Trim())
            ?? choices[0];
    }

    private AgentRuntimePermissionOption ReadDefaultPermission()
    {
        var mode = AgentRuntimeConfiguration.ParsePermissionMode(_config.DefaultPermissionMode.Value);
        return PermissionChoices.First(option => option.Mode == mode);
    }

    private AgentRuntimeSendOption ReadSendAction() => SendActions.First(option => option.Steer == _config.SteerOnSend.Value);

    private AgentComposerSendKeyOption ReadComposerSendKey() =>
        ComposerSendKeys.FirstOrDefault(option => option.Key == _config.ComposerSendKey.Value) ?? ComposerSendKeys[0];

    private bool TryReadCustomProviders(out IReadOnlyList<AgentCustomProviderConfig?> providers)
    {
        try
        {
            providers = AgentRuntimeConfiguration.ReadCustomProviders(_config.CustomRuntimeProvidersJson.Value);
            CustomProvidersError.Value = "";
            return true;
        }
        catch (JsonException)
        {
            providers = [];
            CustomProvidersError.Value = SettingsStrings.AiAgents_RuntimeInvalidProviders;
            return false;
        }
    }

    private void ReloadProviders(bool updateChoices)
    {
        TryReadCustomProviders(out var customProviders);
        _providers = AgentRuntimeConfiguration.GetProviders(_config, customProviders);
        // A provider added by hand still hides its preset when its command is the preset's.
        var configuredPresets = _providers.Skip(2)
            .Select(provider => AgentProviderPresets.FindForProvider(provider)?.Id)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        _availablePresets = AgentProviderPresets.All
            .Where(preset => !configuredPresets.Contains(preset.Id))
            .ToArray();

        if (updateChoices)
        {
            ProviderChoices.Value = [new("", SettingsStrings.AiAgents_RuntimeAuto),
                .. _providers.Select(provider => new AgentRuntimeProviderOption(provider.Id, provider.DisplayName, provider.Brand))];
            SelectDefaultProvider();
        }

        ApplyProviderLists();
        if (_probesProviders)
        {
            PendingProbe = ProbeProvidersAsync(
                [.. _providers, .. _availablePresets.Select(preset => preset.ToDescriptor())]);
        }
    }

    private async Task ProbeProvidersAsync(IReadOnlyList<AgentProviderDescriptor> providers)
    {
        var cancellation = new CancellationDisposable();
        var ct = cancellation.Token;
        _probe.Disposable = cancellation;
        // A probe again keeps what the last one found until it has news, so the rows neither blink nor change height.
        var checking = new AgentProviderStatus(AgentProviderState.Checking, SettingsStrings.AiAgents_RuntimeChecking);
        SetProviderStatuses(providers, provider => _providerStatuses.GetValueOrDefault(provider.Id) ?? checking);
        IsProbing.Value = true;
        try
        {
            var probes = await Task.Run(() => Task.WhenAll(providers.Select(provider => _locator.ProbeAsync(provider, ct))), ct);
            if (!ct.IsCancellationRequested)
                SetProviderStatuses(probes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                return;
            s_logger.LogWarning(ex, "Could not locate agent runtime executables.");
            var failed = new AgentProviderStatus(AgentProviderState.Failed, SettingsStrings.AiAgents_RuntimeProbeFailed);
            SetProviderStatuses(providers, _ => failed);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsProbing.Value = false;
        }
    }

    private void SetProviderStatuses(IEnumerable<AgentProviderProbeResult> probes)
    {
        AgentProviderProbeResult[] results = probes.ToArray();
        _providerStatuses = results.ToDictionary(probe => probe.Provider.Id, ReadProbeStatus, StringComparer.Ordinal);
        _availableProviders = results.Where(probe => probe.ExecutablePath is not null)
            .Select(probe => probe.Provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        ApplyProviderLists();
    }

    private void SetProviderStatuses(
        IEnumerable<AgentProviderDescriptor> providers, Func<AgentProviderDescriptor, AgentProviderStatus> status)
    {
        _providerStatuses = providers.ToDictionary(provider => provider.Id, status, StringComparer.Ordinal);
        ApplyProviderLists();
    }

    // The row shows the state as a badge, so its detail line keeps only what the badge does not say.
    private static AgentProviderStatus ReadProbeStatus(AgentProviderProbeResult probe)
    {
        string text = FormatProbeStatus(probe);
        if (probe.ExecutablePath is not { } path)
            return new(AgentProviderState.NotFound, text);
        if (probe.IsOutdated)
        {
            return new(AgentProviderState.Outdated, text,
                string.Format(SettingsStrings.AiAgents_RuntimeOutdatedDetail, probe.CliVersion, probe.MinimumVersion, path));
        }
        return new(AgentProviderState.Installed, text, probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : path);
    }

    private static string FormatProbeStatus(AgentProviderProbeResult probe)
    {
        if (probe.ExecutablePath is not { } path)
            return SettingsStrings.AiAgents_RuntimeNotFound;
        if (probe.IsOutdated)
            return string.Format(SettingsStrings.AiAgents_RuntimeOutdated, probe.CliVersion, probe.MinimumVersion, path);
        return probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path);
    }

    private void ApplyProviderLists()
    {
        ClaudeCodeStatus.Value = Status(AgentProviderDescriptor.ClaudeCode.Id);
        CodexStatus.Value = Status(AgentProviderDescriptor.Codex.Id);
        CustomProviders.Value = _providers.Skip(2).Select(provider =>
            new AgentCustomProviderItem(provider.Id, provider.DisplayName, provider.Command,
                provider.Arguments is { Count: > 0 } arguments ? string.Join(Environment.NewLine, arguments) : "",
                Status(provider.Id), provider.Brand))
            .ToArray();
        ProviderPresets.Value = _availablePresets
            .Select(preset => new AgentProviderPresetItem(preset, Status(preset.Id), _availableProviders.Contains(preset.Id)))
            .ToArray();

        List<AgentProviderRow> rows =
        [
            new(AgentProviderRowKind.BuiltIn, AgentProviderDescriptor.ClaudeCode.Id,
                AgentProviderDescriptor.ClaudeCode.DisplayName, AgentProviderBrand.ClaudeCode,
                AgentProviderDescriptor.ClaudeCode.Command, ProviderStatus(AgentProviderDescriptor.ClaudeCode.Id),
                ClaudeCodeExecutablePath,
                AgentDiagnosticClassifier.GetInstallCommand(AgentProviderDescriptor.ClaudeCode)),
            new(AgentProviderRowKind.BuiltIn, AgentProviderDescriptor.Codex.Id,
                AgentProviderDescriptor.Codex.DisplayName, AgentProviderBrand.Codex,
                AgentProviderDescriptor.Codex.Command, ProviderStatus(AgentProviderDescriptor.Codex.Id),
                CodexExecutablePath,
                AgentDiagnosticClassifier.GetInstallCommand(AgentProviderDescriptor.Codex)),
            .. _providers.Skip(2).Select(provider => new AgentProviderRow(
                AgentProviderRowKind.Custom, provider.Id, provider.DisplayName, provider.Brand,
                AgentCommandLine(provider), ProviderStatus(provider.Id),
                installCommand: AgentProviderPresets.FindForProvider(provider)?.InstallCommand)),
            .. ProviderPresets.Value.Select(item => new AgentProviderRow(
                AgentProviderRowKind.Preset, item.Id, item.DisplayName, item.Brand, item.CommandLine,
                ProviderStatus(item.Id), installCommand: item.InstallCommand))
        ];

        // Keep the instances, so a probe updates the rows in place instead of building them again.
        SyncProviderRows(ProviderRows, rows.Where(row => !row.IsInstallable).ToArray());
        SyncProviderRows(InstallableProviderRows, rows.Where(row => row.IsInstallable).ToArray());
    }

    private static void SyncProviderRows(ObservableCollection<AgentProviderRow> target, IReadOnlyList<AgentProviderRow> rows)
    {
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!rows.Any(row => row.Kind == target[i].Kind && row.Id == target[i].Id))
                target.RemoveAt(i);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            AgentProviderRow row = rows[i];
            int existing = IndexOfProviderRow(target, row.Kind, row.Id);
            if (existing < 0)
            {
                target.Insert(i, row);
            }
            else
            {
                if (existing != i)
                    target.Move(existing, i);
                target[i].Update(row);
            }
        }
    }

    private static int IndexOfProviderRow(ObservableCollection<AgentProviderRow> target, AgentProviderRowKind kind, string id)
    {
        for (int i = 0; i < target.Count; i++)
        {
            if (target[i].Kind == kind && target[i].Id == id)
                return i;
        }
        return -1;
    }

    private string Status(string id) => ProviderStatus(id).Text;

    private AgentProviderStatus ProviderStatus(string id) =>
        _providerStatuses.GetValueOrDefault(id) ?? new AgentProviderStatus(AgentProviderState.Checking, "");

    private static string AgentCommandLine(AgentProviderDescriptor provider) =>
        string.Join(' ', (provider.Arguments ?? []).Prepend(provider.Command));

    // Adds a provider in the form Beutl already knows, so setting one up takes a click rather than a command line.
    public void AddProviderPreset(string id)
    {
        if (AgentProviderPresets.Find(id) is not { } preset || !TryReadCustomProviders(out var providers))
            return;
        if (providers.Any(provider => provider is not null
                && (string.Equals(provider.Id?.Trim(), preset.Id, StringComparison.Ordinal)
                    || AgentProviderPresets.FindForProvider(provider.ToDescriptor())?.Id == preset.Id)))
        {
            return;
        }

        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders(
            [.. providers, new AgentCustomProviderConfig(preset.Id, preset.DisplayName, preset.Command, preset.Arguments)]);
    }

    private void AddCustomProvider()
    {
        NewProviderError.Value = "";
        if (!TryReadCustomProviders(out var providers))
            return;

        string? id = NewProviderId.Value?.Trim();
        string? name = NewProviderName.Value?.Trim();
        string? command = NewProviderCommand.Value?.Trim();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(command))
        {
            NewProviderError.Value = SettingsStrings.AiAgents_RuntimeRequiredFields;
            return;
        }
        if (id == AgentProviderDescriptor.ClaudeCode.Id || id == AgentProviderDescriptor.Codex.Id
            || providers.Any(provider => provider?.Id?.Trim() == id))
        {
            NewProviderError.Value = SettingsStrings.AiAgents_RuntimeDuplicateId;
            return;
        }

        var arguments = AgentToolkitMcpServerCommand.ParseArguments(NewProviderArguments.Value ?? "");
        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders(
            [.. providers, new AgentCustomProviderConfig(id, name, command, arguments)]);
        NewProviderId.Value = "";
        NewProviderName.Value = "";
        NewProviderCommand.Value = "";
        NewProviderArguments.Value = "";
    }

    public void RemoveProvider(string id)
    {
        if (!TryReadCustomProviders(out var providers))
            return;
        var remaining = providers.Where(provider => provider?.Id?.Trim() != id).ToArray();
        if (remaining.Length == providers.Count)
            return;

        if (_config.DefaultRuntimeProviderId.Value?.Trim() == id)
            _config.DefaultRuntimeProviderId.Value = "";
        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders(remaining);
    }

    public void Dispose() => _disposables.Dispose();
}

public sealed record AgentRuntimeProviderOption(
    string Id, string DisplayName, AgentProviderBrand Brand = AgentProviderBrand.Acp)
{
    public bool ShowBrandIcon => Id.Length > 0;
}

public sealed record AgentRuntimePermissionOption(AgentPermissionMode Mode, string Label);
public sealed record AgentRuntimeSendOption(bool Steer, string Label);
public sealed record AgentComposerSendKeyOption(AgentComposerSendKey Key, string Label);
public sealed record AgentCustomProviderItem(
    string Id, string DisplayName, string Command, string Arguments, string Status,
    AgentProviderBrand Brand = AgentProviderBrand.Acp)
{
    public string CommandLine
    {
        get
        {
            string[] arguments = Arguments.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return arguments.Length == 0 ? Command : $"{Command} {string.Join(' ', arguments)}";
        }
    }
}

public sealed record AgentProviderPresetItem(AgentProviderPreset Preset, string Status, bool IsAvailable)
{
    public string Id => Preset.Id;
    public string DisplayName => Preset.DisplayName;
    public string CommandLine => string.Join(' ', Preset.Arguments.Prepend(Preset.Command));
    public AgentProviderBrand Brand => Preset.Brand;
    public string InstallCommand => Preset.InstallCommand ?? "";
}

public enum AgentProviderRowKind { BuiltIn, Custom, Preset }

public enum AgentProviderState { Checking, Installed, Outdated, NotFound, Failed }

// What the last probe found: Text is the whole sentence (the built-in statuses), Detail what a row adds to its badge.
public sealed record AgentProviderStatus(AgentProviderState State, string Text, string Detail = "");

// One row in the provider list, whether the provider is built in, added by hand, or still a preset.
public sealed class AgentProviderRow : INotifyPropertyChanged
{
    private static readonly string[] s_derived =
    [
        nameof(StateLabel), nameof(IsInstalled), nameof(IsOutdated), nameof(IsFailed), nameof(HasExecutableOverride),
        nameof(Detail), nameof(HasDetail), nameof(HasInstallCommand)
    ];

    private string _displayName;
    private AgentProviderBrand _brand;
    private string _commandLine;
    private AgentProviderStatus _status;
    private string? _installCommand;

    public AgentProviderRow(
        AgentProviderRowKind kind, string id, string displayName, AgentProviderBrand brand,
        string commandLine, AgentProviderStatus status, ReactivePropertySlim<string>? executablePath = null,
        string? installCommand = null)
    {
        Kind = kind;
        Id = id;
        _displayName = displayName;
        _brand = brand;
        _commandLine = commandLine;
        _status = status;
        _installCommand = installCommand;
        ExecutablePath = executablePath;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AgentProviderRowKind Kind { get; }
    public string Id { get; }
    public string DisplayName { get => _displayName; private set => Set(ref _displayName, value); }
    public AgentProviderBrand Brand { get => _brand; private set => Set(ref _brand, value); }
    public string CommandLine { get => _commandLine; private set => Set(ref _commandLine, value); }
    public AgentProviderState State => _status.State;
    public string Status => _status.Text;
    public string? InstallCommand { get => _installCommand; private set => Set(ref _installCommand, value); }
    public ReactivePropertySlim<string>? ExecutablePath { get; }

    public bool HasPathEditor => ExecutablePath is not null;
    public bool HasExecutableOverride => !string.IsNullOrWhiteSpace(ExecutablePath?.Value);
    public bool IsCustom => Kind == AgentProviderRowKind.Custom;
    public bool IsPreset => Kind == AgentProviderRowKind.Preset;
    public bool IsAvailable => State is AgentProviderState.Installed or AgentProviderState.Outdated;
    public bool IsInstalled => State == AgentProviderState.Installed;
    public bool IsOutdated => State == AgentProviderState.Outdated;
    public bool IsFailed => State == AgentProviderState.Failed;
    // A preset not found on this PC (or not looked for yet) is offered under adding a provider, not in the list.
    public bool IsInstallable => IsPreset && !IsAvailable;

    public string StateLabel => State switch
    {
        AgentProviderState.Installed => SettingsStrings.AiAgents_RuntimeStateInstalled,
        AgentProviderState.Outdated => SettingsStrings.AiAgents_RuntimeStateOutdated,
        AgentProviderState.Failed => SettingsStrings.AiAgents_RuntimeStateFailed,
        // A path the user chose that is not there is not something to install.
        AgentProviderState.NotFound when HasExecutableOverride => SettingsStrings.AiAgents_RuntimeNotFound,
        AgentProviderState.NotFound => SettingsStrings.AiAgents_RuntimeStateNotInstalled,
        _ => SettingsStrings.AiAgents_RuntimeChecking
    };

    // The version and where the CLI is; for one that is missing, the path it was told to use, or the command line of a
    // provider Beutl has no install command for. A missing CLI that can be installed shows that command instead.
    public string Detail => State switch
    {
        AgentProviderState.Installed or AgentProviderState.Outdated => _status.Detail,
        AgentProviderState.NotFound when HasExecutableOverride => ExecutablePath!.Value,
        AgentProviderState.NotFound when !HasInstallCommand => CommandLine,
        _ => ""
    };

    public bool HasDetail => Detail.Length > 0;
    public bool HasInstallCommand => State == AgentProviderState.NotFound && !HasExecutableOverride
                                     && !string.IsNullOrEmpty(InstallCommand);

    public void Update(AgentProviderRow row)
    {
        DisplayName = row.DisplayName;
        Brand = row.Brand;
        CommandLine = row.CommandLine;
        InstallCommand = row.InstallCommand;
        bool stateChanged = _status != row._status;
        _status = row._status;
        if (stateChanged)
        {
            Notify(nameof(State));
            Notify(nameof(Status));
            Notify(nameof(IsAvailable));
        }

        // The override is not a field of the row, so the lines that read it are refreshed on every update.
        foreach (string name in s_derived)
            Notify(name);
    }

    private void Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        Notify(name);
    }

    private void Notify(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

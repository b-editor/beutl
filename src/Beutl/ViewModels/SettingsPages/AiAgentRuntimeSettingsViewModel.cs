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
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class AiAgentRuntimeSettingsViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<AiAgentRuntimeSettingsViewModel>();
    private readonly AiAgentConfig _config;
    private readonly CompositeDisposable _disposables = [];
    private readonly SerialDisposable _probe = new();
    private readonly Action? _refreshAgentProviders;
    private readonly bool _probesProviders;
    private bool _hasProbed;
    private IReadOnlyDictionary<string, AgentProviderStatus> _providerStatuses =
        new Dictionary<string, AgentProviderStatus>();
    private IReadOnlySet<string> _availableProviders = new HashSet<string>();
    private IReadOnlySet<string> _signedOutProviders = new HashSet<string>();
    private IReadOnlyList<AgentProviderDescriptor> _providers = [];
    private IReadOnlyList<AgentProviderPreset> _availablePresets = [];

    // probesProviders is false for the settings of another environment (#5192), whose CLIs are not this PC's: nothing
    // is looked for or started here, and the open Agent tabs are left alone. runtime has the models of the providers.
    internal AiAgentRuntimeSettingsViewModel(
        AiAgentConfig config,
        Action? refreshAgentProviders = null,
        bool probesProviders = true,
        AgentRuntimeManager? runtime = null
    )
    {
        _config = config;
        _refreshAgentProviders = probesProviders ? refreshAgentProviders : null;
        _probesProviders = probesProviders;
        _probe.DisposeWith(_disposables);
        DefaultModel = new AgentDefaultModelViewModel(config, probesProviders ? runtime : null).DisposeWith(
            _disposables
        );
        ClaudeCodeExecutablePath = BindText(config.ClaudeCodeExecutablePath);
        CodexExecutablePath = BindText(config.CodexExecutablePath);
        DefaultPermission = BindChoice(ReadDefaultPermission(), value =>
            config.DefaultPermissionMode.Value = value.Mode.ToString()
        );
        SendAction = BindChoice(ReadSendAction(), value => config.SteerOnSend.Value = value.Steer);
        ComposerSendKey = BindChoice(ReadComposerSendKey(), value => config.ComposerSendKey.Value = value.Key);
        ClaudeCodeStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CodexStatus = new ReactivePropertySlim<string>().DisposeWith(_disposables);
        CustomProviders = new ReactivePropertySlim<IReadOnlyList<AgentCustomProviderItem>>([]).DisposeWith(
            _disposables
        );
        ProviderPresets = new ReactivePropertySlim<IReadOnlyList<AgentProviderPresetItem>>([]).DisposeWith(
            _disposables
        );
        ProviderRows = [];
        InstallableProviderRows = [];
        FoundAgents = new ReactivePropertySlim<IReadOnlySet<string>>(new HashSet<string>()).DisposeWith(_disposables);
        CustomProvidersError = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        NewProvider = new AgentProviderForm();
        AddProvider = new ReactiveCommand().WithSubscribe(AddCustomProvider).DisposeWith(_disposables);
        RecheckProviders = new ReactiveCommand().WithSubscribe(Recheck).DisposeWith(_disposables);
        IsProbing = new ReactivePropertySlim<bool>().DisposeWith(_disposables);

        ReloadProviders();
        config.PropertyChanged += OnConfigPropertyChanged;
        Disposable.Create(() => config.PropertyChanged -= OnConfigPropertyChanged).DisposeWith(_disposables);
    }

    // Finds the CLIs of the providers, and has read the login shell's PATH once it has looked for one.
    internal AgentBinaryLocator Locator { get; } = new();
    internal IReadOnlyList<AgentPermissionChoiceItem> PermissionChoices { get; } =
        AgentPermissionChoiceItem.CreateAll();
    internal ReactivePropertySlim<AgentPermissionChoiceItem?> DefaultPermission { get; }

    // The provider, the model and the reasoning effort of new threads.
    internal AgentDefaultModelViewModel DefaultModel { get; }
    public IReadOnlyList<AgentRuntimeSendOption> SendActions { get; } =
    [
        new(false, AgentStrings.QueueMessage, SettingsStrings.AiAgents_SendWhileRunning_Queue),
        new(true, AgentStrings.SteerNow, SettingsStrings.AiAgents_SendWhileRunning_Steer),
    ];
    public ReactivePropertySlim<AgentRuntimeSendOption?> SendAction { get; }
    public IReadOnlyList<AgentComposerSendKeyOption> ComposerSendKeys { get; } =
    [
        new(
            AgentComposerSendKey.Enter,
            SettingsStrings.AiAgents_RuntimeComposerSendKeyEnter,
            SettingsStrings.AiAgents_SendKey_EnterDescription
        ),
        new(
            AgentComposerSendKey.CtrlEnter,
            OperatingSystem.IsMacOS()
                ? SettingsStrings.AiAgents_RuntimeComposerSendKeyCommandEnter
                : SettingsStrings.AiAgents_RuntimeComposerSendKeyCtrlEnter,
            SettingsStrings.AiAgents_SendKey_CommandDescription
        ),
    ];
    public ReactivePropertySlim<AgentComposerSendKeyOption?> ComposerSendKey { get; }
    public IProperty<bool> SuggestNextMessage => _config.SuggestNextMessage;
    public IProperty<bool> EnableNotifications => _config.EnableNotifications;
    public IProperty<bool> EnableNotificationSound => _config.EnableNotificationSound;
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

    // The agents whose CLI is on this PC, by the ID of their provider or preset, whatever ID the user's own provider has.
    public ReactivePropertySlim<IReadOnlySet<string>> FoundAgents { get; }
    public ReactivePropertySlim<string> CustomProvidersError { get; }
    public AgentProviderForm NewProvider { get; }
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
                ReloadProviders();
                break;
        }
    }

    // Recheck reads the login shell's PATH again, for a CLI installed since this page probed.
    private void Recheck()
    {
        if (!_probesProviders)
            return;

        Locator.RefreshSearchPath();
        ReloadProviders();
        _refreshAgentProviders?.Invoke();
    }

    private AgentPermissionChoiceItem ReadDefaultPermission()
    {
        var mode = AgentRuntimeConfiguration.ParsePermissionMode(_config.DefaultPermissionMode.Value);
        return PermissionChoices.First(option => option.Mode == mode);
    }

    private AgentRuntimeSendOption ReadSendAction() =>
        SendActions.First(option => option.Steer == _config.SteerOnSend.Value);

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

    private void ReloadProviders()
    {
        TryReadCustomProviders(out var customProviders);
        _providers = AgentRuntimeConfiguration.GetProviders(_config, customProviders);
        // A provider added by hand still hides its preset when its command is the preset's.
        _availablePresets = AgentProviderPresets.Unconfigured(_providers.Skip(2));

        ApplyProviderLists();
        if (!_hasProbed)
        {
            _ = DefaultModel.SetProvidersAsync(
                [.. _providers.Select(provider => new AgentProviderChoice(provider, false, null, null))],
                isProbed: false
            );
        }

        if (_probesProviders)
        {
            PendingProbe = ProbeProvidersAsync([
                .. _providers,
                .. _availablePresets.Select(preset => preset.ToDescriptor()),
            ]);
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
            var probes = await Task.Run(
                () => Task.WhenAll(providers.Select(provider => Locator.ProbeAsync(provider, ct))),
                ct
            );
            if (ct.IsCancellationRequested)
                return;

            SetProviderStatuses(probes);
            // The CLIs are started again for this, so the rows do not wait for it, and keep the last answer until then.
            var signedOut = await Task.Run(() => FindSignedOutAsync(probes, ct), ct);
            if (!ct.IsCancellationRequested && !signedOut.SetEquals(_signedOutProviders))
            {
                _signedOutProviders = signedOut;
                SetProviderStatuses(probes);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                return;
            s_logger.LogWarning(ex, "Could not locate agent runtime executables.");
            var failed = new AgentProviderStatus(
                AgentProviderState.Failed,
                SettingsStrings.AiAgents_RuntimeProbeFailed
            );
            SetProviderStatuses(providers, _ => failed);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsProbing.Value = false;
        }
    }

    // Only the built-in CLIs say whether they are signed in. One too old to run is updated first.
    private async Task<IReadOnlySet<string>> FindSignedOutAsync(
        IEnumerable<AgentProviderProbeResult> probes,
        CancellationToken ct
    )
    {
        (string Id, bool? IsSignedIn)[] answers = await Task.WhenAll(
            probes
                .Where(probe => probe is { IsAvailable: true, IsOutdated: false })
                .Select(async probe =>
                    (probe.Provider.Id, await Locator.CheckAuthenticationAsync(probe, ct).ConfigureAwait(false))
                )
        );
        return answers
            .Where(answer => answer.IsSignedIn == false)
            .Select(answer => answer.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    private void SetProviderStatuses(IReadOnlyList<AgentProviderProbeResult> probes)
    {
        _hasProbed = true;
        _providerStatuses = probes.ToDictionary(probe => probe.Provider.Id, ReadProbeStatus, StringComparer.Ordinal);
        _availableProviders = probes
            .Where(probe => probe.ExecutablePath is not null)
            .Select(probe => probe.Provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        ApplyProviderLists();
        FoundAgents.Value = probes
            .Where(probe => probe.ExecutablePath is not null)
            .Select(probe => AgentProviderPresets.FindForProvider(probe.Provider)?.Id ?? probe.Provider.Id)
            .ToHashSet(StringComparer.Ordinal);
        Dictionary<string, AgentProviderProbeResult> byId = probes.ToDictionary(
            probe => probe.Provider.Id,
            StringComparer.Ordinal
        );
        _ = DefaultModel.SetProvidersAsync(
            [
                .. _providers
                    .Where(provider => byId.ContainsKey(provider.Id))
                    .Select(provider => new AgentProviderChoice(
                        provider,
                        byId[provider.Id].IsAvailable,
                        byId[provider.Id].CliVersion,
                        AgentDiagnosticClassifier.FromProbe(byId[provider.Id])
                    )),
            ],
            isProbed: true
        );
    }

    private void SetProviderStatuses(
        IEnumerable<AgentProviderDescriptor> providers,
        Func<AgentProviderDescriptor, AgentProviderStatus> status
    )
    {
        _providerStatuses = providers.ToDictionary(provider => provider.Id, status, StringComparer.Ordinal);
        ApplyProviderLists();
    }

    // The row shows the state as a badge, so its detail line keeps only what the badge does not say. A state the user
    // ends in a terminal comes with the command for it.
    private AgentProviderStatus ReadProbeStatus(AgentProviderProbeResult probe)
    {
        string text = FormatProbeStatus(probe);
        if (probe.ExecutablePath is not { } path)
            return new(AgentProviderState.NotFound, text);
        if (probe.IsOutdated)
        {
            return new(
                AgentProviderState.Outdated,
                text,
                string.Format(
                    SettingsStrings.AiAgents_RuntimeOutdatedDetail,
                    probe.CliVersion,
                    probe.MinimumVersion,
                    path
                ),
                AgentDiagnosticClassifier.FromProbe(probe)?.Command
            );
        }

        string detail = probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : path;
        return _signedOutProviders.Contains(probe.Provider.Id)
            ? new(
                AgentProviderState.SignInRequired,
                text,
                detail,
                AgentDiagnosticClassifier.FromFailure("", probe.Provider, AgentDiagnosticKind.AuthRequired).Command
            )
            : new(AgentProviderState.Installed, text, detail);
    }

    private static string FormatProbeStatus(AgentProviderProbeResult probe)
    {
        if (probe.ExecutablePath is not { } path)
            return SettingsStrings.AiAgents_RuntimeNotFound;
        if (probe.IsOutdated)
            return string.Format(
                SettingsStrings.AiAgents_RuntimeOutdated,
                probe.CliVersion,
                probe.MinimumVersion,
                path
            );
        return probe.CliVersion is { } version
            ? string.Format(SettingsStrings.AiAgents_RuntimeAvailableVersion, version, path)
            : string.Format(SettingsStrings.AiAgents_RuntimeAvailable, path);
    }

    private void ApplyProviderLists()
    {
        ClaudeCodeStatus.Value = Status(AgentProviderDescriptor.ClaudeCode.Id);
        CodexStatus.Value = Status(AgentProviderDescriptor.Codex.Id);
        CustomProviders.Value = _providers
            .Skip(2)
            .Select(provider => new AgentCustomProviderItem(
                provider.Id,
                provider.DisplayName,
                provider.Command,
                provider.Arguments is { Count: > 0 } arguments ? string.Join(Environment.NewLine, arguments) : "",
                Status(provider.Id),
                provider.Brand
            ))
            .ToArray();
        ProviderPresets.Value = _availablePresets
            .Select(preset => new AgentProviderPresetItem(
                preset,
                Status(preset.Id),
                _availableProviders.Contains(preset.Id)
            ))
            .ToArray();

        List<AgentProviderRow> rows =
        [
            // The built-in rows use the static descriptors: in _providers their command is the path override.
            Row(AgentProviderRowKind.BuiltIn, AgentProviderDescriptor.ClaudeCode, ClaudeCodeExecutablePath),
            Row(AgentProviderRowKind.BuiltIn, AgentProviderDescriptor.Codex, CodexExecutablePath),
            .. _providers.Skip(2).Select(provider => Row(AgentProviderRowKind.Custom, provider)),
            .. ProviderPresets.Value.Select(item => new AgentProviderRow(
                AgentProviderRowKind.Preset,
                item.Id,
                item.DisplayName,
                item.Brand,
                item.CommandLine,
                ProviderStatus(item.Id),
                installCommand: item.InstallCommand
            )),
        ];

        // Keep the instances, so a probe updates the rows in place instead of building them again.
        SyncProviderRows(ProviderRows, rows.Where(row => !row.IsInstallable).ToArray());
        SyncProviderRows(InstallableProviderRows, rows.Where(row => row.IsInstallable).ToArray());

        AgentProviderRow Row(
            AgentProviderRowKind kind,
            AgentProviderDescriptor provider,
            ReactivePropertySlim<string>? path = null
        ) =>
            new(
                kind,
                provider.Id,
                provider.DisplayName,
                provider.Brand,
                CommandLineOf(provider.Command, provider.Arguments),
                ProviderStatus(provider.Id),
                path,
                AgentDiagnosticClassifier.GetInstallCommand(provider)
            );
    }

    private static void SyncProviderRows(
        ObservableCollection<AgentProviderRow> target,
        IReadOnlyList<AgentProviderRow> rows
    )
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

    private static int IndexOfProviderRow(
        ObservableCollection<AgentProviderRow> target,
        AgentProviderRowKind kind,
        string id
    )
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

    internal static string CommandLineOf(string command, IReadOnlyList<string>? arguments) =>
        string.Join(' ', (arguments ?? []).Prepend(command));

    // Adds a provider in the form Beutl already knows, so setting one up takes a click rather than a command line.
    public void AddProviderPreset(string id)
    {
        if (AgentProviderPresets.Find(id) is not { } preset || !TryReadCustomProviders(out var providers))
            return;
        if (
            providers.Any(provider =>
                provider is not null
                && (
                    string.Equals(provider.Id?.Trim(), preset.Id, StringComparison.Ordinal)
                    || AgentProviderPresets.FindForProvider(provider.ToDescriptor())?.Id == preset.Id
                )
            )
        )
        {
            return;
        }

        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders([
            .. providers,
            new AgentCustomProviderConfig(preset.Id, preset.DisplayName, preset.Command, preset.Arguments),
        ]);
    }

    private void AddCustomProvider()
    {
        if (
            !TryReadCustomProviders(out var providers)
            || !NewProvider.TryRead(out string name, out string command, out string[] arguments)
        )
            return;

        string id = CreateProviderId(
            name,
            command,
            providers.Select(provider => provider?.Id?.Trim()).OfType<string>()
        );
        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders([
            .. providers,
            new AgentCustomProviderConfig(id, name, command, arguments),
        ]);
        NewProvider.Clear();
    }

    // The ID that threads keep of their provider. It is made from the name once and stays when the name changes. A
    // preset's ID stands for the preset, so only its own command gets it.
    private static string CreateProviderId(string name, string command, IEnumerable<string> taken)
    {
        var used = new HashSet<string>(taken, StringComparer.Ordinal)
        {
            AgentProviderDescriptor.ClaudeCode.Id,
            AgentProviderDescriptor.Codex.Id,
        };
        used.UnionWith(
            AgentProviderPresets
                .All.Where(preset => AgentProviderPresets.ResolveBrand(null, command) != preset.Brand)
                .Select(preset => preset.Id)
        );

        string slug =
            Slug(name) is { Length: > 0 } fromName ? fromName
            : Slug(Path.GetFileNameWithoutExtension(command)) is { Length: > 0 } fromCommand ? fromCommand
            : "agent";
        string id = slug;
        for (int number = 2; used.Contains(id); number++)
            id = $"{slug}-{number}";
        return id;

        static string Slug(string text) =>
            string.Join(
                '-',
                text.ToLowerInvariant()
                    .Split(
                        [.. text.ToLowerInvariant().Where(c => !char.IsAsciiLetterOrDigit(c))],
                        StringSplitOptions.RemoveEmptyEntries
                    )
            );
    }

    // Opens the form in the row of a provider that was added, with what it was added with.
    public void EditProvider(AgentProviderRow row)
    {
        if (
            TryReadCustomProviders(out var providers)
            && providers.FirstOrDefault(provider => provider?.Id?.Trim() == row.Id) is { } provider
        )
            row.BeginEdit(provider.DisplayName, provider.Command, provider.Arguments);
    }

    public void SaveProvider(AgentProviderRow row)
    {
        if (
            row.Form is not { } form
            || !TryReadCustomProviders(out var providers)
            || !form.TryRead(out string name, out string command, out string[] arguments)
        )
        {
            return;
        }

        row.EndEdit();
        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders(
            providers.Select(provider =>
                provider?.Id?.Trim() == row.Id
                    ? provider with
                    {
                        DisplayName = name,
                        Command = command,
                        Arguments = arguments,
                    }
                    : provider
            )
        );
    }

    public void RemoveProvider(string id)
    {
        if (!TryReadCustomProviders(out var providers))
            return;
        var remaining = providers.Where(provider => provider?.Id?.Trim() != id).ToArray();
        if (remaining.Length == providers.Count)
            return;

        if (_config.DefaultRuntimeProviderId.Value?.Trim() == id)
        {
            // The model was one of that provider's.
            _config.DefaultRuntimeProviderId.Value = "";
            _config.DefaultModel.Value = "";
            _config.DefaultReasoningEffort.Value = "";
        }
        _config.CustomRuntimeProvidersJson.Value = AgentRuntimeConfiguration.WriteCustomProviders(remaining);
    }

    public void Dispose() => _disposables.Dispose();
}

public sealed record AgentRuntimeSendOption(bool Steer, string Label, string Description);

public sealed record AgentComposerSendKeyOption(AgentComposerSendKey Key, string Label, string Description);

public sealed record AgentCustomProviderItem(
    string Id,
    string DisplayName,
    string Command,
    string Arguments,
    string Status,
    AgentProviderBrand Brand = AgentProviderBrand.Acp
);

public sealed record AgentProviderPresetItem(AgentProviderPreset Preset, string Status, bool IsAvailable)
{
    public string Id => Preset.Id;
    public string DisplayName => Preset.DisplayName;
    public string CommandLine => AiAgentRuntimeSettingsViewModel.CommandLineOf(Preset.Command, Preset.Arguments);
    public AgentProviderBrand Brand => Preset.Brand;
    public string InstallCommand => Preset.InstallCommand ?? "";
}

public enum AgentProviderRowKind
{
    BuiltIn,
    Custom,
    Preset,
}

public enum AgentProviderState
{
    Checking,
    Installed,
    SignInRequired,
    Outdated,
    NotFound,
    Failed,
}

// What the last probe found: Text is the whole sentence (the built-in statuses), Detail what a row adds to its badge, and
// Command what to run in a terminal about it.
public sealed record AgentProviderStatus(
    AgentProviderState State,
    string Text,
    string Detail = "",
    string? Command = null
);

// The fields of a provider that is started by a command, to add one or to change one that was added.
public sealed class AgentProviderForm
{
    public ReactivePropertySlim<string> Name { get; } = new("");
    public ReactivePropertySlim<string> Command { get; } = new("");

    // One to a line.
    public ReactivePropertySlim<string> Arguments { get; } = new("");
    public ReactivePropertySlim<string> Error { get; } = new("");

    // A provider without a name goes by its command's.
    public bool TryRead(out string name, out string command, out string[] arguments)
    {
        command = Command.Value?.Trim() ?? "";
        name = Name.Value?.Trim() is { Length: > 0 } text ? text : Path.GetFileNameWithoutExtension(command);
        arguments = AgentToolkitMcpServerCommand.ParseArguments(Arguments.Value ?? "");
        Error.Value = command.Length == 0 ? SettingsStrings.AiAgents_RuntimeRequiredFields : "";
        return command.Length > 0;
    }

    public void Clear() => Name.Value = Command.Value = Arguments.Value = Error.Value = "";
}

// One row in the provider list, whether the provider is built in, added by hand, or still a preset.
public sealed class AgentProviderRow : INotifyPropertyChanged
{
    private static readonly string[] s_derived =
    [
        nameof(StateLabel),
        nameof(IsInstalled),
        nameof(NeedsAction),
        nameof(IsFailed),
        nameof(HasExecutableOverride),
        nameof(Detail),
        nameof(ShortDetail),
        nameof(HasDetail),
        nameof(HasInstallCommand),
        nameof(TerminalCommand),
        nameof(HasTerminalCommand),
    ];

    private string _displayName;
    private AgentProviderBrand _brand;
    private string _commandLine;
    private AgentProviderStatus _status;
    private string? _installCommand;
    private AgentProviderForm? _form;

    public AgentProviderRow(
        AgentProviderRowKind kind,
        string id,
        string displayName,
        AgentProviderBrand brand,
        string commandLine,
        AgentProviderStatus status,
        ReactivePropertySlim<string>? executablePath = null,
        string? installCommand = null
    )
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
    public string DisplayName
    {
        get => _displayName;
        private set => Set(ref _displayName, value);
    }
    public AgentProviderBrand Brand
    {
        get => _brand;
        private set => Set(ref _brand, value);
    }
    public string CommandLine
    {
        get => _commandLine;
        private set => Set(ref _commandLine, value);
    }
    public AgentProviderState State => _status.State;
    public string Status => _status.Text;
    public string? InstallCommand
    {
        get => _installCommand;
        private set => Set(ref _installCommand, value);
    }
    public ReactivePropertySlim<string>? ExecutablePath { get; }

    public bool HasPathEditor => ExecutablePath is not null;
    public bool HasExecutableOverride => !string.IsNullOrWhiteSpace(ExecutablePath?.Value);
    public bool IsCustom => Kind == AgentProviderRowKind.Custom;
    public bool IsPreset => Kind == AgentProviderRowKind.Preset;
    public bool IsAvailable =>
        State is AgentProviderState.Installed or AgentProviderState.SignInRequired or AgentProviderState.Outdated;
    public bool IsInstalled => State == AgentProviderState.Installed;
    public bool NeedsAction => State is AgentProviderState.SignInRequired or AgentProviderState.Outdated;
    public bool IsFailed => State == AgentProviderState.Failed;

    // A preset not found on this PC (or not looked for yet) is offered under adding a provider, not in the list.
    public bool IsInstallable => IsPreset && !IsAvailable;

    public string StateLabel =>
        State switch
        {
            AgentProviderState.Installed => AgentStrings.ProviderAvailable,
            AgentProviderState.SignInRequired => SettingsStrings.AiAgents_RuntimeStateSignIn,
            AgentProviderState.Outdated => SettingsStrings.AiAgents_RuntimeStateOutdated,
            AgentProviderState.Failed => SettingsStrings.AiAgents_RuntimeStateFailed,
            // A path the user chose that is not there is not something to install.
            AgentProviderState.NotFound when HasExecutableOverride => SettingsStrings.AiAgents_RuntimeNotFound,
            AgentProviderState.NotFound => SettingsStrings.AiAgents_RuntimeStateNotInstalled,
            _ => SettingsStrings.AiAgents_RuntimeChecking,
        };

    // The version and where the CLI is; for one that is missing, the path it was told to use, or the command line of a
    // provider Beutl has no install command for. A missing CLI that can be installed shows that command instead.
    public string Detail =>
        State switch
        {
            _ when IsPreset && IsAvailable => string.Format(
                SettingsStrings.AiAgents_FoundOnThisComputer,
                _status.Detail
            ),
            AgentProviderState.Installed or AgentProviderState.SignInRequired or AgentProviderState.Outdated =>
                _status.Detail,
            AgentProviderState.NotFound when HasExecutableOverride => ExecutablePath!.Value,
            AgentProviderState.NotFound when !HasInstallCommand => CommandLine,
            _ => "",
        };

    // With the user's folder as "~", so that the end of the path, which tells one CLI from another, is not cut off.
    public string ShortDetail => HomePathDisplay.Shorten(Detail);

    public bool HasDetail => Detail.Length > 0;
    public bool HasInstallCommand =>
        State == AgentProviderState.NotFound && !HasExecutableOverride && !string.IsNullOrEmpty(InstallCommand);

    // What to run in a terminal to get the CLI ready: install it, update it or sign in.
    public string TerminalCommand => (HasInstallCommand ? InstallCommand : _status.Command) ?? "";
    public bool HasTerminalCommand => TerminalCommand.Length > 0;

    // The fields of the provider while it is edited in its row.
    public AgentProviderForm? Form
    {
        get => _form;
        private set
        {
            Set(ref _form, value);
            Notify(nameof(IsEditing));
        }
    }
    public bool IsEditing => Form is not null;

    internal void BeginEdit(string name, string command, IReadOnlyList<string>? arguments)
    {
        var form = new AgentProviderForm();
        form.Name.Value = name;
        form.Command.Value = command;
        form.Arguments.Value = string.Join(Environment.NewLine, arguments ?? []);
        Form = form;
    }

    public void EndEdit() => Form = null;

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

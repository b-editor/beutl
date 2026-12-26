using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Configuration;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// The model new threads start with, chosen in the settings: a provider, one of its models and a reasoning effort, set
// together because a model of one provider means nothing to another. With none of them set, a thread starts with the
// first provider found on this PC and that provider's own default.
internal sealed class AgentDefaultModelViewModel : AgentBindable, IAgentModelPicker, IDisposable
{
    private readonly AiAgentConfig _config;
    private readonly AgentRuntimeManager? _runtime;
    private readonly Dictionary<string, IReadOnlyList<AgentModelDescriptor>> _catalogs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refreshedCatalogs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<AgentProviderChoice> _providers = [];
    private bool _isProbed;
    private string? _browsedId;
    private bool _showsSecondary;

    // Without a runtime, the models are the ones built in.
    public AgentDefaultModelViewModel(AiAgentConfig config, AgentRuntimeManager? runtime)
    {
        _config = config;
        _runtime = runtime;
        config.PropertyChanged += OnConfigPropertyChanged;
    }

    private string? ModelId => Read(_config.DefaultModel.Value);
    private string? Effort => Read(_config.DefaultReasoningEffort.Value);

    private AgentProviderChoice? ChosenProvider =>
        Read(_config.DefaultRuntimeProviderId.Value) is { } id
            ? _providers.FirstOrDefault(provider => provider.Descriptor.Id == id)
            : null;

    private AgentProviderChoice? CurrentProvider =>
        ChosenProvider ?? _providers.FirstOrDefault(provider => provider.IsAvailable) ?? _providers.FirstOrDefault();

    public bool IsProviderAutomatic => ChosenProvider is null;
    public bool IsAutomatic => IsProviderAutomatic && ModelId is null && Effort is null;
    public AgentProviderBrand Brand => ChosenProvider?.Descriptor.Brand ?? AgentProviderBrand.Acp;

    // A provider's own default can change, so it goes by the provider's name.
    public string Label =>
        ModelId is { } id
            ? (CurrentProvider is { } provider ? AgentModelPickerRows.Find(Catalog(provider), id)?.ShortName : null)
                ?? id
            : ChosenProvider?.Name ?? SettingsStrings.AiAgents_RuntimeAuto;

    public string? ReasoningEffortLabel => Effort is { } effort ? AgentModelPickerRows.EffortLabel(effort) : null;

    // Says what an open choice comes to on this PC now.
    public string Description =>
        !IsAutomatic || !_isProbed ? SettingsStrings.AiAgents_DefaultModel_Description
        : CurrentProvider is { IsAvailable: true } provider
            ? string.Format(CultureInfo.CurrentCulture, SettingsStrings.AiAgents_DefaultModel_Automatic, provider.Name)
        : SettingsStrings.AiAgents_DefaultModel_NoProvider;

    public IReadOnlyList<AgentModelProviderRow> ModelProviders
    {
        get;
        private set => Set(ref field, value);
    } = [];
    public IReadOnlyList<AgentProviderPreset> SetupProviders => [];
    public bool HasSetupProviders => false;
    public bool LeadsToSetup => false;
    public IReadOnlyList<AgentModelRow> ModelRows
    {
        get;
        private set => Set(ref field, value);
    } = [];
    public AgentModelRow? SelectedModelRow
    {
        get;
        private set => Set(ref field, value);
    }
    public bool ShowMoreModels
    {
        get;
        private set => Set(ref field, value);
    }
    public IReadOnlyList<AgentEffortRow> ModelEfforts
    {
        get;
        private set => Set(ref field, value);
    } = [];
    public AgentEffortRow? SelectedEffortRow
    {
        get;
        private set => Set(ref field, value);
    }
    public string EffortHint =>
        IsAutomatic ? SettingsStrings.AiAgents_DefaultModel_EffortHint : AgentStrings.EffortUnavailable;

    public string? ModelSearch
    {
        get;
        set
        {
            if (Set(ref field, value))
                RefreshModelRows();
        }
    }

    // The providers that are set up, and once isProbed, whether each was found on this PC. The models each reported last
    // show until its CLI is asked.
    public async Task SetProvidersAsync(IReadOnlyList<AgentProviderChoice> providers, bool isProbed)
    {
        // An edited command can reach another CLI, which is asked for its own models.
        foreach (
            string id in _providers
                .Select(provider => provider.Descriptor)
                .Where(known => !providers.Any(provider => IsSameCommand(provider.Descriptor, known)))
                .Select(known => known.Id)
        )
        {
            _refreshedCatalogs.Remove(id);
            _catalogs.Remove(id);
        }

        _providers = providers;
        _isProbed = isProbed;
        Refresh();
        if (_runtime is null)
            return;

        try
        {
            foreach (
                AgentProviderChoice provider in providers.Where(provider =>
                    !_refreshedCatalogs.Contains(provider.Descriptor.Id)
                )
            )
            {
                IReadOnlyList<AgentModelDescriptor> known = await _runtime.GetKnownModelsAsync(
                    provider.Descriptor,
                    _lifetime.Token
                );
                if (!_refreshedCatalogs.Contains(provider.Descriptor.Id))
                    _catalogs[provider.Descriptor.Id] = known;
            }

            Refresh();
        }
        catch (OperationCanceledException) { }
    }

    public Task OpenAsync()
    {
        _browsedId = null;
        _showsSecondary = false;
        ModelSearch = null;
        Refresh();
        return RefreshCatalogAsync(CurrentProvider);
    }

    public Task BrowseModelsAsync(AgentProviderChoice provider)
    {
        _browsedId = provider.Descriptor.Id;
        _showsSecondary = false;
        Refresh();
        return RefreshCatalogAsync(provider);
    }

    public void ExpandModelList()
    {
        _showsSecondary = true;
        RefreshModelRows();
    }

    public Task ChooseModelAsync(AgentModelRow row)
    {
        if (!row.IsSelected)
        {
            _config.DefaultRuntimeProviderId.Value = row.IsAutomatic ? "" : row.Provider.Descriptor.Id;
            _config.DefaultModel.Value = row.Model.Id;
            _config.DefaultReasoningEffort.Value = "";
        }

        return Task.CompletedTask;
    }

    public Task ChooseEffortAsync(AgentEffortRow row)
    {
        _config.DefaultReasoningEffort.Value = row.Value ?? "";
        return Task.CompletedTask;
    }

    // The settings are where the picker already is.
    public Task OpenAiAgentSettingsAsync(Window owner) => Task.CompletedTask;

    public void Dispose()
    {
        _config.PropertyChanged -= OnConfigPropertyChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private static bool IsSameCommand(AgentProviderDescriptor first, AgentProviderDescriptor second) =>
        first.Id == second.Id
        && first.Command == second.Command
        && (first.Arguments ?? []).SequenceEqual(second.Arguments ?? []);

    private static string? Read(string? setting) => string.IsNullOrWhiteSpace(setting) ? null : setting.Trim();

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (
            args.PropertyName
            is not (
                nameof(AiAgentConfig.DefaultRuntimeProviderId)
                or nameof(AiAgentConfig.DefaultModel)
                or nameof(AiAgentConfig.DefaultReasoningEffort)
            )
        )
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }

    // Asks the provider's CLI for its models, once while the settings are open. Without an answer the known ones stay.
    private async Task RefreshCatalogAsync(AgentProviderChoice? provider)
    {
        if (
            _runtime is null
            || provider is not { IsAvailable: true }
            || !_refreshedCatalogs.Add(provider.Descriptor.Id)
        )
            return;

        string id = provider.Descriptor.Id;
        try
        {
            // Beutl's own folder, where no project's settings of the CLI have a say.
            if (
                await _runtime.ListModelsAsync(
                    BeutlEnvironment.GetHomeDirectoryPath(),
                    provider.Descriptor,
                    null,
                    _lifetime.Token
                ) is
                { } models
            )
            {
                _catalogs[id] = models;
                Refresh();
            }
            else
            {
                _refreshedCatalogs.Remove(id);
            }
        }
        catch (OperationCanceledException) { }
    }

    private IReadOnlyList<AgentModelDescriptor> Catalog(AgentProviderChoice provider) =>
        _catalogs.GetValueOrDefault(provider.Descriptor.Id) ?? AgentModelCatalog.GetFallback(provider.Descriptor);

    private void Refresh()
    {
        if (_lifetime.IsCancellationRequested)
            return;

        Notify(
            nameof(IsProviderAutomatic),
            nameof(IsAutomatic),
            nameof(Brand),
            nameof(Label),
            nameof(ReasoningEffortLabel),
            nameof(Description),
            nameof(EffortHint)
        );
        AgentProviderChoice? provider = CurrentProvider;
        ModelProviders = AgentModelPickerRows.CreateProviders(_providers, _browsedId ?? provider?.Descriptor.Id);
        // The effort belongs to a model, and an open choice has none yet.
        ModelEfforts =
            IsAutomatic || provider is null
                ? []
                : AgentModelPickerRows.CreateEfforts(AgentModelPickerRows.Find(Catalog(provider), ModelId), Effort);
        SelectedEffortRow = ModelEfforts.FirstOrDefault(row => row.IsSelected);
        RefreshModelRows();
    }

    private void RefreshModelRows()
    {
        AgentProviderChoice? provider = _providers.FirstOrDefault(item => item.Descriptor.Id == _browsedId)
            ?? CurrentProvider;
        (IReadOnlyList<AgentModelRow> rows, bool hasMore) = AgentModelPickerRows.CreateModels(
            provider,
            provider is null ? [] : Catalog(provider),
            ModelSearch,
            _showsSecondary,
            model => new AgentModelRow(provider!, model, IsChosen(provider!, model), CanSelect: true)
        );
        if (provider is not null && string.IsNullOrWhiteSpace(ModelSearch))
        {
            var open = new AgentModelDescriptor(
                "",
                SettingsStrings.AiAgents_RuntimeAuto,
                "",
                provider.Descriptor.Id,
                []
            );
            rows = [new AgentModelRow(provider, open, IsAutomatic, CanSelect: true, IsAutomatic: true), .. rows];
        }

        ModelRows = rows;
        ShowMoreModels = hasMore;
        SelectedModelRow = rows.FirstOrDefault(row => row.IsSelected);
    }

    private bool IsChosen(AgentProviderChoice provider, AgentModelDescriptor model) =>
        !IsAutomatic
        && provider.Descriptor.Id == CurrentProvider?.Descriptor.Id
        && (model.Id == (ModelId ?? "") || (ModelId is { } id && id == model.ResolvedModelId));
}

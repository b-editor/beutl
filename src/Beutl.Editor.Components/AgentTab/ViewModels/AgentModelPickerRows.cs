using Beutl.Agents;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// Builds the rows of a model picker, the same for the Agent tab and the settings.
internal static class AgentModelPickerRows
{
    public static AgentModelProviderRow[] CreateProviders(
        IEnumerable<AgentProviderChoice> providers,
        string? browsedId
    ) =>
        [
            .. providers
                .OrderBy(provider =>
                    provider.Descriptor.Kind switch
                    {
                        AgentProviderKind.Codex => 0,
                        AgentProviderKind.ClaudeCode => 1,
                        _ => 2,
                    }
                )
                .Select(provider => new AgentModelProviderRow(provider, provider.Descriptor.Id == browsedId)),
        ];

    // effort is null for the model's own default.
    public static IReadOnlyList<AgentEffortRow> CreateEfforts(AgentModelDescriptor? model, string? effort)
    {
        string? preferred = model?.DefaultReasoningEffort;
        var rows = (model?.ReasoningEfforts ?? [])
            .Where(level => !string.IsNullOrWhiteSpace(level))
            .Distinct(StringComparer.Ordinal)
            .Select(level => new AgentEffortRow(
                level == preferred ? null : level,
                EffortLabel(level),
                level == preferred,
                level == (effort ?? preferred)
            ))
            .ToList();
        if (rows.Count > 0 && !rows.Any(row => row.IsDefault))
            rows.Insert(0, new AgentEffortRow(null, AgentStrings.EffortDefault, true, effort is null));
        return rows;
    }

    // The provider's models that match the search, and its default. HasMore says whether secondary models were left out.
    // A search that matches none offers its text as a model.
    public static (IReadOnlyList<AgentModelRow> Rows, bool HasMore) CreateModels(
        AgentProviderChoice? provider,
        IReadOnlyList<AgentModelDescriptor> catalog,
        string? search,
        bool showsSecondary,
        Func<AgentModelDescriptor, AgentModelRow> createRow
    )
    {
        if (provider is null)
            return ([], false);

        string id = provider.Descriptor.Id;
        string text = search?.Trim() ?? "";
        List<AgentModelDescriptor> candidates =
        [
            .. catalog.Where(model => model.Id != "default" || !model.IsProviderDefault),
        ];
        candidates.Add(
            new AgentModelDescriptor(
                "",
                AgentStrings.ModelProviderDefault,
                "",
                id,
                [],
                IsSecondary: candidates.Count >= 4
            )
        );

        SearchWords words = SearchWords.Parse(text);
        AgentModelDescriptor[] matched =
        [
            .. candidates.Where(model =>
                words.Match(model.Id, model.DisplayName, model.ShortName, model.ResolvedModelId)
            ),
        ];
        if (matched.Length == 0 && text.Length > 0)
            matched = [new AgentModelDescriptor(text, string.Format(AgentStrings.UseCustomModel, text), text, id, [])];

        bool hidesSecondary = text.Length == 0 && !showsSecondary;
        return (
            [.. matched.Where(model => !hidesSecondary || !model.IsSecondary).Select(createRow)],
            hidesSecondary && matched.Any(model => model.IsSecondary)
        );
    }

    // id is null for the provider's default.
    public static AgentModelDescriptor? Find(IReadOnlyList<AgentModelDescriptor> models, string? id) =>
        id is null
            ? models.FirstOrDefault(model => model.IsProviderDefault)
            : models.FirstOrDefault(model => model.Id == id)
                ?? models.FirstOrDefault(model => model.ResolvedModelId == id);

    public static string EffortLabel(string level) =>
        level switch
        {
            "none" => AgentStrings.EffortNone,
            "minimal" => AgentStrings.EffortMinimal,
            "low" => AgentStrings.EffortLow,
            "medium" => AgentStrings.EffortMedium,
            "high" => AgentStrings.EffortHigh,
            "xhigh" => AgentStrings.EffortExtraHigh,
            "max" => AgentStrings.EffortMax,
            "ultra" => AgentStrings.EffortUltra,
            _ => level,
        };
}

internal sealed record AgentModelProviderRow(AgentProviderChoice Provider, bool IsSelected)
{
    public AgentProviderBrand Brand => Provider.Descriptor.Brand;
}

// IsAutomatic is the row of the settings that leaves the provider and the model open.
internal sealed record AgentModelRow(
    AgentProviderChoice Provider,
    AgentModelDescriptor Model,
    bool IsSelected,
    bool CanSelect,
    bool IsAutomatic = false
)
{
    public AgentProviderBrand Brand => Provider.Descriptor.Brand;
}

internal sealed record AgentEffortRow(string? Value, string Label, bool IsDefault, bool IsSelected)
{
    public bool ShowDefaultBadge => IsDefault && Label != AgentStrings.EffortDefault;
}

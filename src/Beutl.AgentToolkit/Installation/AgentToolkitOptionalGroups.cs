using System.Collections.Frozen;
using Beutl.Configuration;

namespace Beutl.AgentToolkit.Installation;

// Bundled assets that are offered only while a setting turns their group on (AgentToolkitAsset.OptionalGroup). The
// Agent tab, skill installation and the stdio MCP server offer the assets of the groups that are on, and every asset
// outside a group always.
public static class AgentToolkitOptionalGroups
{
    // beutl-agent-film-craft: HyperFrames' film-craft references (Apache-2.0) with a SKILL.md that maps them to Beutl.
    // AiAgentConfig.EnableFilmCraftSkill turns it on.
    public const string FilmCraft = "film-craft";

    // beutl-agent-footage-editing: editing references from generative-media-skills and claude-video-editing-skills (both
    // MIT) with a SKILL.md that maps them to Beutl. AiAgentConfig.EnableFootageEditingSkill turns it on.
    public const string FootageEditing = "footage-editing";

    // The groups the stdio MCP server offers, separated by commas. The server reads no settings, so the Agent tab sets
    // this from the setting for each server it starts, and an install writes it into the MCP entry of the agent.
    public const string EnvironmentVariable = "BEUTL_AGENT_OPTIONAL_SKILLS";

    public static IReadOnlySet<string> None { get; } = FrozenSet<string>.Empty;

    public static IReadOnlySet<string> FromConfig(AiAgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var groups = new List<string>(2);
        if (config.EnableFilmCraftSkill.Value) groups.Add(FilmCraft);
        if (config.EnableFootageEditingSkill.Value) groups.Add(FootageEditing);
        return groups.Count > 0 ? groups.ToFrozenSet(StringComparer.Ordinal) : None;
    }

    // A name that is no group matches no asset.
    public static IReadOnlySet<string> Parse(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? None
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToFrozenSet(StringComparer.Ordinal);

    public static string Format(IReadOnlySet<string> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        return string.Join(',', groups.Order(StringComparer.Ordinal));
    }

    public static bool IsOffered(this AgentToolkitAsset asset, IReadOnlySet<string> groups)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(groups);
        return asset.OptionalGroup is null || groups.Contains(asset.OptionalGroup);
    }

    public static IEnumerable<AgentToolkitAsset> Offered(this IEnumerable<AgentToolkitAsset> assets, IReadOnlySet<string> groups)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(groups);
        return assets.Where(asset => asset.IsOffered(groups));
    }
}

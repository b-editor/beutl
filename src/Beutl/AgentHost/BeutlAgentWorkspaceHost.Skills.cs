using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.Editor.Components.AgentTab;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost
{
    private static readonly Lazy<BundledSkill[]> s_bundledSkills = new(LoadBundledSkills);

    // The skills outside an optional group, and those of the groups the settings turn on (AgentToolkitOptionalGroups),
    // read on each use so that a change of the setting applies to the next suggestion and the next turn.
    public IReadOnlyList<AgentComposerSuggestion> BundledSkills =>
        OfferedSkills(OptionalSkillGroups).Select(skill => skill.Suggestion).ToArray();

    internal static IReadOnlyList<AgentSkillInstruction>? ResolveBundledSkills(
        string text,
        IReadOnlySet<string> optionalGroups
    )
    {
        var names = AgentComposerToken.InvokedNames(text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
            return null;
        var skills = OfferedSkills(optionalGroups)
            .Where(skill => names.Contains(skill.Suggestion.Name))
            .Select(skill => new AgentSkillInstruction(skill.Suggestion.Name, skill.Instructions))
            .ToArray();
        return skills.Length == 0 ? null : skills;
    }

    private static IEnumerable<BundledSkill> OfferedSkills(IReadOnlySet<string> optionalGroups) =>
        s_bundledSkills.Value.Where(skill =>
            skill.OptionalGroup is null || optionalGroups.Contains(skill.OptionalGroup)
        );

    private static BundledSkill[] LoadBundledSkills() =>
        BundledAgentToolkitAssets
            .Load()
            .Where(asset =>
                asset.Kind == AgentToolkitAssetKind.Skill
                && asset.RelativePath.EndsWith("/SKILL.md", StringComparison.Ordinal)
            )
            .Select(asset =>
            {
                string name = asset.RelativePath[..asset.RelativePath.IndexOf('/')];
                var lines = asset.Content.ReplaceLineEndings("\n").Split('\n');
                int end = Array.IndexOf(lines, "---", 1);
                const string prefix = "description:";
                string? description =
                    end > 0
                        ? lines[1..end]
                            .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))
                            ?[prefix.Length..].Trim()
                        : null;
                string instructions = end > 0 ? string.Join('\n', lines[(end + 1)..]).Trim() : asset.Content;
                return new BundledSkill(
                    new(name, description, AgentComposerSuggestionKind.Skill, Source: "Beutl"),
                    instructions,
                    asset.OptionalGroup
                );
            })
            .ToArray();

    private sealed record BundledSkill(AgentComposerSuggestion Suggestion, string Instructions, string? OptionalGroup);
}

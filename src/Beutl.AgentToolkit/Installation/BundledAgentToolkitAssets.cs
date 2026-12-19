using System.Reflection;

namespace Beutl.AgentToolkit.Installation;

public static class BundledAgentToolkitAssets
{
    private static readonly AssetDescriptor[] s_descriptors =
    [
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-timeline-from-shotlist/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-timeline-from-shotlist.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-look-effect-chain/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-look-effect-chain.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-reanimate/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-reanimate.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-sound-design/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-sound-design.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-source-grounding/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-source-grounding.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-source-grounding/agents/openai.yaml",
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-source-grounding.agents.openai.yaml"),
        new(
            AgentToolkitAssetKind.Skill,
            "media-asset-sourcing/SKILL.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.media-asset-sourcing.SKILL.md"),
        new(
            AgentToolkitAssetKind.Skill,
            "media-asset-sourcing/references/sources.md",
            "Beutl.AgentToolkit.Installation.Assets.skills.media-asset-sourcing.references.sources.md"),
        FilmCraft("SKILL.md"),
        FilmCraft("references/LICENSE"),
        FilmCraft("references/SOURCE.md"),
        FilmCraft("references/story.md"),
        FilmCraft("references/spec.md"),
        FilmCraft("references/look.md"),
        FilmCraft("references/motion.md"),
        FilmCraft("references/film.md"),
        FilmCraft("references/sound.md"),
        FilmCraft("references/review.md"),
        FilmCraft("references/storyboard.md"),
        FilmCraft("references/types/launch.md"),
        FilmCraft("references/types/vertical.md"),
        new(
            AgentToolkitAssetKind.Subagent,
            "beutl-agent-timeline-builder.md",
            "Beutl.AgentToolkit.Installation.Assets.agents.beutl-agent-timeline-builder.md"),
        new(
            AgentToolkitAssetKind.Subagent,
            "beutl-agent-look-applier.md",
            "Beutl.AgentToolkit.Installation.Assets.agents.beutl-agent-look-applier.md"),
    ];

    // Before the manifest stored the kind, subagents shipped as standalone Markdown files
    // or their Codex TOML equivalents. Skill files live inside a skill folder.
    internal static AgentToolkitAssetKind LegacyKind(string path)
    {
        string name = Path.GetFileName(path);
        return s_descriptors.Any(asset => asset.Kind == AgentToolkitAssetKind.Subagent
            && (asset.RelativePath == name || Path.ChangeExtension(asset.RelativePath, ".toml") == name))
            ? AgentToolkitAssetKind.Subagent
            : AgentToolkitAssetKind.Skill;
    }

    public static IReadOnlyList<AgentToolkitAsset> Load()
    {
        Assembly assembly = typeof(BundledAgentToolkitAssets).Assembly;
        var assets = new List<AgentToolkitAsset>(s_descriptors.Length);

        foreach (AssetDescriptor descriptor in s_descriptors)
        {
            using Stream? stream = assembly.GetManifestResourceStream(descriptor.ResourceName);
            if (stream is null)
            {
                throw new InvalidOperationException(
                    $"Bundled agent toolkit asset was not found: {descriptor.ResourceName}");
            }

            using var reader = new StreamReader(stream);
            assets.Add(new AgentToolkitAsset(
                descriptor.Kind,
                descriptor.RelativePath,
                reader.ReadToEnd())
            {
                OptionalGroup = descriptor.OptionalGroup,
            });
        }

        return assets;
    }

    // A file of beutl-agent-film-craft, an optional skill.
    private static AssetDescriptor FilmCraft(string path)
        => new(
            AgentToolkitAssetKind.Skill,
            "beutl-agent-film-craft/" + path,
            "Beutl.AgentToolkit.Installation.Assets.skills.beutl-agent-film-craft." + path.Replace('/', '.'),
            AgentToolkitOptionalGroups.FilmCraft);

    private sealed record AssetDescriptor(
        AgentToolkitAssetKind Kind,
        string RelativePath,
        string ResourceName,
        string? OptionalGroup = null);
}

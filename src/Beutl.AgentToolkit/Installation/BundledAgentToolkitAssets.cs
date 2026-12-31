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
        FootageEditing("SKILL.md"),
        FootageEditing("references/LICENSE"),
        FootageEditing("references/SOURCE.md"),
        FootageEditing("references/editing-montage.md"),
        FootageEditing("references/genres/LICENSE"),
        FootageEditing("references/genres/scene-editor.md"),
        FootageEditing("references/genres/interview-doc.md"),
        FootageEditing("references/genres/podcast-episode.md"),
        FootageEditing("references/genres/vlog.md"),
        new(
            AgentToolkitAssetKind.Subagent,
            "beutl-agent-timeline-builder.md",
            "Beutl.AgentToolkit.Installation.Assets.agents.beutl-agent-timeline-builder.md"),
        new(
            AgentToolkitAssetKind.Subagent,
            "beutl-agent-look-applier.md",
            "Beutl.AgentToolkit.Installation.Assets.agents.beutl-agent-look-applier.md"),
    ];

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

    private static AssetDescriptor FilmCraft(string path)
        => Optional("beutl-agent-film-craft", path, AgentToolkitOptionalGroups.FilmCraft);

    private static AssetDescriptor FootageEditing(string path)
        => Optional("beutl-agent-footage-editing", path, AgentToolkitOptionalGroups.FootageEditing);

    // A file of an optional skill.
    private static AssetDescriptor Optional(string skill, string path, string group)
        => new(
            AgentToolkitAssetKind.Skill,
            $"{skill}/{path}",
            $"Beutl.AgentToolkit.Installation.Assets.skills.{skill}.{path.Replace('/', '.')}",
            group);

    private sealed record AssetDescriptor(
        AgentToolkitAssetKind Kind,
        string RelativePath,
        string ResourceName,
        string? OptionalGroup = null);
}

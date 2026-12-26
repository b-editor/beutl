using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class GetStartedSkillPointerTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void Get_started_recommends_the_bundled_agent_skills()
    {
        var queryTools = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        GettingStartedResponse response = queryTools.GetStarted().Value!;

        Assert.That(
            response.RecommendedSkills.All(s =>
                !string.IsNullOrWhiteSpace(s.WhenToUse) && !string.IsNullOrWhiteSpace(s.HowToLoad)
            ),
            Is.True,
            "every recommended skill needs a non-empty WhenToUse and HowToLoad"
        );
    }

    [Test]
    public void Get_started_names_the_easings_keyframes_accept()
    {
        var queryTools = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        string essentials = string.Join(" ", queryTools.GetStarted().Value!.Essentials);

        Assert.That(essentials, Does.Contain("CubicEaseOut").And.Contain("HoldEasing").And.Contain("LinearEasing"));
    }

    // By default the server serves no optional skill, so get_started recommends none.
    [Test]
    public void Get_started_skill_names_match_the_bundled_skill_set()
    {
        var queryTools = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);
        string[] recommended = queryTools.GetStarted().Value!.RecommendedSkills.Select(s => s.Name).ToArray();

        Assert.That(
            recommended,
            Is.EquivalentTo(BundledSkillNames(AgentToolkitOptionalGroups.None)),
            "get_started's recommendedSkills must stay in sync with the bundled skill set; update GetStarted() when a skill is added, removed, or renamed in BundledAgentToolkitAssets"
        );
    }

    // Every optional group the bundle has, turned on, adds its skills with a description of their own.
    [Test]
    public void Get_started_recommends_the_optional_skills_the_server_serves()
    {
        IReadOnlySet<string> everyGroup = BundledAgentToolkitAssets
            .Load()
            .Select(a => a.OptionalGroup)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var queryTools = new QueryTools(
            new AgentSessionManager(),
            new SchemaGenerator(_library),
            TestFonts.Manager,
            servedSkills: new AgentToolkitServedSkills(everyGroup)
        );

        IReadOnlyList<RecommendedSkill> recommended = queryTools.GetStarted().Value!.RecommendedSkills;
        RecommendedSkill filmCraft = recommended.Single(s => s.Name == "beutl-agent-film-craft");

        Assert.Multiple(() =>
        {
            Assert.That(everyGroup, Does.Contain(AgentToolkitOptionalGroups.FilmCraft));
            Assert.That(
                recommended.Select(s => s.Name),
                Is.EquivalentTo(BundledSkillNames(everyGroup)),
                "get_started needs an entry for each optional skill too"
            );
            Assert.That(filmCraft.WhenToUse, Does.Contain("HyperFrames"));
            Assert.That(
                filmCraft.HowToLoad,
                Does.Contain("skill://beutl/beutl-agent-film-craft/SKILL.md").And.Contain("references/")
            );
        });
    }

    private static string[] BundledSkillNames(IReadOnlySet<string> optionalGroups) =>
        BundledAgentToolkitAssets
            .Load()
            .Where(a => a.Kind == AgentToolkitAssetKind.Skill)
            .Offered(optionalGroups)
            .Select(a => a.RelativePath.Split('/')[0])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}

using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;

namespace Beutl.AgentToolkit.Tests.Installation;

public sealed class AgentToolkitOptionalGroupsTests
{
    [Test]
    public void Each_setting_turns_its_own_group_on()
    {
        var config = new AiAgentConfig();
        IReadOnlySet<string> byDefault = AgentToolkitOptionalGroups.FromConfig(config);
        config.EnableFilmCraftSkill.Value = true;
        IReadOnlySet<string> filmCraft = AgentToolkitOptionalGroups.FromConfig(config);
        config.EnableFootageEditingSkill.Value = true;
        IReadOnlySet<string> both = AgentToolkitOptionalGroups.FromConfig(config);
        config.EnableFilmCraftSkill.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(byDefault, Is.Empty);
            Assert.That(filmCraft, Is.EquivalentTo(new[] { AgentToolkitOptionalGroups.FilmCraft }));
            Assert.That(both, Is.EquivalentTo(new[] { AgentToolkitOptionalGroups.FilmCraft, AgentToolkitOptionalGroups.FootageEditing }));
            Assert.That(AgentToolkitOptionalGroups.FromConfig(config), Is.EquivalentTo(new[] { AgentToolkitOptionalGroups.FootageEditing }));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" , ")]
    public void A_launcher_that_names_no_group_turns_none_on(string? value)
    {
        Assert.That(AgentToolkitOptionalGroups.Parse(value), Is.Empty);
    }

    [Test]
    public void The_groups_a_launcher_names_read_back()
    {
        IReadOnlySet<string> groups = AgentToolkitOptionalGroups.Parse(" film-craft , another ");

        Assert.Multiple(() =>
        {
            Assert.That(groups, Is.EquivalentTo(new[] { AgentToolkitOptionalGroups.FilmCraft, "another" }));
            Assert.That(AgentToolkitOptionalGroups.Format(groups), Is.EqualTo("another,film-craft"));
            Assert.That(AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.Format(groups)), Is.EquivalentTo(groups));
        });
    }
}

using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;

using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

[TestFixture]
public class ViewConfigRecentCommandsTests
{
    [Test]
    public void A_command_run_again_moves_to_the_front_and_the_oldest_drop_out()
    {
        var config = new ViewConfig();
        int changes = 0;
        config.ConfigurationChanged += (_, _) => changes++;
        for (int i = 0; i <= ViewConfig.MaxRecentCommands; i++)
            config.UpdateRecentCommand($"command{i}");
        config.UpdateRecentCommand("command5");

        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.GreaterThan(0));
            Assert.That(config.RecentCommands, Has.Count.EqualTo(ViewConfig.MaxRecentCommands));
            Assert.That(config.RecentCommands, Is.Unique);
            Assert.That(config.RecentCommands.Take(2), Is.EqualTo(new[] { "command5", $"command{ViewConfig.MaxRecentCommands}" }));
            Assert.That(config.RecentCommands, Does.Not.Contain("command0"));
        });
    }

    [Test]
    public void The_recent_commands_are_kept_after_a_round_trip()
    {
        var source = new ViewConfig();
        source.UpdateRecentCommand("main.save");
        source.UpdateRecentCommand("timeline.split");

        JsonObject json = CoreSerializer.SerializeToJsonObject(source);
        var restored = new ViewConfig();
        CoreSerializer.PopulateFromJsonObject(restored, json);

        Assert.That(restored.RecentCommands, Is.EqualTo(new[] { "timeline.split", "main.save" }));
    }
}

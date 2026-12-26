using System.Text.Json.Nodes;
using Beutl.AgentHost;
using Beutl.Agents;

namespace Beutl.HeadlessUITests;

// The agent settings that hold JSON or enum names in a string, in their version 1 form.
[TestFixture]
public sealed class AgentRuntimeSettingsFormatTests
{
    [Test]
    public void CustomProvidersReadBackToTheSameJson()
    {
        string json = File.ReadAllText(
            Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "Fixtures",
                "AgentThreads",
                "custom-providers-v1.json"
            )
        );
        var providers = AgentRuntimeConfiguration.ReadCustomProviders(json);
        Assert.That(providers[0]!.PermissionModes![AgentPermissionMode.AutoAcceptEdits], Is.EqualTo("accept-edits"));
        Assert.That(
            JsonNode.DeepEquals(
                JsonNode.Parse(AgentRuntimeConfiguration.WriteCustomProviders(providers)),
                JsonNode.Parse(json)
            ),
            Is.True
        );
    }

    [Test]
    public void ADefaultPermissionModeIsStoredByItsName()
    {
        // The settings page stores the mode's name, so renaming a mode would reset what users chose.
        Assert.That(
            Enum.GetValues<AgentPermissionMode>().Select(mode => mode.ToString()),
            Is.EqualTo(new[] { "Supervised", "AutoAcceptEdits", "Auto", "FullAccess" })
        );
        foreach (var mode in Enum.GetValues<AgentPermissionMode>())
            Assert.That(AgentRuntimeConfiguration.ParsePermissionMode(mode.ToString()), Is.EqualTo(mode));
        Assert.That(
            AgentRuntimeConfiguration.ParsePermissionMode("askEveryTime"),
            Is.EqualTo(AgentPermissionMode.Auto)
        );
    }
}

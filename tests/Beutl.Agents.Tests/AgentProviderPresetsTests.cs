using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentProviderPresetsTests
{
    [Test]
    public void PresetsHaveUniqueIdsAndCommands()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                AgentProviderPresets.All.Select(preset => preset.Id).Distinct(StringComparer.Ordinal).Count(),
                Is.EqualTo(AgentProviderPresets.All.Count)
            );
            Assert.That(AgentProviderPresets.All, Is.Not.Empty);
            Assert.That(AgentProviderPresets.All.All(preset => preset.Command.Length > 0), Is.True);
        });
    }

    [Test]
    public void AntigravityStartsItsAcpServer()
    {
        AgentProviderPreset preset = AgentProviderPresets.Find("antigravity")!;

        Assert.Multiple(() =>
        {
            Assert.That(preset.DisplayName, Is.EqualTo("Antigravity"));
            Assert.That(preset.Command, Is.EqualTo("agy"));
            Assert.That(preset.Arguments, Is.EqualTo(new[] { "acp" }));
            Assert.That(preset.Brand, Is.EqualTo(AgentProviderBrand.Antigravity));
            Assert.That(preset.InstallCommand, Does.Contain("antigravity.google/cli/install"));
        });
    }

    [Test]
    public void ABrandIsFoundFromTheProviderIdOrTheCommand()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                AgentProviderPresets.ResolveBrand("gemini-cli", "custom"),
                Is.EqualTo(AgentProviderBrand.Gemini)
            );
            Assert.That(
                AgentProviderPresets.ResolveBrand("mine", "/usr/local/bin/cursor-agent"),
                Is.EqualTo(AgentProviderBrand.Cursor)
            );
            Assert.That(AgentProviderPresets.ResolveBrand("mine", "my-agent"), Is.EqualTo(AgentProviderBrand.Acp));
            Assert.That(AgentProviderPresets.ResolveBrand("", null), Is.EqualTo(AgentProviderBrand.Acp));
        });
    }

    [Test]
    public void APresetIsFoundForAProviderThatOnlyNamesTheCommand()
    {
        var provider = new AgentProviderDescriptor("mine", AgentProviderKind.Acp, "Mine", "vibe-acp");

        Assert.That(AgentProviderPresets.FindForProvider(provider)?.Id, Is.EqualTo("mistral-vibe"));
    }

    [Test]
    public void AMissingPresetCliCopiesItsInstallCommand()
    {
        AgentProviderDescriptor gemini = AgentProviderPresets.Find("gemini-cli")!.ToDescriptor();
        var diagnostic = AgentDiagnosticClassifier.FromFailure("Could not find an executable for gemini.", gemini);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Kind, Is.EqualTo(AgentDiagnosticKind.CliMissing));
            Assert.That(diagnostic.Command, Is.EqualTo("npm install -g @google/gemini-cli"));
        });
    }
}

using System.Text.Json.Nodes;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class BundledClaudeSdkVersionTests
{
    // Claude Agent SDK 0.3.N is released with Claude Code 2.1.N. These SDK versions were bundled without raising the
    // minimum, each with the issue that tracks it.
    private static readonly Dictionary<string, (Version Minimum, string Issue)> s_behind = new()
    {
        ["0.3.353"] = (new Version(2, 1, 332), "#6045"),
    };

    [Test]
    public void TheMinimumClaudeCodeVersionMatchesTheBundledAgentSdk()
    {
        string sdk = ReadBundledSdkVersion();
        Assert.That(sdk, Does.Match(@"^0\.3\.\d+$"),
            "The Agent SDK's version line changed. Work out again which Claude Code release it is released with.");
        Version expected = s_behind.TryGetValue(sdk, out var known) ? known.Minimum : new Version(2, 1, int.Parse(sdk[4..]));

        Version? minimum = new AgentProviderProbeResult(AgentProviderDescriptor.ClaudeCode, null, null, null).MinimumVersion;

        Assert.That(minimum, Is.EqualTo(expected),
            $"package.json bundles @anthropic-ai/claude-agent-sdk {sdk}. Set s_minimumClaudeCodeVersion in "
            + "AgentProviders.cs, and the version in docs/development/external-agents.md, to the Claude Code release the "
            + "SDK declares as claudeCodeVersion.");
    }

    private static string ReadBundledSdkVersion()
    {
        for (DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            string file = Path.Combine(directory.FullName, "src", "Beutl.Agents.NodeBridge", "package.json");
            if (File.Exists(file))
            {
                return JsonNode.Parse(File.ReadAllText(file))!["dependencies"]!["@anthropic-ai/claude-agent-sdk"]!
                    .GetValue<string>();
            }
        }

        throw new DirectoryNotFoundException("Could not locate src/Beutl.Agents.NodeBridge/package.json.");
    }
}

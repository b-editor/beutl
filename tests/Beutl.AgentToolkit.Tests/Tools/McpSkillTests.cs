using System.Text.Json;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class McpSkillTests
{
    // `tool_name(argument: ...)` or `tool_name(argument=...)` in an inline code span.
    private static readonly Regex s_toolCall = new(@"`([a-z][a-z0-9_]*)\(([A-Za-z]\w*\s*[:=][^`\n]*)\)`");
    private static readonly Regex s_argumentName = new(@"(?:^|,)\s*([A-Za-z]\w*)\s*[:=]");

    [Test]
    public async Task Skills_call_tools_and_parameters_that_exist()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        var tools = (await server.Client.ListToolsAsync()).ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var failures = new List<string>();
        var filesWithCalls = new HashSet<string>();

        foreach (AgentToolkitAsset asset in BundledAgentToolkitAssets.Load())
        {
            foreach (Match call in s_toolCall.Matches(asset.Content))
            {
                filesWithCalls.Add(asset.RelativePath);
                // Tools of a running editor are not listed here, so a call of one needs an exception in this test.
                if (!tools.TryGetValue(call.Groups[1].Value, out McpClientTool? tool))
                {
                    failures.Add($"{asset.RelativePath}: {call.Value} names a missing tool.");
                    continue;
                }

                JsonElement parameters = tool.JsonSchema.GetProperty("properties");
                failures.AddRange(
                    s_argumentName
                        .Matches(call.Groups[2].Value)
                        .Select(argument => argument.Groups[1].Value)
                        .Where(name => !parameters.TryGetProperty(name, out _))
                        .Select(name => $"{asset.RelativePath}: {call.Value} names a missing parameter '{name}'.")
                );
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.Empty);
            Assert.That(filesWithCalls, Does.Contain("beutl-agent-reanimate/SKILL.md"), "the pattern must find calls");
        });
    }

    [Test]
    public async Task Stdio_server_lists_and_serves_the_bundled_skills()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());

        // By default an optional skill is neither served nor recommended.
        string[] served = await AssertServesAsync(
            server.Client,
            BundledAgentToolkitAssets.Load().Offered(AgentToolkitOptionalGroups.None)
        );
        Assert.That(served, Does.Not.Contain("beutl-agent-film-craft"));
    }

    [Test]
    public async Task Stdio_server_serves_and_recommends_an_optional_skill_its_launcher_turns_on()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory(),
            optionalSkillGroups: AgentToolkitOptionalGroups.Parse(AgentToolkitOptionalGroups.FilmCraft)
        );

        // Its references too, with the text the skill names them by; LICENSE has no extension and is served as text.
        string[] served = await AssertServesAsync(server.Client, BundledAgentToolkitAssets.Load());
        Assert.That(served, Does.Contain("beutl-agent-film-craft"));
    }

    // Asserts that the server lists and serves exactly the skills of the expected assets, every file of each, and that
    // get_started recommends the same skills. Returns the names of the skills served.
    private static async Task<string[]> AssertServesAsync(McpClient client, IEnumerable<AgentToolkitAsset> expected)
    {
        var bundled = expected
            .Where(asset => asset.Kind == AgentToolkitAssetKind.Skill)
            .ToLookup(asset => asset.RelativePath.Split('/', 2)[0], StringComparer.Ordinal);

#pragma warning disable MCPEXP005 // The SDK marks its Skills extension experimental.
        Assert.That(client.ServerCapabilities.SupportsSkills(), Is.True);
        Assert.That(client.ServerCapabilities.Resources, Is.Not.Null);

        var skills = await client.ListSkillsAsync();
        var resources = await client.ListResourcesAsync();
        Assert.That(skills.Select(skill => skill.Name), Is.EquivalentTo(bundled.Select(group => group.Key)));
        Assert.That(
            resources
                .Select(resource => resource.Uri)
                .Where(uri => uri.StartsWith("skill://", StringComparison.Ordinal)),
            Is.EquivalentTo(bundled.SelectMany(group => group).Select(asset => $"skill://beutl/{asset.RelativePath}"))
        );

        var guide = ToolResultReader.Read<GettingStartedResponse>(await client.CallToolAsync("get_started")).Value!;
        Assert.That(
            guide.RecommendedSkills.Select(skill => skill.Name),
            Is.EquivalentTo(skills.Select(skill => skill.Name))
        );
        foreach (var listed in skills)
        {
            string name = listed.Name!;
            string skillUri = $"skill://beutl/{name}/SKILL.md";
            Assert.That(listed.Uri, Is.EqualTo(skillUri));
            Assert.That(guide.RecommendedSkills.Single(skill => skill.Name == name).HowToLoad, Does.Contain(skillUri));

            var entry = await client.GetSkillAsync(skillUri);
            Assert.That(entry.Description, Is.EqualTo(listed.Description).And.Not.Empty);
            var files = bundled[name].ToDictionary(asset => $"skill://beutl/{asset.RelativePath}");
            Assert.That(listed.Resources.Entries!.Select(file => file.Uri), Is.EquivalentTo(files.Keys));
            foreach (var (uri, asset) in files)
            {
                // The client verifies the manifest's digest and size against the bytes returned by resources/read.
                var result = await client.ReadSkillResourceAsync(entry, uri);
                Assert.That(result.Contents.OfType<TextResourceContents>().Single().Text, Is.EqualTo(asset.Content));
            }
        }
#pragma warning restore MCPEXP005

        return [.. skills.Select(skill => skill.Name!)];
    }
}

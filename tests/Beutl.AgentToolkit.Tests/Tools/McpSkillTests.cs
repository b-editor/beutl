using System.Text;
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
    private static readonly Regex s_inlineCodeSpan = new(@"(?<!`)`([^`\n]+)`(?!`)", RegexOptions.Compiled);
    private static readonly Regex s_toolCall = new(@"^([a-z][a-z0-9_]*)\s*\((.*)\)$", RegexOptions.Compiled);

    [Test]
    public async Task Bundled_skill_tool_calls_reference_existing_tools_and_parameters()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        var tools = (await server.Client.ListToolsAsync()).ToDictionary(tool => tool.Name, StringComparer.Ordinal);

        // Editor-only tools are absent from the stdio server's tools/list. Add a name here only when a bundled
        // skill or subagent starts calling that editor-only tool with arguments.
        HashSet<string> editorOnlyTools = new(StringComparer.Ordinal);

        var failures = new List<string>();
        int reanimateCalls = 0;
        foreach (AgentToolkitAsset asset in BundledAgentToolkitAssets.Load()
                     .Where(asset => asset.Kind is AgentToolkitAssetKind.Skill or AgentToolkitAssetKind.Subagent))
        {
            foreach ((string codeSpan, string toolName, string[] arguments) in FindToolCallSpans(asset.Content))
            {
                if (asset.RelativePath.StartsWith("beutl-agent-reanimate/", StringComparison.Ordinal))
                {
                    reanimateCalls++;
                }

                if (editorOnlyTools.Contains(toolName))
                {
                    continue;
                }

                if (!tools.TryGetValue(toolName, out McpClientTool? tool))
                {
                    failures.Add($"{asset.RelativePath}: `{codeSpan}` calls missing tool '{toolName}'.");
                    continue;
                }

                HashSet<string> properties = tool.JsonSchema.TryGetProperty("properties", out var propertiesElement)
                    ? propertiesElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
                    : [];
                foreach (string argument in arguments)
                {
                    if (!properties.Contains(argument))
                    {
                        failures.Add(
                            $"{asset.RelativePath}: `{codeSpan}` passes missing parameter '{argument}' to tool '{toolName}'.");
                    }
                }
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
            Assert.That(reanimateCalls, Is.GreaterThan(0),
                "the tool-call parser must find at least one call in beutl-agent-reanimate");
        });
    }

    private static IEnumerable<(string CodeSpan, string ToolName, string[] Arguments)> FindToolCallSpans(string markdown)
    {
        foreach (Match span in s_inlineCodeSpan.Matches(markdown))
        {
            string codeSpan = span.Groups[1].Value.Trim();
            Match call = s_toolCall.Match(codeSpan);
            if (!call.Success || !IsLowerSnakeCase(call.Groups[1].Value))
            {
                continue;
            }

            if (!TryReadArguments(call.Groups[2].Value, out string[] arguments))
            {
                continue;
            }

            yield return (codeSpan, call.Groups[1].Value, arguments);
        }
    }

    private static bool IsLowerSnakeCase(string name)
    {
        return name.Length > 0
               && name[0] is >= 'a' and <= 'z'
               && name.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
    }

    private static bool TryReadArguments(string text, out string[] names)
    {
        names = [];
        var arguments = new List<string>();
        var current = new StringBuilder();
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char character = text[i];
            if (quote != '\0')
            {
                current.Append(character);
                if (character == '\\' && i + 1 < text.Length)
                {
                    current.Append(text[++i]);
                }
                else if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character is '(' or '[' or '{')
            {
                depth++;
            }
            else if (character is ')' or ']' or '}')
            {
                depth = Math.Max(0, depth - 1);
            }

            if (character == ',' && depth == 0)
            {
                arguments.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0 || arguments.Count > 0)
        {
            arguments.Add(current.ToString());
        }

        if (arguments.Count == 0)
        {
            return false;
        }

        names = new string[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            string argument = arguments[i].Trim();
            int separator = argument.IndexOfAny([':', '=']);
            if (separator <= 0)
            {
                return false;
            }

            string name = argument[..separator].Trim();
            if (name.Length == 0 || !char.IsLetter(name[0])
                || !name.All(character => char.IsLetterOrDigit(character) || character == '_'))
            {
                return false;
            }

            names[i] = name;
        }

        return true;
    }

    [Test]
    public async Task Stdio_server_lists_and_serves_the_bundled_skills()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        var client = server.Client;
        var bundled = BundledAgentToolkitAssets.Load()
            .Where(asset => asset.Kind == AgentToolkitAssetKind.Skill)
            .ToLookup(asset => asset.RelativePath.Split('/', 2)[0], StringComparer.Ordinal);

#pragma warning disable MCPEXP005 // The SDK marks its Skills extension experimental.
        Assert.That(client.ServerCapabilities.SupportsSkills(), Is.True);
        Assert.That(client.ServerCapabilities.Resources, Is.Not.Null);

        var skills = await client.ListSkillsAsync();
        var resources = await client.ListResourcesAsync();
        Assert.That(skills.Select(skill => skill.Name), Is.EquivalentTo(bundled.Select(group => group.Key)));
        Assert.That(resources.Select(resource => resource.Uri),
            Is.SupersetOf(bundled.SelectMany(group => group).Select(asset => $"skill://beutl/{asset.RelativePath}")));

        var guide = ToolResultReader.Read<GettingStartedResponse>(await client.CallToolAsync("get_started")).Value!;
        foreach (var listed in skills)
        {
            string name = listed.Name!;
            string skillUri = $"skill://beutl/{name}/SKILL.md";
            Assert.That(listed.Uri, Is.EqualTo(skillUri));
            Assert.That(guide.RecommendedSkills.Single(skill => skill.Name == name).HowToLoad,
                Does.Contain(skillUri));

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
    }
}

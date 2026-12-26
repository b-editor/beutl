using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using ModelContextProtocol.Client;

namespace Beutl.AgentToolkit.Tests.Live;

// An agent that downloads a font into the project uses it in the call that follows.
public sealed class StdioServerFontTests
{
    private const string Family = "Beutl Test Variable";

    [Test]
    public async Task A_font_put_into_the_project_is_there_for_the_next_call()
    {
        string root = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            Path.Combine(root, "profile")
        );
        McpClient client = server.Client;
        Assert.That((await ListFontsAsync(client)).ProjectFontsDirectory, Is.Null);

        await CallAsync<CreateProjectResponse>(
            client,
            "create_project",
            new()
            {
                ["path"] = Path.Combine(root, "demo", "demo.bep"),
                ["width"] = 96,
                ["height"] = 64,
                ["frameRate"] = 30,
                ["duration"] = "00:00:02",
            }
        );
        FontListResponse fonts = await ListFontsAsync(client);
        string folder = Path.Combine(root, "demo", "resources", "fonts");
        Assert.Multiple(() =>
        {
            Assert.That(fonts.ProjectFontsDirectory, Is.EqualTo(folder));
            Assert.That(Directory.Exists(folder), Is.False);
            Assert.That(fonts.Families, Is.Empty);
        });
        Assert.That(await AddTextAsync(client), Has.Length.EqualTo(1).And.Some.Contains(Family));

        // The folder is as new to the server as the font in it.
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "custom.ttf");
        using (
            Stream input = typeof(StdioServerFontTests).Assembly.GetManifestResourceStream("ProjectFontFixture.ttf")!
        )
        using (Stream output = File.Create(file))
            input.CopyTo(output);

        Assert.That(await AddTextAsync(client), Is.Empty);
        Assert.That((await ListFontsAsync(client)).Families.Single().Typefaces, Is.Not.Empty);

        File.Delete(file);
        Assert.That((await ListFontsAsync(client)).Families, Is.Empty);
    }

    private static Task<FontListResponse> ListFontsAsync(McpClient client) =>
        CallAsync<FontListResponse>(client, "list_fonts", new() { ["nameFilter"] = Family });

    // Adds text in the family and returns the warnings of the edit.
    private static async Task<string?[]> AddTextAsync(McpClient client)
    {
        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = "[Beutl.ProjectSystem]:Element",
                    ["Name"] = "Title",
                    ["Start"] = "00:00:00",
                    ["Length"] = "00:00:02",
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            ["Text"] = "Title",
                            ["FontFamily"] = Family,
                        }
                    ),
                }
            ),
        };
        ApplyEditResponse edit = await CallAsync<ApplyEditResponse>(
            client,
            "apply_edit",
            new() { ["schemaVersion"] = "1", ["patch"] = patch }
        );
        return
        [
            .. (edit.Validation ?? [])
                .Where(outcome => outcome.Status == ValidationStatus.Warning)
                .Select(outcome => outcome.Message),
        ];
    }

    private static async Task<T> CallAsync<T>(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        ToolResult<T> result = ToolResultReader.Read<T>(await client.CallToolAsync(tool, arguments));
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }
}

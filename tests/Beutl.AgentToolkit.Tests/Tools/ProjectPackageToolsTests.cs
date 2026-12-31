using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

// Projects as one file, in the installed server.
[TestFixture]
public sealed class ProjectPackageToolsTests
{
    private string _profile = null!;
    private InProcessAgentToolkitServer _server = null!;

    private string InProfile(params string[] parts) => Path.Combine([_profile, .. parts]);

    [SetUp]
    public async Task SetUp()
    {
        _profile = TestWorkspace.CreateDirectory();
        _server = await InProcessAgentToolkitServer.StartAsync(_profile);
        JsonObject created = await CallAsync("create_project",
            ("path", InProfile("work", "Movie", "Movie.bep")), ("width", 64), ("height", 36), ("frameRate", 24), ("duration", "2"));
        // Not saved yet.
        await CallAsync("add_scene",
            ("session", created["session"]!.GetValue<string>()), ("width", 36), ("height", 64), ("start", "0"), ("duration", "1"), ("name", "Tall"));
    }

    [TearDown]
    public async Task TearDown() => await _server.DisposeAsync();

    [Test]
    public async Task A_package_takes_the_whole_project_to_another_folder()
    {
        JsonObject package = await CallAsync("export_project_package", ("outputPath", InProfile("out", "Trip")));
        string path = package["outputPath"]!.GetValue<string>();
        JsonObject again = await FailAsync("export_project_package", ("outputPath", path));
        JsonObject placed = await CallAsync("import_project_package", ("path", path), ("destinationDirectory", InProfile("elsewhere")));
        JsonObject nothing = await FailAsync("import_project_package", ("path", InProfile("work", "Movie", "Movie.bep")), ("destinationDirectory", InProfile("other")));

        string file = placed["projectFile"]!.GetValue<string>();
        Assert.Multiple(() =>
        {
            Assert.That(path, Does.EndWith("Trip.beutl"));
            Assert.That(package["bytes"]!.GetValue<long>(), Is.EqualTo(new FileInfo(path).Length));
            Assert.That(package["notIncluded"]!.AsArray(), Is.Empty);
            Assert.That(again["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.DestructiveIntent));
            Assert.That(file, Does.StartWith(InProfile("elsewhere")).And.EndsWith("Movie.bep"));
            Assert.That(File.Exists(file), Is.True);
            Assert.That(Scenes(placed), Is.EqualTo(new[] { "64x36", "36x64" }));
            Assert.That(nothing["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public async Task A_template_starts_new_projects_of_their_own()
    {
        JsonObject first = await CallAsync("save_project_template");
        JsonObject second = await CallAsync("save_project_template");
        JsonObject taken = await FailAsync("save_project_template", ("name", "Movie"));
        JsonNode[] listed = [.. (await CallAsync("list_project_templates"))["templates"]!.AsArray().OfType<JsonNode>()];
        JsonObject made = await CallAsync("create_project_from_template",
            ("template", "movie"), ("name", "Holiday"), ("directory", InProfile("work")));
        JsonObject exists = await FailAsync("create_project_from_template",
            ("template", "Movie"), ("name", "Holiday"), ("directory", InProfile("work")));
        JsonObject outside = await FailAsync("create_project_from_template",
            ("template", "Movie"), ("name", "../Holiday"), ("directory", InProfile("work")));
        JsonObject missing = await FailAsync("create_project_from_template",
            ("template", "Nobody"), ("name", "New"), ("directory", InProfile("work")));

        string file = InProfile("work", "Holiday", "Holiday.bep");
        Assert.Multiple(() =>
        {
            Assert.That((first["name"]!.GetValue<string>(), second["name"]!.GetValue<string>()), Is.EqualTo(("Movie", "Movie 2")));
            Assert.That(taken["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.DestructiveIntent));
            Assert.That(listed.Select(template => template["name"]!.GetValue<string>()), Is.EqualTo(new[] { "Movie", "Movie 2" }));
            Assert.That((listed[0]["width"]!.GetValue<int>(), listed[0]["height"]!.GetValue<int>(), listed[0]["frameRate"]!.GetValue<string>()),
                Is.EqualTo((64, 36, "24")));
            Assert.That(made["projectFile"]!.GetValue<string>(), Is.EqualTo(file));
            Assert.That(Scenes(made), Is.EqualTo(new[] { "64x36", "36x64" }));
            Assert.That(ReadId(file), Is.Not.EqualTo(ReadId(InProfile("work", "Movie", "Movie.bep"))));
            Assert.That(new[] { exists, outside, missing }.Select(error => error["target"]!.GetValue<string>()), Is.EqualTo(new[] { "name", "name", "template" }));
        });
    }

    private static string ReadId(string file) => JsonNode.Parse(File.ReadAllText(file))!["Id"]!.GetValue<string>();

    private static string[] Scenes(JsonObject placed)
        => [.. placed["opened"]!["summary"]!["scenes"]!.AsArray().Select(scene => $"{scene!["width"]}x{scene["height"]}")];

    private async Task<JsonObject> CallAsync(string tool, params (string Name, object? Value)[] arguments)
    {
        JsonObject answer = await AskAsync(tool, arguments);
        Assert.That(answer["isSuccess"]!.GetValue<bool>(), Is.True, $"{tool}: {answer.ToJsonString()}");
        return answer["value"]!.AsObject();
    }

    private async Task<JsonObject> FailAsync(string tool, params (string Name, object? Value)[] arguments)
    {
        JsonObject answer = await AskAsync(tool, arguments);
        Assert.That(answer["isSuccess"]!.GetValue<bool>(), Is.False, $"{tool}: {answer.ToJsonString()}");
        return answer["error"]!.AsObject();
    }

    private async Task<JsonObject> AskAsync(string tool, (string Name, object? Value)[] arguments)
    {
        CallToolResult result = await _server.Client.CallToolAsync(tool, arguments.ToDictionary(argument => argument.Name, argument => argument.Value));
        return JsonNode.Parse(result.Content.OfType<TextContentBlock>().First().Text)!.AsObject();
    }
}

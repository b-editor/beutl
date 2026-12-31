using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// The presets of the export panel and the other computers of the account, as an agent's export uses them over live MCP.
[TestFixture, NonParallelizable]
public sealed class AgentExportTargetTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl-agent-export-").FullName;

    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [AvaloniaTest]
    public void The_types_that_a_preset_names_are_those_of_the_editor()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ExportPresetFormat.SceneOutput, Is.EqualTo(TypeFormat.ToString(typeof(SceneOutputExtension))));
            Assert.That(ExportPresetFormat.FFmpegEncoder, Is.EqualTo(TypeFormat.ToString(typeof(FFmpegControlledEncodingExtension))));
        });
    }

    [AvaloniaTest]
    public async Task Presets_go_from_the_panel_to_an_agent_and_back()
    {
        var store = new OutputPresetService(Path.Combine(_folder, "output-presets.json"));
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-preset", duration: MediaTime.FromSeconds(1));
        var encoder = new FrameEncoder();
        TestShell.Extensions.AddExtensions(int.MaxValue - 71, [encoder]);
        try
        {
            using (var output = new OutputViewModel(editor))
            {
                output.DestinationFile.Value = Path.Combine(_folder, "panel.frames");
                output.SelectedEncoder.Value = encoder;
                output.Controller.Value!.VideoSettings.Bitrate.Value = 4_321;
                output.Loudness.Value = -16;
                OutputPresetItem item = OutputPresetItem.CreateFromContext(output, "Panel");
                item.Json[OutputPresetService.FileExtensionKey] = ".frames";
                store.Items.Add(item);
                store.SaveItems();
            }

            await using var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig()) { Presets = store };
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            JsonObject listed = Success(await client.CallToolAsync("list_export_options"));
            JsonObject exported = Success(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", Path.Combine(_folder, "agent.frames")), ("preset", "Panel"), ("width", 32), ("height", 32), ("savePresetAs", "Agent"))));
            HeadlessTestHelpers.Settle();

            JsonObject preset = listed["presets"]!.AsArray().Single()!.AsObject();
            OutputPresetItem saved = store.Items.Single(item => item.Name.Value == "Agent");
            Assert.Multiple(() =>
            {
                Assert.That(preset["name"]!.GetValue<string>(), Is.EqualTo("Panel"));
                Assert.That(preset["encoder"]!.GetValue<string>(), Is.EqualTo(nameof(FrameEncoder)));
                Assert.That(preset["loudnessLufs"]!.GetValue<double>(), Is.EqualTo(-16));
                Assert.That(listed["encoders"]!.AsArray().Select(option => option!["name"]!.GetValue<string>()), Does.Contain(nameof(FrameEncoder)));
                Assert.That(exported["result"]!["savedPreset"]!.GetValue<string>(), Is.EqualTo("Agent"));
            });

            // The panel uses what the agent saved.
            using (var output = new OutputViewModel(editor))
            {
                output.DestinationFile.Value = Path.Combine(_folder, "again.frames");
                saved.Apply(output);
                VideoEncoderSettings video = output.Controller.Value!.VideoSettings;
                Assert.Multiple(() =>
                {
                    Assert.That(output.SelectedEncoder.Value, Is.SameAs(encoder));
                    Assert.That(video.Bitrate.Value, Is.EqualTo(4_321));
                    Assert.That(video.DestinationSize.Value, Is.EqualTo(new PixelSize(32, 32)));
                    Assert.That(output.Loudness.Value, Is.EqualTo(-16));
                });
            }

            Success(await client.CallToolAsync("delete_export_preset", new Dictionary<string, object?> { ["name"] = "Panel" }));
            Assert.That(store.Items, Is.EqualTo(new[] { saved }));
        }
        finally
        {
            TestShell.Extensions.RemoveExtensions(int.MaxValue - 71);
        }
    }

    [AvaloniaTest]
    public async Task Another_computer_makes_the_file_and_what_it_lacks_is_told_first()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var there = new FrameEncoder();
        await app.AddAsync("Studio PC", there);
        await app.AddAsync("Old PC", new FrameEncoder(), isLinked: false);
        (_, Scene scene, _) = await TestShell.OpenNewSceneAsync("agent-computer", duration: MediaTime.FromSeconds(1));
        var here = new FrameEncoder();
        TestShell.Extensions.AddExtensions(int.MaxValue - 72, [here]);
        try
        {
            await using var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig());
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            string output = Path.Combine(_folder, "movie.frames");

            JsonObject listed = Success(await client.CallToolAsync("list_export_options"));
            JsonObject job = Success(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", output), ("computer", "studio pc"), ("startSeconds", 0.5), ("background", true))));
            JsonObject ended = await WaitForJobAsync(client, job["jobId"]!.GetValue<string>());

            Assert.Multiple(() =>
            {
                Assert.That(
                    listed["computers"]!.AsArray().Select(computer => (computer!["name"]!.GetValue<string>(), computer["isReady"]!.GetValue<bool>())),
                    Is.EquivalentTo(new[] { ("Studio PC", true), ("Old PC", false) }));
                Assert.That(ended["state"]!.GetValue<string>(), Is.EqualTo("completed"), ended.ToJsonString());
                Assert.That(ended["result"]!["computer"]!.GetValue<string>(), Is.EqualTo("studio pc"));
                Assert.That(ended["result"]!["frames"]!.GetValue<int>(), Is.EqualTo(15));
                Assert.That((there.Started, here.Started), Is.EqualTo((1, 0)));
                Assert.That(new FileInfo(output).Length, Is.Positive);
                Assert.That(app.Exports.HasExportOf(scene.Id.Value), Is.False, "no queue waits for it");
            });

            AssertError(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", output), ("computer", "Old PC"), ("confirmOverwrite", true))), ErrorCode.ValidationRejected);
            AssertError(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", output), ("computer", "Nobody"), ("confirmOverwrite", true))), ErrorCode.ValidationRejected);

            AssertError(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", output), ("computer", "Studio PC"), ("renderScale", 1.5), ("confirmOverwrite", true))), ErrorCode.ValidationRejected);

            // The user stops it, and the agent hears who did.
            there.Release = new TaskCompletionSource().Task;
            JsonObject held = Success(await client.CallToolAsync("export_video", Target(scene,
                ("outputPath", output), ("computer", "Studio PC"), ("confirmOverwrite", true), ("background", true))));
            await HeadlessTestHelpers.WaitUntilAsync(() => there.Started == 2, TestLimits.Hang, "The export did not start.");
            IRunningOutput running = TestShell.Editor.RunningOutputs.Value.Single();
            Assert.That(running.IsByAgent, Is.True);
            running.Stop();
            JsonObject stopped = await WaitForJobAsync(client, held["jobId"]!.GetValue<string>());
            Assert.That(stopped["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.StoppedByUser), stopped.ToJsonString());
        }
        finally
        {
            TestShell.Extensions.RemoveExtensions(int.MaxValue - 72);
        }
    }

    // The host of the agents ends before the exports on other computers do, as when Beutl closes.
    [AvaloniaTest]
    public async Task The_end_of_the_host_leaves_the_export_to_the_other_computer()
    {
        await using AppWithComputers app = await AppWithComputers.StartAsync();
        var release = new TaskCompletionSource();
        var there = new FrameEncoder { Release = release.Task };
        await app.AddAsync("Studio PC", there);
        (_, Scene scene, _) = await TestShell.OpenNewSceneAsync("agent-closing", duration: MediaTime.FromSeconds(1));
        TestShell.Extensions.AddExtensions(int.MaxValue - 73, [new FrameEncoder()]);
        try
        {
            string output = Path.Combine(_folder, "movie.frames");
            await using (var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig()))
            {
                await host.StartAsync();
                await using McpClient client = await ConnectAsync(host);
                Success(await client.CallToolAsync("export_video", Target(scene, ("outputPath", output), ("computer", "Studio PC"), ("background", true))));
                await HeadlessTestHelpers.WaitUntilAsync(() => there.Started == 1, TestLimits.Hang, "The export did not start.");
            }

            release.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => File.Exists(output), TestLimits.Hang, "The file did not come back.");
        }
        finally
        {
            TestShell.Extensions.RemoveExtensions(int.MaxValue - 73);
        }
    }

    private static async Task<JsonObject> WaitForJobAsync(McpClient client, string jobId)
    {
        JsonObject job = null!;
        await TestLimits.UntilAsync(async () =>
        {
            job = Success(await client.CallToolAsync("read_render_job", new Dictionary<string, object?> { ["jobId"] = jobId }));
            return job["state"]!.GetValue<string>() != "running";
        });
        return job;
    }

    private static Dictionary<string, object?> Target(Scene scene, params (string Name, object? Value)[] arguments)
        => new(arguments.Select(argument => KeyValuePair.Create(argument.Name, argument.Value))) { ["sceneId"] = scene.Id.Value.ToString() };
}

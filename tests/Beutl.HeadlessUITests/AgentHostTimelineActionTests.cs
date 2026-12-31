using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Graphics.Shapes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using NAudio.Wave;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostTimelineActionTests
{
    [AvaloniaTest]
    public async Task A_combined_scene_joins_the_open_project_and_leaves_it_with_undo()
    {
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("AgentCombine");
        Element first = AddElement(scene, 0), second = AddElement(scene, 1);
        first.AddObject(new RectShape());
        second.AddObject(new RectShape());
        editor.HistoryManager.Commit("Setup");
        object? shown = TestShell.Editor.SelectedTabItem.Value;
        await using AgentHostEndpoint host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var arguments = Target(scene);
        arguments["elementIds"] = new[] { first.Id.Value.ToString(), second.Id.Value.ToString() };

        JsonObject combined = Success(await client.CallToolAsync("combine_into_scene", arguments));

        Scene made = project.Items.OfType<Scene>().Single(item => item != scene);
        string file = made.Uri!.LocalPath;
        Assert.Multiple(() =>
        {
            Assert.That(combined["sceneId"]!.GetValue<string>(), Is.EqualTo(made.Id.Value.ToString()));
            Assert.That(scene.Children.Select(element => element.Id.Value.ToString()),
                Is.EqualTo(combined["placedElementIds"]!.AsArray().Select(id => id!.GetValue<string>())));
            Assert.That(File.Exists(file), Is.True);
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(shown), "The user's tab stays in front.");
        });

        // What is inside is edited with the ID that came back.
        var inside = new Dictionary<string, object?> { ["sceneId"] = made.Id.Value.ToString() };
        Assert.That(Success(await client.CallToolAsync("read_document_summary", inside)).ToJsonString(), Does.Contain(first.Id.Value.ToString()));

        Success(await client.CallToolAsync("undo", Target(scene)));
        Assert.Multiple(() =>
        {
            Assert.That(scene.Children.Select(element => element.Id.Value), Is.EquivalentTo(new[] { first.Id.Value, second.Id.Value }));
            Assert.That(project.Items, Is.EqualTo(new[] { scene }));
            Assert.That(File.Exists(file), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Volumes_are_measured_beside_the_editor_and_changed_in_one_step()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("AgentVolumes");
        Element loud = AddTone(scene, 0.5f, layer: 0), quiet = AddTone(scene, 0.125f, layer: 1);
        editor.HistoryManager.Commit("Setup");
        int before = editor.HistoryManager.UndoCount;
        await using AgentHostEndpoint host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var arguments = Target(scene);
        arguments["elementIds"] = new[] { loud.Id.Value.ToString(), quiet.Id.Value.ToString() };
        arguments["referenceElementId"] = loud.Id.Value.ToString();

        JsonObject leveled = Success(await client.CallToolAsync("level_element_volumes", arguments));

        Assert.Multiple(() =>
        {
            Assert.That(leveled["elements"]!.AsArray().Select(element => element!["status"]!.GetValue<string>()), Is.EqualTo(new[] { "even", "changed" }));
            Assert.That(((Sound)quiet.Objects[0]).Gain.Value, Is.EqualTo(400).Within(8));
            Assert.That(((Sound)loud.Objects[0]).Gain.Value, Is.EqualTo(100));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    private static AgentHostEndpoint CreateHost() => new(TestShell.Project, TestShell.Editor, new AiAgentConfig());

    private static Dictionary<string, object?> Target(Scene scene) => new() { ["sceneId"] = scene.Id.Value.ToString() };

    private static Element AddElement(Scene scene, int layer)
    {
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = layer },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid()}.belm")),
        };
        scene.Children.Add(element);
        return element;
    }

    private static Element AddTone(Scene scene, float level, int layer)
    {
        const int SampleRate = 44100;
        string path = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid()}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2)))
        {
            for (int i = 0; i < SampleRate; i++)
            {
                float sample = level * MathF.Sin(2 * MathF.PI * 1000 * i / SampleRate);
                writer.WriteSample(sample);
                writer.WriteSample(sample);
            }
        }

        Element element = AddElement(scene, layer);
        element.AddObject(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        return element;
    }
}

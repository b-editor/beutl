using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostViewToolsTests
{
    [AvaloniaTest]
    public async Task A_place_in_another_scene_is_shown_without_an_edit()
    {
        (Project project, Scene first, _) = await TestShell.OpenNewSceneAsync("AgentShow");
        Scene second;
        using (TestShell.Editor.SuppressProjectItemActivation())
        {
            second = ProjectOperations.AddScene(project,
                new SceneCreateOptions(64, 64, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), "Second", new Rational(30)));
        }
        Element early = AddElement(second, 1), late = AddElement(second, 3);
        ProjectOperations.Save(project);
        Assert.That(TestShell.Editor.TryGetTabItem(second, out _), Is.False);
        await using AgentHostEndpoint host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        JsonObject shown = Success(await client.CallToolAsync("show_in_editor",
            Target(second, ("timeSeconds", 3.51), ("elementIds", new[] { Id(late), Id(early) }))));

        Assert.That(TestShell.Editor.SelectedTabItem.Value?.Context.Value, Is.TypeOf<EditViewModel>());
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value!;
        var selection = editor.GetRequiredService<IEditorSelection>();
        JsonObject context = Success(await client.CallToolAsync("read_editor_context"));
        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene, Is.SameAs(second));
            Assert.That(shown["shown"]!.GetValue<bool>(), Is.True);
            Assert.That(shown["playheadSeconds"]!.GetValue<double>(), Is.EqualTo(3.5));
            Assert.That(shown["playheadFrame"]!.GetValue<long>(), Is.EqualTo(105));
            Assert.That(selection.SelectedElements, Is.EquivalentTo(new[] { early, late }));
            Assert.That(selection.SelectedObject.Value, Is.SameAs(early), "The first on the timeline is the one that the properties follow.");
            Assert.That(context["playheadSeconds"]!.GetValue<double>(), Is.EqualTo(3.5));
            Assert.That(context["sceneId"]!.GetValue<Guid>(), Is.EqualTo(second.Id.Value));
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        });

        // One of the two leaves the other alone, and a time after the scene becomes its last frame.
        JsonObject end = Success(await client.CallToolAsync("show_in_editor", Target(second, ("timeSeconds", 100))));
        Assert.That(end["playheadFrame"]!.GetValue<long>(), Is.EqualTo(179));
        Assert.That(end["selectedElementIds"]!.AsArray(), Has.Count.EqualTo(2));
        JsonObject cleared = Success(await client.CallToolAsync("show_in_editor", Target(second, ("elementIds", Array.Empty<string>()))));
        Assert.That(cleared["selectedElementIds"]!.AsArray(), Is.Empty);
        Assert.That(cleared["playheadFrame"]!.GetValue<long>(), Is.EqualTo(179));

        // A scene that ends between two frames, and one that is shorter than a frame.
        second.Duration.Value = MediaTime.FromSeconds(2.01);
        Assert.That(await SeekToEndAsync(), Is.EqualTo(90));
        second.Duration.Value = MediaTime.FromSeconds(0.01);
        Assert.That(await SeekToEndAsync(), Is.EqualTo(30));

        AssertError(await client.CallToolAsync("show_in_editor", Target(second)), ErrorCode.ValidationRejected);
        AssertError(await client.CallToolAsync("show_in_editor",
            Target(first, ("timeSeconds", 1), ("elementIds", new[] { Id(early) }))), ErrorCode.StaleHandle);
        Assert.That(TestShell.Editor.SelectedTabItem.Value?.Context.Value, Is.SameAs(editor), "A refused call shows nothing.");

        async Task<long> SeekToEndAsync()
            => Success(await client.CallToolAsync("show_in_editor", Target(second, ("timeSeconds", 100))))["playheadFrame"]!.GetValue<long>();
    }

    [AvaloniaTest]
    public async Task A_project_in_the_background_stays_there_and_keeps_the_place()
    {
        (Project aside, Scene scene, EditViewModel opened) = await TestShell.OpenNewSceneAsync("AgentShowAside");
        AddElement(scene, 1);
        Assert.That(await opened.SaveAsync(), Is.True);
        string file = aside.Uri!.LocalPath;
        ProjectOperations.Save(aside);
        await TestShell.Project.CloseProjectAsync();
        (Project front, _, _) = await TestShell.OpenNewSceneAsync("AgentShowFront");
        object? tab = TestShell.Editor.SelectedTabItem.Value;
        await using AgentHostEndpoint host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        Success(await client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = file }));
        Scene loaded = TestShell.Project.Sessions.Find(file)!.Project.Items.OfType<Scene>().Single();
        Element element = loaded.Children.Single();

        JsonObject shown = Success(await client.CallToolAsync("show_in_editor",
            Target(loaded, ("timeSeconds", 1), ("elementIds", new[] { Id(element) }))));

        Assert.That(TestShell.Editor.TryGetInactiveTabs(loaded.FindHierarchicalParent<Project>()!, out EditorService.InactiveTabSet? set), Is.True);
        EditViewModel editor = set!.Items.Select(item => item.Context.Value).OfType<EditViewModel>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(shown["shown"]!.GetValue<bool>(), Is.False);
            Assert.That(shown["selectedElementIds"]!.AsArray().Single()!.GetValue<string>(), Is.EqualTo(Id(element)));
            Assert.That(editor.GetRequiredService<IEditorClock>().CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(front));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(tab));
        });
    }

    private static AgentHostEndpoint CreateHost() => new(TestShell.Project, TestShell.Editor, new AiAgentConfig());

    private static Dictionary<string, object?> Target(Scene scene, params (string Key, object? Value)[] arguments)
    {
        var target = new Dictionary<string, object?> { ["sceneId"] = scene.Id.Value.ToString() };
        foreach ((string key, object? value) in arguments) target[key] = value;
        return target;
    }

    private static string Id(Element element) => element.Id.Value.ToString();

    private static Element AddElement(Scene scene, double start)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid()}.belm")),
        };
        element.AddObject(new RectShape());
        scene.Children.Add(element);
        return element;
    }
}

using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Common;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

/// <summary>
/// An agent adds a page with timed clips through the tools of the editor that is open, as it adds any page: the editor holds the
/// Elements of the clips when the call returns, as one step of its history, and they follow the file as those of a person's add do.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlCompositionAgentAddTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <head>
        <style>
          #root { position: relative; width: 640px; height: 360px; background: #101820; }
          .clip { position: absolute; inset: 0; }
        </style>
        <script>window.__hf = { duration: 10, seek: function (t) { } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>
        </div>
        </body>
        </html>
        """;

    private static readonly string[] s_names = ["film", "intro", "title", "logo"];

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-agent-add-").FullName;
        _file = Path.Combine(_folder, "film.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public async Task TearDown()
    {
        // The editors go first: they follow the file, and what they write or read must not meet the folder as it is deleted.
        await TestReset.ResetShellAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private static AgentHostEndpoint CreateEndpoint() =>
        new(
            TestShell.Project,
            TestShell.Editor,
            AvailablePort(),
            "test-token",
            registryDirectory: Path.Combine(
                BeutlHomeIsolation.CurrentHome!,
                "html-agent-add-" + Guid.NewGuid().ToString("N")
            )
        );

    // What an agent writes to place a page: no Id, and no ClipId.
    private Dictionary<string, object?> AddArguments(Scene scene) =>
        new()
        {
            ["sceneId"] = scene.Id.Value.ToString("D"),
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                        ["Name"] = "film",
                        [nameof(Element.Start)] = 0,
                        [nameof(Element.Length)] = 10,
                        [nameof(Element.ZIndex)] = 2,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlClip)),
                                ["Name"] = "page",
                                [nameof(HtmlClip.Source)] = _file,
                            }
                        ),
                    }
                ),
            },
        };

    private static Element Named(EditViewModel editor, string name) =>
        editor.Scene.Children.Single(e => e.Name.Value == name);

    private static string?[] ClipIds(EditViewModel editor) =>
        [.. s_names.Select(name => Named(editor, name).Objects.OfType<HtmlClip>().Single().ClipId.Value)];

    [AvaloniaTest]
    public async Task The_editor_holds_the_elements_of_the_clips_when_the_call_returns_as_one_step_of_its_history()
    {
        await TestReset.ResetShellAsync();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "html-agent-add",
            640,
            360,
            30,
            duration: MediaTime.FromSeconds(10)
        );
        editor.HistoryManager.Commit();
        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        int steps = editor.HistoryManager.UndoCount;

        JsonObject response = Success(await client.CallToolAsync("apply_edit", AddArguments(scene)));
        HeadlessTestHelpers.Settle();

        Guid[] ids = [.. editor.Scene.Children.Select(e => e.Id.Value)];
        string[] created =
        [
            .. response["createdIds"]!
                .AsArray()
                .Select(item => item!)
                .Where(item => item["path"]!.GetValue<string>() == $"$/Elements[Id={item["id"]!.GetValue<string>()}]")
                .Select(item => item["name"]!.GetValue<string>()),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(s_names));
            Assert.That(ClipIds(editor), Is.EqualTo(new[] { "", "intro", "title", "logo" }));
            Assert.That(Named(editor, "film").ZIndex.Value, Is.EqualTo(2));
            Assert.That(Named(editor, "title").ZIndex.Value, Is.EqualTo(5));
            Assert.That(Named(editor, "logo").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(created, Is.EquivalentTo(s_names), "the call names the Elements it made");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1), "the page and its clips are one step");
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        }

        // The editor reads the file again a moment after the page was added, which finds nothing that it does not hold.
        await Task.Delay(800);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                editor.Scene.Children.Select(e => e.Id.Value),
                Is.EquivalentTo(ids),
                "no Element was added or taken away later"
            );
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1), "and no step of history came with it");
            Assert.That(editor.HtmlCompositions!.ReconcileAll().All(changes => changes.IsEmpty), Is.True);
        }
    }

    [AvaloniaTest]
    public async Task One_undo_takes_back_the_page_with_its_clips_and_redo_brings_them_back_to_follow_the_file()
    {
        await TestReset.ResetShellAsync();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "html-agent-add-undo",
            640,
            360,
            30,
            duration: MediaTime.FromSeconds(10)
        );
        editor.HistoryManager.Commit();
        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        Success(await client.CallToolAsync("apply_edit", AddArguments(scene)));
        HeadlessTestHelpers.Settle();

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(editor.Scene.Children, Is.Empty, "one undo takes the clips away with the page");

        editor.HistoryManager.Redo();
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(s_names));
            Assert.That(ClipIds(editor), Is.EqualTo(new[] { "", "intro", "title", "logo" }));
        }

        // What a person does to a clip is written to the file, as for Elements that were added in the editor.
        Named(editor, "title").Start.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        editor.HtmlCompositions!.Flush();
        Assert.That(
            File.ReadAllText(_file),
            Does.Contain("""<section id="title" class="clip" data-start="2" data-duration="4" data-track-index="2">""")
        );
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_each_clip_as_an_element_on_a_layer_of_its_own_after_one_call()
    {
        await TestReset.ResetShellAsync();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "html-agent-add-timeline",
            640,
            360,
            30,
            duration: MediaTime.FromSeconds(10)
        );
        editor.HistoryManager.Commit();
        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        Success(await client.CallToolAsync("apply_edit", AddArguments(scene)));
        HeadlessTestHelpers.Settle();

        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 1180,
            Height = 330,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition-agent-add", "timeline");

            string?[] shown =
            [
                .. view.GetVisualDescendants()
                    .OfType<ElementView>()
                    .Select(v => (v.DataContext as ElementViewModel)?.Model.Name.Value),
            ];
            Assert.That(shown, Is.SupersetOf(s_names));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_page_without_timed_clips_stays_one_element_in_the_editor()
    {
        string plain = Path.Combine(_folder, "card.html");
        File.WriteAllText(plain, "<!doctype html>\n<html><body><h1>Card</h1></body></html>\n");
        await TestReset.ResetShellAsync();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "html-agent-add-plain",
            640,
            360,
            30,
            duration: MediaTime.FromSeconds(10)
        );
        editor.HistoryManager.Commit();
        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        Dictionary<string, object?> arguments = AddArguments(scene);
        var element = (JsonObject)((JsonArray)((JsonObject)arguments["patch"]!)["Elements"]!)[0]!;
        ((JsonObject)((JsonArray)element["Objects"]!)[0]!)[nameof(HtmlClip.Source)] = plain;

        Success(await client.CallToolAsync("apply_edit", arguments));
        HeadlessTestHelpers.Settle();

        Element only = editor.Scene.Children.Single();
        Assert.That(only.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.Null);
    }
}

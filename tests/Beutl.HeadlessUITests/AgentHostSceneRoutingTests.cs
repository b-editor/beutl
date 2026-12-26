using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Moq;
using Reactive.Bindings;
using SkiaSharp;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostSceneRoutingTests
{
    [AvaloniaTest]
    public async Task Read_editor_context_tracks_live_selection_playhead_and_timeline_without_changing_them()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "live-context",
            720,
            480,
            24,
            duration: MediaTime.FromSeconds(6)
        );
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.Uri = new Uri(scene.Uri!, $"{element.Id.Value:N}.belm");
        var shape = new RectShape();
        element.Objects.Add(shape);
        scene.Children.Add(element);
        var clock = editor.GetRequiredService<IEditorClock>();
        var selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(element);
        clock.Seek(MediaTime.FromSeconds(1.5));

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var tool = (await client.ListToolsAsync()).Single(tool => tool.Name == "read_editor_context");
        Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
        Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("sceneId", out _), Is.False);

        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.IsSelected.Value = true;
        var timelineView = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = timelineView,
            Width = 400,
            Height = 300,
        };
        window.Show();
        try
        {
            timeline.Options.Value = timeline.Options.Value with
            {
                Scale = 2,
                Offset = new System.Numerics.Vector2((float)(2 * FrameNumberHelper.SecondWidth), 0),
            };
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = timelineView.FindControl<ScrollViewer>("ContentScroll")!;
            await HeadlessTestHelpers.WaitUntilAsync(() => scroll.Viewport.Width > 0);
            JsonObject context = Success(await client.CallToolAsync("read_editor_context"));
            Assert.Multiple(() =>
            {
                Assert.That(context["sceneId"]!.GetValue<Guid>(), Is.EqualTo(scene.Id.Value));
                Assert.That(
                    context["selectedElementIds"]!.AsArray().Select(value => value!.GetValue<Guid>()),
                    Is.EqualTo(new[] { element.Id.Value })
                );
                Assert.That(context["selectedObjectId"], Is.Null);
                Assert.That(context["playheadSeconds"]!.GetValue<double>(), Is.EqualTo(1.5));
                Assert.That(context["playheadFrame"]!.GetValue<long>(), Is.EqualTo(36));
                Assert.That(
                    context["timeline"]!["startSeconds"]!.GetValue<double>(),
                    Is.EqualTo(scroll.Offset.X.PixelToTime(2).ToSeconds())
                );
                Assert.That(
                    context["timeline"]!["endSeconds"]!.GetValue<double>(),
                    Is.EqualTo((scroll.Offset.X + scroll.Viewport.Width).PixelToTime(2).ToSeconds())
                );
                Assert.That(context["timeline"]!["zoom"]!.GetValue<float>(), Is.EqualTo(2));
                Assert.That(selection.SelectedObject.Value, Is.SameAs(element));
                Assert.That(SelectedScene(), Is.SameAs(scene));
            });

            selection.Select(shape);
            clock.Seek(MediaTime.FromSeconds(2));
            timelineView.IsVisible = false;
            Assert.That(timeline.IsSelected.Value, Is.True, "A selected tab can still have a hidden view.");
            JsonObject updated = Success(await client.CallToolAsync("read_editor_context"));
            Assert.Multiple(() =>
            {
                Assert.That(updated["selectedObjectId"]!.GetValue<Guid>(), Is.EqualTo(shape.Id.Value));
                Assert.That(updated["playheadFrame"]!.GetValue<long>(), Is.EqualTo(48));
                Assert.That(updated["timeline"], Is.Null);
            });
        }
        finally
        {
            window.Close();
            timelineView.DataContext = null;
        }

        await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: false);
        AssertError(await client.CallToolAsync("read_editor_context"), ErrorCode.NoActiveEditorSession);
    }

    [AvaloniaTest]
    public async Task Read_editor_context_does_not_report_a_cached_viewport_without_a_visible_timeline()
    {
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("hidden-live-context");
        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.IsSelected.Value = true;
        timeline.ViewportWidth.Value = 400;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        JsonObject context = Success(await client.CallToolAsync("read_editor_context"));
        Assert.That(context["timeline"], Is.Null);
    }

    // get_started lists the Elements of the scene it is given, without changing the visible editor, and answers as before without one.
    [AvaloniaTest]
    public async Task Get_started_lists_the_elements_of_the_scene_it_is_given()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var seed = Target(second.Id.Value);
        seed["schemaVersion"] = "1";
        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = "[Beutl.ProjectSystem]:Element",
                    ["Name"] = "Title",
                    ["Start"] = "00:00:01",
                    ["Length"] = "00:00:03",
                }
            ),
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element title = second.Children.Single();

        var getStarted = (await client.ListToolsAsync()).Single(tool => tool.Name == "get_started").JsonSchema;
        JsonObject given = Success(await client.CallToolAsync("get_started", Target(second.Id.Value)));
        JsonObject without = Success(await client.CallToolAsync("get_started"));

        Assert.Multiple(() =>
        {
            Assert.That(getStarted.GetProperty("properties").TryGetProperty("sceneId", out _), Is.True);
            Assert.That(
                getStarted.TryGetProperty("required", out JsonElement required)
                    && required.EnumerateArray().Any(item => item.GetString() == "sceneId"),
                Is.False
            );
            Assert.That(given["project"]!["scene"]!.GetValue<string>(), Is.EqualTo("Second"));
            Assert.That(given["project"]!["elementCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(
                given["project"]!["elements"]![0]!.GetValue<string>(),
                Does.StartWith("Title | 1-4 s |").And.EndWith($"| Id {title.Id.Value}")
            );
            Assert.That(without.ContainsKey("project"), Is.False);
            Assert.That(SelectedScene(), Is.SameAs(first), "Asking for a scene's Elements must not activate its tab.");
        });
    }

    [AvaloniaTest]
    public async Task Scene_calls_require_a_target_and_preserve_the_visible_editor()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);
        var visibleTab = TestShell.Editor.SelectedTabItem.Value;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var tools = await client.ListToolsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Does.Not.Contain("attach_active_editor"));
            string[] sceneTools =
            [
                "apply_edit",
                "read_document",
                "search_elements",
                "undo",
                "render_still",
                "add_scene",
                "save_project",
                "split_elements",
                "slip_elements",
                "ripple_delete",
                "ripple_trim",
                "close_gap",
                "duplicate_elements",
                "roll_elements",
                "slide_elements",
                "split_on_silence",
                "split_on_cuts",
                "find_gaps",
                "close_all_gaps",
                "save_object_template",
                "apply_object_template",
                "import_subtitles",
                "list_subtitles",
                "export_subtitles",
                "list_markers",
                "add_marker",
                "edit_marker",
                "remove_marker",
                "compare_scene_with_media",
            ];
            foreach (string name in sceneTools)
            {
                JsonElement schema = tools.Single(tool => tool.Name == name).JsonSchema;
                Assert.That(
                    schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()),
                    Does.Contain("sceneId").And.Not.Contain("session"),
                    name
                );
                Assert.That(schema.GetProperty("properties").TryGetProperty("session", out _), Is.False, name);
            }
            JsonElement detectSchema = tools.Single(tool => tool.Name == "detect_cuts").JsonSchema;
            Assert.Multiple(() =>
            {
                Assert.That(detectSchema.GetProperty("properties").TryGetProperty("sceneId", out _), Is.True);
                string?[] requiredFields = detectSchema.TryGetProperty("required", out JsonElement detectRequired)
                    ? detectRequired.EnumerateArray().Select(item => item.GetString()).ToArray()
                    : [];
                Assert.That(requiredFields, Does.Not.Contain("sceneId"));
            });
        });

        JsonObject listing = Success(await client.CallToolAsync("list_scenes"));
        Assert.Multiple(() =>
        {
            Assert.That(
                listing["scenes"]!.AsArray().Select(scene => scene!["sceneId"]!.GetValue<string>()),
                Is.EquivalentTo(new[] { first.Id.Value.ToString(), second.Id.Value.ToString() })
            );
            Assert.That(listing["activeSceneId"]!.GetValue<string>(), Is.EqualTo(first.Id.Value.ToString()));
            Assert.That(TestShell.Editor.TryGetTabItem(second, out _), Is.False);
        });

        var missingTarget = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject { ["Name"] = "wrong" },
        };
        AssertError(await client.CallToolAsync("apply_edit", missingTarget), ErrorCode.ValidationRejected);
        AssertError(await client.CallToolAsync("read_document", Target(Guid.NewGuid())), ErrorCode.StaleHandle);
        var unknown = Target(second.Id.Value);
        unknown["unexpected"] = true;
        AssertError(await client.CallToolAsync("read_document", unknown), ErrorCode.ValidationRejected);
        var legacy = Target(second.Id.Value);
        legacy["session"] = first.Id.Value.ToString();
        AssertError(await client.CallToolAsync("save_project", legacy), ErrorCode.ValidationRejected);
        Assert.That(SelectedScene(), Is.SameAs(first), "Rejected calls must not activate another tab.");

        Success(await client.CallToolAsync("read_document", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(SelectedScene(), Is.SameAs(first));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(visibleTab));
            Assert.That(TestShell.Editor.TryGetTabItem(second, out var backgroundTab), Is.True);
            Assert.That(backgroundTab!.IsSelected.Value, Is.False);
        });
        Success(await client.CallToolAsync("read_document_summary", Target(first.Id.Value)));
        var seed = Target(second.Id.Value);
        seed["schemaVersion"] = "1";
        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = "[Beutl.ProjectSystem]:Element",
                    ["Start"] = "00:00:00",
                    ["Length"] = "00:00:04",
                }
            ),
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element clip = second.Children.Single();

        AssertError(await client.CallToolAsync("search_elements"), ErrorCode.ValidationRejected);
        JsonArray matches = Success(await client.CallToolAsync("search_elements", Target(second.Id.Value)))[
            "matches"
        ]!.AsArray();
        Assert.That(matches.Single()!["elementId"]!.GetValue<string>(), Is.EqualTo(clip.Id.Value.ToString()));
        Assert.That(SelectedScene(), Is.SameAs(first), "Searching the background scene must not activate its tab.");

        var split = Target(second.Id.Value);
        split["elementIds"] = new[] { clip.Id.Value.ToString() };
        split["timeSeconds"] = 2;
        Assert.That(Success(await client.CallToolAsync("split_elements", split))["changed"]!.GetValue<bool>(), Is.True);
        Assert.That(second.Children, Has.Count.EqualTo(2));
        Assert.That(clip.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        JsonObject undo = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(second.Children.Single(), Is.SameAs(clip));
        Assert.That(clip.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));

        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = "[Beutl.ProjectSystem]:Element",
                    ["Start"] = "00:00:04.5",
                    ["Length"] = "00:00:00.5",
                }
            ),
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element follower = second.Children.Single(element => element != clip);
        var gapArgs = Target(second.Id.Value);
        JsonObject gap = Success(await client.CallToolAsync("find_gaps", gapArgs))["gaps"]!
            .AsArray()
            .Single()!
            .AsObject();
        Assert.That(gap["startSeconds"]!.GetValue<double>(), Is.EqualTo(4));
        Assert.That(gap["endSeconds"]!.GetValue<double>(), Is.EqualTo(4.5));
        Assert.That(
            Success(await client.CallToolAsync("close_all_gaps", gapArgs))["closedGapCount"]!.GetValue<int>(),
            Is.EqualTo(1)
        );
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        undo = Success(await client.CallToolAsync("undo", gapArgs));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));

        clip.AddObject(new SceneSound { ReferencedScene = { Value = first } });
        var silence = Target(second.Id.Value);
        silence["elementIds"] = new[] { clip.Id.Value.ToString() };
        silence["mode"] = "delete_silence";
        Assert.That(
            Success(await client.CallToolAsync("split_on_silence", silence))["changed"]!.GetValue<bool>(),
            Is.True
        );
        Assert.That(second.Children.Single(), Is.SameAs(follower));
        undo = Success(await client.CallToolAsync("undo", gapArgs));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(second.Children, Does.Contain(clip));
        Assert.That(SelectedScene(), Is.SameAs(first));
        JsonObject status = Success(await client.CallToolAsync("read_operation_status"));
        Assert.That(
            status["hasActiveSession"]!.GetValue<bool>(),
            Is.False,
            "A new request must not inherit a previous call's scene binding."
        );
    }

    [AvaloniaTest]
    public async Task Subtitle_tools_use_the_background_scene_and_its_undo_history()
    {
        (Scene first, Scene second, string directory) = await CreateScenesAsync();
        string path = Path.Combine(directory, "captions.srt");
        await File.WriteAllTextAsync(
            path,
            """
            1
            00:00:01,234 --> 00:00:01,800
            On the second scene

            2
            00:00:01,500 --> 00:00:02,456
            Overlapping caption
            """
        );
        second.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var import = Target(second.Id.Value);
        import["path"] = path;
        AssertError(
            await client.CallToolAsync("import_subtitles", new Dictionary<string, object?> { ["path"] = path }),
            ErrorCode.ValidationRejected
        );
        string[] ids = Success(await client.CallToolAsync("import_subtitles", import))["createdElementIds"]!
            .AsArray()
            .Select(item => item!.GetValue<string>())
            .ToArray();
        JsonArray cues = Success(await client.CallToolAsync("list_subtitles", Target(second.Id.Value)))[
            "cues"
        ]!.AsArray();
        JsonArray firstCues = Success(await client.CallToolAsync("list_subtitles", Target(first.Id.Value)))[
            "cues"
        ]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(cues.Select(cue => cue!["elementId"]!.GetValue<string>()), Is.EqualTo(ids));
            Assert.That(cues.Select(cue => cue!["layer"]!.GetValue<int>()), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(cues[0]!["text"]!.GetValue<string>(), Is.EqualTo("On the second scene"));
            Assert.That(cues[0]!["startSeconds"]!.GetValue<double>(), Is.EqualTo(1.234).Within(0.000001));
            Assert.That(firstCues, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        string outputPath = Path.Combine(directory, "captions.vtt");
        var export = Target(first.Id.Value);
        export["outputPath"] = outputPath;
        export["elementIds"] = ids;
        AssertError(await client.CallToolAsync("export_subtitles", export), ErrorCode.StaleHandle);
        Assert.That(File.Exists(outputPath), Is.False);
        export["sceneId"] = second.Id.Value.ToString();
        Assert.That(
            Success(await client.CallToolAsync("export_subtitles", export))["cueCount"]!.GetValue<int>(),
            Is.EqualTo(2)
        );
        Assert.That(await File.ReadAllTextAsync(outputPath), Does.Contain("00:00:01.234 --> 00:00:01.800"));

        JsonObject undone = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(undone["applied"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That(second.Children, Is.Empty);
            Assert.That(second.IsLayerLocked(0), Is.True);
            Assert.That(first.Children, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    public async Task Marker_tools_route_to_the_target_scene_without_changing_selection()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        AddRectangle(second, new SolidColorBrush(Colors.Blue));
        Element element = second.Children.Single();
        RectShape shape = element.Objects.OfType<RectShape>().Single();

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var add = Target(second.Id.Value);
        add["elementTimeSeconds"] = 0.5;
        add["elementId"] = element.Id.Value.ToString();
        add["objectId"] = shape.Id.Value.ToString();
        add["propertyName"] = nameof(RectShape.Width);
        add["name"] = "Check width";
        add["note"] = "Needs tweak";
        string markerId = Success(await client.CallToolAsync("add_marker", add))["marker"]!["id"]!.GetValue<string>();

        JsonArray secondMarkers = Success(await client.CallToolAsync("list_markers", Target(second.Id.Value)))[
            "markers"
        ]!.AsArray();
        JsonArray firstMarkers = Success(await client.CallToolAsync("list_markers", Target(first.Id.Value)))[
            "markers"
        ]!.AsArray();

        var edit = Target(second.Id.Value);
        edit["markerId"] = markerId;
        edit["note"] = "Done";
        Success(await client.CallToolAsync("edit_marker", edit));

        var remove = Target(second.Id.Value);
        remove["markerId"] = markerId;
        Success(await client.CallToolAsync("remove_marker", remove));

        Assert.Multiple(() =>
        {
            Assert.That(secondMarkers, Has.Count.EqualTo(1));
            Assert.That(secondMarkers[0]!["scope"]!.GetValue<string>(), Is.EqualTo("property"));
            Assert.That(secondMarkers[0]!["targetResolved"]!.GetValue<bool>(), Is.True);
            Assert.That(firstMarkers, Is.Empty);
            Assert.That(element.Markers, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0].Note.Value, Is.EqualTo("Done"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    public async Task Object_templates_can_be_saved_and_applied_in_a_background_scene()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        var sourceBrush = new SolidColorBrush(Colors.Lime);
        var originalBrush = new SolidColorBrush(Colors.Red);
        AddRectangle(first, new SolidColorBrush(Colors.Blue));
        AddRectangle(second, sourceBrush);
        RectShape source = second.Children.Single().Objects.OfType<RectShape>().Single();
        var target = new RectShape { Fill = { Value = originalBrush } };
        second.Children.Single().AddObject(target);

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var save = Target(first.Id.Value);
        save["objectId"] = sourceBrush.Id.Value.ToString();
        save["name"] = "Background brush";
        AssertError(await client.CallToolAsync("save_object_template", save), ErrorCode.StaleHandle);

        save["sceneId"] = second.Id.Value.ToString();
        string templateId = Success(await client.CallToolAsync("save_object_template", save))[
            "templateId"
        ]!.GetValue<string>();
        JsonObject listed = Success(
            await client.CallToolAsync("list_templates", new Dictionary<string, object?> { ["baseType"] = "Brush" })
        );
        Assert.That(
            listed["templates"]!.AsArray().Any(item => item!["templateId"]!.GetValue<string>() == templateId),
            Is.True
        );

        var apply = Target(second.Id.Value);
        apply["templateId"] = templateId;
        apply["objectId"] = target.Id.Value.ToString();
        apply["propertyName"] = nameof(target.Fill);
        JsonObject applied = Success(await client.CallToolAsync("apply_object_template", apply));
        Assert.Multiple(() =>
        {
            Assert.That(applied["objectId"]!.GetValue<string>(), Is.EqualTo(target.Fill.Value!.Id.Value.ToString()));
            Assert.That(((SolidColorBrush)target.Fill.Value!).Color.Value, Is.EqualTo(Colors.Lime));
            Assert.That(source.Fill.Value, Is.SameAs(sourceBrush));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        JsonObject undone = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.That(undone["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(target.Fill.Value, Is.SameAs(originalBrush));
        Assert.That(SelectedScene(), Is.SameAs(first));
    }

    [AvaloniaTest]
    public async Task Grouped_timeline_edits_use_the_background_scenes_undo_history()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);

        Element[] clips =
        [
            AddClip(0, 1, 0),
            AddClip(1, 2, 0),
            AddClip(3, 2, 0),
            AddClip(0, 1, 1),
            AddClip(1, 2, 1),
            AddClip(3, 2, 1),
        ];
        var group = ImmutableHashSet.Create(clips[1].Id.Value, clips[4].Id.Value);
        second.Groups.Add(group);
        string anchor = clips[1].Id.Value.ToString();
        TimeRange[] before = clips.Select(element => element.Range).ToArray();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        (string Tool, (string Key, object Value)[] Arguments, int AffectedCount)[] edits =
        [
            ("duplicate_elements", [("elementIds", new[] { anchor }), ("timeSeconds", 0), ("layer", 2)], 2),
            ("ripple_trim", [("elementId", anchor), ("edge", "end"), ("timeSeconds", 2.5), ("includeLinked", true)], 4),
            ("roll_elements", [("elementId", anchor), ("edge", "end"), ("deltaSeconds", 0.5)], 4),
            ("slide_elements", [("elementIds", new[] { anchor }), ("deltaSeconds", 0.5)], 6),
        ];
        foreach (var (tool, arguments, affectedCount) in edits)
        {
            var request = Target(second.Id.Value);
            foreach (var (key, value) in arguments)
                request[key] = value;

            JsonObject edit = Success(await client.CallToolAsync(tool, request));
            Assert.That(edit["changed"]!.GetValue<bool>(), Is.True, tool);
            string resultKey = tool == "duplicate_elements" ? "createdElementIds" : "changedElementIds";
            Assert.That(edit[resultKey]!.AsArray(), Has.Count.EqualTo(affectedCount), tool);
            if (tool == "duplicate_elements")
                Assert.That(second.Groups, Has.Count.EqualTo(2));
            else
                Assert.That(clips[4].Range, Is.Not.EqualTo(before[4]), tool);

            JsonObject undo = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
            Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1), tool);
            Assert.That(undo["undoCount"]!.GetValue<int>(), Is.Zero, tool);
            Assert.That(second.Children, Is.EquivalentTo(clips), tool);
            Assert.That(clips.Select(element => element.Range), Is.EqualTo(before), tool);
            Assert.That(second.Groups.Single(), Is.EqualTo(group));
            Assert.That(SelectedScene(), Is.SameAs(first));
        }

        Element AddClip(double start, double length, int layer)
        {
            var element = new Element
            {
                Start = { Value = MediaTime.FromSeconds(start) },
                Length = { Value = MediaTime.FromSeconds(length) },
                ZIndex = { Value = layer },
            };
            element.Uri = new Uri(second.Uri!, $"{element.Id.Value:N}.belm");
            second.Children.Add(element);
            return element;
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Copied_scenes_with_duplicate_ids_are_listed_with_a_warning_and_refused_for_editing(bool inProject)
    {
        (Scene first, _, string directory) = await CreateScenesAsync();
        string originalPath = first.Uri!.LocalPath;
        string copiedPath = Path.Combine(directory, "copied.scene");
        File.Copy(originalPath, copiedPath);
        if (!inProject)
        {
            await TestShell.Project.CloseProjectAsync();
            TestShell.MainViewModel.MenuBar.OpenFileCore(originalPath);
        }
        TestShell.MainViewModel.MenuBar.OpenFileCore(copiedPath);
        HeadlessTestHelpers.Settle();

        Scene[] scenes = TestShell.Project.CurrentProject.Value is { } project
            ? project.Items.OfType<Scene>().ToArray()
            : TestShell
                .Editor.TabItems.Select(tab => tab.Context.Value)
                .OfType<EditViewModel>()
                .Select(editor => editor.Scene)
                .ToArray();
        Scene original = scenes.Single(scene => scene.Uri!.LocalPath == originalPath);
        Scene copied = scenes.Single(scene => scene.Uri!.LocalPath == copiedPath);
        Assert.Multiple(() =>
        {
            Assert.That(copied, Is.Not.SameAs(original));
            Assert.That(
                copied.Id.Value,
                Is.EqualTo(original.Id.Value),
                "Reproduce an imported copy's persisted ID collision."
            );
            Assert.That(SelectedScene(), Is.SameAs(copied));
        });
        Guid sharedId = original.Id.Value;
        string originalName = original.Name.Value;
        string copiedName = copied.Name.Value;
        var visibleTab = TestShell.Editor.SelectedTabItem.Value;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        // Both copies are listed, so the other scenes stay reachable, and a warning says why their ID is refused.
        JsonObject listed = Success(await client.CallToolAsync("list_scenes"));
        Assert.Multiple(() =>
        {
            Assert.That(
                listed["scenes"]!
                    .AsArray()
                    .Count(scene => scene!["sceneId"]!.GetValue<string>() == sharedId.ToString()),
                Is.EqualTo(2)
            );
            Assert.That(listed["warnings"]!.AsArray().Single()!.GetValue<string>(), Does.Contain(sharedId.ToString()));
        });
        AssertError(await client.CallToolAsync("read_document", Target(sharedId)), ErrorCode.ValidationRejected);
        var arguments = Target(sharedId);
        arguments["schemaVersion"] = "1";
        arguments["patch"] = new JsonObject { ["Name"] = "Wrong scene edited" };
        AssertError(await client.CallToolAsync("apply_edit", arguments), ErrorCode.ValidationRejected);
        Assert.Multiple(() =>
        {
            Assert.That(original.Name.Value, Is.EqualTo(originalName));
            Assert.That(copied.Name.Value, Is.EqualTo(copiedName));
            Assert.That(original.Id.Value, Is.EqualTo(sharedId));
            Assert.That(copied.Id.Value, Is.EqualTo(sharedId));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(visibleTab));
        });

        await TestShell.Editor.CloseTabItem(visibleTab!, saveChanges: false);
        TestShell.Project.CurrentProject.Value?.Items.Remove(copied);
        TestShell.Editor.ActivateTabItem(original);
        HeadlessTestHelpers.Settle();
        JsonObject listing = Success(await client.CallToolAsync("list_scenes"));
        Assert.That(
            listing["scenes"]!.AsArray().Count(scene => scene!["sceneId"]!.GetValue<string>() == sharedId.ToString()),
            Is.EqualTo(1)
        );
        await RenameAsync(client, original, "Original edited after removing the copy");
        Assert.That(original.Name.Value, Is.EqualTo("Original edited after removing the copy"));
    }

    [AvaloniaTest]
    public async Task Scene_calls_reject_targets_while_project_tabs_are_disposing()
    {
        (Scene first, Scene second, string directory) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);
        Project project = TestShell.Project.CurrentProject.Value!;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enabled = new ReactivePropertySlim<bool>(true);
        var context = TestShell.CreateEditorContextMock();
        context
            .Setup(x => x.GetService(typeof(Beutl.Configuration.GlobalConfiguration)))
            .Returns(TestShell.Configuration);
        context.Setup(x => x.GetService(typeof(Beutl.Media.FontManager))).Returns(TestShell.FontManager);
        context.Setup(x => x.GetService(typeof(Beutl.Media.Decoding.DecoderRegistry))).Returns(TestShell.Decoders);
        context.Setup(x => x.GetService(typeof(Beutl.Services.INotificationService))).Returns(TestShell.Notifications);
        context
            .SetupGet(editor => editor.Object)
            .Returns(new Scene { Uri = new Uri(Path.Combine(directory, "disposing.scene")) });
        context.SetupGet(editor => editor.Extension).Returns(SceneEditorExtension.Instance);
        context.SetupGet(editor => editor.IsEnabled).Returns(enabled);
        context
            .Setup(editor => editor.DisposeAsync())
            .Returns(async () =>
            {
                disposalStarted.TrySetResult();
                await releaseDisposal.Task;
            });
        TestShell.Editor.TabItems.Insert(0, new EditorTabItem(context.Object));

        Task closing = TestShell.Project.CloseProjectAsync();
        try
        {
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentTransition, Is.Not.Null);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(TestShell.Editor.TabItems, Is.Empty);
            });

            AssertError(
                await client.CallToolAsync("read_document", Target(second.Id.Value)),
                ErrorCode.NoActiveEditorSession
            );
            var arguments = Target(first.Id.Value);
            arguments["schemaVersion"] = "1";
            arguments["patch"] = new JsonObject { ["Name"] = "Edit during close" };
            AssertError(await client.CallToolAsync("apply_edit", arguments), ErrorCode.NoActiveEditorSession);
            Assert.That(TestShell.Editor.TabItems, Is.Empty, "Rejected calls must not escape the close snapshot.");
        }
        finally
        {
            releaseDisposal.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(TestShell.Editor.TabItems, Is.Empty);
            Assert.That(first.Name.Value, Is.EqualTo("First"));
        });
    }

    [AvaloniaTest]
    public async Task Live_calls_on_the_active_project_succeed_while_a_background_project_unloads()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        Project active = TestShell.Project.CurrentProject.Value!;
        string activeFile = active.Uri!.LocalPath;

        Project background = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                "BgUnload",
                TestShell.NewWorkspace("bg-unload-mcp")
            )
        )!;
        HeadlessTestHelpers.Settle();

        await TestShell.Project.OpenProject(activeFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(active));
        Assert.That(TestShell.Project.Sessions.Find(background), Is.Not.Null);

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var closePaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task> holdBackgroundClose = async (context, ct) =>
        {
            if (ReferenceEquals(context.Session.Project, background))
            {
                closePaused.TrySetResult();
                await releaseClose.Task.WaitAsync(ct);
            }
        };

        TestShell.Project.ClosingPreparing += holdBackgroundClose;
        Task<bool> backgroundClose = TestShell.Project.TryCloseProjectAsync(
            background,
            ProjectService.ProjectCloseIntent.SaveChanges
        );
        try
        {
            await closePaused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentTransition, Is.Not.Null);
                Assert.That(TestShell.Project.IsTransitionAffecting(background), Is.True);
                Assert.That(TestShell.Project.IsTransitionAffecting(active), Is.False);
            });

            await RenameAsync(client, first, "Edited during background unload");
            Assert.That(first.Name.Value, Is.EqualTo("Edited during background unload"));
            Assert.That((await client.CallToolAsync("read_document", Target(second.Id.Value))).IsError, Is.Not.True);
        }
        finally
        {
            releaseClose.TrySetResult();
            TestShell.Project.ClosingPreparing -= holdBackgroundClose;
            Assert.That(await backgroundClose.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        }
    }

    [AvaloniaTest]
    public async Task Background_scene_binding_rejects_calls_during_a_worktree_mutation()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);
        var visibleTab = TestShell.Editor.SelectedTabItem.Value;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        using (TestShell.Editor.SuspendEditors())
        using (IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            Assert.That(
                TestShell.Project.CurrentTransition,
                Is.Null,
                "Exercise editor-open admission independently of the project-transition check."
            );
            AssertError(
                await client.CallToolAsync("read_document", Target(second.Id.Value)),
                ErrorCode.NoActiveEditorSession
            );
            var arguments = Target(second.Id.Value);
            arguments["schemaVersion"] = "1";
            arguments["patch"] = new JsonObject { ["Name"] = "Lost edit" };
            AssertError(await client.CallToolAsync("apply_edit", arguments), ErrorCode.NoActiveEditorSession);
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Editor.TryGetTabItem(second, out _), Is.False);
                Assert.That(second.Name.Value, Is.EqualTo("Second"));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(visibleTab));
            });
        }

        await RenameAsync(client, second, "Second edited");
        Assert.Multiple(() =>
        {
            Assert.That(second.Name.Value, Is.EqualTo("Second edited"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    [TestCase(42)]
    [TestCase("not-a-guid")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task Invalid_scene_targets_do_not_fall_back_to_the_visible_scene(object sceneId)
    {
        (Scene first, _, _) = await CreateScenesAsync();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var arguments = new Dictionary<string, object?>
        {
            ["sceneId"] = sceneId,
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject { ["Name"] = "Wrong target" },
        };
        AssertError(await client.CallToolAsync("apply_edit", arguments), ErrorCode.ValidationRejected);
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo("First"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    public async Task Concurrent_clients_keep_scene_edits_and_history_independent()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        await using McpClient otherClient = await ConnectAsync(host);

        await Task.WhenAll(
            RenameAsync(client, first, "First edited"),
            RenameAsync(otherClient, second, "Second edited")
        );
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo("First edited"));
            Assert.That(second.Name.Value, Is.EqualTo("Second edited"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        TestShell.Editor.ActivateTabItem(first);
        Success(await otherClient.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo("First edited"));
            Assert.That(second.Name.Value, Is.EqualTo("Second"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
        Success(await client.CallToolAsync("redo", Target(second.Id.Value)));
        Success(await otherClient.CallToolAsync("read_history", Target(first.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(second.Name.Value, Is.EqualTo("Second edited"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        editor.IsEnabled.Value = false;
        try
        {
            var arguments = Target(first.Id.Value);
            arguments["schemaVersion"] = "1";
            arguments["patch"] = new JsonObject { ["Name"] = "Disabled edit" };
            AssertError(await client.CallToolAsync("apply_edit", arguments), ErrorCode.NoActiveEditorSession);
            Assert.That(first.Name.Value, Is.EqualTo("First edited"));
        }
        finally
        {
            editor.IsEnabled.Value = true;
        }
    }

    [AvaloniaTest]
    public async Task Project_lifecycle_and_composition_plans_do_not_select_later_request_targets()
    {
        await TestReset.ResetShellAsync();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        string path = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "stateless-" + Guid.NewGuid().ToString("N"),
            "project.bep"
        );
        JsonObject created = Success(
            await client.CallToolAsync(
                "create_project",
                new Dictionary<string, object?>
                {
                    ["path"] = path,
                    ["width"] = 640,
                    ["height"] = 360,
                    ["frameRate"] = 30,
                    ["duration"] = "00:00:05",
                }
            )
        );
        string firstId = created["summary"]!["scenes"]![0]!["sceneId"]!.GetValue<string>();
        // The editor showed no project, so the new one is shown.
        Scene firstScene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(firstScene);
        var firstEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var timelineDock = firstEditor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!;
        timelineDock.Proportion = timelineDock.CollapsedProportion = 0.35;
        var arguments = Target(Guid.Parse(firstId));
        arguments["width"] = 640;
        arguments["height"] = 360;
        arguments["start"] = "00:00:00";
        arguments["duration"] = "00:00:05";
        arguments["name"] = "Second";
        JsonObject added = Success(await client.CallToolAsync("add_scene", arguments));
        Guid secondId = Guid.Parse(added["sceneId"]!.GetValue<string>());
        Assert.That(SelectedScene(), Is.SameAs(firstScene));
        Scene secondScene = TestShell
            .Project.CurrentProject.Value!.Items.OfType<Scene>()
            .Single(scene => scene.Id.Value == secondId);
        Assert.That(TestShell.Editor.TryGetTabItem(secondScene, out var secondTab), Is.True);
        var secondEditor = (EditViewModel)secondTab!.Context.Value;
        Assert.That(secondEditor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!.Proportion, Is.EqualTo(0.35));
        AssertError(await client.CallToolAsync("read_document"), ErrorCode.ValidationRejected);

        Success(await client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = path }));
        Assert.That(SelectedScene().Id.Value.ToString(), Is.EqualTo(firstId));
        var planArguments = Target(secondId);
        planArguments["name"] = "kinetic-ribbon-title";
        JsonObject plan = Success(await client.CallToolAsync("plan_composition", planArguments));
        string planId = plan["planId"]!.GetValue<string>();
        var wrongScene = Target(Guid.Parse(firstId));
        wrongScene["planId"] = planId;
        AssertError(await client.CallToolAsync("apply_composition", wrongScene), ErrorCode.StaleHandle);
        var applyArguments = Target(secondId);
        applyArguments["planId"] = planId;
        Success(await client.CallToolAsync("apply_composition", applyArguments));
        Assert.Multiple(() =>
        {
            Assert.That(SelectedScene(), Is.SameAs(firstScene));
            Assert.That(secondScene.Children, Is.Not.Empty);
            Assert.That(firstScene.Children, Is.Empty);
        });
        JsonObject save = Success(await client.CallToolAsync("save_project", Target(secondId)));
        Assert.That(save["saved"]!.GetValue<bool>(), Is.False, "Live persistence remains the editor's responsibility.");
    }

    [AvaloniaTest]
    public async Task Rendering_uses_the_requested_scene_without_changing_the_visible_scene()
    {
        (Scene first, Scene second, string directory) = await CreateScenesAsync();
        AddRectangle(first, Brushes.Red);
        AddRectangle(second, Brushes.Lime);
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        string output = Path.Combine(directory, "second.png");
        var arguments = Target(second.Id.Value);
        arguments["outputPath"] = output;
        arguments["returnImageContent"] = false;
        JsonObject rendered = Payload(await client.CallToolAsync("render_still", arguments));
        if (rendered["error"]?["code"]?.GetValue<string>() == ErrorCode.RenderingUnavailable)
            Assert.Ignore(rendered.ToJsonString());
        Assert.That(rendered["isSuccess"]!.GetValue<bool>(), Is.True, rendered.ToJsonString());
        Assert.That(SelectedScene(), Is.SameAs(first));
        using SKBitmap bitmap = SKBitmap.Decode(output);
        Assert.That(bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2), Is.EqualTo(SKColors.Lime));

        if (Environment.GetEnvironmentVariable("BEUTL_SCENE_CAPTURE_PATH") is { Length: > 0 } capturePath)
        {
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            var window = new Window
            {
                Content = new EditView { DataContext = editor },
                Width = 1280,
                Height = 800,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(5);
                using WriteableBitmap? frame = window.CaptureRenderedFrame();
                Assert.That(frame, Is.Not.Null);
                frame!.Save(capturePath, PngBitmapEncoderOptions.Default);
                TestContext.Out.WriteLine($"Scene UI capture: {capturePath}");
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
    }

    private static async Task<(Scene First, Scene Second, string Directory)> CreateScenesAsync()
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "scene-routing-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        Project project = (
            await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "First", directory)
        )!;
        Scene first = project.Items.OfType<Scene>().Single();
        first.Name.Value = "First";
        Scene second = ProjectOperations.AddScene(
            project,
            new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Second")
        );
        ProjectOperations.Save(project);
        TestShell.Editor.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();
        return (first, second, directory);
    }

    private static void AddRectangle(Scene scene, Brush fill)
    {
        var element = new Element
        {
            Name = { Value = scene.Name.Value + " rectangle" },
            Length = { Value = scene.Duration.Value },
        };
        element.AddObject(
            new RectShape
            {
                Width = { Value = 640 },
                Height = { Value = 360 },
                Fill = { Value = fill },
            }
        );
        scene.Children.Add(element);
    }

    private static Scene SelectedScene() =>
        ((EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value).Scene;

    private static AgentHostEndpoint CreateHost() => new(TestShell.Project, TestShell.Editor, new AiAgentConfig());

    private static Dictionary<string, object?> Target(Guid sceneId) => new() { ["sceneId"] = sceneId.ToString() };

    private static async Task RenameAsync(McpClient client, Scene scene, string name)
    {
        var arguments = Target(scene.Id.Value);
        arguments["schemaVersion"] = "1";
        arguments["patch"] = new JsonObject { ["Name"] = name };
        Success(await client.CallToolAsync("apply_edit", arguments));
    }
}

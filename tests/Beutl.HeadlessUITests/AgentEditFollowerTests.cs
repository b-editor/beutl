using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PreviewSettingsTab;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Dock.Model.Controls;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentEditFollowerTests
{
    [AvaloniaTest]
    public async Task An_agent_edit_keeps_an_auto_hidden_pinned_property_tab_on_the_edge()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            fixture.Editor.Player.OpenPreviewSettings.Execute();
            fixture.Select(fixture.Far);
            var pinned = fixture.PropertyTabs.Single();
            pinned.IsPinned.Value = true;
            fixture.Select(fixture.Near);
            var front = fixture.FrontTool(DockAnchor.Right);
            var dock = fixture.Editor.DockHost;
            var tab = dock.FindDockable(pinned)!;
            dock.Factory.PinDockable(tab);
            Assert.That(front, Is.InstanceOf<ElementPropertyTabViewModel>().And.Not.SameAs(pinned));

            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            await HeadlessTestHelpers.WaitUntilAsync(() => fixture.Selection.Value == fixture.Far);
            Assert.Multiple(() =>
            {
                Assert.That(dock.FindFrontTool(pinned), Is.Null);
                Assert.That(fixture.FrontTool(DockAnchor.Right), Is.SameAs(front));
                Assert.That(dock.Layout.Value.PinnedDock?.ActiveDockable, Is.Null);
                Assert.That(pinned.IsPinned.Value, Is.True);
                Assert.That(pinned.Element.Value, Is.SameAs(fixture.Far));
                Assert.That(dock.FindDockable(pinned), Is.SameAs(tab));
                Assert.That(dock.IsAutoHidden(pinned), Is.True);
                Assert.That(dock.Layout.Value.RightPinnedDockables, Does.Contain(tab));
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task An_agent_edit_selects_the_element_seeks_into_it_and_reveals_the_property()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            using var flashes = new FlashRecorder(fixture.Window);
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            HeadlessTestHelpers.Render(2);

            await HeadlessTestHelpers.WaitUntilAsync(() => fixture.Window.GetVisualDescendants().OfType<ElementView>()
                .Any(view => ((ElementViewModel)view.DataContext!).Model == fixture.Far && flashes.Targets.Contains(view.border)));

            ElementView farView = fixture.Window.GetVisualDescendants().OfType<ElementView>()
                .Single(view => ((ElementViewModel)view.DataContext!).Model == fixture.Far);
            ElementPropertyTabViewModel properties = fixture.Editor.FindToolTab<ElementPropertyTabViewModel>()!;
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far));
                Assert.That(fixture.Clock.Value, Is.EqualTo(fixture.Far.Start.Value), "The playhead moves the least to show the element.");
                Assert.That(properties.Items.Single()!.Model, Is.SameAs(fixture.FarRect));
                Assert.That(flashes.Targets, Does.Contain(farView.border), "The timeline clip flashes.");
                Assert.That(flashes.Targets.Any(target => target.FindAncestorOfType<ElementPropertyTabView>() is not null
                                                          && IsRowOf(target, fixture.FarRect.Width)),
                    Is.True, "The edited property's row flashes.");
            });

            await fixture.WaitForScrollAsync();
            Assert.That(fixture.Timeline.Options.Value.Offset.Y, Is.GreaterThan(0), "The timeline scrolls to the element's layer.");
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task An_edit_goes_to_its_own_element_when_a_sound_comes_first()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            var sound = new Element
            {
                Name = { Value = "sound" },
                Start = { Value = MediaTime.Zero },
                Length = { Value = MediaTime.FromSeconds(2) },
                ZIndex = { Value = 1 },
                Uri = new Uri(Path.Combine(fixture.Directory, "sound.belm"))
            };
            sound.AddObject(new SourceSound { Source = { Value = SoundSource.Open(Path.Combine(fixture.Directory, "beat.wav")) } });
            fixture.Editor.Scene.Children.Insert(0, sound);
            HeadlessTestHelpers.Settle();

            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            await HeadlessTestHelpers.WaitUntilAsync(() => fixture.Selection.Value is not null);

            Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far));
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Editing_a_keyframe_seeks_to_it_and_undo_returns_to_the_edit()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            var animation = new KeyFrameAnimation<float>();
            var first = new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } };
            var second = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1.5) }, Value = { Value = 100 } };
            animation.KeyFrames.Add(first, out _);
            animation.KeyFrames.Add(second, out _);
            fixture.FarRect.Opacity.SetKeyFrameAnimation(animation);
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            var keyFrames = new JsonArray(new JsonObject { ["Id"] = second.Id.Value.ToString(), ["Value"] = 40 });
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject
            {
                ["Animations"] = new JsonObject { ["Opacity"] = new JsonObject { ["KeyFrames"] = keyFrames } }
            })));
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(second.Value.Value, Is.EqualTo(40));
                Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far));
                Assert.That(fixture.Clock.Value, Is.EqualTo(fixture.Far.Start.Value + second.KeyTime.Value));
            });

            fixture.Select(fixture.Near);
            fixture.Seek(MediaTime.Zero);
            Success(await client.CallToolAsync("undo", Target(fixture.Editor.Scene.Id.Value)));
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(second.Value.Value, Is.EqualTo(100));
                Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far));
                Assert.That(fixture.Clock.Value, Is.EqualTo(fixture.Far.Start.Value + second.KeyTime.Value));
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_multi_step_undo_follows_the_last_reverted_edit()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, fixture.Near, new JsonObject { ["Width"] = 150 })));
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, fixture.Far, new JsonObject { ["Width"] = 200 })));
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, fixture.Near, new JsonObject { ["Height"] = 150 })));
            HeadlessTestHelpers.Render(2);
            fixture.Select(null);

            Dictionary<string, object?> undo = Target(fixture.Editor.Scene.Id.Value);
            undo["steps"] = 2;
            Success(await client.CallToolAsync("undo", undo));
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(fixture.FarRect.Width.Value, Is.EqualTo(100));
                Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far), "Follows the last edit the undo reverted.");
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The tool in front can be the agent's own tab, which the user reads while it works. Only the timeline, the selection
    // and the playhead go to the edit then.
    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task A_property_tab_that_is_not_in_front_stays_as_it_is(bool closed, bool anotherInFrontElsewhere)
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            ElementPropertyTabViewModel properties = fixture.PropertyTabs.Single();
            int reveals = 0;
            using IDisposable revealing = properties.RevealRequested.Subscribe(_ => reveals++);
            Assert.That(fixture.Editor.DockHost.OpenToolTabFromExtension(PreviewSettingsTabExtension.Instance, target: null), Is.True);
            if (closed)
                fixture.Editor.CloseToolTab(properties);
            if (anotherInFrontElsewhere)
            {
                var pinned = new ElementPropertyTabViewModel(fixture.Editor) { Element = { Value = fixture.Near } };
                pinned.IsPinned.Value = true;
                Assert.That(fixture.Editor.DockHost.OpenToolTab(pinned, fixture.DockOf(DockAnchor.Left)), Is.True);
            }

            HeadlessTestHelpers.Render(5);
            IToolContext? left = fixture.FrontTool(DockAnchor.Left);
            IToolContext? right = fixture.FrontTool(DockAnchor.Right);
            Assert.That(right, Is.InstanceOf<PreviewSettingsTabViewModel>());
            ElementPropertyTabViewModel[] propertyTabs = fixture.PropertyTabs;
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            // The element is selected by now, which must not bring the tab back either.
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 300 })));
            HeadlessTestHelpers.Render(60);
            await fixture.WaitForScrollAsync();

            Assert.Multiple(() =>
            {
                Assert.That(fixture.FrontTool(DockAnchor.Right), Is.SameAs(right));
                Assert.That(fixture.FrontTool(DockAnchor.Left), Is.SameAs(left));
                Assert.That(fixture.PropertyTabs, Is.EqualTo(propertyTabs), "No property tab opens.");
                Assert.That(reveals, Is.Zero);
                Assert.That(fixture.Selection.Value, Is.SameAs(fixture.Far));
                Assert.That(fixture.Clock.Value, Is.EqualTo(fixture.Far.Start.Value));
            });
            if (!closed)
                Assert.That(properties.Element.Value, Is.SameAs(fixture.Far), "The tab shows the selection once the user brings it forward.");
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The tab that comes forward covers another property tab alone, as when the user selects the element.
    [AvaloniaTest]
    public async Task A_pinned_property_tab_in_front_gives_way_to_the_edited_element()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            fixture.Select(fixture.Near);
            ElementPropertyTabViewModel pinned = fixture.PropertyTabs.Single();
            pinned.IsPinned.Value = true;
            HeadlessTestHelpers.Render(5);
            Assert.That(fixture.FrontTool(DockAnchor.Right), Is.SameAs(pinned));
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            using var flashes = new FlashRecorder(fixture.Window);
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            HeadlessTestHelpers.Render(5);

            Assert.Multiple(() =>
            {
                Assert.That(pinned.Element.Value, Is.SameAs(fixture.Near));
                Assert.That((fixture.FrontTool(DockAnchor.Right) as ElementPropertyTabViewModel)?.Element.Value, Is.SameAs(fixture.Far));
                Assert.That(flashes.Targets.Any(target => IsRowOf(target, fixture.FarRect.Width)),
                    Is.True, "The tab that opened flashes the edited row.");
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Render_still_moves_the_playhead_to_the_rendered_frame()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            string output = Path.Combine(fixture.Directory, "frame.png");
            Dictionary<string, object?> arguments = Target(fixture.Editor.Scene.Id.Value);
            arguments["outputPath"] = output;
            arguments["timeSeconds"] = 13.25;
            JsonObject rendered = Payload(await client.CallToolAsync("render_still", arguments));
            if (rendered["error"]?["code"]?.GetValue<string>() != ErrorCode.RenderingUnavailable)
            {
                Assert.That(rendered["isSuccess"]!.GetValue<bool>(), Is.True, rendered.ToJsonString());
                Assert.That(File.Exists(output), Is.True);
            }

            await fixture.WaitForScrollAsync();
            Assert.That(fixture.Clock.Value, Is.EqualTo(MediaTime.FromSeconds(13.25).RoundToFrame(new Rational(30), MidpointRounding.AwayFromZero)));
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Nothing_moves_while_following_is_off()
    {
        Fixture fixture = await CreateFixtureAsync(follow: false);
        try
        {
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            using var flashes = new FlashRecorder(fixture.Window);
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            Dictionary<string, object?> arguments = Target(fixture.Editor.Scene.Id.Value);
            arguments["outputPath"] = Path.Combine(fixture.Directory, "frame.png");
            arguments["timeSeconds"] = 13.25;
            await client.CallToolAsync("render_still", arguments);
            HeadlessTestHelpers.Render(60);

            Assert.Multiple(() =>
            {
                Assert.That(fixture.FarRect.Width.Value, Is.EqualTo(200));
                Assert.That(fixture.Selection.Value, Is.Null);
                Assert.That(fixture.Clock.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(fixture.Timeline.Options.Value.Offset.X, Is.Zero);
                Assert.That(flashes.Targets, Is.Empty);
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // An edit replaces the transform and the brushes of what it writes, also those that it leaves as they were.
    [AvaloniaTest]
    public async Task An_edit_is_marked_by_what_it_changed_also_while_following_is_off()
    {
        Fixture fixture = await CreateFixtureAsync(follow: false);
        try
        {
            AgentEditMarks marks = fixture.Editor.GetRequiredService<AgentEditMarks>();
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, fixture.Near, new JsonObject { ["Width"] = 200 })));
            AgentElementEdit edit = marks.Marks.Value.Single().Latest.Single();
            Assert.Multiple(() =>
            {
                Assert.That(edit.Element, Is.SameAs(fixture.Near));
                Assert.That(edit.Properties, Is.EqualTo(new[] { GraphicsStrings.Width }));
                Assert.That(fixture.Selection.Value, Is.Null);
            });

            JsonObject translate = CoreSerializer.SerializeToJsonObject(new TranslateTransform(30, 0));
            translate.Remove("Id");
            var moved = new JsonObject { ["Children"] = new JsonArray(translate) };
            Success(await client.CallToolAsync("apply_edit", Patch(fixture, fixture.Near, new JsonObject { ["Transform"] = moved })));
            Assert.That(marks.Marks.Value.Single().Latest.Single().Properties, Is.EqualTo(new[] { GraphicsStrings.Position }));

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Height"] = 50 })));
            Assert.Multiple(() =>
            {
                Assert.That(marks.Marks.Value.Single().Latest.Single().Element, Is.SameAs(fixture.Far));
                Assert.That(marks.Marks.Value.Single().Touched.Keys, Is.EquivalentTo(new[] { fixture.Near, fixture.Far }));
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Following an edit in a project kept in the background would move the user into that project, or leave its selection
    // and playhead changed for when they return to it (#4939). Nothing moves.
    [AvaloniaTest]
    public async Task An_edit_in_a_project_kept_in_the_background_moves_nothing()
    {
        Fixture fixture = await CreateFixtureAsync(follow: true);
        try
        {
            await TestShell.Project.OpenProject(TwoMainWindows.WriteProject("follow-other"));
            HeadlessTestHelpers.Settle();
            var shown = TestShell.Editor.SelectedTabItem.Value;
            Project? shownProject = TestShell.Project.CurrentProject.Value;
            await using AgentHostEndpoint host = fixture.CreateHost();
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Success(await client.CallToolAsync("apply_edit", Patch(fixture, new JsonObject { ["Width"] = 200 })));
            Dictionary<string, object?> arguments = Target(fixture.Editor.Scene.Id.Value);
            arguments["outputPath"] = Path.Combine(fixture.Directory, "frame.png");
            arguments["timeSeconds"] = 13.25;
            Success(await client.CallToolAsync("render_still", arguments));
            HeadlessTestHelpers.Render(60);

            Assert.Multiple(() =>
            {
                Assert.That(fixture.FarRect.Width.Value, Is.EqualTo(200));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shownProject));
                Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(shown));
                Assert.That(fixture.Selection.Value, Is.Null);
                Assert.That(fixture.Clock.Value, Is.EqualTo(MediaTime.Zero));
            });
        }
        finally
        {
            fixture.Window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Records each control in the window that is given an adorner, which is how EditFlash outlines it. The outline
    // comes down once its pulse has played, on wall-clock time a loaded run can use up before it looks, so check what
    // was flashed rather than what still is.
    private sealed class FlashRecorder : IDisposable
    {
        private readonly IDisposable _subscription;

        public FlashRecorder(Window window)
        {
            _subscription = AdornerLayer.AdornedElementProperty.Changed.Subscribe(e =>
            {
                if (e.NewValue.GetValueOrDefault() is Control target && TopLevel.GetTopLevel(target) == window)
                    Targets.Add(target);
            });
        }

        public List<Control> Targets { get; } = [];

        public void Dispose() => _subscription.Dispose();
    }

    internal sealed record Fixture(
        EditViewModel Editor,
        Window Window,
        Element Near,
        Element Far,
        RectShape FarRect,
        string Directory,
        AiAgentConfig Config)
    {
        public IReadOnlyReactiveProperty<CoreObject?> Selection
            => Editor.GetRequiredService<IEditorSelection>().SelectedObject;

        public IReadOnlyReactiveProperty<MediaTime> Clock => Editor.GetRequiredService<IEditorClock>().CurrentTime;

        public void Select(CoreObject? obj) => Editor.GetRequiredService<IEditorSelection>().Select(obj);

        public void Seek(MediaTime time) => Editor.GetRequiredService<IEditorClock>().Seek(time);

        public TimelineTabViewModel Timeline => Editor.FindToolTab<TimelineTabViewModel>()!;

        // An animation scrolls the timeline to the element. It goes by the time that passes, however many frames are drawn.
        public Task WaitForScrollAsync()
            => HeadlessTestHelpers.WaitUntilAsync(() => Timeline.Options.Value.Offset.X > 0, message: "The timeline did not scroll to the element.");

        public ElementPropertyTabViewModel[] PropertyTabs
            => [.. Editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext).OfType<ElementPropertyTabViewModel>()];

        public IToolDock DockOf(DockAnchor anchor) => Editor.DockHost.Factory.GetAnchoredDock(anchor)!;

        public IToolContext? FrontTool(DockAnchor anchor) => DockOf(anchor).ActiveDockable?.Context as IToolContext;

        public AgentHostEndpoint CreateHost()
            => new(TestShell.Project, TestShell.Editor, Config);
    }

    internal static async Task<Fixture> CreateFixtureAsync(bool follow)
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(BeutlHomeIsolation.CurrentHome!, "follow-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Follow", directory))!;
        Scene scene = project.Items.OfType<Scene>().Single();
        scene.Duration.Value = MediaTime.FromSeconds(20);
        Element near = AddRectangle(scene, directory, "near", MediaTime.Zero, 0);
        // Far right and far down, so the timeline has to scroll both ways to show it.
        Element far = AddRectangle(scene, directory, "far", MediaTime.FromSeconds(12), 20);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();

        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1280, Height = 800 };
        window.Show();
        HeadlessTestHelpers.Render(5);
        editor.GetRequiredService<IEditorSelection>().Select(null);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
        HeadlessTestHelpers.Render(2);

        var config = new AiAgentConfig { FollowLiveMcpEdits = { Value = follow } };
        return new Fixture(editor, window, near, far, (RectShape)far.Objects.Single(), directory, config);
    }

    private static Element AddRectangle(Scene scene, string directory, string name, MediaTime start, int zIndex)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = start },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(directory, $"{name}.belm"))
        };
        element.AddObject(new RectShape { Name = { Value = name }, Width = { Value = 100 }, Height = { Value = 100 } });
        scene.Children.Add(element);
        return element;
    }

    private static Dictionary<string, object?> Patch(Fixture fixture, JsonObject rect)
        => Patch(fixture, fixture.Far, rect);

    private static Dictionary<string, object?> Patch(Fixture fixture, Element element, JsonObject rect)
    {
        rect["Id"] = element.Objects.Single().Id.Value.ToString();
        Dictionary<string, object?> arguments = Target(fixture.Editor.Scene.Id.Value);
        arguments["schemaVersion"] = "1";
        arguments["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["Id"] = element.Id.Value.ToString(),
                ["Objects"] = new JsonArray(rect)
            })
        };
        return arguments;
    }

    // Whether the control is the row of an element property tab that edits `property`.
    private static bool IsRowOf(Control target, IProperty property)
        => target.FindAncestorOfType<ElementPropertyTabView>() is not null
           && target.DataContext is PropertyEditorViewModel row
           && row.EditedProperties.Any(adapter => ReferenceEquals(adapter.GetEngineProperty(), property));

    private static Dictionary<string, object?> Target(Guid sceneId)
        => new() { ["sceneId"] = sceneId.ToString() };
}

using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyLinkTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class GraphEditorSceneInputTests
{
    [AvaloniaTest]
    public async Task Edit_animation_on_a_following_row_opens_the_input_in_the_graph_editor()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-follower",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 65 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        editor.HistoryManager.Commit("test setup");
        var holder = (RectShape)input.Holder.Value!;
        Assert.That(holder.Opacity.GetKeyFrameAnimation(), Is.Null);

        using var host = await PropertyHost.OpenAsync(editor, element);
        Control row = await ScrollToEditorAsync(host.View, shape.Opacity);
        await ClickEditAnimationAsync(host.View, row);

        GraphEditorTabViewModel tab = editor.FindToolTab<GraphEditorTabViewModel>()!;
        Assert.Multiple(() =>
        {
            Assert.That(tab.Input.Value, Is.SameAs(input));
            Assert.That(tab.Element.Value, Is.Null);
            Assert.That(tab.Header.Value, Is.EqualTo(ToolTabHeaderHelper.Compose(Strings.GraphEditor, "Fade")));
            Assert.That(tab.TreeItems, Has.Count.EqualTo(1));
            Assert.That(tab.TreeItems[0].Name.Value, Is.EqualTo("Fade"));
            Assert.That(tab.TreeItems[0].Property, Is.SameAs(holder.Opacity));
            Assert.That(tab.SelectedTreeItem.Value, Is.SameAs(tab.TreeItems[0]));
            Assert.That(tab.SelectedAnimation.Value, Is.Not.Null);
            Assert.That(tab.SelectedAnimation.Value!.Animation, Is.SameAs(holder.Opacity.GetKeyFrameAnimation()));
        });

        var animation = (KeyFrameAnimation<float>)holder.Opacity.GetKeyFrameAnimation()!;
        var key = (KeyFrame<float>)animation.KeyFrames.Single();
        Assert.Multiple(() =>
        {
            Assert.That(key.KeyTime.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(key.Value.Value, Is.EqualTo(65f));
        });
    }

    [AvaloniaTest]
    public async Task Edit_animation_on_a_scene_input_row_opens_the_input_in_the_graph_editor()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-settings",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 45 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Scene Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        editor.HistoryManager.Commit("test setup");
        var holder = (RectShape)input.Holder.Value!;

        using var host = await SettingsHost.OpenAsync(editor);
        SceneInputItemView row = await host.RowOfAsync(input);
        await ClickEditAnimationAsync(host.View, row);

        GraphEditorTabViewModel tab = editor.FindToolTab<GraphEditorTabViewModel>()!;
        var animation = (KeyFrameAnimation<float>)holder.Opacity.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(element.Objects.Single(), Is.SameAs(shape));
            Assert.That(tab.Input.Value, Is.SameAs(input));
            Assert.That(tab.Element.Value, Is.Null);
            Assert.That(tab.Header.Value, Does.Contain("Scene Fade"));
            Assert.That(tab.TreeItems, Has.Count.EqualTo(1));
            Assert.That(tab.TreeItems[0].Name.Value, Is.EqualTo("Scene Fade"));
            Assert.That(tab.SelectedAnimation.Value?.Animation, Is.SameAs(animation));
            Assert.That(((KeyFrame<float>)animation.KeyFrames.Single()).KeyTime.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(((KeyFrame<float>)animation.KeyFrames.Single()).Value.Value, Is.EqualTo(45f));
        });
    }

    [AvaloniaTest]
    public async Task A_keyframe_added_at_the_playhead_uses_scene_time_and_the_follower_shows_it()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-playhead",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 10 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.FromSeconds(3), MediaTime.FromSeconds(4))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Scene Opacity";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 10 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(6) },
                Value = { Value = 70 },
                Easing = { Value = new LinearEasing() },
            }
        );
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");

        using var host = await GraphHost.AttachAsync(editor, scene, element, model =>
        {
            model.Input.Value = input;
            model.Select(animation);
        });
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(MediaTime.FromSeconds(4));
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.View);

        GraphEditorTreeItemViewModel row = host.Model.TreeItems.Single();
        await ClickTreeButtonAsync(host, row, "graph-animation");

        KeyFrame<float> added = animation
            .KeyFrames.OfType<KeyFrame<float>>()
            .Single(key => key.KeyTime.Value == MediaTime.FromSeconds(4));
        Assert.Multiple(() =>
        {
            Assert.That(
                animation.KeyFrames.Select(key => key.KeyTime.Value),
                Does.Not.Contain(MediaTime.FromSeconds(1))
            );
            Assert.That(
                shape.Opacity.Evaluate(new EvaluationContext(MediaTime.FromSeconds(4))),
                Is.EqualTo(added.Value.Value)
            );
            Assert.That(added.Value.Value, Is.EqualTo(50f).Within(0.001f));
        });

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        Assert.That(
            animation.KeyFrames.Select(key => key.KeyTime.Value),
            Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(6) })
        );
    }

    [AvaloniaTest]
    public async Task A_joined_input_shows_one_row_with_a_channel_for_each_value_and_separates_into_a_row_for_each()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-size",
            duration: MediaTime.FromSeconds(8)
        );
        RectShape shape = CreateSizeShape();
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Width, shape.Height], MediaTime.Zero);
        input.Name.Value = "Rectangle Size";
        SceneInputOperations.Link(input, [shape.Width, shape.Height]);
        editor.HistoryManager.Commit("test setup");
        var holder = (RectShape)input.Holder.Value!;

        using var host = await GraphHost.AttachAsync(editor, scene, element, model => model.Input.Value = input);
        GraphEditorTreeItemViewModel row = host.Model.TreeItems.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.Name.Value, Is.EqualTo("Rectangle Size"));
            Assert.That(row.HasSeparatedComponents.Value, Is.False);
            Assert.That(
                row.Children.Select(child => child.Name.Value),
                Is.EqualTo(new[] { Strings.Width, Strings.Height })
            );
            Assert.That(row.Children.Select(child => child.ChannelName), Is.EqualTo(new[] { "Width", "Height" }));
        });

        await ClickTreeButtonAsync(host, row, "graph-separation");

        Assert.Multiple(() =>
        {
            Assert.That(row.HasSeparatedComponents.Value, Is.True);
            Assert.That(row.Name.Value, Is.EqualTo("Rectangle Size"));
            Assert.That(
                row.Children.Select(child => child.Property),
                Is.EqualTo(new IProperty[] { holder.Width, holder.Height })
            );
            Assert.That(row.Children.Select(child => child.ChannelName), Is.All.Null);
        });
    }

    [AvaloniaTest]
    [TestCase(nameof(RectShape.Width))]
    [TestCase(nameof(RectShape.Height))]
    public async Task An_input_of_one_of_two_joined_properties_shows_that_one_alone(string name)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            $"scene-input-graph-{name}",
            duration: MediaTime.FromSeconds(8)
        );
        RectShape shape = CreateSizeShape();
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        IProperty property = shape.Properties.Single(candidate => candidate.Name == name);
        SceneInput input = SceneInputOperations.Create(scene, [property], MediaTime.Zero);
        input.Name.Value = "One Side";
        editor.HistoryManager.Commit("test setup");

        using var host = await GraphHost.AttachAsync(editor, scene, element, model => model.Input.Value = input);

        GraphEditorTreeItemViewModel row = host.Model.TreeItems.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.Name.Value, Is.EqualTo("One Side"));
            Assert.That(row.Property, Is.SameAs(input.GetValueProperties().Single()));
            Assert.That(row.Children, Is.Empty);
        });

        // A document can give the input the other one too.
        if (name == nameof(RectShape.Width))
            input.PropertyNames.Add(nameof(RectShape.Height));
        else
            input.PropertyNames.Insert(0, nameof(RectShape.Width));
        HeadlessTestHelpers.Settle();

        row = host.Model.TreeItems.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.Adapter, Is.InstanceOf<PropertyPair>());
            Assert.That(row.Property, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Edit_animation_on_a_color_inside_the_brush_of_an_input_opens_the_input()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-brush",
            duration: MediaTime.FromSeconds(8)
        );
        // An input of a whole brush, as a document can have.
        var brush = new SolidColorBrush(Colors.White);
        var input = new SceneInput
        {
            Name = { Value = "Card Fill" },
            PropertyNames = { nameof(RectShape.Fill) },
            Holder = { Value = new RectShape { Fill = { Value = brush } } },
        };
        scene.Inputs.Add(input);
        editor.HistoryManager.Commit("test setup");

        using var host = await SettingsHost.OpenAsync(editor);
        SceneInputItemView inputRow = await host.RowOfAsync(input);
        ToggleButton expand = inputRow
            .GetVisualDescendants()
            .OfType<BrushEditor>()
            .Single()
            .FindControl<ToggleButton>("expandToggle")!;
        await RevealHostTests.UntilSettled(host.View);
        HeadlessTestHelpers.Click(expand);
        await RevealHostTests.UntilSettled(host.View);
        await ClickEditAnimationAsync(host.View, await ScrollToRowAsync(host.View, brush.Color));

        GraphEditorTabViewModel tab = editor.FindToolTab<GraphEditorTabViewModel>()!;
        Assert.Multiple(() =>
        {
            Assert.That(tab.Input.Value, Is.SameAs(input));
            Assert.That(
                tab.SelectedAnimation.Value?.Animation,
                Is.SameAs(brush.Color.GetKeyFrameAnimation()).And.Not.Null
            );
        });
    }

    [AvaloniaTest]
    public async Task Separated_components_of_a_single_property_show_below_the_input_row()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-color",
            duration: MediaTime.FromSeconds(8)
        );
        var brush = new SolidColorBrush(Colors.White);
        var shape = new RectShape { Fill = { Value = brush } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        var animation = new KeyFrameAnimation<Color>();
        animation.KeyFrames.Add(
            new KeyFrame<Color>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = Color.FromArgb(255, 10, 20, 30) },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<Color>
            {
                KeyTime = { Value = MediaTime.FromSeconds(2) },
                Value = { Value = Color.FromArgb(255, 40, 50, 60) },
                Easing = { Value = new LinearEasing() },
            }
        );
        brush.Color.SetKeyFrameAnimation(animation);
        SceneInput input = SceneInputOperations.Create(scene, [brush.Color], MediaTime.Zero);
        input.Name.Value = "Fill Color";
        SceneInputOperations.Link(input, [brush.Color]);
        editor.HistoryManager.Commit("test setup");
        var holder = (SolidColorBrush)input.Holder.Value!;

        using var host = await GraphHost.AttachAsync(editor, scene, element, model => model.Input.Value = input);
        GraphEditorTreeItemViewModel row = host.Model.TreeItems.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.Name.Value, Is.EqualTo("Fill Color"));
            Assert.That(row.Property, Is.SameAs(holder.Color));
            Assert.That(row.HasSeparatedComponents.Value, Is.False);
        });

        await ClickTreeButtonAsync(host, row, "graph-separation");

        Assert.Multiple(() =>
        {
            Assert.That(row.Name.Value, Is.EqualTo("Fill Color"));
            Assert.That(row.HasSeparatedComponents.Value, Is.True);
            Assert.That(row.Children.Select(child => child.Parent), Is.All.SameAs(row));
            Assert.That(row.Children.Select(child => child.Property?.Name), Is.EqualTo(new[] { "R", "G", "B", "A" }));
            Assert.That(holder.Color.GetPropertyAnimation(), Is.InstanceOf<IComponentAnimation>());
        });
    }

    [AvaloniaTest]
    public async Task Renaming_an_input_updates_the_header_and_row_and_removing_it_closes_the_tab()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-rename",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 60 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 60 },
                Easing = { Value = new LinearEasing() },
            }
        );
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");

        var tab = new GraphEditorTabViewModel(editor);
        tab.Input.Value = input;
        tab.Select(animation);
        Assert.That(editor.OpenToolTab(tab), Is.True);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(tab.Header.Value, Does.Contain("Fade"));
                Assert.That(tab.TreeItems.Single().Name.Value, Is.EqualTo("Fade"));
            });

            input.Name.Value = "Renamed";
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return tab.Header.Value.Contains("Renamed", StringComparison.Ordinal)
                        && tab.TreeItems.SingleOrDefault()?.Name.Value == "Renamed";
                },
                message: "The header and row did not show the new input name."
            );

            scene.Inputs.Remove(input);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Settle();
                    return editor.FindToolTab<GraphEditorTabViewModel>() is null;
                },
                message: "The graph editor tab did not close with its input."
            );
        }
        finally
        {
            if (editor.FindToolTab<GraphEditorTabViewModel>() is { } open)
                editor.CloseToolTab(open);
        }
    }

    [AvaloniaTest]
    public async Task Writing_and_reading_the_tab_keeps_the_input_and_its_selection_and_a_gone_input_leaves_it_empty()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-json",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 70 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 70 },
                Easing = { Value = new LinearEasing() },
            }
        );
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");

        using var tab = new GraphEditorTabViewModel(editor);
        tab.Input.Value = input;
        tab.Select(animation);
        string expectedPath = $"/input:{input.Id.Value}/property:{nameof(RectShape.Opacity)}";
        var json = new JsonObject();
        tab.WriteToJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(tab.TreeItems.Single().Key, Is.EqualTo(expectedPath));
            Assert.That(json["inputId"]?.GetValue<Guid>(), Is.EqualTo(input.Id.Value));
            Assert.That(json.ContainsKey("elementId"), Is.False);
            Assert.That(json["propertyPath"]?.GetValue<string>(), Is.EqualTo(expectedPath));
            Assert.That(json["animationId"]?.GetValue<Guid>(), Is.EqualTo(animation.Id.Value));
        });

        using var restored = new GraphEditorTabViewModel(editor);
        restored.ReadFromJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Input.Value, Is.SameAs(input));
            Assert.That(restored.Element.Value, Is.Null);
            Assert.That(restored.TreeItems.Single().Name.Value, Is.EqualTo("Fade"));
            Assert.That(restored.SelectedTreeItem.Value?.Key, Is.EqualTo(expectedPath));
            Assert.That(restored.SelectedAnimation.Value?.Animation, Is.SameAs(animation));
        });

        json.Remove("propertyPath");
        using var withoutPath = new GraphEditorTabViewModel(editor);
        withoutPath.ReadFromJson(json);
        Assert.That(withoutPath.SelectedAnimation.Value?.Animation, Is.SameAs(animation));

        scene.Inputs.Remove(input);
        using var gone = new GraphEditorTabViewModel(editor);
        gone.ReadFromJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(gone.Input.Value, Is.Null);
            Assert.That(gone.Element.Value, Is.Null);
            Assert.That(gone.TreeItems, Is.Empty);
            Assert.That(gone.SelectedTreeItem.Value, Is.Null);
            Assert.That(gone.SelectedAnimation.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task The_tab_comes_back_with_the_input_after_the_project_is_reopened()
    {
        string projectFile;
        Guid inputId;
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            $"scene-input-graph-reopen-{Guid.NewGuid():N}",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 70 } };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5));
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 70 },
                Easing = { Value = new LinearEasing() },
            }
        );
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");
        inputId = input.Id.Value;
        var tab = new GraphEditorTabViewModel(editor);
        tab.Input.Value = input;
        tab.Select(animation);
        Assert.That(editor.OpenToolTab(tab), Is.True);
        projectFile = project.Uri!.LocalPath;
        Assert.That(await editor.SaveAsync(), Is.True);
        HeadlessTestHelpers.Settle();

        EditViewModel reopened = await TestShell.ReopenAsync(projectFile);
        GraphEditorTabViewModel? restored = reopened.FindToolTab<GraphEditorTabViewModel>();
        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Input.Value?.Id.Value, Is.EqualTo(inputId));
            Assert.That(restored.Element.Value, Is.Null);
            Assert.That(restored.TreeItems.Single().Name.Value, Is.EqualTo("Fade"));
            Assert.That(restored.SelectedAnimation.Value?.Animation, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task Showing_an_element_after_an_input_and_back_clears_the_other_and_an_input_tab_is_not_reused_for_an_element()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-switch",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 60 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 60 },
                Easing = { Value = new LinearEasing() },
            }
        );
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");

        var tab = new GraphEditorTabViewModel(editor);
        tab.Input.Value = input;
        tab.Select(animation);
        Assert.That(editor.OpenToolTab(tab), Is.True);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(tab.Input.Value, Is.SameAs(input));
                Assert.That(tab.Element.Value, Is.Null);
                Assert.That(tab.TreeItems, Has.Count.EqualTo(1));
                Assert.That(tab.TreeItems[0].Name.Value, Is.EqualTo("Fade"));
                Assert.That(GraphEditorTabViewModel.FindReusable(editor, element, animation), Is.Null);
                Assert.That(GraphEditorTabViewModel.FindReusable(editor, input, animation), Is.SameAs(tab));
                Assert.That(
                    GraphEditorTabViewModel.FindReusable(editor, (Element?)null, null),
                    Is.Null,
                    "A tab showing an input is not idle."
                );
            });

            tab.Element.Value = element;
            Assert.Multiple(() =>
            {
                Assert.That(tab.Element.Value, Is.SameAs(element));
                Assert.That(tab.Input.Value, Is.Null);
                Assert.That(tab.TreeItems, Is.Not.Empty);
                Assert.That(tab.TreeItems[0].Name.Value, Is.Not.EqualTo("Fade"));
                Assert.That(GraphEditorTabViewModel.FindReusable(editor, input, animation), Is.Null);
            });

            tab.Input.Value = input;
            tab.Select(animation);
            Assert.Multiple(() =>
            {
                Assert.That(tab.Input.Value, Is.SameAs(input));
                Assert.That(tab.Element.Value, Is.Null);
                Assert.That(tab.TreeItems, Has.Count.EqualTo(1));
                Assert.That(tab.TreeItems[0].Name.Value, Is.EqualTo("Fade"));
                Assert.That(tab.SelectedAnimation.Value?.Animation, Is.SameAs(animation));
                Assert.That(GraphEditorTabViewModel.FindReusable(editor, input, animation), Is.SameAs(tab));
            });

            tab.Input.Value = null;
            Assert.Multiple(() =>
            {
                Assert.That(tab.TreeItems, Is.Empty);
                Assert.That(
                    GraphEditorTabViewModel.FindReusable(editor, (Element?)null, null),
                    Is.SameAs(tab),
                    "A tab showing neither an element nor an input is idle."
                );
            });
        }
        finally
        {
            editor.CloseToolTab(tab);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Capture_an_input_with_three_keyframes(bool light)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "scene-input-graph-capture",
            duration: MediaTime.FromSeconds(8)
        );
        var shape = new RectShape { Opacity = { Value = 20 } };
        Element element = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(5))
        ).Elements.Single();
        SceneInput input = SceneInputOperations.Create(scene, [shape.Opacity], MediaTime.Zero);
        input.Name.Value = "Fade";
        SceneInputOperations.Link(input, [shape.Opacity]);
        var holder = (RectShape)input.Holder.Value!;
        var animation = new KeyFrameAnimation<float>();
        for (int i = 0; i < 3; i++)
        {
            animation.KeyFrames.Add(
                new KeyFrame<float>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(i * 2) },
                    Value = { Value = 20 + i * 30 },
                    Easing = { Value = new SplineEasing() },
                }
            );
        }
        holder.Opacity.SetKeyFrameAnimation(animation);
        editor.HistoryManager.Commit("test setup");

        using var host = await GraphHost.AttachAsync(
            editor,
            scene,
            element,
            model =>
            {
                model.Input.Value = input;
                model.Select(animation);
            },
            light: light
        );
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.View);
        HeadlessCapture.SaveIfRequested(
            host.Window,
            nameof(GraphEditorSceneInputTests),
            $"input-three-keyframes-{(light ? "light" : "dark")}"
        );

        Assert.Multiple(() =>
        {
            Assert.That(host.Model.TreeItems, Has.Count.EqualTo(1));
            Assert.That(host.Model.TreeItems[0].Name.Value, Is.EqualTo("Fade"));
            Assert.That(host.Model.TreeItems[0].Animation?.KeyFrames, Has.Count.EqualTo(3));
            Assert.That(host.Model.SelectedAnimation.Value, Is.Not.Null);
            Assert.That(host.Model.SelectedAnimation.Value!.Element, Is.Null);
        });
    }

    private static RectShape CreateSizeShape()
    {
        var width = new KeyFrameAnimation<float>();
        width.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 100 },
                Easing = { Value = new LinearEasing() },
            }
        );
        width.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(2) },
                Value = { Value = 200 },
                Easing = { Value = new LinearEasing() },
            }
        );
        var height = new KeyFrameAnimation<float>();
        height.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 50 },
                Easing = { Value = new LinearEasing() },
            }
        );
        height.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(2) },
                Value = { Value = 150 },
                Easing = { Value = new LinearEasing() },
            }
        );
        var shape = new RectShape { Width = { Value = 100 }, Height = { Value = 50 } };
        shape.Width.SetKeyFrameAnimation(width);
        shape.Height.SetKeyFrameAnimation(height);
        return shape;
    }

    private static async Task ClickEditAnimationAsync(Visual view, Control row)
    {
        PropertyEditorMenu menu = MenuOf(row);
        Button button = MenuButtonOf(menu);
        await RevealHostTests.UntilSettled(view);
        HeadlessTestHelpers.Render(3);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(2);
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        FAMenuFlyoutItem item = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(candidate => candidate.Name == "editAnimationItem");
        Assert.Multiple(() =>
        {
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(item.IsVisible, Is.True);
            Assert.That(item.IsEnabled, Is.True);
        });
        HeadlessTestHelpers.Click(item);
        if (flyout.IsOpen)
            flyout.Hide();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(view);
    }

    private static async Task ClickTreeButtonAsync(GraphHost host, GraphEditorTreeItemViewModel item, string className)
    {
        Button? button = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                button = host
                    .View.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(candidate =>
                        ReferenceEquals(candidate.DataContext, item) && candidate.Classes.Contains(className)
                    );
                return button is not null;
            },
            message: $"The {className} button of {item.Name.Value} did not appear."
        );
        button!.BringIntoView();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.View);
        Assert.That(button.IsEffectivelyVisible, Is.True);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.View);
    }

    private sealed class PropertyHost : IDisposable
    {
        private PropertyHost(Window window, ElementPropertyTabViewModel tab, ElementPropertyTabView view)
        {
            Window = window;
            Tab = tab;
            View = view;
        }

        public Window Window { get; }
        public ElementPropertyTabViewModel Tab { get; }
        public ElementPropertyTabView View { get; }

        public static async Task<PropertyHost> OpenAsync(EditViewModel editor, Element element)
        {
            editor.GetRequiredService<IEditorSelection>().Select(element);
            HeadlessTestHelpers.Settle();
            var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
            tab.Element.Value = element;
            var view = new ElementPropertyTabView { DataContext = tab };
            var window = new Window
            {
                Content = view,
                Width = 720,
                Height = 860,
                RequestedThemeVariant = ThemeVariant.Light,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                return new PropertyHost(window, tab, view);
            }
            catch
            {
                window.Close();
                tab.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Window.Close();
            Tab.Dispose();
        }
    }

    private sealed class SettingsHost : IDisposable
    {
        private SettingsHost(Window window, SceneSettingsTabViewModel tab, SceneSettingsTabView view)
        {
            Window = window;
            Tab = tab;
            View = view;
        }

        public Window Window { get; }
        public SceneSettingsTabViewModel Tab { get; }
        public SceneSettingsTabView View { get; }

        public static Task<SettingsHost> OpenAsync(EditViewModel editor)
        {
            var tab = new SceneSettingsTabViewModel(editor);
            var view = new SceneSettingsTabView { DataContext = tab };
            var window = new Window
            {
                Content = view,
                Width = 560,
                Height = 1000,
                RequestedThemeVariant = ThemeVariant.Light,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                return Task.FromResult(new SettingsHost(window, tab, view));
            }
            catch
            {
                window.Close();
                tab.Dispose();
                throw;
            }
        }

        public async Task<SceneInputItemView> RowOfAsync(SceneInput input)
        {
            SceneInputItemView? row = null;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    row = View.GetVisualDescendants()
                        .OfType<SceneInputItemView>()
                        .FirstOrDefault(view =>
                            view.DataContext is SceneInputItemViewModel item
                            && ReferenceEquals(item.Input, input)
                            && view.IsEffectivelyVisible
                            && view.Bounds.Width > 0
                        );
                    return row is not null;
                },
                message: $"The row of {input.Name.Value} did not appear."
            );
            row!.BringIntoView();
            HeadlessTestHelpers.Render(3);
            return row!;
        }

        public void Dispose()
        {
            foreach (var popup in Window.OpenedPopups.ToArray())
                popup.Close();
            Window.Close();
            Tab.Dispose();
        }
    }

    private sealed class GraphHost : IDisposable
    {
        private GraphHost(
            EditViewModel editor,
            Scene scene,
            Element element,
            GraphEditorTabViewModel model,
            GraphEditorTabView view,
            Window window
        )
        {
            Editor = editor;
            Scene = scene;
            Element = element;
            Model = model;
            View = view;
            Window = window;
        }

        public EditViewModel Editor { get; }
        public Scene Scene { get; }
        public Element Element { get; }
        public GraphEditorTabViewModel Model { get; }
        public GraphEditorTabView View { get; }
        public Window Window { get; }

        public static async Task<GraphHost> AttachAsync(
            EditViewModel editor,
            Scene scene,
            Element element,
            Action<GraphEditorTabViewModel> configure,
            bool light = false,
            int width = 960,
            int height = 640
        )
        {
            var model = new GraphEditorTabViewModel(editor);
            configure(model);
            var view = new GraphEditorTabView { DataContext = model };
            var window = new Window
            {
                Content = view,
                Width = width,
                Height = height,
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
            };
            try
            {
                window.Show();
                if (HeadlessCapture.IsRequested)
                    window.SetRenderScaling(1.5);
                HeadlessTestHelpers.Render(3);
                await RevealHostTests.UntilSettled(view);
                return new GraphHost(editor, scene, element, model, view, window);
            }
            catch
            {
                window.Close();
                model.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            View.DataContext = null;
            Window.Close();
            Model.Dispose();
        }
    }
}

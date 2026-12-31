using System.Globalization;
using System.Reactive.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The fields for the inputs of a scene in the panel of an element that shows the scene.
[TestFixture]
[NonParallelizable]
public sealed class PlacedSceneInputTests
{
    private static readonly IExpression<float> s_widthExpression = Expression.Create<float>("111 + 50 * Time");
    private static readonly IExpression<float> s_heightExpression = Expression.Create<float>("77 + 30 * Time");

    [AvaloniaTest]
    public async Task The_panel_has_the_inputs_of_the_scene_after_the_scene_and_shows_what_they_hold()
    {
        using Host host = await Host.OpenAsync();
        SceneInput width = host.AddInput("Bar width", host.Bar.Width);
        host.AddInput("Name", host.Text.Text);

        Assert.Multiple(() =>
        {
            Assert.That(host.Fields.Select(field => field.RowName), Is.EqualTo(new[] { "Bar width", "Name" }));
            Assert.That(host.Sections[1].Title, Is.EqualTo(Strings.SceneInputs));
            Assert.That(host.Sections[2].Title, Is.EqualTo(GraphicsStrings.Placement));
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100));
            Assert.That(host.IsMarked("Bar width"), Is.False);
        });

        PropertyEditorViewModel shown = host.Field("Bar width");
        ((RectShape)width.Holder.Value!).Width.Value = 130;
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(130), "The scene's value shows until the placement has its own.");
            Assert.That(host.Field("Bar width"), Is.SameAs(shown));
            Assert.That(host.Placement.InputValues, Is.Empty, "Looking at it changes nothing.");
            Assert.That(host.History.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_first_edit_gives_the_placement_its_own_value_as_one_step()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        SceneDrawable other = await host.PlaceAgainAsync();
        int steps = host.History.UndoCount;

        await host.TypeAsync("Bar width", "250");
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(250));
            Assert.That(host.ShownWidth(other), Is.EqualTo(100));
            Assert.That(((RectShape)input.Holder.Value!).Width.Value, Is.EqualTo(100), "The scene keeps its value.");
            Assert.That(host.IsMarked("Bar width"), Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        await host.TypeAsync("Bar width", "300");
        Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1), "The next edit changes the same value.");

        host.History.Undo();
        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100));
            Assert.That(host.IsMarked("Bar width"), Is.False);
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(250));
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(250));
            Assert.That(host.IsMarked("Bar width"), Is.True);
        });

        await host.TypeAsync("Bar width", "260");
        Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(260), "The field edits the value that the redo brought back.");
    }

    [AvaloniaTest]
    public async Task The_menu_goes_back_to_the_value_of_the_scene_where_it_was_changed()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        Assert.Multiple(() =>
        {
            Assert.That(host.MenuItem("Bar width", "revertToSceneValueItem").IsVisible, Is.False);
            Assert.That(host.MenuItem("Bar width", "resetItem").IsVisible, Is.False);
            Assert.That(host.MenuItem("Bar width", "copyPropertyPathItem").IsVisible, Is.False, "It is not in the project yet.");
            Assert.That(host.MenuItem("Bar width", "addMarkerItem").IsVisible, Is.False);
        });

        await host.TypeAsync("Bar width", "250");
        int steps = host.History.UndoCount;
        FAMenuFlyoutItem revert = host.MenuItem("Bar width", "revertToSceneValueItem");
        Assert.Multiple(() =>
        {
            Assert.That(revert.IsVisible, Is.True);
            Assert.That(host.MenuItem("Bar width", "resetItem").IsVisible, Is.False);
            Assert.That(host.MenuItem("Bar width", "copyPropertyPathItem").IsVisible, Is.True);
        });

        revert.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100));
            Assert.That(host.IsMarked("Bar width"), Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });

        host.History.Undo();
        host.Render();
        Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(250));
    }

    [AvaloniaTest]
    public async Task A_preview_that_ends_where_it_began_leaves_the_value_to_the_scene()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        int steps = host.History.UndoCount;
        NumberEditorViewModel<float> field = host.NumberOf("Bar width");

        field.SetCurrentValueAndGetCoerced(180);
        Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(180), "The preview is on the frame.");
        field.SetValue(100, 100);
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.IsMarked("Bar width"), Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
            Assert.That(host.History.HasPendingOperations, Is.False, "The undo of the next edit would bring the preview back.");
        });

        field = host.NumberOf("Bar width");
        field.SetCurrentValueAndGetCoerced(180);
        field.SetValue(100, 180);
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(180));
            Assert.That(host.IsMarked("Bar width"), Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });
    }

    [AvaloniaTest]
    public async Task Keyframes_of_the_scene_are_edited_at_the_times_at_which_the_placement_shows_them()
    {
        using Host host = await Host.OpenAsync(start: 3);
        host.Bar.Width.SetKeyFrameAnimation(Movement((1, 100), (3, 300)));
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        host.Scene.Start.Value = MediaTime.FromSeconds(0.5);
        host.Placement.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        host.History.Commit("test setup");

        // The first keyframe is a second into the scene, which is where the placement starts.
        host.Seek(3);
        Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100));
        host.Seek(4);
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(200));
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(200));
        });

        await host.TypeAsync("Bar width", "250");
        var own = (KeyFrameAnimation<float>)((RectShape)host.Placement.InputValues.Single().Holder.Value!).Width.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(own.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0d, 1d, 2d }));
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(250));
            Assert.That(((RectShape)input.Holder.Value!).Width.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
        });

        host.Element.Start.Value = MediaTime.FromSeconds(5);
        host.Seek(6);
        Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(250), "They move with the element.");
    }

    [AvaloniaTest]
    public async Task A_move_of_the_element_or_of_the_scene_in_it_moves_the_scenes_keyframes_in_the_field()
    {
        using Host host = await Host.OpenAsync();
        host.Bar.Width.SetKeyFrameAnimation(Movement((0, 100), (2, 300)));
        host.AddInput("Bar width", host.Bar.Width);
        host.Seek(1);
        Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(200));

        host.Placement.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(250));
        host.Element.Start.Value = MediaTime.FromSeconds(0.5);
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(200));
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(200));
            Assert.That(host.Placement.InputValues, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task An_input_that_an_expression_moves_is_followed_through_time()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        ((RectShape)input.Holder.Value!).Width.Expression = Expression.Create<float>("100 * Time");
        host.Seek(1);
        Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100).Within(0.01));
        host.Seek(1.5);
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(150).Within(0.01));
            Assert.That(host.Placement.InputValues, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task An_input_that_reads_another_one_shows_what_the_placement_gives_to_that_one()
    {
        using Host host = await Host.OpenAsync();
        SceneInput width = host.AddInput("Bar width", host.Bar.Width);
        SceneInput height = host.AddInput("Bar height", host.Bar.Height);
        ((RectShape)height.Holder.Value!).Height.Expression
            = new ReferenceExpression<float>(width.Holder.Value!.Id.Value, nameof(RectShape.Width));
        host.Render();

        await host.TypeAsync("Bar width", "250");
        Assert.That(host.NumberOf("Bar height").Value.Value, Is.EqualTo(250));
        await host.TypeAsync("Bar width", "300");
        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar height").Value.Value, Is.EqualTo(300), "Also when the value is there already.");
            Assert.That(host.IsMarked("Bar height"), Is.False);
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Keyframes_in_the_field_follow_an_offset_that_an_expression_moves()
    {
        using Host host = await Host.OpenAsync();
        host.Bar.Width.SetKeyFrameAnimation(Movement((0, 100), (4, 500)));
        host.AddInput("Bar width", host.Bar.Width);
        host.Placement.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(Time)");
        foreach ((double time, float expected) in new[] { (0.5, 200f), (1, 300), (1.5, 400) })
        {
            host.Seek(time);
            Assert.Multiple(() =>
            {
                Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(expected).Within(0.01));
                Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(expected).Within(0.01));
            });
        }
    }

    [AvaloniaTest]
    public async Task A_marker_shows_on_the_field_from_the_first_edit_on()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        await host.TypeAsync("Bar width", "250");
        host.Element.Markers.Add(new ElementMarker
        {
            ObjectId = { Value = host.Placement.InputValues.Single().Holder.Value!.Id.Value },
            PropertyName = { Value = nameof(RectShape.Width) },
        });
        host.Render();
        Assert.That(host.Control("Bar width").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Any(badge => badge is { Name: "markerBadge", IsVisible: true }), Is.True);
    }

    [AvaloniaTest]
    [TestCase("partial")]
    [TestCase("reordered")]
    public async Task A_marker_shows_on_a_partial_or_reordered_field_from_the_first_edit_on(string kind)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        if (kind == "partial")
        {
            value.PropertyNames.Add(nameof(RectShape.Width));
        }
        else
        {
            value.PropertyNames.Add(nameof(RectShape.Height));
            value.PropertyNames.Add(nameof(RectShape.Width));
        }

        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        Size before = ShownSize(field);
        field.SetValue(before, new Size(before.Width, 70));
        host.Render();
        host.Element.Markers.Add(new ElementMarker
        {
            ObjectId = { Value = host.Placement.InputValues.Single().Holder.Value!.Id.Value },
            PropertyName = { Value = nameof(RectShape.Width) },
        });
        host.Render();
        Assert.That(host.Control("Bar size").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Any(badge => badge is { Name: "markerBadge", IsVisible: true }), Is.True);
    }

    [AvaloniaTest]
    public async Task A_marker_disappears_when_a_dismissed_preview_makes_the_value_a_draft_again()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetCurrentValueAndGetCoerced(new Size(111, 70), relative: false);
        host.Render();
        host.Element.Markers.Add(new ElementMarker
        {
            ObjectId = { Value = host.Placement.InputValues.Single().Holder.Value!.Id.Value },
            PropertyName = { Value = nameof(RectShape.Width) },
        });
        host.Render();
        Assert.That(host.Control("Bar size").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Any(badge => badge is { Name: "markerBadge", IsVisible: true }), Is.True);

        field.SetValue(new Size(111, 40), new Size(111, 40));
        host.Render();
        Assert.That(host.Control("Bar size").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Any(badge => badge is { Name: "markerBadge", IsVisible: true }), Is.False);
    }

    [AvaloniaTest]
    public async Task The_fields_follow_the_list_of_the_scene_and_the_choice_of_the_scene()
    {
        using Host host = await Host.OpenAsync();
        Assert.That(host.Sections.Select(section => section.Title), Has.None.EqualTo(Strings.SceneInputs), "Without inputs there is no section.");

        SceneInput width = host.AddInput("Bar width", host.Bar.Width);
        SceneInput height = host.AddInput("Bar height", host.Bar.Height);
        PropertyEditorViewModel kept = host.Field("Bar height");
        width.Name.Value = "Wide";
        host.Scene.Inputs.Move(0, 1);
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Fields.Select(field => field.RowName), Is.EqualTo(new[] { "Bar height", "Wide" }));
            Assert.That(host.Field("Bar height"), Is.SameAs(kept));
        });

        await host.TypeAsync("Bar height", "70");
        host.Scene.Inputs.Remove(height);
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Fields.Select(field => field.RowName), Is.EqualTo(new[] { "Wide" }));
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1), "Its value stays for when the input comes back.");
        });
        host.Scene.Inputs.Insert(0, height);
        host.Render();
        Assert.That(((NumberEditorViewModel<float>)host.Field("Bar height")).Value.Value, Is.EqualTo(70));

        IExpression<Scene?>? reference = host.Placement.ReferencedScene.Expression;
        host.Placement.ReferencedScene.Expression = null;
        host.Render();
        Assert.That(host.Sections.Select(section => section.Title), Has.None.EqualTo(Strings.SceneInputs), "Without a scene there is none either.");
        host.Placement.ReferencedScene.Expression = reference;
        host.Render();
        Assert.That(host.Fields.Select(field => field.RowName), Is.EqualTo(new[] { "Bar height", "Wide" }));
    }

    [AvaloniaTest]
    public async Task A_joined_input_is_one_field_and_a_placement_in_a_group_has_the_fields_too()
    {
        var inGroup = new SceneDrawable();
        using Host host = await Host.OpenAsync(placement: inGroup, outer: new DrawableGroup { Children = { inGroup } });
        host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        using var fields = new ObjectFieldsViewModel(inGroup, host.Tab);
        var section = (PlacedSceneInputsSectionViewModel)fields.Sections.Single(item => item.Title == Strings.SceneInputs);

        var field = (PropertyEditorViewModel)section.Fields.Single();
        Assert.That(field.EngineProperties.Select(property => property.Name), Is.EqualTo(new[] { nameof(RectShape.Width), nameof(RectShape.Height) }));
        ((CombinedEditorViewModel<float, Size, (float, float)>)field).SetValue(new Size(100, 100), new Size(210, 100));
        Assert.Multiple(() =>
        {
            Assert.That(inGroup.InputValues, Has.Count.EqualTo(1));
            Assert.That(((RectShape)inGroup.InputValues.Single().Holder.Value!).Width.Value, Is.EqualTo(210));
        });
    }

    [AvaloniaTest]
    public async Task The_fields_of_a_locked_element_take_no_edits()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        await host.TypeAsync("Bar width", "250");

        host.Element.IsLocked.Value = true;
        host.Render();
        FAMenuFlyoutItem revert = host.MenuItem("Bar width", "revertToSceneValueItem");
        Assert.Multiple(() =>
        {
            Assert.That(host.Field("Bar width").CanEdit.Value, Is.False);
            Assert.That(revert.IsVisible, Is.True);
            Assert.That(revert.IsEnabled, Is.False);
        });
        revert.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task The_graph_editor_and_the_timeline_name_the_keyframes_of_a_placement_after_the_input()
    {
        using Host host = await Host.OpenAsync();
        host.Bar.Width.SetKeyFrameAnimation(Movement((0, 100), (2, 300)));
        host.AddInput("Bar width", host.Bar.Width);

        KeyFrameEditing.OpenGraphEditor(host.Field("Bar width"));
        host.Render();
        GraphEditorTabViewModel graph = host.Editor.FindToolTab<GraphEditorTabViewModel>()!;
        SceneInputValue value = host.Placement.InputValues.Single();
        IKeyFrameAnimation own = ((RectShape)value.Holder.Value!).Width.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(graph.Element.Value, Is.SameAs(host.Element));
            Assert.That(graph.SelectedTreeItem.Value?.Name.Value, Is.EqualTo("Bar width"));
            Assert.That(graph.SelectedTreeItem.Value?.Animation, Is.SameAs(own), "The scene's own keyframes are not edited.");
            Assert.That(host.History.HasPendingOperations, Is.False);
            Assert.That(ElementAnimations.ReadMenu(host.Element).Select(item => item.Label), Has.Some.EndsWith("Bar width"));
        });
    }

    [AvaloniaTest]
    public async Task The_timeline_row_takes_the_first_placement_value_that_has_properties()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        var empty = new SceneInputValue
        {
            InputId = { Value = input.Id.Value },
            Holder = { Value = new RectShape() },
        };
        var missingHolder = new SceneInputValue { InputId = { Value = input.Id.Value } };
        missingHolder.PropertyNames.Add(nameof(RectShape.Width));
        var holder = new RectShape();
        holder.Width.SetKeyFrameAnimation(Movement((0, 111), (2, 222)));
        var usable = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        usable.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(empty);
        host.Placement.InputValues.Add(missingHolder);
        host.Placement.InputValues.Add(usable);
        host.History.Commit("test setup");
        host.Render();

        Assert.That(ElementAnimations.ReadMenu(host.Element).Select(item => item.Label),
            Has.Some.EndsWith("Bar width"));
    }

    [AvaloniaTest]
    [SetUICulture("ja-JP")]
    public async Task Captures_show_the_fields_as_the_scene_has_them_changed_and_narrow()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("ja-JP");
        using var theme = new DarkBorderTheme();
        string folder = Directory.CreateTempSubdirectory("placed-inputs").FullName;
        try
        {
            using Host host = await Host.OpenAsync(name: "人物紹介", width: 400);
            var picture = new SourceImage { Source = { Value = ImageSource.Open(WritePicture(folder, "yamada.png", 60, 80, 110)) } };
            host.AddToScene(picture);
            var fill = (SolidColorBrush)host.Bar.Fill.Value!;
            host.Text.Text.Value = "山田 花子";
            host.Text.Opacity.SetKeyFrameAnimation(Movement((0, 0), (1, 100)));
            host.AddInput("名前", host.Text.Text);
            host.AddInput("写真", picture.Source);
            host.AddInput("帯の色", fill.Color);
            host.AddInput("帯の大きさ", host.Bar.Width, host.Bar.Height);
            host.AddInput("名前の不透明度", host.Text.Opacity);
            host.Seek(0.6);
            await host.CaptureAsync("same");

            string other = WritePicture(folder, "sato.png", 120, 70, 60);
            ((StringEditorViewModel)host.Field("名前")).SetValue("山田 花子", "佐藤 健");
            ((ImageSourceEditorViewModel)host.Field("写真")).SetValue(picture.Source.Value, ImageSource.Open(other));
            ((ColorEditorViewModel)host.Field("帯の色")).SetValue(fill.Color.Value, Color.FromArgb(255, 226, 108, 60));
            ((CombinedEditorViewModel<float, Size, (float, float)>)host.Field("帯の大きさ")).SetValue(new Size(100, 100), new Size(510, 90));
            host.NumberOf("名前の不透明度").SetValue(60, 36);
            await host.CaptureAsync("changed");
            Assert.That(host.Fields.Select(field => host.IsMarked(field.RowName!)), Is.All.True);

            PropertyEditor photo = host.Control("写真");
            Assert.That(photo.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text),
                Is.SupersetOf(new[] { "写真", "sato.png" }), "Two pictures cannot be told apart without the name of the input.");

            host.OpenMenu("帯の色");
            await host.CaptureAsync("menu");
            host.CloseMenus();
            host.Window.Width = 260;
            await host.CaptureAsync("narrow");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_value_that_gives_part_of_a_joined_input_shows_over_the_scene_and_keeps_its_part_after_an_edit()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)), "The frame shows the placement width and the scene height.");
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)), "The field shows what the frame draws.");
            Assert.That(host.IsMarked("Bar size"), Is.True, "The placement has a value of its own.");
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial), "Showing it changes nothing.");
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(111, 40), new Size(111, 70));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 70)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 70)));
            Assert.That(sceneHolder.Height.Value, Is.EqualTo(40), "The scene keeps its value.");
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
            RectShape edited = (RectShape)host.Placement.InputValues.Single().Holder.Value!;
            Assert.That((edited.Width.Value, edited.Height.Value), Is.EqualTo((111f, 70f)), "The width the placement had is kept.");
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial), "Undo gives back the same partial value.");
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 70)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 70)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Every_value_the_placement_can_hold_shows_as_the_frame_draws_and_an_edit_keeps_the_other_property()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var inputHolder = (RectShape)input.Holder.Value!;
        string width = nameof(RectShape.Width);
        string height = nameof(RectShape.Height);
        string[] modes = ["plain", "keyframes", "expression"];
        var givenSets = new (string Name, string[] Names)[]
        {
            ("none", []),
            (width, [width]),
            (height, [height]),
            ($"{width} and {height}", [width, height]),
            ($"{height} and {width}", [height, width]),
        };

        foreach ((double start, double offset) in new[] { (0d, 0d), (2d, 0.5d) })
        {
            host.Element.Start.Value = MediaTime.FromSeconds(start);
            host.Placement.OffsetPosition.Value = MediaTime.FromSeconds(offset);
            host.History.Commit("test setup");
            foreach ((string setName, string[] given) in givenSets)
            {
                string animated = given.Length == 0 ? width : given.Contains(width) ? width : height;
                string editedName = animated == height ? width : height;
                string otherName = editedName == width ? height : width;
                double[] times = [start + 0.5, start + 2.5];
                string[] givenModes = given.Length == 0 ? ["plain"] : modes;
                string[] sceneModes = given.Length == 2 ? ["plain"] : ["plain", "keyframes"];
                foreach (string givenMode in givenModes)
                {
                    foreach (string sceneMode in sceneModes)
                    {
                        string combination = $"{setName} given, {givenMode} given, {sceneMode} scene, start {start}, offset {offset}";
                        SetProperty(inputHolder.Width, sceneMode, 100, 40);
                        SetProperty(inputHolder.Height, sceneMode, 40, 30);
                        host.Placement.InputValues.Clear();
                        host.Placement.InputValues.Add(new SceneInputValue
                        {
                            InputId = { Value = input.Id.Value },
                            Holder = { Value = new RectShape() },
                        });
                        var missingHolder = new SceneInputValue { InputId = { Value = input.Id.Value } };
                        missingHolder.PropertyNames.Add(width);
                        host.Placement.InputValues.Add(missingHolder);
                        SceneInputValue? partial = null;
                        if (given.Length > 0)
                        {
                            var placementHolder = new RectShape
                            {
                                Width = { Value = 111 },
                                Height = { Value = 77 },
                            };
                            if (animated == width)
                                SetProperty(placementHolder.Width, givenMode, 111, 50);
                            else
                                SetProperty(placementHolder.Height, givenMode, 77, 30);

                            partial = new SceneInputValue
                            {
                                InputId = { Value = input.Id.Value },
                                Holder = { Value = placementHolder },
                            };
                            foreach (string name in given)
                                partial.PropertyNames.Add(name);
                            host.Placement.InputValues.Add(partial);
                        }

                        host.History.Commit("test setup");
                        HeadlessTestHelpers.Settle();

                        Size[] before = new Size[times.Length];
                        Size[] shownBefore = new Size[times.Length];
                        for (int i = 0; i < times.Length; i++)
                        {
                            host.Seek(times[i], renderTicks: 0);
                            before[i] = host.ShownSize(host.Placement);
                            shownBefore[i] = ShownSize(host.Field("Bar size"));
                            Size shown = shownBefore[i];
                            Assert.Multiple(() =>
                            {
                                Assert.That((double)shown.Width, Is.EqualTo(before[i].Width).Within(0.01),
                                    $"{combination}, width at {times[i]} s");
                                Assert.That((double)shown.Height, Is.EqualTo(before[i].Height).Within(0.01),
                                    $"{combination}, height at {times[i]} s");
                            });
                        }

                        Size fieldBefore = shownBefore[^1];
                        Size editNew = editedName == width
                            ? new Size(333, fieldBefore.Height)
                            : new Size(fieldBefore.Width, 333);
                        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
                        field.SetValue(fieldBefore, editNew);
                        HeadlessTestHelpers.Settle();

                        for (int i = 0; i < times.Length; i++)
                        {
                            host.Seek(times[i], renderTicks: 0);
                            Size after = host.ShownSize(host.Placement);
                            Size shown = ShownSize(host.Field("Bar size"));
                            double beforeOther = otherName == width ? before[i].Width : before[i].Height;
                            double afterOther = otherName == width ? after.Width : after.Height;
                            Assert.Multiple(() =>
                            {
                                Assert.That((double)shown.Width, Is.EqualTo(after.Width).Within(0.01),
                                    $"{combination}, field width after the edit at {times[i]} s");
                                Assert.That((double)shown.Height, Is.EqualTo(after.Height).Within(0.01),
                                    $"{combination}, field height after the edit at {times[i]} s");
                                Assert.That(afterOther, Is.EqualTo(beforeOther).Within(0.01),
                                    $"{combination}, {otherName} changed by editing {editedName} at {times[i]} s");
                            });
                        }
                    }
                }
            }
        }
    }

    [AvaloniaTest]
    [TestCase("reference")]
    [TestCase("script")]
    public async Task A_merged_value_rebinds_an_expression_that_reads_its_holder(string kind)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 } };
        holder.Width.Expression = kind == "reference"
            ? new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Height))
            : new StringExpression<float>($"GetProperty<float>(\"{holder.Id.Value}.{nameof(RectShape.Height)}\")");
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Height));
        value.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(77, 77)));

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(77, 77), new Size(77, 90));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(90, 90)), "The frame follows the edited height.");
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(90, 90)));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(77, 77)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(77, 77)));
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(90, 90)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(90, 90)));
        });
    }

    [AvaloniaTest]
    [TestCase("reference")]
    [TestCase("script")]
    public async Task An_expression_on_another_object_follows_the_placement_holder_through_edit_undo_and_redo(string kind)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 } };
        holder.Width.Expression = kind == "reference"
            ? new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Height))
            : new StringExpression<float>($"GetProperty<float>(\"{holder.Id.Value}.{nameof(RectShape.Height)}\")");
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Height));
        value.PropertyNames.Add(nameof(RectShape.Width));

        var follower = new RectShape();
        follower.Width.Expression = kind == "reference"
            ? new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Height))
            : new StringExpression<float>($"GetProperty<float>(\"{holder.Id.Value}.{nameof(RectShape.Height)}\")");
        var followerElement = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        followerElement.AddObject(follower);
        host.Editor.Scene.Children.Add(followerElement);
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        float FollowerWidth() => follower.Width.Evaluate(new EvaluationContext(MediaTime.Zero));

        Assert.Multiple(() =>
        {
            Assert.That(FollowerWidth(), Is.EqualTo(77f), "before the edit");
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(77, 77)));
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(77, 77), new Size(77, 90));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(FollowerWidth(), Is.EqualTo(90f), "after the first edit");
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(90, 90)));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(FollowerWidth(), Is.EqualTo(77f), "after undo");
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(77, 77)));
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(FollowerWidth(), Is.EqualTo(90f), "after redo");
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(90, 90)));
        });
    }

    [AvaloniaTest]
    [TestCase("switch")]
    [TestCase("grow")]
    [TestCase("shrink")]
    [TestCase("fit")]
    public async Task Changing_the_placement_values_property_names_rebuilds_the_field_and_follows_history(string change)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 }, Opacity = { Value = 33 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        if (change == "shrink")
        {
            value.PropertyNames.Add(nameof(RectShape.Width));
            value.PropertyNames.Add(nameof(RectShape.Height));
        }
        else if (change == "fit")
        {
            value.PropertyNames.Add(nameof(RectShape.Opacity));
        }
        else
        {
            value.PropertyNames.Add(nameof(RectShape.Width));
        }

        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        (float Width, float Height, bool Marked) expected = change switch
        {
            "switch" => (111, 40, true),
            "grow" => (111, 40, true),
            "shrink" => (111, 77, true),
            _ => (100, 40, false),
        };

        void AssertState((float Width, float Height, bool Marked) shown, string state)
        {
            Assert.Multiple(() =>
            {
                Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(shown.Width, shown.Height)), $"{change}: frame {state}");
                Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(shown.Width, shown.Height)), $"{change}: field {state}");
                Assert.That(host.IsMarked("Bar size"), Is.EqualTo(shown.Marked), $"{change}: mark {state}");
                Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value), $"{change}: value {state}");
            });
        }

        AssertState(expected, "before the change");

        switch (change)
        {
            case "switch":
                value.PropertyNames.Remove(nameof(RectShape.Width));
                value.PropertyNames.Add(nameof(RectShape.Height));
                expected = (100, 77, true);
                break;
            case "grow":
                value.PropertyNames.Add(nameof(RectShape.Height));
                expected = (111, 77, true);
                break;
            case "shrink":
                value.PropertyNames.Remove(nameof(RectShape.Height));
                expected = (111, 40, true);
                break;
            default:
                value.PropertyNames.Remove(nameof(RectShape.Opacity));
                value.PropertyNames.Add(nameof(RectShape.Width));
                expected = (111, 40, true);
                break;
        }

        host.History.Commit("change names");
        host.Render();
        AssertState(expected, "after the change");

        host.History.Undo();
        host.Render();
        AssertState(change switch
        {
            "switch" => (111, 40, true),
            "grow" => (111, 40, true),
            "shrink" => (111, 77, true),
            _ => (100, 40, false),
        }, "after undo");

        host.History.Redo();
        host.Render();
        AssertState(expected, "after redo");
    }

    [AvaloniaTest]
    [TestCase("name")]
    [TestCase("type")]
    public async Task A_value_whose_name_or_type_is_not_an_inputs_is_treated_as_before(string mismatch)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        SceneInputValue value;
        if (mismatch == "name")
        {
            var holder = new RectShape { Opacity = { Value = 50 } };
            value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
            value.PropertyNames.Add(nameof(RectShape.Opacity));
        }
        else
        {
            var holder = new WrongWidthHolder { Width = { Value = 222 } };
            value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
            value.PropertyNames.Add(nameof(RectShape.Width));
        }

        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.False);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(100, 40), new Size(100, 70));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.Single(), Is.Not.SameAs(value), "The first edit replaces the old kind of value.");
            RectShape edited = (RectShape)host.Placement.InputValues.Single().Holder.Value!;
            Assert.That((edited.Width.Value, edited.Height.Value), Is.EqualTo((100f, 70f)));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 70)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 70)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_value_with_a_matching_property_and_an_unmatched_one_shows_and_keeps_the_matching_part()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Opacity = { Value = 50 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Width));
        value.PropertyNames.Add(nameof(RectShape.Opacity));
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(111, 40), new Size(111, 70));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 70)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 70)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            RectShape edited = (RectShape)host.Placement.InputValues.Single().Holder.Value!;
            Assert.That((edited.Width.Value, edited.Height.Value), Is.EqualTo((111f, 70f)));
            Assert.That(sceneHolder.Height.Value, Is.EqualTo(40));
        });
    }

    [AvaloniaTest]
    public async Task A_mismatched_property_of_the_same_name_does_not_hide_the_scene_value()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new WrongWidthHolder { Width = { Value = 222 }, Height = { Value = 77 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Width));
        value.PropertyNames.Add(nameof(RectShape.Height));
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 77)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 77)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetValue(new Size(100, 77), new Size(100, 90));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 90)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 90)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            RectShape edited = (RectShape)host.Placement.InputValues.Single().Holder.Value!;
            Assert.That((edited.Width.Value, edited.Height.Value), Is.EqualTo((100f, 90f)));
            Assert.That(sceneHolder.Height.Value, Is.EqualTo(40));
        });
    }

    [AvaloniaTest]
    public async Task The_field_follows_a_partial_value_changed_from_outside()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();

        holder.Width.Value = 222;
        host.History.Commit("outside");
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(222, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(222, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(222, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(222, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Clearing_and_restoring_a_placement_values_holder_reclassifies_the_field()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });

        value.Holder.Value = null;
        host.History.Commit("clear holder");
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.False);
        });

        value.Holder.Value = new RectShape { Width = { Value = 222 } };
        host.History.Commit("restore holder");
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(222, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(222, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(value));
            Assert.That(host.History.HasPendingOperations, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_field_follows_a_scene_property_changed_while_it_shows_a_partial_value()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();

        sceneHolder.Height.Value = 70;
        sceneHolder.Width.Value = 130;
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 70)), "Only the property the placement does not give follows the scene.");
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 70)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial));
        });
    }

    [AvaloniaTest]
    public async Task Adding_a_property_to_the_input_puts_the_placement_property_over_the_scene_one()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(111));
            Assert.That(host.IsMarked("Bar width"), Is.True);
        });

        sceneHolder.Height.Value = 40;
        input.PropertyNames.Add(nameof(RectShape.Height));
        SceneInputOperations.Link(input, [host.Bar.Width, host.Bar.Height]);
        host.History.Commit("test setup");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar width")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar width"), Is.True);
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial));
        });
    }

    [AvaloniaTest]
    public async Task A_preview_that_ends_where_it_began_restores_the_partial_value_in_place_and_one_that_changes_keeps_the_whole_value()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        SceneInput other = host.AddInput("Bar opacity", host.Bar.Opacity);
        ((RectShape)other.Holder.Value!).Opacity.Value = 60;
        host.History.Commit("test setup");

        var partialHolder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = partialHolder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        var otherHolder = new RectShape { Opacity = { Value = 50 } };
        var otherValue = new SceneInputValue { InputId = { Value = other.Id.Value }, Holder = { Value = otherHolder } };
        otherValue.PropertyNames.Add(nameof(RectShape.Opacity));
        host.Placement.InputValues.Add(partial);
        host.Placement.InputValues.Add(otherValue);
        host.History.Commit("test setup");
        host.Render();
        int steps = host.History.UndoCount;

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetCurrentValueAndGetCoerced(new Size(111, 180), relative: false);
        host.Render();
        Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 180)));
        field.SetValue(new Size(111, 40), new Size(111, 40));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(2));
            Assert.That(host.Placement.InputValues.IndexOf(partial), Is.EqualTo(0), "The same partial value comes back at its place in the list.");
            Assert.That(host.Placement.InputValues[1], Is.SameAs(otherValue));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
        });

        field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetCurrentValueAndGetCoerced(new Size(111, 220), relative: false);
        field.SetValue(new Size(111, 40), new Size(111, 80));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Does.Not.Contain(partial));
            Assert.That(host.Placement.InputValues, Does.Contain(otherValue));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 80)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 80)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
            RectShape edited = (RectShape)host.Placement.InputValues.First(value => value.InputId.Value == input.Id.Value).Holder.Value!;
            Assert.That((edited.Width.Value, edited.Height.Value), Is.EqualTo((111f, 80f)));
        });
    }

    [AvaloniaTest]
    [TestCase("partial", "reference")]
    [TestCase("partial", "script")]
    [TestCase("reordered", "reference")]
    [TestCase("reordered", "script")]
    public async Task Dismissing_a_preview_of_a_partial_or_reordered_value_with_an_expression_reading_its_holder_restores_the_original(
        string shape, string kind)
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 77;
        SceneInput other = host.AddInput("Bar opacity", host.Bar.Opacity);
        ((RectShape)other.Holder.Value!).Opacity.Value = 60;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 } };
        holder.Width.Expression = kind == "reference"
            ? new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Height))
            : new StringExpression<float>($"GetProperty<float>(\"{holder.Id.Value}.{nameof(RectShape.Height)}\")");
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        if (shape == "partial")
        {
            value.PropertyNames.Add(nameof(RectShape.Width));
        }
        else
        {
            value.PropertyNames.Add(nameof(RectShape.Height));
            value.PropertyNames.Add(nameof(RectShape.Width));
        }

        var otherHolder = new RectShape { Opacity = { Value = 50 } };
        var otherValue = new SceneInputValue { InputId = { Value = other.Id.Value }, Holder = { Value = otherHolder } };
        otherValue.PropertyNames.Add(nameof(RectShape.Opacity));
        host.Placement.InputValues.Add(otherValue);
        host.Placement.InputValues.Add(value);
        host.History.Commit("test setup");
        host.Render();
        int steps = host.History.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.IndexOf(value), Is.EqualTo(1));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(77, 77)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(77, 77)));
        });

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetCurrentValueAndGetCoerced(new Size(111, 90), relative: false);
        host.Render();
        Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(90, 90)), "The preview is on the frame.");

        field.SetCurrentValueAndGetCoerced(new Size(111, 77), relative: false);
        field.EndPreview(confirmed: false);
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(2));
            Assert.That(host.Placement.InputValues[0], Is.SameAs(otherValue));
            Assert.That(host.Placement.InputValues.IndexOf(value), Is.EqualTo(1), "The original object is back at its place in the list.");
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(77, 77)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(77, 77)));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
        });
    }

    [AvaloniaTest]
    public async Task Dismissing_a_preview_and_undoing_keeps_the_placement_as_it_was()
    {
        string[] forms = ["none", "width", "height", "reversed", "unusable-before", "complete"];
        foreach (string form in forms)
        {
            using Host host = await Host.OpenAsync();
            SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
            var sceneHolder = (RectShape)input.Holder.Value!;
            sceneHolder.Width.Value = 100;
            sceneHolder.Height.Value = 40;
            SceneInput opacityInput = host.AddInput("Bar opacity", host.Bar.Opacity);
            ((RectShape)opacityInput.Holder.Value!).Opacity.Value = 60;
            host.History.Commit("test setup");

            SceneInputValue? value = null;
            if (form == "unusable-before")
            {
                host.Placement.InputValues.Add(new SceneInputValue
                {
                    InputId = { Value = input.Id.Value },
                    Holder = { Value = new RectShape() },
                });
            }
            if (form != "none")
            {
                var holder = new RectShape();
                value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
                switch (form)
                {
                    case "width":
                    case "unusable-before":
                        holder.Width.Value = 111;
                        value.PropertyNames.Add(nameof(RectShape.Width));
                        break;
                    case "height":
                        holder.Height.Value = 77;
                        value.PropertyNames.Add(nameof(RectShape.Height));
                        break;
                    case "reversed":
                        holder.Width.Value = 111;
                        holder.Height.Value = 77;
                        value.PropertyNames.Add(nameof(RectShape.Height));
                        value.PropertyNames.Add(nameof(RectShape.Width));
                        break;
                    default:
                        holder.Width.Value = 111;
                        holder.Height.Value = 77;
                        value.PropertyNames.Add(nameof(RectShape.Width));
                        value.PropertyNames.Add(nameof(RectShape.Height));
                        break;
                }
                host.Placement.InputValues.Add(value);
            }

            host.History.Commit("test setup");
            host.Editor.Scene.Duration.Value = MediaTime.FromSeconds(11);
            host.History.Commit("setup after");
            host.Render();

            Size baselineField = ShownSize(host.Field("Bar size"));
            Size baselineFrame = host.ShownSize(host.Placement);
            int baselineCount = host.Placement.InputValues.Count;
            string baselineJson = CoreSerializer.SerializeToJsonObject(host.Placement).ToJsonString();

            void AssertBaseline(string stage)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(CoreSerializer.SerializeToJsonObject(host.Placement).ToJsonString(), Is.EqualTo(baselineJson),
                        $"{form}: saved placement {stage}");
                    Assert.That(host.Placement.InputValues.Count, Is.EqualTo(baselineCount), $"{form}: value count {stage}");
                    Assert.That(host.ShownSize(host.Placement), Is.EqualTo(baselineFrame), $"{form}: frame {stage}");
                    Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(baselineField), $"{form}: field {stage}");
                });
            }

            void DismissPreview(string stage)
            {
                var currentField = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
                Size shown = ShownSize(currentField);
                currentField.SetCurrentValueAndGetCoerced(new Size(shown.Width, shown.Height + 100), relative: false);
                host.Render();
                currentField.SetValue(shown, shown);
                host.Render();
                AssertBaseline(stage);
            }

            DismissPreview($"{form}: after dismissal before immediate undo");
            host.History.Undo();
            host.Render();
            AssertBaseline($"{form}: after immediate undo");

            DismissPreview($"{form}: after second dismissal");
            NumberEditorViewModel<float> opacity = host.NumberOf("Bar opacity");
            float opacityBefore = opacity.Value.Value;
            opacity.SetValue(opacityBefore, opacityBefore + 10);
            host.Render();
            string editedJson = CoreSerializer.SerializeToJsonObject(host.Placement).ToJsonString();
            int editedCount = host.Placement.InputValues.Count;
            Size editedFrame = host.ShownSize(host.Placement);
            Size editedField = ShownSize(host.Field("Bar size"));

            void AssertEdited(string stage)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(CoreSerializer.SerializeToJsonObject(host.Placement).ToJsonString(), Is.EqualTo(editedJson),
                        $"{form}: saved placement {stage}");
                    Assert.That(host.Placement.InputValues.Count, Is.EqualTo(editedCount), $"{form}: value count {stage}");
                    Assert.That(host.ShownSize(host.Placement), Is.EqualTo(editedFrame), $"{form}: frame {stage}");
                    Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(editedField), $"{form}: field {stage}");
                });
            }

            host.History.Undo();
            host.Render();
            AssertBaseline($"{form}: after undo of another edit");
            host.History.Redo();
            host.Render();
            AssertEdited($"{form}: after redo of another edit");
            host.History.Undo();
            host.Render();
            AssertBaseline($"{form}: after final undo of another edit");
        }
    }

    // A dismissed preview leaves nothing behind: what follows it gives the same placement, frame and field as without the
    // preview, or, after a step that was committed during the preview, as that step left them.
    [AvaloniaTest]
    public async Task What_follows_a_dismissed_preview_goes_as_if_there_had_been_none()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneValue = (RectShape)input.Holder.Value!;
        sceneValue.Width.Value = 100;
        sceneValue.Height.Value = 40;
        host.AddInput("Bar opacity", host.Bar.Opacity);
        Element other = (await TestShell.AddElementAsync(
            host.Editor, () => new RectShape(), MediaTime.FromSeconds(6), MediaTime.FromSeconds(1), 5)).Elements.Single();
        // The fields without their view, which other tests show and which would take most of the time of the runs.
        host.Window.Close();
        int runs = 0;
        string running = "";

        // The element's start, whether the values have keyframes, what the panel does then and what follows: these for every
        // form of the value, and the rest, which do not turn on the form, for one of them.
        (int Start, bool Moves, string Panel, string Follow)[] each =
        [
            (1, true, "open", "edit of the same field"),
            (1, true, "other element", "undo"),
            (1, true, "other and back", "another edit"),
            // Without keyframes: the edit then writes plain values, which its redo has to bring back.
            (0, false, "open", "edit of the same field"),
        ];
        (int Start, bool Moves, string Panel, string Follow)[] once =
        [
            (1, true, "open", "undo"),
            (1, true, "open", "another edit"),
            (1, true, "other and back", "undo"),
            (0, true, "open", "edit of the same field"),
            (0, true, "other element", "another edit"),
        ];

        List<string> failures = [];
        foreach (string form in new[] { "none", "width", "height", "reversed", "unusable before", "complete" })
            foreach ((int start, bool moves) in new[] { (0, false), (0, true), (1, true) })
                foreach (string panel in new[] { "open", "other element", "other and back" })
                {
                    string? committed = null;
                    foreach (string follow in new[] { "undo", "another edit", "edit of the same field" })
                    {
                        // Without its panel, the field takes no edit.
                        if (panel == "other element" && follow == "edit of the same field") continue;

                        string context = $"{form}, element at {start} s{(moves ? "" : " without keyframes")}, panel {panel}, then {follow}";
                        try
                        {
                            string[] without = Run(form, start, moves, panel, follow, preview: false, commit: false, dismiss: false);
                            Check(context, without, Run(form, start, moves, panel, follow, preview: true, commit: false, dismiss: true));

                            // With a step committed during the preview, taking back what follows gives what that step left.
                            committed ??= Run(form, start, moves, panel, null, preview: true, commit: true, dismiss: false)[0];
                            string[] expected =
                            [
                                .. without.Select((state, i) => (follow == "undo" ? i == 1 : i is 2 or 4) ? committed : state)
                            ];
                            Check($"{context}, with a step during the preview", expected,
                                Run(form, start, moves, panel, follow, preview: true, commit: true, dismiss: true));
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"{context} ({running}): {ex.Message}");
                        }
                    }
                }

        Assert.That(failures, Is.Empty, $"{failures.Count} combinations differ, such as:\n{string.Join('\n', failures.Take(20))}");

        void Check(string context, string[] expected, string[] actual)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (actual[i] == expected[i]) continue;

                int at = 0;
                while (at < Math.Min(expected[i].Length, actual[i].Length) && expected[i][at] == actual[i][at]) at++;
                string Cut(string state) => state[Math.Max(0, at - 30)..Math.Min(state.Length, at + 60)];
                failures.Add($"{context}: state {i} is '{Cut(actual[i])}', not '{Cut(expected[i])}'");
                return;
            }
        }

        // The states of one run: after the preview and what the panel does then, and after each step that follows.
        string[] Run(string form, int start, bool moves, string panel, string? follow, bool preview, bool commit, bool dismiss)
        {
            running = $"preview {preview}, commit {commit}, dismiss {dismiss}";
            host.Tab.Element.Value = null;
            HeadlessTestHelpers.Settle();
            host.Element.Start.Value = MediaTime.FromSeconds(start);
            sceneValue.Width.SetPropertyAnimation(moves ? Movement((0, 100), (4, 500)) : null);
            sceneValue.Height.SetPropertyAnimation(moves ? Movement((0, 40), (4, 440)) : null);
            host.Placement.InputValues.Clear();
            if (form == "unusable before")
                host.Placement.InputValues.Add(new SceneInputValue { InputId = { Value = input.Id.Value } });
            if (form != "none")
            {
                var holder = new RectShape { Width = { Value = 111 }, Height = { Value = 77 } };
                holder.Width.SetPropertyAnimation(moves ? Movement((0, 111), (4, 311)) : null);
                holder.Height.SetPropertyAnimation(moves ? Movement((0, 77), (4, 277)) : null);
                var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
                value.PropertyNames.AddRange(form switch
                {
                    "height" => ["Height"],
                    "reversed" => ["Height", "Width"],
                    "complete" => ["Width", "Height"],
                    _ => ["Width"],
                });
                host.Placement.InputValues.Add(value);
            }

            host.History.Commit("setup");
            host.History.Clear();
            // A step that leaves the placement alone, for an undo right after the preview to take back.
            host.Element.Name.Value = $"run {++runs}";
            host.History.Commit("before");
            host.Tab.Element.Value = host.Element;
            host.Seek(start + 1, renderTicks: 0);

            if (preview)
            {
                CombinedEditorViewModel<float, Size, (float, float)> field = Field();
                Size held = field.GetEditingValue();
                foreach (float more in new[] { 50f, 100f })
                    field.SetCurrentValueAndGetCoerced(new Size(held.Width, held.Height + more), relative: false);
                if (commit)
                {
                    host.Element.Name.Value = $"during {runs}";
                    host.History.Commit("during");
                }

                if (dismiss)
                {
                    field.SetValue(held, held);
                    HeadlessTestHelpers.Settle();
                }
            }

            if (panel != "open")
            {
                host.Tab.Element.Value = other;
                HeadlessTestHelpers.Settle();
            }

            if (panel == "other and back")
            {
                host.Tab.Element.Value = host.Element;
                HeadlessTestHelpers.Settle();
            }

            List<string> states = [Seen(start)];
            if (follow is null) return [.. states];

            if (follow == "undo")
            {
                host.History.Undo();
                HeadlessTestHelpers.Settle();
                states.Add(Seen(start));
                return [.. states];
            }

            if (follow == "edit of the same field")
            {
                CombinedEditorViewModel<float, Size, (float, float)> field = Field();
                Size shown = field.GetEditingValue();
                // The height alone: the write that makes a value the placement's is not recorded, so of two numbers that change
                // one would still be kept.
                field.SetValue(shown, new Size(shown.Width, 70));
            }
            else if (panel == "other element")
            {
                host.Element.Name.Value = $"after {runs}";
                host.History.Commit("after");
            }
            else
            {
                NumberEditorViewModel<float> opacity = host.NumberOf("Bar opacity");
                opacity.SetValue(opacity.Value.Value, 50);
            }

            HeadlessTestHelpers.Settle();
            states.Add(Seen(start));
            foreach (bool redo in new[] { false, true, false })
            {
                _ = redo ? host.History.Redo() : host.History.Undo();
                HeadlessTestHelpers.Settle();
                running = $"preview {preview}, commit {commit}, dismiss {dismiss}, state {states.Count}";
                states.Add(Seen(start));
            }

            return [.. states];
        }

        CombinedEditorViewModel<float, Size, (float, float)> Field()
            => (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");

        // The frame, the field and its mark at two times, and the placement as the project saves it, without the Ids that
        // each run makes anew.
        string Seen(int start)
        {
            var seen = new StringBuilder();
            foreach (double time in new[] { start + 2.5, start + 1.0 })
            {
                host.Seek(time, renderTicks: 0);
                seen.Append($"frame {host.ShownSize(host.Placement)} ");
                if (ReferenceEquals(host.Tab.Element.Value, host.Element))
                {
                    PropertyEditorViewModel field = host.Field("Bar size");
                    var placed = (IPlacedSceneInputCommands)field.GetService(typeof(IPlacedSceneInputCommands))!;
                    seen.Append($"field {ShownSize(field)} marked {placed.IsChanged.Value} ");
                }
            }

            JsonObject saved = CoreSerializer.SerializeToJsonObject(host.Placement);
            RemoveIds(saved);
            return seen.Append(saved.ToJsonString()).ToString();
        }

        static void RemoveIds(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove(nameof(CoreObject.Id));
                foreach ((_, JsonNode? member) in obj)
                    RemoveIds(member);
            }
            else if (node is JsonArray array)
            {
                foreach (JsonNode? item in array)
                    RemoveIds(item);
            }
        }
    }

    // A picker's old value can be the one it previewed last. Confirming the one it began with then commits, after the
    // preview has ended.
    [AvaloniaTest]
    public async Task A_confirmation_of_the_value_that_a_preview_began_with_leaves_it_to_the_scene()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        NumberEditorViewModel<float> field = host.NumberOf("Bar width");

        field.SetCurrentValueAndGetCoerced(180);
        field.SetValue(180, 100);
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(100));
            Assert.That(host.IsMarked("Bar width"), Is.False);
        });

        host.NumberOf("Bar width").SetValue(100, 170);
        host.Render();
        Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(170));
    }

    [AvaloniaTest]
    public async Task Dismissing_repeated_previews_keeps_the_focus_and_leaves_the_next_editor_ready()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Width", host.Bar.Width);
        TextBox Box() => host.Control("Width").GetVisualDescendants().OfType<TextBox>()
            .Single(box => box.Name == "PART_InnerTextBox");
        Assert.That(Box().Focus(), Is.True);
        // A drag confirms the preview it ends where it began, and Escape or capture loss can end it unconfirmed.
        foreach (bool confirmed in new[] { false, true })
        {
            NumberEditorViewModel<float> field = host.NumberOf("Width");
            field.SetCurrentValueAndGetCoerced(180);
            field.SetCurrentValueAndGetCoerced(100);
            field.EndPreview(confirmed);
            host.Render();
            Assert.Multiple(() =>
            {
                Assert.That(host.Placement.InputValues, Is.Empty, $"confirmed={confirmed}");
                Assert.That(Box().IsFocused, Is.True, $"confirmed={confirmed}");
            });
        }

        host.NumberOf("Width").SetValue(100, 170);
        host.Render();
        Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(170));
    }

    // Typing a value back and moving on to the next number dismisses the preview. The focus stays on that number.
    [AvaloniaTest]
    public async Task A_value_typed_back_leaves_the_focus_on_the_number_that_Tab_moved_to()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneValue = (RectShape)input.Holder.Value!;
        sceneValue.Width.Value = 100;
        sceneValue.Height.Value = 40;
        host.History.Commit("test setup");
        host.Render();
        int steps = host.History.UndoCount;

        TextBox Box(string part) => host.Control("Bar size").GetVisualDescendants().OfType<TextBox>()
            .Single(box => box.Name == part);
        void Type(TextBox box, params string[] texts)
        {
            foreach (string text in texts)
            {
                box.SelectAll();
                host.Window.KeyTextInput(text);
                host.Render();
            }
        }
        void Press(Key key, PhysicalKey physical)
        {
            host.Window.KeyPress(key, RawInputModifiers.None, physical, null);
            host.Render();
        }

        Assert.That(Box("PART_InnerFirstTextBox").Focus(), Is.True);
        Type(Box("PART_InnerFirstTextBox"), "180", "100");
        Press(Key.Tab, PhysicalKey.Tab);
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
            Assert.That(Box("PART_InnerSecondTextBox").IsFocused, Is.True);
        });

        // The field that takes its place dismisses a preview the same way, and keeps what is typed after that.
        Type(Box("PART_InnerSecondTextBox"), "90", "40");
        Press(Key.Tab, PhysicalKey.Tab);
        Assert.That(host.Placement.InputValues, Is.Empty);

        Assert.That(Box("PART_InnerFirstTextBox").Focus(), Is.True);
        Type(Box("PART_InnerFirstTextBox"), "200");
        Press(Key.Enter, PhysicalKey.Enter);
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(200, 40)));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });

        // The numbers of a spring give their parts the same names, and the focus still stays on the one it was on.
        var transition = new FadeTransition();
        transition.Easing.Value = new SpringEasing();
        host.Scene.Children[0].EnterTransition.Value = transition;
        host.History.Commit("test setup");
        host.AddInput("Easing", transition.Easing);
        TextBox Spring(string number) => host.Control("Easing").GetVisualDescendants().OfType<NumberEditor<float>>()
            .Single(editor => editor.Name == number)
            .GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_InnerTextBox");

        Assert.That(Spring("PART_SpringStiffnessEditor").Focus(), Is.True);
        Type(Spring("PART_SpringStiffnessEditor"), "200", Spring("PART_SpringStiffnessEditor").Text!);
        Press(Key.Tab, PhysicalKey.Tab);
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
            Assert.That(Spring("PART_SpringDampingEditor").IsFocused, Is.True);
        });
    }

    // A drag that comes back to where it began dismisses its preview, and so does the next one on the field that takes its
    // place.
    [AvaloniaTest]
    public async Task A_drag_that_returns_leaves_the_next_field_ready_for_the_next_drag()
    {
        using Host host = await Host.OpenAsync();
        // A headless pointer moves no real one, whose movement a locked drag would follow.
        var config = new GlobalConfiguration();
        config.EditorConfig.EnablePointerLockInProperty.Value = false;
        ControlConfiguration.SetConfiguration(host.Window, config);
        host.AddInput("Bar width", host.Bar.Width);
        int presses = 0;

        void Drag(double release)
        {
            Avalonia.Controls.TextBlock name = host.Control("Bar width").GetVisualDescendants()
                .OfType<Avalonia.Controls.TextBlock>().Single(text => text.Name == "PART_HeaderTextBlock");
            // A second press at the same place would make a double click.
            Avalonia.Point from = Avalonia.VisualExtensions.TranslatePoint(
                name, new Avalonia.Point(2 + 6 * (presses++ % 2), name.Bounds.Height / 2), host.Window)!.Value;
            host.Window.MouseDown(from, MouseButton.Left);
            // The drag begins where the pointer is once it has moved a few pixels, so it comes back to the first of these.
            foreach (double moved in new[] { 4, 40, release })
            {
                host.Window.MouseMove(from + new Avalonia.Point(moved, 0), RawInputModifiers.LeftMouseButton);
                // Moves that are not handled in turn reach the editor as one.
                host.Render();
            }

            host.Window.MouseUp(from + new Avalonia.Point(release, 0), MouseButton.Left);
            host.Render();
        }

        for (int i = 0; i < 2; i++)
        {
            Drag(release: 4);
            Assert.Multiple(() =>
            {
                Assert.That(host.Placement.InputValues, Is.Empty, $"drag {i}");
                Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(100), $"drag {i}");
                Assert.That(host.IsMarked("Bar width"), Is.False, $"drag {i}");
            });
        }

        Drag(release: 30);
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1));
            Assert.That(host.ShownWidth(host.Placement), Is.GreaterThan(100));
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(host.ShownWidth(host.Placement)));
        });
    }

    // Escape closes a picker on the color it opened with, which dismisses the preview. The focus stays in the field.
    [AvaloniaTest]
    public async Task A_picker_closed_on_the_color_it_opened_with_leaves_the_focus_in_the_field()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar color", ((SolidColorBrush)host.Bar.Fill.Value!).Color);
        Button open = host.Control("Bar color").GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "PART_ColorPickerButton");
        // From the keyboard, as a person with the focus on the button does.
        Assert.That(open.Focus(), Is.True);
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            host.Render();
            return host.Window.GetVisualDescendants().OfType<DraggablePickerFlyoutPresenter>().Any();
        }, message: "The picker did not open.");
        var picker = (SimpleColorPicker)host.Window.GetVisualDescendants()
            .OfType<DraggablePickerFlyoutPresenter>().Single().Content!;
        var opened = picker.Color;

        picker.Color = Avalonia.Media.Colors.Lime;
        host.Render();
        Assert.That(host.Placement.InputValues, Has.Count.EqualTo(1), "The pick is previewed.");

        picker.Color = opened;
        host.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            var focused = host.Window.FocusManager?.GetFocusedElement() as Avalonia.Visual;
            Assert.That(focused?.GetVisualAncestors().Contains(host.Control("Bar color")), Is.True, $"focus on {focused}");
        });
    }

    [AvaloniaTest]
    public async Task A_reference_from_the_same_element_reads_the_placement_value_after_a_dismissed_preview()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 150 } };
        var value = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        value.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(value);

        var follower = new RectShape();
        follower.Height.Expression = new ReferenceExpression<float>(holder.Id.Value, nameof(RectShape.Width));
        host.Element.AddObject(follower);
        host.History.Commit("test setup");
        host.Render();

        float FollowerHeight() => follower.Height.Evaluate(new EvaluationContext(MediaTime.Zero));

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        Size shown = ShownSize(field);
        field.SetCurrentValueAndGetCoerced(new Size(shown.Width, shown.Height + 100), relative: false);
        host.Render();
        Assert.That(FollowerHeight(), Is.EqualTo(150f), "the expression reads the draft during the preview");

        field.SetValue(shown, shown);
        host.Render();
        host.ClosePanel();

        holder.Width.Value = 222;
        host.History.Commit("outside");
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShownWidth(host.Placement), Is.EqualTo(222f), "the frame uses the changed value");
            Assert.That(FollowerHeight(), Is.EqualTo(222f), "the expression reads the changed value");
        });
    }

    [AvaloniaTest]
    public async Task A_closed_panel_does_not_watch_the_value_again_after_an_edit()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar width", host.Bar.Width);
        var field = (NumberEditorViewModel<float>)host.Field("Bar width");
        var draftWidth = (IProperty<float>)field.EngineProperties.Single(property => property.Name == nameof(RectShape.Width));
        host.ClosePanel();
        var control = new SceneInputValue
        {
            InputId = { Value = Guid.NewGuid() },
            Holder = { Value = new RectShape() },
        };
        host.Placement.InputValues.Add(control);

        draftWidth.Value = 180;
        host.Render();

        SceneInputValue value = host.Placement.InputValues.Single(candidate => candidate.InputId.Value == input.Id.Value);
        Assert.Multiple(() =>
        {
            Assert.That(HandlerCount(value.Holder, "ValueChanged"), Is.EqualTo(HandlerCount(control.Holder, "ValueChanged")),
                "the closed panel left a holder subscription on the value");
            Assert.That(PropertyNamesHandlerCount(value), Is.EqualTo(PropertyNamesHandlerCount(control)),
                "the closed panel left a property name subscription on the value");
        });
    }

    private static int HandlerCount(object target, string eventName)
    {
        for (Type? type = target.GetType(); type is not null; type = type.BaseType)
        {
            FieldInfo? field = type.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field is not null && typeof(Delegate).IsAssignableFrom(field.FieldType))
                return (field.GetValue(target) as Delegate)?.GetInvocationList().Length ?? 0;
        }
        return 0;
    }

    private static int PropertyNamesHandlerCount(SceneInputValue value)
    {
        FieldInfo? items = typeof(ListProperty<string>).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic);
        object list = items!.GetValue(value.PropertyNames)!;
        return HandlerCount(list, "CollectionChanged");
    }

    [AvaloniaTest]
    public async Task The_menu_goes_back_from_a_partial_value_to_the_scene_and_undo_brings_it_back()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var sceneHolder = (RectShape)input.Holder.Value!;
        sceneHolder.Width.Value = 100;
        sceneHolder.Height.Value = 40;
        host.History.Commit("test setup");

        var holder = new RectShape { Width = { Value = 111 } };
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();
        int steps = host.History.UndoCount;

        FAMenuFlyoutItem revert = host.MenuItem("Bar size", "revertToSceneValueItem");
        Assert.That(revert.IsVisible, Is.True);
        revert.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        host.Render();

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1), "Reverting is one step.");
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial));
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(111, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.ShownSize(host.Placement), Is.EqualTo(new Size(100, 40)));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(100, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Selecting_an_element_that_shows_a_partial_value_changes_nothing()
    {
        SceneInputValue? partial = null;
        string? savedBefore = null;
        int steps = 0;
        using Host host = await Host.OpenAsync(configure: (scene, placement, bar, text, editor) =>
        {
            SceneInput input = SceneInputOperations.Create(scene, [bar.Width, bar.Height], MediaTime.Zero);
            input.Name.Value = "Bar size";
            SceneInputOperations.Link(input, [bar.Width, bar.Height]);
            var sceneHolder = (RectShape)input.Holder.Value!;
            sceneHolder.Width.Value = 100;
            sceneHolder.Height.Value = 40;
            var holder = new RectShape { Width = { Value = 111 } };
            partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = holder } };
            partial.PropertyNames.Add(nameof(RectShape.Width));
            placement.InputValues.Add(partial);
            editor.HistoryManager.Commit("test setup");
            steps = editor.HistoryManager.UndoCount;
            savedBefore = CoreSerializer.SerializeToJsonObject(placement).ToJsonString();
        });

        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
            Assert.That(host.History.HasPendingOperations, Is.False);
            Assert.That(CoreSerializer.SerializeToJsonObject(host.Placement).ToJsonString(), Is.EqualTo(savedBefore));
            Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial));
            Assert.That(ShownSize(host.Field("Bar size")), Is.EqualTo(new Size(111, 40)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });
    }

    private static void SetProperty(IExpressionProperty<float> property, string mode, float plain, float slope)
    {
        property.Expression = null;
        property.SetPropertyAnimation(null);
        property.Value = plain;
        if (mode == "keyframes")
            property.SetKeyFrameAnimation(Movement((0, plain), (4, plain + slope * 4)));
        else if (mode == "expression")
        {
            property.Expression = (plain, slope) switch
            {
                (111, 50) => s_widthExpression,
                (77, 30) => s_heightExpression,
                _ => Expression.Create<float>(FormattableString.Invariant($"{plain} + {slope} * Time")),
            };
        }
    }

    private static Size ShownSize(PropertyEditorViewModel field)
    {
        (float Width, float Height) shown = default;
        using IDisposable subscription = ((CombinedEditorViewModel<float, Size, (float, float)>)field).EditValue
            .Subscribe(value => shown = value);
        return new Size(shown.Width, shown.Height);
    }

    private static string WritePicture(string folder, string name, byte r, byte g, byte b)
    {
        string path = Path.Combine(folder, name);
        using var bitmap = new SKBitmap(320, 320);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(r, g, b));
            using var paint = new SKPaint { Color = new SKColor(225, 200, 175), IsAntialias = true };
            canvas.DrawCircle(160, 125, 62, paint);
            canvas.DrawOval(new SKRect(40, 205, 280, 420), paint);
        }

        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static KeyFrameAnimation<float> Movement(params (double Time, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double time, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(time) },
                Value = { Value = value },
                Easing = { Value = new LinearEasing() }
            });
        }

        return animation;
    }

    // The property tab with an element that shows another scene of the project, whose bar and text the inputs are made of.
    private sealed class Host : IDisposable
    {
        private readonly string _name;
        private bool _closed;

        private Host(string name, EditViewModel editor, Scene scene, Element element, SceneDrawable placement, RectShape bar, TextBlock text, double width)
        {
            _name = name;
            Editor = editor;
            Scene = scene;
            Element = element;
            Placement = placement;
            Bar = bar;
            Text = text;
            Tab = new ElementPropertyTabViewModel(editor);
            Tab.Element.Value = element;
            Window = new Window { Content = new ElementPropertyTabView { DataContext = Tab }, Width = width, Height = 900 };
            Window.Show();
            Render();
        }

        public EditViewModel Editor { get; }

        // The scene that the placement shows.
        public Scene Scene { get; }

        public Element Element { get; }

        public SceneDrawable Placement { get; }

        public RectShape Bar { get; }

        public TextBlock Text { get; }

        public ElementPropertyTabViewModel Tab { get; }

        public Window Window { get; }

        public HistoryManager History => Editor.HistoryManager;

        public IReadOnlyList<PropertySectionViewModel> Sections => Tab.Items[0].Fields.Sections;

        public PropertyEditorViewModel[] Fields
            => [.. Sections.OfType<PlacedSceneInputsSectionViewModel>().Single().Fields.Cast<PropertyEditorViewModel>()];

        public static async Task<Host> OpenAsync(
            double start = 0, SceneDrawable? placement = null, Drawable? outer = null, string name = "placed", double width = 400,
            Action<Scene, SceneDrawable, RectShape, TextBlock, EditViewModel>? configure = null)
        {
            await TestReset.ResetShellAsync();
            (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("outer", duration: MediaTime.FromSeconds(10));
            var bar = new RectShape { Fill = { Value = new SolidColorBrush(Color.FromArgb(255, 37, 99, 235)) } };
            var text = new TextBlock { Text = { Value = "Name" } };
            var scene = new Scene(640, 360, name)
            {
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.scene")),
                Duration = { Value = MediaTime.FromSeconds(8) },
            };
            AddTo(scene, bar);
            AddTo(scene, text);

            project.Items.Add(scene);
            placement ??= new SceneDrawable();
            placement.ReferencedScene.Expression = Expression.CreateReference<Scene?>(scene.Id.Value);
            Element element = (await TestShell.AddElementAsync(
                editor, () => outer ?? placement, MediaTime.FromSeconds(start), MediaTime.FromSeconds(4))).Elements.Single();
            configure?.Invoke(scene, placement, bar, text, editor);
            editor.GetRequiredService<IEditorSelection>().Select(element);
            HeadlessTestHelpers.Settle();
            return new Host(name, editor, scene, element, placement, bar, text, width);
        }

        public void AddToScene(Drawable content) => AddTo(Scene, content);

        private static void AddTo(Scene scene, Drawable content)
        {
            var element = new Element { Length = { Value = MediaTime.FromSeconds(8) }, ZIndex = { Value = scene.Children.Count } };
            element.AddObject(content);
            scene.Children.Add(element);
        }

        public async Task<SceneDrawable> PlaceAgainAsync()
        {
            var placement = new SceneDrawable();
            placement.ReferencedScene.Expression = Expression.CreateReference<Scene?>(Scene.Id.Value);
            await TestShell.AddElementAsync(Editor, () => placement, Element.Start.Value, MediaTime.FromSeconds(4), 5);
            return placement;
        }

        public SceneInput AddInput(string name, params IProperty[] properties)
        {
            SceneInput input = SceneInputOperations.Create(Scene, properties, MediaTime.Zero);
            input.Name.Value = name;
            SceneInputOperations.Link(input, properties);
            History.Commit("test setup");
            Render();
            return input;
        }

        public PropertyEditorViewModel Field(string name) => Fields.Single(field => field.RowName == name);

        public NumberEditorViewModel<float> NumberOf(string name) => (NumberEditorViewModel<float>)Field(name);

        public PropertyEditor Control(string name)
            => Window.GetVisualDescendants().OfType<PropertyEditor>()
                .First(editor => ReferenceEquals(editor.DataContext, Field(name)) && editor.IsEffectivelyVisible);

        // Whether the field has the dot that says it was changed, and tells it.
        public bool IsMarked(string name)
        {
            PropertyEditor control = Control(name);
            bool hasDot = control.GetVisualDescendants().OfType<Ellipse>().Any(dot => dot.IsEffectivelyVisible && dot.Parent is PropertyFieldPanel);
            Assert.That(control.HeaderTooltip?.Contains(MessageStrings.SceneInput_ChangedInPlacement) == true, Is.EqualTo(hasDot));
            return hasDot;
        }

        public async Task TypeAsync(string name, string text)
        {
            await PropertyLinkTestSupport.TypeNumberAsync(Window, Control(name), text);
            Render();
        }

        public FAMenuFlyout OpenMenu(string name)
        {
            PropertyEditor control = Control(name);
            var menu = (FAMenuFlyout)control.ContextFlyout!;
            menu.ShowAt(control);
            Render();
            return menu;
        }

        public FAMenuFlyoutItem MenuItem(string name, string item)
        {
            FAMenuFlyout menu = OpenMenu(name);
            FAMenuFlyoutItem found = menu.Items.OfType<FAMenuFlyoutItem>().Single(entry => entry.Name == item);
            menu.Hide();
            return found;
        }

        public void CloseMenus()
        {
            foreach (Popup popup in Window.OpenedPopups.ToArray())
                popup.Close();
            Render();
        }

        public void Seek(double seconds, int renderTicks = 3)
        {
            Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));
            if (renderTicks > 0)
                HeadlessTestHelpers.Render(renderTicks);
            else
                HeadlessTestHelpers.Settle();
        }

        // The size of the bar in what the placement draws at the playhead. The editor's preview reads the placement's scene on
        // the render thread, and a reference that two threads read at once can find nothing, which leaves the frame empty.
        // Only then is it read again on that thread, as waiting for it each time takes long.
        public Size ShownSize(SceneDrawable placement)
            => FindShownSize(placement) ?? RenderThread.Dispatcher.Invoke(() => FindShownSize(placement))!.Value;

        private Size? FindShownSize(SceneDrawable placement)
        {
            using var compositor = new SceneCompositor(Editor.Scene, Editor.GetRequiredService<SceneRenderServices>());
            var frame = compositor.EvaluateGraphics(Editor.GetRequiredService<IEditorClock>().CurrentTime.Value);
            SceneDrawable.Resource shown = frame.Objects.OfType<SceneDrawable.Resource>()
                .Single(resource => ReferenceEquals(resource.GetOriginal(), placement));
            if (shown.Frame is not { } drawn) return null;

            RectShape.Resource bar = drawn.Objects.OfType<RectShape.Resource>().Single(resource => ReferenceEquals(resource.GetOriginal(), Bar));
            return new Size(bar.Width, bar.Height);
        }

        // The width of the bar in what the placement draws at the playhead.
        public float ShownWidth(SceneDrawable placement) => ShownSize(placement).Width;

        public void Render() => HeadlessTestHelpers.Render(3);

        public async Task CaptureAsync(string state)
        {
            if (!HeadlessCapture.IsRequested) return;

            Window.SetRenderScaling(2);
            // Until pictures are read and what moves has come to rest.
            for (int i = 0; i < 25; i++)
            {
                Render();
                await Task.Delay(20);
            }

            HeadlessCapture.SaveIfRequested(Window, nameof(PlacedSceneInputTests), state);
        }

        public void ClosePanel()
        {
            if (_closed) return;
            _closed = true;
            CloseMenus();
            Window.Close();
            Tab.Dispose();
        }

        public void Dispose()
        {
            ClosePanel();
        }
    }
}

[SuppressResourceClassGeneration]
public sealed class WrongWidthHolder : EngineObject
{
    public WrongWidthHolder() => ScanProperties<WrongWidthHolder>();

    public IExpressionProperty<double> Width { get; } = Property.CreateAnimatable(0d);

    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable(0f);
}

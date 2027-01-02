using System.ComponentModel;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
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
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using SkiaSharp;
using AvaPoint = Avalonia.Point;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The fields for the inputs of a scene in the panel of an element that shows the scene.
[TestFixture]
[NonParallelizable]
public sealed class PlacedSceneInputTests
{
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
            Assert.That(host.NumberOf("Bar width"), Is.SameAs(field));
        });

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

    // Every button for markers follows whether the value is the placement's. The brush window, a field that shows the parts of
    // its value and a value that follows another property have more than one, and their edits never ended. The rule for all of
    // them: an edit ends, the value follows it, and the markers shown are those on the value that the field then edits.
    [AvaloniaTest]
    public async Task A_drag_in_the_brush_window_gives_the_placement_its_color_as_one_step(
        [Values] bool isGradient, [Values] bool hasOwnColor)
    {
        using Host host = await Host.OpenAsync();
        if (isGradient)
        {
            host.Bar.Fill.Value = new LinearGradientBrush
            {
                GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Colors.Black, 1) },
            };
        }

        SceneInput input = host.AddInput("Fill", host.Bar.Fill);
        if (hasOwnColor)
        {
            Give(input, host.Placement, isGradient
                ? new LinearGradientBrush { GradientStops = { new GradientStop(Colors.Lime, 0), new GradientStop(Colors.Red, 1) } }
                : new SolidColorBrush(Colors.Lime));
            host.History.Commit("test setup");
            host.Render();
        }

        host.GuardChanges("Fill");
        var scene = (RectShape)input.Holder.Value!;
        Color[] sceneColors = ColorsOf(scene.Fill.Value);
        Color[] before = ColorsOf(host.BrushShown("Fill"));
        int steps = host.History.UndoCount;
        await host.OpenBrushWindowAsync("Fill");

        Color[] previous = before;
        host.Press(host.InPlane(0.2, 0.2));
        foreach ((double x, double y) in new[] { (0.4, 0.4), (0.6, 0.5), (0.8, 0.3) })
        {
            host.DragTo(host.InPlane(x, y));
            Color[] now = ColorsOf(FillOf(host.Placement));
            Assert.Multiple(() =>
            {
                Assert.That(now, Is.Not.EqualTo(previous), "The placement's color follows the drag.");
                Assert.That(ColorsOf(scene.Fill.Value), Is.EqualTo(sceneColors), "The scene keeps its color.");
                Assert.That(host.IsChanged("Fill"), Is.True);
            });
            previous = now;
        }

        host.Release(host.InPlane(0.8, 0.3));
        Assert.Multiple(() =>
        {
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1), "The drag is one step.");
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Has.Count.EqualTo(hasOwnColor ? 1 : 0));
            Assert.That(host.IsChanged("Fill"), Is.EqualTo(hasOwnColor));
            Assert.That(ColorsOf(host.BrushShown("Fill")), Is.EqualTo(before), "The field shows the value again.");
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(ColorsOf(FillOf(host.Placement)), Is.EqualTo(previous));
            Assert.That(host.IsChanged("Fill"), Is.True);
            Assert.That(ColorsOf(host.BrushShown("Fill")), Is.EqualTo(previous));
        });
    }

    [AvaloniaTest]
    public async Task Going_back_to_the_scenes_color_and_dragging_again_both_end()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Fill", host.Bar.Fill);
        host.GuardChanges("Fill");
        Color[] scene = ColorsOf(((RectShape)input.Holder.Value!).Fill.Value);
        await host.OpenBrushWindowAsync("Fill");
        host.Drag(host.InPlane(0.2, 0.2), host.InPlane(0.6, 0.6));
        Color[] first = ColorsOf(FillOf(host.Placement));

        // The brush field has no menu item for this, so this runs the command of the item that other fields have.
        host.CommandsOf("Fill").Revert();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.False);
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(ColorsOf(host.BrushShown("Fill")), Is.EqualTo(scene));
        });

        await host.OpenBrushWindowAsync("Fill");
        host.Drag(host.InPlane(0.2, 0.2), host.InPlane(0.3, 0.7));
        Color[] second = ColorsOf(FillOf(host.Placement));
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.True);
            Assert.That(second, Is.Not.EqualTo(scene));
        });

        host.History.Undo();
        host.Render();
        Assert.That(host.IsChanged("Fill"), Is.False, "The second drag is taken back.");
        host.History.Undo();
        host.Render();
        Assert.That(ColorsOf(FillOf(host.Placement)), Is.EqualTo(first), "Going back is taken back.");
        host.History.Redo();
        host.Render();
        Assert.That(host.IsChanged("Fill"), Is.False);
        host.History.Redo();
        host.Render();
        Assert.That(ColorsOf(FillOf(host.Placement)), Is.EqualTo(second));
    }

    [AvaloniaTest]
    public async Task The_markers_of_a_color_are_those_on_the_value_that_its_field_edits()
    {
        using Host host = await Host.OpenAsync();
        // White is in the top left corner of the picker, so that a drag to there ends at the scene's color.
        host.Bar.Fill.Value = new SolidColorBrush(Colors.White);
        host.AddInput("Fill", host.Bar.Fill);
        host.GuardChanges("Fill");
        await host.OpenBrushWindowAsync("Fill");
        PropertyEditorMenu menu = host.ColorMenu;
        ElementMarker onTheColor = host.MarkColor("Fill", "On the color");
        Assert.That(HasBadge(menu), Is.False, "The value is the scene's, which no marker is on.");
        int steps = host.History.UndoCount;

        // The button stays while the value becomes the placement's and goes back.
        host.Press(host.InPlane(0.5, 0.5));
        Assert.That(HasBadge(menu), Is.True, "The marker is on the value that the drag made the placement's.");
        host.DragTo(host.InPlane(-0.1, -0.1));
        host.Release(host.InPlane(-0.1, -0.1));
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.False, "A drag that ends where it began leaves the value to the scene.");
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
            Assert.That(HasBadge(menu), Is.False, "The value is the scene's again.");
        });

        host.Drag(host.InPlane(0.5, 0.5), host.InPlane(0.6, 0.4));
        Assert.Multiple(() =>
        {
            Assert.That(HasBadge(menu), Is.True);
            Assert.That(TipOf(menu), Does.Contain("On the color"));
        });

        ElementMarker later = host.MarkColor("Fill", "Added later");
        Assert.That(TipOf(menu), Does.Contain("On the color").And.Contain("Added later"));
        later.Name.Value = "Renamed";
        host.History.Commit("test setup");
        host.Render();
        Assert.That(TipOf(menu), Does.Contain("Renamed").And.Not.Contain("Added later"));

        host.CommandsOf("Fill").Revert();
        host.Render();
        await host.OpenBrushWindowAsync("Fill");
        Assert.That(HasBadge(host.ColorMenu), Is.False, "The value is the scene's again.");

        host.History.Undo();
        host.Render();
        await host.OpenBrushWindowAsync("Fill");
        menu = host.ColorMenu;
        Assert.That(TipOf(menu), Does.Contain("On the color").And.Contain("Renamed"));

        host.Element.Markers.Remove(onTheColor);
        host.Element.Markers.Remove(later);
        host.Render();
        Assert.That(HasBadge(menu), Is.False);
    }

    [AvaloniaTest]
    public async Task Two_placements_take_a_drag_in_the_brush_window_together([Values] bool isGradient, [Values] bool shownHasColor)
    {
        using Host host = await Host.OpenAsync();
        if (isGradient) host.Bar.Fill.Value = GradientOf(Colors.White, Colors.Black);
        SceneInput input = host.AddInput("Fill", host.Bar.Fill);
        SceneDrawable other = await host.PlaceAgainAsync();
        Give(input, shownHasColor ? host.Placement : other,
            isGradient ? GradientOf(Colors.Lime, Colors.Red) : new SolidColorBrush(Colors.Lime));
        await host.SelectTogetherAsync(other);
        host.GuardChanges("Fill");
        var scene = (RectShape)input.Holder.Value!;
        Color[] sceneColors = ColorsOf(scene.Fill.Value);
        Color[] previous = ColorsOf(host.BrushShown("Fill"));
        await host.OpenBrushWindowAsync("Fill");

        host.Press(host.InPlane(0.2, 0.2));
        foreach ((double x, double y) in new[] { (0.4, 0.4), (0.6, 0.5) })
        {
            host.DragTo(host.InPlane(x, y));
            Color[] now = ColorsOf(FillOf(host.Placement));
            Assert.Multiple(() =>
            {
                Assert.That(now, Is.Not.EqualTo(previous), "The shown placement's color follows the drag.");
                // The other color of a gradient is not dragged, and stays that of each.
                Assert.That(ColorsOf(FillOf(other))[0], Is.EqualTo(now[0]), "Both take the drag, with or without a value before.");
                if (isGradient)
                    Assert.That((now[1], ColorsOf(FillOf(other))[1]), Is.EqualTo(shownHasColor ? (Colors.Red, Colors.Black) : (Colors.Black, Colors.Red)));
                Assert.That(ColorsOf(scene.Fill.Value), Is.EqualTo(sceneColors), "The scene keeps its color.");
                Assert.That(host.IsChanged("Fill"), Is.True);
            });
            previous = now;
        }

        host.Release(host.InPlane(0.6, 0.5));

        // Both go back, which makes the value the scene's in both.
        host.CommandsOf("Fill").Revert();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.False);
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(other.InputValues, Is.Empty);
        });

        await host.OpenBrushWindowAsync("Fill");
        host.Drag(host.InPlane(0.2, 0.2), host.InPlane(0.7, 0.4));
        Color[] dragged = ColorsOf(FillOf(host.Placement));
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.True);
            Assert.That(dragged, Is.Not.EqualTo(sceneColors));
            Assert.That(ColorsOf(FillOf(other)), Is.EqualTo(dragged));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Fill"), Is.False);
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(other.InputValues, Is.Empty, "One step takes the drag back in both.");
        });

        // The panel of several elements has new fields now.
        host.GuardChanges("Fill");
        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(ColorsOf(FillOf(host.Placement)), Is.EqualTo(dragged));
            Assert.That(ColorsOf(FillOf(other)), Is.EqualTo(dragged));
        });
    }

    // What such a placement shows of the scene is made anew whenever a value of any of them changes.
    [AvaloniaTest]
    public async Task The_first_edit_is_not_lost_where_the_time_of_a_placement_follows_an_expression()
    {
        using Host host = await Host.OpenAsync();
        host.Bar.Fill.Value = GradientOf(Colors.White, Colors.Black);
        host.AddInput("Fill", host.Bar.Fill);
        SceneDrawable other = await host.PlaceAgainAsync();
        host.Placement.OffsetPosition.Expression = Expression.CreateReference<MediaTime>(other.Id.Value, nameof(SceneDrawable.OffsetPosition));
        await host.SelectTogetherAsync(other);

        ((BrushEditorViewModel)host.Field("Fill")).InsertGradientStop(1, new GradientStop(Colors.Blue, 0.5f));
        host.Render();

        Color[] expected = [Colors.White, Colors.Blue, Colors.Black];
        Assert.That(new[] { ColorsOf(FillOf(host.Placement)), ColorsOf(FillOf(other)) }, Is.All.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task A_drag_that_ends_where_it_began_gives_none_of_two_placements_a_color([Values] bool isGradient)
    {
        using Host host = await Host.OpenAsync();
        // White is in the top left corner of the picker, so that a drag to there ends at the scene's color.
        host.Bar.Fill.Value = isGradient ? GradientOf(Colors.White, Colors.Black) : new SolidColorBrush(Colors.White);
        host.AddInput("Fill", host.Bar.Fill);
        SceneDrawable other = await host.PlaceAgainAsync();
        await host.SelectTogetherAsync(other);
        host.GuardChanges("Fill");
        await host.OpenBrushWindowAsync("Fill");
        int steps = host.History.UndoCount;

        host.Press(host.InPlane(0.5, 0.5));
        Assert.That(ColorsOf(FillOf(other)), Is.EqualTo(ColorsOf(FillOf(host.Placement))));
        host.DragTo(host.InPlane(-0.1, -0.1));
        host.Release(host.InPlane(-0.1, -0.1));

        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(other.InputValues, Is.Empty);
            Assert.That(host.IsChanged("Fill"), Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
        });
    }

    // These write to the brush that the field shows, which the other placement takes from there.
    [AvaloniaTest]
    public async Task Two_placements_take_each_command_of_the_brush_window([Values] bool shownHasGradient)
    {
        using Host host = await Host.OpenAsync();
        host.Bar.Fill.Value = GradientOf(Colors.White, Colors.Black);
        SceneInput input = host.AddInput("Fill", host.Bar.Fill);
        SceneDrawable other = await host.PlaceAgainAsync();
        Give(input, shownHasGradient ? host.Placement : other, GradientOf(Colors.Lime, Colors.Red));
        await host.SelectTogetherAsync(other);
        int steps = host.History.UndoCount;
        (string Name, Action<BrushEditorViewModel> Run, Func<Brush?, bool> IsDone)[] commands =
        [
            ("Another type", brush => brush.SetValue(brush.Value.Value, new SolidColorBrush(Colors.Blue)),
                fill => fill is SolidColorBrush { Color.Value: var color } && color == Colors.Blue),
            ("A new color", brush => brush.InsertGradientStop(1, new GradientStop(Colors.Blue, 0.5f)),
                fill => ColorsOf(fill) is [_, var color, _] && color == Colors.Blue),
            ("A color less", brush => brush.RemoveGradientStop(1), fill => ColorsOf(fill).Length == 1),
            ("The other way around", brush => brush.FlipGradient(),
                fill => ColorsOf(fill) is [var color, _] && (color == Colors.Black || color == Colors.Red)),
        ];

        foreach ((string name, Action<BrushEditorViewModel> run, Func<Brush?, bool> isDone) in commands)
        {
            run((BrushEditorViewModel)host.Field("Fill"));
            host.Render();
            Assert.Multiple(() =>
            {
                Assert.That(isDone(FillOf(host.Placement)), Is.True, $"{name}: the placement shown");
                Assert.That(other.InputValues.Count == 1 && isDone(FillOf(other)), Is.True, $"{name}: the other one");
                Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1), $"{name}: one step");
            });

            host.History.Undo();
            host.Render();
            Assert.That(
                (host.Placement.InputValues.Count, other.InputValues.Count), Is.EqualTo(shownHasGradient ? (1, 0) : (0, 1)), $"{name}: taken back");
        }
    }

    [AvaloniaTest]
    public async Task A_field_that_shows_its_parts_takes_a_drag_by_the_name_of_one([Values] bool isColor)
    {
        using PointerLockScope pointer = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using Host host = await Host.OpenAsync();
        ControlConfiguration.SetConfiguration(host.Window, TestShell.Configuration);
        IProperty[] properties;
        if (isColor)
        {
            // The parts of the color have keyframes of their own.
            IProperty<Color> color = ((SolidColorBrush)host.Bar.Fill.Value!).Color;
            var movement = new KeyFrameAnimation<Color>();
            movement.KeyFrames.Add(new KeyFrame<Color> { Value = { Value = Color.FromArgb(255, 40, 100, 200) } });
            color.SetKeyFrameAnimation(movement);
            ComponentAnimations.Separate(color);
            properties = [color];
        }
        else
        {
            // Only the width moves, so that the two do not stand as one.
            host.Bar.Width.SetKeyFrameAnimation(Movement((0, 100), (2, 300)));
            properties = [host.Bar.Width, host.Bar.Height];
        }

        SceneInput input = host.AddInput("Parts", properties);
        host.GuardChanges("Parts");
        object sceneValue = ValueOf(input.Holder.Value);
        int steps = host.History.UndoCount;

        await host.DragByNameAsync(host.FirstPart, 30);
        object dragged = ValueOf(host.Placement.InputValues.Single().Holder.Value);
        Assert.Multiple(() =>
        {
            Assert.That(dragged, Is.Not.EqualTo(sceneValue), "The placement's value follows the drag.");
            Assert.That(ValueOf(input.Holder.Value), Is.EqualTo(sceneValue), "The scene keeps its value.");
            Assert.That(host.IsChanged("Parts"), Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1), "The drag is one step.");
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Parts"), Is.False);
            Assert.That(host.Placement.InputValues, Is.Empty);
        });

        host.History.Redo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Parts"), Is.True);
            Assert.That(ValueOf(host.Placement.InputValues.Single().Holder.Value), Is.EqualTo(dragged));
        });

        host.Element.Markers.Add(new ElementMarker
        {
            ObjectId = { Value = host.Placement.InputValues.Single().Holder.Value!.Id.Value },
            PropertyName = { Value = isColor ? nameof(SolidColorBrush.Color) : nameof(RectShape.Width) },
        });
        host.History.Commit("test setup");
        host.Render();
        Assert.That(HasBadge(host.HeaderMenu("Parts")), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(host.HasDotInHeading("Parts"), Is.True);
            Assert.That(ItemsOf(host.HeaderMenu("Parts")), Does.Contain("revertToSceneValueItem").And.Not.Contain("resetItem"));
            Assert.That(ItemsOf(host.FirstPart()), Has.None.AnyOf("revertToSceneValueItem", "resetItem"), "The parts go back together.");
        });
        host.HeaderMenu("Parts").FindMenuItem("revertToSceneValueItem")!
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Parts"), Is.False);
            Assert.That(HasBadge(host.HeaderMenu("Parts")), Is.False, "The marker is on the placement's value.");
            Assert.That(host.HasDotInHeading("Parts"), Is.False);
            Assert.That(ItemsOf(host.HeaderMenu("Parts")), Has.None.AnyOf("revertToSceneValueItem", "resetItem"));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Parts"), Is.True);
            Assert.That(HasBadge(host.HeaderMenu("Parts")), Is.True);
        });

        host.History.Redo();
        host.Render();
        Assert.That(host.IsChanged("Parts"), Is.False);
        await host.DragByNameAsync(host.FirstPart, 30);
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Parts"), Is.True);
            Assert.That(ValueOf(host.Placement.InputValues.Single().Holder.Value), Is.Not.EqualTo(sceneValue));
        });
    }

    [AvaloniaTest]
    public async Task A_value_that_follows_another_property_goes_back_to_the_scenes_from_its_menu()
    {
        using Host host = await Host.OpenAsync();
        host.AddInput("Bar width", host.Bar.Width);
        await host.TypeAsync("Bar width", "250");
        // A second button comes to the row, on the editor of the property that is followed.
        var width = (IExpressionProperty<float>)host.Field("Bar width").EngineProperties.Single();
        width.Expression = Expression.CreateReference<float>(host.Placement.Id.Value, nameof(SceneDrawable.Opacity));
        host.History.Commit("test setup");
        host.Render();
        host.GuardChanges("Bar width");

        FAMenuFlyoutItem revert = host.LinkedMenuItem("Bar width", "revertToSceneValueItem");
        Assert.That(revert.IsVisible, Is.True);
        revert.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Bar width"), Is.False);
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(100));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.IsChanged("Bar width"), Is.True);
            Assert.That(host.NumberOf("Bar width").Value.Value, Is.EqualTo(host.Placement.Opacity.Value));
        });

        host.History.Redo();
        host.Render();
        Assert.That(host.IsChanged("Bar width"), Is.False);
    }

    // A menu subscribes to whether the value is the placement's once for the editor it has, not again when that changes, which
    // would go on without end where a second menu did the same.
    [AvaloniaTest]
    public void A_menu_follows_the_placement_of_the_editor_it_has_once()
    {
        var shape = new RectShape();
        using var first = new FollowedInput();
        using var second = new FollowedInput();
        using PropertyEditorViewModel one = EditorOf(shape, first);
        using PropertyEditorViewModel other = EditorOf(shape, second);
        var menu = new PropertyEditorMenu { DataContext = one };
        int kept = KeptBy(one);
        foreach (bool isChanged in new[] { true, false, true })
            first.Set(isChanged);

        Assert.Multiple(() =>
        {
            Assert.That(first.Followers, Is.EqualTo(1));
            Assert.That(first.Subscriptions, Is.EqualTo(1), "Nothing subscribes while the change is told.");
            Assert.That(KeptBy(one), Is.EqualTo(kept), "The editor keeps no more with each change.");
        });

        menu.DataContext = other;
        Assert.That((first.Followers, second.Followers), Is.EqualTo((0, 1)));
        menu.DataContext = null;
        Assert.That((first.Followers, second.Followers), Is.EqualTo((0, 0)));
        menu.DataContext = one;
        Assert.That((first.Followers, second.Followers), Is.EqualTo((1, 0)));

        // An editor that takes the place of another in its row follows the placement of the row's own.
        using (PropertyEditorViewModel linked = EditorOf(shape, second))
        {
            linked.LinkedFrom = one;
            menu.DataContext = linked;
            Assert.That((first.Followers, second.Followers), Is.EqualTo((1, 0)));
        }

        Assert.That(first.Followers, Is.Zero, "It goes with the editor that the menu had.");
        menu.DataContext = one;
        Assert.That(first.Followers, Is.EqualTo(1));
        one.Dispose();
        Assert.That(first.Followers, Is.Zero);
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

    // An agent can give a placement only some of the properties of an input (#6657). The frame shows them, and so does the field.
    [AvaloniaTest]
    public async Task A_value_with_some_of_the_properties_shows_and_stays_with_the_first_edit()
    {
        using Host host = await Host.OpenAsync();
        SceneInput input = host.AddInput("Bar size", host.Bar.Width, host.Bar.Height);
        var partial = new SceneInputValue { InputId = { Value = input.Id.Value }, Holder = { Value = new RectShape { Width = { Value = 210 } } } };
        partial.PropertyNames.Add(nameof(RectShape.Width));
        host.Placement.InputValues.Add(partial);
        host.History.Commit("test setup");
        host.Render();
        int steps = host.History.UndoCount;
        Assert.Multiple(() =>
        {
            Assert.That(Shown(), Is.EqualTo((210, 100)));
            Assert.That(host.IsMarked("Bar size"), Is.True);
        });

        ((RectShape)partial.Holder.Value!).Width.Value = 220;
        ((RectShape)input.Holder.Value!).Height.Value = 120;
        host.History.Commit("test setup");
        host.Render();
        Assert.That(Shown(), Is.EqualTo((220, 120)), "Both are followed.");

        var field = (CombinedEditorViewModel<float, Size, (float, float)>)host.Field("Bar size");
        field.SetCurrentValueAndGetCoerced(new Size(220, 50));
        Assert.That(host.Placement.InputValues.Single(), Is.Not.SameAs(partial));
        field.SetValue(new Size(220, 120), new Size(220, 120));
        host.Render();
        Assert.That(host.Placement.InputValues.Single(), Is.SameAs(partial), "A preview that ends where it began leaves the other property to the scene.");

        field.SetValue(new Size(220, 120), new Size(220, 50));
        host.Render();
        var kept = (RectShape)host.Placement.InputValues.Single().Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That((kept.Width.Value, kept.Height.Value), Is.EqualTo((220, 50)));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 2));
            Assert.That(Shown(), Is.EqualTo((220, 50)));
        });

        host.History.Undo();
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues.Single().PropertyNames, Is.EqualTo(new[] { nameof(RectShape.Width) }));
            Assert.That(Shown(), Is.EqualTo((220, 120)));
        });

        host.MenuItem("Bar size", "revertToSceneValueItem").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        host.Render();
        Assert.Multiple(() =>
        {
            Assert.That(host.Placement.InputValues, Is.Empty);
            Assert.That(host.IsMarked("Bar size"), Is.False);
        });

        (float, float) Shown()
        {
            IProperty[] shown = [.. host.Field("Bar size").EngineProperties];
            return ((float)shown[0].Value!, (float)shown[1].Value!);
        }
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

    // As if the placement had been given this brush for the input before.
    private static void Give(SceneInput input, SceneDrawable placement, Brush brush)
    {
        var value = new SceneInputValue { InputId = { Value = input.Id.Value } };
        value.PropertyNames.AddRange(input.PropertyNames);
        value.Holder.Value = new RectShape { Fill = { Value = brush } };
        placement.InputValues.Add(value);
    }

    private static LinearGradientBrush GradientOf(Color first, Color last)
        => new() { GradientStops = { new GradientStop(first, 0), new GradientStop(last, 1) } };

    // The brush that the placement has of its own.
    private static Brush? FillOf(SceneDrawable placement)
        => ((RectShape)placement.InputValues.Single().Holder.Value!).Fill.Value;

    private static Color[] ColorsOf(Brush? brush) => brush switch
    {
        SolidColorBrush solid => [solid.Color.Value],
        GradientBrush gradient => [.. gradient.GradientStops.Select(stop => stop.Color.Value)],
        _ => [],
    };

    // The color or the width that an input's holder has at the start.
    private static object ValueOf(EngineObject? holder) => holder switch
    {
        SolidColorBrush brush => brush.Color.Evaluate(new EvaluationContext(MediaTime.Zero)),
        RectShape shape => shape.Width.Evaluate(new EvaluationContext(MediaTime.Zero)),
        _ => throw new ArgumentException("The holder has neither.", nameof(holder)),
    };

    private static bool HasBadge(PropertyEditorMenu menu)
        => menu.FindControl<Avalonia.Controls.Shapes.Path>("markerBadge")!.IsVisible;

    // The names of the items that a menu shows once it opens.
    private static string[] ItemsOf(Control control)
    {
        Control target = control is PropertyEditorMenu ? control.GetVisualDescendants().OfType<Button>().First() : control;
        var menu = (FAMenuFlyout)target.ContextFlyout!;
        menu.ShowAt(target);
        HeadlessTestHelpers.Render(1);
        string[] names = [.. menu.Items.OfType<Control>().Where(item => item is { IsVisible: true, Name: not null }).Select(item => item.Name!)];
        menu.Hide();
        return names;
    }

    private static string? TipOf(Control control) => ToolTip.GetTip(control) as string;

    // An editor of the width of shape in the row of an input whose commands are input.
    private static PropertyEditorViewModel EditorOf(RectShape shape, IPlacedSceneInputCommands input)
    {
        IPropertyEditorContext context = PropertyEditorResolver.CreateContext(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape),
            [PropertyEditorExtension.Instance], PropertyEditorSurface.Field)!;
        context.Accept(new PropertyEditorTestHost.ServiceVisitor((typeof(IPlacedSceneInputCommands), input)));
        return (PropertyEditorViewModel)context;
    }

    // How many subscriptions an editor holds on to until it is disposed.
    private static int KeptBy(PropertyEditorViewModel editor)
        => ((CompositeDisposable)typeof(PropertyEditorViewModel)
            .GetField("Disposables", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!).Count;

    // The commands of an input that count who follows whether the placement has a value of its own.
    private sealed class FollowedInput : IPlacedSceneInputCommands, IReadOnlyReactiveProperty<bool>
    {
        private readonly ReactivePropertySlim<bool> _isChanged = new();

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add => _isChanged.PropertyChanged += value;
            remove => _isChanged.PropertyChanged -= value;
        }

        public int Subscriptions { get; private set; }

        public int Followers { get; private set; }

        public IReadOnlyList<IProperty> Properties => [];

        public IReadOnlyReactiveProperty<bool> IsChanged => this;

        public bool Value => _isChanged.Value;

        object? IReadOnlyReactiveProperty.Value => _isChanged.Value;

        public void Set(bool isChanged) => _isChanged.Value = isChanged;

        public IDisposable Subscribe(IObserver<bool> observer)
        {
            Subscriptions++;
            Followers++;
            IDisposable subscription = _isChanged.Subscribe(observer);
            return Disposable.Create(() =>
            {
                Followers--;
                subscription.Dispose();
            });
        }

        public void Keep() => throw new NotSupportedException();

        public void KeepForEdit() => throw new NotSupportedException();

        public void Revert() => throw new NotSupportedException();

        public void Dispose() => _isChanged.Dispose();
    }

    // A menu that subscribed again while it was told of a change was told of it again, and again, without end. This observer
    // does that too, so the change comes back to it while it goes on, and after a few turns it throws: the test then fails
    // rather than hangs.
    private sealed class EndlessChangeGuard : IObserver<bool>, IDisposable
    {
        private const int Turns = 100;
        private readonly IObservable<bool> _changes;
        private IDisposable? _subscription;
        private bool _isSubscribing;
        private int _turns;

        public EndlessChangeGuard(IObservable<bool> changes)
        {
            _changes = changes;
            Follow();
        }

        public bool Tripped => _turns > Turns;

        // Subscribed as it is, without an operator of Rx, which drops a subscription that throws.
        public void OnNext(bool value)
        {
            // A new subscription is given the value there is.
            if (_isSubscribing) return;
            if (++_turns > Turns) throw new InvalidOperationException("A change of IsChanged is told without end.");
            Follow();
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscription?.Dispose();

        private void Follow()
        {
            // The one before goes first, as a new one next to it would be told of the change as well.
            _subscription?.Dispose();
            _isSubscribing = true;
            _subscription = _changes.Subscribe(this);
            _isSubscribing = false;
        }
    }

    // The property tab with an element that shows another scene of the project, whose bar and text the inputs are made of.
    private sealed class Host : IDisposable
    {
        private readonly string _name;
        private readonly List<EndlessChangeGuard> _guards = [];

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
            double start = 0, SceneDrawable? placement = null, Drawable? outer = null, string name = "placed", double width = 400)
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
            ClosePopups();
            Render();
        }

        private void ClosePopups()
        {
            foreach (Popup popup in Window.OpenedPopups.ToArray())
                popup.Close();
        }

        public void Seek(double seconds)
        {
            Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));
            Render();
        }

        // The width of the bar in what the placement draws at the playhead.
        public float ShownWidth(SceneDrawable placement)
        {
            using var compositor = new SceneCompositor(Editor.Scene, Editor.GetRequiredService<SceneRenderServices>());
            var frame = compositor.EvaluateGraphics(Editor.GetRequiredService<IEditorClock>().CurrentTime.Value);
            SceneDrawable.Resource shown = frame.Objects.OfType<SceneDrawable.Resource>()
                .Single(resource => ReferenceEquals(resource.GetOriginal(), placement));
            return shown.Frame!.Value.Objects.OfType<RectShape.Resource>().Single(resource => ReferenceEquals(resource.GetOriginal(), Bar)).Width;
        }

        public void Render()
        {
            HeadlessTestHelpers.Render(3);
            Assert.That(_guards.Any(guard => guard.Tripped), Is.False, "A change of IsChanged is told without end.");
        }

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

        // Looked up each time, as a panel of several elements makes its fields anew after a change of the history.
        public IPlacedSceneInputCommands CommandsOf(string name) => Field(name).GetService<IPlacedSceneInputCommands>()!;

        public bool IsChanged(string name) => CommandsOf(name).IsChanged.Value;

        // Makes a change of the input's IsChanged that is told without end fail the test rather than hang it.
        public void GuardChanges(string name) => _guards.Add(new EndlessChangeGuard(CommandsOf(name).IsChanged));

        // The brush that the field of an input shows.
        public Brush? BrushShown(string name) => ((BrushEditorViewModel)Field(name)).Value.Value;

        // Opens the brush window of the field as a click on it does. The panel is at the right end of a wide window, for the
        // window of the brush to show beside it.
        public async Task OpenBrushWindowAsync(string name)
        {
            Window.Width = 1200;
            var view = (Control)Window.Content!;
            view.Width = 400;
            view.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            Render();
            BrushEditor editor = Window.GetVisualDescendants().OfType<BrushEditor>()
                .First(item => ReferenceEquals(item.DataContext, Field(name)) && item.IsEffectivelyVisible);
            editor.FindControl<Button>("fieldButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    Render();
                    return Window.GetVisualDescendants().OfType<ColorPlane>().FirstOrDefault(item => item.IsEffectivelyVisible) is { } plane
                           && Reaches(plane, HeadlessTestHelpers.Center(plane, Window));
                },
                message: "The brush window did not open.");
        }

        // Whether a press at point reaches control. Hit tests follow what was last drawn, which can lag behind the layout.
        private bool Reaches(Control control, AvaPoint point)
            => Window.InputHitTest(point) is Avalonia.Visual hit && hit.GetSelfAndVisualAncestors().Contains(control);

        // A point of the plane of the brush window's picker, from (0, 0) at its top left to (1, 1), which can lie outside it.
        public AvaPoint InPlane(double x, double y)
        {
            ColorPlane plane = Window.GetVisualDescendants().OfType<ColorPlane>().Single(item => item.IsEffectivelyVisible);
            var fromCenter = new AvaPoint((x - 0.5) * plane.Bounds.Width, (y - 0.5) * plane.Bounds.Height);
            return HeadlessTestHelpers.Center(plane, Window) + fromCenter;
        }

        public void Press(AvaPoint point)
        {
            // A press at the same place soon after another would be a double click, which a slider takes as a reset.
            HeadlessTestHelpers.EndClickCount(Window, point);
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Render();
        }

        public void DragTo(AvaPoint point)
        {
            Window.MouseMove(point, RawInputModifiers.LeftMouseButton);
            Render();
        }

        public void Release(AvaPoint point)
        {
            Window.MouseUp(point, MouseButton.Left);
            Render();
        }

        public void Drag(AvaPoint from, AvaPoint to)
        {
            Press(from);
            DragTo(to);
            Release(to);
        }

        // The row of the first part of a field that shows its parts one by one.
        public PropertyEditor FirstPart()
            => Window.GetVisualDescendants().OfType<ComponentEditors>()
                .Single(parts => parts.IsEffectivelyVisible && ReferenceEquals(parts.Combined?.DataContext, Field("Parts")))
                .GetVisualDescendants().OfType<PropertyEditor>().First(row => row.IsEffectivelyVisible);

        // Drags the number of a row by its name, once a press there reaches it.
        public async Task DragByNameAsync(Func<Control> find, double by)
        {
            AvaPoint name = default;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    Render();
                    Control row = find();
                    Border border = row.GetVisualDescendants().OfType<Border>().First(item => item.Name == "FieldBorder");
                    name = HeadlessTestHelpers.Center(border, Window) + new AvaPoint(20 - border.Bounds.Width / 2, 0);
                    return Reaches(row, name);
                },
                message: "The name of the row is not where a press reaches it.");
            Press(name);
            for (int i = 1; i <= 3; i++)
                DragTo(name + new AvaPoint(by * i / 3, 0));
            Release(name + new AvaPoint(by, 0));
        }

        // The button over the parts of a field that shows them one by one, or that of a field.
        public PropertyEditorMenu HeaderMenu(string name)
            => Window.GetVisualDescendants().OfType<PropertyEditorMenu>()
                .Single(menu => menu.IsEffectivelyVisible && ReferenceEquals(menu.DataContext, Field(name)));

        // Whether the name above the parts of an input has the dot that says it was changed, and tells it.
        public bool HasDotInHeading(string name)
        {
            var row = (Panel)HeaderMenu(name).Parent!;
            bool hasDot = row.GetVisualDescendants().OfType<Ellipse>().Any(dot => dot.IsEffectivelyVisible && dot.Name != "valueDifferenceBadge");
            Assert.That(row.Children.Any(child => TipOf(child) == MessageStrings.SceneInput_ChangedInPlacement), Is.EqualTo(hasDot));
            return hasDot;
        }

        // The button of the color in the brush window, which has the markers on the color.
        public PropertyEditorMenu ColorMenu
            => Window.GetVisualDescendants().OfType<BrushEditorFlyoutPresenter>().Single()
                .GetVisualDescendants().OfType<PropertyEditorMenu>().Single(menu => menu.DataContext is ColorEditorViewModel);

        // Adds a marker on the color of the brush that the field of an input shows.
        public ElementMarker MarkColor(string field, string name)
        {
            var marker = new ElementMarker
            {
                ObjectId = { Value = ((SolidColorBrush)BrushShown(field)!).Id.Value },
                PropertyName = { Value = nameof(SolidColorBrush.Color) },
                Name = { Value = name },
            };
            Element.Markers.Add(marker);
            History.Commit("test setup");
            Render();
            return marker;
        }

        // An item of the menu of the row that shows the editor of the property that the field's value follows.
        public FAMenuFlyoutItem LinkedMenuItem(string name, string item)
        {
            PropertyEditor row = Window.GetVisualDescendants().OfType<PropertyEditor>().Single(editor => editor.IsEffectivelyVisible
                && editor.DataContext is PropertyEditorViewModel { LinkedFrom: { } own } && ReferenceEquals(own, Field(name)));
            var menu = (FAMenuFlyout)row.ContextFlyout!;
            menu.ShowAt(row);
            Render();
            FAMenuFlyoutItem found = menu.Items.OfType<FAMenuFlyoutItem>().Single(entry => entry.Name == item);
            menu.Hide();
            return found;
        }

        // Selects the placement of the panel and another one, which the panel then edits together.
        public async Task SelectTogetherAsync(SceneDrawable other)
        {
            History.Commit("test setup");
            var selection = Editor.GetRequiredService<IEditorSelection>();
            selection.Select(Element);
            selection.SelectedElements.Add(other.FindHierarchicalParent<Element>()!);
            await HeadlessTestHelpers.WaitUntilAsync(() => Tab.MultipleElements.Value?.Elements.Count == 2);
            Render();
        }

        public void Dispose()
        {
            // Every step runs whatever those before it threw, so that a failed test leaves no window or subscription.
            Exception? firstFailure = null;
            // A test that fails within a drag leaves its edit open, which the next test cannot reset.
            Try(() => History.TryCancelGesture());
            Try(ClosePopups);
            // Without the check of Render, which fails again once a guard has tripped.
            Try(() => HeadlessTestHelpers.Render(3));
            Try(Window.Close);
            Try(Tab.Dispose);
            // Last, as what comes before can still change IsChanged.
            foreach (EndlessChangeGuard guard in _guards)
                Try(guard.Dispose);
            if (firstFailure is not null)
                ExceptionDispatchInfo.Capture(firstFailure).Throw();

            void Try(Action step)
            {
                try
                {
                    step();
                }
                catch (Exception ex)
                {
                    firstFailure ??= ex;
                }
            }
        }
    }
}

using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using SkiaSharp;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The bar beside what is selected in the preview, and the same actions in the preview's menu.
[TestFixture, NonParallelizable]
public sealed class PreviewSelectionBarTests
{
    private static readonly Point s_title = PreviewEditingHost.Middle + new Vector(0, -120);
    private static readonly Point s_band = PreviewEditingHost.Middle + new Vector(0, 100);
    private static readonly Point s_background = new(40, 680);

    private static Task<PreviewEditingHost> OpenAsync()
    {
        TestGpu.RequireAnyDevice();
        return PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Picture(PreviewEditingHost.FrameWidth, PreviewEditingHost.FrameHeight, SKColors.DarkSlateGray, FrameFit.Fit),
            () => PreviewEditingHost.Rect(600, 160, 0, 100),
            () => PreviewEditingHost.Text(y: -120));
    }

    [AvaloniaTest]
    public async Task The_bar_offers_what_can_be_done_with_what_is_pressed()
    {
        using PreviewEditingHost host = await OpenAsync();
        Assert.That(host.ShowsBar, Is.False, "nothing is selected");

        await host.PressAsync(s_title);
        Assert.That(host.BarActions, Is.EqualTo(new[]
        {
            PreviewAction.EditText, PreviewAction.Fill, PreviewAction.Center, PreviewAction.Duplicate, PreviewAction.Delete, PreviewAction.More,
        }));
        await host.CaptureAsync("bar-text");

        await host.PressAsync(s_band);
        Assert.That(host.BarActions, Is.EqualTo(new[]
        {
            PreviewAction.Fill, PreviewAction.Center, PreviewAction.Duplicate, PreviewAction.Delete, PreviewAction.More,
        }));
        await host.CaptureAsync("bar-shape");

        await host.PressAsync(s_background);
        Assert.That(host.BarActions, Is.EqualTo(new[]
        {
            PreviewAction.Fit, PreviewAction.Replace, PreviewAction.FlipHorizontally, PreviewAction.Duplicate, PreviewAction.Delete, PreviewAction.More,
        }));
        await host.CaptureAsync("bar-picture");

        await host.PressAsync(s_title, RawInputModifiers.Shift);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        await host.PressAsync(s_background, RawInputModifiers.Shift);
        Assert.Multiple(() =>
        {
            Assert.That(host.Selection.SelectedElements, Is.EquivalentTo(new[] { host.Elements[1], host.Elements[2] }));
            Assert.That(host.View.transformHandlesOverlay.SelectionBoxes, Has.Count.EqualTo(2));
            Assert.That(host.View.transformHandlesOverlay.Drawable, Is.Null, "several elements have no handles");
            Assert.That(host.BarActions, Is.EqualTo(new[]
            {
                PreviewAction.Group, PreviewAction.Duplicate, PreviewAction.Delete, PreviewAction.More,
            }));
        });
        await host.CaptureAsync("bar-several");

        await host.PressAsync(s_band);
        Assert.That(host.Selection.SelectedElements, Is.EqualTo(new[] { host.Elements[1] }), "A press without Shift is for one element.");
    }

    [AvaloniaTest]
    public async Task The_bar_shows_only_for_what_is_selected_in_the_preview()
    {
        using PreviewEditingHost host = await OpenAsync();
        host.Selection.Select(host.Elements[2]);
        await host.RenderAsync();
        Assert.That((host.View.transformHandlesOverlay.Drawable is not null, host.ShowsBar), Is.EqualTo((true, false)), "selected in the timeline");

        await host.PressAsync(s_title);
        Assert.That(host.ShowsBar, Is.True, "pressed in the preview");

        host.Selection.Select(host.Elements[1]);
        await host.RenderAsync();
        Assert.That(host.ShowsBar, Is.False, "another one is selected in the timeline");

        await host.PressAsync(s_band);
        host.Player.SelectPreviewTool(PreviewTool.Hand);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.ShowsBar, Is.False, "the hand tool");

        host.Player.SelectPreviewTool(PreviewTool.Move);
        await host.RenderAsync();
        Assert.That(host.ShowsBar, Is.True, "back to the move tool");
    }

    [AvaloniaTest]
    public async Task The_bar_is_away_while_the_object_is_dragged_and_comes_back_beside_it()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        Rect before = BarBounds(host);

        Point from = host.ToWindow(s_title), to = from + new Vector(60, 40);
        host.Window.MouseDown(from, MouseButton.Left);
        Assert.That(host.ShowsBar, Is.True, "A press alone does not take it away.");
        host.Window.MouseMove(from + new Vector(20, 10), RawInputModifiers.LeftMouseButton);
        Assert.That(host.ShowsBar, Is.False);
        host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(to, MouseButton.Left);
        await host.RenderAsync();

        Assert.Multiple(() =>
        {
            Assert.That(host.ShowsBar, Is.True);
            Assert.That(BarBounds(host).Center.X - before.Center.X, Is.EqualTo(60).Within(1.5));
            Assert.That(BarBounds(host).Y - before.Y, Is.EqualTo(40).Within(1.5));
        });
    }

    [AvaloniaTest]
    public async Task The_bar_is_above_the_object_below_it_where_the_preview_ends_and_inside_what_fills_the_frame()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Rect(PreviewEditingHost.FrameWidth, PreviewEditingHost.FrameHeight),
            () => PreviewEditingHost.Rect(300, 100, 0, -300),
            () => PreviewEditingHost.Rect(60, 60, -600, 200));
        Rect viewport = Bounds(host, host.View.previewViewport), frame = Bounds(host, host.View.image);

        await host.PressAsync(new Point(640, 60));
        Rect below = BarBounds(host);
        Assert.That(below.Y, Is.EqualTo(host.ToWindow(new Point(640, 110)).Y + 14).Within(1.5), "below the object");
        Assert.That(below.Center.X, Is.EqualTo(frame.Center.X).Within(1.5));
        await host.CaptureAsync("bar-below");

        await host.PressAsync(new Point(40, 560));
        Rect side = BarBounds(host);
        Assert.Multiple(() =>
        {
            Assert.That(side.Bottom, Is.EqualTo(host.ToWindow(new Point(40, 530)).Y - 14).Within(1.5), "above the object");
            Assert.That(side.X, Is.GreaterThanOrEqualTo(viewport.X + 4));
            Assert.That(side.Right, Is.LessThanOrEqualTo(viewport.Right - 4));
        });
        await host.CaptureAsync("bar-side");

        await host.PressAsync(s_band);
        Assert.That(BarBounds(host).Y, Is.EqualTo(frame.Y + 8).Within(1.5), "inside the top edge of the frame");
        await host.CaptureAsync("bar-inside");
    }

    [AvaloniaTest]
    public async Task Duplicates_are_above_the_originals_and_beside_them_and_are_selected()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        int steps = host.History.UndoCount;
        await host.PressBarAsync(PreviewAction.Duplicate);

        Element copy = host.Selection.SelectedElements.Single();
        TranslateTransform place = Place(copy);
        Assert.Multiple(() =>
        {
            Assert.That(host.Elements, Has.No.Member(copy));
            Assert.That(copy.Range, Is.EqualTo(host.Elements[2].Range));
            Assert.That(copy.ZIndex.Value, Is.GreaterThan(host.Elements[2].ZIndex.Value));
            Assert.That((place.X.Value, place.Y.Value), Is.EqualTo((32f, -88f)));
            Assert.That(host.ShowsBar, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });

        host.History.Undo();
        Assert.That(host.Editor.Scene.Children, Is.EquivalentTo(host.Elements));
    }

    [AvaloniaTest]
    public async Task Duplicates_of_linked_elements_and_of_a_group_keep_their_layout()
    {
        using PreviewEditingHost host = await OpenAsync();
        Scene scene = host.Editor.Scene;
        scene.Groups.Add([host.Elements[1].Id.Value, host.Elements[2].Id.Value]);
        await host.PressAsync(s_title);
        await host.PressBarAsync(PreviewAction.Duplicate);
        Element text = host.Selection.SelectedElements.Single();
        Element band = scene.Children.Except(host.Elements).Single(element => element != text);
        Assert.Multiple(() =>
        {
            Assert.That((Place(text).X.Value, Place(text).Y.Value), Is.EqualTo((32f, -88f)));
            Assert.That((Place(band).X.Value, Place(band).Y.Value), Is.EqualTo((32f, 132f)), "linked, but not selected");
        });

        // Linked elements go into a group together, which then has the place.
        await host.PressBarAsync(PreviewAction.Delete);
        await host.PressAsync(s_title);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        await host.PressBarAsync(PreviewAction.Group);
        Element[] before = [.. scene.Children];
        await host.PressBarAsync(PreviewAction.Duplicate);
        Element group = host.Selection.SelectedElements.Single();
        Element[] held = [.. scene.Children.Except(before).Where(element => element != group)];
        Assert.Multiple(() =>
        {
            Assert.That((Place(group).X.Value, Place(group).Y.Value), Is.EqualTo((32f, 32f)));
            Assert.That(held.Select(element => (Place(element).X.Value, Place(element).Y.Value)), Is.EquivalentTo(new[] { (0f, 100f), (0f, -120f) }));
        });
    }

    [AvaloniaTest]
    public async Task Duplicates_of_a_group_go_after_its_empty_rows()
    {
        using PreviewEditingHost host = await OpenAsync();
        Scene scene = host.Editor.Scene;
        await host.PressAsync(s_title);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        await host.PressBarAsync(PreviewAction.Group);
        GroupElement group = GroupElement.Of(host.Selection.SelectedElements.Single())!.Value;
        group.Portal.Count.Value += 10;
        host.History.Commit("Setup");
        Element[] before = [.. scene.Children];

        host.Player.DuplicateSelection();

        Element[] copies = [.. scene.Children.Except(before)];
        Assert.That(copies, Has.Length.EqualTo(3));
        Assert.That(copies.Min(element => element.ZIndex.Value), Is.GreaterThan(group.LastLayer));
    }

    [AvaloniaTest]
    public async Task Shift_takes_an_element_out_again_also_on_the_mark_in_its_middle()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_band);
        Point mark = host.View.transformHandlesOverlay.PivotImage / host.View.transformHandlesOverlay.FrameScale;
        Assert.That(host.View.transformHandlesOverlay.HitTest(host.View.transformHandlesOverlay.PivotImage), Is.EqualTo(TransformHandlesOverlay.HandleKind.Center));
        int steps = host.History.UndoCount;
        await host.PressAsync(mark, RawInputModifiers.Shift);
        Assert.That((host.Selection.SelectedElements.Count, host.ShowsBar, host.History.UndoCount), Is.EqualTo((0, false, steps)));

        await host.PressAsync(mark, RawInputModifiers.Shift);
        Assert.That(host.Selection.SelectedElements, Is.EqualTo(new[] { host.Elements[1] }));
    }

    [AvaloniaTest]
    public async Task The_bar_centers_turns_over_groups_and_deletes_each_in_one_step()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        int steps = host.History.UndoCount;
        await host.PressBarAsync(PreviewAction.Center);
        TranslateTransform place = Place(host.Elements[2]);
        Assert.That((place.X.Value, place.Y.Value, host.History.UndoCount), Is.EqualTo((0f, 0f, steps + 1)));
        await host.CaptureAsync("bar-centered");

        await host.PressAsync(s_background);
        await host.PressBarAsync(PreviewAction.FlipHorizontally);
        var picture = (SourceImage)host.Elements[0].Objects.Single();
        Assert.That(((TransformGroup)picture.Transform.Value!).Children.OfType<ScaleTransform>().Single().ScaleX.Value, Is.EqualTo(-100));
        Assert.That(host.History.UndoCount, Is.EqualTo(steps + 2));

        await host.PressBarAsync(PreviewAction.Delete);
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.Scene.Children, Is.EquivalentTo(new[] { host.Elements[1], host.Elements[2] }));
            Assert.That(host.Selection.SelectedElements, Is.Empty);
            Assert.That(host.ShowsBar, Is.False);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 3));
        });
    }

    // The scale of the picture can follow that of another object, or an expression.
    [AvaloniaTest]
    public async Task Mirroring_changes_what_the_scale_follows_unless_it_is_locked_or_an_expression()
    {
        using PreviewEditingHost host = await OpenAsync();
        ScaleTransform own = ScaleOf(host.Elements[0]), followed = ScaleOf(host.Elements[1]);
        own.ScaleX.Expression = new ReferenceExpression<float>(followed.Id.Value, nameof(ScaleTransform.ScaleX));
        await host.RenderAsync();
        await host.PressAsync(s_background);
        await host.PressBarAsync(PreviewAction.FlipHorizontally);
        Assert.That((own.ScaleX.Value, followed.ScaleX.Value), Is.EqualTo((100f, -100f)));

        host.Elements[1].IsLocked.Value = true;
        await host.PressBarAsync(PreviewAction.FlipHorizontally);
        Assert.That((own.ScaleX.Value, followed.ScaleX.Value), Is.EqualTo((100f, -100f)), "locked");

        own.ScaleX.Expression = Expression.Create<float>("50 + 30");
        await host.PressBarAsync(PreviewAction.FlipHorizontally);
        Assert.That((own.ScaleX.Value, followed.ScaleX.Value), Is.EqualTo((100f, -100f)), "an expression");

        own.ScaleX.Expression = null;
        ((Drawable)host.Elements[0].Objects.Single()).Transform.Expression
            = new ReferenceExpression<Transform?>(((Drawable)host.Elements[2].Objects.Single()).Transform.Value!.Id.Value);
        // The bar moves with the picture.
        await host.RenderAsync();
        await host.PressBarAsync(PreviewAction.FlipHorizontally);
        Assert.That((own.ScaleX.Value, followed.ScaleX.Value), Is.EqualTo((100f, -100f)), "an expression in place of the whole transform");

        static ScaleTransform ScaleOf(Element element)
            => CanonicalTransformLayout.Ensure((Drawable)element.Objects.Single(), CompositionContext.Default).Scale;
    }

    [AvaloniaTest]
    public async Task Centering_leaves_a_direction_that_an_expression_gives()
    {
        using PreviewEditingHost host = await OpenAsync();
        TranslateTransform place = Place(host.Elements[1]);
        place.X.Value = 10;
        place.X.Expression = Expression.Create<float>("50 + 30");
        await host.PressAsync(s_band);
        await host.PressBarAsync(PreviewAction.Center);
        Assert.That((place.X.Value, place.Y.Value), Is.EqualTo((10f, 0f)));
    }

    // Its second object is the one that is pressed.
    [AvaloniaTest]
    public async Task What_is_pressed_gets_the_handles_and_the_menu_and_not_what_is_beside_it_in_the_element()
    {
        using PreviewEditingHost host = await OpenAsync();
        RectShape second = PreviewEditingHost.Rect(200, 60, 0, 240);
        host.Elements[1].AddObject(second);
        await host.RenderAsync();
        await host.PressAsync(PreviewEditingHost.Middle + new Vector(0, 240), RawInputModifiers.Shift);
        await host.RenderAsync();
        Assert.That(host.View.transformHandlesOverlay.Drawable, Is.SameAs(second));

        // The menu is for what it is opened on, too.
        await host.PressAsync(s_band, button: MouseButton.Right);
        Assert.That(host.Player.Selection.Value!.Drawable, Is.SameAs(host.Elements[1].Objects[0]));
        await host.ChooseInMenuAsync(PreviewAction.Center);
        Assert.That(((TransformGroup)second.Transform.Value!).Children.OfType<TranslateTransform>().Single().Y.Value, Is.EqualTo(240));
    }

    [AvaloniaTest]
    public async Task A_command_without_keys_leaves_the_others_theirs()
    {
        using PreviewEditingHost host = await OpenAsync();
        ContextCommandManager manager = AppHelper.GetContextCommandManager!()!;
        ContextCommandEntry group = manager.GetDefinitions<TimelineTabExtension>().Single(entry => entry.Definition.Id == "timeline.group");
        KeyGesture? keys = PreviewSelectionBar.GetGesture(PreviewAction.Group);
        manager.ChangeKeyGesture(group, null, ContextCommandManager.CurrentPlatform);
        try
        {
            await host.PressAsync(s_title);
            await host.PressKeysAsync(PreviewAction.Duplicate);
            Assert.That(host.Editor.Scene.Children, Has.Count.EqualTo(4));
        }
        finally
        {
            manager.ChangeKeyGesture(group, keys, ContextCommandManager.CurrentPlatform);
        }
    }

    [AvaloniaTest]
    public async Task The_keys_that_the_bar_names_work_in_the_preview()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        int steps = host.History.UndoCount;
        await host.PressKeysAsync(PreviewAction.Duplicate);
        Element copy = host.Selection.SelectedElements.Single();
        Assert.That((host.Editor.Scene.Children.Count, host.History.UndoCount), Is.EqualTo((4, steps + 1)));

        await host.PressKeysAsync(PreviewAction.Delete);
        Assert.That(host.Editor.Scene.Children, Has.No.Member(copy));

        await host.PressAsync(s_title);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        await host.PressKeyAsync(Key.Escape);
        Assert.That((host.Selection.SelectedElements.Count, host.ShowsBar), Is.EqualTo((0, false)));

        await host.PressAsync(s_title);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        await host.PressKeysAsync(PreviewAction.Group);
        Assert.That(host.Elements, Has.No.Member(host.Selection.SelectedElements.Single()));
    }

    // A group has no size of its own, and so no handles.
    [AvaloniaTest]
    public async Task A_group_that_is_made_in_the_preview_has_a_box_and_the_bar_and_stops_in_the_middle_too()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        await host.PressAsync(s_band, RawInputModifiers.Shift);
        int steps = host.History.UndoCount;
        await host.PressBarAsync(PreviewAction.Group);
        await host.RenderAsync();

        Element group = host.Selection.SelectedElements.Single();
        Assert.Multiple(() =>
        {
            Assert.That(host.Elements, Has.No.Member(group));
            Assert.That(host.View.transformHandlesOverlay.SelectionBoxes, Has.Count.EqualTo(1));
            Assert.That(host.BarActions, Is.EqualTo(new[] { PreviewAction.Center, PreviewAction.Duplicate, PreviewAction.Delete, PreviewAction.More }));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });
        await host.CaptureAsync("bar-group");

        await host.PressBarAsync(PreviewAction.Center);
        await host.RenderAsync();
        Rect frame = Bounds(host, host.View.image);
        double Off() => Bounds(host, host.View.transformHandlesOverlay).Y + host.View.transformHandlesOverlay.SelectedBounds!.Value.Center.Y - frame.Center.Y;
        Assert.That(Off(), Is.Zero.Within(0.6));
        TranslateTransform place = Place(group);
        float middle = place.Y.Value;

        Point from = host.ToWindow(PreviewEditingHost.Middle + new Vector(-200, 100 + middle));
        host.Window.MouseDown(from, MouseButton.Left);
        host.Window.MouseMove(from + new Vector(0, 60), RawInputModifiers.LeftMouseButton);
        host.Window.MouseMove(from + new Vector(0, 4), RawInputModifiers.LeftMouseButton);
        Assert.That(place.Y.Value, Is.EqualTo(middle).Within(0.01), "4 px beside the middle");
        host.Window.MouseUp(from + new Vector(0, 4), MouseButton.Left);
        await host.RenderAsync();
    }

    [AvaloniaTest]
    public async Task The_fill_opens_the_window_of_the_property_panel_and_closes_it()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_band);
        await host.PressBarAsync(PreviewAction.Fill);
        await host.RenderAsync();
        BrushEditorViewModel fill = FindFill(host);
        Assert.That(fill.IsWindowOpen.Value, Is.True);
        await host.CaptureAsync("bar-fill-window");

        await host.PressBarAsync(PreviewAction.Fill);
        await host.RenderAsync();
        Assert.That(fill.IsWindowOpen.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task The_fit_is_chosen_in_a_menu()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_background);
        FrameFitEditorViewModel fit = host.Player.Selection.Value!.Fit!;
        FAMenuFlyout menu = PlayerView.CreateFitMenu(fit);
        FARadioMenuFlyoutItem[] items = [.. menu.Items.OfType<FARadioMenuFlyoutItem>()];
        Assert.That(items.Select(item => item.IsChecked), Is.EqualTo(new[] { true, false, false }));

        items[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(((SourceImage)host.Elements[0].Objects.Single()).FrameFit.Value, Is.EqualTo(FrameFit.None));
            Assert.That(host.Player.Selection.Value!.FitText.Value, Is.EqualTo(items[2].Text), "the button says what is chosen");
        });

        // The menu of the preview has it too, for when the bar is off.
        await host.PressAsync(s_background, button: MouseButton.Right);
        Assert.That(host.MenuActions, Is.EqualTo(new[]
        {
            PreviewAction.Fit, PreviewAction.Replace, PreviewAction.FlipHorizontally, PreviewAction.Duplicate, PreviewAction.Delete,
        }));
        FAMenuFlyoutSubItem fits = host.Menu.Items.OfType<FAMenuFlyoutSubItem>().Single();
        items = [.. fits.Items.OfType<FARadioMenuFlyoutItem>()];
        Assert.That(items.Select(item => item.IsChecked), Is.EqualTo(new[] { false, false, true }));
        items[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        await host.CaptureAsync("menu-picture");
        host.Menu.Hide();
        await host.RenderAsync();
        Assert.That(((SourceImage)host.Elements[0].Objects.Single()).FrameFit.Value, Is.EqualTo(FrameFit.Fill));

        HeadlessTestHelpers.Click(host.Bar.fitButton, ticks: 3);
        await host.CaptureAsync("bar-fit-menu");
    }

    [AvaloniaTest]
    public async Task The_menu_is_for_the_object_it_is_opened_on_and_has_the_actions_of_the_bar()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        await host.PressAsync(s_band, button: MouseButton.Right);
        Assert.Multiple(() =>
        {
            Assert.That(host.Selection.SelectedElements, Is.EqualTo(new[] { host.Elements[1] }));
            Assert.That(host.MenuActions, Is.EqualTo(new[] { PreviewAction.Fill, PreviewAction.Center, PreviewAction.Duplicate, PreviewAction.Delete }));
        });
        await host.CaptureAsync("menu-shape");
        await host.ChooseInMenuAsync(PreviewAction.Center);
        Assert.That(Place(host.Elements[1]).Y.Value, Is.Zero);
        host.History.Undo();
        await host.RenderAsync();

        // On one of several it is for all of them.
        await host.PressAsync(s_title, RawInputModifiers.Shift);
        await host.PressAsync(s_band, button: MouseButton.Right);
        Assert.Multiple(() =>
        {
            Assert.That(host.Selection.SelectedElements, Has.Count.EqualTo(2));
            Assert.That(host.MenuActions, Is.EqualTo(new[] { PreviewAction.Group, PreviewAction.Duplicate, PreviewAction.Delete }));
        });
        host.Menu.Hide();

        host.Player.IsFrameOnlyView.Value = true;
        await host.PressAsync(s_title, button: MouseButton.Right);
        Assert.That(host.MenuActions, Is.Empty, "The frame-only view edits nothing.");
        host.Menu.Hide();
    }

    [AvaloniaTest]
    public async Task The_menu_takes_the_bar_away_for_good()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_title);
        try
        {
            await host.PressAsync(s_title, button: MouseButton.Right);
            var shows = (FAToggleMenuFlyoutItem)host.Menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.PreviewBar_Show);
            Assert.That(shows.IsChecked, Is.True);
            shows.IsChecked = false;
            shows.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            host.Menu.Hide();
            await host.PressAsync(s_band);
            Assert.That((host.ShowsBar, TestShell.Configuration.EditorConfig.ShowPreviewBar.Value), Is.EqualTo((false, false)));
        }
        finally
        {
            TestShell.Configuration.EditorConfig.ShowPreviewBar.Value = true;
        }

        HeadlessTestHelpers.Render(2);
        Assert.That(host.ShowsBar, Is.True, "The setting brings it back.");
    }

    [AvaloniaTest]
    public async Task A_locked_element_can_be_selected_but_not_changed()
    {
        using PreviewEditingHost host = await OpenAsync();
        host.Elements[1].IsLocked.Value = true;
        await host.PressAsync(s_band);
        PreviewSelectionViewModel selection = host.Player.Selection.Value!;
        Assert.That(host.BarActions.Where(selection.IsEnabled), Is.EqualTo(new[] { PreviewAction.More }));
        await host.CaptureAsync("bar-locked");

        host.Elements[1].IsLocked.Value = false;
        await host.RenderAsync();
        Assert.That(host.BarActions.Where(selection.IsEnabled), Is.EqualTo(host.BarActions));
    }

    private static TranslateTransform Place(Element element)
        => ((TransformGroup)element.Objects.OfType<Drawable>().Single().Transform.Value!).Children.OfType<TranslateTransform>().Single();

    private static BrushEditorViewModel FindFill(PreviewEditingHost host)
        => (BrushEditorViewModel)host.Editor.FindToolTab<ElementPropertyTabViewModel>()!
            .FindEditor(host.Player.Selection.Value!.Drawable!, nameof(Shape.Fill))!;

    private static Rect BarBounds(PreviewEditingHost host) => Bounds(host, host.Bar);

    private static Rect Bounds(PreviewEditingHost host, Visual visual)
        => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(host.Window)!.Value);
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.SceneInputs.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Matrix = Beutl.Graphics.Matrix;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// Inputs of the scene made from elements that are clicked in the preview.
[TestFixture, NonParallelizable]
public sealed class PreviewSceneInputTests
{
    private const int Picture = 0;
    private const int Band = 1;
    private const int Name = 2;

    private static readonly Point s_onPicture = new(1000, 120);
    private static readonly Point s_onBand = new(1000, 600);
    private static readonly Point s_onName = new(320, 560);

    // A picture that fills the frame, a band at its bottom and a name on it.
    private static async Task<PreviewEditingHost> OpenAsync(bool adds = true)
    {
        PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Picture(1280, 720, new SKColor(0xE5, 0x8A, 0x7D)),
            () => PreviewEditingHost.Rect(1280, 240, 0, 240, new SolidColorBrush(Color.Parse("#1F7391"))),
            () => PreviewEditingHost.Text("0", 100, -320, 200));
        await host.AddBoxFontAsync();
        ((TextBlock)host.Elements[Name].Objects[0]).FontFamily.Value = new FontFamily(PreviewEditingHost.BoxFont);
        host.Elements[Picture].Name.Value = "写真";
        host.Elements[Band].Name.Value = "帯";
        host.Elements[Name].Name.Value = "地名";
        host.History.Commit("test setup");
        host.Selection.Select(null);
        await host.RenderAsync();
        if (adds) await AddAsync(host);
        return host;
    }

    // The + of the scene's inputs, which ends the adding as well.
    private static async Task AddAsync(PreviewEditingHost host)
    {
        bool adds = SelectionOf(host).Picker is not null;
        ScenePanelView panel = host.Window.GetVisualDescendants().OfType<ScenePanelView>().Single(view => view.IsEffectivelyVisible);
        Button button = panel.FindControl<Button>("addInputButton")!;
        button.BringIntoView();
        HeadlessTestHelpers.Render(3);
        await RevealHostTests.UntilSettled(host.Window);
        HeadlessTestHelpers.Click(button);
        await host.RenderAsync();
        Assert.That(SelectionOf(host).Picker is not null, Is.EqualTo(!adds));
    }

    private static IPropertyLinkSelection SelectionOf(PreviewEditingHost host) => host.Editor.GetRequiredService<IPropertyLinkSelection>();

    private static SceneInputPickOverlay OverlayOf(PreviewEditingHost host) => host.View.inputPickOverlay;

    private static async Task HoverAsync(PreviewEditingHost host, Point at)
    {
        host.Window.MouseMove(host.ToWindow(at));
        await host.RenderAsync();
    }

    private static SceneInputChoicesViewModel Menu(PreviewEditingHost host)
        => (SceneInputChoicesViewModel?)((Control?)host.View.InputMenu?.Content)?.DataContext ?? throw new AssertionException("No menu is open.");

    private static SceneInputChoiceViewModel Choice(PreviewEditingHost host, string name)
        => Menu(host) is var menu ? menu.Frequent.Concat(menu.Others).Single(choice => choice.Name == name) : null!;

    // Its row in the menu.
    private static async Task ChooseAsync(PreviewEditingHost host, string name)
    {
        SceneInputChoiceViewModel choice = Choice(host, name);
        ToggleButton row = ((SceneInputChoiceList)host.View.InputMenu!.Content!).GetVisualDescendants().OfType<ToggleButton>()
            .Single(button => ReferenceEquals(button.DataContext, choice));
        row.BringIntoView();
        HeadlessTestHelpers.Render(2);
        HeadlessTestHelpers.Click(row);
        await host.RenderAsync();
    }

    private static string[] Inputs(PreviewEditingHost host) => [.. host.Editor.Scene.Inputs.Select(input => input.Name.Value)];

    private static string?[] Badges(PreviewEditingHost host) => [.. OverlayOf(host).Badges.Select(badge => badge.Text)];

    private static T ObjectOf<T>(PreviewEditingHost host, int element) => host.Elements[element].Objects.OfType<T>().First();

    [AvaloniaTest]
    public async Task The_element_under_the_pointer_has_a_box_and_its_name()
    {
        using PreviewEditingHost host = await OpenAsync();

        await HoverAsync(host, s_onName);
        Assert.That(OverlayOf(host).TagText, Is.EqualTo("地名"));
        Assert.That(host.View.framePanel.Cursor, Is.SameAs(Cursors.Hand));
        await host.CaptureAsync("inputs-hover");

        await HoverAsync(host, s_onBand);
        Assert.That(OverlayOf(host).Target, Is.SameAs(host.Elements[Band]));
        await HoverAsync(host, s_onPicture);
        Assert.That(OverlayOf(host).TagText, Is.EqualTo("写真"));
        await host.CaptureAsync("inputs-hover-picture");
        Assert.That(host.Selection.SelectedObject.Value, Is.Null);

        host.Window.MouseMove(new Point(4, 4));
        await host.RenderAsync();
        Assert.That(OverlayOf(host).Target, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_click_opens_a_menu_that_makes_inputs_and_takes_them_out_again()
    {
        using PreviewEditingHost host = await OpenAsync();
        var text = ObjectOf<TextBlock>(host, Name);
        var fill = (SolidColorBrush)text.Fill.Value!;
        int before = host.History.UndoCount;

        await host.PressAsync(s_onName);
        Assert.Multiple(() =>
        {
            Assert.That(Menu(host).Name, Is.EqualTo("地名"));
            Assert.That(Menu(host).Frequent.Select(choice => choice.Name),
                Is.EqualTo(new[] { GraphicsStrings.TextBlock_Text, GraphicsStrings.Fill, GraphicsStrings.TextBlock_Size }));
            Assert.That(Menu(host).Others.Select(choice => choice.Name), Does.Contain(GraphicsStrings.TextBlock_FontFamily));
            Assert.That(Choice(host, GraphicsStrings.TextBlock_Text).ValueText, Is.EqualTo("0"));
            Assert.That(Choice(host, GraphicsStrings.TextBlock_Size).ValueText, Is.EqualTo("100"));
            Assert.That(Choice(host, GraphicsStrings.Fill).HasSwatch, Is.True);
            Assert.That(host.Selection.SelectedObject.Value, Is.Null, "A click selects nothing.");
        });

        await ChooseAsync(host, GraphicsStrings.TextBlock_Text);
        await ChooseAsync(host, GraphicsStrings.Fill);
        await host.CaptureAsync("inputs-menu");
        Assert.Multiple(() =>
        {
            Assert.That(Inputs(host), Is.EqualTo(new[] { $"地名 {GraphicsStrings.TextBlock_Text}", $"地名 {GraphicsStrings.Fill}" }));
            Assert.That(SceneInputOperations.FindFollowed([fill.Color]), Is.SameAs(host.Editor.Scene.Inputs[1]));
            Assert.That(Choice(host, GraphicsStrings.Fill).IsInput, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(before + 2));
            Assert.That(Badges(host), Is.EqualTo(new[] { "2" }));
            Assert.That(host.Window.GetVisualDescendants().OfType<SceneInputItemView>().SelectMany(item => item.GetVisualDescendants().OfType<PropertyLinkRow>())
                .Select(row => row.PresentedControl.Opacity), Is.EqualTo(new[] { 1.0, 1.0 }), "The list shows what was made.");
        });

        await ChooseAsync(host, GraphicsStrings.TextBlock_Text);
        Assert.Multiple(() =>
        {
            Assert.That(Inputs(host), Is.EqualTo(new[] { $"地名 {GraphicsStrings.Fill}" }));
            Assert.That(text.Text.HasExpression, Is.False);
            Assert.That(text.Text.Value, Is.EqualTo("0"));
            Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Inputs(host), Has.Length.EqualTo(2));
            Assert.That(Choice(host, GraphicsStrings.TextBlock_Text).IsInput, Is.True, "The menu follows an undo.");
        });
    }

    [AvaloniaTest]
    public async Task An_input_that_others_follow_stays_when_a_property_is_taken_out()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        var band = ObjectOf<RectShape>(host, Band);
        var picture = ObjectOf<SourceImage>(host, Picture);
        SceneInput input = SceneInputOperations.Create(host.Editor.Scene, [band.Opacity], default);
        SceneInputOperations.Link(input, [band.Opacity]);
        SceneInputOperations.Link(input, [picture.Opacity]);
        host.History.Commit("test setup");
        await AddAsync(host);
        Assert.That(Badges(host), Is.EqualTo(new[] { "1", "1" }));

        await host.PressAsync(s_onBand);
        await ChooseAsync(host, GraphicsStrings.Opacity);
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.Scene.Inputs, Is.EqualTo(new[] { input }));
            Assert.That(band.Opacity.HasExpression, Is.False);
            Assert.That(picture.Opacity.HasExpression, Is.True);
            Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
        });
    }

    [AvaloniaTest]
    public async Task The_next_click_at_the_same_place_is_for_the_element_below()
    {
        using PreviewEditingHost host = await OpenAsync();

        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Name]));
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Band]));
        Assert.That(OverlayOf(host).Target, Is.SameAs(host.Elements[Band]));
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Picture]));
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Name]), "After the last one it starts over.");

        await host.PressAsync(s_onPicture);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Picture]), "A click elsewhere is for what is there.");
        await host.PressAsync(s_onPicture);
        Assert.That(host.View.InputMenu, Is.Null, "With nothing below, the click closes the menu.");
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Name]));
    }

    // The middle of an O has nothing of the letter.
    [AvaloniaTest]
    public async Task A_text_is_picked_between_the_strokes_of_its_letters_too([Values] bool isInGroup)
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Rect(1280, 720), () => PreviewEditingHost.Text("O", 400), () => PreviewEditingHost.Rect(40, 40, 500, 0));
        if (isInGroup)
        {
            host.Selection.SelectOnly([host.Elements[1], host.Elements[2]]);
            host.Player.GroupSelection();
        }

        host.Selection.Select(null);
        await host.RenderAsync();
        await AddAsync(host);

        await host.PressAsync(PreviewEditingHost.Middle);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[1]));
        await host.PressAsync(PreviewEditingHost.Middle);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[0]));
    }

    [AvaloniaTest]
    public async Task An_element_in_a_group_is_picked_itself()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        host.Selection.SelectOnly([host.Elements[Band], host.Elements[Name]]);
        host.Player.GroupSelection();
        host.Selection.Select(null);
        await host.RenderAsync();
        await AddAsync(host);

        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Name]));
        await ChooseAsync(host, GraphicsStrings.TextBlock_Size);
        Assert.That(Inputs(host), Is.EqualTo(new[] { $"地名 {GraphicsStrings.TextBlock_Size}" }));
        Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Band]));
        await host.CaptureAsync("inputs-group");
        await host.PressAsync(s_onName);
        Assert.That(GroupElement.Of(Menu(host).Element), Is.Not.Null, "The group comes after what it holds.");
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Picture]));
    }

    [AvaloniaTest]
    public async Task An_element_that_its_group_moves_into_the_frame_is_picked_too()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Rect(200, 200, -800, 0), () => PreviewEditingHost.Rect(200, 200, -800, 220));
        host.Selection.SelectOnly(host.Elements);
        host.Player.GroupSelection();
        host.Selection.Select(null);
        DrawableGroup group = host.Editor.Scene.Children.Single(element => GroupElement.Of(element) is not null).Objects.OfType<DrawableGroup>().Single();
        ((TransformGroup)group.Transform.Value!).Children.Add(new TranslateTransform(800, 0));
        host.History.Commit("test setup");
        await host.RenderAsync();
        await AddAsync(host);

        Drawable shape = ObjectOf<RectShape>(host, 0);
        SceneRenderer renderer = host.Editor.Renderer.Value;
        (Beutl.Graphics.Rect box, Matrix transform) = RenderThread.Dispatcher.Invoke(() => renderer.GetLocalBoundary(shape))!.Value;
        Beutl.Graphics.Point middle = transform.Transform(box.Center);
        Assert.That(middle.X, Is.EqualTo(640).Within(1));
        await host.PressAsync(new Point(middle.X, middle.Y));
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[0]));
    }

    [AvaloniaTest]
    public async Task The_menu_follows_the_time_and_closes_when_its_object_is_replaced()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        var band = ObjectOf<RectShape>(host, Band);
        band.TransformOrigin.Value = new Beutl.Graphics.RelativePoint(12, 34, Beutl.Graphics.RelativeUnit.Absolute);
        var animation = new KeyFrameAnimation<float>();
        foreach ((double time, float value) in new[] { (0.0, 100f), (2.0, 50f) })
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = value }, Easing = { Value = new LinearEasing() } }, out _);
        band.Opacity.SetKeyFrameAnimation(animation);
        host.History.Commit("test setup");
        await AddAsync(host);

        await host.PressAsync(s_onBand);
        SceneInputChoiceViewModel opacity = Choice(host, GraphicsStrings.Opacity);
        Assert.That(opacity.ValueText, Is.EqualTo("100%"));
        Assert.That(Choice(host, GraphicsStrings.TransformOrigin).ValueText, Is.EqualTo("12, 34"));
        bool isTold = false;
        opacity.PropertyChanged += (_, _) => isTold = true;
        host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1));
        await host.RenderAsync();
        Assert.That(opacity.ValueText, Is.EqualTo("75%"));
        Assert.That(isTold, Is.True);

        double top = OverlayOf(host).TargetCorners.Min(corner => corner.Y);
        ((TransformGroup)band.Transform.Value!).Children.OfType<TranslateTransform>().Single().Y.Value -= 72;
        host.History.Commit("move");
        await host.RenderAsync();
        Assert.That(OverlayOf(host).TargetCorners.Min(corner => corner.Y),
            Is.EqualTo(top - (72 * host.View.image.Bounds.Width / PreviewEditingHost.FrameWidth)).Within(1), "The box stays with the element.");

        band.Transform.Value = new TransformGroup { Children = { new TranslateTransform(0, 240) } };
        host.History.Commit("replace");
        await host.RenderAsync();
        Assert.That(host.View.InputMenu, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_locked_element_has_no_menu_and_the_next_click_is_for_the_one_below()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        host.Elements[Name].IsLocked.Value = true;
        host.History.Commit("lock");
        await AddAsync(host);

        await HoverAsync(host, s_onName);
        Assert.That(OverlayOf(host).TagText, Is.EqualTo("地名"));
        Assert.That(host.View.framePanel.Cursor, Is.Null);
        await host.CaptureAsync("inputs-locked");
        await host.PressAsync(s_onName);
        Assert.That(host.View.InputMenu, Is.Null);
        await host.PressAsync(s_onName);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Band]));
    }

    [AvaloniaTest]
    public async Task Escape_closes_the_menu_and_then_ends_the_adding()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_onBand);
        await ChooseAsync(host, GraphicsStrings.Fill);

        await host.PressKeyAsync(Key.Escape);
        Assert.That(host.View.InputMenu, Is.Null);
        Assert.That(SelectionOf(host).Picker, Is.Not.Null, "The first key is for the menu.");
        Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));

        await host.PressKeyAsync(Key.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(SelectionOf(host).Picker, Is.Null);
            Assert.That(OverlayOf(host).Target, Is.Null);
            Assert.That(OverlayOf(host).Badges, Is.Empty, "The numbers are only there while inputs are added.");
            Assert.That(host.View.framePanel.Cursor, Is.Null);
        });

        await host.PressAsync(s_onBand);
        Assert.That(host.View.InputMenu, Is.Null);
        Assert.That(host.Selection.SelectedObject.Value, Is.SameAs(host.Elements[Band]), "A click selects again.");
        Assert.That(host.View.transformHandlesOverlay.Drawable, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task The_arrow_keys_and_the_space_key_choose_in_the_menu()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_onBand);

        await host.PressKeyAsync(Key.Down);
        await host.PressKeyAsync(Key.Space);
        Assert.That(Menu(host).Frequent.Select(choice => choice.Name),
            Is.EqualTo(new[] { GraphicsStrings.Fill, GraphicsStrings.Width, GraphicsStrings.Height }));
        Assert.That(Inputs(host), Is.EqualTo(new[] { $"帯 {GraphicsStrings.Width}" }));
    }

    [AvaloniaTest]
    public async Task The_numbers_are_at_the_corners_within_the_frame_and_keep_their_size()
    {
        using PreviewEditingHost host = await OpenAsync();
        foreach ((Point at, string property) in new[]
                 {
                     (s_onName, GraphicsStrings.TextBlock_Text), (s_onBand, GraphicsStrings.Fill), (s_onPicture, GraphicsStrings.Opacity),
                 })
        {
            await host.PressAsync(at);
            await ChooseAsync(host, property);
        }

        await host.PressKeyAsync(Key.Escape);
        Assert.That(Badges(host), Is.EqualTo(new[] { "1", "1", "1" }));
        await host.CaptureAsync("inputs-numbers");
        Rect frame = new Rect(host.View.image.Bounds.Size).TransformToAABB(host.View.image.TransformToVisual(OverlayOf(host))!.Value);
        foreach ((_, Point center) in OverlayOf(host).Badges) Assert.That(frame.Deflate(8).Contains(center), Is.True, center.ToString());

        await HoverAsync(host, s_onName);
        host.Player.FrameMatrix.Value = Matrix.CreateScale(2, 2) * Matrix.CreateTranslation(-200, -400);
        await host.RenderAsync();
        await host.CaptureAsync("inputs-zoomed");
        Assert.That(OverlayOf(host).Badges, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    public async Task The_hand_moves_the_frame_and_the_frame_only_view_has_no_marks()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_onBand);
        await ChooseAsync(host, GraphicsStrings.Fill);

        host.Player.IsHandMode.Value = true;
        host.Player.IsMoveMode.Value = false;
        await host.RenderAsync();
        Assert.That(host.View.InputMenu, Is.Null);
        await host.PressAsync(s_onBand);
        Assert.That(host.View.InputMenu, Is.Null, "The hand moves the frame.");

        host.Player.IsHandMode.Value = false;
        host.Window.MouseMove(host.ToWindow(s_onBand));
        host.Window.MouseDown(host.ToWindow(s_onBand), MouseButton.Left);
        host.Player.IsHandMode.Value = true;
        host.Window.MouseUp(host.ToWindow(s_onBand), MouseButton.Left);
        await host.RenderAsync();
        Assert.That(host.View.InputMenu, Is.Null, "The hand came before the release.");

        host.Player.IsHandMode.Value = false;
        host.Player.IsCropMode.Value = true;
        await host.PressAsync(s_onBand);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[Band]), "Any other tool makes way.");

        host.Player.IsCropMode.Value = false;
        host.Player.IsMoveMode.Value = true;
        host.Player.ToggleFrameOnlyView();
        await host.RenderAsync();
        Assert.That(host.View.InputMenu, Is.Null);
        Assert.That(OverlayOf(host).Badges, Is.Empty);
        host.Player.ToggleFrameOnlyView();
        await host.RenderAsync();
        Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
    }

    [AvaloniaTest]
    public async Task An_answer_that_comes_after_a_change_to_the_hand_shows_nothing()
    {
        using PreviewEditingHost host = await OpenAsync();
        using (var answers = new ManualResetEventSlim())
        {
            RenderThread.Dispatcher.Dispatch(() => answers.Wait(TestLimits.Hang));
            host.Window.MouseMove(host.ToWindow(s_onName));
            host.Player.IsMoveMode.Value = false;
            host.Player.IsHandMode.Value = true;
            HeadlessTestHelpers.Render();
            answers.Set();
            await host.RenderAsync();
        }

        Assert.That(OverlayOf(host).Target, Is.Null);
        host.Player.IsHandMode.Value = false;
        host.Player.IsMoveMode.Value = true;
        await HoverAsync(host, s_onBand);
        Assert.That(OverlayOf(host).Target, Is.SameAs(host.Elements[Band]), "The next move of the pointer is searched for again.");
    }

    [AvaloniaTest]
    public async Task The_path_editor_makes_way()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => new GeometryShape
        {
            Data = { Value = new PathGeometry { Figures = { new PathFigure { IsClosed = { Value = true }, StartPoint = { Value = new(0, 0) }, Segments = { new LineSegment(400, 0), new LineSegment(400, 400), new LineSegment(0, 400) } } } } },
            Fill = { Value = new SolidColorBrush(Colors.SteelBlue) },
        });
        await host.PressAsync(PreviewEditingHost.Middle);
        await host.PressBarAsync(PreviewAction.EditPath);
        Assert.That(host.Player.PathEditor.IsVisible.Value, Is.True);

        // The element stays in the property tab, as in one that is pinned.
        SceneInputPicker.Start(host.Editor, host.Editor.Scene, null);
        await host.RenderAsync();
        Assert.That(host.Player.PathEditor.IsVisible.Value, Is.False);
        await host.PressAsync(PreviewEditingHost.Middle);
        Assert.That(Menu(host).Element, Is.SameAs(host.Elements[0]));
    }

    [AvaloniaTest]
    public async Task The_playback_closes_the_menu_and_the_numbers_come_back_after_it()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(s_onBand);
        await ChooseAsync(host, GraphicsStrings.Fill);

        host.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return host.View.InputMenu is null && OverlayOf(host) is { Badges.Count: 0, Target: null };
        }, message: "The playback left the menu or the marks.");
        await host.Player.Pause();
        await host.RenderAsync();
        Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
    }

    [AvaloniaTest]
    public async Task Connecting_properties_to_an_input_selects_what_is_clicked()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        SceneInput input = SceneInputOperations.Create(host.Editor.Scene, [ObjectOf<RectShape>(host, Band).Opacity], default);
        host.History.Commit("test setup");
        SceneInputPicker.Start(host.Editor, host.Editor.Scene, input);
        await host.RenderAsync();

        await host.PressAsync(s_onBand);
        Assert.That(host.View.InputMenu, Is.Null);
        Assert.That(host.Selection.SelectedObject.Value, Is.SameAs(host.Elements[Band]));
        Assert.That(SelectionOf(host).Picker, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task An_input_made_from_an_effect_counts_too()
    {
        using PreviewEditingHost host = await OpenAsync(adds: false);
        var blur = new Blur();
        ((FilterEffectGroup)ObjectOf<RectShape>(host, Band).FilterEffect.Value!).Children.Add(blur);
        SceneInput input = SceneInputOperations.Create(host.Editor.Scene, [blur.Sigma], default);
        SceneInputOperations.Link(input, [blur.Sigma]);
        host.History.Commit("test setup");
        await AddAsync(host);

        Assert.That(Badges(host), Is.EqualTo(new[] { "1" }));
    }
}

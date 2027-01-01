using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Point = Avalonia.Point;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The way of the selected object over the preview, by the keyframes of its position.
[TestFixture, NonParallelizable]
public sealed class PreviewMotionPathTests
{
    private static readonly (double Time, float Value)[] s_x = [(0, -400), (1, -100), (2, 150), (4, 420)];
    private static readonly (double Time, float Value)[] s_y = [(0, 150), (1, -60), (2, 40), (4, -180)];

    private static KeyFrameAnimation<float> Animate(IProperty<float> property, params (double Time, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double time, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(time) },
                Value = { Value = value },
                Easing = { Value = new LinearEasing() },
            }, out _);
        }

        property.SetKeyFrameAnimation(animation);
        return animation;
    }

    private static T Moving<T>(T drawable, (double, float)[]? x, (double, float)[]? y, params Transform[] others) where T : Drawable
    {
        var translate = new TranslateTransform();
        if (x is not null) Animate(translate.X, x);
        if (y is not null) Animate(translate.Y, y);
        drawable.Transform.Value = new TransformGroup { Children = { translate } };
        ((TransformGroup)drawable.Transform.Value).Children.AddRange(others);
        return drawable;
    }

    private static RectShape Box(float width = 90, float height = 60)
        => new() { Width = { Value = width }, Height = { Value = height }, Fill = { Value = new SolidColorBrush(Colors.SteelBlue) } };

    private static async Task<PreviewEditingHost> OpenAsync(Func<EngineObject> create, double at = 0.5)
    {
        PreviewEditingHost host = await PreviewEditingHost.OpenAsync(create);
        host.Selection.Select(host.Elements[0]);
        await SeekAsync(host, at);
        return host;
    }

    private static async Task SeekAsync(PreviewEditingHost host, double seconds)
    {
        host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(seconds));
        await host.RenderAsync();
    }

    private static TranslateTransform TranslateOf(PreviewEditingHost host)
        => ((TransformGroup)host.Elements[0].Objects.OfType<Drawable>().Last().Transform.Value!).Children.OfType<TranslateTransform>().First();

    private static float[] Values(IProperty<float> property)
        => [.. property.GetKeyFrameAnimation()?.KeyFrames.Select(key => ((KeyFrame<float>)key).Value.Value) ?? []];

    private static double[] Times(IProperty<float> property)
        => [.. property.GetKeyFrameAnimation()?.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()) ?? []];

    private static MotionPathOverlay.Content Shown(PreviewEditingHost host)
        => host.View.motionPathOverlay.Shown ?? throw new AssertionException("No path is shown.");

    // Where a keyframe is, in pixels of the frame.
    private static Point At(PreviewEditingHost host, int key) => InFrame(host, Shown(host).Keys[key].Position);

    private static Point InFrame(PreviewEditingHost host, Point shown)
        => shown / (host.View.image.Bounds.Width / PreviewEditingHost.FrameWidth);

    private static async Task DragAsync(
        PreviewEditingHost host, Point from, Vector by, RawInputModifiers modifiers = RawInputModifiers.None, params Vector[] over)
    {
        host.Window.MouseMove(host.ToWindow(from));
        host.Window.MouseDown(host.ToWindow(from), MouseButton.Left, modifiers);
        foreach (Vector step in (Vector[])[by / 2, .. over, by])
        {
            host.Window.MouseMove(host.ToWindow(from + step), modifiers | RawInputModifiers.LeftMouseButton);
            await host.RenderAsync();
        }

        host.Window.MouseUp(host.ToWindow(from + by), MouseButton.Left, modifiers);
        await host.RenderAsync();
    }

    private static void RightClick(PreviewEditingHost host, Point at)
    {
        host.Window.MouseMove(host.ToWindow(at));
        host.Window.MouseDown(host.ToWindow(at), MouseButton.Right);
        host.Window.MouseUp(host.ToWindow(at), MouseButton.Right);
        HeadlessTestHelpers.Render(3);
    }

    private static FAMenuFlyout OpenMenu(PreviewEditingHost host, Point at)
    {
        RightClick(host, at);
        return host.View.KeyFrameMenu ?? throw new AssertionException("The menu of a keyframe did not open.");
    }

    private static async Task ChooseAsync(PreviewEditingHost host, FAMenuFlyout menu, string text)
    {
        FAMenuFlyoutItem item = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);
        Assert.That(item.IsEnabled, Is.True, text);
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        menu.Hide();
        await host.RenderAsync();
    }

    private static DrawableGroup Group(Drawable child, params Transform[] transforms)
    {
        var group = new DrawableGroup { Children = { child } };
        group.Transform.Value = new TransformGroup();
        ((TransformGroup)group.Transform.Value).Children.AddRange(transforms);
        return group;
    }

    private static TranslateTransform MovingTranslate()
    {
        var translate = new TranslateTransform();
        Animate(translate.X, (0, 100), (3, -60));
        Animate(translate.Y, (1, -50), (4, 40));
        return translate;
    }

    private static RotationTransform MovingRotation()
    {
        var rotation = new RotationTransform();
        Animate(rotation.Rotation, (0, 0), (4, 70));
        return rotation;
    }

    private static readonly Dictionary<string, Func<Drawable>> s_moving = new()
    {
        ["alone"] = () => Moving(Box(), s_x, s_y),
        ["turned and scaled"] = () => Moving(Box(), s_x, s_y, MovingRotation(), new ScaleTransform(140, 60)),
        ["beside the middle"] = () =>
        {
            RectShape shape = Moving(Box(), s_x, s_y, MovingRotation());
            shape.AlignmentX.Value = AlignmentX.Left;
            shape.AlignmentY.Value = AlignmentY.Bottom;
            shape.TransformOrigin.Value = new Beutl.Graphics.RelativePoint(0.2f, 0.9f, Beutl.Graphics.RelativeUnit.Relative);
            return shape;
        },
        // As old projects have it: the turn comes after the move.
        ["turned around the middle"] = () =>
        {
            RectShape shape = Moving(Box(), s_x, s_y);
            ((TransformGroup)shape.Transform.Value!).Children.Insert(0, MovingRotation());
            return shape;
        },
        ["letters"] = () => Moving(PreviewEditingHost.Text(size: 70), s_x, s_y),
    };

    private static readonly string[] s_movingNames = [.. s_moving.Keys];

    // The object is at a keyframe when the playhead is there.
    [AvaloniaTest]
    [TestCaseSource(nameof(s_movingNames))]
    public async Task The_path_is_where_the_object_goes(string name)
    {
        using PreviewEditingHost host = await OpenAsync(s_moving[name]);
        MotionPathOverlay.Content content = Shown(host);
        Assert.That(content.Keys, Has.Count.EqualTo(4));
        Assert.That(content.Frames, Has.Count.EqualTo(121));
        await host.CaptureAsync($"motion-path-{name}");
        foreach ((double time, int key) in new[] { (0, 0), (1, 1), (2, 2) })
            await CheckAsync(time, content.Keys[key].Position);
        await CheckAsync(3, content.Frames[90]);
        // The last frame of the element, where the one at its end is shown.
        await CheckAsync(119 / 30.0, content.Frames[119]);
        Assert.That(Shown(host).Keys.Select(key => key.IsCurrent), Is.EqualTo(new[] { false, false, false, true }));

        async Task CheckAsync(double time, Point expected)
        {
            await SeekAsync(host, time);
            Point pivot = host.View.transformHandlesOverlay.PivotImage;
            Assert.That(Point.Distance(pivot, expected), Is.LessThan(0.1), $"At {time} s it is at {pivot}, and not at {expected}.");
            // It does not depend on where the playhead is.
            Assert.That(Shown(host).Frames.Zip(content.Frames, (a, b) => Point.Distance(a, b)).Max(), Is.LessThan(0.1), $"The path at {time} s.");
        }
    }

    // A group turns around the middle of what is in it, which moves with it.
    [AvaloniaTest]
    [TestCase("alone")]
    [TestCase("with others")]
    [TestCase("beside another in a decorator")]
    public async Task The_path_of_an_object_in_a_group_has_the_movement_of_the_group(string place)
    {
        RectShape child = Moving(Box(), s_x, s_y);
        Drawable inner;
        if (place == "beside another in a decorator")
        {
            // It turns each of them around its own middle.
            inner = new DrawableDecorator { Children = { child, PreviewEditingHost.Rect(300, 40, -200, 120) } };
            inner.Transform.Value = new TransformGroup { Children = { MovingRotation() } };
        }
        else
        {
            DrawableGroup group = Group(child, MovingRotation());
            if (place == "with others")
            {
                group.Children.Add(Moving(Box(60, 200), [(0, 300), (3, -500)], null, new RotationTransform(30)));
                group.Children.Add(PreviewEditingHost.Rect(40, 40, -200, 120));
            }

            inner = group;
        }

        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => Group(inner, MovingTranslate(), new ScaleTransform(80, 80)));
        await SeekAsync(host, 0.5);
        SceneRenderer renderer = host.Editor.Renderer.Value;
        DrawnTransform[] drawn = Read(() => renderer.GetDrawnTransforms(child))!;
        MotionPath path = MotionPath.Create(child, host.Elements[0].Range, new Rational(30, 1), drawn, MediaTime.FromSeconds(0.5))!;
        Assert.Multiple(() =>
        {
            Assert.That(drawn, Has.Length.EqualTo(3));
            Assert.That(drawn.Select(item => item.Owner), Has.None.Null);
            Assert.That(path.Keys, Has.Count.EqualTo(4));
        });

        foreach (int frame in new[] { 0, 30, 75, 119 })
        {
            await SeekAsync(host, frame / 30.0);
            Beutl.Graphics.Point middle = Read(() =>
            {
                (Beutl.Graphics.Rect bounds, Beutl.Graphics.Matrix matrix) = renderer.GetLocalBoundary(child)!.Value;
                return matrix.Transform(bounds.Center);
            });
            Assert.That(Point.Distance(path.Frames[frame].ToAvaPoint(), middle.ToAvaPoint()), Is.LessThan(0.2), $"{frame}: {path.Frames[frame]} and {middle}");
        }

        T Read<T>(Func<T> read) => RenderThread.Dispatcher.Invoke(read);
    }

    [AvaloniaTest]
    public async Task The_path_goes_on_as_long_as_another_move_of_the_object_and_not_for_a_turn()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(0, -300), (1, 0)], null, MovingTranslate()));
        Assert.That(Shown(host).Frames, Has.Count.EqualTo(121));
        ICoreList<Transform> transforms = ((TransformGroup)host.Elements[0].Objects.OfType<Drawable>().Single().Transform.Value!).Children;
        transforms[1] = MovingRotation();
        await host.RenderAsync();
        Assert.That(Shown(host).Frames, Has.Count.EqualTo(31));
    }

    [AvaloniaTest]
    public async Task The_path_goes_on_as_long_as_another_in_a_group_moves_what_it_turns_around()
    {
        RectShape child = Moving(Box(), [(0, -300), (1, 0)], null);
        RectShape other = Moving(Box(), [(0, 300), (3, -500)], null);
        DrawableGroup group = Group(child, new RotationTransform(30));
        group.Children.Add(other);
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => group);
        await SeekAsync(host, 0.5);
        SceneRenderer renderer = host.Editor.Renderer.Value;
        DrawnTransform[] drawn = RenderThread.Dispatcher.Invoke(() => renderer.GetDrawnTransforms(child))!;
        MotionPath path = MotionPath.Create(child, host.Elements[0].Range, new Rational(30, 1), drawn, MediaTime.FromSeconds(0.5))!;
        Assert.That(path.Frames, Has.Count.EqualTo(121));
        Assert.That(Point.Distance(path.Frames[30].ToAvaPoint(), path.Frames[90].ToAvaPoint()), Is.GreaterThan(20));
    }

    [AvaloniaTest]
    public async Task The_path_goes_on_as_long_as_the_group_moves()
    {
        RectShape child = Moving(Box(), [(0, -300), (1, 0)], null);
        DrawableGroup group = Group(child, MovingTranslate());
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => group);
        await SeekAsync(host, 0.5);
        Assert.That(Create().Frames, Has.Count.EqualTo(121));
        group.Transform.Value!.IsEnabled.Value = false;
        await host.RenderAsync();
        Assert.That(Create().Frames, Has.Count.EqualTo(31), "The group stays where it is.");

        MotionPath Create()
        {
            SceneRenderer renderer = host.Editor.Renderer.Value;
            DrawnTransform[] drawn = RenderThread.Dispatcher.Invoke(() => renderer.GetDrawnTransforms(child))!;
            return MotionPath.Create(child, host.Elements[0].Range, new Rational(30, 1), drawn, MediaTime.FromSeconds(0.5))!;
        }
    }

    // The middle that the group turns around moves with what is dragged.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_drag_in_a_group_that_turns_and_scales_goes_with_the_pointer(bool withOthers)
    {
        RectShape child = Moving(Box(), s_x, s_y);
        DrawableGroup inner = Group(child, new RotationTransform(90));
        if (withOthers) inner.Children.Add(PreviewEditingHost.Rect(300, 40, -200, 120));
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => Group(inner, new ScaleTransform(50, 80), new RotationTransform(20)));
        await SeekAsync(host, 0.5);
        SceneRenderer renderer = host.Editor.Renderer.Value;
        DrawnTransform[] drawn = RenderThread.Dispatcher.Invoke(() => renderer.GetDrawnTransforms(child))!;
        MotionPath path = Create();
        Point start = path.Keys[1].Position.ToAvaPoint();
        new MotionPathEdit(path, path.Keys[1], host.Editor.Scene, NullLogger.Instance).Move(new Beutl.Graphics.Vector(70, -30), 12, onlyPressed: false);
        Assert.That(Point.Distance(Create().Keys[1].Position.ToAvaPoint(), start + new Vector(70, -30)), Is.LessThan(0.1));

        MotionPath Create()
            => MotionPath.Create(child, host.Elements[0].Range, new Rational(30, 1), drawn, MediaTime.FromSeconds(0.5))!;
    }

    // Both are at frame 30, a hundredth of a second before and after it.
    [AvaloniaTest]
    public async Task Keyframes_of_X_and_Y_within_one_frame_keep_their_own_values()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (0.99, 0), (4, 400)], [(0, 150), (1.01, -200), (1.2, 100), (4, -100)]));
        Assert.That(Shown(host).Keys.Select(key => key.Axis), Is.EqualTo(new[] { null, null, "Y", null }));
        await DragAsync(host, At(host, 1), new Vector(80, 0));
        Assert.Multiple(() =>
        {
            Assert.That(Values(TranslateOf(host).X)[1], Is.EqualTo(80).Within(1));
            Assert.That(Values(TranslateOf(host).Y)[1], Is.EqualTo(-200).Within(1));
        });
    }

    [AvaloniaTest]
    public async Task A_drag_moves_the_keyframe_and_is_one_step_of_the_history()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), s_x, s_y));
        host.History.Commit("test setup");
        TranslateTransform translate = TranslateOf(host);
        Point start = At(host, 1);
        await DragAsync(host, start, new Vector(60, -80));
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, -40, 150, 420 }).Within(1));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 150f, -140, 40, -180 }).Within(1));
            Assert.That(Point.Distance(At(host, 1), start + new Vector(60, -80)), Is.LessThan(1.5));
            Assert.That(host.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)), "The playhead stays.");
            Assert.That(host.History.HasPendingOperations, Is.False);
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(s_x.Select(key => key.Value)));
            Assert.That(Values(translate.Y), Is.EqualTo(s_y.Select(key => key.Value)));
            Assert.That(Point.Distance(At(host, 1), start), Is.LessThan(0.1));
        });
    }

    [AvaloniaTest]
    public async Task Escape_takes_a_drag_back_with_the_keyframes_that_it_added()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), s_x, null));
        host.History.Commit("test setup");
        int steps = host.History.UndoCount;
        Point start = At(host, 1);
        host.Window.MouseMove(host.ToWindow(start));
        host.Window.MouseDown(host.ToWindow(start), MouseButton.Left);
        host.Window.MouseMove(host.ToWindow(start + new Vector(40, -90)), RawInputModifiers.LeftMouseButton);
        await host.RenderAsync();
        Assert.That(TranslateOf(host).Y.GetKeyFrameAnimation()?.KeyFrames, Has.Count.EqualTo(4));
        await host.PressKeyAsync(Key.Escape);
        host.Window.MouseUp(host.ToWindow(start + new Vector(40, -90)), MouseButton.Left);
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(TranslateOf(host).Y.GetKeyFrameAnimation(), Is.Null);
            Assert.That(Values(TranslateOf(host).X), Is.EqualTo(s_x.Select(key => key.Value)));
            Assert.That(Point.Distance(At(host, 1), start), Is.LessThan(0.1));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps));
            Assert.That(host.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }

    [AvaloniaTest]
    public async Task A_drag_goes_with_the_pointer_in_an_object_that_is_turned_by_its_transform()
    {
        using PreviewEditingHost host = await OpenAsync(s_moving["turned around the middle"]);
        Point start = At(host, 2);
        await DragAsync(host, start, new Vector(-90, 50));
        Assert.That(Point.Distance(At(host, 2), start + new Vector(-90, 50)), Is.LessThan(1.5));
    }

    // X has keyframes at 0, 2 and 4 s, and Y at 0, 1 and 4 s.
    [AvaloniaTest]
    public async Task A_keyframe_of_one_axis_stays_on_it_until_the_pointer_leaves_it()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (2, 100), (4, 400)], [(0, 150), (1, -200), (4, -100)]), at: 0.5);
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");
        Assert.That(Shown(host).Keys.Select(key => key.Axis), Is.EqualTo(new[] { null, "Y", "X", null }));
        await host.CaptureAsync("motion-path-axes");

        // Along its line, and a little beside it.
        Point start = At(host, 1);
        await DragAsync(host, start, new Vector(6, 70));
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 2, 4 }));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 150f, -130, -100 }).Within(1));
            Assert.That(At(host, 1).X, Is.EqualTo(start.X).Within(0.1));
        });

        // Away from it, back, and away again.
        start = At(host, 1);
        await DragAsync(host, start, new Vector(80, 0), over: [new Vector(100, 10), new Vector(2, 30)]);
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 1, 2, 4 }));
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, -70, 100, 400 }).Within(1));
            Assert.That(Shown(host).Keys.Select(key => key.Axis), Is.EqualTo(new[] { null, null, "X", null }));
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 2, 4 }));

        // Back on the line when it is released.
        await DragAsync(host, At(host, 1), new Vector(1, 20), over: new Vector(90, 20));
        Assert.That((Times(translate.X).Length, Values(translate.X)[1]), Is.EqualTo((3, 100f)));
    }

    // The keyframe of Y is between two frames, and the one that X gets is on a frame, where X is another.
    [AvaloniaTest]
    public async Task A_keyframe_that_a_drag_added_goes_when_the_pointer_is_back_on_the_line()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(0, 0), (2, 200)], [(0, 100), (1.01, -100), (2, 100)]));
        TranslateTransform translate = TranslateOf(host);
        Assert.That(Shown(host).Keys[1].Axis, Is.EqualTo("Y"));
        await DragAsync(host, At(host, 1), new Vector(1, 20), over: new Vector(90, 20));
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 2 }));
            Assert.That(Values(translate.X), Is.EqualTo(new[] { 0f, 200 }));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value, Is.InstanceOf<LinearEasing>());
            Assert.That(Values(translate.Y)[1], Is.EqualTo(-80).Within(1));
        });
    }

    // #6485: a drag adds a keyframe of X on frame 44 of 120, where its spline passes its end, and writes it at each step.
    [AvaloniaTest]
    public async Task A_drag_next_to_where_the_spline_passes_its_end_moves_no_further_than_the_drag()
    {
        var overshoot = new SplineEasing(0.34f, 1.56f, 0.64f, 1f);
        using PreviewEditingHost host = await OpenAsync(
            () => Overshooting(Moving(Box(), [(0, -300), (4, 300)], [(0, 200), (44 / 30.0, -100), (4, -150)]), overshoot));
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");
        float[] before = Sample(translate.X);
        Assert.That(Shown(host).Keys[1].Axis, Is.EqualTo("Y"));

        await DragAsync(host, At(host, 1), new Vector(80, 0), over: [new Vector(130, 10), new Vector(-90, 0)]);
        float added = Values(translate.X)[1];
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0, 44 / 30.0, 4 }).Within(1e-6));
            Assert.That(added, Is.EqualTo(378).Within(1));
            Assert.That(Sample(translate.X).Min(), Is.GreaterThanOrEqualTo(before.Min() - 80));
            Assert.That(Sample(translate.X).Max(), Is.LessThanOrEqualTo(before.Max() + 80));
        });
        float[] after = Sample(translate.X);

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -300f, 300 }));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value, Is.SameAs(overshoot));
            Assert.That(Sample(translate.X), Is.EqualTo(before));
        });

        host.History.Redo();
        await host.RenderAsync();
        Assert.That(Sample(translate.X), Is.EqualTo(after));
        host.History.Undo();
        await host.RenderAsync();

        // Back on the line, nothing that the drag added to X is left.
        await DragAsync(host, At(host, 1), new Vector(1, 20), over: new Vector(90, 20));
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -300f, 300 }));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value, Is.SameAs(overshoot));
        });
    }

    // Both points rest where X is 0, so that a drag gives each a keyframe of X in the one gap between its two. The part
    // between them is split off last, where the spline passes its end twice as high, and gets huge control points.
    [AvaloniaTest]
    public async Task Two_keyframes_that_a_drag_adds_in_one_gap_stay_between_the_values_of_their_parts()
    {
        var overshoot = new SplineEasing(0.34f, 1.56f, 0.64f, 1f);
        var scale = new ScaleTransform();
        // The same drag takes the second point twice as far in the position as the first.
        Animate(scale.ScaleX, (0, 100), (57 / 30.0, 100), (83 / 30.0, 50), (4, 100));
        using PreviewEditingHost host = await OpenAsync(() =>
        {
            RectShape shape = Overshooting(
                Moving(Box(), [(0, 0), (4, 0)], [(0, 200), (57 / 30.0, 0), (83 / 30.0, 0), (4, -200)]), overshoot);
            ((TransformGroup)shape.Transform.Value!).Children.Insert(0, scale);
            return shape;
        });
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");

        await DragAsync(host, At(host, 1), new Vector(50, 0), over: [new Vector(90, 0)]);

        var animation = (KeyFrameAnimation<float>)translate.X.GetKeyFrameAnimation()!;
        Assert.That(Values(translate.X), Is.EqualTo(new[] { 0f, 50, 100, 0 }).Within(1));
        Assert.Multiple(() =>
        {
            for (int i = 1; i < animation.KeyFrames.Count; i++)
            {
                (var start, var end) = ((KeyFrame<float>)animation.KeyFrames[i - 1], (KeyFrame<float>)animation.KeyFrames[i]);
                double begin = start.KeyTime.Value.ToSeconds(), length = end.KeyTime.Value.ToSeconds() - begin;
                float[] part = [.. Enumerable.Range(0, 101).Select(j => animation.Interpolate(MediaTime.FromSeconds(begin + (length * j / 100))))];
                Assert.That(part.Min(), Is.GreaterThanOrEqualTo(Math.Min(start.Value.Value, end.Value.Value) - 0.5f), $"part {i}");
                Assert.That(part.Max(), Is.LessThanOrEqualTo(Math.Max(start.Value.Value, end.Value.Value) + 0.5f), $"part {i}");
            }
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { 0f, 0 }));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value, Is.SameAs(overshoot));
        });

        // Ending on the line, both are taken out again.
        await DragAsync(host, At(host, 1), new Vector(1, 20), over: [new Vector(90, 0)]);
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { 0f, 0 }));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames[1].Easing.Value, Is.SameAs(overshoot));
        });
    }

    private static MotionPath PathOf(PreviewEditingHost host, Drawable drawable)
    {
        var drawn = RenderThread.Dispatcher.Invoke(() => host.Editor.Renderer.Value.GetDrawnTransforms(drawable));
        return MotionPath.Create(drawable, host.Elements[0].Range, new Rational(30), drawn!, MediaTime.FromSeconds(1))!;
    }

    [AvaloniaTest]
    [TestCase(false, null)]
    [TestCase(false, 0)]
    [TestCase(false, 4)]
    [TestCase(true, null)]
    [TestCase(true, 0)]
    [TestCase(true, 4)]
    public async Task Adding_an_axis_limits_overshoot_and_depends_only_on_the_last_step(bool swap, int? existingTime)
    {
        var box = Moving(Box(), null, null);
        using var host = await OpenAsync(() => box);
        var translate = TranslateOf(host);
        var source = swap ? translate.Y : translate.X;
        var added = swap ? translate.X : translate.Y;
        var animation = Animate(source, (0, -300), (2, 300), (4, 300));
        if (existingTime is { } time) Animate(added, (time, 0));
        animation.KeyFrames[1].Easing.Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1);
        AnimationOperations.InsertKeyFrame(animation, null, MediaTime.FromSeconds(22 / 30d), NullLogger.Instance);
        host.History.Commit("setup");
        await host.RenderAsync();
        MotionPath path = PathOf(host, box);
        var original = (SplineEasing)animation.KeyFrames[2].Easing.Value;
        using var scope = Assert.EnterMultipleScope();
        var direct = Move();
        foreach (var steps in new (float, float)[][] { [(30, 0)], [(30, 0), (35, 40), (50, 0)] })
        {
            var stepped = Move(steps);
            Assert.That(stepped.Length, Is.EqualTo(direct.Length));
            foreach (var (a, b) in stepped.Zip(direct))
            {
                Assert.That(a.Time, Is.EqualTo(b.Time));
                Assert.That(a.Value, Is.EqualTo(b.Value));
                Assert.That(a.Easing.ValuesEqual(b.Easing), Is.True);
            }
        }

        (MediaTime Time, object? Value, Easing Easing)[] Move(params (float X, float Y)[] steps)
        {
            var edit = new MotionPathEdit(path, path.AllKeys[1], null, NullLogger.Instance);
            foreach (var (x, y) in steps) edit.Move(swap ? new(y, x) : new(x, y), 12, false);
            edit.Move(swap ? new(40, 60) : new(60, 40), 12, false);
            var copied = (SplineEasing)added.GetKeyFrameAnimation()!.KeyFrames[2].Easing.Value;
            Assert.That((copied.X1, copied.Y1, copied.X2, copied.Y2), Is.EqualTo((original.X1, 1f, original.X2, 1f)));
            float[] values = Sample(added);
            TestContext.Out.WriteLine($"{steps.Length} steps before the last: {values.Min()}..{values.Max()}");
            Assert.That(Values(added), Is.EqualTo(new float[] { 0, 40, 0, 0 }));
            Assert.That(values.Min(), Is.GreaterThanOrEqualTo(0));
            Assert.That(values.Max(), Is.LessThanOrEqualTo(40));
            var result = animation.KeyFrames.Concat(added.GetKeyFrameAnimation()!.KeyFrames)
                .Select(k => (k.KeyTime.Value, k.Value, k.Easing.Value)).ToArray();
            edit.Move(default, 12, false);
            Assert.That(Values(added).Length, Is.EqualTo(existingTime.HasValue ? 1 : 0));
            return result;
        }
    }

    [AvaloniaTest]
    public async Task Coincident_points_move_together_when_the_first_insertion_also_keys_the_second()
    {
        var box = Moving(Box(), [(0, 0), (11 / 30d, 100)], [(4 / 30d, 0), (8 / 30d, 0)]);
        using var host = await OpenAsync(() => box);
        var x = TranslateOf(host).X.GetKeyFrameAnimation()!;
        var bounce = new BounceEaseOut();
        x.KeyFrames[1].Easing.Value = bounce;
        host.History.Commit("setup");
        await host.RenderAsync();
        MotionPath path = PathOf(host, box);
        var edit = new MotionPathEdit(path, path.AllKeys[1], host.Editor.Scene, NullLogger.Instance);

        edit.Move(new(60, 0), 12, onlyPressed: false);
        Assert.That(x.Interpolate(path.AllKeys[1].Time), Is.EqualTo(160).Within(0.01));
        Assert.That(x.Interpolate(path.AllKeys[2].Time), Is.EqualTo(160).Within(0.01));
        edit.Move(new(40, 0), 12, onlyPressed: true);
        Assert.That(x.Interpolate(path.AllKeys[1].Time), Is.EqualTo(140).Within(0.01));
        Assert.That(x.Interpolate(path.AllKeys[2].Time), Is.EqualTo(100).Within(0.01));
        edit.Move(default, 12, onlyPressed: false);
        Assert.That(x.KeyFrames.Count, Is.EqualTo(2));
        Assert.That(x.KeyFrames[1].Easing.Value, Is.SameAs(bounce));
    }

    [AvaloniaTest]
    public async Task Separate_clocks_limit_overshoot_on_X_without_changing_Y()
    {
        var box = Moving(Box(), [(1, 0), (2, 1)], [(1, 0), (2, 1)]);
        using var host = await OpenAsync(() => box);
        host.Elements[0].Start.Value = MediaTime.FromSeconds(1);
        var translate = TranslateOf(host);
        var x = translate.X.GetKeyFrameAnimation()!;
        var y = translate.Y.GetKeyFrameAnimation()!;
        x.UseGlobalClock.Value = false;
        y.UseGlobalClock.Value = true;
        x.KeyFrames[1].Easing.Value = new SplineEasing(0.3f, 85, 0.6f, 1);
        y.KeyFrames[1].Easing.Value = new SplineEasing(0.3f, 85, 0.6f, 1);
        Easing[] original = [.. y.KeyFrames.Select(k => k.Easing.Value)];
        host.History.Commit("setup");
        await SeekAsync(host, 2);
        MotionPath path = PathOf(host, box);
        var point = path.AllKeys.Single(k => k.X != null && k.Y != null);
        float[] before = Sample(translate.X);
        new MotionPathEdit(path, point, null, NullLogger.Instance).Move(new(60, 0), 12, false);
        float[] after = Sample(translate.X);
        Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - 60));
        Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + 60));
        Assert.That(Values(translate.X), Is.EqualTo(new float[] { 60, 1 }));
        Assert.That(Values(translate.Y), Is.EqualTo(new float[] { 0, 1 }));
        foreach (var (key, easing) in y.KeyFrames.Zip(original))
            Assert.That(key.Easing.Value, Is.SameAs(easing));
    }

    [AvaloniaTest]
    public async Task A_drag_where_both_splines_pass_their_ends_limits_overshoot_on_each_axis()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -300), (2, 300), (4, 300)], [(0, 150), (2, -150), (4, -150)]));
        TranslateTransform translate = TranslateOf(host);
        KeyFrameAnimation<float>[] axes =
            [.. new[] { translate.X, translate.Y }.Select(property => (KeyFrameAnimation<float>)property.GetKeyFrameAnimation()!)];
        foreach (KeyFrameAnimation<float> axis in axes)
        {
            axis.KeyFrames[1].Easing.Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1f);
            AnimationOperations.InsertKeyFrame(axis, null, MediaTime.FromSeconds(22 / 30.0), NullLogger.Instance);
        }

        host.History.Commit("test setup");
        await host.RenderAsync();
        float[] beforeX = Sample(translate.X), beforeY = Sample(translate.Y);
        Easing[] easings = Easings();
        int undoCount = host.History.UndoCount;

        await DragAsync(host, At(host, 1), new Vector(60, 40), over: [new Vector(120, -80), new Vector(-90, 10)]);
        float[] afterX = Sample(translate.X), afterY = Sample(translate.Y);
        Assert.Multiple(() =>
        {
            Assert.That(afterX.Min(), Is.GreaterThanOrEqualTo(beforeX.Min() - 60));
            Assert.That(afterX.Max(), Is.LessThanOrEqualTo(beforeX.Max() + 60));
            Assert.That(afterY.Min(), Is.GreaterThanOrEqualTo(beforeY.Min() - 40));
            Assert.That(afterY.Max(), Is.LessThanOrEqualTo(beforeY.Max() + 40));
            Assert.That(axes[0].KeyFrames[2].Easing.Value.ValuesEqual(axes[1].KeyFrames[2].Easing.Value), Is.False);
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Easings(), Is.EqualTo(easings));
            Assert.That(Sample(translate.X), Is.EqualTo(beforeX));
            Assert.That(Sample(translate.Y), Is.EqualTo(beforeY));
        });

        // Other steps to the same place give the same, and a drag that comes back where it began leaves nothing.
        await DragAsync(host, At(host, 1), new Vector(60, 40));
        Assert.Multiple(() =>
        {
            Assert.That(Sample(translate.X), Is.EqualTo(afterX));
            Assert.That(Sample(translate.Y), Is.EqualTo(afterY));
        });
        host.History.Undo();
        await host.RenderAsync();

        await DragAsync(host, At(host, 1), default, over: new Vector(60, 40));
        Assert.Multiple(() =>
        {
            Assert.That(Easings(), Is.EqualTo(easings));
            Assert.That(Sample(translate.X), Is.EqualTo(beforeX));
            Assert.That(Sample(translate.Y), Is.EqualTo(beforeY));
            Assert.That(host.History.UndoCount, Is.EqualTo(undoCount));
        });

        Easing[] Easings() => [.. axes.SelectMany(axis => axis.KeyFrames).Select(key => key.Easing.Value)];
    }

    // Gives the last keyframe of X the spline.
    private static T Overshooting<T>(T drawable, SplineEasing easing) where T : Drawable
    {
        var translate = (TranslateTransform)((TransformGroup)drawable.Transform.Value!).Children[0];
        translate.X.GetKeyFrameAnimation()!.KeyFrames[^1].Easing.Value = easing;
        return drawable;
    }

    // The value of X or Y at thirty times in every frame of its four seconds.
    private static float[] Sample(IProperty<float> property)
    {
        var animation = (KeyFrameAnimation<float>)property.GetKeyFrameAnimation()!;
        return [.. Enumerable.Range(0, 3601).Select(i => animation.Interpolate(MediaTime.FromSeconds(i / 900.0)))];
    }

    [AvaloniaTest]
    public async Task A_drag_off_the_line_of_an_object_that_moves_in_one_direction_leaves_the_other_points_where_they_are()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), s_x, null));
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");
        Point[] before = [.. Enumerable.Range(0, 4).Select(key => At(host, key))];
        await DragAsync(host, before[1], new Vector(0, -120));
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.Y), Is.EqualTo(new[] { 0.0, 1, 2, 4 }));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 0f, -120, 0, 0 }).Within(1));
            foreach (int key in new[] { 0, 2, 3 }) Assert.That(Point.Distance(At(host, key), before[key]), Is.LessThan(0.1));
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.That(translate.Y.GetKeyFrameAnimation(), Is.Null);
    }

    [AvaloniaTest]
    public async Task Where_the_object_rests_both_of_its_keyframes_move_and_with_Alt_one()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (1, 0), (2, 0), (4, 400)], [(0, 100), (1, -40), (2, -40), (4, -200)]));
        TranslateTransform translate = TranslateOf(host);
        await DragAsync(host, At(host, 1), new Vector(50, 60));
        Assert.Multiple(() =>
        {
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, 50, 50, 400 }).Within(1));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 100f, 20, 20, -200 }).Within(1));
        });

        await DragAsync(host, At(host, 1), new Vector(0, -90), RawInputModifiers.Alt);
        Assert.That(Values(translate.Y).Count(value => Math.Abs(value - 20) < 1), Is.EqualTo(1));
    }

    // X has keyframes at 0, 1, 3 and 4 s and Y at 0, 1, 2 and 4 s, and the object rests from 1 to 2 s. A drag of the point at
    // 1 s takes the one at 2 s along and gives it a keyframe of X. Alt pressed on the way leaves the pressed point alone to
    // move: the other one goes back, without that keyframe.
    [AvaloniaTest]
    public async Task Alt_pressed_in_a_drag_takes_back_what_it_did_to_the_other_point_resting_there()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (1, 0), (3, 0), (4, 400)], [(0, 100), (1, -40), (2, -40), (4, -200)]));
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");
        int steps = host.History.UndoCount;
        Point start = At(host, 1);
        host.Window.MouseMove(host.ToWindow(start));
        host.Window.MouseDown(host.ToWindow(start), MouseButton.Left);
        host.Window.MouseMove(host.ToWindow(start + new Vector(50, 60)), RawInputModifiers.LeftMouseButton);
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 1, 2, 3, 4 }));
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, 50, 50, 0, 400 }).Within(1));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 100f, 20, 20, -200 }).Within(1));
        });

        Point to = start + new Vector(70, 60);
        host.Window.MouseMove(host.ToWindow(to), RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        await host.RenderAsync();
        host.Window.MouseUp(host.ToWindow(to), MouseButton.Left, RawInputModifiers.Alt);
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 1, 3, 4 }));
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, 70, 0, 400 }).Within(1));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 100f, 20, -40, -200 }).Within(1));
            Assert.That(translate.X.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.Easing.Value),
                Is.All.InstanceOf<LinearEasing>());
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1));
        });

        host.History.Undo();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 1, 3, 4 }));
            Assert.That(Values(translate.X), Is.EqualTo(new[] { -400f, 0, 0, 400 }));
            Assert.That(Values(translate.Y), Is.EqualTo(new[] { 100f, -40, -40, -200 }));
        });
    }

    [AvaloniaTest]
    public async Task A_keyframe_that_rests_where_the_object_is_scaled_to_nothing_moves_with_the_other_one()
    {
        var scale = new ScaleTransform();
        Animate(scale.ScaleX, (0, 100), (1, 100), (2, 0), (4, 100));
        using PreviewEditingHost host = await OpenAsync(() =>
        {
            RectShape shape = Moving(Box(), [(0, -400), (1, 0), (2, 0), (4, 400)], [(0, 100), (1, 0), (2, 0), (4, -200)]);
            ((TransformGroup)shape.Transform.Value!).Children.Insert(0, scale);
            return shape;
        });
        await DragAsync(host, At(host, 1), new Vector(50, 60));
        Assert.Multiple(() =>
        {
            Assert.That(Values(TranslateOf(host).X), Is.EqualTo(new[] { -400f, 50, 50, 400 }).Within(1));
            Assert.That(Values(TranslateOf(host).Y), Is.EqualTo(new[] { 100f, 60, 60, -200 }).Within(1));
        });
    }

    // Y goes nearly along the line of X, so that a little beside it is much of Y.
    [AvaloniaTest]
    public async Task The_distance_from_the_line_counts_for_a_skewed_object_too()
    {
        using PreviewEditingHost host = await OpenAsync(() =>
        {
            RectShape shape = Moving(Box(), [(0, -300), (1, -100), (2, 100)], null);
            ((TransformGroup)shape.Transform.Value!).Children.Insert(0, new SkewTransform(80, 0));
            return shape;
        });
        await DragAsync(host, At(host, 1), new Vector(0, 12));
        Assert.That(TranslateOf(host).Y.GetKeyFrameAnimation(), Is.Null);
        Assert.That(Values(TranslateOf(host).X)[1], Is.EqualTo(-100).Within(0.5), "It stays below the pointer.");
        await DragAsync(host, At(host, 1), new Vector(30, 12));
        Assert.That(Values(TranslateOf(host).X)[1], Is.EqualTo(-70).Within(0.5));
        await DragAsync(host, At(host, 1), new Vector(0, 40));
        Assert.That(TranslateOf(host).Y.GetKeyFrameAnimation()?.KeyFrames, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    public async Task A_press_on_a_keyframe_goes_to_its_time()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(PreviewEditingHost.Text(size: 70), s_x, s_y));
        await host.PressAsync(At(host, 2));
        Assert.That(host.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(Shown(host).Keys[2].IsCurrent, Is.True);
        // At the end of the element, where it is not shown any more.
        await host.PressAsync(At(host, 3));
        Assert.That(host.Player.CurrentFrame.Value.ToSeconds(), Is.EqualTo(119 / 30.0).Within(1e-6));

        // Twice on another one goes there, and on the one where the text is now edits the text.
        await host.PressAsync(At(host, 1), twice: true);
        Assert.That((host.Player.CurrentFrame.Value, host.View.motionPathOverlay.Shown is null), Is.EqualTo((MediaTime.FromSeconds(1), false)));
        await host.PressAsync(At(host, 1), twice: true);
        Assert.That(host.View.motionPathOverlay.Shown, Is.Null, "The path is out of the way while the text is edited.");
    }

    // Its first frame is the one after the start.
    [AvaloniaTest]
    public async Task A_press_on_the_first_keyframe_of_an_element_that_starts_between_two_frames_stays_in_it()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), s_x, s_y));
        host.Elements[0].Start.Value = MediaTime.FromSeconds(0.01);
        await host.RenderAsync();
        await host.PressAsync(At(host, 0));
        Assert.That(host.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30, 1))));
        Assert.That(Shown(host).Keys[0].IsCurrent, Is.True);
    }

    // The new keyframe of X is on a frame, and that of Y beside it.
    [AvaloniaTest]
    public async Task A_keyframe_that_the_menu_adds_between_two_frames_changes_no_movement()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(0, 0), (2, 200)], [(0, 100), (1.01, -100), (2, 100)]));
        await ChooseAsync(host, OpenMenu(host, At(host, 1)), string.Format(Strings.MotionPath_AddKeyFrame, "X"));
        Assert.That(Times(TranslateOf(host).X), Is.EqualTo(new[] { 0, 1.0, 2 }));
        Assert.That(Values(TranslateOf(host).X), Is.EqualTo(new[] { 0f, 100, 200 }).Within(1e-3));
    }

    [AvaloniaTest]
    public async Task The_menu_of_a_keyframe_changes_its_easing_adds_the_other_axis_and_removes_it()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (2, 100), (4, 400)], [(0, 150), (1, -200), (4, -100)]));
        TranslateTransform translate = TranslateOf(host);
        host.History.Commit("test setup");
        FAMenuFlyout menu = OpenMenu(host, At(host, 1));
        Assert.That(menu.Items.OfType<FARadioMenuFlyoutItem>().Single(item => item.IsChecked).Text, Is.EqualTo(GraphicsStrings.LinearEasing));
        Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().All(item => item.IsEnabled), Is.True);
        await host.CaptureAsync("motion-path-menu");
        await ChooseAsync(host, menu, menu.Items.OfType<FARadioMenuFlyoutItem>().ElementAt(2).Text);
        Assert.That(translate.Y.GetKeyFrameAnimation()!.KeyFrames[2].Easing.Value, Is.InstanceOf<CubicEaseOut>(), "It is for what follows.");

        // The rest of them are in the list that the properties have, too.
        await ChooseAsync(host, OpenMenu(host, At(host, 1)), Strings.Easing_More);
        EasingPicker picker = EasingListHelper.PickerOf(() => host.View.EasingList);
        Assert.That(EasingListHelper.ChosenKind(picker), Is.EqualTo(GraphicsStrings.CubicEaseOut));
        await host.CaptureAsync("motion-path-easings");
        EasingListHelper.ChooseKind(picker, typeof(BackEaseOut));
        Assert.That(translate.Y.GetKeyFrameAnimation()!.KeyFrames[2].Easing.Value, Is.InstanceOf<BackEaseOut>());
        host.View.EasingList!.Hide();
        host.History.Undo();
        await host.RenderAsync();

        Point place = At(host, 1);
        await ChooseAsync(host, OpenMenu(host, place), string.Format(Strings.MotionPath_AddKeyFrame, "X"));
        Assert.Multiple(() =>
        {
            Assert.That(Times(translate.X), Is.EqualTo(new[] { 0.0, 1, 2, 4 }));
            Assert.That(Values(translate.X)[1], Is.EqualTo(-150).Within(0.01));
            Assert.That(Point.Distance(At(host, 1), place), Is.LessThan(0.1));
            Assert.That(Shown(host).Keys[1].Axis, Is.Null);
        });

        await ChooseAsync(host, OpenMenu(host, place), CommandNames.RemoveKeyFrame);
        Assert.That((Times(translate.X).Length, Times(translate.Y).Length, Shown(host).Keys.Count), Is.EqualTo((3, 2, 3)));
        host.History.Undo();
        host.History.Undo();
        host.History.Undo();
        await host.RenderAsync();
        Assert.That((Times(translate.X).Length, Times(translate.Y).Length), Is.EqualTo((3, 3)));
        Assert.That(translate.Y.GetKeyFrameAnimation()!.KeyFrames[2].Easing.Value, Is.InstanceOf<LinearEasing>());

        await ChooseAsync(host, OpenMenu(host, At(host, 2)), Strings.MotionPath_GoToTime);
        Assert.That(host.Player.CurrentFrame.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    // X goes from 0 to 2 and from 2 to 4 seconds, and Y from 0 to 1 and from 1 to 4.
    [AvaloniaTest]
    public async Task A_right_click_on_the_line_opens_the_easings_of_what_x_and_y_do_there()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -400), (2, 100), (4, 400)], [(0, 150), (1, -200), (4, -100)]));
        TranslateTransform translate = TranslateOf(host);
        IKeyFrame[] x = [.. translate.X.GetKeyFrameAnimation()!.KeyFrames], y = [.. translate.Y.GetKeyFrameAnimation()!.KeyFrames];
        host.History.Commit("test setup");
        int undo = host.History.UndoCount;
        MotionPathOverlay overlay = host.View.motionPathOverlay;
        Point between = InFrame(host, Shown(host).Frames[45]);
        host.Window.MouseMove(host.ToWindow(between + new Vector(0, 40)));
        Assert.That(overlay.Marks, Is.Empty);
        host.Window.MouseMove(host.ToWindow(between));
        Assert.That(overlay.Marks, Has.Count.EqualTo(2));

        RightClick(host, between);
        EasingPicker picker = EasingListHelper.PickerOf(() => host.View.EasingList);
        await host.CaptureAsync("motion-path-line");
        Assert.That(host.Selection.SelectedElements, Is.EqualTo(new[] { host.Elements[0] }), "What is behind the line is not selected.");
        Assert.That(host.Menu.IsOpen, Is.False);
        EasingListHelper.ChooseKind(picker, typeof(HoldEasing));
        Assert.Multiple(() =>
        {
            Assert.That(x.Concat(y).Where(key => key.Easing.Value is HoldEasing), Is.EqualTo(new[] { x[1], y[2] }));
            Assert.That(host.History.UndoCount, Is.EqualTo(undo + 1));
            Assert.That(overlay.Marks, Has.Count.EqualTo(2));
        });
        host.View.EasingList!.Hide();
        host.Window.MouseMove(new Point(2, 2));
        HeadlessTestHelpers.Settle();
        Assert.That(overlay.Marks, Is.Empty);

        host.History.Undo();
        host.Elements[0].IsLocked.Value = true;
        await host.RenderAsync();
        RightClick(host, InFrame(host, Shown(host).Frames[45]));
        Assert.That(host.View.EasingList.IsOpen, Is.False);
    }

    [AvaloniaTest]
    [TestCase("locked")]
    [TestCase("expression")]
    public async Task A_position_that_cannot_be_changed_shows_a_pale_path(string reason)
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), s_x, s_y));
        TranslateTransform translate = TranslateOf(host);
        if (reason == "locked")
        {
            host.Elements[0].IsLocked.Value = true;
        }
        else
        {
            translate.X.Expression = Expression.Create<float>("Value / 2");
            translate.Y.Expression = Expression.Create<float>("Value / 2");
        }

        await host.RenderAsync();
        await host.CaptureAsync($"motion-path-{reason}");
        Assert.That((Shown(host).CanEdit, Shown(host).Keys.Count), Is.EqualTo((false, 4)));
        await DragAsync(host, At(host, 1), new Vector(80, 40));
        Assert.That(Values(translate.X), Is.EqualTo(s_x.Select(key => key.Value)));
    }

    [AvaloniaTest]
    public async Task The_path_of_a_loop_goes_on_and_its_keyframes_can_be_dragged()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(0, -300), (1, 300)], [(0, 100), (1, -100)]));
        TranslateTransform translate = TranslateOf(host);
        string loop = new KeyFrameLoop(LoopMode.PingPong, LoopSide.After).ToExpression();
        translate.X.Expression = Expression.Create<float>(loop);
        translate.Y.Expression = Expression.Create<float>(loop);
        await host.RenderAsync();
        Assert.That((Shown(host).CanEdit, Shown(host).Keys.Count, Shown(host).Frames.Count), Is.EqualTo((true, 2, 121)));
        Assert.That(Point.Distance(Shown(host).Frames[60], Shown(host).Keys[0].Position), Is.LessThan(0.1), "It is back at the first one.");
        await DragAsync(host, At(host, 1), new Vector(60, 40));
        Assert.That((Values(translate.X)[1], Values(translate.Y)[1]), Is.EqualTo((360f, -60f)).Within(1));
    }

    [AvaloniaTest]
    public async Task Nothing_shows_without_a_movement_or_while_it_is_switched_off()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(1, 40)], null));
        Assert.That(host.View.motionPathOverlay.Shown, Is.Null, "One keyframe moves nothing.");
        Animate(TranslateOf(host).X, s_x);
        await host.RenderAsync();
        Assert.That(Shown(host).Keys, Has.Count.EqualTo(4));

        IProperty<bool> setting = TestShell.Configuration.EditorConfig.ShowMotionPath;
        try
        {
            setting.Value = false;
            HeadlessTestHelpers.Render(3);
            Assert.That(host.View.motionPathOverlay.Shown, Is.Null);

            // Also when the renderer answers only after that.
            using var answers = new ManualResetEventSlim();
            RenderThread.Dispatcher.Dispatch(() => answers.Wait(TestLimits.Hang));
            setting.Value = true;
            HeadlessTestHelpers.Render(3);
            setting.Value = false;
            HeadlessTestHelpers.Render(3);
            answers.Set();
            RenderThreadDrain.Drain(TestLimits.Hang);
            HeadlessTestHelpers.Render(3);
            Assert.That(host.View.motionPathOverlay.Shown, Is.Null);

            // Or when a text is edited by then.
            answers.Reset();
            RenderThread.Dispatcher.Dispatch(() => answers.Wait(TestLimits.Hang));
            setting.Value = true;
            HeadlessTestHelpers.Render(3);
            host.View.transformHandlesOverlay.HidesHandles = true;
            answers.Set();
            RenderThreadDrain.Drain(TestLimits.Hang);
            HeadlessTestHelpers.Render(3);
            Assert.That(host.View.motionPathOverlay.Shown, Is.Null);
        }
        finally
        {
            setting.Value = true;
        }

        await host.RenderAsync();
        Assert.That(host.View.motionPathOverlay.Shown, Is.Not.Null);
        Transform transform = host.Elements[0].Objects.OfType<Drawable>().Single().Transform.Value!;
        transform.IsEnabled.Value = false;
        await host.RenderAsync();
        Assert.That(host.View.motionPathOverlay.Shown, Is.Null, "The object does not move.");
        transform.IsEnabled.Value = true;
        await host.RenderAsync();
        Assert.That(host.View.motionPathOverlay.Shown, Is.Not.Null);
        host.Selection.SelectOnly([]);
        await host.RenderAsync();
        Assert.That(host.View.motionPathOverlay.Shown, Is.Null);
    }

    [AvaloniaTest]
    public async Task A_keyframe_beside_the_frame_can_be_dragged_too()
    {
        using PreviewEditingHost host = await OpenAsync(
            () => Moving(Box(), [(0, -760), (2, 0), (4, 780)], [(0, 200), (2, -60), (4, -260)]), at: 2);
        // Smaller than the preview, around its middle.
        host.Player.FrameMatrix.Value = Beutl.Graphics.Matrix.CreateScale(0.6f, 0.6f)
            * Beutl.Graphics.Matrix.CreateTranslation((float)host.View.image.Bounds.Width * 0.2f, (float)host.View.image.Bounds.Height * 0.2f);
        await host.RenderAsync();
        await host.CaptureAsync("motion-path-outside");
        Point start = At(host, 0);
        Assert.That(start.X, Is.LessThan(-20));
        await DragAsync(host, start, new Vector(-40, 60));
        Assert.That((Values(TranslateOf(host).X)[0], Values(TranslateOf(host).Y)[0]), Is.EqualTo((-800f, 260f)).Within(2));

        await ChooseAsync(host, OpenMenu(host, At(host, 0)), CommandNames.RemoveKeyFrame);
        Assert.That(Shown(host).Keys, Has.Count.EqualTo(2));
        await host.PressAsync(At(host, 1));
        Assert.That(Shown(host).Keys[1].IsCurrent, Is.True);
    }

    [AvaloniaTest]
    public async Task Many_keyframes_have_smaller_diamonds_and_a_press_takes_the_nearest()
    {
        (double, float)[] x = [.. Enumerable.Range(0, 24).Select(i => (i * 5 / 30.0, -500f + (i * 44)))];
        (double, float)[] y = [.. Enumerable.Range(0, 24).Select(i => (i * 5 / 30.0, MathF.Sin(i * 0.75f) * 150))];
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), x, y));
        await host.CaptureAsync("motion-path-many");
        MotionPathOverlay overlay = host.View.motionPathOverlay;
        Assert.Multiple(() =>
        {
            Assert.That(Shown(host).Keys, Has.Count.EqualTo(24));
            foreach (MotionPathOverlay.Key key in Shown(host).Keys)
                Assert.That(overlay.HitTest(key.Position + new Vector(1, 1)), Is.SameAs(key));
        });
    }

    // The element ends before the last keyframe.
    [AvaloniaTest]
    public async Task The_dots_are_as_far_apart_as_the_object_is_fast_and_never_too_close()
    {
        using PreviewEditingHost host = await OpenAsync(() => Moving(Box(), [(0, -500), (1, 500), (3, 480), (6, 0)], null));
        MotionPathOverlay overlay = host.View.motionPathOverlay;
        MotionPathOverlay.Content content = Shown(host);
        double fast = Point.Distance(content.Frames[10], content.Frames[11]);
        double slow = Point.Distance(content.Frames[60], content.Frames[61]);
        Assert.Multiple(() =>
        {
            Assert.That(content.Keys, Has.Count.EqualTo(3), "The one after the end of the element is not shown.");
            Assert.That(content.Frames, Has.Count.EqualTo(121), "The object goes on until the element ends.");
            Assert.That(fast, Is.GreaterThan(slow * 20));
            Assert.That(overlay.FindDotStep(content), Is.InRange(1, 3));
            Assert.That(overlay.FindDotStep(content with { Frames = [.. content.Frames.Select(point => point / 40)] }), Is.GreaterThan(20));
        });
    }
}

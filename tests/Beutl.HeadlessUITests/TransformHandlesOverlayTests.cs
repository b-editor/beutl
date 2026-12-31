using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;

using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using BtlSize = Beutl.Graphics.Size;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The preview's blue transform box sits on what the selected drawable draws, which is also what the white
// boundary outlines, rather than on its layout box.
[NonParallelizable]
[TestFixture]
public partial class TransformHandlesOverlayTests
{
    public enum Content
    {
        // A drop shadow extends what the ellipse draws to the bottom right of its layout box.
        ShadowedEllipse,
        // A blur extends what the rectangle draws on every side, and the rectangle is turned.
        TurnedBlurredRect,
        // Glyphs fill less than the text's line box.
        Text,
        // The transform is a lone TranslateTransform rather than a group, which the first drag wraps.
        LoneTranslate,
        // The group scales after it translates, with a uniform Scale of its own, as projects written by hand or
        // by an agent can lay it out: [Scale, Translate] rather than the handles' own [Translate, Rotation, Scale].
        ScaledAfterTranslate,
        // A box a couple of pixels tall, whose corner handles overlap.
        Thin,
        // A box whose sides do not meet at a right angle.
        Skewed,
        // Turned and drawn at twice its size, in the handles' own [Translate, Rotation, Scale] layout.
        ScaledAndTurned,
        // A transform effect applied to its target has no bounds of its own, so its boundary is the whole frame.
        FillsTheFrame,
    }

    [AvaloniaTest]
    [TestCase("move", false)]
    [TestCase("move", true)]
    [TestCase("scale", false)]
    [TestCase("scale", true)]
    [TestCase("rotate", false)]
    [TestCase("rotate", true)]
    public async Task Transform_drag_limits_overshoot(string operation, bool pair)
    {
        var drawable = Create(Content.ScaledAndTurned);
        var group = (TransformGroup)drawable.Transform.Value!;
        var animation = new KeyFrameAnimation<float>();
        var scale = group.Children.OfType<ScaleTransform>().Single();
        var rotation = group.Children.OfType<RotationTransform>().Single();
        rotation.Rotation.Value = 0;
        scale.ScaleX.Value = scale.ScaleY.Value = 100;
        float start = -300, end = 300;
        switch (operation)
        {
            case "move":
                group.Children.OfType<TranslateTransform>().Single().X.SetKeyFrameAnimation(animation);
                break;
            case "scale":
                scale.ScaleX.SetKeyFrameAnimation(animation);
                (start, end) = (50, 150);
                break;
            default:
                rotation.Rotation.SetKeyFrameAnimation(animation);
                (start, end) = (-90, 0);
                break;
        }

        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = start } });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = end },
            Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1) },
        });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(4) }, Value = { Value = end } });
        using var host = await PreviewEditingHost.OpenAsync(() => drawable);
        host.Selection.Select(host.Elements[0]);
        MediaTime at = MediaTime.FromFrames(22, new Rational(30));
        AnimationOperations.InsertKeyFrame(animation, null, at, NullLogger.Instance);
        host.Editor.GetRequiredService<IEditorClock>().Seek(pair ? MediaTime.FromFrames(11, new Rational(30)) : at);
        host.History.Commit("setup");
        var setting = TestShell.Configuration.EditorConfig.ShowMotionPath;
        bool shown = setting.Value;
        try
        {
            setting.Value = false;
            await host.RenderAsync();
            var overlay = host.View.transformHandlesOverlay;
            AvaPoint corner = Corners(overlay)[2];
            Avalonia.Vector radial = corner - overlay.PivotImage;
            AvaPoint from = operation switch
            {
                "move" => Midpoint(overlay.PivotImage, corner),
                "scale" => corner,
                _ => corner + radial / radial.Length * 12,
            };
            var by = operation == "rotate" ? new Avalonia.Vector(-30, 30) : new Avalonia.Vector(60 * overlay.FrameScale, 0);
            int count = host.History.UndoCount;
            var original = Keys();
            float[] before = Sample();
            Drag(by);
            float[] after = Sample();
            var moved = Keys();
            float delta = moved[1].Value - original[1].Value;
            TestContext.Out.WriteLine($"{operation}, pair={pair}: {after.Min()}..{after.Max()}, delta={delta}");
            Assert.That(delta, Is.Positive);
            Assert.That(moved[0].Value - original[0].Value, Is.EqualTo(pair ? delta : 0).Within(0.001));
            Assert.That(moved[1].Easing, Is.SameAs(original[1].Easing));
            Assert.That(moved[2].Easing, Is.Not.SameAs(original[2].Easing));
            Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - delta));
            Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + delta));
            host.History.Undo();
            Assert.That(Keys(), Is.EqualTo(original));
            host.History.Redo();
            Assert.That(Keys(), Is.EqualTo(moved));
            host.History.Undo();
            await host.RenderAsync();
            Drag(by * 2, -by, by);
            Assert.That(Sample(), Is.EqualTo(after));
            host.History.Undo();
            await host.RenderAsync();
            Drag(by, default);
            Assert.That(Keys(), Is.EqualTo(original));
            Assert.That(host.History.UndoCount, Is.EqualTo(count));

            (float Value, Easing Easing)[] Keys()
                => [.. animation.KeyFrames.Select(key => ((float)key.Value!, key.Easing.Value))];

            float[] Sample() => [.. Enumerable.Range(0, 601).Select(i => animation.Interpolate(MediaTime.FromSeconds(i / 300d)))];

            void Drag(params Avalonia.Vector[] steps) => DragInSteps(host, from, steps);
        }
        finally { setting.Value = shown; }
    }

    [AvaloniaTest]
    public async Task Linked_axes_drag_limits_overshoot_whichever_axis_wrote_before()
    {
        var drawable = Create(Content.ScaledAndTurned);
        var translate = ((TransformGroup)drawable.Transform.Value!).Children.OfType<TranslateTransform>().Single();
        var animation = new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { Value = { Value = -100 } },
                new KeyFrame<float>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(2) },
                    Value = { Value = 100 },
                    Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1) },
                },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(4) }, Value = { Value = 100 } },
            },
        };
        translate.X.SetKeyFrameAnimation(animation);
        // Y follows X, so each step of a drag writes the keyframes of X with whichever of the two axes moves more.
        translate.Y.Expression = new StringExpression<float>(PropertyPaths.GetPropertyCode(translate, translate.X));
        using var host = await PreviewEditingHost.OpenAsync(() => drawable);
        host.Selection.Select(host.Elements[0]);
        MediaTime at = MediaTime.FromFrames(22, new Rational(30));
        AnimationOperations.InsertKeyFrame(animation, null, at, NullLogger.Instance);
        host.Editor.GetRequiredService<IEditorClock>().Seek(at);
        host.History.Commit("setup");
        var setting = TestShell.Configuration.EditorConfig.ShowMotionPath;
        bool shown = setting.Value;
        try
        {
            setting.Value = false;
            await host.RenderAsync();
            var overlay = host.View.transformHandlesOverlay;
            AvaPoint from = Midpoint(overlay.PivotImage, Corners(overlay)[2]);
            // The first step moves more along X and the second more along Y, so the two axes write the keyframes in turn.
            var first = new Avalonia.Vector(60, 0) * overlay.FrameScale;
            var second = new Avalonia.Vector(10, 90) * overlay.FrameScale;
            int count = host.History.UndoCount;
            var original = Keys();
            float[] before = Sample();

            DragInSteps(host, from, second);
            float[] direct = Sample();
            float delta = Keys()[1].Value - original[1].Value;
            Assert.That(delta, Is.Positive);
            host.History.Undo();
            await host.RenderAsync();

            DragInSteps(host, from, first, second);
            float[] after = Sample();
            TestContext.Out.WriteLine($"Direct {direct.Min()}..{direct.Max()}, in two steps {after.Min()}..{after.Max()}");
            Assert.Multiple(() =>
            {
                Assert.That(after, Is.EqualTo(direct));
                Assert.That(after.Min(), Is.GreaterThanOrEqualTo(before.Min() - delta));
                Assert.That(after.Max(), Is.LessThanOrEqualTo(before.Max() + delta));
            });
            host.History.Undo();
            await host.RenderAsync();

            DragInSteps(host, from, first, second, default);
            Assert.That(Keys(), Is.EqualTo(original));
            Assert.That(host.History.UndoCount, Is.EqualTo(count));
        }
        finally { setting.Value = shown; }

        (float Value, Easing Easing)[] Keys()
            => [.. animation.KeyFrames.Select(key => ((float)key.Value!, key.Easing.Value))];

        float[] Sample() => [.. Enumerable.Range(0, 601).Select(i => animation.Interpolate(MediaTime.FromSeconds(i / 300d)))];
    }

    // Presses at from, a point of the image, and moves by each step from there before releasing.
    private static void DragInSteps(PreviewEditingHost host, AvaPoint from, params Avalonia.Vector[] steps)
    {
        AvaPoint press = ToWindow(host.View, host.Window, from);
        host.Window.MouseMove(press);
        host.Window.MouseDown(press, MouseButton.Left);
        foreach (var step in steps) host.Window.MouseMove(press + step, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(press + steps[^1], MouseButton.Left);
    }

    [AvaloniaTest]
    public async Task Rotation_feedback_tracks_snap_targets_and_is_silent_for_free_rotation_and_undo()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.TurnedBlurredRect);
        try
        {
            using var feedback = new HapticFeedbackRecorder();
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint pivot = overlay.PivotImage;
            AvaPoint corner = Corners(overlay)[0];
            Avalonia.Vector radial = corner - pivot;
            AvaPoint start = corner + radial / radial.Length * 12;
            Assert.That(overlay.HitTest(start), Is.EqualTo(TransformHandlesOverlay.HandleKind.Rotate));
            RotationTransform rotation = ((TransformGroup)drawable.Transform.Value!).Children.OfType<RotationTransform>().Single();
            window.MouseMove(ToWindow(view, window, start));
            window.MouseDown(ToWindow(view, window, start), MouseButton.Left, RawInputModifiers.Shift);

            Move(1, true, -30, 0);
            Move(3, true, -30, 0);
            Move(16, true, -15, 1);
            Move(18, true, -15, 1);
            Move(1, true, -30, 2); // Returning to the starting step after leaving it should pulse.
            Move(29, true, 0, 3);
            Move(32, false, 2, 3);
            Move(32, true, 0, 4);
            window.MouseUp(ToWindow(view, window, At(32)), MouseButton.Left);
            await RenderPreview(editor);
            HeadlessCapture.SaveIfRequested(window, nameof(TransformHandlesOverlayTests), "rotation-haptic");
            Assert.That(feedback.Pulses, Is.EqualTo(Enumerable.Repeat(HapticFeedbackKind.Alignment, 4)));
            editor.HistoryManager.Undo();
            Assert.That(rotation.Rotation.Value, Is.EqualTo(-30).Within(0.01));
            editor.HistoryManager.Redo();
            Assert.That(rotation.Rotation.Value, Is.EqualTo(0).Within(0.01));
            Assert.That(feedback.Pulses, Has.Count.EqualTo(4));

            AvaPoint At(double degrees)
            {
                double radians = degrees * Math.PI / 180;
                Avalonia.Vector v = start - pivot;
                return pivot + new Avalonia.Vector(v.X * Math.Cos(radians) - v.Y * Math.Sin(radians),
                    v.X * Math.Sin(radians) + v.Y * Math.Cos(radians));
            }

            void Move(double degrees, bool shift, float expected, int pulses)
            {
                window.MouseMove(ToWindow(view, window, At(degrees)), RawInputModifiers.LeftMouseButton
                    | (shift ? RawInputModifiers.Shift : RawInputModifiers.None));
                Assert.That(rotation.Rotation.Value, Is.EqualTo(expected).Within(0.01));
                Assert.That(feedback.Pulses, Has.Count.EqualTo(pulses));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(Content.ShadowedEllipse)]
    [TestCase(Content.TurnedBlurredRect)]
    [TestCase(Content.Text)]
    public async Task Transform_box_spans_what_the_drawable_draws(Content content)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(content);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            BtlRect boundary = await GetBoundary(editor, drawable);

            Assert.That(overlay.Drawable, Is.SameAs(drawable));
            AvaPoint[] corners = Corners(overlay);
            Assert.Multiple(() =>
            {
                // The box's axis-aligned extent is the boundary, in the preview image's coordinates.
                Assert.That(corners.Min(p => p.X), Is.EqualTo(boundary.Left * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Min(p => p.Y), Is.EqualTo(boundary.Top * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Max(p => p.X), Is.EqualTo(boundary.Right * overlay.FrameScale).Within(0.05));
                Assert.That(corners.Max(p => p.Y), Is.EqualTo(boundary.Bottom * overlay.FrameScale).Within(0.05));
                if (content == Content.TurnedBlurredRect)
                {
                    Avalonia.Vector top = corners[1] - corners[0];
                    Assert.That(Math.Atan2(top.Y, top.X) * 180 / Math.PI, Is.EqualTo(-30).Within(0.01),
                        "The box turns with the drawable instead of standing upright like the boundary.");
                }
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(Content.ShadowedEllipse, 2, 40.0, 24.0)]
    [TestCase(Content.TurnedBlurredRect, 0, -30.0, -20.0)]
    [TestCase(Content.ScaledAfterTranslate, 2, 40.0, 24.0)]
    [TestCase(Content.FillsTheFrame, 2, 40.0, 24.0)]
    public async Task Dragging_a_corner_with_Shift_takes_it_to_the_pointer_and_keeps_the_opposite_corner(
        Content content, int grabbed, double dx, double dy)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(content);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            int opposite = (grabbed + 2) % 4;
            AvaPoint from = before[grabbed];
            AvaPoint to = from + new Avalonia.Vector(dx, dy);
            Assert.That(overlay.HitTest(from), Is.EqualTo(grabbed == 0
                ? TransformHandlesOverlay.HandleKind.TopLeft
                : TransformHandlesOverlay.HandleKind.BottomRight));

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left, RawInputModifiers.Shift);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            Assert.Multiple(() =>
            {
                Assert.That(after[grabbed].X, Is.EqualTo(to.X).Within(0.5), "grabbed corner X");
                Assert.That(after[grabbed].Y, Is.EqualTo(to.Y).Within(0.5), "grabbed corner Y");
                Assert.That(after[opposite].X, Is.EqualTo(before[opposite].X).Within(0.5), "opposite corner X");
                Assert.That(after[opposite].Y, Is.EqualTo(before[opposite].Y).Within(0.5), "opposite corner Y");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The turned rectangle's box starts at (-24, -24) in its own space, so the opposite edge is not where an
    // anchor taken from the origin would put it.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Dragging_an_edge_takes_it_to_the_pointer_and_keeps_the_opposite_edge(bool shift)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(Content.TurnedBlurredRect);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            // Pull the right edge 30 px outward along the turned box's width.
            Avalonia.Vector across = before[1] - before[0];
            AvaPoint from = Midpoint(before[1], before[2]);
            AvaPoint to = from + (across / across.Length * 30);
            Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.Right));

            RawInputModifiers modifiers = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
            window.MouseDown(ToWindow(view, window, from), MouseButton.Left, modifiers);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton | modifiers);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left, modifiers);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            AvaPoint grabbed = Midpoint(after[1], after[2]);
            AvaPoint opposite = Midpoint(after[3], after[0]);
            AvaPoint oppositeBefore = Midpoint(before[3], before[0]);
            double widthRatio = AvaPoint.Distance(after[0], after[1]) / across.Length;
            double heightRatio = AvaPoint.Distance(after[0], after[3]) / AvaPoint.Distance(before[0], before[3]);
            Assert.Multiple(() =>
            {
                Assert.That(grabbed.X, Is.EqualTo(to.X).Within(0.5), "grabbed edge X");
                Assert.That(grabbed.Y, Is.EqualTo(to.Y).Within(0.5), "grabbed edge Y");
                Assert.That(opposite.X, Is.EqualTo(oppositeBefore.X).Within(0.5), "opposite edge X");
                Assert.That(opposite.Y, Is.EqualTo(oppositeBefore.Y).Within(0.5), "opposite edge Y");
                // Shift scales the height by the width's ratio; without it only the width changes.
                Assert.That(heightRatio, Is.EqualTo(shift ? widthRatio : 1).Within(0.005), "height ratio");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Pressing a corner of a box too thin to keep its handles apart takes the corner pressed, not the first one
    // listed: a bottom handle taken for a top one flips the box.
    [AvaloniaTest]
    public async Task Pressing_a_handle_of_a_thin_box_takes_the_nearest_handle()
    {
        TestGpu.RequireAnyDevice();
        (_, PlayerView view, Window window, _) = await OpenPreview(Content.Thin);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] corners = Corners(overlay);
            Assert.That(AvaPoint.Distance(corners[1], corners[2]), Is.LessThan(6),
                "The top and bottom handles have to overlap for this test to mean anything.");
            Assert.Multiple(() =>
            {
                Assert.That(overlay.HitTest(corners[0]), Is.EqualTo(TransformHandlesOverlay.HandleKind.TopLeft));
                Assert.That(overlay.HitTest(corners[1]), Is.EqualTo(TransformHandlesOverlay.HandleKind.TopRight));
                Assert.That(overlay.HitTest(corners[2]), Is.EqualTo(TransformHandlesOverlay.HandleKind.BottomRight));
                Assert.That(overlay.HitTest(corners[3]), Is.EqualTo(TransformHandlesOverlay.HandleKind.BottomLeft));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // The wrapping group goes into the document, so undo restores the lone transform.
    [AvaloniaTest]
    public async Task Dragging_a_corner_of_a_drawable_with_a_lone_transform_wraps_it_and_undo_restores_it()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.LoneTranslate);
        try
        {
            Transform lone = drawable.Transform.Value!;
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            AvaPoint to = before[2] + new Avalonia.Vector(30, 20);

            window.MouseDown(ToWindow(view, window, before[2]), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left, RawInputModifiers.Shift);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            Assert.Multiple(() =>
            {
                Assert.That(drawable.Transform.Value, Is.TypeOf<TransformGroup>());
                Assert.That(((TransformGroup)drawable.Transform.Value!).Children, Has.Member(lone));
                Assert.That(lone.HierarchicalParent, Is.SameAs(drawable.Transform.Value));
                Assert.That(after[2].X, Is.EqualTo(to.X).Within(0.5), "grabbed corner X");
                Assert.That(after[2].Y, Is.EqualTo(to.Y).Within(0.5), "grabbed corner Y");
                Assert.That(after[0].X, Is.EqualTo(before[0].X).Within(0.5), "opposite corner X");
                Assert.That(after[0].Y, Is.EqualTo(before[0].Y).Within(0.5), "opposite corner Y");
            });

            editor.HistoryManager.Undo();
            Assert.Multiple(() =>
            {
                Assert.That(drawable.Transform.Value, Is.SameAs(lone));
                Assert.That(lone.HierarchicalParent, Is.SameAs(drawable));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_the_body_of_a_scaled_and_turned_drawable_moves_it_with_the_pointer()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(Content.ScaledAndTurned);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            AvaPoint from = Midpoint(overlay.PivotImage, before[0]);
            AvaPoint to = from + new Avalonia.Vector(30, 20);
            Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.None));

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            Assert.Multiple(() =>
            {
                Assert.That(after[0].X - before[0].X, Is.EqualTo(30).Within(0.5), "moved X");
                Assert.That(after[0].Y - before[0].Y, Is.EqualTo(20).Within(0.5), "moved Y");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Drag_uses_the_displayed_scale_at_a_subframe([Values] bool corner)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.ScaledAndTurned);
        try
        {
            var rate = new Rational(30);
            editor.Scene.FrameRate.Value = rate;
            MediaTime cut = MediaTime.FromFrames(3, rate);
            var group = (TransformGroup)drawable.Transform.Value!;
            var scale = group.Children.OfType<ScaleTransform>().Single();
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromFrames(2, rate) },
                Value = { Value = 100 }
            });
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = cut },
                Value = { Value = 200 },
                Easing = { Value = new HoldEasing() }
            });
            scale.ScaleX.SetKeyFrameAnimation(animation);

            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(cut);
            await RenderPreview(editor);
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            AvaPoint from = corner ? before[2] : Midpoint(overlay.PivotImage, before[0]);
            var delta = new Avalonia.Vector(30, 20);
            var playhead = new MediaTime(MediaTime.FromFrames(1, rate).Flicks * 27 / 10);
            clock.Seek(playhead);
            await RenderPreview(editor);
            // A corner goes where the pointer does only with Shift, which takes a pressed object out of the selection.
            RawInputModifiers free = corner ? RawInputModifiers.Shift : RawInputModifiers.None;
            window.MouseDown(ToWindow(view, window, from), MouseButton.Left, free);
            window.MouseMove(ToWindow(view, window, from + delta), RawInputModifiers.LeftMouseButton | free);
            window.MouseUp(ToWindow(view, window, from + delta), MouseButton.Left, free);
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(playhead));

            // Compare the resulting frame to the exact same frame before the drag.
            clock.Seek(cut);
            await RenderPreview(editor);
            AvaPoint[] after = Corners(overlay);
            AvaPoint expectedTopLeft = corner ? before[0] : before[0] + delta;
            Assert.Multiple(() =>
            {
                Assert.That(after[0].X, Is.EqualTo(expectedTopLeft.X).Within(0.5));
                Assert.That(after[0].Y, Is.EqualTo(expectedTopLeft.Y).Within(0.5));
                Assert.That(after[2].X, Is.EqualTo(before[2].X + delta.X).Within(0.5));
                Assert.That(after[2].Y, Is.EqualTo(before[2].Y + delta.Y).Within(0.5));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Halfway through a zoom transition the incoming clip is drawn at 1.5 times its size, and its box with it.
    // Dragging its pivot or its body moves it with the pointer rather than 1.5 times as far, even when the press
    // is what selects it.
    [AvaloniaTest]
    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public async Task Dragging_inside_a_zoom_transition_moves_the_drawable_with_the_pointer(bool body, bool selected)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(Content.ShadowedEllipse);
        try
        {
            Element outgoing = editor.Scene.Children.Single();
            outgoing.Length.Value = MediaTime.FromSeconds(1);
            var incomingDrawable = new RectShape();
            incomingDrawable.Width.Value = 160;
            incomingDrawable.Height.Value = 100;
            await editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
                MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => incomingDrawable))], CancellationToken.None);
            Element incoming = editor.Scene.Children.Single(e => e != outgoing);
            Assert.That(incoming.ZIndex.Value, Is.EqualTo(outgoing.ZIndex.Value), "The transition joins two clips on one layer.");
            incoming.EnterTransition.Value = new ZoomTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1.5));
            editor.GetRequiredService<IEditorSelection>().Select(incoming);
            await RenderPreview(editor);

            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            Assert.That(overlay.Drawable, Is.SameAs(incomingDrawable));
            AvaPoint[] before = Corners(overlay);
            AvaPoint from = body ? Midpoint(overlay.PivotImage, before[0]) : overlay.PivotImage;
            AvaPoint to = from + new Avalonia.Vector(30, 20);
            Assert.That(overlay.HitTest(from), Is.EqualTo(body
                ? TransformHandlesOverlay.HandleKind.None
                : TransformHandlesOverlay.HandleKind.Center));
            if (!selected)
            {
                editor.GetRequiredService<IEditorSelection>().Select(null);
                await RenderPreview(editor);
                Assert.That(overlay.Drawable, Is.Null);
            }

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            Assert.Multiple(() =>
            {
                Assert.That(overlay.Drawable, Is.SameAs(incomingDrawable));
                Assert.That(after[0].X - before[0].X, Is.EqualTo(30).Within(0.5), "moved X");
                Assert.That(after[0].Y - before[0].Y, Is.EqualTo(20).Within(0.5), "moved Y");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A view detached and attached again, such as one moved to another dock, keeps the box on the drawable when
    // the preview image changes size afterwards.
    [AvaloniaTest]
    public async Task Transform_box_stays_on_the_drawable_after_the_view_is_attached_again()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.ShadowedEllipse);
        try
        {
            window.Content = null;
            HeadlessTestHelpers.Render();
            window.Content = view;
            HeadlessTestHelpers.Render();
            window.Width = 800;
            window.Height = 600;
            HeadlessTestHelpers.Render();
            await RenderPreview(editor);

            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            BtlRect boundary = await GetBoundary(editor, drawable);
            AvaPoint expected = view.image.TranslatePoint(
                new AvaPoint(boundary.Left * overlay.FrameScale, boundary.Top * overlay.FrameScale), window)!.Value;
            AvaPoint drawn = overlay.TranslatePoint(Corners(overlay)[0], window)!.Value;
            // Layout rounding can put the overlay a pixel away from the image it is sized to. A view that stopped
            // following the image is off by half the change in the image's size instead, 117 by 88 px here.
            Assert.Multiple(() =>
            {
                Assert.That(drawn.X, Is.EqualTo(expected.X).Within(1.5), "box left in the window");
                Assert.That(drawn.Y, Is.EqualTo(expected.Y).Within(1.5), "box top in the window");
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static Drawable Create(Content content)
    {
        switch (content)
        {
            case Content.ShadowedEllipse:
                var ellipse = new EllipseShape();
                ellipse.Width.Value = 120;
                ellipse.Height.Value = 120;
                var shadow = new DropShadow();
                shadow.Position.Value = new BtlPoint(40, 30);
                shadow.Sigma.Value = new BtlSize(6, 6);
                shadow.Color.Value = Colors.Magenta;
                ((FilterEffectGroup)ellipse.FilterEffect.Value!).Children.Add(shadow);
                return ellipse;

            case Content.TurnedBlurredRect:
                var rect = new RectShape();
                rect.Width.Value = 100;
                rect.Height.Value = 80;
                var blur = new Blur();
                blur.Sigma.Value = new BtlSize(8, 8);
                ((FilterEffectGroup)rect.FilterEffect.Value!).Children.Add(blur);
                var transform = (TransformGroup)rect.Transform.Value!;
                transform.Children.Add(new TranslateTransform(-60, 40));
                transform.Children.Add(new RotationTransform(-30));
                return rect;

            case Content.ScaledAfterTranslate:
                var scaled = new RectShape();
                scaled.Width.Value = 160;
                scaled.Height.Value = 100;
                var layout = (TransformGroup)scaled.Transform.Value!;
                layout.Children.Add(new ScaleTransform(100, 100, 106));
                layout.Children.Add(new TranslateTransform(0, -60));
                return scaled;

            case Content.FillsTheFrame:
                var filling = new RectShape();
                filling.Width.Value = 160;
                filling.Height.Value = 100;
                var targetTransform = new TransformEffect();
                targetTransform.Transform.Value = new RotationTransform(10);
                ((FilterEffectGroup)filling.FilterEffect.Value!).Children.Add(targetTransform);
                ((TransformGroup)filling.Transform.Value!).Children.Add(new TranslateTransform(60, 40));
                return filling;

            case Content.ScaledAndTurned:
                var big = new RectShape();
                big.Width.Value = 120;
                big.Height.Value = 80;
                var canonical = (TransformGroup)big.Transform.Value!;
                canonical.Children.Add(new TranslateTransform());
                canonical.Children.Add(new RotationTransform(30));
                canonical.Children.Add(new ScaleTransform(200, 200));
                return big;

            case Content.Skewed:
                var skewed = new RectShape();
                skewed.Width.Value = 100;
                skewed.Height.Value = 100;
                ((TransformGroup)skewed.Transform.Value!).Children.Add(new SkewTransform(35, 0));
                return skewed;

            case Content.Thin:
                var thin = new RectShape();
                thin.Width.Value = 300;
                thin.Height.Value = 2;
                return thin;

            case Content.LoneTranslate:
                var moved = new RectShape();
                moved.Width.Value = 200;
                moved.Height.Value = 100;
                moved.Transform.Value = new TranslateTransform(0, 130);
                return moved;

            default:
                var text = new TextBlock();
                text.Text.Value = "Beutl";
                return text;
        }
    }

    private static async Task<(EditViewModel Editor, PlayerView View, Window Window, Drawable Drawable)> OpenPreview(
        Content content)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("transform-handles");

        Drawable drawable = Create(content);
        await editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
            MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => drawable))],
            CancellationToken.None);
        editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());

        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        window.Show();
        HeadlessTestHelpers.Render();
        editor.Player.IsMoveMode.Value = true;
        await RenderPreview(editor);
        Assert.That(view.image.Bounds.Width, Is.GreaterThan(0));
        return (editor, view, window, drawable);
    }

    // Waits for a fresh preview frame, then for the overlay update the frame queues on the UI thread.
    private static async Task RenderPreview(EditViewModel editor)
    {
        await NewPreviewFrame.RenderAsync(editor.Player);
        HeadlessTestHelpers.Render();
    }

    private static Task<BtlRect> GetBoundary(EditViewModel editor, Drawable drawable)
        => RenderThread.Dispatcher.InvokeAsync(() => editor.Renderer.Value.GetBoundary(drawable)
            ?? throw new AssertionException("The drawable is not in the rendered frame."));

    // The box's corners in the preview image's coordinates, in the order the overlay draws them.
    internal static AvaPoint[] Corners(TransformHandlesOverlay overlay)
    {
        BtlRect bounds = overlay.LocalBounds;
        return [.. new[] { bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft }.Select(local =>
        {
            BtlPoint p = overlay.UserMatrix.Transform(local);
            return new AvaPoint(p.X * overlay.FrameScale, p.Y * overlay.FrameScale);
        })];
    }

    internal static AvaPoint Midpoint(AvaPoint a, AvaPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static AvaPoint ToWindow(PlayerView view, Window window, AvaPoint imagePoint)
        => view.image.TranslatePoint(imagePoint, window)!.Value;
}

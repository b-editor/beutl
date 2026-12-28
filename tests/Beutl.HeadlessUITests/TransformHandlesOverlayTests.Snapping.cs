using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using AvaVector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

public partial class TransformHandlesOverlayTests
{
    // Without Shift the box keeps its shape, and its corner stays as near the pointer as that allows.
    [AvaloniaTest]
    [TestCase(Content.ShadowedEllipse, 2, 60.0, 0.0)]
    [TestCase(Content.TurnedBlurredRect, 0, -30.0, -20.0)]
    [TestCase(Content.ScaledAfterTranslate, 1, 0.0, -40.0)]
    [TestCase(Content.Skewed, 2, 120.0, 0.0)]
    [TestCase(Content.Skewed, 3, -60.0, 40.0)]
    public async Task Dragging_a_corner_keeps_the_aspect_ratio(Content content, int grabbed, double dx, double dy)
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, _) = await OpenPreview(content);
        try
        {
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            AvaPoint[] before = Corners(overlay);
            int opposite = (grabbed + 2) % 4;
            Drag(view, window, before[grabbed], new AvaVector(dx, dy));
            await RenderPreview(editor);

            AvaPoint[] after = Corners(overlay);
            AvaVector diagonal = before[grabbed] - before[opposite];
            double expected = 1 + (((dx * diagonal.X) + (dy * diagonal.Y)) / diagonal.SquaredLength);
            Assert.Multiple(() =>
            {
                Assert.That(AvaPoint.Distance(after[0], after[1]) / AvaPoint.Distance(before[0], before[1]), Is.EqualTo(expected).Within(0.01), "width");
                Assert.That(AvaPoint.Distance(after[0], after[3]) / AvaPoint.Distance(before[0], before[3]), Is.EqualTo(expected).Within(0.01), "height");
                Assert.That(AvaPoint.Distance(after[opposite], before[opposite]), Is.LessThan(0.5), "opposite corner");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_a_corner_beyond_the_opposite_one_leaves_a_small_object_that_is_not_turned_over()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.ShadowedEllipse);
        try
        {
            AvaPoint[] before = Corners(view.transformHandlesOverlay);
            Drag(view, window, before[2], (before[0] - before[2]) * 1.5);
            await RenderPreview(editor);

            ScaleTransform scale = ((TransformGroup)drawable.Transform.Value!).Children.OfType<ScaleTransform>().Single();
            Assert.That((scale.ScaleX.Value, scale.ScaleY.Value), Is.EqualTo((1f, 1f)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_near_the_middle_stops_there_and_shows_the_lines_until_the_release()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.Text);
        try
        {
            using var feedback = new HapticFeedbackRecorder();
            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            TranslateTransform place = await MoveAway(editor, drawable, 40, -30);
            AvaPoint from = overlay.PivotImage;
            // 3 px from the middle in both directions.
            AvaPoint to = from + new AvaVector(-40 * overlay.FrameScale + 3, 30 * overlay.FrameScale - 3);

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseMove(ToWindow(view, window, to + new AvaVector(1, 1)), RawInputModifiers.LeftMouseButton);
            Assert.Multiple(() =>
            {
                Assert.That((place.X.Value, place.Y.Value), Is.EqualTo((0f, 0f)));
                Assert.That(overlay.SnapLines.X, Is.EqualTo(view.image.Bounds.Width / 2).Within(0.01));
                Assert.That(overlay.SnapLines.Y, Is.EqualTo(view.image.Bounds.Height / 2).Within(0.01));
                Assert.That(feedback.Pulses, Is.EqualTo(new[] { HapticFeedbackKind.Alignment }));
            });
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(TransformHandlesOverlayTests), "snap-to-the-middle");

            // The Command and the Ctrl key let it go where the pointer is.
            foreach (RawInputModifiers free in (RawInputModifiers[])[RawInputModifiers.Meta, RawInputModifiers.Control])
            {
                window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton | free);
                Assert.That(place.X.Value * overlay.FrameScale, Is.EqualTo(3).Within(0.01), free.ToString());
                Assert.That(place.Y.Value * overlay.FrameScale, Is.EqualTo(-3).Within(0.01), free.ToString());
                Assert.That(overlay.SnapLines, Is.EqualTo((default(double?), default(double?))), free.ToString());
            }

            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            Assert.That(overlay.SnapLines.X, Is.Not.Null);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            Assert.That(overlay.SnapLines, Is.EqualTo((default(double?), default(double?))));

            editor.HistoryManager.Undo();
            Assert.That((place.X.Value, place.Y.Value), Is.EqualTo((40f, -30f)), "The whole drag is one step.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Dragging_stops_with_a_side_at_the_edge_of_the_frame_and_at_the_center_of_another_object()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.Thin);
        try
        {
            var other = new RectShape { Width = { Value = 60 }, Height = { Value = 40 } };
            ((TransformGroup)other.Transform.Value!).Children.Add(new TranslateTransform(0, 95));
            await editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(4), 1, new ElementSource.EngineObject(() => other))], CancellationToken.None);
            editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single(element => element.Objects.Contains(drawable)));
            await RenderPreview(editor);

            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            Assert.That(overlay.Drawable, Is.SameAs(drawable));
            AvaPoint left = Midpoint(Corners(overlay)[0], Corners(overlay)[3]);
            AvaPoint from = overlay.PivotImage;
            Drag(view, window, from, new AvaVector(-left.X + 4, (95 * overlay.FrameScale) - 4));
            await RenderPreview(editor);

            float width = editor.Scene.FrameSize.Value.Width;
            TranslateTransform place = ((TransformGroup)drawable.Transform.Value!).Children.OfType<TranslateTransform>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(place.X.Value, Is.EqualTo((300 - width) / 2).Within(0.001));
                Assert.That(place.Y.Value, Is.EqualTo(95).Within(0.001));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_click_that_is_not_quite_still_leaves_the_object_where_it_is()
    {
        TestGpu.RequireAnyDevice();
        (EditViewModel editor, PlayerView view, Window window, Drawable drawable) = await OpenPreview(Content.ScaledAndTurned);
        try
        {
            TranslateTransform place = await MoveAway(editor, drawable, 5, 5);
            int steps = editor.HistoryManager.UndoCount;
            AvaPoint from = Midpoint(view.transformHandlesOverlay.PivotImage, Corners(view.transformHandlesOverlay)[0]);
            Drag(view, window, from, new AvaVector(2, 2));

            Assert.That((place.X.Value, place.Y.Value, editor.HistoryManager.UndoCount), Is.EqualTo((5f, 5f, steps)));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<TranslateTransform> MoveAway(EditViewModel editor, Drawable drawable, float x, float y)
    {
        TranslateTransform place = CanonicalTransformLayout.Ensure(drawable, Composition.CompositionContext.Default).Translate;
        (place.X.Value, place.Y.Value) = (x, y);
        editor.HistoryManager.Commit();
        await RenderPreview(editor);
        return place;
    }

    private static void Drag(PlayerView view, Window window, AvaPoint from, AvaVector by)
    {
        window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
        window.MouseMove(ToWindow(view, window, from + by), RawInputModifiers.LeftMouseButton);
        window.MouseUp(ToWindow(view, window, from + by), MouseButton.Left);
    }
}

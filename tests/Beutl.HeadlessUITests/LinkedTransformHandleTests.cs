using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;

namespace Beutl.HeadlessUITests;

// Dragging the preview handles follows the property a transform axis links to.
[TestFixture]
[NonParallelizable]
public sealed class LinkedTransformHandleTests
{
    [AvaloniaTest]
    public async Task A_body_drag_with_a_linked_x_moves_the_followed_elements_x()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, source, target, sourceElement, targetElement, sourceTranslate, targetTranslate,
            sourceRotation, targetRotation, sourceScale) = host;
        string link = PropertyPaths.GetPropertyCode(targetTranslate, targetTranslate.X);
        sourceTranslate.X.Expression = new StringExpression<float>(link);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);
        int beforeUndo = editor.HistoryManager.UndoCount;

        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        AvaPoint[] before = Corners(overlay);
        AvaPoint from = Midpoint(overlay.PivotImage, before[0]);
        AvaPoint to = from + new Avalonia.Vector(40, 0);
        Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.None));
        (float expectedDeltaX, _) = LocalDelta(overlay, from, to);

        Drag(view, window, from, to);
        await RenderPreviewAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(targetTranslate.X.Value, Is.EqualTo(expectedDeltaX).Within(0.5));
            Assert.That(sourceTranslate.X.Value, Is.EqualTo(0f), "The source keeps its stored value.");
            Assert.That(sourceTranslate.X.Expression?.ExpressionString, Is.EqualTo(link));
            Assert.That(sourceTranslate.X.Evaluate(new EvaluationContext(MediaTime.Zero)),
                Is.EqualTo(targetTranslate.X.Value));
            Assert.That(targetTranslate.Y.Value, Is.EqualTo(400f));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(targetTranslate.X.Value, Is.EqualTo(0f));
    }

    [AvaloniaTest]
    public async Task A_rotation_drag_with_a_linked_rotation_moves_the_followed_elements_rotation()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, _, _, _, _, _, _, sourceRotation, targetRotation, _) = host;
        string link = PropertyPaths.GetPropertyCode(targetRotation, targetRotation.Rotation);
        sourceRotation.Rotation.Expression = new StringExpression<float>(link);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);

        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        AvaPoint pivot = overlay.PivotImage;
        AvaPoint corner = Corners(overlay)[0];
        Avalonia.Vector radial = corner - pivot;
        AvaPoint start = corner + radial / radial.Length * 12;
        Assert.That(overlay.HitTest(start), Is.EqualTo(TransformHandlesOverlay.HandleKind.Rotate));
        double radians = 20 * Math.PI / 180;
        Avalonia.Vector v = start - pivot;
        AvaPoint end = pivot + new Avalonia.Vector(
            v.X * Math.Cos(radians) - v.Y * Math.Sin(radians),
            v.X * Math.Sin(radians) + v.Y * Math.Cos(radians));

        Drag(view, window, start, end);
        await RenderPreviewAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(targetRotation.Rotation.Value, Is.EqualTo(20).Within(0.5));
            Assert.That(sourceRotation.Rotation.Value, Is.EqualTo(0f), "The source keeps its stored value.");
            Assert.That(sourceRotation.Rotation.Expression?.ExpressionString, Is.EqualTo(link));
            Assert.That(sourceRotation.Rotation.Evaluate(new EvaluationContext(MediaTime.Zero)),
                Is.EqualTo(targetRotation.Rotation.Value));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(targetRotation.Rotation.Value, Is.EqualTo(0f));
    }

    [AvaloniaTest]
    public async Task A_locked_followed_element_stays_as_it_is_and_the_notice_shows()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, _, _, _, targetElement, _, targetTranslate, _, _, _) = host;
        string link = PropertyPaths.GetPropertyCode(targetTranslate, targetTranslate.X);
        host.SourceTranslate.X.Expression = new StringExpression<float>(link);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);

        targetElement.IsLocked.Value = true;
        HeadlessTestHelpers.Settle();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        AvaPoint from = Midpoint(overlay.PivotImage, Corners(overlay)[0]);
        AvaPoint to = from + new Avalonia.Vector(40, 0);

        Drag(view, window, from, to);
        await RenderPreviewAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(targetTranslate.X.Value, Is.EqualTo(0f));
            Assert.That(host.SourceTranslate.X.Expression?.ExpressionString, Is.EqualTo(link));
            Assert.That(
                notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked) }));
        });
    }

    // A link leads nowhere once the element it followed is deleted, or where it goes round to itself. A drag writes the
    // other values of the transform as it does without the link, and leaves that one as it was.
    [AvaloniaTest]
    public async Task A_drag_leaves_a_value_whose_link_leads_nowhere_and_writes_the_others()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, _, target, _, targetElement, translate, _, rotation, _, scale) = host;
        string deleted = PropertyPaths.GetPropertyCode(target, target.Width);
        editor.Scene.RemoveChild(targetElement);
        editor.HistoryManager.Commit("delete the linked element");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);

        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        IExpressionProperty<float>[] values = [translate.X, translate.Y, scale.ScaleX, scale.ScaleY, rotation.Rotation];
        (string Name, int Linked, TransformHandlesOverlay.HandleKind Kind)[] cases =
        [
            ("X of a move", 0, TransformHandlesOverlay.HandleKind.None),
            ("Y of a move", 1, TransformHandlesOverlay.HandleKind.None),
            ("scale X of a corner", 2, TransformHandlesOverlay.HandleKind.BottomRight),
            ("scale Y of a corner", 3, TransformHandlesOverlay.HandleKind.BottomRight),
            ("the rotation of a turn", 4, TransformHandlesOverlay.HandleKind.Rotate),
        ];
        foreach ((string name, int linked, TransformHandlesOverlay.HandleKind kind) in cases)
        {
            float[] start = Read();
            await DragHandleAsync(kind, name);
            float[] free = Read();
            Assert.That(free[linked], Is.Not.EqualTo(start[linked]), $"{name}: the drag writes it without the link");
            editor.HistoryManager.Undo();
            // A deleted element gives 0, which would hide a scaled object and its handles. A scale that follows itself gives
            // its default, 100.
            string link = kind == TransformHandlesOverlay.HandleKind.BottomRight
                ? PropertyPaths.GetPropertyCode(scale, values[linked])
                : deleted;
            values[linked].Expression = new StringExpression<float>(link);
            editor.HistoryManager.Commit("link");
            HeadlessTestHelpers.Settle();
            await RenderPreviewAsync(editor);
            int count = editor.HistoryManager.UndoCount;
            AvaPoint opposite = Corners(overlay)[0];

            await DragHandleAsync(kind, name);

            float[] after = Read();
            // A turn writes the rotation alone.
            int entries = kind == TransformHandlesOverlay.HandleKind.Rotate ? 0 : 1;
            Assert.Multiple(() =>
            {
                Assert.That(after[linked], Is.EqualTo(start[linked]), name);
                Assert.That(values[linked].Expression?.ExpressionString, Is.EqualTo(link), name);
                for (int i = 0; i < values.Length; i++)
                {
                    // How far a corner moves the object, to keep the opposite one, depends on both scales.
                    if (i == linked || (kind == TransformHandlesOverlay.HandleKind.BottomRight && i < 2)) continue;
                    Assert.That(after[i], Is.EqualTo(free[i]).Within(0.001), $"{name}, value {i}");
                }

                if (kind == TransformHandlesOverlay.HandleKind.BottomRight)
                {
                    Assert.That(Avalonia.Point.Distance(Corners(overlay)[0], opposite), Is.LessThan(0.5),
                        $"{name}: the opposite corner stays");
                }

                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(count + entries), name);
            });
            for (int i = 0; i < entries; i++) editor.HistoryManager.Undo();
            Assert.That(Read(), Is.EqualTo(start), $"{name}: undo gives it back");
            editor.HistoryManager.Undo();
            Assert.That(values[linked].Expression, Is.Null, name);
            HeadlessTestHelpers.Settle();
            await RenderPreviewAsync(editor);
        }

        float[] Read() => [.. values.Select(value => value.Value)];

        async Task DragHandleAsync(TransformHandlesOverlay.HandleKind kind, string name)
        {
            AvaPoint pivot = overlay.PivotImage;
            AvaPoint[] corners = Corners(overlay);
            Avalonia.Vector radial = corners[0] - pivot;
            AvaPoint from = kind switch
            {
                TransformHandlesOverlay.HandleKind.None => Midpoint(pivot, corners[0]),
                TransformHandlesOverlay.HandleKind.BottomRight => corners[2],
                _ => corners[0] + radial / radial.Length * 12,
            };
            Assert.That(overlay.HitTest(from), Is.EqualTo(kind), name);
            double radians = 20 * Math.PI / 180;
            Avalonia.Vector arm = from - pivot;
            AvaPoint to = kind == TransformHandlesOverlay.HandleKind.Rotate
                ? pivot + new Avalonia.Vector(
                    arm.X * Math.Cos(radians) - arm.Y * Math.Sin(radians),
                    arm.X * Math.Sin(radians) + arm.Y * Math.Cos(radians))
                : from + new Avalonia.Vector(40, 25);
            Drag(view, window, from, to);
            await RenderPreviewAsync(editor);
        }
    }

    [AvaloniaTest]
    public async Task ScaleX_and_scaleY_linked_to_one_property_change_it_once_when_an_edge_is_dragged()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, _, target, _, _, _, _, _, _, sourceScale) = host;
        string link = PropertyPaths.GetPropertyCode(target, target.Width);
        sourceScale.ScaleX.Expression = new StringExpression<float>(link);
        sourceScale.ScaleY.Expression = new StringExpression<float>(link);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);

        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        AvaPoint[] before = Corners(overlay);
        Avalonia.Vector across = before[1] - before[0];
        AvaPoint from = Midpoint(before[1], before[2]);
        AvaPoint to = from + across / across.Length * 30;
        Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.Right));

        Drag(view, window, from, to);
        await RenderPreviewAsync(editor);

        Assert.Multiple(() =>
        {
            Assert.That(target.Width.Value, Is.GreaterThan(105f),
                "The changed axis is written once, not overwritten by the unchanged other axis.");
            Assert.That(sourceScale.ScaleX.Value, Is.EqualTo(100f));
            Assert.That(sourceScale.ScaleY.Value, Is.EqualTo(100f));
            Assert.That(sourceScale.ScaleX.Expression?.ExpressionString, Is.EqualTo(link));
            Assert.That(sourceScale.ScaleY.Expression?.ExpressionString, Is.EqualTo(link));
            Assert.That(sourceScale.ScaleX.Evaluate(new EvaluationContext(MediaTime.Zero)),
                Is.EqualTo(target.Width.Value));
            Assert.That(sourceScale.ScaleY.Evaluate(new EvaluationContext(MediaTime.Zero)),
                Is.EqualTo(target.Width.Value));
        });
    }

    [AvaloniaTest]
    public async Task Translate_x_and_y_linked_to_one_property_change_it_once_when_the_body_is_dragged()
    {
        using PreviewHost host = await PreviewHost.OpenAsync();
        var (editor, view, window, _, target, _, _, sourceTranslate, _, _, _, _) = host;
        string link = PropertyPaths.GetPropertyCode(target, target.Width);
        float start = target.Width.Value;
        sourceTranslate.X.Expression = new StringExpression<float>(link);
        sourceTranslate.Y.Expression = new StringExpression<float>(link);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        await RenderPreviewAsync(editor);

        TransformHandlesOverlay overlay = view.transformHandlesOverlay;
        AvaPoint from = Midpoint(overlay.PivotImage, Corners(overlay)[0]);
        AvaPoint to = from + new Avalonia.Vector(40, 0);
        Assert.That(overlay.HitTest(from), Is.EqualTo(TransformHandlesOverlay.HandleKind.None));
        (float expectedDelta, _) = LocalDelta(overlay, from, to);

        Drag(view, window, from, to);
        await RenderPreviewAsync(editor);

        Assert.That(target.Width.Value, Is.EqualTo(start + expectedDelta).Within(0.5),
            "The axis that does not move leaves the change of the other.");
    }

    [AvaloniaTest]
    public async Task A_bound_editing_handle_with_a_linked_property_moves_the_followed_property()
    {
        TestGpu.RequireAnyDevice();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("linked-editing-handle");
        var sourceEffect = new EditingHandleTestEffect { Bound = true };
        var targetEffect = new EditingHandleTestEffect();
        var shape = new RectShape { Width = { Value = 180 }, Height = { Value = 120 } };
        ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(sourceEffect);
        ((FilterEffectGroup)shape.FilterEffect.Value!).Children.Add(targetEffect);
        string link = PropertyPaths.GetPropertyCode(targetEffect, targetEffect.Position);
        sourceEffect.Position.Expression = new StringExpression<BtlPoint>(link);
        await editor.GetRequiredService<IElementAdder>().AddAsync(
            [new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => shape))],
            CancellationToken.None);
        editor.GetRequiredService<IEditorSelection>().Select(sourceEffect);
        editor.HistoryManager.Commit("test setup");
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 900, Height = 560 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            await RenderPreviewAsync(editor);

            TransformHandlesOverlay overlay = view.transformHandlesOverlay;
            BtlPoint before = sourceEffect.Position.Value;
            BtlPoint targetBefore = targetEffect.Position.Value;
            AvaPoint from = EditingHandlePosition(view, before);
            AvaPoint to = from + new Avalonia.Vector(32, 19);
            Assert.That(overlay.HitTestEditingHandle(from)?.Provider, Is.SameAs(sourceEffect));
            AvaPoint targetFrame = overlay.Viewport!.ToFrame(to);
            BtlPoint expected = overlay.UserMatrix.Invert().Transform(
                new BtlPoint((float)targetFrame.X, (float)targetFrame.Y));

            window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
            window.MouseMove(ToWindow(view, window, Midpoint(from, to)), RawInputModifiers.LeftMouseButton);
            window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
            window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
            await RenderPreviewAsync(editor);

            Assert.Multiple(() =>
            {
                Assert.That(targetEffect.Position.Value.X, Is.EqualTo(expected.X).Within(0.01));
                Assert.That(targetEffect.Position.Value.Y, Is.EqualTo(expected.Y).Within(0.01));
                Assert.That(targetEffect.Position.Value, Is.Not.EqualTo(targetBefore));
                Assert.That(sourceEffect.Position.Value, Is.EqualTo(before), "The source keeps its stored value.");
                Assert.That(sourceEffect.Position.Expression?.ExpressionString, Is.EqualTo(link));
            });
            editor.HistoryManager.Undo();
            Assert.That(targetEffect.Position.Value, Is.EqualTo(targetBefore));
        }
        finally
        {
            window.Close();
        }
    }

    private static AvaPoint EditingHandlePosition(PlayerView view, BtlPoint local)
    {
        BtlPoint frame = view.transformHandlesOverlay.UserMatrix.Transform(local);
        return view.transformHandlesOverlay.Viewport!.ToPreview(new AvaPoint(frame.X, frame.Y));
    }

    private static void Drag(PlayerView view, Window window, AvaPoint from, AvaPoint to)
    {
        window.MouseDown(ToWindow(view, window, from), MouseButton.Left);
        window.MouseMove(ToWindow(view, window, Midpoint(from, to)), RawInputModifiers.LeftMouseButton);
        window.MouseMove(ToWindow(view, window, to), RawInputModifiers.LeftMouseButton);
        window.MouseUp(ToWindow(view, window, to), MouseButton.Left);
        HeadlessTestHelpers.Render();
    }

    private static (float X, float Y) LocalDelta(TransformHandlesOverlay overlay, AvaPoint from, AvaPoint to)
    {
        AvaPoint fromFrame = overlay.Viewport!.ToFrame(from);
        AvaPoint toFrame = overlay.Viewport.ToFrame(to);
        BtlPoint start = overlay.UserMatrix.Invert().Transform(new BtlPoint((float)fromFrame.X, (float)fromFrame.Y));
        BtlPoint end = overlay.UserMatrix.Invert().Transform(new BtlPoint((float)toFrame.X, (float)toFrame.Y));
        return (end.X - start.X, end.Y - start.Y);
    }

    private static AvaPoint[] Corners(TransformHandlesOverlay overlay)
    {
        BtlRect bounds = overlay.LocalBounds;
        return [.. new[] { bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft }.Select(local =>
        {
            BtlPoint p = overlay.UserMatrix.Transform(local);
            return new AvaPoint(p.X * overlay.FrameScale, p.Y * overlay.FrameScale);
        })];
    }

    private static AvaPoint Midpoint(AvaPoint a, AvaPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static AvaPoint ToWindow(PlayerView view, Window window, AvaPoint imagePoint)
        => view.image.TranslatePoint(imagePoint, window)!.Value;

    private static async Task RenderPreviewAsync(EditViewModel editor)
    {
        await NewPreviewFrame.RenderAsync(editor.Player);
        HeadlessTestHelpers.Render();
    }

    private sealed class PreviewHost : IDisposable
    {
        public PreviewHost(
            Project project, Window window, EditViewModel editor, PlayerView view,
            RectShape source, RectShape target, Element sourceElement, Element targetElement,
            TranslateTransform sourceTranslate, TranslateTransform targetTranslate,
            RotationTransform sourceRotation, RotationTransform targetRotation, ScaleTransform sourceScale)
        {
            Project = project;
            Window = window;
            Editor = editor;
            View = view;
            Source = source;
            Target = target;
            SourceElement = sourceElement;
            TargetElement = targetElement;
            SourceTranslate = sourceTranslate;
            TargetTranslate = targetTranslate;
            SourceRotation = sourceRotation;
            TargetRotation = targetRotation;
            SourceScale = sourceScale;
        }

        public Project Project { get; }
        public Window Window { get; }
        public EditViewModel Editor { get; }
        public PlayerView View { get; }
        public RectShape Source { get; }
        public RectShape Target { get; }
        public Element SourceElement { get; }
        public Element TargetElement { get; }
        public TranslateTransform SourceTranslate { get; }
        public TranslateTransform TargetTranslate { get; }
        public RotationTransform SourceRotation { get; }
        public RotationTransform TargetRotation { get; }
        public ScaleTransform SourceScale { get; }

        public static async Task<PreviewHost> OpenAsync()
        {
            TestGpu.RequireAnyDevice();
            (Project project, Scene scene, EditViewModel editor) =
                await TestShell.OpenNewSceneAsync("linked-transform-handles", duration: MediaTime.FromSeconds(4));
            var source = new RectShape { Width = { Value = 200 }, Height = { Value = 100 } };
            var target = new RectShape { Width = { Value = 200 }, Height = { Value = 100 } };
            (TranslateTransform sourceTranslate, RotationTransform sourceRotation, ScaleTransform sourceScale) =
                AddCanonical(source);
            (TranslateTransform targetTranslate, RotationTransform targetRotation, _) = AddCanonical(target);
            targetTranslate.Y.Value = 400;
            ElementAddResult sourceResult = await TestShell.AddElementAsync(
                editor, () => source, MediaTime.Zero, MediaTime.FromSeconds(4), layer: 1);
            ElementAddResult targetResult = await TestShell.AddElementAsync(
                editor, () => target, MediaTime.Zero, MediaTime.FromSeconds(4), layer: 2);
            Element sourceElement = sourceResult.Elements.Single();
            Element targetElement = targetResult.Elements.Single();
            editor.GetRequiredService<IEditorSelection>().Select(sourceElement);
            var view = new PlayerView { DataContext = editor.Player };
            var window = new Window { Content = view, Width = 900, Height = 640 };
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            await RenderPreviewAsync(editor);
            HeadlessTestHelpers.Render(3);
            Assert.That(view.image.Bounds.Width, Is.GreaterThan(0));
            return new PreviewHost(
                project, window, editor, view, source, target, sourceElement, targetElement,
                sourceTranslate, targetTranslate, sourceRotation, targetRotation, sourceScale);
        }

        public void Dispose()
        {
            Window.Close();
        }

        private static (TranslateTransform Translate, RotationTransform Rotation, ScaleTransform Scale) AddCanonical(
            Drawable drawable)
        {
            var group = (TransformGroup)drawable.Transform.Value!;
            var translate = new TranslateTransform();
            var rotation = new RotationTransform();
            var scale = new ScaleTransform();
            group.Children.Add(translate);
            group.Children.Add(rotation);
            group.Children.Add(scale);
            return (translate, rotation, scale);
        }

        public void Deconstruct(
            out EditViewModel editor, out PlayerView view, out Window window,
            out RectShape source, out RectShape target, out Element sourceElement, out Element targetElement,
            out TranslateTransform sourceTranslate, out TranslateTransform targetTranslate,
            out RotationTransform sourceRotation, out RotationTransform targetRotation, out ScaleTransform sourceScale)
        {
            editor = Editor;
            view = View;
            window = Window;
            source = Source;
            target = Target;
            sourceElement = SourceElement;
            targetElement = TargetElement;
            sourceTranslate = SourceTranslate;
            targetTranslate = TargetTranslate;
            sourceRotation = SourceRotation;
            targetRotation = TargetRotation;
            sourceScale = SourceScale;
        }
    }
}

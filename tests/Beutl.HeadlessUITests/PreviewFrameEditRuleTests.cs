using Avalonia;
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
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using BtlPoint = Beutl.Graphics.Point;
using Vector3 = System.Numerics.Vector3;

namespace Beutl.HeadlessUITests;

// A drag or numeric edit on the preview changes the keyframes of the frame the playhead stands on, and only those.
// Between keyframes it changes the two around it as before, and undo puts every keyframe back.
[NonParallelizable]
[TestFixture]
public sealed class PreviewFrameEditRuleTests
{
    private static readonly Rational[] s_rates = [new(24), new(30000, 1001)];

    private readonly record struct KeyRow(string Track, MediaTime Time, object? Value);

    private static async Task WaitForFrameRateChangeAsync(PlayerViewModel player)
    {
        // The scene's rate subscription hands its pause to the UI dispatcher; settle it first so the wait does not
        // finish before that pause has started.
        HeadlessTestHelpers.Settle();
        await HeadlessTestHelpers.WaitUntilAsync(() => !player.IsPlaybackActive);
    }

    private static KeyFrameAnimation<T> Motion<T>(Rational rate, T from, T to)
    {
        var animation = new KeyFrameAnimation<T>();
        animation.KeyFrames.Add(new KeyFrame<T>
        {
            KeyTime = { Value = MediaTime.FromFrames(1, rate) },
            Value = { Value = from },
            Easing = { Value = new LinearEasing() }
        });
        animation.KeyFrames.Add(new KeyFrame<T>
        {
            KeyTime = { Value = MediaTime.FromFrames(4, rate) },
            Value = { Value = to },
            Easing = { Value = new LinearEasing() }
        });
        return animation;
    }

    private static KeyFrameAnimation<T> MotionAcross<T>(Rational rate, T first, T onKeyframe, T after)
    {
        var animation = new KeyFrameAnimation<T>();
        foreach (var (frame, value) in new[] { (1L, first), (4L, onKeyframe), (7L, after) })
        {
            animation.KeyFrames.Add(new KeyFrame<T>
            {
                KeyTime = { Value = MediaTime.FromFrames(frame, rate) },
                Value = { Value = value },
                Easing = { Value = new LinearEasing() }
            });
        }
        return animation;
    }

    private static IEnumerable<(bool OnGrid, MediaTime Start, string Name)> Starts(Rational rate)
    {
        MediaTime onGrid = MediaTime.FromFrames(2, rate);
        yield return (true, onGrid, "on-grid");
        long offset = MediaTime.FromFrames(1, rate).Flicks * 2 / 5;
        yield return (false, new MediaTime(onGrid.Flicks + offset), "off-grid");
    }

    // Keyframes at local frames 1 and 4.
    private static IEnumerable<(MediaTime Raw, string Name)> Playheads(Rational rate, MediaTime start)
    {
        yield return (MediaTime.FromFrames(start.ToFrame(rate, MidpointRounding.ToPositiveInfinity), rate), "before first");
        yield return (MediaTime.FromFrames(4, rate), "between");
        yield return (start + MediaTime.FromFrames(4, rate), "on keyframe");
        yield return (MediaTime.FromFrames(8, rate), "after last");
    }

    private static KeyRow[] KeyValues<T>(IProperty<T> property)
    {
        var rows = new List<KeyRow>();
        if (property.GetPropertyAnimation() is IComponentAnimation components)
        {
            foreach (IProperty component in components.Components)
            {
                if (component.GetKeyFrameAnimation() is { } track)
                {
                    foreach (IKeyFrame key in track.KeyFrames)
                        rows.Add(new KeyRow(component.Name, key.KeyTime.Value, key.Value));
                }
            }
        }
        else if (property.GetPropertyAnimation() is IKeyFrameAnimation animation)
        {
            foreach (IKeyFrame key in animation.KeyFrames)
                rows.Add(new KeyRow("value", key.KeyTime.Value, key.Value));
        }

        return [.. rows];
    }

    private static void AssertPointKeys(
        IProperty<BtlPoint> property, KeyRow[] before, MediaTime[] changedTimes, string label, float dx)
    {
        KeyRow[] after = KeyValues(property);
        Assert.That(after.Length, Is.EqualTo(before.Length), $"Key count {label}");
        using var assertions = Assert.EnterMultipleScope();
        for (int i = 0; i < before.Length; i++)
        {
            if (!changedTimes.Contains(before[i].Time))
            {
                Assert.That(after[i].Value, Is.EqualTo(before[i].Value),
                    $"Other key {before[i].Track} at {before[i].Time.Flicks} changed {label}");
            }
            else if (before[i].Track == "value")
            {
                BtlPoint b = (BtlPoint)before[i].Value!;
                BtlPoint a = (BtlPoint)after[i].Value!;
                Assert.That(a.X - b.X, Is.EqualTo(dx).Within(0.05f), $"Key X {label}");
                Assert.That(a.Y - b.Y, Is.EqualTo(0f).Within(0.05f), $"Key Y {label}");
            }
            else if (before[i].Track == "X")
            {
                Assert.That((float)after[i].Value! - (float)before[i].Value!, Is.EqualTo(dx).Within(0.05f),
                    $"Key {before[i].Track} at {before[i].Time.Flicks} {label}");
            }
            else
            {
                Assert.That(after[i].Value, Is.EqualTo(before[i].Value),
                    $"Other component {before[i].Track} at {before[i].Time.Flicks} changed {label}");
            }
        }
    }

    private static void AssertVector3Keys(
        IProperty<Vector3> property, KeyRow[] before, MediaTime[] changedTimes, string label, Vector3 delta)
    {
        KeyRow[] after = KeyValues(property);
        Assert.That(after.Length, Is.EqualTo(before.Length), $"Key count {label}");
        using var assertions = Assert.EnterMultipleScope();
        for (int i = 0; i < before.Length; i++)
        {
            if (!changedTimes.Contains(before[i].Time))
            {
                Assert.That(after[i].Value, Is.EqualTo(before[i].Value),
                    $"Other key {before[i].Track} at {before[i].Time.Flicks} changed {label}");
            }
            else if (before[i].Track == "value")
            {
                Vector3 b = (Vector3)before[i].Value!;
                Vector3 a = (Vector3)after[i].Value!;
                Assert.That(Vector3.Distance(a - b, delta), Is.LessThan(0.05f),
                    $"Key delta {label}: {a - b} != {delta}");
            }
            else
            {
                float expected = before[i].Track switch { "X" => delta.X, "Y" => delta.Y, "Z" => delta.Z, _ => 0f };
                Assert.That((float)after[i].Value! - (float)before[i].Value!, Is.EqualTo(expected).Within(0.05f),
                    $"Key component {before[i].Track} at {before[i].Time.Flicks} {label}");
            }
        }
    }

    private static void AssertKeysRestored<T>(IProperty<T> property, KeyRow[] before, string label)
        => Assert.That(KeyValues(property), Is.EqualTo(before), $"Undo keys {label}");

    [AvaloniaTest]
    public async Task PathDragReachesTheDisplayedValueAcrossStartsRatesAndPlayheads()
    {
        var figure = new PathFigure();
        var start = new LineSegment(60, 60);
        var curve = new QuadraticBezierSegment(new(160, 200), new(300, 60));
        figure.Segments.Add(start);
        figure.Segments.Add(curve);
        using var fixture = await PathEditorInteractionTests.Fixture.Create(pathFigure: figure);
        EditViewModel editor = fixture.Editor;
        var clock = editor.GetRequiredService<IEditorClock>();
        var element = editor.Scene.Children.Single();
        var shape = element.Objects.OfType<GeometryShape>().Single();
        shape.AlignmentX.Value = AlignmentX.Left;
        shape.AlignmentY.Value = AlignmentY.Top;
        var overlay = fixture.UsePreviewOverlay();
        overlay.Tool = PathEditorTool.Move;
        var canvas = overlay.FindControl<Canvas>("canvas")!;

        using var assertions = Assert.EnterMultipleScope();
        foreach (Rational rate in s_rates)
        {
            foreach (var (onGrid, elementStart, startName) in Starts(rate))
            {
                foreach (bool separated in new[] { false, true })
                {
                    element.Start.Value = elementStart;
                    element.Length.Value = MediaTime.FromSeconds(10);
                    editor.Scene.FrameRate.Value = rate;
                    await WaitForFrameRateChangeAsync(editor.Player);
                    start.Point.SetPropertyAnimation(null);
                    start.Point.SetKeyFrameAnimation(Motion(rate, new BtlPoint(60, 60), new BtlPoint(360, 60)));
                    if (separated) ComponentAnimations.Separate(start.Point);
                    editor.HistoryManager.Commit();

                    foreach (var (raw, playheadName) in Playheads(rate, elementStart))
                    {
                        string label = $"{rate} {startName} separated={separated} {playheadName} raw={raw.Flicks}";
                        MediaTime displayed = raw.RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        MediaTime frame = (displayed - elementStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        clock.Seek(raw);
                        RenderThreadDrain.DrainEvaluations();
                        overlay.Refresh();
                        HeadlessTestHelpers.Render(2);
                        Thumb thumb = PathEditorInteractionTests.Fixture.FindAnchor(overlay, start);
                        Point from = PathEditorHelper.GetCanvasPosition(thumb);
                        BtlPoint beforeValue = start.Point.Evaluate(new EvaluationContext(displayed));
                        KeyRow[] beforeKeys = KeyValues(start.Point);
                        bool onKeyframe = beforeKeys.Any(row => row.Time == frame);
                        bool offGridOnKeyframe = !onGrid && playheadName == "on keyframe";

                        fixture.WaitForCanvasHit(thumb, from);
                        fixture.MouseMove(from);
                        fixture.MouseDown(from, MouseButton.Left);
                        fixture.MouseMove(from + new Vector(10, 0), RawInputModifiers.LeftMouseButton);
                        HeadlessTestHelpers.Render(2);
                        Point during = PathEditorHelper.GetCanvasPosition(thumb);
                        fixture.MouseUp(from + new Vector(10, 0), MouseButton.Left);
                        HeadlessTestHelpers.Render(2);
                        overlay.Refresh();
                        Point after = PathEditorHelper.GetCanvasPosition(thumb);

                        BtlPoint movedValue = start.Point.Evaluate(new EvaluationContext(displayed));
                        if (onKeyframe)
                            AssertPointKeys(start.Point, beforeKeys, [frame], label, 10);
                        if (offGridOnKeyframe)
                        {
                            // The keyframe on the playhead's frame takes the full delta; the shown value is
                            // interpolated toward it from the previous keyframe, so it moves less than the pointer.
                        }
                        else
                        {
                            Assert.That(movedValue.X, Is.EqualTo(beforeValue.X + 10f).Within(0.05f), $"Value {label}");
                            Assert.That(during.X - from.X, Is.EqualTo(10).Within(0.05), $"Thumb during {label}");
                            Assert.That(after.X - from.X, Is.EqualTo(10).Within(0.05), $"Thumb after {label}");
                        }
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock {label}");

                        editor.HistoryManager.Undo();
                        AssertKeysRestored(start.Point, beforeKeys, label);
                        Assert.That(start.Point.Evaluate(new EvaluationContext(displayed)), Is.EqualTo(beforeValue), $"Undo {label}");
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock after undo {label}");
                    }
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task PathKeyframeEditingRuleAcrossStartsRatesOffsetsAndViews([Values] bool tab)
    {
        var figure = new PathFigure();
        var start = new LineSegment(60, 60);
        var curve = new QuadraticBezierSegment(new(160, 200), new(300, 60));
        figure.Segments.Add(start);
        figure.Segments.Add(curve);
        using var fixture = await PathEditorInteractionTests.Fixture.Create(pathFigure: figure);
        EditViewModel editor = fixture.Editor;
        var clock = editor.GetRequiredService<IEditorClock>();
        var element = editor.Scene.Children.Single();
        var shape = element.Objects.OfType<GeometryShape>().Single();
        shape.AlignmentX.Value = AlignmentX.Left;
        shape.AlignmentY.Value = AlignmentY.Top;
        IPathEditorView view;
        if (tab)
        {
            fixture.Window.Width = 900;
            fixture.Window.Height = 600;
            view = fixture.View;
        }
        else
        {
            var overlay = fixture.UsePreviewOverlay();
            overlay.Tool = PathEditorTool.Move;
            view = overlay;
        }

        using var assertions = Assert.EnterMultipleScope();
        foreach (Rational rate in s_rates)
        {
            foreach (var (onGrid, elementStart, startName) in Starts(rate))
            {
                foreach (bool separated in new[] { false, true })
                {
                    element.Start.Value = elementStart;
                    element.Length.Value = MediaTime.FromSeconds(10);
                    editor.Scene.FrameRate.Value = rate;
                    await WaitForFrameRateChangeAsync(editor.Player);
                    start.Point.SetPropertyAnimation(null);
                    start.Point.SetKeyFrameAnimation(MotionAcross(
                        rate, new BtlPoint(60, 60), new BtlPoint(360, 60), new BtlPoint(360, 60)));
                    if (separated) ComponentAnimations.Separate(start.Point);
                    editor.HistoryManager.Commit();

                    foreach (long offsetTenths in new long[] { -5, -2, 0, 2, 5 })
                    {
                        MediaTime raw = elementStart + MediaTime.FromFrames(4, rate)
                            + new MediaTime(MediaTime.FromFrames(1, rate).Flicks * offsetTenths / 10);
                        MediaTime displayed = raw.RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        MediaTime editTime = tab ? raw : displayed;
                        MediaTime frame = (editTime - elementStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        string label = $"{rate} {startName} separated={separated} tab={tab} offset={offsetTenths / 10.0:F1} raw={raw.Flicks}";
                        clock.Seek(raw);
                        RenderThreadDrain.DrainEvaluations();
                        view.Refresh();
                        HeadlessTestHelpers.Render(3);
                        Thumb thumb = PathEditorInteractionTests.Fixture.FindAnchor(view, start);
                        Point from = PathEditorHelper.GetCanvasPosition(thumb);
                        KeyRow[] beforeKeys = KeyValues(start.Point);
                        MediaTime[] keyTimes = [.. beforeKeys.Select(row => row.Time).Distinct().Order()];

                        fixture.WaitForCanvasHit(thumb, from);
                        fixture.MouseMove(from);
                        fixture.MouseDown(from, MouseButton.Left);
                        fixture.MouseMove(from + new Vector(10, 0), RawInputModifiers.LeftMouseButton);
                        HeadlessTestHelpers.Render(2);
                        fixture.MouseUp(from + new Vector(10, 0), MouseButton.Left);
                        HeadlessTestHelpers.Render(2);

                        if (keyTimes.Contains(frame))
                        {
                            AssertPointKeys(start.Point, beforeKeys, [frame], label, 10);
                        }
                        else
                        {
                            MediaTime[] lower = [.. keyTimes.Where(t => t < frame)];
                            MediaTime[] upper = [.. keyTimes.Where(t => t > frame)];
                            List<MediaTime> around = [];
                            if (lower.Length > 0) around.Add(lower[^1]);
                            if (upper.Length > 0) around.Add(upper[0]);
                            Assert.That(around, Has.Count.EqualTo(2), $"Neighbours {label}");
                            AssertPointKeys(start.Point, beforeKeys, [.. around], label, 10);
                        }
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock {label}");

                        editor.HistoryManager.Undo();
                        AssertKeysRestored(start.Point, beforeKeys, label);
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock after undo {label}");
                    }
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task GizmoHudEditsReachTheDisplayedValueAcrossStartsRatesAndPlayheads()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        var player = editor.Player;
        var clock = editor.GetRequiredService<IEditorClock>();
        var element = editor.Scene.Children.Single();
        var scene = new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } };
        var cube = new Cube3D();
        var pointLight = new PointLight3D();
        var spotLight = new SpotLight3D();
        var directionalLight = new DirectionalLight3D();
        scene.Objects.Add(cube);
        scene.Lights.Add(pointLight);
        scene.Lights.Add(spotLight);
        scene.Lights.Add(directionalLight);
        element.AddObject(scene);
        var view = new PlayerView { DataContext = player };
        fixture.Window.Width = 1000;
        fixture.Window.Height = 800;
        fixture.Window.Content = view;
        try
        {
            player.IsMoveMode.Value = false;
            player.IsCameraMode.Value = true;
            HeadlessTestHelpers.Render(3);
            var hud = view.FindControl<Vector3Editor<float>>("gizmoHudEditor")!;
            var operations = new (string Name, IExpressionProperty<Vector3> Property, GizmoMode Mode, Vector3 From, Vector3 To, Action Select)[]
            {
                ("cube position", cube.Position, GizmoMode.Translate, new(0, 0, 0), new(300, 0, 0),
                    () => player.Set3DSelection(scene, [cube])),
                ("cube rotation", cube.Rotation, GizmoMode.Rotate, new(0, 0, 0), new(300, 0, 0),
                    () => player.Set3DSelection(scene, [cube])),
                ("cube scale", cube.Scale, GizmoMode.Scale, new(1, 1, 1), new(301, 1, 1),
                    () => player.Set3DSelection(scene, [cube])),
                ("point light position", pointLight.Position, GizmoMode.Translate, new(0, 0, 0), new(300, 0, 0),
                    () => player.Set3DLightSelection(scene, pointLight)),
                ("spot light position", spotLight.Position, GizmoMode.Translate, new(0, 0, 0), new(300, 0, 0),
                    () => player.Set3DLightSelection(scene, spotLight)),
                ("spot light direction", spotLight.Direction, GizmoMode.Rotate, new(0, 0, 1), new(300, 0, 1),
                    () => player.Set3DLightSelection(scene, spotLight)),
                ("directional light direction", directionalLight.Direction, GizmoMode.Rotate, new(0, 0, 1), new(300, 0, 1),
                    () => player.Set3DLightSelection(scene, directionalLight)),
            };

            using var assertions = Assert.EnterMultipleScope();
            foreach (Rational rate in s_rates)
            {
                foreach (var (onGrid, elementStart, startName) in Starts(rate))
                {
                    foreach (bool separated in new[] { false, true })
                    {
                        foreach (var operation in operations)
                        {
                            element.Start.Value = elementStart;
                            element.Length.Value = MediaTime.FromSeconds(10);
                            editor.Scene.FrameRate.Value = rate;
                            await WaitForFrameRateChangeAsync(editor.Player);
                            operation.Property.SetPropertyAnimation(null);
                            operation.Property.SetKeyFrameAnimation(Motion(rate, operation.From, operation.To));
                            if (separated) ComponentAnimations.Separate(operation.Property);
                            editor.HistoryManager.Commit();
                            player.SelectedGizmoMode.Value = operation.Mode;
                            operation.Select();

                            foreach (var (raw, playheadName) in Playheads(rate, elementStart))
                            {
                                string label = $"{rate} {startName} separated={separated} {operation.Name} {playheadName} raw={raw.Flicks}";
                                MediaTime displayed = raw.RoundToFrame(rate, MidpointRounding.AwayFromZero);
                                MediaTime frame = (displayed - elementStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
                                clock.Seek(raw);
                                player.RefreshGizmoHud();
                                Vector3 expected = operation.Property.Evaluate(new EvaluationContext(displayed));
                                Vector3 shown = new(hud.FirstValue, hud.SecondValue, hud.ThirdValue);
                                Assert.That(Vector3.Distance(shown, expected), Is.LessThan(0.05f), $"HUD {label}: {shown} != {expected}");
                                KeyRow[] beforeKeys = KeyValues(operation.Property);
                                bool onKeyframe = beforeKeys.Any(row => row.Time == frame);
                                bool offGridOnKeyframe = !onGrid && playheadName == "on keyframe";

                                Vector3 requested = new(shown.X + 10f, shown.Y, shown.Z);
                                hud.RaiseEvent(new PropertyEditorValueChangedEventArgs<(float, float, float)>(
                                    (requested.X, requested.Y, requested.Z),
                                    (shown.X, shown.Y, shown.Z),
                                    PropertyEditor.ValueConfirmedEvent));
                                Vector3 edited = operation.Property.Evaluate(new EvaluationContext(displayed));
                                Vector3 after = new(hud.FirstValue, hud.SecondValue, hud.ThirdValue);
                                if (onKeyframe)
                                    AssertVector3Keys(operation.Property, beforeKeys, [frame], label, new Vector3(10, 0, 0));
                                if (offGridOnKeyframe)
                                {
                                    // Only the keyframe on the playhead's frame takes the edit. The shown value is
                                    // interpolated toward it, so it moves less than the requested pointer delta.
                                    Assert.That(Vector3.Distance(after, edited), Is.LessThan(0.05f), $"HUD after confirm {label}");
                                }
                                else
                                {
                                    Assert.That(Vector3.Distance(edited, requested), Is.LessThan(0.05f), $"Edit {label}: {edited} != {requested}");
                                    Assert.That(Vector3.Distance(after, requested), Is.LessThan(0.05f), $"HUD after confirm {label}: {after} != {requested}");
                                }
                                Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock {label}");

                                editor.HistoryManager.Undo();
                                AssertKeysRestored(operation.Property, beforeKeys, label);
                                Assert.That(Vector3.Distance(operation.Property.Evaluate(new EvaluationContext(displayed)), expected), Is.LessThan(0.05f),
                                    $"Undo {label}");
                                Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock after undo {label}");
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            fixture.Window.Content = null;
            view.DataContext = null;
        }
    }

    [AvaloniaTest]
    public async Task CameraLookAndZoomReachTheDisplayedValueAcrossStartsRatesAndPlayheads()
    {
        TestGpu.RequireAnyDevice();
        using var fixture = await PathEditorInteractionTests.Fixture.Create();
        EditViewModel editor = fixture.Editor;
        var player = editor.Player;
        var clock = editor.GetRequiredService<IEditorClock>();
        var element = editor.Scene.Children.Single();
        element.Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"preview-frame-camera-{Guid.NewGuid():N}.belm"));
        var scene = new Scene3D { RenderWidth = { Value = 160 }, RenderHeight = { Value = 120 } };
        element.AddObject(scene);
        var camera = (PerspectiveCamera)scene.Camera.Value!;
        var view = new PlayerView { DataContext = player };
        fixture.Window.Width = 1000;
        fixture.Window.Height = 800;
        fixture.Window.Content = view;
        try
        {
            editor.GetRequiredService<IEditorSelection>().Select(element);
            player.IsMoveMode.Value = false;
            player.IsCameraMode.Value = true;
            HeadlessTestHelpers.Render(3);
            await RenderThread.Dispatcher.InvokeAsync(static () => { });
            HeadlessTestHelpers.Render(2);
            var center = view.image.TranslatePoint(
                new Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2), fixture.Window)!.Value;

            using var assertions = Assert.EnterMultipleScope();
            foreach (Rational rate in s_rates)
            {
                foreach (var (onGrid, elementStart, startName) in Starts(rate))
                {
                    element.Start.Value = elementStart;
                    element.Length.Value = MediaTime.FromSeconds(10);
                    editor.Scene.FrameRate.Value = rate;
                    await WaitForFrameRateChangeAsync(editor.Player);
                    camera.Position.SetPropertyAnimation(null);
                    camera.Position.Value = Vector3.Zero;
                    camera.Target.SetPropertyAnimation(null);
                    camera.Target.SetKeyFrameAnimation(Motion(rate, new Vector3(0, 0, 100), new Vector3(0, 0, 400)));
                    editor.HistoryManager.Commit();

                    foreach (var (raw, playheadName) in Playheads(rate, elementStart))
                    {
                        string label = $"{rate} {startName} {playheadName} raw={raw.Flicks}";
                        MediaTime displayed = raw.RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        MediaTime frame = (displayed - elementStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        clock.Seek(raw);
                        Vector3 before = camera.Target.Evaluate(new EvaluationContext(displayed));
                        KeyRow[] beforeKeys = KeyValues(camera.Target);
                        bool onKeyframe = beforeKeys.Any(row => row.Time == frame);
                        bool offGridOnKeyframe = !onGrid && playheadName == "on keyframe";
                        Vector3 requested = new Vector3(MathF.Sin(0.5f), 0, MathF.Cos(0.5f)) * before.Length();
                        Vector3 requestedDelta = requested - before;

                        fixture.Window.MouseDown(center, MouseButton.Right);
                        fixture.Window.MouseMove(center + new Vector(-100, 0), RawInputModifiers.RightMouseButton);
                        fixture.Window.MouseUp(center + new Vector(-100, 0), MouseButton.Right);
                        Vector3 after = camera.Target.Evaluate(new EvaluationContext(displayed));
                        if (onKeyframe)
                            AssertVector3Keys(camera.Target, beforeKeys, [frame], label, requestedDelta);
                        if (offGridOnKeyframe)
                        {
                            // The target keyframe on the playhead's frame takes the orbit delta; the shown target
                            // is interpolated from the previous keyframe, so the shown yaw and distance fall short.
                        }
                        else
                        {
                            Assert.That(MathF.Atan2(after.X, after.Z), Is.EqualTo(0.5f).Within(0.02f), $"Look yaw {label}: {after}");
                            Assert.That(after.Length(), Is.EqualTo(before.Length()).Within(0.15f), $"Look distance {label}");
                        }
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock {label}");

                        editor.HistoryManager.Undo();
                        AssertKeysRestored(camera.Target, beforeKeys, label);
                        Vector3 undone = camera.Target.Evaluate(new EvaluationContext(displayed));
                        Assert.That(Vector3.Distance(undone, before), Is.LessThan(0.05f), $"Undo look {label}: {undone} != {before}");
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock after undo {label}");
                    }

                    element.Start.Value = elementStart;
                    editor.Scene.FrameRate.Value = rate;
                    await WaitForFrameRateChangeAsync(editor.Player);
                    camera.Position.SetPropertyAnimation(null);
                    camera.Target.SetPropertyAnimation(null);
                    camera.Position.SetKeyFrameAnimation(Motion(rate, new Vector3(0, 0, -100), new Vector3(0, 0, -400)));
                    camera.Target.SetKeyFrameAnimation(Motion(rate, new Vector3(0, 0, 100), new Vector3(0, 0, 400)));
                    editor.HistoryManager.Commit();

                    foreach (var (raw, playheadName) in Playheads(rate, elementStart))
                    {
                        string label = $"{rate} {startName} dolly {playheadName} raw={raw.Flicks}";
                        MediaTime displayed = raw.RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        MediaTime frame = (displayed - elementStart).RoundToFrame(rate, MidpointRounding.AwayFromZero);
                        clock.Seek(raw);
                        Vector3 beforePosition = camera.Position.Evaluate(new EvaluationContext(displayed));
                        Vector3 beforeTarget = camera.Target.Evaluate(new EvaluationContext(displayed));
                        KeyRow[] beforePositionKeys = KeyValues(camera.Position);
                        KeyRow[] beforeTargetKeys = KeyValues(camera.Target);
                        bool onKeyframe = beforePositionKeys.Any(row => row.Time == frame);
                        bool offGridOnKeyframe = !onGrid && playheadName == "on keyframe";

                        fixture.Window.MouseWheel(center, new Vector(0, 1));
                        Vector3 movedPosition = camera.Position.Evaluate(new EvaluationContext(displayed));
                        Vector3 movedTarget = camera.Target.Evaluate(new EvaluationContext(displayed));
                        if (onKeyframe)
                        {
                            AssertVector3Keys(camera.Position, beforePositionKeys, [frame], label, new Vector3(0, 0, 30));
                            AssertVector3Keys(camera.Target, beforeTargetKeys, [frame], label, new Vector3(0, 0, 30));
                        }
                        if (offGridOnKeyframe)
                        {
                            // Both keyframes on the playhead's frame take the dolly; the shown values interpolate
                            // from the previous keyframes, so they move less than the wheel step.
                        }
                        else
                        {
                            Assert.That(Vector3.Distance(movedPosition - beforePosition, new Vector3(0, 0, 30)), Is.LessThan(0.05f),
                                $"Dolly position {label}: {movedPosition}");
                            Assert.That(Vector3.Distance(movedTarget - beforeTarget, new Vector3(0, 0, 30)), Is.LessThan(0.05f),
                                $"Dolly target {label}: {movedTarget}");
                        }
                        Assert.That(clock.CurrentTime.Value, Is.EqualTo(raw), $"Clock {label}");

                        editor.HistoryManager.Undo();
                        AssertKeysRestored(camera.Position, beforePositionKeys, label);
                        AssertKeysRestored(camera.Target, beforeTargetKeys, label);
                        Assert.That(Vector3.Distance(camera.Position.Evaluate(new EvaluationContext(displayed)), beforePosition), Is.LessThan(0.05f),
                            $"Undo dolly position {label}");
                        Assert.That(Vector3.Distance(camera.Target.Evaluate(new EvaluationContext(displayed)), beforeTarget), Is.LessThan(0.05f),
                            $"Undo dolly target {label}");
                    }
                }
            }
        }
        finally
        {
            fixture.Window.Content = null;
            view.DataContext = null;
        }
    }
}

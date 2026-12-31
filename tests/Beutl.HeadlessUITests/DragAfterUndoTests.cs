using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AvaPoint = Avalonia.Point;
using AvaVector = Avalonia.Vector;
using BtlPoint = Beutl.Graphics.Point;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The drags of the transform handles, the text box and the path points are not edit sessions: an undo takes back what one
// has written, the easings beside its keyframes included, and it goes on. The rest of the drag has to fit them again.
[TestFixture, NonParallelizable]
public sealed class DragAfterUndoTests
{
    private static readonly Rational s_rate = new(30);

    // A keyframe is added here, where the spline after it passes the value of its end.
    private static readonly MediaTime s_added = MediaTime.FromFrames(22, s_rate);
    private static readonly MediaTime s_between = MediaTime.FromFrames(11, s_rate);

    [AvaloniaTest]
    public async Task A_drag_that_goes_on_after_an_undo_ends_as_one_without_an_undo()
    {
        TestGpu.RequireAnyDevice();
        var setting = TestShell.Configuration.EditorConfig.ShowMotionPath;
        bool shown = setting.Value;
        try
        {
            setting.Value = false;
            using var scope = Assert.EnterMultipleScope();
            await CheckTransformHandles();
            await CheckTextBox();
            await CheckPathPoints();
        }
        finally { setting.Value = shown; }
    }

    private static async Task CheckTransformHandles()
    {
        RectShape box = PreviewEditingHost.Rect(200, 120);
        var group = (TransformGroup)box.Transform.Value!;
        var translate = group.Children.OfType<TranslateTransform>().Single();
        var rotation = new RotationTransform();
        var scale = new ScaleTransform(100, 100);
        group.Children.AddRange([rotation, scale]);
        IKeyFrameAnimation[] animations =
        [
            Overshooting(translate.X, -150, 150),
            Overshooting(scale.ScaleX, 50, 150),
            Overshooting(rotation.Rotation, -90, 0),
        ];
        using var preview = await Preview.OpenAsync(box);
        foreach (string kind in (string[])["move", "scale", "rotate"])
        {
            foreach (bool pair in (bool[])[false, true])
            {
                await Check($"{kind}, {Playhead(pair)}", preview.Editor, animations, async () =>
                {
                    TransformHandlesOverlay overlay = await preview.SeekAsync(pair);
                    AvaPoint corner = TransformHandlesOverlayTests.Corners(overlay)[2];
                    AvaVector radial = corner - overlay.PivotImage;
                    AvaPoint from = kind switch
                    {
                        "move" => TransformHandlesOverlayTests.Midpoint(overlay.PivotImage, corner),
                        "scale" => corner,
                        _ => corner + (radial / radial.Length * 12),
                    };
                    AvaVector by = kind == "rotate" ? new(-30, 30) : new(60 * overlay.FrameScale, 0);
                    return preview.Drag(from, from + by, from + (by * 1.5));
                });
            }
        }
    }

    private static async Task CheckTextBox()
    {
        var text = new TextBlock
        {
            Text = { Value = "Beutl moves the lines of a wrapped text" },
            Size = { Value = 48 },
            Wrapping = { Value = TextWrapping.Wrap },
        };
        // The handles' own layout, so that the first move changes nothing of it.
        ((TransformGroup)text.Transform.Value!).Children.AddRange(
            [new TranslateTransform(), new RotationTransform(), new ScaleTransform(100, 100)]);
        IKeyFrameAnimation[] animations = [Overshooting(text.BoxWidth, 300, 600)];
        using var preview = await Preview.OpenAsync(text);
        foreach (bool pair in (bool[])[false, true])
        {
            await Check($"text box, {Playhead(pair)}", preview.Editor, animations, async () =>
            {
                TransformHandlesOverlay overlay = await preview.SeekAsync(pair);
                AvaPoint[] corners = TransformHandlesOverlayTests.Corners(overlay);
                AvaPoint right = TransformHandlesOverlayTests.Midpoint(corners[1], corners[2]);
                var by = new AvaVector(-80 * overlay.FrameScale, 0);
                return preview.Drag(right, right + by, right + (by * 1.5));
            });
        }
    }

    private static async Task CheckPathPoints()
    {
        using var editor = await PathEditorInteractionTests.Fixture.Create();
        // Handles on the anchor at (180, 100), for a drag of one that mirrors the other.
        editor.Key(Key.B);
        editor.Click(180, 100);
        editor.Key(Key.V);
        var incoming = (CubicBezierSegment)editor.Figure.Segments[1];
        var outgoing = (CubicBezierSegment)editor.Figure.Segments[2];
        PathSegment first = editor.Figure.Segments[0];
        BtlPoint home = outgoing.ControlPoint1.Value;
        IKeyFrameAnimation[] animations =
        [
            Overshooting(first.GetEndPoint(), new BtlPoint(40, 40), new BtlPoint(120, 40)),
            Overshooting(outgoing.ControlPoint1, home, new BtlPoint(home.X, home.Y + 60)),
        ];
        editor.Editor.HistoryManager.Commit("setup");
        var clock = (IEditorClock)editor.Editor.GetService(typeof(IEditorClock))!;
        foreach (bool pair in (bool[])[false, true])
        {
            await Check($"path point, {Playhead(pair)}", editor.Editor, animations,
                () => DragThumb(() => editor.View.FindAnchorThumb(first)!));
            // The handles of an anchor show while it is selected.
            await Check($"mirrored handle, {Playhead(pair)}", editor.Editor, animations, () => DragThumb(() =>
            {
                Click(new(180, 100));
                return editor.View.FindThumb(incoming, incoming.ControlPoint2)!;
            }));
            await Check($"arrow keys, {Playhead(pair)}", editor.Editor, animations, () =>
            {
                Seek();
                Click(PathEditorHelper.GetCanvasPosition(editor.View.FindAnchorThumb(first)!));
                // Each press of the held key is a step of one entry, until its release.
                return Task.FromResult(new Gesture(
                    () => editor.View.Focus(),
                    _ => editor.Window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.None, null),
                    _ => editor.Window.KeyRelease(Key.Right, RawInputModifiers.Shift, PhysicalKey.None, null)));
            });

            void Seek()
            {
                clock.Seek(pair ? s_between : s_added);
                editor.View.Refresh();
                HeadlessTestHelpers.Render(3);
            }

            Task<Gesture> DragThumb(Func<Thumb> find)
            {
                Seek();
                AvaPoint from = PathEditorHelper.GetCanvasPosition(find());
                AvaPoint[] to = [from + new AvaVector(0, -20), from + new AvaVector(10, -30)];
                return Task.FromResult(new Gesture(
                    () =>
                    {
                        EndClickCount(from);
                        editor.MouseMove(from);
                        editor.MouseDown(from, MouseButton.Left);
                    },
                    place => editor.MouseMove(to[place], RawInputModifiers.LeftMouseButton),
                    place => editor.MouseUp(to[place], MouseButton.Left)));
            }
        }

        void Click(AvaPoint point)
        {
            EndClickCount(point);
            editor.Click(point.X, point.Y);
        }

        // A second press at the same place would be a double click, which bends an anchor.
        void EndClickCount(AvaPoint point)
            => HeadlessTestHelpers.EndClickCount(editor.Window,
                editor.View.FindControl<Canvas>("canvas")!.TranslatePoint(point, editor.Window)!.Value);
    }

    // A drag goes to one place and on to another, without an undo and then with one at the first place that takes back what
    // it has written. Both are alike all the way. A second undo, after the release, gives back what was there before.
    private static async Task Check(
        string name, EditViewModel editor, IKeyFrameAnimation[] animations, Func<Task<Gesture>> begin)
    {
        (object? Value, Easing Easing)[] original = Keys(animations);
        Gesture plain = await begin();
        int count = editor.HistoryManager.UndoCount;
        plain.Press();
        plain.MoveTo(0);
        string there = Describe(animations);
        // Without an easing that the drag has fitted, an undo has nothing to lose.
        Assert.That(Keys(animations).Zip(original).Any(key => !ReferenceEquals(key.First.Easing, key.Second.Easing)),
            Is.True, $"{name}: the drag fits no easing");
        plain.MoveTo(1);
        string further = Describe(animations);
        plain.Release(1);
        // Without an entry of its own, the undo below would take back the setup.
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(count + 1), $"{name}: the drag records nothing");
        if (editor.HistoryManager.UndoCount != count + 1) return;
        Assert.That(await editor.UndoAsync(), Is.True, name);

        Gesture interrupted = await begin();
        count = editor.HistoryManager.UndoCount;
        interrupted.Press();
        interrupted.MoveTo(0);
        Assert.That(await editor.UndoAsync(), Is.True, name);
        interrupted.MoveTo(0);
        Assert.That(Describe(animations), Is.EqualTo(there), $"{name}, back to the same place");
        interrupted.MoveTo(1);
        Assert.That(Describe(animations), Is.EqualTo(further), $"{name}, on to another place");
        interrupted.Release(1);
        Assert.That(Describe(animations), Is.EqualTo(further), $"{name}, released");
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(count + 1), name);

        Assert.That(await editor.UndoAsync(), Is.True, name);
        (object? Value, Easing Easing)[] restored = Keys(animations);
        Assert.That(restored.Select(key => key.Value), Is.EqualTo(original.Select(key => key.Value)), name);
        Assert.That(restored.Zip(original).All(key => ReferenceEquals(key.First.Easing, key.Second.Easing)),
            Is.True, $"{name}: the easings after the second undo");
    }

    // Two seconds on easeOutBack and then still, with a keyframe added where the spline passes the value of its end: the
    // part after it hardly rises, so its control points lie far outside 0 to 1.
    private static KeyFrameAnimation<T> Overshooting<T>(IProperty<T> property, T from, T to)
    {
        var animation = new KeyFrameAnimation<T>
        {
            KeyFrames =
            {
                new KeyFrame<T> { Value = { Value = from } },
                new KeyFrame<T>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(2) },
                    Value = { Value = to },
                    Easing = { Value = new SplineEasing(0.34f, 1.56f, 0.64f, 1) },
                },
                new KeyFrame<T> { KeyTime = { Value = MediaTime.FromSeconds(4) }, Value = { Value = to } },
            },
        };
        property.SetKeyFrameAnimation(animation);
        AnimationOperations.InsertKeyFrame(animation, null, s_added, NullLogger.Instance);
        return animation;
    }

    private static string Playhead(bool pair) => pair ? "a pair around the playhead" : "a keyframe on the playhead";

    private static (object? Value, Easing Easing)[] Keys(IKeyFrameAnimation[] animations)
        => [.. animations.SelectMany(animation => animation.KeyFrames).Select(key => (key.Value, key.Easing.Value))];

    private static string Describe(IKeyFrameAnimation[] animations)
        => string.Join("; ", Keys(animations).Select(key => key.Easing is SplineEasing spline
            ? FormattableString.Invariant($"{key.Value} ({spline.X1}, {spline.Y1}, {spline.X2}, {spline.Y2})")
            : FormattableString.Invariant($"{key.Value} {key.Easing.GetType().Name}")));

    // What a user does in one drag: presses, moves to a first place and on to a second, and releases there.
    private sealed record Gesture(Action Press, Action<int> MoveTo, Action<int> Release);

    // The preview alone, in a small window: a drag redraws after each value it writes.
    private sealed class Preview : IDisposable
    {
        private readonly PlayerView _view;
        private readonly Window _window;

        private Preview(EditViewModel editor, PlayerView view, Window window)
        {
            Editor = editor;
            _view = view;
            _window = window;
        }

        public EditViewModel Editor { get; }

        public static async Task<Preview> OpenAsync(EngineObject drawable)
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("drag-after-undo", 640, 360);
            Element element = (await TestShell.AddElementAsync(
                editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(4))).Elements.Single();
            editor.GetRequiredService<IEditorSelection>().Select(element);
            var view = new PlayerView { DataContext = editor.Player };
            var window = new Window { Content = view, Width = 640, Height = 480 };
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            editor.HistoryManager.Commit("setup");
            return new Preview(editor, view, window);
        }

        // The handles at the time of one keyframe or of a pair of them, once the frame there is shown.
        public async Task<TransformHandlesOverlay> SeekAsync(bool pair)
        {
            Editor.GetRequiredService<IEditorClock>().Seek(pair ? s_between : s_added);
            await NewPreviewFrame.RenderAsync(Editor.Player);
            HeadlessTestHelpers.Render();
            return _view.transformHandlesOverlay;
        }

        // A drag of the pointer between points of the preview image.
        public Gesture Drag(AvaPoint from, params AvaPoint[] to)
        {
            AvaPoint InWindow(AvaPoint point) => _view.image.TranslatePoint(point, _window)!.Value;
            return new(
                () =>
                {
                    // Or it would be the second press of a double click.
                    HeadlessTestHelpers.EndClickCount(_window, InWindow(from));
                    _window.MouseMove(InWindow(from));
                    _window.MouseDown(InWindow(from), MouseButton.Left);
                },
                place => _window.MouseMove(InWindow(to[place]), RawInputModifiers.LeftMouseButton),
                place => _window.MouseUp(InWindow(to[place]), MouseButton.Left));
        }

        public void Dispose() => _window.Close();
    }
}

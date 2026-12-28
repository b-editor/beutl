using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The handles at the ends of the lines of a wrapped text change how long the lines are.
[TestFixture]
[NonParallelizable]
public sealed class TextBoxHandleTests
{
    [AvaloniaTest]
    public async Task Dragging_the_end_of_the_lines_wraps_them_anew_and_keeps_the_other_end(
        [Values] AlignmentX alignment, [Values] bool start, [Values] bool turned)
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = CreateText(TextWrapping.Wrap);
        text.AlignmentX.Value = alignment;
        if (turned)
        {
            var transform = (TransformGroup)text.Transform.Value!;
            transform.Children.Add(new TranslateTransform(-30, 20));
            transform.Children.Add(new RotationTransform(30));
            transform.Children.Add(new ScaleTransform(50, 50));
        }

        using Preview preview = await Preview.OpenAsync(text);
        TransformHandlesOverlay overlay = preview.Overlay;
        Assert.That(overlay.LocalBounds.Width, Is.EqualTo(600), "The box is as wide as the lines can be.");
        AvaPoint[] before = preview.Corners();
        (AvaPoint grabbed, AvaPoint opposite) = Ends(before, start);
        AvaPoint to = grabbed + ((opposite - grabbed) * 0.4);
        Assert.That(overlay.HitTest(grabbed),
            Is.EqualTo(start ? TransformHandlesOverlay.HandleKind.Left : TransformHandlesOverlay.HandleKind.Right));
        int steps = preview.Editor.HistoryManager.UndoCount;

        await preview.DragAsync(grabbed, to);

        AvaPoint[] after = preview.Corners();
        (AvaPoint moved, AvaPoint kept) = Ends(after, start);
        Assert.Multiple(() =>
        {
            Assert.That(text.BoxWidth.Value, Is.EqualTo(360).Within(1.5f));
            Assert.That(Scale(text), Is.EqualTo(turned ? 50 : 100), "The letters keep their size.");
            // The number of lines moves both ends across the lines, as the block grows around its middle.
            Assert.That(Along(before, moved - to), Is.EqualTo(0).Within(1), "The end follows the pointer.");
            Assert.That(Along(before, kept - opposite), Is.EqualTo(0).Within(0.5), "The other end stays.");
            Assert.That(preview.Editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        });

        preview.Editor.HistoryManager.Undo();
        Assert.That(text.BoxWidth.Value, Is.EqualTo(600));
    }

    [AvaloniaTest]
    public async Task The_letters_still_stretch_when_the_text_is_not_wrapped_or_across_its_lines([Values] bool wrapped)
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = CreateText(wrapped ? TextWrapping.Wrap : TextWrapping.None);
        text.Text.Value = "Beutl";
        using Preview preview = await Preview.OpenAsync(text);
        AvaPoint[] before = preview.Corners();
        AvaPoint from = wrapped ? Middle(before[2], before[3]) : Middle(before[1], before[2]);

        await preview.DragAsync(from, from + (from - Middle(before[0], before[2])));

        var scale = ((TransformGroup)text.Transform.Value!).Children.OfType<ScaleTransform>().Single();
        Assert.That(wrapped ? scale.ScaleY.Value : scale.ScaleX.Value, Is.EqualTo(150).Within(2));
        Assert.That(text.BoxWidth.Value, Is.EqualTo(600));
    }

    [AvaloniaTest]
    public async Task The_columns_of_a_vertical_text_end_at_the_handle_below()
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = CreateText(TextWrapping.Wrap);
        text.WritingMode.Value = WritingMode.VerticalRl;
        text.BoxHeight.Value = 400;
        using Preview preview = await Preview.OpenAsync(text);
        AvaPoint[] before = preview.Corners();
        AvaPoint below = Middle(before[2], before[3]);
        AvaPoint above = Middle(before[0], before[1]);
        Assert.That(preview.Overlay.LineDirection, Is.EqualTo(Avalonia.Layout.Orientation.Vertical));

        await preview.DragAsync(below, below + ((above - below) * 0.5));

        AvaPoint[] after = preview.Corners();
        Assert.Multiple(() =>
        {
            Assert.That(text.BoxHeight.Value, Is.EqualTo(200).Within(1.5f));
            Assert.That(after[0].Y, Is.EqualTo(before[0].Y).Within(0.5));
        });
    }

    [AvaloniaTest]
    public async Task A_width_that_moves_changes_at_the_keyframes_around_the_playhead()
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = CreateText(TextWrapping.Wrap);
        text.BoxWidth.SetPropertyAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 600 } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 400 } },
            },
        });
        using Preview preview = await Preview.OpenAsync(text);
        (AvaPoint grabbed, AvaPoint opposite) = Ends(preview.Corners(), start: false);

        await preview.DragAsync(grabbed, grabbed + ((opposite - grabbed) * 0.5));

        var animation = (KeyFrameAnimation<float>)text.BoxWidth.GetPropertyAnimation()!;
        Assert.That(animation.KeyFrames.OfType<KeyFrame<float>>().Select(key => key.Value.Value),
            Is.EqualTo(new[] { 300f, 400f }).Within(1.5f));
    }

    [AvaloniaTest]
    public async Task A_width_that_follows_a_locked_text_leaves_the_text_where_it_is()
    {
        TestGpu.RequireAnyDevice();
        TextBlock text = CreateText(TextWrapping.Wrap);
        using Preview preview = await Preview.OpenAsync(text);
        TextBlock other = CreateText(TextWrapping.Wrap);
        await TestShell.AddElementAsync(preview.Editor, () => other, MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), 1);
        text.BoxWidth.Expression = new StringExpression<float>(PropertyPaths.GetPropertyCode(other, other.BoxWidth));
        other.FindHierarchicalParent<Element>()!.IsLocked.Value = true;
        (AvaPoint grabbed, AvaPoint opposite) = Ends(preview.Corners(), start: false);

        await preview.DragAsync(grabbed, grabbed + ((opposite - grabbed) * 0.5));

        Assert.Multiple(() =>
        {
            Assert.That(other.BoxWidth.Value, Is.EqualTo(600));
            Assert.That(Ends(preview.Corners(), start: false).Grabbed.X, Is.EqualTo(grabbed.X).Within(0.5));
        });
    }

    private static TextBlock CreateText(TextWrapping wrapping) => new()
    {
        Text = { Value = "今日は東京で開かれた新製品の発表会" },
        FontFamily = { Value = new FontFamily("Noto Sans JP") },
        Size = { Value = 60 },
        Wrapping = { Value = wrapping },
        BoxWidth = { Value = 600 },
    };

    private static float Scale(TextBlock text)
        => ((TransformGroup)text.Transform.Value!).Children.OfType<ScaleTransform>().Single().ScaleX.Value;

    private static (AvaPoint Grabbed, AvaPoint Opposite) Ends(AvaPoint[] corners, bool start)
    {
        (AvaPoint left, AvaPoint right) = (Middle(corners[0], corners[3]), Middle(corners[1], corners[2]));
        return start ? (left, right) : (right, left);
    }

    // How far a move goes in the direction of the lines.
    private static double Along(AvaPoint[] corners, AvaPoint move)
    {
        Avalonia.Vector line = corners[1] - corners[0];
        return ((move.X * line.X) + (move.Y * line.Y)) / line.Length;
    }

    private static AvaPoint Middle(AvaPoint a, AvaPoint b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private sealed class Preview : IDisposable
    {
        private Preview(EditViewModel editor, PlayerView view, Window window)
        {
            Editor = editor;
            View = view;
            Window = window;
        }

        public EditViewModel Editor { get; }

        public PlayerView View { get; }

        public Window Window { get; }

        public TransformHandlesOverlay Overlay => View.transformHandlesOverlay;

        public static async Task<Preview> OpenAsync(TextBlock text)
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("text-box-handles");
            await editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(4), 0, new ElementSource.EngineObject(() => text))],
                CancellationToken.None);
            editor.GetRequiredService<IEditorSelection>().Select(editor.Scene.Children.Single());

            var view = new PlayerView { DataContext = editor.Player };
            var window = new Window { Content = view, Width = 1000, Height = 800 };
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            var preview = new Preview(editor, view, window);
            await preview.RenderAsync();
            return preview;
        }

        // The corners of the box in the coordinates of the preview image, clockwise from the top left.
        public AvaPoint[] Corners()
        {
            BtlRect bounds = Overlay.LocalBounds;
            return [.. new[] { bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft }.Select(local =>
            {
                BtlPoint p = Overlay.UserMatrix.Transform(local);
                return new AvaPoint(p.X * Overlay.FrameScale, p.Y * Overlay.FrameScale);
            })];
        }

        public async Task DragAsync(AvaPoint from, AvaPoint to)
        {
            Window.MouseDown(ToWindow(from), MouseButton.Left);
            // In two steps, as the second one starts from what the first one wrote.
            Window.MouseMove(ToWindow(Middle(from, to)), RawInputModifiers.LeftMouseButton);
            Window.MouseMove(ToWindow(to), RawInputModifiers.LeftMouseButton);
            Window.MouseUp(ToWindow(to), MouseButton.Left);
            await RenderAsync();
        }

        // Waits for a fresh preview frame, then for the overlay update the frame queues on the UI thread.
        private async Task RenderAsync()
        {
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable subscription = Editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult());
            Editor.Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Render();
        }

        private AvaPoint ToWindow(AvaPoint point) => View.image.TranslatePoint(point, Window)!.Value;

        public void Dispose() => Window.Close();
    }
}

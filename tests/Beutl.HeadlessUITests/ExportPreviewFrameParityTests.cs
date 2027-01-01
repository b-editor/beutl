using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Export and the preview draw the same element on every frame, also when the times were read back from a file and fall
// up to a tick short of their frames (#2885).
[TestFixture]
public sealed class ExportPreviewFrameParityTests
{
    private static readonly string[] s_rates = ["30", "30000/1001"];
    private static readonly Color[] s_colors = [Colors.Red, Colors.Lime, Colors.Blue];

    [AvaloniaTest]
    public async Task Selected_drawable_matches_the_preview_at_a_cut(
        [ValueSource(nameof(s_rates))] string rateText, [Values(2.3, 2.5, 2.7, 3.0)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("selected-cut", 48, 32);
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        var brush = new SolidColorBrush(Colors.Red);
        var shape = new RectShape { Fill = { Value = brush } };
        shape.Width.SetKeyFrameAnimation(ChangeAtCut(16f, 48f));
        shape.Height.SetKeyFrameAnimation(ChangeAtCut(16f, 32f));
        brush.Color.SetKeyFrameAnimation(ChangeAtCut(Colors.Red, Colors.Lime));
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, cut + cut);
        MediaTime playhead = AtFrame(rate, position);

        int preview = await PreviewAsync(editor, playhead);
        Media.PixelSize measured = await editor.Player.MeasureSelectedDrawable(shape);
        using Bitmap drawn = await editor.Player.DrawSelectedDrawable(shape);
        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(position < 2.5 ? 0 : 1));
            Assert.That(measured, Is.EqualTo(preview == 0 ? new Media.PixelSize(16, 16) : new Media.PixelSize(48, 32)));
            Assert.That(new Media.PixelSize(drawn.Width, drawn.Height), Is.EqualTo(measured));
            Assert.That(Center(drawn), Is.EqualTo(preview));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        });

        KeyFrameAnimation<T> ChangeAtCut<T>(T before, T after)
        {
            var animation = new KeyFrameAnimation<T>();
            animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = new MediaTime(cut.Flicks - 1) }, Value = { Value = before } });
            animation.KeyFrames.Add(new KeyFrame<T> { KeyTime = { Value = cut }, Value = { Value = after } });
            return animation;
        }
    }

    [AvaloniaTest]
    public async Task Eyedropper_matches_the_preview_at_a_cut(
        [ValueSource(nameof(s_rates))] string rateText, [Values(2.3, 2.5, 2.7, 3.0)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("eyedropper-cut", 16, 16);
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        var curves = new Curves();
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, cut, curves);
        MediaTime playhead = AtFrame(rate, position);

        int preview = await PreviewAsync(editor, playhead);
        IPreviewEyedropper eyedropper = editor.Player;
        var sample = await eyedropper.DrawFrameReceivedBy(curves, CancellationToken.None);
        Assert.That(sample, Is.Not.Null);
        using Bitmap frame = sample!.Value.Frame;
        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(position < 2.5 ? 0 : 1));
            Assert.That(Center(frame), Is.EqualTo(preview));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        });
    }

    [AvaloniaTest]
    public async Task Preview_click_selects_the_displayed_element_at_a_cut([Values(2.3, 2.7)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("click-cut", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, cut);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(null);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            MediaTime playhead = AtFrame(rate, position);
            int preview = await PreviewAsync(editor, playhead);
            HeadlessTestHelpers.Render();
            ClickCenter(view, window);
            Assert.That(preview, Is.EqualTo(position < 2.5 ? 0 : 1));
            Element expected = editor.Scene.Children.Single(e => e.Start.Value == (preview == 0 ? MediaTime.Zero : cut));
            Assert.That(selection.SelectedObject.Value, Is.SameAs(expected));
            HeadlessTestHelpers.Render();
            Assert.That(view.transformHandlesOverlay.Drawable, Is.SameAs(expected.Objects.OfType<RectShape>().Single()));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        }
        finally
        {
            window.Close();
        }
    }

    // #6399
    [AvaloniaTest]
    public async Task An_effect_goes_to_the_displayed_element_at_a_cut([Values(2.3, 2.7)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("drop-cut", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, cut);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            int preview = await PreviewAsync(editor, AtFrame(rate, position));
            HeadlessTestHelpers.Render();
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.FilterEffect, TypeFormat.ToString(typeof(Blur))));
            var center = new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            view.framePanel.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, view.image, center, KeyModifiers.None));
            bool HasEffect(Element element) => element.Objects.OfType<RectShape>().Single().FilterEffect.Value is not null;
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Any(HasEffect), TestLimits.Hang);

            Assert.That(editor.Scene.Children.Single(HasEffect).Start.Value, Is.EqualTo(preview == 0 ? MediaTime.Zero : cut));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task An_effect_for_characters_dropped_on_a_text_takes_it_apart_in_one_step()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("drop-text", 64, 64);
        var text = new Beutl.Graphics.Shapes.TextBlock { Text = { Value = "MMM" }, Size = { Value = 48 }, Fill = { Value = new SolidColorBrush(Colors.White) } };
        // So wide that no gap of a letter is at the middle of the frame.
        text.Pen.Value = new Pen { Thickness = { Value = 30 }, Brush = { Value = new SolidColorBrush(Colors.White) } };
        await TestShell.AddElementAsync(editor, () => text, MediaTime.Zero, MediaTime.FromSeconds(1));
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            await PreviewAsync(editor, MediaTime.Zero);
            HeadlessTestHelpers.Render();
            int steps = editor.HistoryManager.UndoCount;
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.FilterEffect, TypeFormat.ToString(typeof(RangeAnimatorEffect))));
            var center = new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            view.framePanel.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, view.image, center, KeyModifiers.None));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > steps, TestLimits.Hang);

            Assert.That((text.FilterEffect.Value as FilterEffectGroup)?.Children.Single(), Is.TypeOf<RangeAnimatorEffect>());
            Assert.That(text.SplitByCharacters.Value, Is.True);
            editor.HistoryManager.Undo();
            Assert.That(text.SplitByCharacters.Value, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_camera_moves_in_the_displayed_scene_at_a_cut([Values(2.3, 2.7)] double position)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("camera-cut", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        Scene3D first = new(), second = new();
        await TestShell.AddElementAsync(editor, () => first, MediaTime.Zero, cut);
        await TestShell.AddElementAsync(editor, () => second, cut, cut);
        editor.GetRequiredService<IEditorSelection>().Select(null);

        editor.GetRequiredService<IEditorClock>().Seek(AtFrame(rate, position));

        Assert.That(editor.Player.ResolveActiveScene3D(), Is.SameAs(position < 2.5 ? first : second));
    }

    private static void ClickCenter(PlayerView view, Window window)
    {
        var imageCenter = new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
        var center = view.image.TranslatePoint(imageCenter, window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    [AvaloniaTest]
    public async Task Dragging_an_incoming_pin_writes_the_first_local_frame()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("incoming-pin", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        MediaTime playhead = AtFrame(rate, 2.7);
        var center = new Graphics.Point(0.5f, 0.5f);
        var pin = new PuppetPin { Position = { Value = center }, RestPosition = { Value = center } };
        // Leave the first frame empty so the drag has to insert a key at the displayed time.
        MediaTime later = MediaTime.FromFrames(1, rate);
        var animation = new KeyFrameAnimation<Graphics.Point>();
        animation.KeyFrames.Add(new KeyFrame<Graphics.Point> { KeyTime = { Value = later }, Value = { Value = center } });
        pin.Position.SetKeyFrameAnimation(animation);
        var puppet = new Puppet { Pins = { pin } };
        await AddRectAsync(editor, Colors.Lime, cut, cut, puppet);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            editor.GetRequiredService<IEditorSelection>().Select(puppet);
            await PreviewAsync(editor, playhead);
            HeadlessTestHelpers.Render();
            var imageCenter = new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            Assert.That(view.transformHandlesOverlay.HitTestEditingHandle(imageCenter)?.Provider, Is.SameAs(puppet));
            var from = view.image.TranslatePoint(imageCenter, window)!.Value;
            var to = from + new Avalonia.Vector(48, 0);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);

            Assert.That(animation.KeyFrames.Select(k => k.KeyTime.Value), Is.EqualTo(new[] { MediaTime.Zero, later }));
            Assert.That(((KeyFrame<Graphics.Point>)animation.KeyFrames[0]).Value.Value.X, Is.GreaterThan(center.X));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Editing_the_incoming_element_refreshes_the_displayed_preview()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("incoming-edit", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        MediaTime playhead = AtFrame(rate, 2.7);
        EditorConfig config = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        bool onion = config.IsOnionSkinEnabled.Value;
        try
        {
            config.IsOnionSkinEnabled.Value = false;
            await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
            await AddRectAsync(editor, Colors.Lime, cut, cut);
            Element incoming = editor.Scene.Children.Single(e => e.Start.Value == cut);
            Assert.That(await PreviewAsync(editor, playhead), Is.EqualTo(1));

            // Removal reports only the incoming range [3, 6). Let the edit alone request the next render.
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult());
            editor.Scene.Children.Remove(incoming);
            await rendered.Task.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Settle();
            Assert.That(Center(editor.Player.PreviewImage.Value!.Value), Is.EqualTo(-1));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        }
        finally
        {
            config.IsOnionSkinEnabled.Value = onion;
        }
    }

    [AvaloniaTest]
    public async Task Outgoing_pin_does_not_intercept_a_click_on_the_displayed_element()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("outgoing-pin", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        var center = new Graphics.Point(0.5f, 0.5f);
        var puppet = new Puppet();
        puppet.Pins.Add(new PuppetPin { Position = { Value = center }, RestPosition = { Value = center } });
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut, puppet);
        await AddRectAsync(editor, Colors.Lime, cut, cut);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.Player.IsMoveMode.Value = true;
            selection.Select(puppet);
            await PreviewAsync(editor, AtFrame(rate, 2.3));
            HeadlessTestHelpers.Render();
            var imageCenter = new Avalonia.Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            Assert.That(view.transformHandlesOverlay.HitTestEditingHandle(imageCenter)?.Provider, Is.SameAs(puppet));

            await PreviewAsync(editor, AtFrame(rate, 2.7));
            HeadlessTestHelpers.Render();
            Assert.That(view.transformHandlesOverlay.Drawable, Is.Null);
            ClickCenter(view, window);
            Assert.That(selection.SelectedObject.Value, Is.SameAs(editor.Scene.Children.Single(e => e.Start.Value == cut)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Puppet_placement_uses_the_displayed_shape_and_stops_on_a_subframe_seek()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("puppet-cut", 16, 16);
        var rate = new Rational(30);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        var puppet = new Puppet();
        await AddRectAsync(editor, Colors.Lime, cut, cut, puppet);
        MediaTime playhead = AtFrame(rate, 2.7);
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = view, Width = 1000, Height = 800 };
        using var cancellation = new CancellationTokenSource();
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(await PreviewAsync(editor, playhead), Is.EqualTo(1));
            IPreviewPuppetPinEditor pins = editor.Player;
            Task<bool> placement = pins.PlacePinsAsync(puppet, pin =>
            {
                puppet.Pins.Add(pin);
                return true;
            }, cancellation.Token);
            await HeadlessTestHelpers.WaitUntilAsync(() => placement.IsCompleted || editor.Player.PointPick.Value != null);
            PreviewPointPick? pick = editor.Player.PointPick.Value;
            Assert.That(pick, Is.Not.Null);
            HeadlessTestHelpers.Render();
            ClickCenter(view, window);
            Assert.That(pick!.Task.IsCompletedSuccessfully, Is.True);
            await HeadlessTestHelpers.WaitUntilAsync(() => puppet.Pins.Count == 1 && editor.Player.PointPick.Value != null);
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
            editor.GetRequiredService<IEditorClock>().Seek(AtFrame(rate, 2.6));
            Assert.That(await placement.WaitAsync(TestLimits.Hang), Is.True);
            Assert.That(editor.Player.PointPick.Value, Is.Null);
            Assert.That(puppet.Pins.Count, Is.EqualTo(1));
        }
        finally
        {
            cancellation.Cancel();
            window.Close();
        }
    }

    private static MediaTime AtFrame(Rational rate, double position)
        => new((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * position));

    [AvaloniaTest]
    public async Task Saved_frame_matches_the_preview_at_a_cut(
        [ValueSource(nameof(s_rates))] string rateText, [Values(2.3, 2.5, 2.7, 3.0)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("save-frame-cut", 16, 16);
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, cut);
        MediaTime playhead = AtFrame(rate, position);

        int preview = await PreviewAsync(editor, playhead);
        using Bitmap saved = await editor.Player.DrawFrameAtScale(1f);

        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(position < 2.5 ? 0 : 1));
            Assert.That(Center(saved), Is.EqualTo(preview));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        });
    }

    [AvaloniaTest]
    public async Task Export_and_preview_draw_the_same_element_on_each_frame([ValueSource(nameof(s_rates))] string rateText)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Rational rate = scene.GetFrameRate();
        scene.Duration.Value = ThroughFile(new Element { Length = { Value = MediaTime.FromFrames(9, rate) } }).Length.Value;
        var starts = new List<MediaTime>();
        for (int i = 0; i < s_colors.Length; i++)
        {
            Element saved = ThroughFile(new Element
            {
                Start = { Value = MediaTime.FromFrames(3 * i, rate) },
                Length = { Value = MediaTime.FromFrames(3, rate) },
            });
            await AddRectAsync(editor, s_colors[i], saved.Start.Value, saved.Length.Value);
            starts.Add(saved.Start.Value);
        }

        List<int> exported = await ExportAsync(scene, rate);

        var previewed = new List<int>();
        for (int frame = 0; frame < exported.Count; frame++)
        {
            // A frame where an element begins is reached on the element's start, as snapping to it does.
            previewed.Add(await PreviewAsync(editor, frame % 3 == 0 ? starts[frame / 3] : MediaTime.FromFrames(frame, rate)));
        }

        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.EqualTo(Enumerable.Range(0, 9).Select(frame => frame / 3)));
            Assert.That(previewed, Is.EqualTo(exported));
        });
    }

    // A scene that starts between two frames is exported from the frame the preview begins at, so each cut lands on the
    // same frame in both (#6258). A 30 fps scene exported at 60 draws each of its frames twice.
    [AvaloniaTest]
    [TestCase("30", 1.7, 1)]
    [TestCase("30", 1.5, 1)]
    [TestCase("30000/1001", 1.7, 1)]
    [TestCase("30000/1001", 1.5, 1)]
    [TestCase("30", 1.7, 2)]
    public async Task Export_and_preview_draw_the_same_frames_of_a_scene_that_starts_between_frames(
        string rateText, double startInFrames, int exportedPerFrame)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity-start", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Rational rate = scene.GetFrameRate();
        for (int i = 0; i < s_colors.Length; i++)
            await AddRectAsync(editor, s_colors[i], MediaTime.FromFrames(3 * i, rate), MediaTime.FromFrames(3, rate));

        var start = new MediaTime((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * startInFrames));
        scene.Start.Value = start;
        scene.Duration.Value = MediaTime.FromFrames(9, rate) - start;

        List<int> exported = await ExportAsync(scene, new Rational(rate.Numerator * exportedPerFrame, rate.Denominator));

        List<int> previewed = await PreviewPlayedAsync(editor, rate);

        Assert.Multiple(() =>
        {
            Assert.That(previewed, Is.EqualTo(new[] { 0, 1, 1, 1, 2, 2, 2 }));
            Assert.That(exported, Is.EqualTo(previewed.SelectMany(element => Enumerable.Repeat(element, exportedPerFrame))));
        });
    }

    // At 59 fps a frame is not a whole number of flicks. The start of an export and the time from it, each rounded, added up
    // to a flick short of the cut at frame 15, and the element that ends there was drawn once more (#6293).
    [AvaloniaTest]
    [TestCase(14)]
    [TestCase(14.25)]
    public async Task Export_and_preview_draw_the_same_frames_where_a_frame_is_not_whole_flicks(double startInFrames)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity-flicks", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = new Rational(59);
        Rational rate = scene.GetFrameRate();
        MediaTime cut = MediaTime.FromFrames(15, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, MediaTime.FromFrames(10, rate));

        var start = new MediaTime((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * startInFrames));
        scene.Start.Value = start;
        scene.Duration.Value = MediaTime.FromFrames(20, rate) - start;

        List<int> exported = await ExportAsync(scene, rate);

        List<int> previewed = await PreviewPlayedAsync(editor, rate);

        Assert.Multiple(() =>
        {
            Assert.That(previewed, Is.EqualTo(new[] { 0, 1, 1, 1, 1, 1 }));
            Assert.That(exported, Is.EqualTo(previewed));
        });
    }

    // The elements the preview draws on the frames it plays: from the frame nearest the start to the frame at the end.
    private static async Task<List<int>> PreviewPlayedAsync(EditViewModel editor, Rational rate)
    {
        MediaTime start = editor.Scene.Start.Value;
        PlaybackRange range = PlaybackRange.From(start, start, editor.Scene.Duration.Value, rate);
        var previewed = new List<int>();
        for (int frame = range.StartFrame; frame < range.EndFrame; frame++)
        {
            // The first one is reached on the scene's own start, as going to the start of the scene does.
            previewed.Add(await PreviewAsync(
                editor, frame == range.StartFrame ? start : MediaTime.FromFrames(frame, rate)));
        }

        return previewed;
    }

    private static Task<ElementAddResult> AddRectAsync(EditViewModel editor, Color color, MediaTime start, MediaTime length, FilterEffect? effect = null)
        => TestShell.AddElementAsync(editor, () => new RectShape
        {
            FilterEffect = { Value = effect },
            Width = { Value = 16 },
            Height = { Value = 16 },
            Fill = { Value = new SolidColorBrush(color) },
        }, start, length);

    // The elements drawn by the frames an export of the scene renders.
    private static async Task<List<int>> ExportAsync(Scene scene, Rational rate)
    {
        var exported = new List<int>();
        Scene snapshot = SceneSnapshot.Create(scene);
        using SceneRenderer renderer = ExportRendererFactory.Create(snapshot, TestShell.FontManager, new DecoderRegistry(new()));
        using var progress = new Subject<MediaTime>();
        using var provider = new FrameProviderImpl(snapshot, rate, renderer, progress);
        while (await provider.ReadNextFrame() is { } bitmap)
        {
            using (bitmap)
                exported.Add(Center(bitmap));
        }

        return exported;
    }

    // The element the paused preview draws with the playhead at time.
    private static async Task<int> PreviewAsync(EditViewModel editor, MediaTime time)
    {
        editor.GetRequiredService<IEditorClock>().Seek(time);
        HeadlessTestHelpers.Settle();
        editor.FrameCacheManager.Value.Clear();
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
        {
            editor.Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TestLimits.Hang);
        }

        HeadlessTestHelpers.Settle();
        return Center(editor.Player.PreviewImage.Value!.Value);
    }

    private static Element ThroughFile(Element element)
        => (Element)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(element), typeof(Element));

    // The element drawn at the centre, by its colour: 0 red, 1 green, 2 blue, or -1 for nothing.
    private static int Center(Bitmap bitmap)
    {
        using Bitmap bgra = bitmap.Convert(BitmapColorType.Bgra8888);
        Bgra8888 pixel = bgra.GetPixelSpan<Bgra8888>()[bgra.Width * (bgra.Height / 2) + bgra.Width / 2];
        if (pixel.A < 128) return -1;
        return pixel.R > 128 ? 0 : pixel.G > 128 ? 1 : pixel.B > 128 ? 2 : -1;
    }
}

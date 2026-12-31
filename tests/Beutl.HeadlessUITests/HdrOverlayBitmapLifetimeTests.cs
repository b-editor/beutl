using System.Reactive.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.ColorScopesTab.Views.Scopes;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Beutl.Views.Dock;
using SkiaSharp;
using BtlBitmap = Beutl.Media.Bitmap;
using ThumbnailStripControl = Beutl.Editor.Components.TimelineTab.Views.ThumbnailStripControl;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class HdrOverlayBitmapLifetimeTests
{
    private const int Side = 80;
    private static readonly PixelSize s_size = new(Side, Side);

    private sealed class Scene : IDisposable
    {
        private readonly HdrOverlay _overlay;
        public readonly Panel Layer = new();
        public readonly Window Window = new() { Width = Side, Height = Side };

        public Scene(Control control)
        {
            var target = new HdrBitmapView();
            var slot = new Border();
            var root = new Grid { Children = { target, slot, Layer } };
            Window.Content = root;
            Window.Show();
            target.FrameRect = new Rect(0, 0, Side, Side);
            _overlay = new HdrOverlay(slot, root, target);
            Layer.Children.Add(control);
            Window.UpdateLayout();
        }

        public SKPicture Record() => _overlay.Record(new Size(Side, Side), new Rect(0, 0, Side, Side), 1);

        public void Dispose()
        {
            _overlay.Dispose();
            Window.Close();
        }
    }

    private static BtlBitmap Source(SKColor color)
    {
        var pixels = new SKBitmap(Side, Side, SKColorType.Bgra8888, SKAlphaType.Premul);
        pixels.Erase(color);
        return new BtlBitmap(pixels);
    }

    private static byte[] Play(SKPicture picture)
    {
        using var frame = new SKBitmap(Side, Side, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawPicture(picture);
        return frame.Bytes;
    }

    private static void Check(SKPicture picture, byte[] before, PixelSize size)
    {
        Assert.That(before.Any(b => b != 0), Is.True, "Empty overlay");
        // Hold the allocations through replay so the allocator has to hand out distinct blocks.
        var buffers = new List<WriteableBitmap>();
        try
        {
            int[] magenta = Enumerable.Repeat(unchecked((int)0xffff00ff), size.Width * size.Height).ToArray();
            for (int i = 0; i < 64; i++)
            {
                var bitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                buffers.Add(bitmap);
                using var locked = bitmap.Lock();
                Marshal.Copy(magenta, 0, locked.Address, magenta.Length);
            }

            for (int replay = 0; replay < 3; replay++)
            {
                byte[] after = Play(picture);
                Assert.That(after.AsSpan().SequenceEqual(before), Is.True,
                    $"Replay {replay}, magenta pixels {MemoryMarshal.Cast<byte, int>(after).Count(magenta[0])}");
            }
        }
        finally
        {
            foreach (var bitmap in buffers) bitmap.Dispose();
        }
    }

    [AvaloniaTest]
    public void Embedded_tool_snapshot()
    {
        var tool = new Border { Background = Brushes.Red };
        using var scene = new Scene(tool);
        var card = new AgentEmbeddedToolCard(new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes), (_, _) => { });
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(AgentEmbeddedToolCard);
        type.GetField("_view", flags)!.SetValue(card, tool);
        type.GetMethod("CaptureSnapshot", flags)!.Invoke(card, null);
        var snapshot = (Bitmap)type.GetField("_snapshot", flags)!.GetValue(card)!;
        scene.Layer.Children.Clear();
        scene.Layer.Children.Add(new Image { Source = snapshot });
        scene.Window.UpdateLayout();
        using var picture = scene.Record();
        var before = Play(picture);
        type.GetMethod("DisposeSnapshot", flags)!.Invoke(card, null);
        Check(picture, before, s_size);
    }

    [AvaloniaTest]
    public void Immutable_pixels_survive_disposal()
    {
        using var source = Source(SKColors.Red);
        var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, source.Data, s_size, new Vector(96, 96), source.RowBytes);
        using var scene = new Scene(new Image { Source = bitmap });
        using var picture = scene.Record();
        var before = Play(picture);
        bitmap.Dispose();
        Check(picture, before, s_size);
    }

    [AvaloniaTest]
    [TestCase("replace")]
    [TestCase("clear")]
    [TestCase("detach")]
    public void Thumbnail(string change)
    {
        using var source = Source(SKColors.Red);
        var strip = new ThumbnailStripControl { ThumbnailCount = 1 };
        using var scene = new Scene(strip);
        strip.SetThumbnails([(0, source.ToAvaBitmap())]);
        using var picture = scene.Record();
        var before = Play(picture);
        if (change == "detach") scene.Layer.Children.Clear();
        else if (change == "clear") strip.ClearThumbnails();
        else strip.SetThumbnails([(0, source.ToAvaBitmap())]);
        Check(picture, before, s_size);
    }

    private static ScopeControlBase CreateScope(string kind) => kind switch
    {
        "waveform" => new WaveformControl(),
        "histogram" => new HistogramControl(),
        "vectorscope" => new VectorscopeControl(),
        "falsecolor" => new FalseColorControl(),
        "zebra" => new ZebraControl(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [AvaloniaTest]
    [TestCase("waveform", "detach")]
    [TestCase("waveform", "clear")]
    [TestCase("waveform", "reuse")]
    [TestCase("histogram", "detach")]
    [TestCase("histogram", "clear")]
    [TestCase("histogram", "reuse")]
    [TestCase("vectorscope", "detach")]
    [TestCase("vectorscope", "clear")]
    [TestCase("vectorscope", "reuse")]
    [TestCase("falsecolor", "detach")]
    [TestCase("falsecolor", "clear")]
    [TestCase("falsecolor", "reuse")]
    [TestCase("zebra", "detach")]
    [TestCase("zebra", "clear")]
    [TestCase("zebra", "reuse")]
    public async Task Scope(string kind, string change)
    {
        ScopeControlBase scope = CreateScope(kind);
        scope.AxisMargin = 0;
        using var source = Ref<BtlBitmap>.Create(Source(SKColors.Black));
        using var replacement = Ref<BtlBitmap>.Create(Source(SKColors.White));
        using var scene = new Scene(scope);
        async Task Publish(Ref<BtlBitmap> frame)
        {
            scope.SourceBitmap = frame;
            scope.Refresh();
            await HeadlessTestHelpers.WaitUntilAsync(() => frame.RefCount == 1, TestLimits.Hang, "Scope render");
        }

        byte[] empty;
        using (var emptyPicture = scene.Record())
            empty = Play(emptyPicture);
        await Publish(source);
        object? drawn = typeof(ScopeControlBase)
            .GetProperty("DisplayBitmap", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(scope);
        Assert.That(drawn, Is.Not.Null, $"{kind} has no display bitmap.");
        HdrOverlayPictureSourceTests.AssertDrawnBitmapIsNotDisposable((IImage)drawn!, kind);
        using var picture = scene.Record();
        var before = Play(picture);
        Assert.That(before.AsSpan().SequenceEqual(empty), Is.False, $"{kind} drew nothing on its first picture.");
        if (change == "detach")
        {
            scene.Layer.Children.Clear();
            HeadlessTestHelpers.Render();
        }
        else if (change == "clear")
        {
            scope.SourceBitmap = null;
            scope.Refresh();
            HeadlessTestHelpers.Render();
        }
        else
        {
            await Publish(replacement);
            await Publish(replacement);
        }
        Check(picture, before, s_size);
    }

    [AvaloniaTest]
    [TestCase("detach")]
    [TestCase("resize")]
    [TestCase("shared")]
    public void Disk(string change)
    {
        var pad = new ColorBalancePad();
        using var scene = new Scene(pad);
        if (change == "shared")
        {
            scene.Layer.Children.Add(new ColorBalancePad());
            scene.Window.UpdateLayout();
        }
        using var picture = scene.Record();
        var before = Play(picture);
        if (change == "resize")
        {
            pad.Width = Side / 2;
            scene.Window.UpdateLayout();
            using var resized = scene.Record();
        }
        else
        {
            scene.Layer.Children.Remove(pad);
            if (change == "shared")
            {
                Check(picture, before, s_size);
                scene.Layer.Children.Clear();
            }
        }
        Check(picture, before, s_size);
    }

    private sealed class Pane(PanePlace place) : Control
    {
        public override void Render(DrawingContext context) => place.Draw(context, 1);
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public void Dock(int scale)
    {
        var tool = new Border { Background = Brushes.Red };
        Assert.That(DockPicture.Take(tool), Is.Null);
        using var scene = new Scene(tool);
        scene.Window.SetRenderScaling(scale);
        scene.Window.UpdateLayout();
        var place = new PanePlace(null!) { Edges = PaneEdges.At(new Rect(0, 0, Side, Side)) };
        place.Keep(DockPicture.Take(tool));
        var size = new PixelSize(Side * scale, Side * scale);
        Assert.That(place.Picture?.PixelSize, Is.EqualTo(size));
        scene.Layer.Children.Clear();
        scene.Layer.Children.Add(new Pane(place));
        scene.Window.UpdateLayout();
        using var picture = scene.Record();
        var before = Play(picture);
        place.Keep(null);
        Check(picture, before, size);
    }

    private sealed class RealPicking : IDisposable
    {
        private readonly BackgroundRemovalTestHost _host;

        private RealPicking(BackgroundRemovalTestHost host, EditViewModel editor, SubjectPickingSession session)
        {
            _host = host;
            Editor = editor;
            Session = session;
        }

        public EditViewModel Editor { get; }

        public SubjectPickingSession Session { get; }

        public static async Task<RealPicking> OpenAsync()
        {
            var host = new BackgroundRemovalTestHost(canPick: true);
            host.Models.Open();
            try
            {
                (_, var scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("subject-pick", 640, 480);
                var video = host.CreateVideoObject("people");
                var effect = new BackgroundRemoval();
                ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(effect);
                await TestShell.AddElementAsync(editor, () => video, MediaTime.Zero, MediaTime.FromSeconds(2));
                ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(scene.Children.Single());
                var mattes = (BackgroundRemovalSession)editor.GetService(typeof(BackgroundRemovalSession))!;
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return mattes.IsSettled;
                }, TestLimits.Hang, "The mattes did not settle.");
                await RenderPreviewAsync(editor);
                editor.Player.StartPickingSubjects(effect);
                SubjectPickingSession session = editor.Player.SubjectPicking.Value!;
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return session.Scene != null && session.Settled.IsCompleted;
                }, TestLimits.Hang, "The picked frame did not show.");
                return new RealPicking(host, editor, session);
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        public Task UntilAsync(Func<bool> condition, string message)
            => HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return condition();
            }, TestLimits.Hang, message);

        public void Dispose()
        {
            if (!Session.IsDisposed)
                Editor.Player.FinishPickingSubjects();
            HeadlessTestHelpers.Settle();
            _host.Dispose();
        }
    }

    private static async Task RenderPreviewAsync(EditViewModel editor)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult());
        editor.Player.QueuePreviewRender();
        await rendered.Task.WaitAsync(TestLimits.Hang);
        HeadlessTestHelpers.Render();
    }

    [AvaloniaTest]
    public async Task SubjectPick_picture_is_replaced()
    {
        using var picking = await RealPicking.OpenAsync();
        var overlay = new SubjectPickOverlay();
        using var scene = new Scene(overlay);
        SubjectPickingSession session = picking.Session;
        Action changed = () => overlay.Show(session.Scene, Matrix.Identity);
        session.Changed += changed;
        try
        {
            overlay.Show(session.Scene, Matrix.Identity);
            HeadlessTestHelpers.Render();
            using var picture = scene.Record();
            var before = Play(picture);
            var freed = new PixelSize(session.Scene!.Size.Width, session.Scene.Size.Height);
            object first = session.Scene.Picture;
            picking.Editor.Player.ApplyTimecodeSeek(MediaTime.FromSeconds(1));
            await picking.UntilAsync(
                () => session.Scene is { } now && !ReferenceEquals(now.Picture, first) && session.Settled.IsCompleted,
                "The picture of the next frame did not show.");
            HeadlessTestHelpers.Render();
            Check(picture, before, freed);
        }
        finally
        {
            session.Changed -= changed;
        }
    }

    [AvaloniaTest]
    public async Task SubjectPick_ending_lets_the_picture_go()
    {
        using var picking = await RealPicking.OpenAsync();
        var overlay = new SubjectPickOverlay();
        using var scene = new Scene(overlay);
        SubjectPickingSession session = picking.Session;
        Action changed = () => overlay.Show(session.Scene, Matrix.Identity);
        session.Changed += changed;
        try
        {
            overlay.Show(session.Scene, Matrix.Identity);
            HeadlessTestHelpers.Render();
            using var picture = scene.Record();
            var before = Play(picture);
            var freed = new PixelSize(session.Scene!.Size.Width, session.Scene.Size.Height);
            picking.Editor.Player.FinishPickingSubjects();
            Assert.That(session.IsDisposed, Is.True);
            HeadlessTestHelpers.Render();
            Check(picture, before, freed);
        }
        finally
        {
            session.Changed -= changed;
        }
    }

    [AvaloniaTest]
    public async Task CutoutBrush_red_is_replaced_by_a_stroke_and_let_go_of_at_the_end()
    {
        using var picking = await RealPicking.OpenAsync();
        picking.Editor.Player.StartBrush(picking.Session.Effect);
        CutoutBrushSession session = picking.Editor.Player.CutoutBrush.Value!;
        var overlay = new CutoutBrushOverlay();
        using var scene = new Scene(overlay);
        Action changed = () => overlay.Show(session.Scene, Matrix.Identity, null);
        session.Changed += changed;
        try
        {
            await picking.UntilAsync(() => session.Scene != null && session.Settled.IsCompleted, "The frame to paint on did not show.");
            overlay.Show(session.Scene, Matrix.Identity, null);
            HeadlessTestHelpers.Render();
            using var first = scene.Record();
            var before = Play(first);
            object red = session.Scene!.Removed;
            var freed = new PixelSize(session.Scene.Removed.PixelSize.Width, session.Scene.Removed.PixelSize.Height);

            session.Removes = true;
            session.Begin(0.3f, 0.5f, turnsRound: false);
            session.Extend(0.4f, 0.5f);
            HeadlessTestHelpers.Render();
            Assert.That(session.Scene!.Removed, Is.Not.SameAs(red));
            Check(first, before, freed);

            using var painted = scene.Record();
            var stroke = Play(painted);
            Assert.That(stroke, Is.Not.EqualTo(before), "the stroke shows while it is painted");
            picking.Editor.Player.CancelBrush();
            HeadlessTestHelpers.Render();
            Check(painted, stroke, freed);
        }
        finally
        {
            session.Changed -= changed;
        }
    }

    private sealed record TintRecording(SKPicture Picture, byte[] Before, WeakReference Mask, PixelSize MaskSize);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(TintRecording Recording, Scene Scene)> RecordTintAndEndPickingAsync()
    {
        RealPicking picking = await RealPicking.OpenAsync();
        var overlay = new SubjectPickOverlay();
        var scene = new Scene(overlay);
        SubjectPickingSession session = picking.Session;
        Action changed = () => overlay.Show(session.Scene, Matrix.Identity);
        session.Changed += changed;
        overlay.Show(session.Scene, Matrix.Identity);
        session.Click(0.25f, 0.5f, asksToTakeAway: false);
        await picking.UntilAsync(
            () => session.Scene is { } shown && shown.Picked.Count > 0 && session.Settled.IsCompleted,
            "The picked subject mask did not show.");
        HeadlessTestHelpers.Render();
        SKPicture picture = scene.Record();
        byte[] before = Play(picture);
        var mask = session.Scene!.Picked[0].Mask;
        var recording = new TintRecording(picture, before, new WeakReference(mask), new PixelSize(mask.Width, mask.Height));
        picking.Editor.Player.FinishPickingSubjects();
        session.Changed -= changed;
        overlay.Show(null, default);
        HeadlessTestHelpers.Render();
        picking.Dispose();
        await TestReset.ResetShellAsync();
        return (recording, scene);
    }

    [AvaloniaTest]
    public async Task SubjectPick_tint_survives_collection_of_its_mask()
    {
        var (recording, scene) = await RecordTintAndEndPickingAsync();
        using (scene)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return !recording.Mask.IsAlive;
            }, TestLimits.Hang, "The mask of the tint was not collected.");
            using (recording.Picture)
                Check(recording.Picture, recording.Before, recording.MaskSize);
        }
    }
}

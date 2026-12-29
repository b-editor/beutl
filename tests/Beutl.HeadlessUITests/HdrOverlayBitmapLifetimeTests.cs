using System.Reflection;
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
using Beutl.Editor.Components.ColorScopesTab.Views.Scopes;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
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

    [AvaloniaTest]
    [TestCase(false, "detach")]
    [TestCase(false, "clear")]
    [TestCase(false, "reuse")]
    [TestCase(true, "detach")]
    [TestCase(true, "clear")]
    [TestCase(true, "reuse")]
    public async Task Scope(bool falseColor, string change)
    {
        ScopeControlBase scope = falseColor ? new FalseColorControl() : new WaveformControl();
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

        await Publish(source);
        using var picture = scene.Record();
        var before = Play(picture);
        if (change == "detach")
        {
            scene.Layer.Children.Clear();
            HeadlessTestHelpers.Render();
        }
        else if (change == "clear")
        {
            scope.SourceBitmap = null;
            scope.Refresh();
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
}

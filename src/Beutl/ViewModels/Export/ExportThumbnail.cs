using Beutl.Controls;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using SkiaSharp;

namespace Beutl.ViewModels.Export;

// The pictures of the export panel: frames of the scene as the export would fit them into the output. It has a small renderer
// of its own while the panel is open, so that the preview stays where it is.
internal sealed class ExportThumbnail(EditViewModel editor) : IDisposable
{
    private const float Width = 808;

    private readonly ILogger _logger = Log.CreateLogger<ExportThumbnail>();
    // Used on the render thread only.
    private SceneRenderer? _renderer;
    private PixelSize _rendererSize;
    private (MediaTime Time, PixelSize Output, FrameFitMode Fit)? _wanted;
    private bool _isDrawing;
    private bool _isTaken;
    private bool _isDisposed;

    public ReactivePropertySlim<Avalonia.Media.IImage?> Image { get; } = new();

    // Shows the frame at the time. While one is drawn, only the last one that was asked for is drawn after it.
    public void Show(MediaTime time, PixelSize output, FrameFitMode fit)
    {
        _wanted = (time, output, fit);
        if (!_isDrawing) _ = DrawAsync();
    }

    // Hands out the picture that shows, which then stays as it is when another takes its place.
    public Avalonia.Media.IImage? Take()
    {
        _isTaken = true;
        return Image.Value;
    }

    public void Close()
    {
        _wanted = null;
        RenderThread.Dispatcher.Dispatch(() =>
        {
            _renderer?.Dispose();
            _renderer = null;
        });
    }

    // The frame at the time, or null when it cannot be drawn.
    public async Task<Avalonia.Media.IImage?> RenderAsync(MediaTime time, PixelSize output, FrameFitMode fit)
    {
        try
        {
            Scene scene = editor.Scene;
            PixelSize size = scene.FrameSize.Value;
            float scale = Math.Min(1, Width / Math.Max(1, size.Width));
            FontManager fonts = editor.GetRequiredService<FontManager>();
            DecoderRegistry decoders = editor.GetRequiredService<DecoderRegistry>();
            using Bitmap picture = await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                if (_renderer is null || _rendererSize != size)
                {
                    _renderer?.Dispose();
                    _renderer = ExportRendererFactory.Create(scene, fonts, decoders, scale);
                    _rendererSize = size;
                }

                _renderer.Render(_renderer.Compositor.EvaluateGraphics(time));
                using Bitmap frame = _renderer.Snapshot();
                using Bitmap shown = frame.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
                return fit == FrameFitMode.Letterbox
                    ? AddBars(shown, output)
                    : FittedFrameProvider.Fit(shown, new PixelSize(output.Width / 2, output.Height / 2), fit);
            });
            return picture.ToAvaWriteableBitmap();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A picture of the export panel could not be drawn.");
            return null;
        }
    }

    // The whole frame in the shape of the output. The export leaves the bars to the encoder.
    private static Bitmap AddBars(Bitmap frame, PixelSize output)
    {
        double shape = (double)output.Width / output.Height / ((double)frame.Width / frame.Height);
        // A pixel more or less comes from the rounding.
        if (!(Math.Abs(shape - 1) > 0.01)) return frame.Clone();

        float scale = Math.Min(1, Width / Math.Max(output.Width, output.Height));
        SKBitmap picture = frame.SKBitmap;
        var whole = new SKBitmap(picture.Info.WithSize(
            Math.Max(1, (int)Math.Round(output.Width * scale)), Math.Max(1, (int)Math.Round(output.Height * scale))));
        using (var canvas = new SKCanvas(whole))
        using (SKImage image = SKImage.FromBitmap(picture))
        {
            float fit = Math.Min((float)whole.Width / picture.Width, (float)whole.Height / picture.Height);
            var size = new SKSize(picture.Width * fit, picture.Height * fit);
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(
                image, SKRect.Create((whole.Width - size.Width) / 2, (whole.Height - size.Height) / 2, size.Width, size.Height),
                new SKSamplingOptions(SKFilterMode.Linear));
        }

        return Bitmap.FromFixedLayout(whole);
    }

    private async Task DrawAsync()
    {
        _isDrawing = true;
        try
        {
            while (!_isDisposed && _wanted is { } wanted)
            {
                _wanted = null;
                Avalonia.Media.IImage? picture = await RenderAsync(wanted.Time, wanted.Output, wanted.Fit);
                if (picture is null) return;

                if (!_isDisposed) Replace(picture);
                else (picture as IDisposable)?.Dispose();
            }
        }
        finally
        {
            _isDrawing = false;
        }
    }

    // One that was handed out belongs to who took it.
    private void Replace(Avalonia.Media.IImage? picture)
    {
        Avalonia.Media.IImage? before = Image.Value;
        Image.Value = picture;
        if (!_isTaken) (before as IDisposable)?.Dispose();
        _isTaken = false;
    }

    public void Dispose()
    {
        _isDisposed = true;
        Close();
        Replace(null);
    }
}

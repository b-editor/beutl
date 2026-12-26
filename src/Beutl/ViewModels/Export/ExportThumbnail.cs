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
                    ? shown.Clone()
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

    private async Task DrawAsync()
    {
        _isDrawing = true;
        try
        {
            while (!_isDisposed && _wanted is { } wanted)
            {
                _wanted = null;
                Avalonia.Media.IImage? picture = await RenderAsync(wanted.Time, wanted.Output, wanted.Fit);
                if (_isDisposed || picture is null) return;

                Avalonia.Media.IImage? before = Image.Value;
                Image.Value = picture;
                if (!_isTaken) (before as IDisposable)?.Dispose();
                _isTaken = false;
            }
        }
        finally
        {
            _isDrawing = false;
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        Close();
    }
}

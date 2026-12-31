using Beutl.Controls;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services.OtherComputers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// The pictures of the export panel: frames of the scene as the export would fit them into the output. It has a small renderer
// of its own while the panel is open, so that the preview stays where it is. Of a scene on another computer there is one frame only.
internal sealed class ExportThumbnail(IExportEditor editor) : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ExportThumbnail>();
    // Used on the render thread only.
    private SceneRenderer? _renderer;
    private PixelSize _rendererSize;
    private (MediaTime Time, PixelSize Output, FrameFitMode Fit)? _wanted;
    // How many pictures have been asked for, and which of them is the one that shows.
    private int _asked;
    private int _shown;
    private bool _isDrawing;
    private bool _isTaken;
    private bool _isDisposed;

    public ReactivePropertySlim<Avalonia.Media.IImage?> Image { get; } = new();

    // Shows the frame at the time. While one is drawn, only the last one that was asked for is drawn after it.
    public void Show(MediaTime time, PixelSize output, FrameFitMode fit)
    {
        _wanted = (time, output, fit);
        _asked++;
        if (!_isDrawing) _ = DrawAsync();
    }

    // Hands out the picture that shows, which then stays as it is when another takes its place. Null while it is not the one that
    // was asked for last, which waits, is being drawn or could not be drawn.
    public Avalonia.Media.IImage? Take()
    {
        if (_shown != _asked || Image.Value is not { } picture) return null;

        _isTaken = true;
        return picture;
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
            if (editor.Elsewhere is { } elsewhere) return elsewhere.Picture.Value is { } file ? await Task.Run(() => Fit(file, output, fit)) : null;

            Scene scene = editor.Scene;
            PixelSize size = scene.FrameSize.Value;
            FontManager fonts = editor.GetRequiredService<FontManager>();
            DecoderRegistry decoders = editor.GetRequiredService<DecoderRegistry>();
            using Bitmap picture = await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                if (_renderer is null || _rendererSize != size)
                {
                    _renderer?.Dispose();
                    _renderer = ExportRendererFactory.Create(scene, fonts, decoders, ExportPicture.GetScale(size));
                    _rendererSize = size;
                }

                return ExportPicture.Draw(_renderer, time, output, fit);
            });
            return picture.ToAvaBitmap();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A picture of the export panel could not be drawn.");
            return null;
        }
    }

    private static Avalonia.Media.IImage Fit(string file, PixelSize output, FrameFitMode fit)
    {
        using Bitmap frame = Bitmap.FromFile(file);
        using Bitmap picture = ExportPicture.Fit(frame, output, fit);
        return picture.ToAvaBitmap();
    }

    private async Task DrawAsync()
    {
        _isDrawing = true;
        try
        {
            while (!_isDisposed && _wanted is { } wanted)
            {
                _wanted = null;
                int asked = _asked;
                Avalonia.Media.IImage? picture = await RenderAsync(wanted.Time, wanted.Output, wanted.Fit);
                // Another one can be wanted meanwhile, as when the file of this one has given way to a newer one.
                if (picture is null) continue;

                if (!_isDisposed)
                {
                    _shown = asked;
                    Replace(picture);
                }
                else
                {
                    (picture as IDisposable)?.Dispose();
                }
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

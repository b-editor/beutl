using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.CaptionTemplates;

// The picture of a template: the one saved with it, else a sample drawn when the picker first shows it. It is on the ground of
// the library's pictures, as most captions are too bright to be read on that of a light theme.
internal sealed class CaptionTemplateThumbnail(
    CaptionTemplate template, SceneRenderServices services, CancellationToken cancellationToken) : IAnimatedThumbnailSource, IDisposable
{
    private static readonly Rect s_frame = new(0, 0, 320, 180);

    // A saved picture ends where the text does.
    private static readonly Rect s_room = s_frame.Deflate(new Thickness(36, 30));

    private static readonly IBrush s_backdrop = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(LibraryThumbnailSamples.BackdropTop.ToAvaColor(), 0),
            new GradientStop(LibraryThumbnailSamples.BackdropBottom.ToAvaColor(), 1),
        },
    }.ToImmutable();

    private readonly ILogger _logger = Log.CreateLogger<CaptionTemplateThumbnail>();
    private bool _requested;
    private Bitmap? _picture;

    public IImage? Still { get; private set; }

    public AnimatedThumbnailFrames? Frames => null;

    public event EventHandler? Changed;

    public IDisposable RequestStill()
    {
        if (!_requested)
        {
            _requested = true;
            _ = LoadAsync();
        }

        return Disposable.Empty;
    }

    public IDisposable RequestFrames() => Disposable.Empty;

    // Once cancellationToken has been canceled, so that no other picture comes in.
    public void Dispose()
    {
        Still = null;
        Changed?.Invoke(this, EventArgs.Empty);
        _picture?.Dispose();
        _picture = null;
    }

    private async Task LoadAsync()
    {
        try
        {
            byte[]? png = template.Preview
                ?? (CreateSample() is { } sample ? await ObjectTemplatePreviewRenderer.RenderPngAsync(services, sample, cancellationToken) : null);
            if (png is null) return;

            Bitmap picture = await Task.Run(() => new Bitmap(new MemoryStream(png)), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                picture.Dispose();
                return;
            }

            _picture = picture;
            Still = PutOnBackdrop(picture);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // The template can still be chosen by its name.
            _logger.LogWarning(ex, "Could not show a picture of the caption template {Id}.", template.Descriptor.Id);
        }
    }

    private ICoreSerializable? CreateSample()
    {
        var cue = new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(2), GraphicsStrings.TextBlock);
        return template.CreateElements(cue, new CaptionElementContext(0, template.Descriptor.Name))[0].Source switch
        {
            ElementSource.EngineObject source => source.Factory(),
            ElementSource.ElementTemplate source => source.Factory(),
            ElementSource.ElementSetTemplate source => source.Factory(),
            _ => null,
        };
    }

    private static DrawingImage PutOnBackdrop(Bitmap picture)
    {
        Size size = Stretch.Uniform.CalculateSize(s_room.Size, picture.Size);
        return new DrawingImage(new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = s_backdrop, Geometry = new RectangleGeometry(s_frame) },
                new ImageDrawing { ImageSource = picture, Rect = s_room.CenterRect(new Rect(size)) },
            },
        });
    }
}

using Avalonia;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using SkiaSharp;
using AvaMatrix = Avalonia.Matrix;
using Bitmap = Beutl.Media.Bitmap;
using Point = Beutl.Graphics.Point;
using Size = Beutl.Graphics.Size;

namespace Beutl.Views;

// While a video or an image is selected that is larger than the frame, the rest of it is there as well, only darker.
public partial class PlayerView
{
    // It is dark, and mostly smaller than that on the screen.
    private const int CroppedPictureSide = 960;
    // In pixels of the frame. What reaches out of it for less says nothing.
    private const float LeastCropped = 4;
    private static readonly TimeSpan s_croppedPictureDelay = TimeSpan.FromMilliseconds(120);

    private int _croppedPictureGeneration;
    // From fractions of the picture to the frame.
    private AvaMatrix _croppedPicturePlacement;
    // What the picture that is shown is of.
    private volatile Drawable? _croppedDrawable;

    private void SubscribeCroppedPicture(PlayerViewModel viewModel)
    {
        IEditorSelection selection = viewModel.EditViewModel.GetRequiredService<IEditorSelection>();
        IObservable<int> changes = selection.SelectedObject.Select(static _ => 0)
            .Merge(selection.SelectedElements.CollectionChangedAsObservable().Select(static _ => 0));
        changes.Merge(viewModel.IsPlaying.Select(static _ => 0))
            .Merge(viewModel.AreEditingHandlesShown.Select(static _ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (FindCroppable(viewModel) is null) HideCroppedPicture();
            })
            .DisposeWith(_disposables);
        // Reading a picture is not for every step while one looks for a place.
        changes.Merge(viewModel.AfterRendered.Select(static _ => 0))
            .Merge(viewModel.IsPlaying.Select(static _ => 0))
            .Merge(viewModel.AreEditingHandlesShown.Select(static _ => 0))
            .Throttle(s_croppedPictureDelay)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => ShowCroppedPicture(viewModel))
            .DisposeWith(_disposables);
        // On the render thread, where the frame has just been drawn: while it is dragged, the picture goes along at once.
        viewModel.AfterRendered.Subscribe(_ =>
            {
                SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
                if (_croppedDrawable is not { } drawable || renderer.IsDisposed
                    || PlayerViewModel.FindCorners(renderer, drawable, viewModel.EditViewModel.Scene.FrameSize.Value.ToSize(1)) is not { } corners)
                {
                    return;
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_croppedDrawable, drawable)) return;

                    _croppedPicturePlacement = ToPlacement(corners);
                    PlaceCroppedPicture();
                });
            })
            .DisposeWith(_disposables);
        Disposable.Create(HideCroppedPicture).DisposeWith(_disposables);
    }

    // The video or the image of the element that is selected alone.
    private static Drawable? FindCroppable(PlayerViewModel viewModel)
        => viewModel is { IsPlaybackActive: false, AreEditingHandlesShown.Value: true }
            && viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedElements is [Element element]
            && element.Range.Contains(viewModel.DisplayedTime)
            ? element.Objects.OfType<Drawable>().FirstOrDefault(static drawable => drawable is SourceVideo or SourceImage)
            : null;

    private void HideCroppedPicture()
    {
        _croppedPictureGeneration++;
        _croppedDrawable = null;
        croppedPictureOverlay.Show(null);
    }

    private void ShowCroppedPicture(PlayerViewModel viewModel)
    {
        if (!ReferenceEquals(DataContext, viewModel) || FindCroppable(viewModel) is not { } drawable)
        {
            HideCroppedPicture();
            return;
        }

        int generation = ++_croppedPictureGeneration;
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = viewModel.EditViewModel.Scene.FrameSize.Value.ToSize(1);
        _ = ReadAsync();

        async Task ReadAsync()
        {
            try
            {
                (SKBitmap Picture, Point[] Corners)? read = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed ? null : ReadCropped(renderer, drawable, frame));
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    using SKBitmap? picture = read?.Picture;
                    if (generation != _croppedPictureGeneration) return;
                    if (read is not { Corners: { } corners } || picture is null)
                    {
                        HideCroppedPicture();
                        return;
                    }

                    _croppedPicturePlacement = ToPlacement(corners);
                    _croppedDrawable = drawable;
                    croppedPictureOverlay.Show(
                        new Avalonia.Media.Imaging.Bitmap(
                            PixelFormat.Bgra8888, AlphaFormat.Premul, picture.GetPixels(), new Avalonia.PixelSize(picture.Width, picture.Height),
                            new Avalonia.Vector(96, 96), picture.RowBytes));
                    PlaceCroppedPicture();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to read what the frame leaves out of a picture.");
            }
        }
    }

    private static AvaMatrix ToPlacement(Point[] corners)
        => new(
            corners[1].X - corners[0].X, corners[1].Y - corners[0].Y, corners[3].X - corners[0].X, corners[3].Y - corners[0].Y,
            corners[0].X, corners[0].Y);

    private void PlaceCroppedPicture()
    {
        if (!croppedPictureOverlay.IsShown) return;

        if (DataContext is not PlayerViewModel viewModel || ViewportTransform is not { } viewport
            || image.TransformToVisual(croppedPictureOverlay) is not { } toOverlay)
        {
            return;
        }

        AvaMatrix fromFrame = viewport.FrameToPreview * toOverlay;
        Beutl.Media.PixelSize frame = viewModel.EditViewModel.Scene.FrameSize.Value;
        croppedPictureOverlay.Place(_croppedPicturePlacement * fromFrame, new Avalonia.Rect(0, 0, frame.Width, frame.Height).TransformToAABB(fromFrame));
    }

    // For the render thread. Null for a picture that the frame shows all of.
    private static (SKBitmap, Point[])? ReadCropped(SceneRenderer renderer, Drawable drawable, Size frame)
    {
        if (PlayerViewModel.FindCorners(renderer, drawable, frame) is not { } corners
            || !corners.Any(corner => corner.X < -LeastCropped || corner.Y < -LeastCropped || corner.X > frame.Width + LeastCropped || corner.Y > frame.Height + LeastCropped))
        {
            return null;
        }

        switch (renderer.TryGetRenderedDrawableResource(drawable))
        {
            case SourceVideo.Resource { Source: { IsDisposed: false } video } resource:
                if (!video.Read(video.GetFrameIndex(resource.SourcePosition), out Ref<Bitmap>? read)) return null;
                using (read) return (Shrink(read.Value), corners);
            case SourceImage.Resource { Source: { IsDisposed: false, Bitmap: { } still } }:
                return (Shrink(still), corners);
            default:
                return null;
        }
    }

    private static SKBitmap Shrink(Bitmap picture)
    {
        float scale = Math.Min(1, CroppedPictureSide / (float)Math.Max(picture.Width, picture.Height));
        var small = new SKBitmap(new SKImageInfo(
            Math.Max(1, (int)(picture.Width * scale)), Math.Max(1, (int)(picture.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul,
            SKColorSpace.CreateSrgb()));
        using var canvas = new SKCanvas(small);
        using SKImage source = SKImage.FromBitmap(picture.SKBitmap);
        canvas.DrawImage(source, new SKRect(0, 0, small.Width, small.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return small;
    }
}

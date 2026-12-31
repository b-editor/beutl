using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.ViewModels;
using AvaMatrix = Avalonia.Matrix;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;

namespace Beutl.Views;

// What the preview draws while a cutout is corrected: the picture with what goes in red, and the brush. It lies outside the frame panel, so
// that the outline of the brush keeps its width at any zoom. It is on a picture, so its colors do not follow the theme.
public sealed class CutoutBrushOverlay : Control
{
    private static readonly IPen s_shadow = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(140, 0, 0, 0)), 3.5);
    private static readonly IPen s_keeps = new ImmutablePen(Brushes.White, 1.75);
    private static readonly IPen s_removes = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x70)), 1.75);

    private CutoutBrushScene? _scene;
    private AvaMatrix _toOverlay;
    private (AvaPoint At, float RadiusX, float RadiusY, bool Removes)? _brush;

    public CutoutBrushOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    // What is drawn, for tests.
    internal CutoutBrushScene? Scene => _scene;

    internal (AvaPoint At, float RadiusX, float RadiusY, bool Removes)? Brush => _brush;

    // toOverlay maps the pixels that the picture is drawn by to this control. The brush is on the picture, as shares of its size.
    internal void Show(CutoutBrushScene? scene, AvaMatrix toOverlay, (AvaPoint At, float RadiusX, float RadiusY, bool Removes)? brush)
    {
        _scene = scene;
        _toOverlay = toOverlay;
        _brush = brush;
        HdrOverlay.InvalidateVisual(this);
    }

    public override void Render(DrawingContext context)
    {
        if (_scene is not { } scene) return;

        var area = new AvaRect(0, 0, scene.Size.Width, scene.Size.Height);
        using (context.PushTransform(_toOverlay))
        {
            context.DrawImage(scene.Picture, new AvaRect(scene.Picture.Size), area);
            context.DrawImage(scene.Removed, new AvaRect(scene.Removed.Size), area);
        }

        if (_brush is not var (at, radiusX, radiusY, removes)) return;

        // The transform is on the shape and not on the pen, so that a turned or scaled picture has the same outline.
        var outline = new EllipseGeometry(new AvaRect(
            (at.X - radiusX) * area.Width, (at.Y - radiusY) * area.Height, 2 * radiusX * area.Width, 2 * radiusY * area.Height))
        {
            Transform = new MatrixTransform(_toOverlay),
        };
        context.DrawGeometry(null, s_shadow, outline);
        context.DrawGeometry(null, removes ? s_removes : s_keeps, outline);
    }
}

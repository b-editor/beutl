using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Beutl.Controls;
using Beutl.Media.Mattes;
using Beutl.ViewModels;
using AvaMatrix = Avalonia.Matrix;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;

namespace Beutl.Views;

// What the preview draws while subjects are picked. It lies outside the frame panel, so that the dots keep their size at any zoom.
// The dots are on a picture, so their colors do not follow the theme.
public sealed class SubjectPickOverlay : Control
{
    internal const double PickedOpacity = 0.62;
    internal const double HoveredOpacity = 0.38;
    private const double DotRadius = 6;

    private static readonly IBrush s_adds = Brushes.White;
    private static readonly IBrush s_takesAway = new ImmutableSolidColorBrush(Color.FromRgb(0xF0, 0x55, 0x5C));
    private static readonly IPen s_ring = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(178, 0, 0, 0)), 1.5);

    // The tint of each mask, which is made once.
    private readonly ConditionalWeakTable<BackgroundMatte, Bitmap> _tints = [];
    private Color _tintColor;
    private SubjectPickScene? _scene;
    private AvaMatrix _toOverlay;

    public SubjectPickOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => HdrOverlay.InvalidateVisual(this);
    }

    // What is drawn, and where the dots are, for tests.
    internal SubjectPickScene? Scene => _scene;

    internal IReadOnlyList<(AvaPoint At, bool Adds)> Dots
        => _scene is { } scene
            ?
            [
                .. scene.Dots.Select(dot => (new AvaPoint(dot.X * scene.Size.Width, dot.Y * scene.Size.Height) * _toOverlay, dot.Adds)),
            ]
            : [];

    // toOverlay maps the pixels that the picture is drawn by to this control.
    internal void Show(SubjectPickScene? scene, AvaMatrix toOverlay)
    {
        _scene = scene;
        _toOverlay = toOverlay;
        HdrOverlay.InvalidateVisual(this);
    }

    public override void Render(DrawingContext context)
    {
        if (_scene is not { } scene) return;

        var area = new AvaRect(0, 0, scene.Size.Width, scene.Size.Height);
        using (context.PushTransform(_toOverlay))
        {
            context.DrawImage(scene.Picture, new AvaRect(scene.Picture.Size), area);
            foreach ((int _, BackgroundMatte mask) in scene.Picked)
                Tint(context, mask, area, PickedOpacity);
            if (scene.Hovered is { } hovered)
                Tint(context, hovered, area, HoveredOpacity);
        }

        foreach ((AvaPoint at, bool adds) in Dots)
        {
            context.DrawEllipse(adds ? s_adds : s_takesAway, s_ring, at, DotRadius, DotRadius);
        }
    }

    private void Tint(DrawingContext context, BackgroundMatte mask, AvaRect area, double opacity)
    {
        Color accent = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? found) && found is Color color
            ? color
            : Color.FromRgb(0x25, 0x63, 0xEB);
        if (accent != _tintColor)
        {
            _tints.Clear();
            _tintColor = accent;
        }

        if (!_tints.TryGetValue(mask, out Bitmap? tint))
            _tints.Add(mask, tint = CreateTint(mask, accent));

        using (context.PushOpacity(opacity))
            context.DrawImage(tint, new AvaRect(tint.Size), area);
    }

    // The accent color where the model takes the point for the subject's, with a soft edge around half of its values.
    private static unsafe Bitmap CreateTint(BackgroundMatte mask, Color color)
    {
        using var bitmap = new WriteableBitmap(
            new PixelSize(mask.Width, mask.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (ILockedFramebuffer locked = bitmap.Lock())
        {
            ReadOnlySpan<byte> values = mask.Values;
            for (int y = 0; y < mask.Height; y++)
            {
                byte* row = (byte*)locked.Address + (y * locked.RowBytes);
                for (int x = 0; x < mask.Width; x++)
                {
                    int alpha = Math.Clamp((values[(y * mask.Width) + x] - 96) * 4, 0, 255);
                    row[x * 4] = (byte)(color.B * alpha / 255);
                    row[(x * 4) + 1] = (byte)(color.G * alpha / 255);
                    row[(x * 4) + 2] = (byte)(color.R * alpha / 255);
                    row[(x * 4) + 3] = (byte)alpha;
                }
            }
        }

        return bitmap.ToImmutableBitmap();
    }
}

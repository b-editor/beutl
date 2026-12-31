using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.Narration;

// The recording that goes on, as it grows on the timeline where its element will be. The timeline sets its place.
internal sealed class NarrationTrackView : Control
{
    private static readonly IImmutableBrush s_fill = new ImmutableSolidColorBrush(
        ElementAccentColorGenerator.GenerateColor(typeof(SourceSound).FullName!).ToAvaColor());
    private static readonly IImmutableBrush s_wave = new ImmutableSolidColorBrush(Color.FromArgb(150, 0, 0, 0));
    private readonly List<float> _peaks = [];
    private double _pixelsPerSecond = 1;
    private double _viewStart;
    private double _viewEnd;

    public NarrationTrackView()
    {
        IsHitTestVisible = false;
        IsVisible = false;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        ZIndex = 5;
    }

    // Null when nothing is recorded. The rectangle is that of the element, without its width. Of the waveform, only the part between
    // viewStart and viewEnd of the timeline is drawn, as this is done again with every tick of a long recording.
    public void Show(NarrationTrack? track, Rect place, double pixelsPerSecond, double viewStart, double viewEnd)
    {
        IsVisible = track is not null;
        _peaks.Clear();
        if (track is null) return;

        _peaks.AddRange(track.Peaks);
        _pixelsPerSecond = pixelsPerSecond;
        _viewStart = viewStart - place.X;
        _viewEnd = viewEnd - place.X;
        Margin = new Thickness(place.X, place.Y, 0, 0);
        Height = place.Height;
        Width = Math.Max(2, _peaks.Count / 100d * pixelsPerSecond);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        using (context.PushClip(new RoundedRect(bounds, 4)))
        {
            context.FillRectangle(s_fill, bounds);
            // A column for each pixel, with the loudest hundredth of a second in it.
            double middle = bounds.Height / 2, perPixel = 100 / _pixelsPerSecond, end = Math.Min(bounds.Width, _viewEnd);
            var geometry = new StreamGeometry();
            using (StreamGeometryContext shape = geometry.Open())
            {
                for (int x = (int)Math.Max(0, _viewStart); x < end; x++)
                {
                    int from = (int)(x * perPixel), to = Math.Min(_peaks.Count, Math.Max(from + 1, (int)((x + 1) * perPixel)));
                    float peak = 0;
                    for (int i = from; i < to; i++) peak = Math.Max(peak, _peaks[i]);
                    double half = Math.Max(0.5, Math.Min(1, peak) * (middle - 2));
                    shape.BeginFigure(new Point(x, middle - half), isFilled: true);
                    shape.LineTo(new Point(x + 1, middle - half));
                    shape.LineTo(new Point(x + 1, middle + half));
                    shape.LineTo(new Point(x, middle + half));
                    shape.EndFigure(true);
                }
            }

            context.DrawGeometry(s_wave, null, geometry);
        }
    }
}

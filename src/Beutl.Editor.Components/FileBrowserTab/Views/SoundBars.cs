using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// A sound as bars, each as high as that part of it is loud, and how much of it has been heard.
internal sealed partial class SoundBars : Control
{
    static SoundBars()
    {
        AffectsRender<SoundBars>(PeaksProperty, BarBrushProperty, HeardBrushProperty, LineBrushProperty, ProgressProperty);
    }

    // From 0 to 1.
    [GeneratedStyledProperty]
    public partial IReadOnlyList<float>? Peaks { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? BarBrush { get; set; }

    // Over the part that has been heard.
    [GeneratedStyledProperty]
    public partial IBrush? HeardBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? LineBrush { get; set; }

    // From 0 to 1, or null while it is not played.
    [GeneratedStyledProperty]
    public partial double? Progress { get; set; }

    public override void Render(DrawingContext context)
    {
        (double width, double height) = (Bounds.Width, Bounds.Height);
        if (width <= 0 || height <= 0) return;

        double? heard = Progress is { } progress ? width * progress : null;
        if (heard is { } played && HeardBrush is { } heardBrush)
        {
            // The bars are drawn over it, and have to stand out.
            using (context.PushOpacity(0.35))
                context.FillRectangle(heardBrush, new Rect(0, 0, played, height));
        }

        if (Peaks is { Count: > 0 } peaks && BarBrush is { } barBrush)
            DrawBars(context, barBrush, peaks, width, height);
        if (heard is { } line && LineBrush is { } lineBrush)
            context.FillRectangle(lineBrush, new Rect(Math.Clamp(line - 0.5, 0, width - 1), 0, 1, height));
    }

    private static void DrawBars(DrawingContext context, IBrush brush, IReadOnlyList<float> peaks, double width, double height)
    {
        // In a row of a list there is room for few.
        double bar = width < 60 ? 1 : 2;
        int count = Math.Clamp((int)(width / (bar * 2)), 1, peaks.Count);
        double step = width / count;
        double highest = height * 0.8;
        for (int i = 0; i < count; i++)
        {
            float peak = 0;
            for (int j = peaks.Count * i / count; j < peaks.Count * (i + 1) / count; j++)
                peak = Math.Max(peak, peaks[j]);
            double length = Math.Max(bar, peak * highest);
            context.DrawRectangle(
                brush, null, new Rect((i * step) + ((step - bar) / 2), (height - length) / 2, bar, length), bar / 2, bar / 2);
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Editor.Components.Narration;

// How loud the microphone is, as a line that grows from the left: green, yellow where it gets loud, and red just below where the sound
// is cut off.
internal sealed class NarrationMeter : Control
{
    public static readonly StyledProperty<double> LevelProperty = AvaloniaProperty.Register<NarrationMeter, double>(nameof(Level));

    // Quieter than this shows as nothing.
    private const double Floor = -60;
    private const double Loud = -12;
    private const double TooLoud = -3;

    static NarrationMeter()
    {
        AffectsRender<NarrationMeter>(LevelProperty);
    }

    // From 0 to 1.
    public double Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    // How much of the line a level fills.
    internal static double GetRatio(double level)
        => level <= 0 ? 0 : Math.Clamp(((20 * Math.Log10(level)) - Floor) / -Floor, 0, 1);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        double radius = bounds.Height / 2;
        if (Find("FillOffBrush") is { } track) context.DrawRectangle(track, null, bounds, radius, radius);
        double width = bounds.Width * GetRatio(Level);
        if (width <= 0) return;

        using (context.PushClip(new RoundedRect(bounds, radius)))
        {
            Fill("SuccessBrush", 0, GetPart(Loud));
            Fill("WarningBrush", GetPart(Loud), GetPart(TooLoud));
            Fill("ErrorBrush", GetPart(TooLoud), 1);
        }

        static double GetPart(double decibels) => 1 - (decibels / Floor);

        void Fill(string brush, double from, double to)
        {
            double left = from * bounds.Width, right = Math.Min(to * bounds.Width, width);
            if (right > left && Find(brush) is { } fill) context.FillRectangle(fill, new Rect(left, 0, right - left, bounds.Height));
        }
    }

    private IBrush? Find(string key) => this.TryFindResource(key, ActualThemeVariant, out object? brush) ? brush as IBrush : null;
}

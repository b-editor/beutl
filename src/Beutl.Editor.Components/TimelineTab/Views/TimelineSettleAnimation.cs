using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Styling;
using Beutl.Controls;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Clips, inline layers, scopes and the scroll position all settle on the same curve.
internal static class TimelineSettleAnimation
{
    // Where motion is reduced the animation is over by the frame after it starts.
    private static readonly TimeSpan s_atOnce = TimeSpan.FromMilliseconds(1);

    public static Avalonia.Animation.Animation Create(Visual target, Setter[] from, Setter[] to)
    {
        return Create(target, TimeSpan.FromSeconds(0.25), FillMode.Forward, from, to);
    }

    public static Avalonia.Animation.Animation Create(
        Visual target,
        TimeSpan duration,
        FillMode fillMode,
        Setter[] from,
        Setter[] to
    )
    {
        var start = new KeyFrame { Cue = new Cue(0) };
        foreach (Setter setter in from)
        {
            start.Setters.Add(setter);
        }

        var end = new KeyFrame { Cue = new Cue(1) };
        foreach (Setter setter in to)
        {
            end.Setters.Add(setter);
        }

        return new Avalonia.Animation.Animation
        {
            Easing = new SplineEasing(0.1, 0.9, 0.2, 1.0),
            Duration = UiMotion.IsReduced(target) ? s_atOnce : duration,
            FillMode = fillMode,
            Children = { start, end },
        };
    }
}

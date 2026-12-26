using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Beutl.Controls;

// Short UI motion driven by the frames themselves: each frame writes the value for its own timestamp, so an animation
// never starts part-way through after a slow layout, and what it leaves behind is an ordinary local value.
public static partial class UiMotion
{
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(83);
    public static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(167);

    // Content that an expander opens, and what moves out of its way.
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(250);

    // Fluent's decelerate curve: quick at first, settling at the end.
    public static readonly Easing Decelerate = new SplineEasing(0, 0, 0, 1);

    // For what travels far, which Decelerate would send a third of the way before the first frame: it sets off softly, is
    // soon at its fastest and settles at the end, like something pulled into place.
    public static readonly Easing Glide = new GlideEasing();

    // How far, in device-independent pixels, something that appears moves into place.
    public const double RevealOffset = 4;

    // Starting scale of a subtle pop-in reveal (badges, status indicators).
    public const double PopStartScale = 0.92;

    private static readonly ConditionalWeakTable<Visual, object> s_runs = new();
    private static readonly ConditionalWeakTable<Visual, Transform> s_transforms = new();

    // Whether the Reduce motion setting is on for the window the target is in. Nothing travels or changes size over time
    // there: what appears still fades, in place, and what would move or resize is where it ends at once.
    public static bool IsReduced(Visual target)
    {
        return ControlConfiguration.GetConfiguration(target)?.ViewConfig.ReduceMotion.Value ?? false;
    }

    // Whether the target is shown in a window where motion is not reduced, so that what moves in it is seen moving.
    internal static bool CanMove(Visual target)
    {
        return CanFade(target) && !IsReduced(target);
    }

    // Whether the target is shown in a window, so that what fades in it is seen fading. Motion may
    // still be reduced there: appearing content fades in place even then.
    internal static bool CanFade(Visual target)
    {
        return target.IsEffectivelyVisible && TopLevel.GetTopLevel(target) is not null;
    }

    // Calls apply with eased progress from 0 to 1 on each frame, then completed. A newer run on the same target
    // supersedes this one, which then stops without calling completed. A target not in a window finishes at once.
    public static void Run(Visual target, TimeSpan duration, Action<double> apply, Action? completed = null)
    {
        Cancel(target);
        var run = new object();
        s_runs.AddOrUpdate(target, run);

        if (TopLevel.GetTopLevel(target) is not { } topLevel || duration <= TimeSpan.Zero)
        {
            Finish();
            return;
        }

        TimeSpan? start = null;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (IsCurrent(target, run))
                    topLevel.RequestAnimationFrame(Frame);
            },
            DispatcherPriority.Loaded
        );

        void Frame(TimeSpan now)
        {
            if (!IsCurrent(target, run))
                return;
            start ??= now;
            double progress = Math.Clamp((now - start.Value) / duration, 0, 1);
            if (progress >= 1)
            {
                Finish();
                return;
            }

            apply(Decelerate.Ease(progress));
            topLevel.RequestAnimationFrame(Frame);
        }

        void Finish()
        {
            s_runs.Remove(target);
            apply(1);
            completed?.Invoke();
        }
    }

    // Stops a run on the target without calling its completed callback, and takes away any transform owned by a reveal.
    public static void Cancel(Visual target)
    {
        s_runs.Remove(target);
        if (s_transforms.TryGetValue(target, out Transform? transform))
        {
            s_transforms.Remove(target);
            if (ReferenceEquals(target.RenderTransform, transform))
                target.RenderTransform = null;
        }
    }

    // Fades the target in without moving it.
    public static void FadeIn(Visual target, TimeSpan duration, Action? completed = null)
    {
        target.Opacity = 0;
        Run(target, duration, progress => target.Opacity = progress, completed);
    }

    // Fades the target out from its current opacity.
    public static void FadeOut(Visual target, TimeSpan duration, Action? completed = null)
    {
        double from = target.Opacity;
        Run(target, duration, progress => target.Opacity = from * (1 - progress), completed);
    }

    // Moves a drawn value, such as a size, from `from` to `to` over Fast. One already within tolerance of `to` settles
    // at once, and so does every one where motion is reduced.
    internal static void Tween(Visual target, double from, double to, double tolerance, Action<double> apply)
    {
        if (Math.Abs(from - to) < tolerance || IsReduced(target))
        {
            Cancel(target);
            apply(to);
            return;
        }

        Run(target, Fast, progress => apply(from + ((to - from) * progress)));
    }

    // Fades the target in while it moves down into place from just above. A target with a transform of its own, or
    // where Slides is off or motion is reduced, only fades.
    public static void Reveal(Visual target, TimeSpan duration, Action? completed = null)
    {
        Reveal(target, new Vector(0, -RevealOffset), duration, completed);
    }

    // Fades the target in while it moves into place from the given offset, as from the edge it belongs to.
    public static void Reveal(Visual target, Vector from, TimeSpan duration, Action? completed = null)
    {
        Cancel(target);
        Move(target, from, default, 0, 1, duration, completed);
    }

    // Fades the target out while it moves off to the given offset, for completed to hide it. One that is still on its
    // way in turns back from where it is.
    public static void Leave(Visual target, Vector to, TimeSpan duration, Action? completed = null)
    {
        Vector from = TakeOffset(target);
        Move(target, from, to, target.Opacity, 0, duration, completed);
    }

    // Brings back a target that is leaving, from where it is.
    public static void Return(Visual target, TimeSpan duration, Action? completed = null)
    {
        Vector from = TakeOffset(target);
        Move(target, from, default, target.Opacity, 1, duration, completed);
    }

    // Fades the target in while growing gently into place. A target with a transform of its own, or where motion is
    // reduced, only fades.
    public static void Pop(
        Visual target,
        TimeSpan duration,
        double startScale = PopStartScale,
        Action? completed = null
    )
    {
        Cancel(target);
        ScaleTransform? grow =
            target.RenderTransform is null && !IsReduced(target) ? new ScaleTransform(startScale, startScale) : null;
        Fade(
            target,
            0,
            1,
            duration,
            grow,
            (transform, progress) =>
            {
                double scale = startScale + ((1 - startScale) * progress);
                transform.ScaleX = scale;
                transform.ScaleY = scale;
            },
            completed
        );
    }

    // Where a reveal or a leave has brought the target, which ends there.
    private static Vector TakeOffset(Visual target)
    {
        Vector offset =
            s_transforms.TryGetValue(target, out Transform? transform)
            && transform is TranslateTransform move
            && ReferenceEquals(target.RenderTransform, move)
                ? new Vector(move.X, move.Y)
                : default;
        Cancel(target);
        return offset;
    }

    private static void Move(
        Visual target,
        Vector from,
        Vector to,
        double fromOpacity,
        double toOpacity,
        TimeSpan duration,
        Action? completed
    )
    {
        TranslateTransform? slide =
            target.RenderTransform is null && from != to && GetSlides(target) && !IsReduced(target)
                ? new TranslateTransform(from.X, from.Y)
                : null;
        Fade(
            target,
            fromOpacity,
            toOpacity,
            duration,
            slide,
            (transform, progress) =>
            {
                transform.X = from.X + ((to.X - from.X) * progress);
                transform.Y = from.Y + ((to.Y - from.Y) * progress);
            },
            completed
        );
    }

    // Takes the target from one opacity to another while update moves the transform it is given, if any, along.
    private static void Fade<T>(
        Visual target,
        double from,
        double to,
        TimeSpan duration,
        T? transform,
        Action<T, double> update,
        Action? completed
    )
        where T : Transform
    {
        if (transform != null)
            target.RenderTransform = transform;

        target.Opacity = from;
        Run(
            target,
            duration,
            progress =>
            {
                target.Opacity = from + ((to - from) * progress);
                // Something else (a drag, say) may have taken over the transform meanwhile.
                if (transform != null && ReferenceEquals(target.RenderTransform, transform))
                    update(transform, progress);
            },
            () =>
            {
                if (transform != null && ReferenceEquals(target.RenderTransform, transform))
                    target.RenderTransform = null;
                completed?.Invoke();
            }
        );
        // Run cancels what came before it, so the transform is recorded after it starts.
        if (transform != null && ReferenceEquals(target.RenderTransform, transform))
            s_transforms.AddOrUpdate(target, transform);
    }

    // Whether what appears inside moves into place or only fades. Off where something laid out beside it stays put
    // while it moves, such as the ports on a node's edge beside the node's rows.
    [GeneratedAttachedProperty(DefaultValue = true, Inherits = true)]
    public static partial bool GetSlides(Visual visual);

    // A critically damped spring, which never passes its end.
    private sealed class GlideEasing : Easing
    {
        // How many of the spring's time constants a move takes; what is left of the way after them is under 1%.
        private const double Span = 7;

        private static readonly double s_end = At(Span);

        public override double Ease(double progress) => At(progress * Span) / s_end;

        private static double At(double time) => 1 - ((1 + time) * Math.Exp(-time));
    }

    private static bool IsCurrent(Visual target, object run)
    {
        return s_runs.TryGetValue(target, out object? current) && ReferenceEquals(current, run);
    }
}

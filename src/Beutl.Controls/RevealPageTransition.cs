using Avalonia;
using Avalonia.Animation;

namespace Beutl.Controls;

// Swaps pages at once and reveals the new one: it fades in as it moves down into place, as the start screen's list does
// when its layout changes. The page it replaces goes at once rather than fading out under it.
public sealed class RevealPageTransition : IPageTransition
{
    public TimeSpan Duration { get; set; } = UiMotion.Normal;

    public Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        // A page left while it is still coming in stops there; the carousel hides it and resets its opacity.
        if (from != null)
            UiMotion.Cancel(from);

        if (to != null && !cancellationToken.IsCancellationRequested)
            UiMotion.Reveal(to, Duration);

        // Done at once, so that the carousel hides the old page now rather than when the reveal ends.
        return Task.CompletedTask;
    }
}

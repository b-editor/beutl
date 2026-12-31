using Beutl.Graphics.Effects;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// The preview's part in correcting the removal of a background: what is painted there is kept or removed.
internal interface IPreviewCutoutBrush
{
    // The effect that is being corrected, or null.
    IReadOnlyReactiveProperty<BackgroundRemoval?> Brushing { get; }

    void StartBrush(BackgroundRemoval effect);

    // Ends the painting and keeps the strokes.
    void FinishBrush();
}

using Beutl.Graphics.Effects;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// The preview's part in picking the subjects that an effect keeps: while it picks, a click there adds one or takes one away.
internal interface IPreviewSubjectPicker
{
    // The effect whose subjects are being picked, or null.
    IReadOnlyReactiveProperty<BackgroundRemoval?> PickingSubjects { get; }

    // The effect whose picking could not go on, or null. Starting again tries again.
    IReadOnlyReactiveProperty<BackgroundRemoval?> PickingFailed { get; }

    void StartPickingSubjects(BackgroundRemoval effect);

    // Ends picking and keeps the clicks.
    void FinishPickingSubjects();
}

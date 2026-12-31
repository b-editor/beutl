using Beutl.Editor.Services;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // Whether the video or the sound of the element stands still, as it does at a speed of 0%.
    internal ReactivePropertySlim<bool> StandsStill { get; } = new();

    private void InitializeStandsStill()
    {
        StandsStill.AddTo(_disposables);
        Model.Edited += OnEdited;
        Disposable.Create(() => Model.Edited -= OnEdited).AddTo(_disposables);
        StandsStill.Value = FreezeFrameService.StandsStill(Model);

        void OnEdited(object? sender, EventArgs e)
        {
            // A move changes nothing of it.
            if (e is not ElementEditedEventArgs) StandsStill.Value = FreezeFrameService.StandsStill(Model);
        }
    }
}

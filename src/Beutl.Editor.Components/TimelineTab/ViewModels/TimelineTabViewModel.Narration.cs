using Beutl.Editor.Components.Narration;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Narration;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Records a voice over the scene from the playhead on.
public sealed partial class TimelineTabViewModel
{
    // Null where nothing is edited, or no microphone can be used.
    internal NarrationSession? Narration { get; private set; }

    public void ToggleNarration() => Narration?.Toggle();

    private void TrackNarration()
    {
        if (EditorContext is IReadOnlyEditorContext || EditorContext.GetService<NarrationSession>() is not { } narration) return;

        Narration = narration;
        // The bar takes the place of what came of something else.
        narration.State.Skip(1).Where(static state => state != NarrationState.Off).Subscribe(_ => ShowNotice(null)).AddTo(_disposables);
        narration.State.Skip(1).Subscribe(_ => InvalidateSelectionBar()).AddTo(_disposables);
        narration.Ended += TellNarrationEnded;
        Disposable.Create(() => narration.Ended -= TellNarrationEnded).AddTo(_disposables);
    }

    private void TellNarrationEnded(NarrationResult result)
    {
        if (result.Element is { } element) SelectAndSettle([element]);
        ShowNotice(new TimelineNotice(
            result is { End: NarrationEnd.Stopped, IsClipped: false } ? TimelineNoticeKind.Done : TimelineNoticeKind.Caution,
            result.End switch
            {
                NarrationEnd.Disconnected => Strings.Narration_Disconnected,
                NarrationEnd.WriteFailed => Strings.Narration_WriteFailed,
                _ when result.IsClipped => Strings.Narration_Clipped,
                _ => Strings.Narration_Recorded,
            })
        {
            Actions = result.Element is null ? [] :
            [
                new TimelineNoticeAction(Strings.Narration_Again, () => _ = Narration!.RecordAgainAsync(result)),
                new TimelineNoticeAction(Strings.Undo, () => History.Undo()),
            ],
        });
    }
}

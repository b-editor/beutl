using System.Reactive.Linq;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// The time of the frame that the preview shows while nothing plays. Between two frames, that is the nearest one.
internal static class ShownFrame
{
    public static MediaTime GetShownTime(this IEditorContext editor)
        => Round(editor, editor.GetRequiredService<IEditorClock>().CurrentTime.Value);

    public static IObservable<MediaTime> ObserveShownTime(this IEditorContext editor)
        => editor.GetRequiredService<IEditorClock>().CurrentTime
            .CombineLatest(editor.GetRequiredService<Scene>().FrameRate.GetObservable(), (time, _) => Round(editor, time));

    private static MediaTime Round(IEditorContext editor, MediaTime time)
        => time.RoundToFrame(editor.GetRequiredService<Scene>().GetFrameRate(), MidpointRounding.AwayFromZero);
}

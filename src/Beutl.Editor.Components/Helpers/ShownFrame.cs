using System.Reactive.Linq;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// The time of the frame that the preview shows while nothing plays. Between two frames, that is the nearest one.
internal static class ShownFrame
{
    public static MediaTime GetShownTime(this IEditorContext editor)
        => Round(editor.GetService<Scene>(), editor.GetRequiredService<IEditorClock>().CurrentTime.Value);

    // Also while the editor closes, which has no scene any more then.
    public static IObservable<MediaTime> ObserveShownTime(this IEditorContext editor)
    {
        Scene scene = editor.GetRequiredService<Scene>();
        return editor.GetRequiredService<IEditorClock>().CurrentTime.CombineLatest(scene.FrameRate.GetObservable(), (time, _) => Round(scene, time));
    }

    private static MediaTime Round(Scene? scene, MediaTime time) => time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
}

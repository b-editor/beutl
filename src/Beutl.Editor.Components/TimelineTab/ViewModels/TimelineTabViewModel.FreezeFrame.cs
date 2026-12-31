using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Lets the picture of a video stand still from the playhead on.
public sealed partial class TimelineTabViewModel
{
    private static readonly int[] s_freezeFrameSeconds = [1, 2, 3, 5];

    private static readonly string[] s_freezeFrameLengths =
        [.. s_freezeFrameSeconds.Select(static seconds => string.Format(CultureInfo.CurrentCulture, ExportStrings.Seconds, seconds))];

    private EditorConfig EditorConfig => EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig;

    private FreezeFrameService FreezeFrames => new(History, EditorConfig, ExtensionGuard.RequireService<DecoderRegistry>(EditorContext));

    private MediaTime PlayheadFrame => CurrentTime.Value.RoundToFrame(Scene.GetFrameRate(), MidpointRounding.AwayFromZero);

    internal bool CanFreezeFrame(Element element) => FreezeFrameService.CanFreeze(Scene, element, PlayheadFrame);

    internal void InsertFreezeFrame(Element element)
    {
        if (CanFreezeFrame(element)) InsertFreezeFrame(element, PlayheadFrame);
    }

    private void InsertFreezeFrame(Element element, MediaTime at)
    {
        int choice = Math.Max(Array.IndexOf(s_freezeFrameSeconds, EditorConfig.LastFreezeFrameSeconds.Value), 0);
        MediaTime length = MediaTime.FromSeconds(s_freezeFrameSeconds[choice]).RoundToFrame(Scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        if (FreezeFrames.Insert(Scene, element, at, length) is not { } stills)
        {
            ShowNotice(new TimelineNotice(TimelineNoticeKind.Caution, Strings.FreezeFrame_Locked));
            return;
        }

        SelectAndSettle([stills[0]]);
        ShowNotice(new TimelineNotice(TimelineNoticeKind.Done, Strings.FreezeFrame)
        {
            Choice = new TimelineNoticeChoice(Strings.FreezeFrame_Length, s_freezeFrameLengths, choice, index =>
            {
                // An edit that was still waiting, such as a nudge, is the last step then, and closes the notice.
                long? inserted = CurrentTransaction;
                History.FlushPendingMutations();
                if (CurrentTransaction != inserted) return;

                EditorConfig.LastFreezeFrameSeconds.Value = s_freezeFrameSeconds[index];
                _isRedoingNoticed = true;
                try
                {
                    if (History.Undo()) InsertFreezeFrame(element, at);
                }
                finally
                {
                    _isRedoingNoticed = false;
                }
            }),
            Actions = [new TimelineNoticeAction(Strings.Undo, () => History.Undo())],
        });
    }

    internal void FreezeToEnd(Element element)
    {
        if (!CanFreezeFrame(element)) return;

        SelectAndSettle([FreezeFrames.FreezeToEnd(Scene, element, PlayheadFrame)[0]]);
        ShowNotice(new TimelineNotice(TimelineNoticeKind.Done, Strings.FreezeFrame_Stopped)
        {
            Actions = [new TimelineNoticeAction(Strings.Undo, () => History.Undo())],
        });
    }
}

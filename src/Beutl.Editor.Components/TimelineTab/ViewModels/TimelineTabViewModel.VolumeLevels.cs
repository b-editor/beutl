using System.Collections.Immutable;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VolumeLevelsTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Brings the voices of the selected elements to one loudness.
public sealed partial class TimelineTabViewModel
{
    private CancellationTokenSource? _leveling;

    // The one that was measured last, for tests. It does not fail.
    internal Task Leveling { get; private set; } = Task.CompletedTask;

    internal bool CanLevelVolume(Element clicked)
        => FindVolumeTargets(clicked) is { Length: > 1 } targets && targets.Any(element => !Scene.IsElementLocked(element));

    internal void LevelVolume(Element clicked, bool toAverage) => Leveling = LevelVolumeAsync(clicked, toAverage);

    internal void OpenVolumeLevels(Element clicked, bool toValue)
    {
        Element[] targets = FindVolumeTargets(clicked);
        VolumeLevelsTabViewModel.Open(EditorContext, targets, FindReference(targets, clicked), toValue);
    }

    private Element[] FindVolumeTargets(Element clicked)
        => VolumeLevels.FindTargets(Scene, _selection.SelectedElements.Contains(clicked) ? _selection.SelectedElements : [clicked]);

    // A picture that was clicked stands for its sound.
    private Element FindReference(Element[] targets, Element clicked)
        => targets.Contains(clicked) ? clicked
            : VolumeLevels.FindTargets(Scene, [clicked]).FirstOrDefault(targets.Contains) ?? targets[0];

    private async Task LevelVolumeAsync(Element clicked, bool toAverage)
    {
        Element[] targets = FindVolumeTargets(clicked);
        if (targets.Length < 2) return;

        Element reference = FindReference(targets, clicked);
        VolumeGroup[] groups = VolumeLevels.Group(targets);
        VolumeTarget target = toAverage ? VolumeTarget.Average : new VolumeTarget(groups.First(group => group.Elements.Contains(reference)));
        _leveling?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _leveling = cancellation;
        using IDisposable? activity = IToolActivityHost.Begin(EditorContext);
        using var levels = new VolumeLevels(
            Scene, targets, EditorContext.GetRequiredService<FontManager>(), ExtensionGuard.FindService<DecoderRegistry>(EditorContext));
        History.FlushPendingMutations();
        ShowProgress(0);
        // Reports come later than what they are about.
        var progress = new Progress<double>(ShowProgress);
        try
        {
            VolumeResult? result = await levels.LevelAsync(groups, target, History, progress, cancellation.Token);
            if (_leveling == cancellation) _leveling = null;
            ShowNotice(Describe(result, targets, reference));
        }
        catch (OperationCanceledException)
        {
            if (_leveling == cancellation) (_leveling, Notice.Value) = (null, null);
        }
        catch (Exception ex)
        {
            Log.CreateLogger<TimelineTabViewModel>().LogError(ex, "The volume of the selected elements could not be leveled.");
            if (_leveling == cancellation) _leveling = null;
            ShowNotice(new TimelineNotice(TimelineNoticeKind.Caution, Strings.LevelVolume_Failed));
        }

        void ShowProgress(double ratio)
        {
            if (_leveling != cancellation) return;

            ShowNotice(new TimelineNotice(
                TimelineNoticeKind.Running, string.Format(CultureInfo.CurrentCulture, Strings.LevelVolume_Measuring, $"{Math.Floor(ratio * 100):0}%"))
            {
                Actions = [new TimelineNoticeAction(Strings.Cancel, cancellation.Cancel)],
            });
        }
    }

    private TimelineNotice Describe(VolumeResult? result, Element[] targets, Element reference)
    {
        if (result is null or { Changes.Count: 0, Skipped: > 0 })
            return new TimelineNotice(TimelineNoticeKind.Caution, Strings.LevelVolume_Failed);
        if (result.Changes.Count == 0)
            return new TimelineNotice(TimelineNoticeKind.Done, Strings.LevelVolume_Even);

        return new TimelineNotice(result.Skipped > 0 ? TimelineNoticeKind.Caution : TimelineNoticeKind.Done, VolumeLevelText.Describe(result))
        {
            Actions =
            [
                new TimelineNoticeAction(Strings.Undo, () => History.Undo()),
                new TimelineNoticeAction(Strings.LevelVolume_List, () =>
                {
                    ShowNotice(null);
                    VolumeLevelsTabViewModel.Open(EditorContext, targets, reference, toValue: false);
                }),
            ],
            Labels = result.Changes.ToDictionary(change => change.Key, change => $"{VolumeLevelText.Change(change.Value)} dB"),
        };
    }
}

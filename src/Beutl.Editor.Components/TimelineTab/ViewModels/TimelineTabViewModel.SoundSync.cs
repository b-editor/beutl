using System.Collections.Immutable;
using Beutl.Editor.Services;
using Beutl.Editor.Services.SoundSync;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Puts the selected recordings of one event where their sounds fit.
public sealed partial class TimelineTabViewModel
{
    private CancellationTokenSource? _syncing;

    // The one that was started last, for tests. It does not fail.
    internal Task SyncingSound { get; private set; } = Task.CompletedTask;

    internal bool CanSyncSound() => SoundSyncer.CanSync(Scene, _selection.SelectedElements);

    internal void SyncSound()
    {
        if (CanSyncSound()) SyncingSound = SyncSoundAsync([.. _selection.SelectedElements]);
    }

    private async Task SyncSoundAsync(Element[] elements)
    {
        _syncing?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _syncing = cancellation;
        using IDisposable? activity = IToolActivityHost.Begin(EditorContext);
        var syncer = new SoundSyncer(
            Scene, History, EditorConfig, ExtensionGuard.RequireService<DecoderRegistry>(EditorContext), EditorContext.GetRequiredService<IElementStructureService>());
        History.FlushPendingMutations();
        double shown = 0;
        ShowProgress(0);
        // Reports come later than what they are about.
        var progress = new Progress<double>(ShowProgress);
        try
        {
            SyncResult result = await syncer.SyncAsync(elements, progress, cancellation.Token);
            if (_syncing == cancellation) _syncing = null;
            ShowNotice(Describe(result, syncer));
        }
        catch (OperationCanceledException)
        {
            if (_syncing != cancellation) return;

            _syncing = null;
            ShowNotice(null);
        }
        catch (Exception ex)
        {
            Log.CreateLogger<TimelineTabViewModel>().LogError(ex, "The selected elements could not be synced by their sounds.");
            if (_syncing == cancellation) _syncing = null;
            ShowNotice(new TimelineNotice(TimelineNoticeKind.Caution, Strings.SyncSound_Failed));
        }

        void ShowProgress(double ratio)
        {
            if (_syncing != cancellation) return;

            shown = Math.Max(shown, ratio);
            ShowNotice(new TimelineNotice(
                TimelineNoticeKind.Running, string.Format(CultureInfo.CurrentCulture, Strings.SyncSound_Analyzing, $"{Math.Floor(shown * 100):0}%"))
            {
                Actions = [new TimelineNoticeAction(Strings.Cancel, cancellation.Cancel)],
            });
        }
    }

    private TimelineNotice Describe(SyncResult result, SoundSyncer syncer)
    {
        TimelineNoticeAction undo = new(Strings.Undo, () => History.Undo());
        // The sound of a camera is not needed beside that of a recorder. It is heard until someone has made sure of the sync.
        ImmutableArray<TimelineNoticeAction> mute = result.CameraSounds.Count == 0
            ? []
            : [new TimelineNoticeAction(Strings.SyncSound_MuteCamera, () =>
            {
                syncer.Mute(result.CameraSounds);
                ShowNotice(new TimelineNotice(TimelineNoticeKind.Done, Strings.SyncSound_CameraMuted) { Actions = [undo] });
            })];
        ImmutableArray<TimelineNoticeAction> actions = [.. result.HasChanged ? [undo] : ImmutableArray<TimelineNoticeAction>.Empty, .. mute];
        Dictionary<Element, string> labels = result.Moves.Where(static move => Math.Abs(move.Value) >= 0.005)
            .ToDictionary(static move => move.Key, static move => string.Format(CultureInfo.CurrentCulture, ExportStrings.Seconds, move.Value.ToString("+0.00;\u22120.00", CultureInfo.CurrentCulture)));
        if (result.Unmatched.Count > 0)
        {
            return Caution(result.Unmatched is [var alone]
                ? string.Format(CultureInfo.CurrentCulture, Strings.SyncSound_NoMatch, ElementNoticeFormatting.GetLabel(alone))
                : string.Format(CultureInfo.CurrentCulture, Strings.SyncSound_NoMatches, result.Unmatched.Count));
        }

        if (result.WithoutRoom.Count > 0)
            return Caution(string.Format(CultureInfo.CurrentCulture, Strings.SyncSound_NoRoom, ElementNoticeFormatting.FormatNames(result.WithoutRoom)));

        if (result.RunningApart.Count > 0)
        {
            (double seconds, double drift) = result.RunningApart.Select(static placement => placement.Drift).MaxBy(static drift => drift.Drift);
            return Caution(string.Format(CultureInfo.CurrentCulture, Strings.SyncSound_Drift, $"{Math.Max(1, seconds / 60):0}", drift.ToString("0.00", CultureInfo.CurrentCulture)))
                with
            {
                Actions =
                [
                    new TimelineNoticeAction(Strings.SyncSound_CorrectSpeed, () =>
                    {
                        syncer.CorrectSpeed(result.RunningApart);
                        ShowNotice(new TimelineNotice(TimelineNoticeKind.Done, Strings.SyncSound_SpeedCorrected) { Actions = [undo, .. mute] });
                    }),
                    .. actions,
                ],
            };
        }

        return new TimelineNotice(TimelineNoticeKind.Done, labels.Count > 0 || result.HasChanged ? Strings.SyncSound_Done : Strings.SyncSound_Already)
        {
            Actions = actions,
            Labels = labels,
        };

        TimelineNotice Caution(string text) => new(TimelineNoticeKind.Caution, text) { Actions = actions, Labels = labels };
    }
}

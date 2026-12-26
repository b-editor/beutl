using Avalonia.Threading;
using Beutl.Agents;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost
{
    // The long side of a turn's pictures, which can also be looked at one by one.
    private const float TurnFrameExtent = 1280;

    // How many moments are tried until one shows a difference.
    private const int MaxTurnMoments = 6;

    // What the turn's edits come to in each scene. The scenes are kept for the pictures.
    private async Task<IReadOnlyList<AgentTurnSceneEdits>> DescribeEditsAsync(
        Guid turnId,
        IReadOnlyList<(HistoryManager History, string Scene, int Count)> edited,
        IReadOnlyList<AgentTurnSceneCapture> captures
    )
    {
        var scenes = new Dictionary<HistoryManager, AgentTurnScene>();
        foreach (AgentTurnSceneCapture capture in captures)
        {
            try
            {
                AgentTurnScene scene = await Task.Run(() => new AgentTurnScene(capture));
                scenes.Add(capture.History, scene);
                await Dispatcher.UIThread.InvokeAsync(() => endpoint.TurnHistory.Keep(turnId, capture.History, scene));
            }
            catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
            {
                s_logger.LogWarning(ex, "Could not tell what an agent turn changed.");
            }
        }
        return
        [
            .. edited.Select(edit =>
                scenes.TryGetValue(edit.History, out var scene)
                    ? AgentTurnChanges.ToRecord(scene.Changes, edit.Scene, edit.Count)
                    : new AgentTurnSceneEdits(edit.Scene, edit.Count)
            ),
        ];
    }

    public PixelSize? FindTurnFrameSize(Guid turnId) =>
        endpoint.TurnHistory.ScenesOf(turnId) is [var (_, scene), ..] ? scene.FrameSize : null;

    public async Task<AgentTurnFrames?> RenderTurnAsync(
        IEditorContext editor,
        Guid turnId,
        CancellationToken cancellationToken
    )
    {
        foreach (var (history, scene) in endpoint.TurnHistory.ScenesOf(turnId))
        {
            var own = endpoint.FindEditor(history);
            if ((own ?? editor as EditViewModel) is not { IsDisposingOrDisposed: false } edit)
                continue;
            MediaTime? playhead = own?.GetRequiredService<IEditorClock>().CurrentTime.Value;
            if (await RenderTurnAsync(edit, scene, playhead, cancellationToken) is { } frames)
                return frames;
        }
        return null;
    }

    private static async Task<AgentTurnFrames?> RenderTurnAsync(
        EditViewModel editor,
        AgentTurnScene scene,
        MediaTime? playhead,
        CancellationToken cancellationToken
    )
    {
        var (before, after, moments) = await Task.Run(
            () =>
            {
                var (before, after) = (scene.CopyBefore(), scene.CopyAfter());
                return (
                    before,
                    after,
                    FindMoments(scene.Changes, before, after, playhead).Take(MaxTurnMoments).ToArray()
                );
            },
            cancellationToken
        );
        SceneRenderer? drawsBefore = null;
        SceneRenderer? drawsAfter = null;
        try
        {
            foreach (MediaTime time in moments)
            {
                // Each at a low priority, so that the preview goes first.
                var frames = await RenderThread.Dispatcher.InvokeAsync(
                    () =>
                    {
                        using Bitmap old = Draw(drawsBefore ??= CreateRenderer(editor, before), time);
                        using Bitmap current = Draw(drawsAfter ??= CreateRenderer(editor, after), time);
                        return LookAlike(old, current)
                            ? null
                            : new AgentTurnFrames(Encode(old), Encode(current), time.ToSeconds());
                    },
                    Threading.DispatchPriority.Low,
                    cancellationToken
                );
                if (frames is not null)
                    return frames;
            }
            return null;
        }
        finally
        {
            await RenderThread.Dispatcher.InvokeAsync(() =>
            {
                drawsBefore?.Dispose();
                drawsAfter?.Dispose();
            });
        }

        static SceneRenderer CreateRenderer(EditViewModel editor, Scene scene)
        {
            PixelSize size = scene.FrameSize.Value;
            return editor.CreatePreviewRenderer(
                scene,
                Math.Min(1, TurnFrameExtent / Math.Max(1, Math.Max(size.Width, size.Height))),
                disableResourceShare: true
            );
        }

        static Bitmap Draw(SceneRenderer renderer, MediaTime time)
        {
            renderer.Render(renderer.Compositor.EvaluateGraphics(time));
            return renderer.Snapshot();
        }

        static bool LookAlike(Bitmap old, Bitmap current) =>
            old.Width == current.Width
            && old.Height == current.Height
            && FrameDifferenceAnalyzer
                .CompareBitmaps(MediaTime.Zero, old, MediaTime.Zero, current, pixelDeltaThreshold: 6)
                .ChangedPixels == 0;

        static byte[] Encode(Bitmap frame)
        {
            using var stream = new MemoryStream();
            AgentNoteMarks.WritePicture(frame, null, stream);
            return stream.ToArray();
        }
    }

    // The moments that show the most of what changed, the best first: the one at the playhead, if it is as good as any.
    private static IEnumerable<MediaTime> FindMoments(
        SceneChanges changes,
        Scene before,
        Scene after,
        MediaTime? playhead
    )
    {
        var window = new TimeRange(after.Start.Value, after.Duration.Value);
        Rational rate = after.GetFrameRate();
        var (oldRanges, newRanges) = (RangesOf(before), RangesOf(after));
        // An element that was only moved or trimmed looks the same where it is in both.
        var elements = changes
            .Elements.Select(element => (Id: element.ElementId, IsOnlyRetimed: element.Items.All(IsTiming)))
            .Concat(FindOnChangedLayers(changes, after).Select(id => (Id: id, IsOnlyRetimed: false)))
            .Select(element =>
                (
                    Old: oldRanges.GetValueOrDefault(element.Id),
                    New: newRanges.GetValueOrDefault(element.Id),
                    element.IsOnlyRetimed
                )
            )
            .ToArray();
        // Between two of these, the same of them are there.
        MediaTime[] edges =
        [
            .. elements
                .SelectMany(element => new[] { element.Old.Start, element.Old.End, element.New.Start, element.New.End })
                .Where(window.Contains)
                .Append(window.Start)
                .Append(window.End)
                .Distinct()
                .Order(),
        ];
        return new[] { playhead }
            .OfType<MediaTime>()
            .Concat(edges.Zip(edges.Skip(1), (start, end) => new MediaTime(start.Flicks + (end - start).Flicks / 2)))
            .Concat(changes.Elements.SelectMany(element => element.Items).Select(item => item.Time).OfType<MediaTime>())
            .Select(time => time.RoundToFrame(rate, MidpointRounding.ToNegativeInfinity))
            .Where(window.Contains)
            .Distinct()
            .OrderByDescending(time =>
                elements.Count(element =>
                    element.Old.Contains(time) != element.New.Contains(time)
                    || (!element.IsOnlyRetimed && element.New.Contains(time))
                )
            );

        static bool IsTiming(ProjectChange item) =>
            item.Kind is ProjectChangeKind.Moved or ProjectChangeKind.Trimmed
            && item.PropertyName is nameof(Element.Start) or nameof(Element.Length);

        static Dictionary<Guid, TimeRange> RangesOf(Scene scene) =>
            scene
                .Children.DistinctBy(element => element.Id.Value)
                .ToDictionary(element => element.Id.Value, element => element.Range);
    }

    // The elements that a layer shows or hides: those on it, and with solo those on the others too.
    private static IEnumerable<Guid> FindOnChangedLayers(SceneChanges changes, Scene scene)
    {
        ProjectChange[] settings =
        [
            .. changes.SceneItems.Where(item =>
                item.Kind == ProjectChangeKind.LayerSettingChanged
                && item.PropertyName is nameof(TimelineLayer.IsVideoMuted) or nameof(TimelineLayer.IsSolo)
            ),
        ];
        bool isAny = settings.Any(item => item.PropertyName == nameof(TimelineLayer.IsSolo));
        var layers = scene
            .Layers.Where(layer => settings.Any(item => item.ObjectPath.Contains(layer.Id.Value)))
            .Select(layer => layer.ZIndex.Value)
            .ToHashSet();
        return scene
            .Children.Where(element => isAny || layers.Contains(element.ZIndex.Value))
            .Select(element => element.Id.Value);
    }
}

using System.Collections.Immutable;
using Avalonia;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;
using AvaVector = Avalonia.Vector;
using Point = Beutl.Graphics.Point;
using Size = Beutl.Graphics.Size;

namespace Beutl.Views;

// The marks of what agents have just changed.
public partial class PlayerView
{
    // On the screen, between an element and its frame.
    private const double AgentFrameGap = 6;

    // Where the elements were in the last frame, while an agent works or has left marks. One that is deleted has its last place.
    private readonly Dictionary<Element, Point[]> _agentBoxes = [];

    private AgentEditMarks? _agentMarks;

    private int _agentBoxesGeneration;

    private void SetupAgentMarks()
    {
        previewViewport.AddHandler(PointerPressedEvent, (_, e) =>
        {
            // The chip is a part of the marks.
            if (e.Source is not Visual source || !agentMarkOverlay.IsVisualAncestorOf(source)) _agentMarks?.DismissFinished();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        agentMarkOverlay.ChipClicked += chip =>
        {
            if (DataContext is PlayerViewModel viewModel && chip.Time is { } time)
                viewModel.EditViewModel.GetRequiredService<IEditorClock>().Seek(time);
        };
    }

    private void SubscribeAgentMarks(PlayerViewModel viewModel)
    {
        AgentEditMarks marks = _agentMarks = viewModel.EditViewModel.GetRequiredService<AgentEditMarks>();
        marks.IsWatched.Select(_ => 0)
            .Merge(viewModel.AfterRendered.Select(_ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => MeasureAgentBoxes())
            .DisposeWith(_disposables);
        marks.Marks.Select(_ => 0)
            .Merge(viewModel.IsPlaying.CombineLatest(viewModel.IsFrameOnlyView, viewModel.AreEditingHandlesShown, static (_, _, _) => 0))
            .Merge(viewModel.IsSelectedHere.Select(_ => 0))
            .Merge(viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedElements.CollectionChangedAsObservable().Select(_ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => PlaceAgentMarks())
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            _agentMarks = null;
            _agentBoxesGeneration++;
            _agentBoxes.Clear();
            PlaceAgentMarks();
        }).DisposeWith(_disposables);
    }

    private void MeasureAgentBoxes()
    {
        int generation = ++_agentBoxesGeneration;
        if (_agentMarks is not { IsWatched.Value: true } || DataContext is not PlayerViewModel { IsPlaybackActive: false } viewModel) return;

        Scene scene = viewModel.EditViewModel.Scene;
        MediaTime time = viewModel.DisplayedTime;
        (Element Element, Drawable[] Drawables)[] shown =
        [
            .. scene.Children.Where(element => element.IsEnabled.Value && element.Range.Contains(time))
                .Select(element => (element, element.Objects.OfType<Drawable>().ToArray())),
        ];
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = scene.FrameSize.Value.ToSize(1);
        _ = MeasureAsync();

        async Task MeasureAsync()
        {
            try
            {
                (Element Element, Point[]? Corners)[] boxes = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed ? [] : shown.Select(item => (item.Element, FindCorners(renderer, item.Drawables, frame))).ToArray());
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _agentBoxesGeneration || _agentMarks is not { } marks) return;

                    var removed = marks.Marks.Value.SelectMany(mark => mark.Latest)
                        .Where(edit => edit.Change == AgentElementChange.Removed).Select(edit => edit.Element).ToHashSet();
                    foreach (Element element in _agentBoxes.Keys.Except(removed).ToArray()) _agentBoxes.Remove(element);
                    foreach ((Element element, Point[]? corners) in boxes)
                    {
                        if (corners is not null) _agentBoxes[element] = corners;
                    }

                    PlaceAgentMarks();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find where the elements are that an agent changes.");
            }
        }
    }

    // Around all objects of an element that are drawn. One alone keeps its own shape.
    private static Point[]? FindCorners(SceneRenderer renderer, Drawable[] drawables, Size frame)
    {
        Point[][] drawn = [.. drawables.Select(drawable => FindCorners(renderer, drawable, frame)).OfType<Point[]>()];
        if (drawn.Length <= 1) return drawn.FirstOrDefault();

        Point[] points = [.. drawn.SelectMany(corners => corners)];
        float left = points.Min(point => point.X), top = points.Min(point => point.Y);
        float right = points.Max(point => point.X), bottom = points.Max(point => point.Y);
        return [new(left, top), new(right, top), new(right, bottom), new(left, bottom)];
    }

    private void PlaceAgentMarks()
    {
        if (_agentMarks?.Marks.Value is not { IsEmpty: false } marks
            || DataContext is not PlayerViewModel { IsPlaybackActive: false, IsFrameOnlyView.Value: false } viewModel
            || ViewportTransform is not { } viewport || image.TransformToVisual(agentMarkOverlay) is not { } toOverlay)
        {
            agentMarkOverlay.Show([], [], []);
            PlaceArrival();
            return;
        }

        MediaTime now = viewModel.DisplayedTime;
        // They have their handles, which a frame would lie on.
        Element[] selected = viewModel.AreEditingHandlesShown.Value ? [.. viewModel.SelectedElements] : [];
        var frames = new List<AgentMarkOverlay.Frame>();
        var tags = new List<AgentMarkOverlay.Tag>();
        var chips = new List<AgentMarkOverlay.Chip>();
        for (int i = 0; i < marks.Length; i++)
        {
            AgentEditMark mark = marks[i];
            if (mark.IsFinished)
            {
                foreach (Element element in mark.Touched.Keys) AddFrame(element, AgentFrameStyle.Faint);
            }

            if (mark.Latest.IsEmpty) continue;

            var shown = new List<AgentElementEdit>();
            var hidden = new List<AgentElementEdit>();
            foreach (AgentElementEdit edit in mark.Latest)
            {
                AgentFrameStyle style = edit.Change == AgentElementChange.Removed ? AgentFrameStyle.Dashed
                    : mark.IsOfMany ? AgentFrameStyle.Faint : AgentFrameStyle.Strong;
                (AddFrame(edit.Element, style) ? shown : hidden).Add(edit);
            }

            if (hidden.Count > 0) AddChip(mark.Color, hidden);
            if (shown.Count == 0) continue;

            Element first = shown[0].Element;
            // The bar of what is selected in the preview is above it. A second agent keeps away from the first one's tag.
            bool isBelow = i % 2 == 1 || (selected.Contains(first) && viewModel is { IsSelectedHere.Value: true, ShowsPreviewBar.Value: true });
            tags.Add(new AgentMarkOverlay.Tag(mark.Color, AgentEditMark.GetText(shown), mark.IsOfMany ? null : FindBounds(FindFrame(first)!), isBelow, tags.Count));

            bool AddFrame(Element element, AgentFrameStyle style)
            {
                if (FindFrame(element) is not { } corners) return false;

                if (!selected.Contains(element)) frames.Add(new AgentMarkOverlay.Frame(mark.Color, corners, style));
                return true;
            }
        }

        agentMarkOverlay.Show(frames, tags, chips);
        PlaceArrival();

        // Null for what the frame does not show.
        AvaPoint[]? FindFrame(Element element)
            => _agentBoxes.TryGetValue(element, out Point[]? corners)
                ? Inflate([.. corners.Select(corner => toOverlay.Transform(viewport.ToPreview(corner.ToAvaPoint())))])
                : null;

        void AddChip(Avalonia.Media.Color color, List<AgentElementEdit> hidden)
        {
            Element? target = hidden.Where(edit => edit.Change != AgentElementChange.Removed).Select(edit => edit.Element)
                .FirstOrDefault(element => !element.Range.Contains(now));
            MediaTime? time = target is null ? null : FindTimeToShow(target, viewModel.GetFrameRate());
            chips.Add(new AgentMarkOverlay.Chip(
                color, AgentEditMark.GetFullText(hidden), target is null ? null : FormatTime(target.Start.Value - viewModel.EditViewModel.Scene.Start.Value), time));
        }
    }

    // A second after its start, when what brings an element in has mostly ended.
    private static MediaTime FindTimeToShow(Element element, Rational rate)
    {
        MediaTime length = element.Length.Value;
        MediaTime half = MediaTime.FromSeconds(length.ToSeconds() / 2);
        MediaTime second = MediaTime.FromSeconds(1);
        return (element.Start.Value + (half < second ? half : second)).RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
    }

    private static string FormatTime(MediaTime time)
    {
        TimeSpan span = time.ToTimeSpan();
        return span.ToString(span.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    }

    private static AvaRect FindBounds(IReadOnlyList<AvaPoint> corners)
        => new(new AvaPoint(corners.Min(corner => corner.X), corners.Min(corner => corner.Y)),
            new AvaPoint(corners.Max(corner => corner.X), corners.Max(corner => corner.Y)));

    // A frame around what fills the preview stays in sight.
    private AvaPoint[] Inflate(AvaPoint[] corners)
    {
        var inflated = new AvaPoint[corners.Length];
        for (int i = 0; i < corners.Length; i++)
        {
            inflated[i] = corners[i]
                + (Direction(corners[i] - corners[(i + 1) % corners.Length]) * AgentFrameGap)
                + (Direction(corners[i] - corners[(i + corners.Length - 1) % corners.Length]) * AgentFrameGap);
        }

        bool isUpright = corners.All(corner => corners.Count(other => Math.Abs(other.X - corner.X) < 0.5) >= 2
                                               && corners.Count(other => Math.Abs(other.Y - corner.Y) < 0.5) >= 2);
        if (!isUpright) return inflated;

        AvaRect room = new AvaRect(agentMarkOverlay.Bounds.Size).Deflate(2);
        return [.. inflated.Select(corner => new AvaPoint(Math.Clamp(corner.X, room.Left, Math.Max(room.Left, room.Right)), Math.Clamp(corner.Y, room.Top, Math.Max(room.Top, room.Bottom))))];

        static AvaVector Direction(AvaVector vector) => vector.Length > 1e-6 ? vector / vector.Length : default;
    }
}

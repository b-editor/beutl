using Avalonia;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    // Prefix sums are extended on demand and only invalidated below a resized row.
    private readonly List<double> _layerTops = [0];
    private bool _updatingLayerRowHeight;

    public int CalculateClickedLayer()
    {
        _logger.LogDebug("Calculating clicked layer from position {Position}.", ClickedPosition);
        return ToLayerNumber(ClickedPosition.Y);
    }

    private void AddLayerHeaders(int count)
    {
        if (count <= LayerHeaders.Count)
            return;

        _logger.LogDebug("Adding layer headers up to count {Count}.", count);

        // Header collection observers can request another row while the list grows. Fold that
        // request into the running loop's bound rather than recursing.
        if (_addingLayerHeaders)
        {
            _pendingLayerHeaderCount = Math.Max(_pendingLayerHeaderCount, count);
            return;
        }

        _addingLayerHeaders = true;
        try
        {
            _pendingLayerHeaderCount = count;
            for (int next = NextLayerNumber(); next < _pendingLayerHeaderCount; next = NextLayerNumber())
            {
                var header = new LayerHeaderViewModel(next, this) { IsInGroup = { Value = IsLayerInGroup(next) } };
                header.SetFolding(_folding.HidesRow(next), GetFoldedHeight(next));
                LayerHeaders.Add(header);
            }
        }
        finally
        {
            _addingLayerHeaders = false;
            _pendingLayerHeaderCount = 0;
        }

        if (Options.Value.MaxLayerCount != LayerHeaders.Count)
        {
            Options.Value = Options.Value with { MaxLayerCount = LayerHeaders.Count };

            _logger.LogDebug("The number of layers has been changed. ({Count})", count);
        }
    }

    // A header's Number is its row, the list index.
    private int NextLayerNumber() => LayerHeaders.Count;

    // Every header shows the TimelineLayer on its row, so all of them look their model up again whenever a model
    // moves to another row or is added or removed: a layer move, its undo and redo, or a model that a flag or a
    // color created or pruned.
    private IDisposable TrackLayerModels()
    {
        var tracked = new List<TimelineLayer>();

        void OnLayerZIndexChanged(object? sender, PropertyValueChangedEventArgs<int> e) => ResyncLayerHeaderModels();

        void Untrack()
        {
            foreach (TimelineLayer layer in tracked)
                layer.ZIndex.ValueChanged -= OnLayerZIndexChanged;
            tracked.Clear();
        }

        IDisposable items = Scene.Layers.ForEachItem(
            layer =>
            {
                layer.ZIndex.ValueChanged += OnLayerZIndexChanged;
                tracked.Add(layer);
                ResyncLayerHeaderModels();
            },
            layer =>
            {
                layer.ZIndex.ValueChanged -= OnLayerZIndexChanged;
                tracked.Remove(layer);
                ResyncLayerHeaderModels();
            },
            Untrack
        );

        return Disposable.Create(() =>
        {
            items.Dispose();
            Untrack();
        });
    }

    private void ResyncLayerHeaderModels()
    {
        // One lookup per pass, since a move rewrites the ZIndex of every layer it shifts, one at a time. The first
        // model on a row wins, as in ResyncModel.
        var modelsByRow = new Dictionary<int, TimelineLayer>();
        foreach (TimelineLayer layer in Scene.Layers)
            modelsByRow.TryAdd(layer.ZIndex.Value, layer);

        // A snapshot: a header's new model must not be able to change the list under this loop.
        foreach (LayerHeaderViewModel header in LayerHeaders.ToArray())
            header.SetModel(modelsByRow.GetValueOrDefault(header.Number));
    }

    private void TryApplyLayerCount(int count)
    {
        _logger.LogDebug("Trying to apply layer count {Count}.", count);
        if (LayerHeaders.Count > count)
        {
            for (int i = LayerHeaders.Count - 1; i >= count; i--)
            {
                LayerHeaderViewModel item = LayerHeaders[i];
                // A clipless row whose TimelineLayer still carries lock/mute/solo
                // keeps affecting the editor/compositor; removing its header would
                // leave no UI to see or clear those flags.
                if (Scene.ElementIndex.HasLayer(item.Number) || HasFlaggedLayerModel(item.Number))
                    break;

                LayerHeaders.RemoveAt(i);
                item.Dispose();
            }

            InvalidateLayerTops(LayerHeaders.Count);

            if (Options.Value.MaxLayerCount != LayerHeaders.Count)
            {
                Options.Value = Options.Value with { MaxLayerCount = LayerHeaders.Count };

                _logger.LogDebug("The number of layers has been changed. ({Count})", LayerHeaders.Count);
            }
        }
        else
        {
            AddLayerHeaders(count);
        }
    }

    private bool HasFlaggedLayerModel(int zIndex) =>
        Scene.Layers.Any(l =>
            l.ZIndex.Value == zIndex
            && (l.IsLocked.Value || l.IsAudioMuted.Value || l.IsVideoMuted.Value || l.IsSolo.Value)
        );

    public IObservable<double> GetTrackedLayerTopObservable(IObservable<int> layer)
    {
        return layer.Select(GetTrackedLayerTopObservable).Switch();
    }

    public IObservable<double> GetTrackedLayerTopObservable(int zIndex)
    {
        if (!_trackerCache.TryGetValue(zIndex, out TrackedLayerTopObservable? value))
        {
            value = new TrackedLayerTopObservable(zIndex, this);
            _trackerCache.Add(zIndex, value);
        }

        return value;
    }

    public double CalculateLayerTop(int layer)
    {
        AddLayerHeaders(layer + 1);

        int count = Math.Min(layer, LayerHeaders.Count);
        EnsureLayerTops(count);
        return _layerTops[Math.Max(0, count)];
    }

    // The bottom of the last row, which unlike CalculateLayerTop adds no row.
    internal double CalculateLayersBottom()
    {
        EnsureLayerTops(LayerHeaders.Count);
        return _layerTops[LayerHeaders.Count];
    }

    // Where the lines between the rows go, and between a row and those of its animations.
    internal IEnumerable<double> GetRowLines()
    {
        double top = 0;
        foreach (LayerHeaderViewModel header in LayerHeaders)
        {
            if (!header.TakesRoom.Value)
                continue;

            yield return top;
            double bottom = top + header.Height.Value;
            for (
                double y = top + LayerRowHeight.Value + header.FoldedHeight.Value;
                y < bottom;
                y += LayerRowHeight.Value
            )
                yield return y;
            top = bottom;
        }

        yield return top;
    }

    public int ToLayerNumber(double pixel) => ToLayerNumber(pixel, addHeaders: true);

    internal int ToLayerNumber(double pixel, bool addHeaders) => FindLayerNumber(pixel, pixel, addHeaders);

    // A clip's margin is hit-tested at the clip's vertical centre, while rows past the last
    // header are counted from its top.
    public int ToLayerNumber(Thickness thickness) => ToLayerNumber(thickness, addHeaders: true);

    internal int ToLayerNumber(Thickness thickness, bool addHeaders) =>
        FindLayerNumber(thickness.Top + (LayerRowHeight.Value / 2), thickness.Top, addHeaders);

    // The rows a band of the timeline covers, with those that a folded group at its end hides. Unlike ToLayerNumber, this
    // adds none.
    internal (int First, int Last) FindLayerRange(double top, double bottom)
    {
        int last = Math.Min(FindRow(bottom), LayerHeaders.Count - 1);
        while (last + 1 < LayerHeaders.Count && LayerHeaders[last + 1].IsHidden.Value)
            last++;
        return (FindRow(top), last);
    }

    // The first row that ends at or below y, or the row count when none does.
    private int FindRow(double y)
    {
        EnsureLayerTops(LayerHeaders.Count);
        int low = 0;
        int high = LayerHeaders.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (_layerTops[mid + 1] < y)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private int FindLayerNumber(double hitY, double overflowY, bool addHeaders = true)
    {
        int low = FindRow(hitY);
        if (low < LayerHeaders.Count && hitY >= 0)
            return low;

        double delta = overflowY - _layerTops[^1];
        int addCount = (int)Math.Ceiling(delta / LayerRowHeight.Value);
        int zIndex = addCount + LayerHeaders.Count;
        if (addHeaders)
            AddLayerHeaders(zIndex + 1);

        return zIndex;
    }

    internal void RaiseLayerHeightChanged(LayerHeaderViewModel value)
    {
        if (_updatingLayerRowHeight)
            return;

        InvalidateLayerTops(value.Number);
        _layerHeightChanged.OnNext(value);
    }

    private void ApplyLayerRowHeight(double rowHeight) => UpdateLayerHeights(header => header.UpdateHeight(rowHeight));

    // Tells of all the changed heights at once.
    private void UpdateLayerHeights(Action<LayerHeaderViewModel> update)
    {
        _updatingLayerRowHeight = true;
        try
        {
            foreach (LayerHeaderViewModel header in LayerHeaders)
            {
                update(header);
            }
        }
        finally
        {
            _updatingLayerRowHeight = false;
        }

        InvalidateLayerTops(0);
        _layerHeightChanged.OnNext(null);
    }

    private void EnsureLayerTops(int count)
    {
        while (_layerTops.Count <= count)
        {
            int row = _layerTops.Count - 1;
            _layerTops.Add(_layerTops[row] + LayerHeaders[row].Height.Value);
        }
    }

    private void InvalidateLayerTops(int row)
    {
        if (_layerTops.Count > row + 1)
            _layerTops.RemoveRange(row + 1, _layerTops.Count - row - 1);
    }

    private sealed class TrackedLayerTopObservable(int layerNum, TimelineTabViewModel timeline)
        : LightweightObservableBase<double>,
            IDisposable
    {
        private IDisposable? _disposable2;

        protected override void Deinitialize()
        {
            _disposable2?.Dispose();
            timeline._trackerCache.Remove(layerNum);
        }

        protected override void Initialize()
        {
            _disposable2 = timeline.LayerHeightChanged.Subscribe(OnLayerHeightChanged);
        }

        private void OnLayerHeightChanged(LayerHeaderViewModel? obj)
        {
            if (obj is null || obj.Number < layerNum)
            {
                PublishNext(timeline.CalculateLayerTop(layerNum));
            }
        }

        protected override void Subscribed(IObserver<double> observer, bool first)
        {
            observer.OnNext(timeline.CalculateLayerTop(layerNum));
        }

        public void Dispose()
        {
            PublishCompleted();
        }
    }
}

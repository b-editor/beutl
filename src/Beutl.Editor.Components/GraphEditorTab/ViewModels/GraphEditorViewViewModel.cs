using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Animation;
using Reactive.Bindings;

namespace Beutl.Editor.Components.GraphEditorTab.ViewModels;

public sealed class GraphEditorViewViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ConvertToDelegate _convertTo;
    private readonly TryConvertFromDelegate _convertFrom;
    private readonly ImmutableSolidColorBrush? _specifiedColor;
    private readonly HashSet<IKeyFrame> _selectedKeyFrames = [];

    public delegate double ConvertToDelegate(object? obj);
    public delegate bool TryConvertFromDelegate(object? oldValue, double value, Type type, out object? obj);

    public GraphEditorViewViewModel(
        GraphEditorViewModel parent,
        string viewName,
        ConvertToDelegate convertTo,
        TryConvertFromDelegate convertFrom
    )
    {
        Parent = parent;
        Name = viewName;
        _convertTo = convertTo;
        _convertFrom = convertFrom;
        // Worked out once per selection change rather than by every key, and only while the clip is not editable.
        CanDeleteSelection = Observable
            .FromEventPattern(handler => SelectionChanged += handler, handler => SelectionChanged -= handler)
            .Select(_ => true)
            .StartWith(true)
            .CombineLatest(parent.CanEdit, (_, editable) => editable || parent.CanDeleteKeyFrames(_selectedKeyFrames))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        AddKeyFrames();
        Parent.Animation.KeyFrames.CollectionChanged += OnKeyFramesCollectionChanged;

        IsSelected = parent
            .SelectedView.Select(x => x == this)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        _specifiedColor = new ImmutableSolidColorBrush(GetChannelColor(viewName));
        Stroke = Observable
            .ReturnThenNever<IBrush?>(_specifiedColor)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
    }

    public GraphEditorViewModel Parent { get; }

    public string Name { get; }

    public string DisplayName => GetDisplayName(Name);

    internal static string GetDisplayName(string name) =>
        name switch
        {
            "Self" => Strings.GraphValue,
            "Width" => Strings.Width,
            "Height" => Strings.Height,
            "Red" => Strings.Red,
            "Green" => Strings.Green,
            "Blue" => Strings.Blue,
            "Alpha" => Strings.GraphAlpha,
            _ => name,
        };

    // A channel's curve and its row in the graph editor's tree share its color.
    internal static Color GetChannelColor(string name) =>
        name switch
        {
            "Red" => Colors.Red,
            "Green" => Colors.Green,
            "Blue" => Colors.Blue,
            "Alpha" => Colors.White,
            "Y" or "Height" => Color.Parse("#56B88B"),
            "Z" => Color.Parse("#619FEF"),
            "W" => Color.Parse("#BE83E8"),
            _ => Color.Parse("#E87070"),
        };

    public ReadOnlyReactivePropertySlim<bool> IsSelected { get; }

    public CoreList<GraphEditorKeyFrameViewModel> KeyFrames { get; } = [];

    public ReactivePropertySlim<int> SelectionCount { get; } = new();

    // Whether Delete may take the selected keys.
    public ReadOnlyReactivePropertySlim<bool> CanDeleteSelection { get; }

    public ReadOnlyReactivePropertySlim<IBrush?> Stroke { get; }

    public event EventHandler? VerticalRangeChanged;

    public event EventHandler? SelectionChanged;

    internal void NotifyGraphChanged() => VerticalRangeChanged?.Invoke(this, EventArgs.Empty);

    internal bool IsKeyFrameSelected(IKeyFrame keyFrame) => _selectedKeyFrames.Contains(keyFrame);

    public void SetSelection(IEnumerable<IKeyFrame> keyFrames)
    {
        var selection = keyFrames.ToHashSet();
        _selectedKeyFrames.Clear();
        foreach (GraphEditorKeyFrameViewModel item in KeyFrames)
        {
            item.IsSelected.Value = selection.Contains(item.Model);
            if (item.IsSelected.Value)
                _selectedKeyFrames.Add(item.Model);
        }
        SelectionCount.Value = _selectedKeyFrames.Count;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public double ConvertToDouble(object? value)
    {
        return _convertTo(value);
    }

    public bool TryConvertFromDouble(object? oldValue, double value, Type type, out object? obj)
    {
        return _convertFrom(oldValue, value, type, out obj);
    }

    public void GetGraphRange(ref double min, ref double max, bool selectionOnly = false)
    {
        double low = double.PositiveInfinity,
            high = double.NegativeInfinity;
        for (int i = 0; i < KeyFrames.Count; i++)
        {
            var item = KeyFrames[i];
            if (!selectionOnly || item.IsSelected.Value)
            {
                double value = Parent.IsSpeedGraph.Value
                    ? GraphEditorCurveMath.KeyVelocity(item)
                    : ConvertToDouble(item.Model.Value);
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            if (i == 0 || selectionOnly && (!item.IsSelected.Value || !KeyFrames[i - 1].IsSelected.Value))
                continue;
            var previous = KeyFrames[i - 1].Model;
            double start = ConvertToDouble(previous.Value);
            double difference = ConvertToDouble(item.Model.Value) - start;
            if (Parent.IsSpeedGraph.Value)
            {
                double duration = (item.Model.KeyTime.Value - previous.KeyTime.Value).ToSeconds();
                for (int sample = 0; sample <= 128; sample++)
                {
                    double velocity = GraphEditorCurveMath.Velocity(
                        item.Model.Easing.Value,
                        sample / 128d,
                        difference,
                        duration
                    );
                    low = Math.Min(low, velocity);
                    high = Math.Max(high, velocity);
                }
            }
            else if (item.Model.Easing.Value is Beutl.Animation.Easings.SplineEasing spline)
            {
                double first = start + spline.Y1 * difference;
                double second = start + spline.Y2 * difference;
                low = Math.Min(low, Math.Min(first, second));
                high = Math.Max(high, Math.Max(first, second));
            }
            else if (item.Model.Easing.Value is Beutl.Animation.Easings.SpringEasing spring)
            {
                AddEasingRange(spring, start, difference, ref low, ref high);
            }
        }
        min = Math.Min(min, low);
        max = Math.Max(max, high);
    }

    // Conservative bounds cover peaks between samples. Only easings that cannot provide them are sampled.
    private static void AddEasingRange(
        Beutl.Animation.Easings.Easing easing,
        double start,
        double difference,
        ref double low,
        ref double high
    )
    {
        if (easing.TryGetOutputRange(out float easeMin, out float easeMax))
        {
            double first = start + easeMin * difference;
            double second = start + easeMax * difference;
            low = Math.Min(low, Math.Min(first, second));
            high = Math.Max(high, Math.Max(first, second));
            return;
        }

        for (int sample = 0; sample <= 128; sample++)
        {
            float eased = easing.Ease(sample / 128f);
            if (!float.IsFinite(eased))
                continue;
            double value = start + eased * difference;
            low = Math.Min(low, value);
            high = Math.Max(high, value);
        }
    }

    public void GetVerticalRange(ref double min, ref double max)
    {
        foreach (GraphEditorKeyFrameViewModel item in KeyFrames)
        {
            max = Math.Max(max, item.EndY.Value);
            min = Math.Min(min, item.EndY.Value);

            if (item.IsSplineEasing.Value)
            {
                double maxY = Math.Max(item.EndY.Value, item.StartY.Value);

                double c1 = item.ControlPoint1.Value.Y;
                double c2 = item.ControlPoint2.Value.Y;
                c1 = -c1 + maxY;
                c2 = -c2 + maxY;

                max = Math.Max(max, c1);
                min = Math.Min(min, c1);
                max = Math.Max(max, c2);
                min = Math.Min(min, c2);
            }
            else if (item.Model.Easing.Value is Beutl.Animation.Easings.SpringEasing spring)
            {
                AddEasingRange(spring, item.StartY.Value, item.EndY.Value - item.StartY.Value, ref min, ref max);
            }
        }
    }

    private void AddKeyFrames()
    {
        GraphEditorKeyFrameViewModel? prev = null;
        int index = 0;
        foreach (IKeyFrame item in Parent.Animation.KeyFrames)
        {
            GraphEditorKeyFrameViewModel viewModel = CreateKeyFrameViewModel(item);
            viewModel.SetPrevious(prev);
            KeyFrames.Insert(index++, viewModel);
            prev = viewModel;
        }
    }

    private GraphEditorKeyFrameViewModel CreateKeyFrameViewModel(IKeyFrame item)
    {
        var viewModel = new GraphEditorKeyFrameViewModel(item, this);
        viewModel.EndY.Subscribe(_ => VerticalRangeChanged?.Invoke(this, EventArgs.Empty));
        viewModel.ControlPoint1.Subscribe(_ => VerticalRangeChanged?.Invoke(this, EventArgs.Empty));
        viewModel.ControlPoint2.Subscribe(_ => VerticalRangeChanged?.Invoke(this, EventArgs.Empty));
        return viewModel;
    }

    private GraphEditorKeyFrameViewModel? TryGetKeyFrame(int index)
    {
        if (0 <= index && index < KeyFrames.Count)
        {
            return KeyFrames[index];
        }
        else
        {
            return null;
        }
    }

    // | NewItem 1 | NewItem 2 | NewItem 3 | Existing | ...
    //          ^     /     ^     /     ^     /
    //           \---/       \---/       \---/
    private void InsertKeyFrames(int index, IList items)
    {
        foreach (IKeyFrame item in items)
        {
            GraphEditorKeyFrameViewModel viewModel = CreateKeyFrameViewModel(item);
            viewModel.SetPrevious(TryGetKeyFrame(index - 1));
            KeyFrames.Insert(index, viewModel);
            index++;
        }

        GraphEditorKeyFrameViewModel? existing = TryGetKeyFrame(index);
        existing?.SetPrevious(TryGetKeyFrame(index - 1));
    }

    // |  Existing | OldItem 1 | OldItem 2 | Existing | ...
    //          ^                             /
    //           \---------------------------/
    private void RemoveKeyFrames(int index, int count)
    {
        for (int i = 0; i < count; ++i)
        {
            KeyFrames[index + i].Dispose();
        }

        KeyFrames.RemoveRange(index, count);

        GraphEditorKeyFrameViewModel? existing = TryGetKeyFrame(index);
        existing?.SetPrevious(TryGetKeyFrame(index - 1));
    }

    private void OnKeyFramesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        bool selectionChanged = false;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                InsertKeyFrames(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Move:
            case NotifyCollectionChangedAction.Replace:
                if (e.Action == NotifyCollectionChangedAction.Replace)
                    foreach (IKeyFrame item in e.OldItems!)
                        selectionChanged |= _selectedKeyFrames.Remove(item);
                RemoveKeyFrames(e.OldStartingIndex, e.OldItems!.Count);
                InsertKeyFrames(e.NewStartingIndex, e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Remove:
                foreach (IKeyFrame item in e.OldItems!)
                    selectionChanged |= _selectedKeyFrames.Remove(item);
                RemoveKeyFrames(e.OldStartingIndex, e.OldItems!.Count);
                break;

            case NotifyCollectionChangedAction.Reset:
                selectionChanged = _selectedKeyFrames.Count > 0;
                _selectedKeyFrames.Clear();
                RemoveKeyFrames(0, KeyFrames.Count);
                AddKeyFrames();
                break;
        }
        SelectionCount.Value = _selectedKeyFrames.Count;
        if (selectionChanged)
            SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        Parent.Animation.KeyFrames.CollectionChanged -= OnKeyFramesCollectionChanged;
        foreach (var item in KeyFrames)
            item.Dispose();
        SelectionCount.Dispose();
        _disposables.Dispose();
    }
}

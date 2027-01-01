using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Draws an inline layer's animation behind its keys. A value the graph editor plots is drawn as it changes over the
// clip, one line for each of its channels, between the lowest and the highest value its keys and their easings reach;
// before the first key and after the last the value holds. Any other value shows the shape of each easing, from the
// bottom to the top or the top to the bottom as the value rises or falls.
public sealed class InlineEasingGraphControl : Control
{
    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<InlineEasingGraphControl, IBrush?>(nameof(Brush), Brushes.White);

    private const double VerticalPadding = 1.0;

    // Keeps a value line off the edges of the row, where it would read as the row's border.
    private const double ValuePadding = 3.0;

    // A segment between two keys takes a sample every two pixels, up to this many.
    private const int MaxSamplesPerSegment = 64;

    // The progress of a sample at a key's own position that reads the value the segment had up to it.
    private const float JustBeforeKey = 1f - 1e-6f;

    private static readonly Dictionary<Color, IBrush> s_channelBrushes = [];

    private readonly Pen _pen = new()
    {
        LineJoin = PenLineJoin.Round,
        LineCap = PenLineCap.Round,
        Thickness = 1.5,
    };

    // How near the pointer is to a line that it is on. The row is not much higher.
    private const double LineReach = 4;

    private readonly Dictionary<IBrush, Pen> _channelPens = [];

    // The points that the lines were drawn through last.
    private readonly List<Point[]> _lines = [];

    private CompositeDisposable? _subscriptions;
    private ValueSamples? _valueSamples;

    static InlineEasingGraphControl()
    {
        AffectsRender<InlineEasingGraphControl>(BrushProperty);
    }

    // The later keyframe of the line that a choice of an easing would change, which is drawn as one.
    internal IKeyFrame? MarkedLine
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;

            field = value;
            InvalidateVisual();
        }
    }

    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        _subscriptions?.Dispose();
        _subscriptions = null;
        InvalidateSamples();

        if (this.IsAttachedToVisualTree())
            Connect();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _subscriptions?.Dispose();
        _subscriptions = null;
        _valueSamples = null;
    }

    private void Connect()
    {
        if (_subscriptions is not null || DataContext is not InlineAnimationLayerViewModel viewModel)
            return;

        _subscriptions = [];
        SubscribeToItems(viewModel, _subscriptions);
        viewModel.Property.ObserveAnimation
            .Select(animation => animation?.UseGlobalClock.GetObservable() ?? Observable.Return(false))
            .Switch()
            .Subscribe(_ => InvalidateSamples())
            .DisposeWith(_subscriptions);

        // These change only where the value holds outside the keys, not the samples between them.
        viewModel.LeftMargin.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.Element.BorderMargin.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.Element.Width.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
    }

    private void InvalidateSamples()
    {
        _valueSamples = null;
        InvalidateVisual();
    }

    private void SubscribeToItems(InlineAnimationLayerViewModel viewModel, CompositeDisposable subscriptions)
    {
        var perItemDisposables = new Dictionary<InlineKeyFrameViewModel, IDisposable>();

        Disposable.Create(() =>
        {
            foreach (var d in perItemDisposables.Values) d.Dispose();
            perItemDisposables.Clear();
        }).DisposeWith(subscriptions);

        viewModel.Items.ForEachItem(
            (idx, item) =>
            {
                var d = new CompositeDisposable();
                item.Left.Subscribe(_ => InvalidateSamples()).DisposeWith(d);
                item.Model.Edited += OnKeyFrameEdited;
                Disposable.Create(() => item.Model.Edited -= OnKeyFrameEdited).DisposeWith(d);
                // The graph editor moves the control points of an easing without replacing it.
                item.Model.Easing.GetObservable()
                    .Select(easing => easing is Beutl.Animation.Easings.Easing parameterized
                        ? Observable.FromEventPattern(h => parameterized.Changed += h, h => parameterized.Changed -= h)
                        : Observable.Never<System.Reactive.EventPattern<object>>())
                    .Switch()
                    .Subscribe(_ => InvalidateSamples())
                    .DisposeWith(d);
                perItemDisposables[item] = d;
                InvalidateSamples();
            },
            (idx, item) =>
            {
                if (perItemDisposables.TryGetValue(item, out var d))
                {
                    d.Dispose();
                    perItemDisposables.Remove(item);
                }
                InvalidateSamples();
            },
            () =>
            {
                foreach (var d in perItemDisposables.Values) d.Dispose();
                perItemDisposables.Clear();
                InvalidateSamples();
            })
            .DisposeWith(subscriptions);
    }

    private void OnKeyFrameEdited(object? sender, EventArgs e)
    {
        InvalidateSamples();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _lines.Clear();

        if (DataContext is not InlineAnimationLayerViewModel viewModel) return;

        if (viewModel.Property.Animation is IKeyFrameAnimation animation
            && GraphEditorViewViewModelFactory.GetFactory(animation) is { ChannelReaders: { Count: > 0 } } factory)
        {
            RenderValues(context, viewModel, animation, factory);
        }
        else
        {
            RenderEasings(context, viewModel);
        }

        if (MarkedLine is { } marked && this.TryFindResource("AnimatedBrush", ActualThemeVariant, out object? brush))
        {
            var pen = new Pen(brush as IBrush, 2.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            foreach (Point[] line in FindLine(marked))
                context.DrawGeometry(null, pen, new PolylineGeometry(line, isFilled: false));
        }
    }

    // The keyframe that the line at a point goes to. Nothing goes to the first one, and the value stays after the last.
    internal InlineKeyFrameViewModel? HitTestLine(Point point)
    {
        if (DataContext is not InlineAnimationLayerViewModel viewModel || _lines.Count == 0) return null;

        DrawnLine.Place place = _lines.Select(line => DrawnLine.FindNearest(line, point)).MinBy(place => place.Distance);
        if (place.Distance > LineReach) return null;

        InlineKeyFrameViewModel[] items = [.. viewModel.Items.OrderBy(item => item.Left.Value)];
        int index = Array.FindIndex(items, item => place.Point.X <= item.Left.Value + 0.01);
        return index > 0 ? items[index] : null;
    }

    // What is drawn from the keyframe before to this one.
    internal IEnumerable<Point[]> FindLine(IKeyFrame keyFrame)
    {
        if (DataContext is not InlineAnimationLayerViewModel viewModel) yield break;

        InlineKeyFrameViewModel[] items = [.. viewModel.Items.OrderBy(item => item.Left.Value)];
        int index = Array.FindIndex(items, item => ReferenceEquals(item.Model, keyFrame));
        if (index <= 0) yield break;

        double left = items[index - 1].Left.Value, right = items[index].Left.Value;
        foreach (Point[] line in _lines)
        {
            // Of two values at the earlier keyframe, the first one is where the line before it ends.
            int start = Array.FindLastIndex(line, point => point.X <= left + 0.01);
            int end = Array.FindLastIndex(line, point => point.X <= right + 0.01);
            if (end > Math.Max(start, 0)) yield return line[Math.Max(start, 0)..(end + 1)];
        }
    }

    private void RenderValues(DrawingContext context, InlineAnimationLayerViewModel viewModel, IKeyFrameAnimation animation,
        GraphEditorViewViewModelFactory factory)
    {
        if (viewModel.Items.Count == 0) return;

        double top = ValuePadding;
        double usable = Bounds.Height - ValuePadding * 2;
        if (usable <= 0) return;

        // A separated relative track can consult a unit schedule at scene time during interpolation.
        MediaTime sampleOrigin = animation.HierarchicalParent is IComponentAnimation components
                                 && (components.ValueType == typeof(Graphics.RelativePoint)
                                     || components.ValueType == typeof(Graphics.RelativeRect))
            ? animation.ToScene(MediaTime.Zero)
            : MediaTime.Zero;
        ValueSamples samples = _valueSamples is { } cached
                               && ReferenceEquals(cached.Animation, animation)
                               && ReferenceEquals(cached.Owner, animation.HierarchicalParent)
                               && ReferenceEquals(cached.Factory, factory)
                               && cached.Origin == sampleOrigin
            ? cached
            : SampleValues(viewModel.Items, animation, factory, sampleOrigin);
        if (_subscriptions is not null)
            _valueSamples = samples;

        double clipLeft = viewModel.Element.BorderMargin.Value.Left - viewModel.LeftMargin.Value.Left;
        double clipRight = clipLeft + viewModel.Element.Width.Value;
        bool holdLeft = clipLeft < samples.FirstX;
        bool holdRight = clipRight > samples.LastX;
        double min = samples.Min;
        double max = samples.Max;
        if (holdRight)
        {
            foreach (double value in samples.LastValues)
                ValueLine.IncludeInRange(value, ref min, ref max);
        }

        if (min > max) return;

        ValueLine[] lines = samples.Lines;
        IReadOnlyList<string> names = factory.ChannelNames;
        for (int channel = 0; channel < lines.Length; channel++)
        {
            ValueLine line = lines[channel];
            Pen pen = GetChannelPen(channel < names.Count ? names[channel] : "Self", lines.Length);
            var points = new List<Point>();
            int count = line.X.Length;
            for (int i = holdLeft ? -1 : 0; i < count + (holdRight ? 1 : 0); i++)
            {
                // The leading hold repeats the first sample; a trailing hold uses the actual last key,
                // which need not be the result of sampling a custom easing at progress 1.
                (double x, double value) = i < 0
                    ? (clipLeft, line.Values[0])
                    : i == count ? (clipRight, samples.LastValues[channel]) : (line.X[i], line.Values[i]);
                if (double.IsFinite(value)) points.Add(new Point(x, top + ValueLine.ToHeight(value, min, max) * usable));
                else DrawLine(context, pen, points);
            }

            DrawLine(context, pen, points);
        }
    }

    // Takes the points, so that those of the next line can follow.
    private void DrawLine(DrawingContext context, Pen pen, List<Point> points)
    {
        if (points.Count > 1)
        {
            Point[] line = [.. points];
            _lines.Add(line);
            context.DrawGeometry(null, pen, new PolylineGeometry(line, isFilled: false));
        }

        points.Clear();
    }

    private static ValueSamples SampleValues(CoreList<InlineKeyFrameViewModel> items, IKeyFrameAnimation animation,
        GraphEditorViewViewModelFactory factory, MediaTime origin)
    {
        var keys = new (double X, IKeyFrame Model)[items.Count];
        for (int i = 0; i < items.Count; i++)
            keys[i] = (items[i].Left.Value, items[i].Model);

        // By where they are drawn, which a drag moves before the keys themselves.
        Array.Sort(keys, static (a, b) => a.X.CompareTo(b.X));
        double firstX = keys[0].X;
        (double lastX, IKeyFrame last) = keys[^1];
        IReadOnlyList<Func<object?, double>> readers = factory.ChannelReaders!;
        ValueLine[] lines = ValueLine.Sample(animation, keys, firstX, lastX, readers);
        ValueLine.TryGetRange(lines, out double min, out double max);
        object? lastValue = KeyValues.For(animation.ValueType).ValueOf(last);
        double[] lastValues = new double[readers.Count];
        for (int channel = 0; channel < lastValues.Length; channel++)
            lastValues[channel] = readers[channel](lastValue);

        return new ValueSamples(animation, animation.HierarchicalParent, factory, origin, lines, firstX, lastX, lastValues,
            min, max);
    }

    private sealed record ValueSamples(IKeyFrameAnimation Animation, object? Owner, GraphEditorViewViewModelFactory Factory,
        MediaTime Origin, ValueLine[] Lines, double FirstX, double LastX, double[] LastValues, double Min, double Max);

    // A value with one channel, and a color's alpha, take the row's foreground; the other channels take the colors the
    // graph editor draws them in.
    private Pen GetChannelPen(string name, int channelCount)
    {
        IBrush? brush = channelCount == 1 || name is "Self" or "Alpha"
            ? Brush
            : GetChannelBrush(GraphEditorViewViewModel.GetChannelColor(name));
        if (brush is null)
        {
            _pen.Brush = null;
            return _pen;
        }

        if (!_channelPens.TryGetValue(brush, out Pen? pen))
        {
            pen = new Pen(brush, _pen.Thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            _channelPens[brush] = pen;
        }

        return pen;
    }

    private static IBrush GetChannelBrush(Color color)
    {
        if (!s_channelBrushes.TryGetValue(color, out IBrush? brush))
        {
            brush = new ImmutableSolidColorBrush(color);
            s_channelBrushes[color] = brush;
        }

        return brush;
    }

    private void RenderEasings(DrawingContext context, InlineAnimationLayerViewModel viewModel)
    {
        CoreList<InlineKeyFrameViewModel> items = viewModel.Items;
        if (items.Count < 2) return;

        var sorted = new (double left, IKeyFrame model)[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            sorted[i] = (items[i].Left.Value, items[i].Model);
        }
        Array.Sort(sorted, static (a, b) => a.left.CompareTo(b.left));

        double height = Bounds.Height;
        double usableHeight = height - VerticalPadding * 2;
        if (usableHeight <= 0) return;

        _pen.Brush = Brush;

        for (int i = 0; i < sorted.Length - 1; i++)
        {
            double left = sorted[i].left;
            double right = sorted[i + 1].left;
            double segmentWidth = right - left;

            if (segmentWidth < 2) continue;

            Easing easing = sorted[i + 1].model.Easing.Value;
            int comparison = Compare(sorted[i].model.Value, sorted[i + 1].model.Value);

            int sampleCount = Math.Clamp((int)segmentWidth, 2, 100);
            var points = new List<Point>();
            for (int j = 0; j <= sampleCount; j++)
            {
                float progress = j / (float)sampleCount;
                float eased = Math.Clamp(easing.Ease(progress), 0f, 1f);
                double y = comparison > 0 ? VerticalPadding + eased * usableHeight
                    : comparison < 0 ? height - VerticalPadding - eased * usableHeight
                    : height / 2;
                points.Add(new Point(left + progress * segmentWidth, y));
            }

            DrawLine(context, _pen, points);
        }
    }

    private static int Compare(object? prevValue, object? nextValue)
    {
        if (prevValue is IComparable comparable && nextValue != null)
        {
            return comparable.CompareTo(nextValue);
        }

        return 1;
    }

    // One channel of the value at each sample, from the left of the row.
    internal sealed class ValueLine(double[] x, double[] values)
    {
        public double[] X { get; } = x;

        public double[] Values { get; } = values;

        // Samples the value at each key, every two pixels between two keys, and at the clip's edges outside them. keys
        // are where the keys are drawn, from left to right.
        public static ValueLine[] Sample(IKeyFrameAnimation animation, IReadOnlyList<(double X, IKeyFrame Model)> keys,
            double clipLeft, double clipRight, IReadOnlyList<Func<object?, double>> readers)
        {
            var x = new List<double>();
            var values = new List<object?>();
            KeyValues sampler = KeyValues.For(animation.ValueType);
            (double firstX, IKeyFrame first) = keys[0];
            if (clipLeft < firstX)
            {
                x.Add(clipLeft);
                values.Add(sampler.ValueOf(first));
            }

            x.Add(firstX);
            values.Add(sampler.ValueOf(first));
            for (int i = 1; i < keys.Count; i++)
            {
                (double from, IKeyFrame previous) = keys[i - 1];
                (double to, IKeyFrame next) = keys[i];
                double width = to - from;
                int count = Math.Clamp((int)(width / 2), 1, MaxSamplesPerSegment);
                for (int j = 1; j <= count; j++)
                {
                    float progress = j / (float)count;
                    if (j == count)
                    {
                        // The value just before the key, so a value that holds until the key jumps there rather than
                        // ramping over the last sample.
                        x.Add(to);
                        values.Add(sampler.ValueAt(animation, previous, next, JustBeforeKey));
                    }

                    x.Add(from + width * progress);
                    values.Add(sampler.ValueAt(animation, previous, next, progress));
                }
            }

            (double lastX, IKeyFrame last) = keys[^1];
            if (clipRight > lastX)
            {
                x.Add(clipRight);
                values.Add(sampler.ValueOf(last));
            }

            double[] positions = [.. x];
            var lines = new ValueLine[readers.Count];
            for (int channel = 0; channel < lines.Length; channel++)
            {
                Func<object?, double> read = readers[channel];
                var channelValues = new double[values.Count];
                for (int i = 0; i < channelValues.Length; i++)
                {
                    channelValues[i] = read(values[i]);
                }

                lines[channel] = new ValueLine(positions, channelValues);
            }

            return lines;
        }

        // The lowest and the highest value of every channel, false when there is none.
        public static bool TryGetRange(IReadOnlyList<ValueLine> lines, out double min, out double max)
        {
            min = double.PositiveInfinity;
            max = double.NegativeInfinity;
            foreach (ValueLine line in lines)
            {
                foreach (double value in line.Values)
                    IncludeInRange(value, ref min, ref max);
            }

            return min <= max;
        }

        internal static void IncludeInRange(double value, ref double min, ref double max)
        {
            if (!double.IsFinite(value)) return;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }

        // Where value lies from the top of the drawn height, 0 at the top and 1 at the bottom, or halfway when every
        // value is the same.
        public static double ToHeight(double value, double min, double max)
        {
            double range = max - min;
            if (double.IsPositiveInfinity(range))
            {
                // Halve the operands before subtracting so both differences fit in a double.
                return (max * 0.5 - value * 0.5) / (max * 0.5 - min * 0.5);
            }

            return range < 1e-9 ? 0.5 : (max - value) / range;
        }
    }

    // The values a key frame animation of some value type gives, as objects.
    private abstract class KeyValues
    {
        private static readonly Dictionary<Type, KeyValues> s_byType = [];

        public static KeyValues For(Type type)
        {
            if (!s_byType.TryGetValue(type, out KeyValues? values))
            {
                values = (KeyValues)Activator.CreateInstance(typeof(KeyValues<>).MakeGenericType(type))!;
                s_byType[type] = values;
            }

            return values;
        }

        public abstract object? ValueOf(IKeyFrame key);

        // The value at progress, from 0 at previous to 1 at next, as the animation interpolates between them.
        public abstract object? ValueAt(IKeyFrameAnimation animation, IKeyFrame previous, IKeyFrame next, float progress);
    }

    private sealed class KeyValues<T> : KeyValues
    {
        public override object? ValueOf(IKeyFrame key) => key is KeyFrame<T> typed ? typed.Value.Value : null;

        public override object? ValueAt(IKeyFrameAnimation animation, IKeyFrame previous, IKeyFrame next, float progress)
        {
            if (animation is not KeyFrameAnimation<T> typed
                || previous is not KeyFrame<T> from
                || next is not KeyFrame<T> to)
            {
                return null;
            }

            T? fromValue = from.Value.Value;
            T? toValue = to.Value.Value;
            if (fromValue is null) return toValue;
            if (toValue is null) return fromValue;

            MediaTime fromTime = from.KeyTime.Value;
            MediaTime toTime = to.KeyTime.Value;
            var time = new MediaTime(fromTime.Flicks + (long)((toTime.Flicks - fromTime.Flicks) * (double)progress));
            return typed.InterpolateValues(to.Easing.Value.Ease(progress), fromValue, toValue, fromTime, toTime, time);
        }
    }
}

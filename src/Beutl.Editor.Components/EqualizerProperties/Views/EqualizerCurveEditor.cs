using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Editor.Components.EqualizerProperties.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.EqualizerProperties.Views;

public sealed partial class EqualizerCurveEditor : AudioCanvas
{
    public const float MinFrequency = 20f;
    public const float MaxFrequency = 20000f;
    public const float MinGain = -24f;
    public const float MaxGain = 24f;
    public const float MinQ = 0.1f;
    public const float MaxQ = 18f;
    private const double HandleRadius = 6.0;
    private const double HitTestRadius = 10.0;

    // Keeps the largest handle inside the frame at the plot's edges.
    private const double PlotInset = 12.0;

    // Used only when the host has not bound a session sample rate (e.g. design-time).
    private const int DefaultResponseSampleRate = 48000;

    private static readonly float[] s_gridFrequencies = [50, 100, 200, 500, 1000, 2000, 5000, 10000];

    private int _draggingIndex = -1;
    private float _dragStartFrequency;
    private float _dragStartGain;
    private Point _dragStartPoint;
    private int _hoverIndex = -1;
    private readonly List<Action> _bandSubscriptions = [];

    private DispatcherTimer? _wheelCommitTimer;
    private int _wheelBandIndex = -1;
    private EqualizerBandItemViewModel? _wheelBandVm;
    private float _wheelStartQ;

    // The playhead when the drag or the turn of the wheel began.
    private MediaTime _editTime;

    private ObservableCollection<EqualizerBandItemViewModel>? _bandViewModels;
    private bool _isAttached;
    private Pen? _gridPen;
    private Pen? _curvePen;
    private BandParameters[] _responseBands = [];
    private int _curveSampleRate;
    private Rect _curveBounds;

    static EqualizerCurveEditor()
    {
        AffectsRender<EqualizerCurveEditor>(
            GridBrushProperty,
            CurveBrushProperty,
            BandViewModelsProperty,
            SelectedBandIndexProperty,
            CurrentTimeProperty,
            SampleRateProperty
        );
        BandViewModelsProperty.Changed.AddClassHandler<EqualizerCurveEditor>(
            (o, e) =>
                o.OnBandViewModelsChanged(
                    e.OldValue as ObservableCollection<EqualizerBandItemViewModel>,
                    e.NewValue as ObservableCollection<EqualizerBandItemViewModel>
                )
        );
    }

    public EqualizerCurveEditor()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    // The lines between the axes.
    [GeneratedStyledProperty]
    public partial IBrush? GridBrush { get; set; }

    // The response curve.
    [GeneratedStyledProperty]
    public partial IBrush? CurveBrush { get; set; }

    [GeneratedStyledProperty]
    public partial ObservableCollection<EqualizerBandItemViewModel>? BandViewModels { get; set; }

    [GeneratedStyledProperty(DefaultValue = -1, DefaultBindingMode = Avalonia.Data.BindingMode.TwoWay)]
    public partial int SelectedBandIndex { get; set; }

    [GeneratedStyledProperty]
    public partial MediaTime CurrentTime { get; set; }

    [GeneratedStyledProperty(DefaultValue = DefaultResponseSampleRate)]
    public partial int SampleRate { get; set; }

    // The playhead, which stands still for the curve during an edit, so that all of the edit goes to the keyframe it began
    // with.
    private MediaTime EditTime => _draggingIndex >= 0 || _wheelBandVm is not null ? _editTime : CurrentTime;

    private int EffectiveSampleRate => SampleRate > 0 ? SampleRate : DefaultResponseSampleRate;

    private float EffectiveMaxFrequency => Math.Min(MaxFrequency, EffectiveSampleRate / 2f - 1f);

    internal StreamGeometry? ResponseCurve { get; private set; }

    private void OnBandViewModelsChanged(
        ObservableCollection<EqualizerBandItemViewModel>? oldValue,
        ObservableCollection<EqualizerBandItemViewModel>? newValue
    )
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        // A swap disposes every ViewModel we might still be tracking, so forget drag/wheel targets.
        _draggingIndex = -1;

        // Detach from the old collection regardless of visual-tree state so we don't leak a reference
        // to a VM we no longer own. Attach-time re-subscription is handled in OnAttachedToVisualTree.
        if (oldValue is not null)
            oldValue.CollectionChanged -= OnBandsCollectionChanged;

        _bandViewModels = newValue;

        if (_isAttached)
        {
            if (newValue is not null)
                newValue.CollectionChanged += OnBandsCollectionChanged;
            ResubscribeBandProperties();
        }
    }

    private void OnBandsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        _draggingIndex = -1;
        ResubscribeBandProperties();
        InvalidateVisual();
    }

    private void ResubscribeBandProperties()
    {
        UnsubscribeBandProperties();

        if (_bandViewModels is null)
            return;

        foreach (var vm in _bandViewModels)
        {
            var band = vm.Band;
            _bandSubscriptions.Add(SubscribeChanges(band.Frequency));
            _bandSubscriptions.Add(SubscribeChanges(band.Gain));
            _bandSubscriptions.Add(SubscribeChanges(band.Q));
            _bandSubscriptions.Add(SubscribeEdited(band.FilterType));
            _bandSubscriptions.Add(SubscribeEdited(band.IsEnabled));
        }
    }

    private void UnsubscribeBandProperties()
    {
        foreach (var unsubscribe in _bandSubscriptions)
        {
            unsubscribe();
        }
        _bandSubscriptions.Clear();
    }

    private Action SubscribeChanges(IProperty property) =>
        AnimationOperations.ObserveChanges(property).Subscribe(_ => InvalidateVisual()).Dispose;

    private Action SubscribeEdited(INotifyEdited notifier)
    {
        EventHandler handler = (_, _) => InvalidateVisual();
        notifier.Edited += handler;
        return () => notifier.Edited -= handler;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_bandViewModels is not { Count: > 0 })
            return;

        _wheelCommitTimer?.Stop();
        FlushWheelCommit();

        var point = e.GetPosition(this);
        int hit = HitTestHandle(point);
        if (hit >= 0)
        {
            _editTime = CurrentTime;
            _draggingIndex = hit;
            var vm = _bandViewModels[hit];
            _dragStartFrequency = vm.GetEffectiveValue(vm.Band.Frequency, EditTime);
            _dragStartGain = vm.GetEffectiveValue(vm.Band.Gain, EditTime);
            _dragStartPoint = point;
            SelectedBandIndex = hit;
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_bandViewModels is null)
            return;

        var point = e.GetPosition(this);

        if (_draggingIndex >= 0 && _draggingIndex < _bandViewModels.Count)
        {
            var vm = _bandViewModels[_draggingIndex];
            var band = vm.Band;
            bool shift = (e.KeyModifiers & KeyModifiers.Shift) == KeyModifiers.Shift;
            double dx = point.X - _dragStartPoint.X;
            double dy = point.Y - _dragStartPoint.Y;

            bool onlyVertical = shift && Math.Abs(dy) >= Math.Abs(dx);
            bool onlyHorizontal = shift && Math.Abs(dx) > Math.Abs(dy);

            bool canUpdateFrequency = !onlyVertical && vm.CanEditProperty(band.Frequency);
            float effectiveFreq = canUpdateFrequency
                ? FrequencyFromX(point.X)
                : vm.GetEffectiveValue(band.Frequency, EditTime);

            if (
                !onlyHorizontal
                && EqualizerBandItemViewModel.IsGainUsed(band.FilterType.Value)
                && vm.CanEditProperty(band.Gain)
            )
            {
                float targetCompositeDb = GainFromY(point.Y);
                float othersContribution = CalculateResponseDb(
                    effectiveFreq,
                    ReadResponseBands(),
                    EffectiveSampleRate,
                    _draggingIndex
                );
                float responseRatio = GainToResponseRatioAtF0(band.FilterType.Value);
                float newGain = Math.Clamp((targetCompositeDb - othersContribution) / responseRatio, MinGain, MaxGain);
                float oldGain = vm.GetEffectiveValue(band.Gain, EditTime);
                if (!AreEqual(oldGain, newGain))
                {
                    vm.SetPropertyValue(band.Gain, EditTime, newGain);
                }
            }

            if (canUpdateFrequency)
            {
                float oldFreq = vm.GetEffectiveValue(band.Frequency, EditTime);
                if (!AreEqual(oldFreq, effectiveFreq))
                {
                    vm.SetPropertyValue(band.Frequency, EditTime, effectiveFreq);
                }
            }

            InvalidateVisual();
        }
        else
        {
            int newHover = HitTestHandle(point);
            if (newHover != _hoverIndex)
            {
                _hoverIndex = newHover;
                InvalidateVisual();
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishDrag();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        FinishDrag();
    }

    private void FinishDrag()
    {
        if (_draggingIndex >= 0 && _bandViewModels is not null && _draggingIndex < _bandViewModels.Count)
        {
            var vm = _bandViewModels[_draggingIndex];
            float newGain = vm.GetEffectiveValue(vm.Band.Gain, EditTime);
            float newFreq = vm.GetEffectiveValue(vm.Band.Frequency, EditTime);

            if (!AreEqual(newGain, _dragStartGain) || !AreEqual(newFreq, _dragStartFrequency))
            {
                vm.Commit();
            }
            else
            {
                Restore(vm, vm.Band.Gain, _dragStartGain);
                Restore(vm, vm.Band.Frequency, _dragStartFrequency);
                vm.EndEdit();
            }

            InvalidateVisual();
        }

        _draggingIndex = -1;
    }

    // Writes back the value an edit began with, from which its steps can have come back rounded.
    private void Restore(EqualizerBandItemViewModel vm, IProperty<float> property, float value)
    {
        if (vm.CanEditProperty(property))
            vm.SetPropertyValue(property, EditTime, value);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_bandViewModels is null)
            return;

        var point = e.GetPosition(this);
        int hit = HitTestHandle(point);
        if (hit < 0)
            return;

        var vm = _bandViewModels[hit];
        if (!vm.CanEditProperty(vm.Band.Q))
            return;
        if (e.Delta.Y == 0)
            return;
        if (_wheelBandIndex != hit)
            FlushWheelCommit();
        float oldQ = vm.GetEffectiveValue(vm.Band.Q, EditTime);
        double factor = e.Delta.Y > 0 ? 1.1 : 1.0 / 1.1;
        float newQ = Math.Clamp((float)(oldQ * factor), MinQ, MaxQ);
        if (!AreEqual(oldQ, newQ))
        {
            if (_wheelBandIndex != hit)
            {
                if (_draggingIndex < 0)
                    _editTime = CurrentTime;
                _wheelBandIndex = hit;
                _wheelBandVm = vm;
                _wheelStartQ = oldQ;
            }

            vm.SetPropertyValue(vm.Band.Q, EditTime, newQ);
            InvalidateVisual();

            RestartWheelTimer();
        }
        e.Handled = true;
    }

    private void RestartWheelTimer()
    {
        if (_wheelCommitTimer is null)
        {
            _wheelCommitTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };
            _wheelCommitTimer.Tick += OnWheelCommitTick;
        }
        _wheelCommitTimer.Stop();
        _wheelCommitTimer.Start();
    }

    private void OnWheelCommitTick(object? sender, EventArgs e)
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
    }

    private void FlushWheelCommit()
    {
        var vm = _wheelBandVm;
        if (vm is null)
            return;

        bool changed = !AreEqual(_wheelStartQ, vm.GetEffectiveValue(vm.Band.Q, EditTime));
        if (!changed)
            Restore(vm, vm.Band.Q, _wheelStartQ);
        _wheelBandVm = null;
        _wheelBandIndex = -1;
        if (changed)
        {
            vm.Commit();
        }
        else
        {
            vm.EndEdit();
        }

        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (_bandViewModels is not null)
            _bandViewModels.CollectionChanged += OnBandsCollectionChanged;
        ResubscribeBandProperties();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        FinishDrag();

        if (_bandViewModels is not null)
            _bandViewModels.CollectionChanged -= OnBandsCollectionChanged;
        UnsubscribeBandProperties();
        _isAttached = false;

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        DrawFrame(context);
        Rect area = PlotBounds;
        Pen line = LinePen;
        Pen grid = GetPen(ref _gridPen, GridBrush);

        for (int db = -18; db <= 18; db += 6)
        {
            double y = YFromGain(db);
            context.DrawLine(db == 0 ? line : grid, new Point(area.Left, y), new Point(area.Right, y));
        }

        foreach (float freq in s_gridFrequencies)
        {
            double x = XFromFrequency(freq);
            bool isDecade = Math.Abs(Math.Log10(freq) - Math.Round(Math.Log10(freq))) < 0.01;
            context.DrawLine(isDecade ? line : grid, new Point(x, area.Top), new Point(x, area.Bottom));
        }

        context.DrawRectangle(null, line, area);

        var bands = ReadResponseBands();
        if (bands.IsEmpty)
            return;

        int sampleRate = EffectiveSampleRate;
        if (ResponseCurve is null || _curveBounds != area || _curveSampleRate != sampleRate)
        {
            ResponseCurve = BuildResponseCurve(bands, sampleRate);
            _curveBounds = area;
            _curveSampleRate = sampleRate;
        }
        context.DrawGeometry(null, GetPen(ref _curvePen, CurveBrush, 2, PenLineJoin.Round), ResponseCurve);

        for (int i = 0; i < bands.Length; i++)
        {
            if (!bands[i].IsEnabled)
                continue;

            Point center = GetHandleCenter(bands[i].Frequency, bands);
            bool isSelected = i == SelectedBandIndex;
            bool isHover = i == _hoverIndex || i == _draggingIndex;
            double radius = isSelected || isHover ? HandleRadius + 2 : HandleRadius;

            DrawHandle(context, center, radius, isSelected);
        }
    }

    // Pointer input can arrive before the next render, so both paths refresh the same band values.
    private ReadOnlySpan<BandParameters> ReadResponseBands()
    {
        int count = _bandViewModels?.Count ?? 0;
        if (_responseBands.Length != count)
        {
            _responseBands = new BandParameters[count];
            ResponseCurve = null;
        }

        var time = EditTime;
        for (int i = 0; i < count; i++)
        {
            var vm = _bandViewModels![i];
            var band = vm.Band;
            var parameters = band.IsEnabled.Value
                ? new BandParameters(
                    true,
                    band.FilterType.Value,
                    vm.GetEffectiveValue(band.Frequency, time),
                    Math.Max(vm.GetEffectiveValue(band.Q, time), MinQ),
                    vm.GetEffectiveValue(band.Gain, time)
                )
                : default;
            if (_responseBands[i] != parameters)
            {
                _responseBands[i] = parameters;
                ResponseCurve = null;
            }
        }
        return _responseBands;
    }

    private StreamGeometry BuildResponseCurve(ReadOnlySpan<BandParameters> bands, int sampleRate)
    {
        const int samples = 256;
        // One stroke, so the segment ends do not leave seams along the curve.
        var curve = new StreamGeometry();
        using var ctx = curve.Open();
        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / (samples - 1);
            float freq = (float)(MinFrequency * Math.Pow(MaxFrequency / MinFrequency, t));
            float db = CalculateResponseDb(freq, bands, sampleRate);
            var point = new Point(XFromFrequency(freq), YFromGain(db));
            if (i == 0)
                ctx.BeginFigure(point, false);
            else
                ctx.LineTo(point);
        }
        ctx.EndFigure(false);
        return curve;
    }

    private int HitTestHandle(Point point)
    {
        var bands = ReadResponseBands();
        for (int i = 0; i < bands.Length; i++)
        {
            if (!bands[i].IsEnabled)
                continue;

            Point center = GetHandleCenter(bands[i].Frequency, bands);
            double dx = point.X - center.X;
            double dy = point.Y - center.Y;
            if (dx * dx + dy * dy <= HitTestRadius * HitTestRadius)
            {
                return i;
            }
        }
        return -1;
    }

    // A band's handle sits on the combined response curve at the band's frequency.
    internal Point GetHandleCenter(EqualizerBandItemViewModel vm) =>
        GetHandleCenter(vm.GetEffectiveValue(vm.Band.Frequency, EditTime), ReadResponseBands());

    private Point GetHandleCenter(float frequency, ReadOnlySpan<BandParameters> bands)
    {
        double x = XFromFrequency(frequency);
        double y = YFromGain(CalculateResponseDb(frequency, bands, EffectiveSampleRate));
        return new Point(x, y);
    }

    internal Rect PlotBounds => Inset(PlotInset, PlotInset);

    private double XFromFrequency(float frequency)
    {
        double t =
            (Math.Log10(Math.Clamp(frequency, MinFrequency, MaxFrequency)) - Math.Log10(MinFrequency))
            / (Math.Log10(MaxFrequency) - Math.Log10(MinFrequency));
        return PlotBounds.X + t * PlotBounds.Width;
    }

    private float FrequencyFromX(double x)
    {
        double t = Math.Clamp((x - PlotBounds.X) / PlotBounds.Width, 0, 1);
        double f = Math.Pow(10, Math.Log10(MinFrequency) + t * (Math.Log10(MaxFrequency) - Math.Log10(MinFrequency)));
        // Clamp to session Nyquist so dragging cannot set a target the filter will silently rewrite.
        return (float)Math.Clamp(f, MinFrequency, EffectiveMaxFrequency);
    }

    private double YFromGain(float gain)
    {
        double t = 1.0 - (Math.Clamp(gain, MinGain, MaxGain) - MinGain) / (MaxGain - MinGain);
        return PlotBounds.Y + t * PlotBounds.Height;
    }

    private float GainFromY(double y)
    {
        double t = 1.0 - Math.Clamp((y - PlotBounds.Y) / PlotBounds.Height, 0, 1);
        return (float)Math.Clamp(MinGain + t * (MaxGain - MinGain), MinGain, MaxGain);
    }

    private static float CalculateResponseDb(
        float frequency,
        ReadOnlySpan<BandParameters> bands,
        int sampleRate,
        int excludeIndex = -1
    )
    {
        double total = 0.0;
        for (int i = 0; i < bands.Length; i++)
        {
            var band = bands[i];
            if (!band.IsEnabled || i == excludeIndex)
                continue;
            total += BiQuadFilter.CalculateResponseDb(
                band.FilterType,
                band.Frequency,
                band.Q,
                band.Gain,
                sampleRate,
                frequency
            );
        }
        return (float)total;
    }

    private static float GainToResponseRatioAtF0(BiQuadFilterType type) =>
        type switch
        {
            BiQuadFilterType.LowShelf or BiQuadFilterType.HighShelf => 0.5f,
            _ => 1.0f,
        };

    private static bool AreEqual(float a, float b) => Math.Abs(a - b) < 1e-5f;

    private readonly record struct BandParameters(
        bool IsEnabled,
        BiQuadFilterType FilterType,
        float Frequency,
        float Q,
        float Gain
    );
}

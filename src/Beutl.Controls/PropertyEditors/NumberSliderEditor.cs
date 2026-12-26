using System.Numerics;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

// A NumberEditor with a slider, raising the same ValueChanged and ValueConfirmed as a scrub of the header.
// A ValueSlider beside the box follows the pointer in steps of SmallChange: a press on the thumb grabs it where it is,
// one elsewhere puts the value there, Alt or Command make a drag a tenth as fast, and a double click returns to Origin,
// the property's default.
// A ValueSliderField over the box is dragged as the header is, by how far the pointer moves and with the pointer
// locked, wherever in the box the drag starts. A press that does not travel edits the text instead.
[TemplatePart("PART_Slider", typeof(ValueSlider))]
[PseudoClasses(":sliding")]
public class NumberSliderEditor<TValue> : NumberEditor<TValue>
    where TValue : INumber<TValue>
{
    public static readonly StyledProperty<double> MinimumProperty = AvaloniaProperty.Register<
        NumberSliderEditor<TValue>,
        double
    >(nameof(Minimum));

    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<
        NumberSliderEditor<TValue>,
        double
    >(nameof(Maximum), 100);

    public static readonly StyledProperty<double> OriginProperty = AvaloniaProperty.Register<
        NumberSliderEditor<TValue>,
        double
    >(nameof(Origin));

    private readonly CompositeDisposable _sliderHandlers = [];

    // The drag of a ValueSliderField, which is the box's own.
    private readonly NumberBoxDrag _boxDrag;
    private ValueSlider? _slider;
    private TValue _slideStart = TValue.Zero;

    // Where a drag of a ValueSlider beside the box has taken the value, and how the pointer sits on the thumb.
    private double _slideValue;
    private double _grabOffset;
    private double _lastX;
    private bool _sliding;
    private bool _showsRange = true;

    public NumberSliderEditor()
    {
        _boxDrag = new NumberBoxDrag(
            this,
            began: BeginSlide,
            scrub: ApplyScrub,
            ended: () => ConfirmValue(_slideStart),
            clicked: _ => EditText(),
            stopped: StopSlide,
            // Text that does not parse is not scrubbed, as by the header; the release edits it, as a click does.
            canBegin: () => InnerTextBox is not { } box || !DataValidationErrors.GetHasErrors(box)
        );
    }

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Origin
    {
        get => GetValue(OriginProperty);
        set => SetValue(OriginProperty, value);
    }

    // Whether a slider over the box shows where the value sits. The box of a number with no range to show takes a drag
    // all the same.
    internal bool ShowsRange
    {
        get => _showsRange;
        set
        {
            _showsRange = value;
            UpdateSlider();
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _sliderHandlers.Clear();
        base.OnApplyTemplate(e);
        _slider = e.NameScope.Find<ValueSlider>("PART_Slider");
        if (_slider != null)
        {
            const RoutingStrategies routes = RoutingStrategies.Direct | RoutingStrategies.Bubble;
            if (_slider.EditsOnClick)
            {
                _boxDrag.Subscribe(_slider, _sliderHandlers, routes);
            }
            else
            {
                new ScrubHeaderHandlers(
                    OnSliderPointerPressed,
                    OnSliderPointerReleased,
                    OnSliderPointerMoved,
                    OnSliderPointerCaptureLost,
                    routes
                ).SubscribePointer(_slider, _sliderHandlers);
            }

            _slider.AddDisposableHandler(ContextRequestedEvent, OnSliderContextRequested).DisposeWith(_sliderHandlers);
            UpdateSlider();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (
            change.Property == ValueProperty
            || change.Property == MinimumProperty
            || change.Property == MaximumProperty
            || change.Property == OriginProperty
        )
        {
            UpdateSlider();
        }
    }

    private void UpdateSlider()
    {
        if (_slider == null)
            return;

        _slider.Minimum = Minimum;
        _slider.Maximum = Maximum;
        _slider.Origin = Origin;
        _slider.Value = double.CreateTruncating(Value);
        if (_slider is ValueSliderField field)
            field.ShowsValue = ShowsRange;
    }

    private void OnSliderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_slider == null || IsReadOnly || ValueDragOwner != null)
            return;

        PointerPoint point = e.GetCurrentPoint(_slider);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        if (e.ClickCount == 2)
        {
            // The default is applied as it is, even when it does not fall on a step.
            TValue before = Value;
            ApplyAbsoluteValue(TValue.CreateTruncating(Origin));
            ConfirmValue(before);
            return;
        }

        EndTextEditing();
        e.Pointer.Capture(_slider);
        GrabThumb(_slider, e.Pointer, point.Position.X);
    }

    private void BeginSlide()
    {
        _sliding = true;
        PseudoClasses.Set(":sliding", true);
        _slideStart = Value;
    }

    private void GrabThumb(ValueSlider slider, IPointer pointer, double x)
    {
        BeginSlide();
        BeginValueDrag(slider, pointer, StopSlide);
        double thumbX = slider.XOf(double.CreateTruncating(Value));
        bool onThumb = Math.Abs(x - thumbX) <= ValueSlider.ThumbRadius + 2;
        _lastX = x;
        _slideValue = double.CreateTruncating(Value);
        _grabOffset = onThumb ? x - thumbX : 0;
        if (!onThumb)
        {
            _slideValue = slider.ValueAt(x);
            Slide(_slideValue);
        }
    }

    private void OnSliderPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_sliding || _slider == null)
            return;

        PointerPoint point = e.GetCurrentPoint(_slider);
        if (!point.Properties.IsLeftButtonPressed)
        {
            // The release never reached the slider.
            EndSlide();
            return;
        }

        e.Handled = true;
        FollowPointer(_slider, point.Position.X, e.KeyModifiers);
    }

    private void FollowPointer(ValueSlider slider, double x, KeyModifiers modifiers)
    {
        if (NumberEditorHelper.IsFineModifier(modifiers))
        {
            _slideValue = Math.Clamp(_slideValue + ((x - _lastX) * slider.ValuePerPixel * 0.1), Minimum, Maximum);
            // A plain drag goes on from here rather than jumping back under the pointer.
            _grabOffset = x - slider.XOf(_slideValue);
        }
        else
        {
            _slideValue = slider.ValueAt(x - _grabOffset);
        }

        _lastX = x;
        Slide(_slideValue);
    }

    private void OnSliderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_sliding || e.InitialPressMouseButton != MouseButton.Left)
            return;

        e.Handled = true;
        EndSlide();
    }

    // A slider over the box stands in front of the box's own menu of cut, copy and paste, so it opens that.
    private void OnSliderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (
            _slider is not { EditsOnClick: true }
            || InnerTextBox is not { ContextFlyout: PopupFlyoutBase flyout } textBox
        )
            return;

        e.Handled = true;
        EditText();
        flyout.ShowAt(textBox, showAtPointer: true);
    }

    private void EditText()
    {
        if (InnerTextBox is { } textBox && textBox.Focus())
            textBox.SelectAll();
    }

    private void OnSliderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndSlide();

    private void EndSlide()
    {
        if (!_sliding)
            return;

        StopSlide();
        ConfirmValue(_slideStart);
        CompleteValueDrag();
    }

    private void StopSlide()
    {
        _sliding = false;
        PseudoClasses.Set(":sliding", false);
    }

    private void Slide(double value) =>
        ApplyValue(
            TValue.CreateTruncating(NumberEditorHelper.RoundToStep(value, double.CreateTruncating(SmallChange)))
        );
}

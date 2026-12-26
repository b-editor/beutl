using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Extensibility;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.Controls.PropertyEditors;

// The values behind the text boxes of a VectorEditorBase, which calls these by component index.
internal abstract partial class VectorValues
{
    // What a field shows for the component at index while it is not edited, with at most decimals.
    public abstract string TextAtRest(int index, int decimals);

    public abstract void FormatTexts();

    public abstract void FormatText(int index, bool focused);

    public abstract void Snapshot();

    public abstract void RaiseConfirmedIfChanged();

    public abstract bool IsValid(string? text);

    // index is -1 for a text box that is not a component's.
    public abstract void Edit(int index, string? newText, string? oldText);

    // Returns false when the text does not parse.
    public abstract bool Step(int index, string? text, PointerWheelEventArgs e);

    // index is -1 for what scrubs every component: the editor's header, or the one box of a uniform value.
    public abstract void Scrub(int index, ref HeaderScrubGesture scrub, PointerEventArgs e);

    // Moves the first component by how far the pointer goes to the right, and the second by how far it goes down.
    public abstract void ScrubPoint(ref HeaderScrubGesture scrub, PointerEventArgs e);

    // The numbers of a text such as "1920, 1080", which fill the components from the edited one on, or null for the text of one
    // number, in which a comma can stand before the decimals or after the thousands. The last is empty while it is yet to come.
    protected static string[]? SplitNumbers(string? text, Func<string, bool> isNumber)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        bool isDecimalComma = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == ",";
        text = isDecimalComma ? text.Trim() : Thousands().Replace(text.Trim(), number => number.Value.Replace(",", ""));
        string[] parts = (isDecimalComma ? ListWithDecimalCommas() : List()).Split(text);
        if (parts.Length > 1 && !(isDecimalComma && isNumber(text)))
            return AreNumbers(parts) ? parts : null;

        // A space is also part of a sum such as "1920 / 2".
        parts = Spaces().Split(text);
        return parts.Length > 1 && !isNumber(text) && AreNumbers(parts) ? parts : null;

        bool AreNumbers(string[] all) =>
            all[0].Length > 0
            && all.Index().All(part => isNumber(part.Item) || (part.Item.Length == 0 && part.Index == all.Length - 1));
    }

    [GeneratedRegex(@"\s*[,;、，；]\s*")]
    private static partial Regex List();

    [GeneratedRegex(@"\s*[;、；]\s*|,\s+")]
    private static partial Regex ListWithDecimalCommas();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // One number with commas after its thousands: with one digit before the only one, as in "1,920", or with a zero after one, as
    // in "10,000". Anything else, such as "640,360", is more likely a place or a size than hundreds of thousands.
    [GeneratedRegex(@"(?<![\d.,])(?:\d,\d{3}|\d{1,3}(?:,\d{3})*,0\d{2}(?:,\d{3})*)(?!\d|,\d)")]
    private static partial Regex Thousands();

    // The component that the first of several numbers goes to.
    protected static int FirstOf(int index) => Math.Max(index, 0);

    protected static int EditedComponents(int index, int count, bool allComponents) =>
        allComponents ? (1 << count) - 1
        : index >= 0 ? 1 << index
        : 0;

    // The values after a scrub moves the component at index by delta, or every component for -1.
    protected static T[] Scrubbed<T>(T[] values, int index, T delta)
        where T : INumber<T> =>
        [
            .. values.Select(
                (value, i) => index < 0 || index == i ? NumberEditorHelper.AddPreservingScale(value, delta) : value
            ),
        ];

    protected static T[] MovedPoint<T>(T[] values, T x, T y)
        where T : INumber<T> =>
        [
            NumberEditorHelper.AddPreservingScale(values[0], x),
            NumberEditorHelper.AddPreservingScale(values[1], y),
            .. values[2..],
        ];

    protected const int PointComponents = 0b11;

    // Gives the components that a list has filled what they had before it. Returns those that change, by their bits.
    protected static int TakeBack<T>(T[] values, T[] before, int filled)
        where T : INumber<T>
    {
        int changed = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if ((filled & (1 << i)) == 0 || values[i] == before[i])
                continue;

            values[i] = before[i];
            changed |= 1 << i;
        }

        return changed;
    }

    // The values with value at index, or in every component while they are one value.
    protected static T[] Edited<T>(T[] values, int index, T value, bool uniform)
    {
        T[] result = [.. values];
        if (uniform)
        {
            Array.Fill(result, value);
        }
        else if (index >= 0)
        {
            result[index] = value;
        }

        return result;
    }

    // One pulse when a value the handlers kept crossed its reference: the component of references, or zero.
    protected static void PulseIfCrossed<T>(
        VectorEditorBase editor,
        T[] oldValues,
        T[] values,
        ITuple? references,
        ulong timestamp
    )
        where T : INumber<T>
    {
        for (int i = 0; i < values.Length; i++)
        {
            T reference = references?[i] is T value ? value : T.Zero;
            if (NumberEditorHelper.CrossedHapticReference(oldValues[i], values[i], reference))
            {
                NativeHapticFeedback.PerformAlignment(editor, timestamp);
                break; // A uniform or whole-vector scrub produces one pulse per pointer event.
            }
        }
    }
}

// The values of Vector2Editor<T>, Vector3Editor<T> and Vector4Editor<T>.
internal sealed class NumberVectorValues<TElement> : VectorValues
    where TElement : INumber<TElement>
{
    private readonly VectorEditorBase _editor;
    private readonly DirectPropertyBase<TElement>[] _properties;
    private readonly Func<TElement[], TElement[], RoutedEvent, RoutedEventArgs> _createEventArgs;
    private readonly TElement[] _values;
    private readonly TElement[] _oldValues;
    private bool _hasUnderlyingComponentEdit;

    // The values before a list in the box being edited went on into others, and the components that the last one filled. These get
    // their value back when the text becomes a shorter list or one number, as every key that is typed edits them.
    private (TElement[] Before, int Filled)? _list;

    // createEventArgs builds the event's tuple from the new and the old values.
    public NumberVectorValues(
        VectorEditorBase editor,
        DirectPropertyBase<TElement>[] properties,
        Func<TElement[], TElement[], RoutedEvent, RoutedEventArgs> createEventArgs
    )
    {
        _editor = editor;
        _properties = properties;
        _createEventArgs = createEventArgs;
        _values = new TElement[properties.Length];
        _oldValues = new TElement[properties.Length];
        Array.Fill(_values, TElement.Zero);
        Array.Fill(_oldValues, TElement.Zero);
    }

    public TElement this[int index] => _values[index];

    public Func<TElement[]>? ReadIncrementValues { get; set; }

    public Func<TElement[]?>? ReadFocusedValues { get; set; }

    // Reads the value to increment and the focused value from context; toEdit and toComponents convert to and from it.
    public void ReadFrom<TEdit>(
        IValueEditorContext<TEdit> context,
        Func<TElement[], TEdit> toEdit,
        Func<TEdit, TElement[]> toComponents
    )
    {
        ReadIncrementValues = () => toComponents(context.GetIncrementValue(toEdit(_values)));
        ReadFocusedValues = () => context.TryGetFocusedEditValue(out TEdit? focused) ? toComponents(focused) : null;
    }

    // A host can write the addressed component in its own units, keeping the rest of the value intact.
    public Action<int, TElement, bool>? EditUnderlyingComponent { get; set; }

    private string? NumberFormat => _editor.GetValue(Vector4Editor.NumberFormatProperty);

    private TElement LargeChange => _editor.GetValue(Vector4Editor<TElement>.LargeChangeProperty);

    private TElement SmallChange => _editor.GetValue(Vector4Editor<TElement>.SmallChangeProperty);

    public void Set(int index, TElement value)
    {
        if (_editor.SetComponent(_properties[index], ref _values[index], value))
        {
            FormatText(index, _editor.IsTextBoxFocused(index));
        }
    }

    public override void FormatTexts()
    {
        for (int i = 0; i < _values.Length; i++)
            FormatText(i, _editor.IsTextBoxFocused(i));
    }

    public override void FormatText(int index, bool focused)
    {
        TElement display = focused && ReadFocusedValues?.Invoke() is { } values ? values[index] : _values[index];
        // As in the box of one number, a field shows few digits until it is edited.
        _editor.SetText(
            index,
            !focused && _editor.EditorStyle == PropertyEditorStyle.Field
                ? TextAtRest(index, _editor.DecimalsAtRest)
                : NumberEditorHelper.Format(display, NumberFormat)
        );
    }

    public override string TextAtRest(int index, int decimals) =>
        NumberEditorHelper.FormatShort(_values[index], NumberFormat, decimals);

    public override void Snapshot()
    {
        _hasUnderlyingComponentEdit = false;
        _list = null;
        _values.CopyTo(_oldValues, 0);
    }

    public override void RaiseConfirmedIfChanged()
    {
        bool editedUnderlyingComponent = _hasUnderlyingComponentEdit;
        _hasUnderlyingComponentEdit = false;
        _list = null;
        for (int i = 0; i < _values.Length; i++)
        {
            if (editedUnderlyingComponent || _editor.HasUnconfirmedEdit || _values[i] != _oldValues[i])
            {
                _editor.RaiseEvent(_createEventArgs(_values, _oldValues, PropertyEditor.ValueConfirmedEvent));
                return;
            }
        }
    }

    public override bool IsValid(string? text) => IsNumber(text) || SeveralNumbers(text) is not null;

    private static bool IsNumber(string? text) => NumberEditorHelper.TryParse<TElement>(text, out _);

    private string[]? SeveralNumbers(string? text) => _editor.TakesSeveralNumbers ? SplitNumbers(text, IsNumber) : null;

    // Puts numbers in the components from index on. The rest has what it had before the first of these edits.
    private void EditSeveral(int index, string[] numbers)
    {
        TElement[]? focused = ReadFocusedValues?.Invoke();
        TElement[] newValues = [.. focused ?? _values];
        (TElement[] before, int filled) = _list ?? ([.. newValues], 0);
        int edited = TakeBack(newValues, before, filled);
        filled = 0;
        foreach ((int i, string number) in numbers.Index())
        {
            int component = FirstOf(index) + i;
            if (
                component >= newValues.Length
                || !NumberEditorHelper.TryParse(number, out TElement? value)
                || value is null
            )
                break;

            newValues[component] = value;
            filled |= 1 << component;
        }

        _list = (before, filled);
        edited |= filled;
        TElement[] oldValues = [.. _values];
        if (focused is null)
        {
            for (int i = 0; i < newValues.Length; i++)
                Set(i, newValues[i]);
        }

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, oldValues, PropertyEditor.ValueChangedEvent),
            edited,
            isUnderlyingEdit: focused is not null
        );
    }

    public override void Edit(int index, string? newText, string? oldText)
    {
        if (SeveralNumbers(newText) is { } numbers)
        {
            EditSeveral(index, numbers);
            return;
        }

        if (_list is not null && !_editor.IsUniformValue && IsNumber(newText))
        {
            EditSeveral(index, [newText!]);
            return;
        }

        if (
            !NumberEditorHelper.TryParseEdit(
                newText,
                oldText,
                out TElement? newValue,
                out TElement? oldValue,
                allowSameValue: _editor.IsUniformValue
            )
        )
            return;

        TElement[] oldValues = Edited(_values, index, oldValue, _editor.IsUniformValue);
        if (ReadFocusedValues?.Invoke() is { } focused)
        {
            ApplyFocusedValueChange(index, newValue, focused, oldValues);
            return;
        }

        ApplyValueChange(index, newValue, oldValues);
    }

    public override bool Step(int index, string? text, PointerWheelEventArgs e)
    {
        if (!NumberEditorHelper.TryParse<TElement>(text, out TElement? value) || value is null)
            return false;

        if (ReadFocusedValues?.Invoke() is { } focused)
        {
            TElement oldFocusedValue = focused[Math.Max(index, 0)];
            value = NumberEditorHelper.StepByWheel(oldFocusedValue, e, LargeChange, SmallChange);
            if (value != oldFocusedValue)
                ApplyFocusedValueChange(index, value, focused, [.. _values]);

            return true;
        }

        TElement[] input = ReadIncrementValues?.Invoke() ?? [.. _values];
        TElement oldValue = input[Math.Max(index, 0)];
        value = NumberEditorHelper.StepByWheel(oldValue, e, LargeChange, SmallChange);
        if (value != oldValue)
            ApplyValueChange(index, value, [.. _values], input);

        return true;
    }

    private void ApplyFocusedValueChange(int index, TElement value, TElement[] focusedValues, TElement[] oldValues)
    {
        if (index >= 0 && !_editor.IsUniformValue && EditUnderlyingComponent is { } edit)
        {
            _hasUnderlyingComponentEdit = true;
            _editor.MarkEdited();
            edit(index, value, false);
            return;
        }

        bool uniform = _editor.IsUniformValue;
        TElement[] newValues = Edited(focusedValues, index, value, uniform);
        _editor.RaiseValueChanged(
            _createEventArgs(newValues, oldValues, PropertyEditor.ValueChangedEvent),
            EditedComponents(index, _values.Length, uniform),
            isUnderlyingEdit: true
        );
    }

    private void ApplyValueChange(int index, TElement value, TElement[] oldValues, TElement[]? input = null)
    {
        bool uniform = _editor.IsUniformValue;
        TElement[] newValues = input ?? [.. _values];
        if (uniform)
        {
            SetAll(value);
            Array.Fill(newValues, value);
        }
        else if (index >= 0)
        {
            Set(index, value);
            newValues[index] = value;
        }

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, oldValues, PropertyEditor.ValueChangedEvent),
            EditedComponents(index, _values.Length, uniform)
        );
    }

    public override void Scrub(int index, ref HeaderScrubGesture scrub, PointerEventArgs e)
    {
        TElement delta = scrub.NextDelta<TElement>(_editor, e) * SmallChange;

        TElement[] oldValues = [.. _values];
        if (index >= 0 && EditUnderlyingComponent is { } edit && ReadFocusedValues?.Invoke() is { } underlying)
        {
            TElement value = NumberEditorHelper.AddPreservingScale(underlying[index], delta);
            if (value != underlying[index])
            {
                _hasUnderlyingComponentEdit = true;
                edit(index, value, true);
            }
        }
        else
        {
            ApplyScrub(
                Scrubbed(ReadIncrementValues?.Invoke() ?? oldValues, index, delta),
                oldValues,
                EditedComponents(index, _values.Length, allComponents: index < 0)
            );
        }

        // The handlers have written the accepted values back, including shared-axis constraints.
        PulseIfCrossed(_editor, oldValues, _values, _editor.HapticReferenceValues, e.Timestamp);
    }

    public override void ScrubPoint(ref HeaderScrubGesture scrub, PointerEventArgs e)
    {
        (TElement x, TElement y) = scrub.NextDeltas<TElement>(_editor, e);
        TElement[] oldValues = [.. _values];
        ApplyScrub(
            MovedPoint(ReadIncrementValues?.Invoke() ?? oldValues, x * SmallChange, y * SmallChange),
            oldValues,
            PointComponents
        );
        PulseIfCrossed(_editor, oldValues, _values, _editor.HapticReferenceValues, e.Timestamp);
    }

    private void ApplyScrub(TElement[] newValues, TElement[] oldValues, int editedComponents)
    {
        for (int i = 0; i < newValues.Length; i++)
            Set(i, newValues[i]);

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, oldValues, PropertyEditor.ValueChangedEvent),
            editedComponents
        );
    }

    // From the last component to the first, the order of FirstValue = SecondValue = value.
    private void SetAll(TElement value)
    {
        for (int i = _values.Length - 1; i >= 0; i--)
            Set(i, value);
    }
}

// The values of RelativePointEditor and RelativeRectEditor, which share one RelativeUnit.
internal sealed class RelativeVectorValues : VectorValues
{
    private readonly VectorEditorBase _editor;
    private readonly DirectPropertyBase<float>[] _properties;
    private readonly DirectPropertyBase<RelativeUnit> _unitProperty;
    private readonly Func<float[], RelativeUnit, float[], RelativeUnit, RoutedEvent, RoutedEventArgs> _createEventArgs;
    private readonly float[] _values;
    private readonly float[] _oldValues;
    private RelativeUnit _unit;
    private RelativeUnit _oldUnit;

    // As in NumberVectorValues.
    private (float[] Before, int Filled)? _list;

    // createEventArgs builds the event's value from the new values and unit and the old ones.
    public RelativeVectorValues(
        VectorEditorBase editor,
        DirectPropertyBase<float>[] properties,
        DirectPropertyBase<RelativeUnit> unitProperty,
        Func<float[], RelativeUnit, float[], RelativeUnit, RoutedEvent, RoutedEventArgs> createEventArgs
    )
    {
        _editor = editor;
        _properties = properties;
        _unitProperty = unitProperty;
        _createEventArgs = createEventArgs;
        _values = new float[properties.Length];
        _oldValues = new float[properties.Length];
    }

    public float this[int index] => _values[index];

    public RelativeUnit Unit => _unit;

    public Func<float[]>? ReadIncrementValues { get; set; }

    public Func<(float[] Values, RelativeUnit Unit)?>? ReadFocusedValues { get; set; }

    // Reads the value to increment and the focused value from context; toEdit and toComponents convert to and from it.
    public void ReadFrom<TEdit>(
        IValueEditorContext<TEdit> context,
        Func<float[], RelativeUnit, TEdit> toEdit,
        Func<TEdit, (float[] Values, RelativeUnit Unit)> toComponents
    )
    {
        ReadIncrementValues = () => toComponents(context.GetIncrementValue(toEdit(_values, _unit))).Values;
        ReadFocusedValues = () => context.TryGetFocusedEditValue(out TEdit? focused) ? toComponents(focused) : null;
    }

    public void Set(int index, float value)
    {
        if (_editor.SetComponent(_properties[index], ref _values[index], value))
        {
            FormatTexts();
        }
    }

    public void SetUnit(RelativeUnit unit)
    {
        if (_editor.SetComponent(_unitProperty, ref _unit, unit))
        {
            FormatTexts();
        }
    }

    private static string FormatRelative(float value, RelativeUnit unit) =>
        unit == RelativeUnit.Relative ? $"{value * 100:0.###}%" : $"{value}";

    public override string TextAtRest(int index, int decimals) =>
        _unit == RelativeUnit.Relative
            ? NumberEditorHelper.FormatShort(Math.Round(_values[index] * 100d, 3), null, decimals) + "%"
            : NumberEditorHelper.FormatShort(_values[index], null, decimals);

    public override void FormatTexts()
    {
        for (int i = 0; i < _values.Length; i++)
            FormatText(i, _editor.IsTextBoxFocused(i));
    }

    public override void FormatText(int index, bool focused)
    {
        if (focused && ReadFocusedValues?.Invoke() is { } underlying)
        {
            _editor.SetText(index, FormatRelative(underlying.Values[index], underlying.Unit));
        }
        else
        {
            _editor.SetText(
                index,
                !focused && _editor.EditorStyle == PropertyEditorStyle.Field
                    ? TextAtRest(index, _editor.DecimalsAtRest)
                    : FormatRelative(_values[index], _unit)
            );
        }
    }

    public override void Snapshot()
    {
        _list = null;
        _values.CopyTo(_oldValues, 0);
        _oldUnit = _unit;
    }

    public override void RaiseConfirmedIfChanged()
    {
        _list = null;
        bool changed = _editor.HasUnconfirmedEdit || _unit != _oldUnit;
        for (int i = 0; i < _values.Length && !changed; i++)
            changed = _values[i] != _oldValues[i];

        if (changed)
        {
            _editor.RaiseEvent(
                _createEventArgs(_values, _unit, _oldValues, _oldUnit, PropertyEditor.ValueConfirmedEvent)
            );
        }
    }

    public override bool IsValid(string? text) => IsNumber(text) || SeveralNumbers(text) is not null;

    private static bool IsNumber(string? text) => RelativeUnitParser.TryParse(text, out _, out _);

    // A value has one unit, so a list with two is none.
    private string[]? SeveralNumbers(string? text) =>
        _editor.TakesSeveralNumbers
        && SplitNumbers(text, IsNumber) is { } numbers
        && numbers.Where(number => number.Length > 0).Select(UnitOf).Distinct().Count() == 1
            ? numbers
            : null;

    private static RelativeUnit UnitOf(string number)
    {
        RelativeUnitParser.TryParse(number, out _, out RelativeUnit unit);
        return unit;
    }

    // Puts numbers in the components from index on. The rest has what it had before the first of these edits.
    private void EditSeveral(int index, string[] numbers)
    {
        (float[] Values, RelativeUnit Unit)? focused = ReadFocusedValues?.Invoke();
        float[] newValues = [.. focused?.Values ?? _values];
        RelativeUnit unit = focused?.Unit ?? _unit;
        (float[] before, int filled) = _list ?? ([.. newValues], 0);
        int edited = TakeBack(newValues, before, filled);
        filled = 0;
        foreach ((int i, string number) in numbers.Index())
        {
            int component = FirstOf(index) + i;
            if (
                component >= newValues.Length
                || !RelativeUnitParser.TryParse(number, out float value, out RelativeUnit partUnit)
            )
                break;

            unit = partUnit;
            newValues[component] = value;
            filled |= 1 << component;
        }

        _list = (before, filled);
        edited |= filled;
        float[] oldValues = [.. _values];
        RelativeUnit oldUnit = _unit;
        if (focused is null)
        {
            SetUnit(unit);
            for (int i = 0; i < newValues.Length; i++)
                Set(i, newValues[i]);
        }

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, unit, oldValues, oldUnit, PropertyEditor.ValueChangedEvent),
            edited,
            isUnderlyingEdit: focused is not null
        );
    }

    public override void Edit(int index, string? newText, string? oldText)
    {
        if (SeveralNumbers(newText) is { } numbers)
        {
            EditSeveral(index, numbers);
            return;
        }

        if (_list is not null && !_editor.IsUniformValue && IsNumber(newText))
        {
            EditSeveral(index, [newText!]);
            return;
        }

        if (
            !RelativeUnitParser.TryParseEdit(
                newText,
                oldText,
                out float newValue,
                out RelativeUnit newUnit,
                out float oldValue,
                out RelativeUnit oldUnit,
                allowSameValue: _editor.IsUniformValue
            )
        )
        {
            return;
        }

        float[] oldValues = Edited(_values, index, oldValue, _editor.IsUniformValue);
        if (ReadFocusedValues?.Invoke() is { } focused)
        {
            ApplyFocusedValueChange(index, newValue, newUnit, focused.Values, oldValues, oldUnit);
            return;
        }

        ApplyValueChange(index, newValue, newUnit, oldValues, oldUnit);
    }

    public override bool Step(int index, string? text, PointerWheelEventArgs e)
    {
        if (!RelativeUnitParser.TryParse(text, out float value, out _))
            return false;

        if (ReadFocusedValues?.Invoke() is { } focused)
        {
            float oldFocusedValue = focused.Values[Math.Max(index, 0)];
            value = RelativeUnitParser.StepByWheel(oldFocusedValue, focused.Unit, e);
            if (value != oldFocusedValue)
                ApplyFocusedValueChange(index, value, focused.Unit, focused.Values, [.. _values], _unit);

            return true;
        }

        float[] input = ReadIncrementValues?.Invoke() ?? [.. _values];
        float oldValue = input[Math.Max(index, 0)];
        value = RelativeUnitParser.StepByWheel(oldValue, _unit, e);
        if (value != oldValue)
            ApplyValueChange(index, value, _unit, [.. _values], _unit, input);

        return true;
    }

    private void ApplyFocusedValueChange(
        int index,
        float value,
        RelativeUnit unit,
        float[] focusedValues,
        float[] oldValues,
        RelativeUnit oldUnit
    )
    {
        bool uniform = _editor.IsUniformValue;
        float[] newValues = Edited(focusedValues, index, value, uniform);
        _editor.RaiseValueChanged(
            _createEventArgs(newValues, unit, oldValues, oldUnit, PropertyEditor.ValueChangedEvent),
            EditedComponents(index, _values.Length, uniform),
            isUnderlyingEdit: true
        );
    }

    // A pixel is a percent of a relative value and a whole unit of an absolute one, the small step of the wheel.
    public override void Scrub(int index, ref HeaderScrubGesture scrub, PointerEventArgs e)
    {
        float delta = scrub.NextDelta<float>(_editor, e) * ScrubStep;
        float[] oldValues = [.. _values];
        ApplyScrub(
            Scrubbed(ReadIncrementValues?.Invoke() ?? oldValues, index, delta),
            oldValues,
            EditedComponents(index, _values.Length, allComponents: index < 0),
            e
        );
    }

    public override void ScrubPoint(ref HeaderScrubGesture scrub, PointerEventArgs e)
    {
        (float x, float y) = scrub.NextDeltas<float>(_editor, e);
        float[] oldValues = [.. _values];
        ApplyScrub(
            MovedPoint(ReadIncrementValues?.Invoke() ?? oldValues, x * ScrubStep, y * ScrubStep),
            oldValues,
            PointComponents,
            e
        );
    }

    private float ScrubStep => _unit == RelativeUnit.Relative ? 0.01f : 1f;

    private void ApplyScrub(float[] newValues, float[] oldValues, int editedComponents, PointerEventArgs e)
    {
        for (int i = 0; i < newValues.Length; i++)
            Set(i, newValues[i]);

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, _unit, oldValues, _unit, PropertyEditor.ValueChangedEvent),
            editedComponents
        );

        // The handlers have written the accepted values back.
        PulseIfCrossed(_editor, oldValues, _values, null, e.Timestamp);
    }

    private void ApplyValueChange(
        int index,
        float value,
        RelativeUnit unit,
        float[] oldValues,
        RelativeUnit oldUnit,
        float[]? input = null
    )
    {
        bool uniform = _editor.IsUniformValue;
        float[] newValues = input ?? [.. _values];
        SetUnit(unit);
        if (uniform)
        {
            SetAll(value);
            Array.Fill(newValues, value);
        }
        else if (index >= 0)
        {
            Set(index, value);
            newValues[index] = value;
        }

        _editor.RaiseValueChanged(
            _createEventArgs(newValues, unit, oldValues, oldUnit, PropertyEditor.ValueChangedEvent),
            EditedComponents(index, _values.Length, uniform)
        );
    }

    // From the last component to the first, the order of FirstValue = SecondValue = value.
    private void SetAll(float value)
    {
        for (int i = _values.Length - 1; i >= 0; i--)
            Set(i, value);
    }
}

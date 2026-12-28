using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The weight of a text. A variable font has every weight between the ends of its axis, so it is edited as a number then, and
// else as the choice of a name.
internal sealed class FontWeightEditorViewModel : PropertyEditorViewModel<FontWeight, int>
{
    private static readonly FontWeight[] s_named = Enum.GetValues<FontWeight>();
    private readonly SerialDisposable _font = new();
    // Of the number that is shown, as another font can put a new one in its place.
    private readonly SerialDisposable _range = new();
    private readonly ReactivePropertySlim<FontAxis?> _axis = new();
    private readonly NamedWeights _names;

    public FontWeightEditorViewModel(IPropertyAdapter<FontWeight> property) : base(property)
    {
        _names = new NamedWeights(this);
    }

    // The weights the font has, or null for one that is not variable.
    public IReadOnlyReactiveProperty<FontAxis?> Axis => _axis;

    protected override bool CanEditUnderExpression => true;

    // The names within the ends of the axis.
    public IEnumerable<(EnumItem Item, int Weight)> NamesOnAxis
        => EnumEditorViewModel<FontWeight>.GetItems().Zip(s_named)
            .Select(named => (named.First, (int)named.Second))
            .Where(named => _axis.Value is not { } axis || (named.Item2 >= axis.Minimum && named.Item2 <= axis.Maximum));

    protected override int ToEdit(FontWeight value) => (int)value;

    protected override FontWeight FromEdit(int edit)
        => (FontWeight)(_axis.Value is { } axis
            ? Math.Clamp(edit, (int)MathF.Ceiling(axis.Minimum), (int)MathF.Floor(axis.Maximum))
            : edit);

    protected override FontWeight OffsetValue(FontWeight value, FontWeight from, FontWeight to)
        => (FontWeight)((int)value + (int)to - (int)from);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed) return;

        if (visitor is IServiceProvider)
            _font.Disposable = TextFont.Observe(this).Select(font => font?.Weight).DistinctUntilChanged().Subscribe(axis => _axis.Value = axis);
        if (visitor is NumberSliderEditor<int> number)
        {
            DragSession.Connect(number, this, EndPreview, CompleteElementRepair);
            number.Origin = (int)PropertyAdapter.GetDefaultValue()!;
            _range.Disposable = _axis.Subscribe(axis =>
            {
                if (axis is not { } shown) return;

                number.Minimum = shown.Minimum;
                number.Maximum = shown.Maximum;
            });
        }
        else if (visitor is EnumEditor choice)
        {
            _range.Disposable = null;
            choice.Items = EnumEditorViewModel<FontWeight>.GetItems();
        }
    }

    internal override bool TryConnect(object control)
    {
        if (control is not EnumEditor choice) return base.TryConnect(control);

        choice.Connect(_names);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        _font.Dispose();
        _range.Dispose();
        base.Dispose(disposing);
        _axis.Dispose();
    }

    private static int NearestName(int weight)
        => s_named.IndexOf(s_named.MinBy(named => Math.Abs((int)named - weight)));

    // The weight as the place of its name in the choice. One without a name shows as the nearest, which is what a font that is
    // not variable is drawn with.
    private sealed class NamedWeights(FontWeightEditorViewModel owner) : IValueEditorContext<int>
    {
        public PropertyEditorExtension Extension => owner.Extension;

        public IObservable<int> EditValue => owner.EditValue.Select(NearestName);

        public int PreviewEdit(int value, ValueEditRequest request)
            => NearestName(owner.PreviewEdit((int)s_named[value], request));

        public bool TryGetFocusedEditValue([MaybeNullWhen(false)] out int value)
        {
            value = 0;
            return false;
        }

        public int GetIncrementValue(int shown) => shown;

        // The box also confirms what it shows when that follows the playhead, which is no edit.
        public void ConfirmEdit(int oldValue, int newValue)
        {
            if (owner.IsDisposed || newValue < 0) return;

            FontWeight shown = owner.ShownValue.Value;
            if (NearestName((int)shown) != newValue) owner.SetValue(shown, s_named[newValue]);
        }

        public void Accept(IPropertyEditorContextVisitor visitor)
        {
        }

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }

        public void Dispose()
        {
        }
    }
}

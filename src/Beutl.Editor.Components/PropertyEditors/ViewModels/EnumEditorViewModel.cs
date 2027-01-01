using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public class EnumEditorViewModel<T> : PropertyEditorViewModel<T, int>
    where T : struct, Enum
{
    // The order of [Display], and that of the values where it gives none.
    private static readonly FieldInfo[] s_fields =
    [
        .. Enum.GetNames<T>()
            .Select(name => typeof(T).GetField(name)!)
            .OrderBy(field => field.GetCustomAttribute<DisplayAttribute>()?.GetOrder() ?? int.MaxValue),
    ];

    private static readonly T[] s_enumValues = [.. s_fields.Select(field => (T)field.GetValue(null)!)];
    private static readonly ConcurrentDictionary<CultureInfo, EnumItem[]> s_enumItemsByCulture = [];

    protected override bool CanEditUnderExpression => true;

    private readonly EnumItem[] _enumItems;
    private bool _isOnSwitch;

    public EnumEditorViewModel(IPropertyAdapter<T> property) : base(property)
    {
        _enumItems = GetItems();
    }

    // The values with their names in the language of the user.
    internal static EnumItem[] GetItems()
        => s_enumItemsByCulture.GetOrAdd(CultureInfo.CurrentUICulture, static _ =>
            s_fields
                .Zip(s_enumValues)
                .Select(t => new EnumItem(
                    TypeDisplayHelpers.GetLocalizedName(t.First),
                    TypeDisplayHelpers.GetLocalizedDescription(t.First),
                    t.Second))
                .ToArray());

    protected override int ToEdit(T value) => s_enumValues.IndexOf(value);

    protected override T FromEdit(int edit) => s_enumValues[Math.Clamp(edit, 0, s_enumValues.Length - 1)];

    public override void ConfirmEdit(int oldValue, int newValue)
    {
        if (IsDisposed) return;

        T value = FromEdit(newValue);
        if (Changes(value)) SetValue(ShownValue.Value, value);
    }

    // A box also confirms what it shows when that follows the playhead, which is no edit for the other elements either. A switch
    // confirms only what the user chose, which can be the value of the first of several elements, for the others.
    private protected bool Changes(T value)
        => !EqualityComparer<T>.Default.Equals(value, ShownValue.Value) || (_isOnSwitch && ValueDifference.Value is not null);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (Disposables.IsDisposed) return;

        if (visitor is EnumEditor editor)
            editor.Items = _enumItems;
        else if (visitor is ChoiceSwitchEditor choices)
        {
            choices.Items = _enumItems;
            _isOnSwitch = true;
        }
    }
}

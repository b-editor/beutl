using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The rows of a list's objects, which its data context, the list's editor, reorders when one is dragged.
public sealed partial class ObjectRowList : ItemsControl
{
    public ObjectRowList()
    {
        InitializeComponent();
    }

    protected override Type StyleKeyOverride => typeof(ItemsControl);
}

// Holds the row of one item, which can be dragged to another place in the list.
internal sealed class ObjectRowHost() : ListItemEditor(ContextToRowConverter.Instance)
{
    private sealed class ContextToRowConverter : IValueConverter
    {
        public static readonly ContextToRowConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is IPropertyEditorContext context
                ? new ObjectRow { DataContext = context }
                : BindingNotification.Null;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            BindingNotification.Null;
    }
}

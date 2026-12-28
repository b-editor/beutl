using Avalonia;
using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Views.Export;

// Shows the editor that an encoder gives a setting of its own as a field.
internal sealed class ExportEditorHost : Decorator
{
    public static readonly StyledProperty<IPropertyEditorContext?> EditorProperty =
        AvaloniaProperty.Register<ExportEditorHost, IPropertyEditorContext?>(nameof(Editor));

    public IPropertyEditorContext? Editor
    {
        get => GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != EditorProperty) return;

        // A setting has nothing to do in the menu of a property. The editors that an extension makes itself have menus of their own.
        Control? child = Editor switch
        {
            null => null,
            PropertyEditorViewModel => PropertyEditorContextToViewConverter.FieldWithoutMenu.Build(Editor),
            _ => PropertyEditorContextToViewConverter.Field.Build(Editor),
        };
        // The host binds Editor against the field row. The control may bind its own DataContext against the editor.
        Child = child is null ? null : new Decorator { DataContext = Editor, Child = child };
        if (child is PropertyEditor row) row.EditorStyle = PropertyEditorStyle.Field;
    }
}

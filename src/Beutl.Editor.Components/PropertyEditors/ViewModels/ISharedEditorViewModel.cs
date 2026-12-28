using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An editor with fields of its own for what lies in its property.
internal interface INestedFieldsEditorViewModel
{
    // The field in it that shows target's propertyName, or null when it has no field of its own for that.
    IPropertyEditorContext? Find(CoreObject target, string? propertyName) => null;
}

// One editor for several properties of an object, which holds an editor for each of them.
internal interface ISharedEditorViewModel : INestedFieldsEditorViewModel
{
    CoreList<IPropertyEditorContext> Properties { get; }

    // Puts every property back to its default.
    void Reset()
    {
        foreach (PropertyEditorViewModel editor in Properties.OfType<PropertyEditorViewModel>())
            editor.Reset();
    }
}

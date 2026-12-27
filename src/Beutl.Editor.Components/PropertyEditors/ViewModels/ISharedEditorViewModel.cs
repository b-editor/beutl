using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// One editor for several properties of an object, which holds an editor for each of them.
internal interface ISharedEditorViewModel
{
    CoreList<IPropertyEditorContext> Properties { get; }

    // The field in it that shows target's propertyName, or null when it has no field of its own for that.
    IPropertyEditorContext? Find(CoreObject target, string? propertyName) => null;

    // Puts every property back to its default.
    void Reset()
    {
        foreach (PropertyEditorViewModel editor in Properties.OfType<PropertyEditorViewModel>())
            editor.Reset();
    }
}

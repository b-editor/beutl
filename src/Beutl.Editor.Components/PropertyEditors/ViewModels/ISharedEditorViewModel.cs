namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// One editor for several properties of an object, which holds an editor for each of them.
internal interface ISharedEditorViewModel
{
    CoreList<IPropertyEditorContext> Properties { get; }
}

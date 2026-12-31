using Avalonia.Controls;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// A row among the fields of a panel that shows no property, such as what is wrong with the object. It makes its own control.
internal interface IPropertyRowContext : IPropertyEditorContext
{
    Control CreateRow();
}

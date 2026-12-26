using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class AlignmentYEditorViewModel(IPropertyAdapter<AlignmentY> property)
    : ValueEditorViewModel<AlignmentY>(property)
{
    protected override bool CanEditUnderExpression => true;
}

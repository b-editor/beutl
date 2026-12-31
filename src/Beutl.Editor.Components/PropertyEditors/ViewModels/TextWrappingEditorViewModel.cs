using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// How a text is kept in a box. The first choice fits the box to the frame.
internal sealed class TextWrappingEditorViewModel(IPropertyAdapter<TextWrapping> property) : EnumEditorViewModel<TextWrapping>(property)
{
    public override void ConfirmEdit(int oldValue, int newValue)
    {
        if (IsDisposed || FromEdit(newValue) == ShownValue.Value) return;

        TextWrapping wrapping = FromEdit(newValue);
        if (!Mirrors((editor, _) => ((TextWrappingEditorViewModel)editor).Choose(wrapping))) Choose(wrapping);
    }

    private void Choose(TextWrapping wrapping)
    {
        if (!CanEdit.Value) return;

        if (PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is TextBlock text && this.GetService<Scene>() is { } scene)
            TextBoxes.FitToFrame(text, wrapping, scene.FrameSize.Value, new CompositionContext(CurrentTimeValue));
        SetValue(GetEditingValue(), wrapping);
    }
}

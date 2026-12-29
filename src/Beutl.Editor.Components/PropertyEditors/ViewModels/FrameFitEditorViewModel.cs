using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class FrameFitEditorViewModel(IPropertyAdapter<FrameFit> property) : ValueEditorViewModel<FrameFit>(property)
{
    protected override bool CanEditUnderExpression => true;

    // How far a picture is off its place was chosen for the size it had, so one that is sized anew is in its place again.
    public override void ConfirmEdit(FrameFit oldValue, FrameFit newValue)
    {
        if (IsDisposed
            || Mirrors((editor, _) => ((FrameFitEditorViewModel)editor).ConfirmEdit(((FrameFitEditorViewModel)editor).GetEditingValue(), newValue)))
        {
            return;
        }

        bool isMoved = CanEdit.Value && PutInPlace(PropertyAdapter);
        base.ConfirmEdit(oldValue, newValue);
        if (isMoved) Commit();
    }

    // A position that moves or follows something stays as it is.
    internal static bool PutInPlace(IPropertyAdapter<FrameFit> property)
    {
        if (property.GetEngineProperty()?.GetOwnerObject() is not Drawable { Transform: { HasExpression: false, Value: var transform } }
            || CanonicalTransformLayout.FindCanonicalTransforms(transform).Translate is not { } translate)
        {
            return false;
        }

        bool isMoved = false;
        foreach (IExpressionProperty<float> offset in (IExpressionProperty<float>[])[translate.X, translate.Y])
        {
            if (offset.HasExpression || offset.GetPropertyAnimation() is not null || offset.Value == 0) continue;

            offset.Value = 0;
            isMoved = true;
        }

        return isMoved;
    }
}

// The same as a choice from a list.
internal sealed class FrameFitListEditorViewModel(IPropertyAdapter<FrameFit> property) : EnumEditorViewModel<FrameFit>(property)
{
    // The box also confirms what it shows when that follows the playhead, which is no edit.
    public override void ConfirmEdit(int oldValue, int newValue)
    {
        if (IsDisposed || FromEdit(newValue) == ShownValue.Value) return;

        bool isMoved = CanEdit.Value && FrameFitEditorViewModel.PutInPlace(PropertyAdapter);
        base.ConfirmEdit(oldValue, newValue);
        if (isMoved) Commit();
    }
}

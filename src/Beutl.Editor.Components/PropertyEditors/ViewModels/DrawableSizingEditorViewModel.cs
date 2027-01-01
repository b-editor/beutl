using Beutl.Animation;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// Whether something is as large as the scene. A size of its own starts as that of the scene.
internal sealed class DrawableSizingEditorViewModel(IPropertyAdapter<DrawableSizing> property) : EnumEditorViewModel<DrawableSizing>(property)
{
    public override void ConfirmEdit(int oldValue, int newValue)
    {
        if (IsDisposed || FromEdit(newValue) == ShownValue.Value) return;

        DrawableSizing sizing = FromEdit(newValue);
        if (!Mirrors((editor, _) => ((DrawableSizingEditorViewModel)editor).Choose(sizing))) Choose(sizing);
    }

    private void Choose(DrawableSizing sizing)
    {
        if (!CanEdit.Value) return;

        if (sizing == DrawableSizing.Custom && this.GetService<Scene>() is { } scene)
        {
            PixelSize frame = scene.FrameSize.Value;
            switch (PropertyAdapter.GetEngineProperty()?.GetOwnerObject())
            {
                case HtmlClip clip: FitToFrame(clip.Width, clip.Height, frame); break;
                case CSharpScriptDrawable script: FitToFrame(script.Width, script.Height, frame); break;
            }
        }

        SetValue(GetEditingValue(), sizing);
    }

    // Unless they have been set before.
    private static void FitToFrame(IExpressionProperty<float> width, IExpressionProperty<float> height, PixelSize frame)
    {
        foreach ((IExpressionProperty<float> property, int extent) in new[] { (width, frame.Width), (height, frame.Height) })
        {
            if (property.Value == 0 && !property.HasExpression && property.GetPropertyAnimation() is null) property.Value = extent;
        }
    }
}

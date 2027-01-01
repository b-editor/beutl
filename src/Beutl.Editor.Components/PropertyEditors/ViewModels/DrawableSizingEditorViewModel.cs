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
        DrawableSizing sizing = FromEdit(newValue);
        if (IsDisposed || !Changes(sizing)) return;

        if (!Mirrors((editor, _) => ((DrawableSizingEditorViewModel)editor).Choose(sizing))) Choose(sizing);
    }

    private void Choose(DrawableSizing sizing)
    {
        if (!CanEdit.Value) return;

        bool fitted = false;
        if (sizing == DrawableSizing.Custom && this.GetService<Scene>() is { } scene)
        {
            PixelSize frame = scene.FrameSize.Value;
            switch (PropertyAdapter.GetEngineProperty()?.GetOwnerObject())
            {
                case HtmlClip clip: fitted = FitToFrame(clip.Width, clip.Height, frame); break;
                case CSharpScriptDrawable script: fitted = FitToFrame(script.Width, script.Height, frame); break;
            }
        }

        // Under an expression the value can be the chosen one already.
        if (fitted && GetEditingValue() == sizing) Commit();
        else SetValue(GetEditingValue(), sizing);
    }

    // Unless they have been set before. Whether one of them was not.
    private static bool FitToFrame(IExpressionProperty<float> width, IExpressionProperty<float> height, PixelSize frame)
    {
        bool fitted = false;
        foreach ((IExpressionProperty<float> property, int extent) in new[] { (width, frame.Width), (height, frame.Height) })
        {
            if (property.Value != 0 || property.HasExpression || property.GetPropertyAnimation() is not null) continue;

            property.Value = extent;
            fitted = true;
        }

        return fitted;
    }
}

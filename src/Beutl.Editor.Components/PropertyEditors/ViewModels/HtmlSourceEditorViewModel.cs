using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class HtmlSourceEditorViewModel(IPropertyAdapter<HtmlSource?> property)
    : LocalFileSourceEditorViewModel<HtmlSource>(property)
{
    /// <summary>
    /// Takes the page that was picked, and gives the clip it belongs to the variables the page declares, as one change:
    /// one undo takes both back.
    /// </summary>
    public void SetPage(HtmlSource source, IReadOnlyList<HtmlVariableDeclaration> declarations)
    {
        if (!IsElementEditable)
            return;

        if (PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is HtmlClip clip)
        {
            clip.SyncVariables(declarations, removeUndeclared: true);
        }

        SetValue(source);
    }
}

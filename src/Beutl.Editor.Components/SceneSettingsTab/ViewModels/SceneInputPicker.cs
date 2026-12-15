using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

// Picks property rows for scene inputs: to make new inputs, or to connect the rows to one input.
internal sealed class SceneInputPicker(IEditorContext editorContext, Scene scene, SceneInput? input) : IPropertyPicker
{
    public string Prompt => input is null
        ? MessageStrings.SceneInputs_PickNew
        : string.Format(CultureInfo.CurrentCulture, MessageStrings.SceneInput_PickConnections, input.Name.Value);

    public bool CreatesInputs => input is null;

    public bool CanPick(PropertyEditorViewModel row)
    {
        if (!row.CanEditProperty.Value || !row.CanLinkToSceneInput()) return false;

        IReadOnlyList<IProperty> properties = row.EngineProperties;
        if (input is null)
        {
            return SceneInputOperations.CanCreate(properties)
                && SceneInputOperations.FindFollowed(properties) is null;
        }

        if (SceneInputOperations.FindFollowed(properties) is { } followed && ReferenceEquals(followed, input))
            return false;
        return SceneInputOperations.FindCompatible(scene, properties).Contains(input);
    }

    public void Pick(PropertyEditorViewModel row)
    {
        if (!CanPick(row)) return;

        if (input is null)
            row.LinkToNewSceneInput();
        else
            row.LinkToSceneInput(input);
    }

    public void OnFinished()
    {
        if (editorContext.FindToolTab<SceneSettingsTabViewModel>() is { } tab)
        {
            editorContext.OpenToolTab(tab);
            return;
        }

        var created = new SceneSettingsTabViewModel(editorContext);
        if (!editorContext.OpenToolTab(created))
            created.Dispose();
    }
}

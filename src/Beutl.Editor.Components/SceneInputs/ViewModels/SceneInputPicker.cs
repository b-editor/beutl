using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// Makes inputs of the properties clicked, or connects them to input.
internal sealed class SceneInputPicker(IEditorContext editorContext, Scene scene, SceneInput? input) : IPropertyPicker
{
    public bool CreatesInputs => input is null;

    public string Prompt => input is null
        ? MessageStrings.SceneInputs_PickNew
        : string.Format(CultureInfo.CurrentCulture, MessageStrings.SceneInput_PickConnections, input.Name.Value);

    // Brings the rows to click, those of the selected element, to the front.
    public static void Start(IEditorContext editorContext, Scene scene, SceneInput? input)
    {
        editorContext.GetService<IPropertyLinkSelection>()?.BeginPicking(new SceneInputPicker(editorContext, scene, input));
        if (editorContext.GetService<IEditorSelection>() is { SelectedObject.Value: Element element } selection)
            selection.Select(element, notifyIfSelected: true);
    }

    public bool CanPick(PropertyEditorViewModel row)
    {
        if (!row.CanEditProperty.Value || !row.CanLinkToSceneInput()) return false;

        IReadOnlyList<IProperty> properties = row.EngineProperties;
        SceneInput? followed = SceneInputOperations.FindFollowed(properties);
        return input is null
            ? followed is null && SceneInputOperations.CanCreate(properties)
            : !ReferenceEquals(followed, input) && SceneInputOperations.FindCompatible(scene, properties).Contains(input);
    }

    public void Pick(PropertyEditorViewModel row)
    {
        if (input is not null)
        {
            row.LinkToSceneInput(input);
            return;
        }

        row.LinkToNewSceneInput();
        // The list is in sight while no element is selected, as when elements are clicked in the preview.
        if (SceneInputOperations.FindFollowed(row.EngineProperties) is { } created)
            ScenePanelHelper.FindShown(editorContext)?.Inputs.Reveal(created);
    }

    // The rows of an element have taken the place of the list that the picking started from.
    public void OnFinished() => ScenePanelHelper.Show(editorContext)?.Inputs.Reveal();
}

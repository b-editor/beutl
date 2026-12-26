using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

// Makes inputs of the properties clicked, or connects them to input.
internal sealed class SceneInputPicker(IEditorContext editorContext, Scene scene, SceneInput? input) : IPropertyPicker
{
    public bool CreatesInputs => input is null;

    public string Prompt =>
        input is null
            ? MessageStrings.SceneInputs_PickNew
            : string.Format(CultureInfo.CurrentCulture, MessageStrings.SceneInput_PickConnections, input.Name.Value);

    // Brings the rows to click, those of the selected element, to the front.
    public static void Start(IEditorContext editorContext, Scene scene, SceneInput? input)
    {
        editorContext
            .GetService<IPropertyLinkSelection>()
            ?.BeginPicking(new SceneInputPicker(editorContext, scene, input));
        if (editorContext.GetService<IEditorSelection>() is { SelectedObject.Value: Element element } selection)
            selection.Select(element, notifyIfSelected: true);
    }

    public bool CanPick(PropertyEditorViewModel row)
    {
        if (!row.CanEditProperty.Value || !row.CanLinkToSceneInput())
            return false;

        IReadOnlyList<IProperty> properties = row.EngineProperties;
        SceneInput? followed = SceneInputOperations.FindFollowed(properties);
        return input is null
            ? followed is null && SceneInputOperations.CanCreate(properties)
            : !ReferenceEquals(followed, input)
                && SceneInputOperations.FindCompatible(scene, properties).Contains(input);
    }

    public void Pick(PropertyEditorViewModel row)
    {
        if (input is null)
            row.LinkToNewSceneInput();
        else
            row.LinkToSceneInput(input);
    }

    // The property tab can have covered the list that the picking started from.
    public void OnFinished()
    {
        if (editorContext.FindToolTab<SceneSettingsTabViewModel>() is not { } tab)
            return;

        editorContext.OpenToolTab(tab);
        tab.Inputs.Reveal();
    }
}

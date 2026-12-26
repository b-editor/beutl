using Avalonia.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.ViewModels;

namespace Beutl.Services.Tutorials;

// The main window that the tutorials of Beutl act in. They are made once, and each start can be in another window, so a step
// looks the window up when it needs it.
internal sealed class TutorialWindow(Func<(EditorService Editors, ProjectService Projects)?> find)
{
    // For work that takes a while. Another tutorial can be started in another window meanwhile.
    public (EditorService Editors, ProjectService Projects)? Find() => find();

    public EditViewModel? Editor => Find() is { } window ? TutorialHelpers.GetEditViewModel(window.Editors) : null;

    // Where a step finds the controls that it points at.
    public TopLevel? TopLevel => Find() is { Editors: IEditorWindowHost editors } ? editors.FindWindow() : null;

    public bool OpenLibraryTabIfNeeded() =>
        Find() is { } window && TutorialHelpers.OpenLibraryTabIfNeeded(window.Editors);
}
